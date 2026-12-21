using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Core.Managers;

/// <summary>一次模型推理会话（一次消息请求的临时快照）。</summary>
public sealed class Session
{
    public string SessionId { get; set; } = "";
    public string ChatId { get; set; } = "";
    public JsonObject Data { get; set; } = new();
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
    /// <summary>管线仍在运行（Active）的会话不参与超时回收——长工具循环（如沙箱命令 600s）
    /// 会超过回收窗口，但它是"活着"的会话，回收它会导致工具结果静默丢失、模型空转多轮。</summary>
    public volatile bool Active;
}

/// <summary>会话管理器：超时回收 + 上限 LRU 淘汰。</summary>
public sealed class SessionManager : IDisposable
{
    private readonly Dictionary<string, Session> _sessions = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogSink _log;
    private int _timeoutMinutes = 5;
    private int _maxSessions = 100;
    private int _counter;
    private CancellationTokenSource? _daemonCts;

    public SessionManager(ILogSink log) => _log = log;

    public void ApplyConfig(AIChat.Core.Config.HostSettings s)
    {
        _timeoutMinutes = s.SessionTimeoutMinutes;
        _maxSessions = s.MaxSessions;
    }

    public void StartDaemon()
    {
        _daemonCts = new CancellationTokenSource();
        _ = Task.Run(() => DaemonLoopAsync(_daemonCts.Token));
    }

    private async Task DaemonLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { break; }

            var timeout = TimeSpan.FromMinutes(_timeoutMinutes);
            var now = DateTime.UtcNow;
            List<string> expired;
            await _gate.WaitAsync(ct);
            try
            {
                // 只回收"无主的"会话（管线已结束/异常退出但没来得及移除的）；Active 会话（长工具循环进行中）不回收
                expired = _sessions.Where(kv => !kv.Value.Active && now - kv.Value.LastUpdated > timeout)
                    .Select(kv => kv.Key).ToList();
                foreach (var id in expired)
                {
                    _sessions.Remove(id);
                    _log.Info($"会话超时回收: {id}");
                }
            }
            finally { _gate.Release(); }
        }
    }

    public async Task<Session?> CreateAsync(string chatId, JsonObject data)
    {
        await _gate.WaitAsync();
        try
        {
            if (_sessions.Count >= _maxSessions)
            {
                var oldest = _sessions.OrderBy(kv => kv.Value.LastUpdated).First().Key;
                _sessions.Remove(oldest);
                _log.Warn($"会话数达到上限 {_maxSessions}，淘汰最久未更新的会话 {oldest}");
            }

            // 临时会话编号带会话前缀（如 qq_group_123456_12_153000123），便于日志定位请求来源
            var id = $"{chatId}_{Interlocked.Increment(ref _counter)}_{DateTime.UtcNow:HHmmssfff}";
            var session = new Session { SessionId = id, ChatId = chatId, Data = data, Active = true };
            _sessions[id] = session;
            return session;
        }
        finally { _gate.Release(); }
    }

    public async Task<Session?> GetAsync(string sessionId)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_sessions.TryGetValue(sessionId, out var s)) return null;
            s.LastUpdated = DateTime.UtcNow;
            return s;
        }
        finally { _gate.Release(); }
    }

    /// <summary>取该会话当前在活的临时会话（续答入口用；工具执行期间管线会话必然 Active）。</summary>
    public async Task<Session?> GetActiveByChatAsync(string chatId)
    {
        await _gate.WaitAsync();
        try
        {
            return _sessions.Values
                .Where(s => s.ChatId == chatId && s.Active)
                .OrderByDescending(s => s.LastUpdated)
                .FirstOrDefault();
        }
        finally { _gate.Release(); }
    }

    public async Task AddToolCallMessageAsync(string sessionId, ChatEntry assistantMessage)
    {
        var s = await GetAsync(sessionId);
        if (s == null) return;
        await _gate.WaitAsync();
        try
        {
            var messages = EnsureMessages(s.Data);
            messages.Add(EntryToJson(assistantMessage));
        }
        finally { _gate.Release(); }
    }

    public async Task AddToolResultsAsync(string sessionId, IEnumerable<ToolCallResult> results)
    {
        var s = await GetAsync(sessionId);
        if (s == null) return;
        await _gate.WaitAsync();
        try
        {
            var messages = EnsureMessages(s.Data);
            // 两遍写入：先写全部 tool 结果（保持紧跟 assistant tool_calls 的连续性，
            // DeepSeek 要求工具结果消息必须紧跟工具调用消息），再把附带图片的 user 注入统一追加在最后，
            // 避免图片 user 消息插在工具结果之间破坏配对。
            var injected = new List<ToolCallResult>();
            foreach (var r in results)
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = r.ToolCallId,
                    ["name"] = r.Name,
                    ["content"] = r.Content,
                });
                if (!string.IsNullOrEmpty(r.ImageUrl)) injected.Add(r);
            }
            foreach (var r in injected)
            {
                // 附带图片的工具结果：tool 角色消息不跨 API 统一支持图片数组，
                // 因此把图片作为 user 消息注入（任何 OpenAI 兼容服务都接受）。
                messages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = "（工具已读取图片，内容如下）" },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = r.ImageUrl },
                        }),
                });
            }
        }
        finally { _gate.Release(); }
    }

    public async Task RemoveAsync(string sessionId)
    {
        await _gate.WaitAsync();
        try { _sessions.Remove(sessionId); }
        finally { _gate.Release(); }
    }

    public int Count { get { lock (_sessions) return _sessions.Count; } }

    private static JsonArray EnsureMessages(JsonObject sessionData)
    {
        if (sessionData["messages"] is not JsonArray arr)
        {
            arr = new JsonArray();
            sessionData["messages"] = arr;
        }
        return arr;
    }

    public static JsonObject EntryToJson(ChatEntry entry)
    {
        var obj = new JsonObject { ["role"] = entry.Role };
        switch (entry.Content)
        {
            case string s:
                obj["content"] = s;
                break;
            case IEnumerable<ContentPart> parts:
                var arr = new JsonArray();
                foreach (var p in parts)
                {
                    var item = new JsonObject { ["type"] = p.Type };
                    if (p.Type is "text" or "image_note") item["text"] = p.Text ?? "";   // image_note = 旧存档兼容
                    else if (p.Type == "image_url")
                        item["image_url"] = new JsonObject { ["url"] = p.ImageUrl?.Url ?? "" };
                    arr.Add(item);
                }
                obj["content"] = arr;
                break;
            default:
                obj["content"] = "";
                break;
        }
        if (entry.ToolCalls is { Count: > 0 })
        {
            var tcArr = new JsonArray();
            foreach (var tc in entry.ToolCalls)
            {
                tcArr.Add(new JsonObject
                {
                    ["id"] = tc.Id,
                    ["type"] = tc.Type,
                    ["function"] = new JsonObject
                    {
                        ["name"] = tc.Function.Name,
                        ["arguments"] = tc.Function.Arguments,
                    },
                });
            }
            obj["tool_calls"] = tcArr;
            obj["content"] = null;
        }
        if (!string.IsNullOrEmpty(entry.ReasoningContent))
            obj["reasoning_content"] = entry.ReasoningContent;   // thinking 模式：历史 assistant 消息必须回传思考内容
        return obj;
    }

    public void Dispose()
    {
        _daemonCts?.Cancel();
        _daemonCts?.Dispose();
        _gate.Dispose();
    }
}
