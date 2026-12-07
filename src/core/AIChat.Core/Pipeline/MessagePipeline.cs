using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AIChat.Core.Contracts;
using AIChat.Core.Managers;
using AIChat.Core.Util;

namespace AIChat.Core.Pipeline;

/// <summary>
/// 消息管线：单条消息从进入到回复的完整处理流程
/// （记忆记录 → 指令 → 上下文更新 → 模型调用 → 工具循环 → 回复），
/// 从 AgentHost 中独立出来，宿主只负责生命周期与装配。
/// 每会话一把队列锁保证消息有序处理。
/// </summary>
internal sealed class MessagePipeline
{
    private readonly ContextManager _context;
    private readonly SessionManager _sessions;
    private readonly ToolManager _tools;
    private readonly PortManager _ports;
    private readonly ImageManager _images;
    private readonly MemoryStore _memory;
    private readonly EssentialsManager _essentials;
    private readonly IHostServices _hostServices;
    private readonly ILogSink _log;
    private readonly Func<ResponseData, Task> _sendResponse;
    // 无模型提示节流：每会话 10 分钟最多提示一次
    private readonly Dictionary<string, DateTime> _lastNoModelNotice = new();

    // 运行设置（宿主 ApplySettings 时同步）
    private int _maxTokens = 64000;
    private double _temperature = 0.7;
    private bool _stream;
    private bool _progressVisible;
    private int _maxToolRounds = 10;
    private bool _concurrentSameChat;
    private string _defaultModel = "local_model";

    // 每会话队列锁（串行模式；会话不活跃卸载后由宿主经 OnChatUnloaded 回收）
    private readonly Dictionary<string, SemaphoreSlim> _chatLocks = new();
    private readonly object _lockObj = new();

    // 并发模式会话状态：在途请求计数 + 排水窗口（修改上下文的指令先等待在途请求结束）
    private sealed class ChatState
    {
        public int InFlight;
        public bool Draining;
        public TaskCompletionSource<bool> DrainDone =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly Dictionary<string, ChatState> _chatStates = new();
    private readonly object _stateLock = new();

    public MessagePipeline(
        ContextManager context, SessionManager sessions, ToolManager tools, PortManager ports,
        ImageManager images, MemoryStore memory, EssentialsManager essentials,
        IHostServices hostServices, ILogSink log,
        Func<ResponseData, Task> sendResponse)
    {
        _context = context;
        _sessions = sessions;
        _tools = tools;
        _ports = ports;
        _images = images;
        _memory = memory;
        _essentials = essentials;
        _hostServices = hostServices;
        _log = log;
        _sendResponse = sendResponse;
    }

    public void UpdateSettings(int maxTokens, double temperature, bool stream, bool progressVisible,
        int maxToolRounds, bool concurrentSameChat, string defaultModel)
    {
        _maxTokens = maxTokens;
        _temperature = temperature;
        _stream = stream;
        _progressVisible = progressVisible;
        _maxToolRounds = maxToolRounds;
        _concurrentSameChat = concurrentSameChat;
        _defaultModel = defaultModel;
    }

    // ---------------- 入口 ----------------

    public Task SubmitAsync(MessageData msg)
    {
        if (string.IsNullOrEmpty(msg.ChatId)) return Task.CompletedTask;
        if (!_concurrentSameChat)
        {
            // 串行模式：每会话一把队列锁，严格保序
            var sem = GetChatLock(msg.ChatId);
            return Task.Run(async () =>
            {
                await sem.WaitAsync();
                try { await ProcessAsync(msg); }
                catch (Exception ex)
                {
                    _log.Error($"消息处理异常 {msg.ChatId}: {ex.Message}");
                    await SendFriendlyErrorAsync(msg.ChatId, ex.Message);
                }
                finally { sem.Release(); }
            });
        }
        // 并发模式：普通请求基于快照并发执行；续答请求必须严格串行（分层链条顺序敏感）——
        // 先排水（等待在途回合结束），再持每会话锁独占处理，期间新消息排队
        return Task.Run(() => ProcessParallelAsync(msg));
    }

    private async Task ProcessParallelAsync(MessageData msg)
    {
        var state = GetChatState(msg.ChatId);
        try
        {
            if (msg.IsContinuation)
            {
                // 续答回合：排水 + 独占（与其它续答回合互斥、等待在途普通回合结束）
                var sem = GetChatLock(msg.ChatId);
                _log.Debug($"续答回合排队 {msg.ChatId}: 等待会话锁");
                await sem.WaitAsync();
                try
                {
                    _log.Debug($"续答回合 {msg.ChatId}: 已持锁，开始排水");
                    await DrainChatAsync(state);
                    _log.Debug($"续答回合 {msg.ChatId}: 排水完成，进入核心循环");
                    try { await CoreLoopAsync(msg); }
                    finally { EndDrain(state); }
                }
                finally { sem.Release(); }
                return;
            }

            await WaitDrainWindowAsync(state);          // 指令执行/排水窗口期间，新消息排队
            var handled = await PreambleAsync(msg, state);  // 回显/预取/指令/上下文更新（快操作）
            if (handled) return;

            await EnterInFlightAsync(state);            // 核心阶段计入在途
            try { await CoreLoopAsync(msg); }
            finally { LeaveInFlight(state); }
        }
        catch (Exception ex)
        {
            _log.Error($"消息处理异常 {msg.ChatId}: {ex.Message}");
            await SendFriendlyErrorAsync(msg.ChatId, ex.Message);
        }
    }

    // ---------------- 并发模式辅助 ----------------

    private ChatState GetChatState(string chatId)
    {
        lock (_stateLock)
        {
            if (!_chatStates.TryGetValue(chatId, out var s))
                _chatStates[chatId] = s = new ChatState();
            return s;
        }
    }

    private async Task WaitDrainWindowAsync(ChatState state)
    {
        while (true)
        {
            Task wait;
            lock (_stateLock)
            {
                if (!state.Draining) return;
                wait = state.DrainDone.Task;
            }
            await wait;
        }
    }

    private async Task EnterInFlightAsync(ChatState state)
    {
        while (true)
        {
            Task wait;
            lock (_stateLock)
            {
                if (!state.Draining)
                {
                    state.InFlight++;
                    return;
                }
                wait = state.DrainDone.Task;
            }
            await wait;
        }
    }

    private void LeaveInFlight(ChatState state)
    {
        lock (_stateLock)
        {
            state.InFlight--;
            if (state.InFlight == 0 && state.Draining)
            {
                state.DrainDone.TrySetResult(true);
                state.DrainDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private async Task DrainChatAsync(ChatState state)
    {
        Task wait;
        lock (_stateLock)
        {
            state.Draining = true;
            wait = state.InFlight == 0 ? Task.CompletedTask : state.DrainDone.Task;
        }
        await wait;
    }

    private void EndDrain(ChatState state)
    {
        lock (_stateLock)
        {
            state.Draining = false;
            if (state.DrainDone.Task.IsCompleted)
                state.DrainDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>回收已卸载会话的队列锁：仅当锁完全空闲（无持有者）时移除并释放。</summary>
    public void OnChatUnloaded(string chatId)
    {
        lock (_lockObj)
        {
            if (_chatLocks.TryGetValue(chatId, out var sem) && sem.Wait(0))
            {
                _chatLocks.Remove(chatId);
                sem.Dispose();
            }
        }
        lock (_stateLock)
        {
            if (_chatStates.TryGetValue(chatId, out var s) && s.InFlight == 0 && !s.Draining)
                _chatStates.Remove(chatId);
        }
    }

    /// <summary>释放全部队列锁（宿主退出时调用）。</summary>
    public void DisposeLocks()
    {
        lock (_lockObj)
        {
            foreach (var sem in _chatLocks.Values) sem.Dispose();
            _chatLocks.Clear();
        }
    }

    private SemaphoreSlim GetChatLock(string chatId)
    {
        lock (_lockObj)
        {
            if (!_chatLocks.TryGetValue(chatId, out var sem))
                _chatLocks[chatId] = sem = new SemaphoreSlim(1, 1);
            return sem;
        }
    }

    // ---------------- 管线主体 ----------------

    /// <summary>串行模式入口：前导阶段 + 核心循环（与并发模式共用两个阶段）。</summary>
    private async Task ProcessAsync(MessageData msg)
    {
        var handled = await PreambleAsync(msg, null);
        if (handled) return;
        await CoreLoopAsync(msg);
    }

    /// <summary>
    /// 前导阶段（快操作）：回显回写 → 图片预取 → 长期记忆 → 指令 → 用户消息入上下文。
    /// 并发模式下，修改上下文的指令会先"排水"在途请求再执行。返回是否已处理完毕。
    /// </summary>
    private async Task<bool> PreambleAsync(MessageData msg, ChatState? state)
    {
        if (msg.IsContinuation)
        {
            // 续答请求：跳过 用户录入/长期记忆/指令/回显，直达核心循环。
            // 快照由续答入口转交（含工具调用/结果/思考块）；续答指令只在快照内注入，不写持久上下文。
            return false;
        }

        if (msg.Role == "assistant")
        {
            // AI 回复回写上下文
            var content = msg.Content is IEnumerable<ContentPart> parts
                ? (object)parts.ToList()
                : msg.Content is string s ? s : msg.Content?.ToString() ?? "";
            await _context.UpdateAsync(msg.ChatId, "assistant", content);
            return true;
        }

        await _images.PrefetchAsync(msg);
        // 长期记忆：仅在 RAG 工具（memory_search/memory_stats）被该会话启用时记录
        if (IsMemoryEnabledForChat(msg.ChatId))
        {
            _memory.Record(msg);
            await _tools.NotifyMessageAsync(msg);   // RAG 语义索引等观察者
        }

        // 指令：并发模式下修改上下文/系统的指令先排水（等待在途请求结束），避免清理与半成品回复打架
        bool drained = false;
        if (_concurrentSameChat && state != null && EssentialsManager.IsMutatingCommand(msg))
        {
            await DrainChatAsync(state);
            drained = true;
        }
        var commandResult = await _essentials.ExecuteAsync(msg);
        if (drained) EndDrain(state!);
        if (commandResult != null)
        {
            await _sendResponse(commandResult);
            return true;
        }

        // 记录上下文（含修剪与摘要）
        // 防御：仅接受字符串/分段列表，异常类型转文本，避免不可序列化对象进入历史
        var entryContent = msg.Content switch
        {
            IEnumerable<ContentPart> p => (object)p.ToList(),
            string s => s,
            null => "",
            _ => msg.Content.ToString() ?? "",
        };
        await _context.UpdateAsync(msg.ChatId, "user", entryContent);

        if (!msg.IsRespond) return true;
        return false;
    }

    /// <summary>核心阶段（长操作）：会话快照 → 模型与工具循环 → 回复 → 记录。</summary>
    private async Task CoreLoopAsync(MessageData msg)
    {
        // 构建会话快照并调用模型
        var ctx = await _context.GetAsync(msg.ChatId);

        // v2 模型可见性：本会话无可见模型 → 节流提示；当前模型不可见 → 自动切换可见集第一个并注明
        var visibleModels = _ports.ModelsForChat(msg.ChatId);
        if (visibleModels.Count == 0)
        {
            await NotifyNoModelAsync(msg.ChatId);
            return;
        }
        string? modelNote = null;
        if (!visibleModels.Any(m => m.FullName == ctx.Model))
        {
            var fallback = visibleModels[0].FullName;
            await _context.UpdateModelAsync(msg.ChatId, fallback);
            modelNote = $"（模型不可用，已自动切换到 {fallback}）";
            ctx = await _context.GetAsync(msg.ChatId);
        }

        // 纯文本模型收到"纯图片"消息：明确告知而非报错（此前图片被剥除后请求为空，触发通用失败话术）。
        // 图片+文字的消息不受影响：正常按文字回答（图片仅被忽略）。
        if (ctx.ChatMode == "LLM"
            && ctx.Messages.LastOrDefault(m => m.Role == "user")?.Content is List<ContentPart> userParts
            && userParts.Any(p => p.Type == "image_url")
            && !userParts.Any(p => p.Type == "text" && !string.IsNullOrWhiteSpace(p.Text)))
        {
            await _sendResponse(new ResponseData
            {
                ChatId = msg.ChatId,
                Content = "当前会话用的是纯文本模型，看不了图片（图片已被忽略）。如需识图，请先用 #模型更换 切换到识图模型，再把图片发一次。",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            });
            return;
        }

        var sessionData = msg.IsContinuation && msg.ContinuationSnapshot != null
            ? await BuildContinuationSessionData(msg)
            : await BuildSessionDataAsync(ctx);
        var session = await _sessions.CreateAsync(msg.ChatId, sessionData);
        if (session == null)
        {
            await SendFriendlyErrorAsync(msg.ChatId, "无法创建会话缓存");
            return;
        }

        ModelResponseData? response = null;
        int rounds = 0;
        bool reasoningStripped = false;
        try
        {
            while (true)
            {
                var request = new ModelRequestData
                {
                    ChatId = msg.ChatId,
                    SessionData = RepairToolMessages((JsonObject)session.Data.DeepClone()),
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                };
                response = await _ports.SendToModelAsync(request);
                // 思考模式自愈：DeepSeek 提示历史存在无 reasoning_content 的旧消息 →
                // 清理旧历史、重建会话快照并重试一次（旧版本遗留数据不参与请求后即可通过）
                if (response is { FailureHint: "reasoning_required" } && !reasoningStripped)
                {
                    reasoningStripped = true;
                    _log.Info($"思考模式会话清理旧历史后重试: {msg.ChatId}");
                    await _context.StripLegacyAssistantMessagesAsync(msg.ChatId);
                    ctx = await _context.GetAsync(msg.ChatId);
                    session.Data = await BuildSessionDataAsync(ctx);
                    continue;
                }
                if (response != null && response.ToolCalls.Count > 0)
                    _log.Debug($"模型工具调用: [{string.Join(" | ", response.ToolCalls.Select(c => $"{c.Id}:{c.Function.Name}"))}]");
                if (response == null) break;
                if (response.ToolCalls.Count == 0) break;
                if (rounds >= _maxToolRounds)
                {
                    // 达到轮次上限：不再执行工具，发一次「禁止工具」的最终请求，让模型基于已有信息总结作答。
                    // （保留上限是为了防无限循环烧 token；撞上限时给总结机会而不是粗暴失败）
                    var finalRequest = new ModelRequestData
                    {
                        ChatId = msg.ChatId,
                        SessionData = RepairToolMessages((JsonObject)session.Data.DeepClone()),
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                    };
                    finalRequest.SessionData.Remove("tools");
                    var finalResp = await _ports.SendToModelAsync(finalRequest);
                    if (finalResp != null && !string.IsNullOrWhiteSpace(finalResp.Content))
                    {
                        response = new ModelResponseData { Content = finalResp.Content, ReasoningContent = finalResp.ReasoningContent };
                    }
                    else
                    {
                        response = new ModelResponseData
                        {
                            Content = string.IsNullOrWhiteSpace(response.Content)
                                ? $"任务未能完成：工具调用已达到上限 {_maxToolRounds} 轮。请换个更聚焦的提问，或让我稍后继续。"
                                : response.Content,
                        };
                    }
                    break;
                }

            rounds++;
            var assistantMessage = new ChatEntry
            {
                Role = "assistant",
                Content = null,
                ToolCalls = response.ToolCalls,
                ReasoningContent = string.IsNullOrEmpty(response.ReasoningContent) ? null : response.ReasoningContent,
            };
            await _sessions.AddToolCallMessageAsync(session.SessionId, assistantMessage);

            // 过程可见：把本轮 AI 的决策与工具选择发送给用户（不写入上下文）
            if (_progressVisible)
            {
                var thought = response.Content ?? "";
                var toolNames = string.Join("、", response.ToolCalls.Select(c => c.Function.Name));
                var progress = string.IsNullOrWhiteSpace(thought)
                    ? $"🔧 第 {rounds} 轮：AI 决定调用工具 {toolNames}"
                    : $"💭 第 {rounds} 轮 AI 思考：{Trim(thought, 200)}\n🔧 决定调用工具：{toolNames}";
                await _sendResponse(new ResponseData
                {
                    ChatId = msg.ChatId,
                    Content = "⚙️ [过程] " + progress,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                });
            }

            var results = new List<ToolCallResult>();
            foreach (var call in response.ToolCalls)
            {
                Dictionary<string, JsonElement> args = new();
                try
                {
                    var node = JsonNode.Parse(call.Function.Arguments);
                    if (node is JsonObject obj)
                    {
                        args = obj.ToDictionary(
                            kv => kv.Key,
                            kv => JsonDocument.Parse(kv.Value?.ToJsonString() ?? "null").RootElement.Clone());
                    }
                }
                catch { args = new(); }

                // 执行层拦截：image_read 仅识图（MLLM）会话可用。
                // tools 列表已按模式过滤，但模型可能幻觉调用不在列表中的工具，这里兜底拒绝。
                if (call.Function.Name == "image_read" && ctx.ChatMode != "MLLM")
                {
                    results.Add(new ToolCallResult
                    {
                        ToolCallId = call.Id,
                        Name = call.Function.Name,
                        Content = "image_read 工具仅识图（MLLM）会话可用，当前会话为纯文本模式，无法读取图片。",
                        Success = false,
                    });
                    continue;
                }

                var result = await _tools.ExecuteAsync(new ToolCallRequest
                {
                    ToolCallId = call.Id,
                    Name = call.Function.Name,
                    Arguments = args,
                    ChatId = msg.ChatId,
                    SessionId = session.SessionId,
                    Host = _hostServices,
                });
                // 脱敏：工具结果中的已知密钥替换为 [已脱敏]，防止泄露到模型与聊天
                var safeResult = new ToolCallResult
                {
                    ToolCallId = result.ToolCallId,
                    Name = result.Name,
                    Content = SecretRedactor.Redact(result.Content),
                    Success = result.Success,
                    ImageUrl = result.ImageUrl,   // 附带图片（如 image_read 的读取结果）原样传递
                };
                results.Add(safeResult);

                if (_progressVisible)
                {
                    var snippet = Trim(safeResult.Content, 300);
                    await _sendResponse(new ResponseData
                    {
                        ChatId = msg.ChatId,
                        Content = $"⚙️ [过程] ✅ 工具 {safeResult.Name} 返回：{snippet}",
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                    });
                }
            }
            await _sessions.AddToolResultsAsync(session.SessionId, results);
        }
        }
        finally
        {
            // 会话必定移除（Active 标记保证运行期间不被超时回收；finally 保证异常路径也不泄漏）
            await _sessions.RemoveAsync(session.SessionId);
        }

        if (response == null)
        {
            await SendFriendlyErrorAsync(msg.ChatId, "模型服务调用失败（网络异常或服务端端口未连接，请稍后重试；详细原因见「运行日志」）");
            return;
        }

        var text = SecretRedactor.Redact(FilterThinking(response.Content ?? ""));
        // 续答回合空回复 = 链条自然终止（不发送兜底话术）
        if (msg.IsContinuation && string.IsNullOrWhiteSpace(text)) return;
        if (string.IsNullOrWhiteSpace(text)) text = "[抱歉，群聊太过抽象，响应失败啦]";
        // 自动切换模型提示放在空回复兜底之后：确保正文兜底先生效，提示只作前缀
        if (modelNote != null) text = modelNote + "\n" + text;

        var reply = new ResponseData
        {
            ChatId = msg.ChatId,
            Content = text,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        };
        // 注意：SendResponseAsync 内部已触发 ResponseSent，这里不得重复触发（曾导致聊天页重复回复）
        await _sendResponse(reply);
        // thinking 模式：把 reasoning_content 一并存入历史，后续请求需原样回传（DeepSeek 400 约束）
        await _context.UpdateAsync(msg.ChatId, "assistant", text, response.ReasoningContent);
        if (IsMemoryEnabledForChat(msg.ChatId))
            _memory.RecordMessage(msg.ChatId, "assistant", text);
    }

    /// <summary>无可用模型时的系统提示（每会话 10 分钟节流，不调用模型）。</summary>
    private async Task NotifyNoModelAsync(string chatId)
    {
        var now = DateTime.UtcNow;
        lock (_lastNoModelNotice)
        {
            if (_lastNoModelNotice.TryGetValue(chatId, out var last) && (now - last).TotalMinutes < 10) return;
            _lastNoModelNotice[chatId] = now;
        }
        await _sendResponse(new ResponseData
        {
            ChatId = chatId,
            Content = "当前会话没有可用模型：管理员未配置全局模型、也未授权本会话。请联系管理员配置后重试。",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
    }

    /// <summary>
    /// 友好错误回复：把技术性失败原因脱敏后交给 AI 用自然语气转述
    /// （只描述失败、不诊断、不编造）；模型不可用时退回通用话术。
    /// </summary>
    private async Task SendFriendlyErrorAsync(string chatId, string technicalDetail)
    {
        var safeDetail = SanitizeErrorDetail(technicalDetail);
        string? friendly = null;
        var errorModel = _ports.ResolveModel(_defaultModel)?.FullName
            ?? _ports.AllModels().FirstOrDefault()?.FullName;
        if (errorModel != null)
        {
            try
            {
            var data = new JsonObject
            {
                ["model"] = errorModel,
                ["messages"] = new JsonArray(
                    new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = "你是错误转述助手：把下面的技术性失败原因用自然、友好、简短的语气转述给用户。只描述失败本身，不要诊断、不要编造原因、不要复述技术细节。",
                    },
                    new JsonObject { ["role"] = "user", ["content"] = $"用户请求处理失败，原因：{safeDetail}" }),
                ["max_tokens"] = 300,
                ["temperature"] = 0.3,
                ["stream"] = false,
            };
            var resp = await _ports.SendToModelAsync(new ModelRequestData
            {
                ChatId = chatId,
                SessionData = data,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            });
            if (resp != null && !string.IsNullOrWhiteSpace(resp.Content))
                friendly = SecretRedactor.Redact(FilterThinking(resp.Content));
            }
            catch { /* AI 转述失败则用通用话术 */ }
        }

        var text = string.IsNullOrWhiteSpace(friendly)
            ? "抱歉，刚才的处理出了点问题，请稍后再试。"
            : friendly;
        await _sendResponse(new ResponseData
        {
            ChatId = chatId,
            Content = text,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
    }

    /// <summary>错误详情脱敏：密钥替换 + 路径/异常类型噪音清除（再转述给 AI，避免内部信息外发）。</summary>
    private static string SanitizeErrorDetail(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return "未知错误";
        var s = SecretRedactor.Redact(detail);
        s = Regex.Replace(s, @"[A-Za-z]:\\[^\s，。]*|/home/[^\s，。]*|/root/[^\s，。]*", "<本地路径>");
        s = Regex.Replace(s, @"System\.[A-Za-z0-9.]+Exception", "内部异常");
        if (s.Length > 200) s = s[..200] + "…";
        return s;
    }

    private bool IsMemoryEnabledForChat(string chatId)
        => _tools.ToolsForChat(chatId).Any(t => t.Id is "memory_search" or "memory_stats");

    private static string Trim(string s, int max) => s.Length > max ? s[..max] + "…" : s;

    // ---------------- 会话请求体构建 ----------------

    /// <summary>注意力段（无自指标签——"当前请求："标签必须落在真实消息上，否则模型会把指令段误认为被标记对象）。</summary>
    private const string CurrentRequestPrefix = "请优先关注并回应当前请求。历史对话仅作为背景信息参考。";

    /// <summary>防双答段（引用"下文标注为【当前请求】的那条消息"）。</summary>
    private const string CurrentRequestSoloPrefix = "请只回应下文标注为【当前请求】的那条消息；背景中的其他消息不要逐条回应（除非与当前问题直接相关）。";

    /// <summary>当前请求标记：直接落在真实消息内容上（与上两段指令解耦，消除歧义）。</summary>
    private const string CurrentRequestMarker = "【当前请求】";

    /// <summary>
    /// 请求自愈：任何来源（模型返回畸形 tool_calls、历史脏数据、注入顺序异常）导致的
    /// "assistant tool_calls 缺少配对 tool 消息"都会被修复——缺配的 tool_calls 会被移除，
    /// 内容也空的 assistant 消息整条删除。保证发往模型的请求永远满足
    /// "tool_calls 必须紧跟 tool 结果"的 API 契约，杜绝 400 insufficient tool messages。
    /// </summary>
    private static JsonObject RepairToolMessages(JsonObject sessionData)
    {
        if (sessionData["messages"] is not JsonArray messages) return sessionData;
        for (int i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject m || m["role"]?.GetValue<string>() != "assistant"
                || m["tool_calls"] is not JsonArray calls || calls.Count == 0)
                continue;

            var wanted = new HashSet<string>();
            foreach (var c in calls)
                if (c is JsonObject co && (co["id"]?.GetValue<string>() ?? "") is { Length: > 0 } id)
                    wanted.Add(id);

            var got = new HashSet<string>();
            for (int j = i + 1; j < messages.Count; j++)
            {
                if (messages[j] is JsonObject t && t["role"]?.GetValue<string>() == "tool")
                    got.Add(t["tool_call_id"]?.GetValue<string>() ?? "");
                else
                    break;   // 工具结果必须紧跟，遇到其它角色即停止（user 注入图消息在工具块之后，天然兼容）
            }

            bool ok = wanted.Count > 0 && wanted.SetEquals(got);
            if (ok) continue;

            m.Remove("tool_calls");
            var content = m["content"];
            bool empty = content == null
                         || (content is JsonValue v && string.IsNullOrWhiteSpace(v.GetValue<string>()))
                         || (content is JsonArray a && a.Count == 0);
            if (empty) messages.RemoveAt(i--);
        }
        return sessionData;
    }

    /// <summary>续答回合的快照构建（任务循环核心）：
    /// ① 续答入口转交的临时会话快照为基础（含工具调用/结果/思考块）；
    /// ② 快照尾部未配对的 tool_calls（入列发生在工具结果写回之前）→ 补合成工具结果维持 API 配对；
    /// ③ 续答指令 + 上一回合已交付的正文一并写入合成工具结果——走"工具结果通道"
    /// （agentic 续写语义；user 注入会被模型当作新提问 → 整段重答，实测已证）；
    /// ④ 上一回合正文从持久上下文回读（续答请求排在上一回合结束之后执行，届时已落库）。</summary>
    private async Task<JsonObject> BuildContinuationSessionData(MessageData msg)
    {
        var data = (JsonObject)msg.ContinuationSnapshot!.DeepClone();
        var messages = data["messages"] as JsonArray;
        messages ??= new JsonArray();

        // 上一回合已交付正文（防重答的上下文依据）
        var priorText = "";
        var priorReasoning = "";
        try
        {
            var ctx = await _context.GetAsync(msg.ChatId);
            var lastAssistant = ctx.Messages.LastOrDefault(m => m.Role == "assistant");
            if (lastAssistant != null)
            {
                priorText = lastAssistant.Content as string ?? "";
                priorReasoning = lastAssistant.ReasoningContent ?? "";
            }
        }
        catch { /* 上下文读取失败时仍可用快照继续 */ }

        if (messages.Count > 0 && messages[^1] is JsonObject lastMsg
            && lastMsg["tool_calls"] is JsonArray calls && calls.Count > 0)
        {
            foreach (var c in calls.OfType<JsonObject>())
            {
                var name = c["function"]?["name"]?.GetValue<string>() ?? "";
                var content = "（工具已执行：续答已排队）";
                if (name is "layered_reply" or "report_and_continue" or "continue_reply")
                {
                    content = msg.Content?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(priorText))
                        content += "\n\n（你上一轮已交付的内容如下，本轮直接写下一层，无需重复：）\n" + priorText;
                    if (!string.IsNullOrEmpty(priorReasoning))
                        content += "\n\n（上一段的思考：）\n" + priorReasoning;
                }
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = c["id"]?.GetValue<string>() ?? "",
                    ["name"] = name,
                    ["content"] = content,
                });
            }
            return data;
        }

        // 兜底：快照尾部无 tool_calls（异常时序）→ 退化为 user 注入
        messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = msg.Content?.ToString() ?? "",
        });
        return data;
    }

    private async Task<JsonObject> BuildSessionDataAsync(ChatContext ctx)
    {
        var messages = new JsonArray();
        int lastUserIndex = -1;
        for (int i = 0; i < ctx.Messages.Count; i++)
            if (ctx.Messages[i].Role == "user") lastUserIndex = i;

        // thinking 模式自愈：只要历史里出现过带 reasoning_content 的 assistant 消息，
        // 就说明该会话跑在思考模式模型上——DeepSeek 要求历史 assistant 消息**全部**回传
        // reasoning_content，旧版本存的"无思考内容"assistant 消息会导致整个请求 400。
        // 此时跳过这些旧消息（保留新消息的连续性），比整会话瘫痪好。
        bool thinkingMode = ctx.Messages.Any(m =>
            m.Role == "assistant" && !string.IsNullOrEmpty(m.ReasoningContent));

        for (int i = 0; i < ctx.Messages.Count; i++)
        {
            var entry = ctx.Messages[i];
            if (thinkingMode && entry.Role == "assistant"
                && string.IsNullOrEmpty(entry.ReasoningContent) && entry.ToolCalls is null)
            {
                continue;   // 旧版思考模式会话的无 reasoning 历史消息：跳过（否则 API 400）
            }
            var obj = SessionManager.EntryToJson(entry);

            if (entry.Role == "user")
            {
                if (entry.Content is List<ContentPart> uParts)
                {
                    // LLM/MLLM 统一为 content 数组：模式只决定图片是否出现，不再有字符串/数组两套逻辑。
                    // image_note 为历史存档兼容（旧版本纯图归属占位），按文字处理；新版本已不再产生。
                    var converted = new JsonArray();
                    foreach (var part in uParts)
                    {
                        if (part.Type == "text" || part.Type == "image_note")
                        {
                            converted.Add(new JsonObject { ["type"] = "text", ["text"] = part.Text ?? "" });
                        }
                        else if (part.Type == "image_url")
                        {
                            if (ctx.ChatMode == "LLM") continue;   // 纯文本模式：剥图片
                            var url = part.ImageUrl?.Url ?? "";
                            // 仅当前消息（最后一条 user）的图片转 base64 内联；
                            // 历史图片只保留寻址编号文本，模型需要回顾时经 image_read 工具读取
                            // （避免历史图片累积把请求体撑爆模型 API，也省去每轮重复的图片 token）。
                            if (i != lastUserIndex)
                            {
                                converted.Add(new JsonObject
                                {
                                    ["type"] = "text",
                                    ["text"] = string.IsNullOrEmpty(url) ? "[图片]" : $"[图片 {url}]",
                                });
                                continue;
                            }
                            if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                                || url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                                || url.StartsWith("image:", StringComparison.OrdinalIgnoreCase))
                            {
                                var b64 = await _images.GetBase64Async(ctx.ChatId, url);
                                if (b64 != null)
                                    converted.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = b64 } });
                            }
                            else if (url.StartsWith("data:image/"))
                            {
                                converted.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = url } });
                            }
                        }
                    }
                    obj["content"] = converted;
                }

                // 空内容消息（历史脏数据 {} / 纯图片被剥空 / 转码全部失败）跳过，不发送空消息污染上下文
                if (obj["content"] is JsonValue emptyV && string.IsNullOrWhiteSpace(emptyV.GetValue<string>()))
                    continue;
                if (obj["content"] is JsonArray emptyArr && emptyArr.Count == 0)
                    continue;

                if (i == lastUserIndex)
                {
                    // 当前消息统一前置"当前请求"前缀（旧版字符串内容也转为数组以保持统一形态）。
                    // v2.2.19 结构：三元素解耦——
                    //   [0] 注意力段（无自指标签）[1] 防双答段（引用标记）[2] 【当前请求】标记（落在真实内容上）
                    if (obj["content"] is JsonArray contentArr)
                    {
                        contentArr.Insert(0, new JsonObject { ["type"] = "text", ["text"] = CurrentRequestPrefix });
                        contentArr.Insert(1, new JsonObject { ["type"] = "text", ["text"] = CurrentRequestSoloPrefix });
                        contentArr.Insert(2, new JsonObject { ["type"] = "text", ["text"] = CurrentRequestMarker });
                    }
                    else
                    {
                        var text = obj["content"] is JsonValue v ? v.GetValue<string>() : obj["content"]?.ToJsonString() ?? "";
                        obj["content"] = new JsonArray(
                            new JsonObject { ["type"] = "text", ["text"] = CurrentRequestPrefix },
                            new JsonObject { ["type"] = "text", ["text"] = CurrentRequestSoloPrefix },
                            new JsonObject { ["type"] = "text", ["text"] = CurrentRequestMarker },
                            new JsonObject { ["type"] = "text", ["text"] = text });
                    }
                }
            }
            messages.Add(obj);
        }

        var data = new JsonObject
        {
            ["model"] = ctx.Model,
            ["messages"] = messages,
            ["max_tokens"] = _maxTokens,
            ["temperature"] = _temperature,
            ["stream"] = _stream,
        };
        if (ctx.ToolsCall)
        {
            var tools = _tools.BuildDefinitions(ctx.ChatId, ctx.ChatMode);
            if (tools.Count > 0) data["tools"] = tools;
        }
        return data;
    }

    // ---------------- 思考块过滤 ----------------

    private static readonly string[] ThinkFilters =
    {
        @"<think[^>]*>.*?</think>",
        @"(?s)```think.*?```",
        @"(?s)^\s*思考[:：].*?(?=\n(?!思考))",
        @"(?s)^\s*【思考】.*?(?=\n(?!【思考】))",
    };

    /// <summary>剥除思考块（DeepSeek-R1 等思考模型的输出清洗）。</summary>
    public static string FilterThinking(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach (var pattern in ThinkFilters)
        {
            var rx = new Regex(pattern, RegexOptions.Singleline | RegexOptions.Compiled);
            var cleaned = rx.Replace(text, "");
            if (cleaned.Length < text.Length) return cleaned.Trim();
        }
        return text.Trim();
    }
}
