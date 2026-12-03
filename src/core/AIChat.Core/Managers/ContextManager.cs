using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AIChat.Core.Contracts;
using AIChat.Core.Util;

namespace AIChat.Core.Managers;

/// <summary>一个会话的上下文数据。</summary>
public sealed class ChatContext
{
    public string ChatId { get; set; } = "";
    public string Model { get; set; } = "local_model";
    public string ChatMode { get; set; } = "LLM";
    public bool ToolsCall { get; set; } = true;
    /// <summary>专属提示词（与核心提示词分存，管理员改核心提示词后可安全同步）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CustomPrompt { get; set; }
    public List<ChatEntry> Messages { get; set; } = new();
}

/// <summary>
/// 上下文管理器：每会话历史缓存 + 落盘 + 双约束修剪（条数 + token）+ 滚动摘要。
/// </summary>
public sealed class ContextManager : IDisposable
{
    private readonly Dictionary<string, ChatContext> _cache = new();
    private readonly Dictionary<string, DateTime> _lastAccess = new();
    private readonly Dictionary<string, bool> _dirty = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _historyDir;
    private readonly ILogSink _log;

    // 配置
    private string _defaultModel = "local_model";
    private Func<string, string, string> _pickModel = (_, _) => "";
    private Func<string, bool> _isMultimodal = _ => false;
    private bool _defaultToolsCall = true;
    private string _corePrompt = "你是群聊成员";
    private int _maxUserMessages = 100;
    private int _maxContextTokens = 32000;
    private int _cacheInactiveUnloadSeconds = 1800;
    private int _flushIntervalSeconds = 300;   // 周期性落盘间隔（内存缓存 → 磁盘）

    /// <summary>会话从内存卸载时触发（供宿主回收该会话的队列锁等资源，防缓慢泄漏）。</summary>
    public event Action<string>? ChatUnloaded;

    private CancellationTokenSource? _daemonCts;

    // ---- 后台写队列：磁盘 I/O 移出全局锁（单写者线程，锁内只做内存操作） ----
    private readonly ConcurrentQueue<(string ChatId, string? Json)> _writeQueue = new();
    private readonly SemaphoreSlim _writeSignal = new(0, int.MaxValue);
    private readonly object _writerLock = new();
    private Task? _writerTask;
    private CancellationTokenSource? _writerCts;
    private volatile TaskCompletionSource<bool> _idle =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ContextManager(string dataDir, ILogSink log)
    {
        _historyDir = Path.Combine(dataDir, "chat", "history");
        _log = log;
    }

    /// <summary>确保写者线程运行（幂等）。</summary>
    private void EnsureWriter()
    {
        lock (_writerLock)
        {
            if (_writerTask is { IsCompleted: false }) return;
            _writerCts = new CancellationTokenSource();
            _writerTask = Task.Run(() => WriterLoopAsync(_writerCts.Token));
        }
    }

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            try { await _writeSignal.WaitAsync(ct); }
            catch (OperationCanceledException) { break; }

            while (_writeQueue.TryDequeue(out var item))
            {
                try
                {
                    Directory.CreateDirectory(_historyDir);
                    if (item.Json == null)
                        File.Delete(ContextFile(item.ChatId));
                    else
                        File.WriteAllText(ContextFile(item.ChatId), item.Json);
                }
                catch (Exception ex)
                {
                    _log.Error($"保存上下文失败 {item.ChatId}: {ex.Message}");
                    // 写失败时恢复脏标记，下一轮落盘会重试（保持原始语义）
                    lock (_cache) { _dirty[item.ChatId] = true; }
                }
            }
            CompleteIdle();
        }
    }

    /// <summary>完成本轮写入的"空闲"信号并武装下一轮。</summary>
    private void CompleteIdle()
    {
        var tcs = _idle;
        if (tcs.Task.IsCompleted) return;
        var fresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _idle, fresh, tcs) == tcs)
            tcs.TrySetResult(true);
    }

    /// <summary>等待队列中已入队的写入全部完成（供即时落盘与停机前冲刷）。
    /// 防丢唤醒协议：先捕获本轮 _idle 信号再唤醒写者——写者处理完一批后必定 CompleteIdle
    /// 完成"捕获到的"信号；若在唤醒后才读 _idle 字段，可能读到已换新的未完成信号而永久挂起。</summary>
    private async Task DrainAsync()
    {
        EnsureWriter();
        while (!_writeQueue.IsEmpty)
        {
            var idle = _idle;          // 先捕获，后唤醒（顺序不可颠倒）
            _writeSignal.Release();
            await idle.Task;
        }
    }

    public void ApplyConfig(AIChat.Core.Config.HostSettings s)
    {
        _defaultModel = s.DefaultModel;
        _defaultToolsCall = s.DefaultToolsCall;
        _corePrompt = s.CorePrompt;
        _maxUserMessages = s.MaxUserMessagesPerChat;
        _maxContextTokens = s.MaxContextTokens;
        _cacheInactiveUnloadSeconds = s.CacheInactiveUnloadSeconds;
        _flushIntervalSeconds = s.ContextFlushSeconds;

        // 核心提示词热更新：把已缓存的会话同步为新提示词（保留专属提示词）
        lock (_cache)
        {
            foreach (var kv in _cache)
            {
                if (SyncSystemPrompt(kv.Value)) _dirty[kv.Key] = true;
            }
        }
    }

    /// <summary>
    /// 把会话的 system 消息与当前核心提示词对齐：
    /// 专属提示词（CustomPrompt 字段）存在 → 专属提示词 + 最新核心提示词；否则仅核心提示词。
    /// （旧格式迁移与 LegacySystemContent 存档已移除——个人使用、大更清空历史，无兼容需求。）
    /// 返回是否发生修改。
    /// </summary>
    private bool SyncSystemPrompt(ChatContext ctx)
    {
        var sys = ctx.Messages.FirstOrDefault(m => m.Role == "system" && !IsSummaryEntry(m));
        if (sys == null)
        {
            ctx.Messages.Insert(0, new ChatEntry { Role = "system", Content = _corePrompt });
            return true;
        }

        var custom = ctx.CustomPrompt;
        var rebuilt = string.IsNullOrWhiteSpace(custom) ? _corePrompt : custom + "\n" + _corePrompt;
        if ((sys.Content as string) == rebuilt) return false;
        sys.Content = rebuilt;
        return true;
    }

    public void StartDaemon()
    {
        _daemonCts = new CancellationTokenSource();
        _ = Task.Run(() => DaemonLoopAsync(_daemonCts.Token));
    }

    private async Task DaemonLoopAsync(CancellationToken ct)
    {
        var lastFlush = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { break; }
            var now = DateTime.UtcNow;

            // 1) 周期性落盘：把内存中的脏上下文写入磁盘。
            //    消息只进内存缓存，避免每一条消息都写硬盘（大量 IO）；
            //    按 interval 批量落盘，防止进程异常退出时丢失上下文。
            if (_flushIntervalSeconds > 0 && (now - lastFlush).TotalSeconds >= _flushIntervalSeconds)
            {
                await FlushAllAsync();
                lastFlush = DateTime.UtcNow;
            }

            // 2) 不活跃卸载：长时间无对话的会话从内存卸载（落盘后移除），释放内存
            List<string> toUnload;
            await _gate.WaitAsync(ct);
            try
            {
                toUnload = _lastAccess
                    .Where(kv => (now - kv.Value).TotalSeconds >= _cacheInactiveUnloadSeconds)
                    .Select(kv => kv.Key).ToList();
            }
            finally { _gate.Release(); }

            foreach (var chatId in toUnload)
            {
                await _gate.WaitAsync(ct);
                try
                {
                    if (_dirty.TryGetValue(chatId, out var d) && d) EnqueueSaveLocked(chatId);
                    _cache.Remove(chatId);
                    _lastAccess.Remove(chatId);
                    _dirty.Remove(chatId);
                }
                finally { _gate.Release(); }
                try { ChatUnloaded?.Invoke(chatId); } catch { }
            }
        }
    }

    private string ContextFile(string chatId)
        => Path.Combine(_historyDir, SafePath.ForFile(chatId) + ".json");

    private void EnqueueSaveLocked(string chatId)
    {
        if (!_cache.TryGetValue(chatId, out var ctx)) return;
        EnsureWriter();
        var json = System.Text.Json.JsonSerializer.Serialize(ctx, Util.JsonFile.Pretty);
        _dirty[chatId] = false;
        _writeQueue.Enqueue((chatId, json));
    }

    private ChatContext? LoadFromDisk(string chatId)
    {
        try
        {
            if (!File.Exists(ContextFile(chatId))) return null;
            var json = File.ReadAllText(ContextFile(chatId));
            var ctx = System.Text.Json.JsonSerializer.Deserialize<ChatContext>(json);
            if (ctx != null) return ctx;
        }
        catch (Exception ex) { _log.Error($"加载上下文失败 {chatId}: {ex.Message}"); }
        return null;
    }

    /// <summary>模型选择与类型判定由宿主注入（v2 模型权限体系：按会话可见集 + 端口声明的类型）。</summary>
    public void SetModelProviders(Func<string, string, string> pickModel, Func<string, bool> isMultimodal)
    {
        _pickModel = pickModel;
        _isMultimodal = isMultimodal;
    }

    private string ChatModeOf(string model)
        => string.IsNullOrEmpty(model) ? "LLM" : (_isMultimodal(model) ? "MLLM" : "LLM");

    private ChatContext CreateDefault(string chatId)
    {
        var model = _pickModel(chatId, _defaultModel);
        var ctx = new ChatContext
        {
            ChatId = chatId,
            Model = model,
            ChatMode = ChatModeOf(model),
            ToolsCall = _defaultToolsCall,
        };
        ctx.Messages.Add(new ChatEntry { Role = "system", Content = _corePrompt });
        return ctx;
    }

    /// <summary>获取会话上下文（自动加载/新建）。</summary>
    public async Task<ChatContext> GetAsync(string chatId)
    {
        await _gate.WaitAsync();
        try
        {
            _lastAccess[chatId] = DateTime.UtcNow;
            if (_cache.TryGetValue(chatId, out var cached)) return cached;

            var loaded = LoadFromDisk(chatId) ?? CreateDefault(chatId);
            EnsureFields(loaded);
            var promptChanged = SyncSystemPrompt(loaded);   // 重启后自动同步新核心提示词
            _cache[chatId] = loaded;
            _dirty[chatId] = promptChanged;
            return loaded;
        }
        finally { _gate.Release(); }
    }

    private void EnsureFields(ChatContext ctx)
    {
        if (string.IsNullOrEmpty(ctx.Model)) ctx.Model = _pickModel(ctx.ChatId, _defaultModel);
        if (string.IsNullOrEmpty(ctx.ChatMode)) ctx.ChatMode = ChatModeOf(ctx.Model);
        if (ctx.Messages.Count == 0)
            ctx.Messages.Add(new ChatEntry { Role = "system", Content = _corePrompt });
    }

    /// <summary>思考模式自愈：移除历史中无 reasoning_content 的 assistant 消息
    /// （旧版本遗留；DeepSeek 思考模式要求回传，缺失会导致整个请求 400）。返回移除条数。</summary>
    public async Task<int> StripLegacyAssistantMessagesAsync(string chatId)
    {
        var ctx = await GetAsync(chatId);
        await _gate.WaitAsync();
        try
        {
            var removed = ctx.Messages.RemoveAll(m =>
                m.Role == "assistant" && string.IsNullOrEmpty(m.ReasoningContent) && m.ToolCalls == null);
            if (removed > 0) _dirty[chatId] = true;
            return removed;
        }
        finally { _gate.Release(); }
    }

    /// <summary>把消息写入上下文并触发修剪（被裁剪的旧消息直接丢弃，不做摘要）。
    /// reasoning：thinking 模式模型的思考内容（存储用于后续请求回传，不展示）。</summary>
    public async Task UpdateAsync(string chatId, string role, object content, string? reasoning = null)
    {
        var ctx = await GetAsync(chatId);
        await _gate.WaitAsync();
        try
        {
            var entry = new ChatEntry
            {
                Role = role,
                Content = SanitizeForStorage(content),
                ReasoningContent = string.IsNullOrEmpty(reasoning) ? null : reasoning,
            };
            ctx.Messages.Add(entry);
            Trim(ctx);
            _dirty[chatId] = true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>持久化前清洗：base64 内联图片替换为占位，防止历史文件膨胀。</summary>
    private static object SanitizeForStorage(object content)
    {
        if (content is not List<ContentPart> parts) return content;
        var changed = false;
        var result = new List<ContentPart>();
        foreach (var part in parts)
        {
            if (part.Type == "image_url" && part.ImageUrl?.Url.StartsWith("data:image/") == true)
            {
                result.Add(new ContentPart { Type = "text", Text = "[图片]" });
                changed = true;
            }
            else result.Add(part);
        }
        return changed ? result : content;
    }

    /// <summary>双约束修剪：用户消息条数 + 估算 token；system 消息永不裁剪。被裁剪的旧消息直接丢弃。</summary>
    private void Trim(ChatContext ctx)
    {
        while (true)
        {
            int userCount = ctx.Messages.Count(m => m.Role == "user");
            bool tokensOk = TokenEstimator.EstimateMessages(ctx.Messages) <= _maxContextTokens;
            if (userCount <= _maxUserMessages && tokensOk) break;

            int start = -1;
            for (int i = 0; i < ctx.Messages.Count; i++)
            {
                if (ctx.Messages[i].Role == "system") continue;
                start = i;
                break;
            }
            if (start < 0) break;

            int end = start + 1;
            if (ctx.Messages[start].Role == "user")
            {
                while (end < ctx.Messages.Count && ctx.Messages[end].Role == "assistant") end++;
            }
            ctx.Messages.RemoveRange(start, end - start);

            if (ctx.Messages.All(m => m.Role == "system")) break;
        }
    }

    // ---------------- 指令支持 ----------------

    public async Task<string> UpdateModelAsync(string chatId, string model)
    {
        var ctx = await GetAsync(chatId);
        string result;
        await _gate.WaitAsync();
        try
        {
            ctx.Model = model;
            ctx.ChatMode = ChatModeOf(model);
            EnqueueSaveLocked(chatId);   // 底层操作即时落盘：入队并等待写入完成
            result = $"模型已更新为: {model}";
        }
        finally { _gate.Release(); }
        await DrainAsync();
        return result;
    }

    public async Task<string> UpdateToolsCallAsync(string chatId, bool enable)
    {
        var ctx = await GetAsync(chatId);
        string result;
        await _gate.WaitAsync();
        try
        {
            ctx.ToolsCall = enable;
            EnqueueSaveLocked(chatId);
            result = $"工具调用已{(enable ? "启用" : "禁用")}";
        }
        finally { _gate.Release(); }
        await DrainAsync();
        return result;
    }

    private static bool IsSummaryEntry(ChatEntry m)
        => m.Role == "system" && (m.Content as string)?.StartsWith("【历史对话摘要】") == true;

    public async Task<string> SetCustomPromptAsync(string chatId, string? prompt)
    {
        var ctx = await GetAsync(chatId);
        string result;
        await _gate.WaitAsync();
        try
        {
            ctx.CustomPrompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();
            SyncSystemPrompt(ctx);   // 专属提示词与最新核心提示词拼接写回
            EnqueueSaveLocked(chatId);   // 底层操作即时落盘：入队并等待写入完成
            result = string.IsNullOrWhiteSpace(prompt) ? "专属提示词已删除" : "专属提示词已设置";
        }
        finally { _gate.Release(); }
        await DrainAsync();
        return result;
    }

    public string GetCustomPrompt(string chatId)
    {
        lock (_cache)
        {
            return _cache.TryGetValue(chatId, out var ctx) ? ctx.CustomPrompt ?? "" : "";
        }
    }

    public async Task ClearAsync(string chatId)
    {
        await _gate.WaitAsync();
        try
        {
            if (_cache.TryGetValue(chatId, out var ctx))
            {
                // 清理会话历史，但保留会话设置（专属提示词 / 模型 / 工具开关等），
                // 只重置消息列表并重新写入「专属提示词 + 核心提示词」的系统消息。
                ctx.Messages = new List<ChatEntry>();
                var rebuilt = string.IsNullOrWhiteSpace(ctx.CustomPrompt)
                    ? _corePrompt
                    : ctx.CustomPrompt + "\n" + _corePrompt;
                ctx.Messages.Add(new ChatEntry { Role = "system", Content = rebuilt });
                EnqueueSaveLocked(chatId);
            }
            else
            {
                // 缓存未命中（会话已卸载）：仅删除磁盘历史文件
                EnsureWriter();
                _writeQueue.Enqueue((chatId, (string?)null));
            }
            _lastAccess.Remove(chatId);
        }
        finally { _gate.Release(); }
        await DrainAsync();
    }

    public (int chats, int dirty) GetStatus()
    {
        lock (_cache)
        {
            return (_cache.Count, _dirty.Count(kv => kv.Value));
        }
    }

    public async Task FlushAllAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var chatId in _cache.Keys.Where(k => _dirty.TryGetValue(k, out var d) && d).ToList())
                EnqueueSaveLocked(chatId);
        }
        finally { _gate.Release(); }
        await DrainAsync();   // 落盘完成前不返回（停机前冲刷必须可靠）
    }

    public void Dispose()
    {
        _daemonCts?.Cancel();
        _daemonCts?.Dispose();
        try { _writerCts?.Cancel(); } catch { }
        try { _writerCts?.Dispose(); } catch { }
        _gate.Dispose();
    }
}
