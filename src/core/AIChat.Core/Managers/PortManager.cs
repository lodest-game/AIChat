using System.Text.Json.Nodes;
using AIChat.Core.Contracts;
using AIChat.Core.Plugins;
using AIChat.Core.Util;

namespace AIChat.Core.Managers;

/// <summary>
/// 端口管理器：客户端/服务端端口生命周期、监控重连、回复前缀路由、
/// 文件发送路由（IFileSender）、模型按「供应商-模型名」定向路由与按会话可见集过滤。
/// </summary>
public sealed class PortManager : IDisposable
{
    private readonly PluginRegistry _registry;
    private readonly ILogSink _log;
    private readonly string _dataDir;
    private readonly Dictionary<string, int> _modelInflight = new();
    private readonly SemaphoreSlim _modelGate = new(1, 1);
    private readonly List<Task> _monitors = new();
    private CancellationTokenSource? _cts;
    private int _reconnectIntervalSeconds = 10;
    private int _maxReconnectAttempts = 3;

    /// <summary>消息入口：客户端端口调用它把消息送入宿主管线。</summary>
    public Func<MessageData, Task>? MessageCallback { get; set; }

    public PortManager(PluginRegistry registry, ILogSink log, string dataDir)
    {
        _registry = registry;
        _log = log;
        _dataDir = dataDir;
    }

    public void ApplyConfig(AIChat.Core.Config.HostSettings s)
    {
        _reconnectIntervalSeconds = s.ReconnectInterval;
        _maxReconnectAttempts = s.MaxReconnectAttempts;
    }

    public async Task StartAllAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        foreach (var entry in _registry.Clients.ToList())
        {
            try
            {
                var context = new ClientStartContext
                {
                    Config = entry.Config,
                    Log = _log,
                    DataDir = _dataDir,
                    ConfigPath = entry.ConfigFile,
                    Token = _cts.Token,
                    MessageCallback = msg => MessageCallback?.Invoke(msg) ?? Task.CompletedTask,
                };
                await StartWithTimeout(entry.AsClient!.StartAsync(context), entry.Id);
                entry.IsConnected = true;
                _log.Info($"客户端端口已启动: {entry.Id}");
            }
            catch (Exception ex)
            {
                entry.IsConnected = false;
                _log.Error($"客户端端口启动失败 {entry.Id}: {ex.Message}");
            }
            _monitors.Add(MonitorClientAsync(entry));
        }

        foreach (var entry in _registry.Models.ToList())
        {
            try
            {
                var context = new ModelStartContext
                {
                    Config = entry.Config,
                    Log = _log,
                    DataDir = _dataDir,
                    ConfigPath = entry.ConfigFile,
                    Token = _cts.Token,
                };
                await StartWithTimeout(entry.AsModel!.StartAsync(context), entry.Id);
                entry.IsConnected = true;
                _log.Info($"服务端端口已启动: {entry.Id}（并发上限 {entry.MaxConcurrent}）");
            }
            catch (Exception ex)
            {
                entry.IsConnected = false;
                _log.Error($"服务端端口启动失败 {entry.Id}: {ex.Message}");
            }
            _monitors.Add(MonitorModelAsync(entry));
        }

        LogModelRegistry();
    }

    /// <summary>打印模型注册表（供应商前缀 + 类型 + 可用范围），便于管理员核对。</summary>
    private void LogModelRegistry()
    {
        var all = AllModels();
        if (all.Count == 0)
        {
            _log.Info("模型注册表: 无已声明模型（#模型列表 将提示配置）");
            return;
        }
        foreach (var m in all)
        {
            var scope = m.Global ? "全局" : $"会话[{string.Join(",", m.Chats)}]";
            _log.Info($"模型注册: {m.FullName}（{(m.IsMultimodal ? "识图" : "纯文本")} · {scope}）");
        }
    }

    /// <summary>端口启动超时保护：任何端口启动挂起都不能拖死整条启动/重载管线。</summary>
    private static async Task StartWithTimeout(Task startTask, string portId)
    {
        var completed = await Task.WhenAny(startTask, Task.Delay(TimeSpan.FromSeconds(60)));
        if (completed != startTask)
            throw new TimeoutException($"启动超时（60 秒，监控任务稍后会继续重连）");
        await startTask;   // 传播真实异常
    }

    // ---------------- 监控与重连（单一监控任务，不泄漏不放弃） ----------------

    private async Task MonitorClientAsync(PortEntry entry)
    {
        var client = entry.AsClient!;
        while (_cts is { IsCancellationRequested: false })
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token); }
            catch (OperationCanceledException) { break; }

            try
            {
                if (await client.IsConnectedAsync()) { entry.IsConnected = true; continue; }
            }
            catch { /* 探测失败按断线处理 */ }

            entry.IsConnected = false;
            _log.Warn($"客户端端口 {entry.Id} 连接断开，尝试重连...");
            await ReconnectAsync(entry, isClient: true);
        }
    }

    private async Task MonitorModelAsync(PortEntry entry)
    {
        var model = entry.AsModel!;
        while (_cts is { IsCancellationRequested: false })
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token); }
            catch (OperationCanceledException) { break; }

            try
            {
                if (await model.IsConnectedAsync()) { entry.IsConnected = true; continue; }
            }
            catch { }

            entry.IsConnected = false;
            _log.Warn($"服务端端口 {entry.Id} 连接断开，尝试重连...");
            await ReconnectAsync(entry, isClient: false);
        }
    }

    private async Task ReconnectAsync(PortEntry entry, bool isClient)
    {
        for (int attempt = 1; attempt <= _maxReconnectAttempts; attempt++)
        {
            try
            {
                if (isClient)
                {
                    var context = new ClientStartContext
                    {
                        Config = entry.Config, Log = _log, DataDir = _dataDir,
                        ConfigPath = entry.ConfigFile,
                        Token = _cts?.Token ?? CancellationToken.None,
                        MessageCallback = msg => MessageCallback?.Invoke(msg) ?? Task.CompletedTask,
                    };
                    await entry.AsClient!.StartAsync(context);
                }
                else
                {
                    var context = new ModelStartContext
                    {
                        Config = entry.Config, Log = _log, DataDir = _dataDir,
                        ConfigPath = entry.ConfigFile,
                        Token = _cts?.Token ?? CancellationToken.None,
                    };
                    await entry.AsModel!.StartAsync(context);
                }
                entry.IsConnected = true;
                _log.Info($"端口 {entry.Id} 重连成功 (第{attempt}次)");
                return;
            }
            catch (Exception ex)
            {
                _log.Error($"端口 {entry.Id} 重连失败 (第{attempt}次): {ex.Message}");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(_reconnectIntervalSeconds), _cts?.Token ?? CancellationToken.None); }
            catch (OperationCanceledException) { return; }
        }
        _log.Error($"端口 {entry.Id} 重连失败（已达 {_maxReconnectAttempts} 次），将在下个监控周期继续尝试");
    }

    // ---------------- 回复路由（按平台前缀） ----------------

    public async Task SendResponseAsync(ResponseData response)
    {
        var platform = ChatId.PlatformOf(response.ChatId);
        bool anyDeclared = _registry.Clients.Any(c =>
            c.AsClient!.PlatformPrefixes.Count > 0);
        var tasks = new List<Task>();
        foreach (var entry in _registry.Clients.ToList())
        {
            if (!entry.IsConnected) continue;
            var prefixes = entry.AsClient!.PlatformPrefixes;
            if (prefixes.Count > 0 && platform != null && !prefixes.Contains(platform)) continue;
            tasks.Add(SendToClientSafeAsync(entry.AsClient, response));
        }
        if (anyDeclared && platform != null && tasks.Count == 0)
            _log.Warn($"没有客户端端口处理平台 [{platform}] 的回复: {response.ChatId}");
        if (tasks.Count > 0) await Task.WhenAll(tasks);
    }

    private async Task SendToClientSafeAsync(IClient client, ResponseData response)
    {
        try { await client.SendMessageAsync(response); }
        catch (Exception ex) { _log.Error($"发送回复失败 {client.Id}: {ex.Message}"); }
    }

    // ---------------- 文件发送路由（按平台前缀 + IFileSender 能力） ----------------

    public async Task<string> SendFileAsync(string chatId, string filePath, string fileName)
    {
        var platform = ChatId.PlatformOf(chatId);
        foreach (var entry in _registry.Clients.ToList())
        {
            if (!entry.IsConnected) continue;
            if (entry.Instance is not IFileSender sender) continue;
            var prefixes = entry.AsClient!.PlatformPrefixes;
            if (prefixes.Count > 0 && platform != null && !prefixes.Contains(platform)) continue;
            try
            {
                return await sender.SendFileAsync(chatId, filePath, fileName);
            }
            catch (Exception ex)
            {
                _log.Error($"发送文件失败 {entry.Id}: {ex.Message}");
                return $"【上传失败】客户端 {entry.Id} 异常: {ex.Message}";
            }
        }
        return $"【上传失败】没有可用的文件发送客户端（平台 {platform ?? "未知"}）：请安装并启用支持文件发送的客户端端口（IFileSender）。";
    }

    // ---------------- 模型注册表（供应商前缀 + 类型 + 可用范围） ----------------

    /// <summary>模型信息：全名 =「供应商-模型名」（"-" 串联），路由按 (端口, 裸名)。</summary>
    public sealed class ModelInfo
    {
        public required string FullName { get; init; }
        public required string BareName { get; init; }
        public required string Supplier { get; init; }
        public required bool IsMultimodal { get; init; }
        public required bool Global { get; init; }
        public required IReadOnlyList<string> Chats { get; init; }
        /// <summary>承载该模型的端口条目（宿主内部路由使用）。</summary>
        public required PortEntry Port { get; init; }
    }

    /// <summary>当前已连接服务端端口声明的全部模型（按端口注册顺序）。</summary>
    public IReadOnlyList<ModelInfo> AllModels()
    {
        var result = new List<ModelInfo>();
        lock (_modelGate)
        {
            foreach (var entry in _registry.Models.ToList())
            {
                if (!entry.IsConnected || entry.AsModel == null) continue;
                var model = entry.AsModel;
                var supplier = SafeSupplier(model, entry.Id);
                var declared = model.DeclaredModels;
                if (declared is { Count: > 0 })
                {
                    foreach (var d in declared)
                    {
                        result.Add(new ModelInfo
                        {
                            FullName = $"{supplier}-{d.Name}",
                            BareName = d.Name,
                            Supplier = supplier,
                            IsMultimodal = d.IsMultimodal,
                            Global = d.Global,
                            Chats = d.Chats,
                            Port = entry,
                        });
                    }
                    continue;
                }
                // 兜底：未声明 → 非 "*" 的接受名视为「全局纯文本」；含 "*" 不枚举（全局放行）
                foreach (var name in model.AcceptsModels)
                {
                    if (name == "*") continue;
                    result.Add(new ModelInfo
                    {
                        FullName = $"{supplier}-{name}",
                        BareName = name,
                        Supplier = supplier,
                        IsMultimodal = false,
                        Global = true,
                        Chats = Array.Empty<string>(),
                        Port = entry,
                    });
                }
            }
        }
        return result;
    }

    private static string SafeSupplier(IModel model, string portId)
    {
        var s = model.Supplier?.Trim();
        return string.IsNullOrEmpty(s) ? portId : s;
    }

    /// <summary>该会话可见的模型集合 = 全局模型 ∪ 命中该会话白名单的模型。</summary>
    public IReadOnlyList<ModelInfo> ModelsForChat(string chatId)
        => AllModels().Where(m => m.Global || m.Chats.Contains(chatId)).ToList();

    /// <summary>
    /// 把用户输入解析为模型全名：全名精确命中 → 直接命中；
    /// 裸名在所有模型中唯一 → 命中；歧义或无匹配 → null（调用方提示）。
    /// </summary>
    public ModelInfo? ResolveModel(string input)
    {
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0) return null;
        var all = AllModels();
        var exact = all.FirstOrDefault(m => m.FullName == trimmed);
        if (exact != null) return exact;
        var byBare = all.Where(m => m.BareName == trimmed).ToList();
        return byBare.Count == 1 ? byBare[0] : null;
    }

    /// <summary>模型全名对应的模型是否识图（未知按纯文本处理）。</summary>
    public bool IsMultimodal(string fullName)
        => AllModels().Any(m => m.FullName == fullName && m.IsMultimodal);

    // ---------------- 模型路由（供应商-模型名定向 + 并发容量） ----------------

    public async Task<ModelResponseData?> SendToModelAsync(ModelRequestData request)
    {
        var requestedModel = request.SessionData["model"]?.GetValue<string>();
        ModelInfo? info = requestedModel != null ? ResolveModel(requestedModel) : null;
        if (info == null)
        {
            _log.Warn($"没有可用模型服务处理模型 [{requestedModel ?? "<空>"}]");
            return null;
        }

        var selected = info.Port;
        await _modelGate.WaitAsync();
        try
        {
            _modelInflight.TryGetValue(selected.Id, out var n);
            if (n >= selected.MaxConcurrent)
            {
                _log.Warn($"模型服务 {selected.Id} 并发已满（{selected.MaxConcurrent}），请求被拒绝");
                return null;
            }
            _modelInflight[selected.Id] = n + 1;
        }
        finally { _modelGate.Release(); }

        try
        {
            // 内部转译：SessionData 中的模型名换成裸名后再发给端口（供应商 API 只认裸名）
            var clone = (JsonObject)request.SessionData.DeepClone();
            clone["model"] = info.BareName;
            var translated = new ModelRequestData
            {
                ChatId = request.ChatId,
                SessionData = clone,
                Timestamp = request.Timestamp,
            };
            return await selected.AsModel!.SendRequestAsync(translated);
        }
        finally
        {
            await _modelGate.WaitAsync();
            try { _modelInflight[selected.Id]--; }
            finally { _modelGate.Release(); }
        }
    }

    public async Task StopAllAsync()
    {
        _cts?.Cancel();
        foreach (var entry in _registry.Clients.ToList())
        {
            try { await entry.AsClient!.StopAsync(); } catch { }
            entry.IsConnected = false;
        }
        foreach (var entry in _registry.Models.ToList())
        {
            try { await entry.AsModel!.StopAsync(); } catch { }
            entry.IsConnected = false;
        }
        try { await Task.WhenAll(_monitors); } catch { }
        _monitors.Clear();
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => _cts?.Dispose();
}
