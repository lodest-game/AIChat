using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AIChat.Core.Contracts;
using AIChat.Core.Util;

namespace AIChat.Ports.ChatQQ;

/// <summary>
/// ChatQQ 客户端端口（OneBot v11 自包含实现）。
/// WebSocket 收发循环、echo 回执匹配、事件消费、消息段解析（发言人前缀 + 纯图归属标注）、
/// get_image 原图获取、文件上传、HTTP 回退发送、心跳 pong、原图缓存清理。
/// ChatQQ 服务端会对同一事件重复下发（或重连重放），开启按 message_id 的消息去重。
/// 配置模板：与 dll 同名的 ChatQQ_client.json（首次启动自动生成）。
/// </summary>
public sealed class ChatQQClient : IClient, IFileSender, IConfigDefaults
{
    public string Id => "ChatQQ";

    public IReadOnlyList<string> PlatformPrefixes { get; } = new[] { "qq" };

    /// <summary>配置默认值：宿主加载端口时即补齐（无需启动系统），设置页立即可见。</summary>
    public JsonObject ConfigDefaults => new()
    {
        ["connection"] = new JsonObject
        {
            ["ws_url"] = "ws://127.0.0.1:3001",
            ["api_url"] = "http://127.0.0.1:3001",
            ["token"] = "",
            ["reconnect_interval"] = 5,
            ["max_reconnect_attempts"] = 3,
            ["upload_timeout_seconds"] = 300,
        },
        ["response"] = new JsonObject
        {
            ["respond_to_all"] = false,
            ["respond_to_all_probability"] = 0.1,
        },
        ["media"] = new JsonObject
        {
            ["supported_formats"] = new JsonArray(".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp"),
        },
    };

    private ClientWebSocket? _ws;
    private HttpClient _http = new();
    private bool _httpDisposed;                      // StopAsync 释放后端口被监控重启复用同一实例的标记
    private DateTime _lastStartAt = DateTime.MinValue;   // 短时间重复启动护栏（防监控重启循环刷屏）
    private ILogSink _log = null!;
    private ClientStartContext _ctx = null!;
    private CancellationTokenSource? _receiveCts;

    private string _wsUrl = "ws://127.0.0.1:3001";
    private string _apiUrl = "http://127.0.0.1:3001";
    private string _token = "";
    private int _reconnectIntervalSeconds = 5;
    private int _maxReconnectAttempts = 3;
    private int _uploadTimeoutSeconds = 300;
    private HashSet<string> _botQqs = new();   // 兼容旧配置（已废弃：机器人号改由桥推送自动登记）
    private readonly ConcurrentDictionary<string, byte> _botIds = new();   // 机器人 QQ 号（get_login_info/self_id 自动登记）
    private readonly List<JsonObject> _pendingEvents = new();   // 身份未就绪前暂存的消息
    private readonly object _pendingLock = new();
    private bool _respondToAll;
    private double _respondToAllProbability = 0.1;
    private HashSet<string> _supportedFormats = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp" };
    private readonly Random _random = new();

    // get_image 接口：通过同一条 WebSocket 请求原图（CDN url 可能是缩略图）
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject?>> _pendingApi = new();
    private string _botNickname = "机器人";   // @ 指向还原用：连接后由 get_login_info 更新
    private string BotNickname => string.IsNullOrWhiteSpace(_botNickname) ? "机器人" : _botNickname;

    /// <summary>登记机器人 QQ 号（桥推送：get_login_info.user_id / 事件 self_id）。
    /// 首次登记后把身份未就绪前暂存的消息重新放回事件通道，保证不丢触发。</summary>
    private void RegisterBotId(string qq)
    {
        if (string.IsNullOrWhiteSpace(qq) || qq == "0") return;
        if (_botIds.TryAdd(qq, 0))
            _log.Debug($"ChatQQ 机器人账号自动登记: {qq}");
        lock (_pendingLock)
        {
            if (_pendingEvents.Count == 0) return;
            var drain = _pendingEvents.ToList();
            _pendingEvents.Clear();
            foreach (var ev in drain)
                _ = (_eventChannel?.Writer.TryWrite(ev));
        }
    }
    private readonly ConcurrentDictionary<string, string> _fetchedImages = new(); // fileId -> 本地原图路径
    private TaskCompletionSource<JsonObject?>? _pendingUpload;   // 上传等待（响应可能不带 echo）
    private string _imageCacheDir = "";
    private int _echoCounter;
    private readonly ConcurrentDictionary<string, byte> _dedupSeen = new();
    private long _dedupCount;
    // 事件队列：接收循环只负责收帧+回执匹配，事件交给独立消费者处理，
    // 避免消息处理管线（模型调用/上传等待）阻塞接收循环导致帧积压（曾导致上传响应超时收不到）
    private Channel<JsonObject>? _eventChannel;

    public async Task StartAsync(ClientStartContext context)
    {
        _ctx = context;
        _log = context.Log;

        // 新一轮连接：清空旧身份（机器人号/昵称将随桥推送重新登记）
        _botIds.Clear();
        _botNickname = "机器人";
        lock (_pendingLock) _pendingEvents.Clear();

        // 端口重启复用同一实例：重建已被 StopAsync 释放的 HttpClient，
        // 并防止监控在短时间内反复重启导致刷屏与无谓消耗
        if (_httpDisposed)
        {
            _http = new HttpClient();
            _httpDisposed = false;
        }
        if (DateTime.UtcNow - _lastStartAt < TimeSpan.FromSeconds(10))
        {
            _log.Debug("ChatQQ 短时间重复启动，跳过本轮连接尝试");
            return;
        }
        _lastStartAt = DateTime.UtcNow;

        EnsureConfigFields(context);

        _wsUrl = context.Config["connection"]?["ws_url"]?.GetValue<string>() ?? "ws://127.0.0.1:3001";
        _apiUrl = context.Config["connection"]?["api_url"]?.GetValue<string>() ?? "http://127.0.0.1:3001";
        _token = context.Config["connection"]?["token"]?.GetValue<string>() ?? "";
        _reconnectIntervalSeconds = context.Config["connection"]?["reconnect_interval"]?.GetValue<int>() ?? 5;
        _maxReconnectAttempts = context.Config["connection"]?["max_reconnect_attempts"]?.GetValue<int>() ?? 3;
        // 文件上传可能较慢（QQ 服务端耗时），默认 300 秒超时，可在端口配置调整
        _uploadTimeoutSeconds = context.Config["connection"]?["upload_timeout_seconds"]?.GetValue<int>() ?? 300;
        _botQqs = (context.Config["response"]?["bot_qq_numbers"]?.GetValue<string>() ?? "")
            .Split(new[] { ',', '，', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet();
        foreach (var q in _botQqs) _botIds.TryAdd(q, 0);   // 旧配置仍可用（显式覆盖）
        _respondToAll = context.Config["response"]?["respond_to_all"]?.GetValue<bool>() ?? false;
        _respondToAllProbability = context.Config["response"]?["respond_to_all_probability"]?.GetValue<double>() ?? 0.1;
        _supportedFormats = (context.Config["media"]?["supported_formats"] as JsonArray)?
            .Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp" };

        _imageCacheDir = Path.Combine(context.DataDir, "image_cache");
        try
        {
            Directory.CreateDirectory(_imageCacheDir);
            CleanupImageCache();
        }
        catch { }

        // 防双连接：若上一轮连接仍存活（端口监控重启复用同一实例的场景），
        // 先取消旧接收循环并关闭旧 WebSocket，再建立新连接——否则旧连接泄漏，
        // 桥接端会出现"当前 2 个客户端"，每条事件被投递两次
        _receiveCts?.Cancel();
        if (_ws != null)
        {
            try
            {
                if (_ws.State is WebSocketState.Open or WebSocketState.Connecting or WebSocketState.CloseReceived)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "restart", CancellationToken.None);
            }
            catch { /* 忽略关闭异常 */ }
            try { _ws.Dispose(); } catch { /* 忽略 */ }
            _ws = null;
        }

        await ConnectWithRetryAsync();
        if (_ws?.State == WebSocketState.Open)
        {
            _receiveCts = new CancellationTokenSource();
            _eventChannel = Channel.CreateBounded<JsonObject>(new BoundedChannelOptions(512)
            {
                FullMode = BoundedChannelFullMode.DropOldest,   // 事件风暴防护：队列满时丢最旧的，接收循环永不阻塞
                SingleReader = true,
            });
            _ = Task.Run(() => ConsumeEventsAsync(_receiveCts.Token));
            _ = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token));
        }
        else if (string.IsNullOrWhiteSpace(_token))
        {
            _log.Warn($"ChatQQ 连接未建立：请把 ChatQQ WebSocket 服务端的 Token 填到本端口配置 connection.token");
        }
    }

    /// <summary>配置模板 + 旧配置自动补齐（token 等新增字段）。单一模板来源：ConfigDefaults。</summary>
    private void EnsureConfigFields(ClientStartContext context)
    {
        try
        {
            var merged = JsonFile.DeepMerge(ConfigDefaults, context.Config);
            JsonFile.SaveObject(context.ConfigPath, merged);
            context.Config.Clear();
            foreach (var (k, v) in merged) context.Config[k] = v?.DeepClone();
        }
        catch (Exception ex) { context.Log.Error($"更新端口配置失败: {ex.Message}"); }
    }

    private async Task ConnectWithRetryAsync()
    {
        for (int attempt = 1; attempt <= _maxReconnectAttempts; attempt++)
        {
            try
            {
                _ws?.Dispose();
                _ws = new ClientWebSocket();
                // 心跳提速：30s → 15s，半死连接更快被察觉并重连，缩短消息丢失窗口
                _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

                // Token 鉴权：查询参数 + Authorization 头双保险
                var uri = _wsUrl;
                if (!string.IsNullOrWhiteSpace(_token))
                {
                    var separator = uri.Contains('?') ? '&' : '?';
                    uri = $"{uri}{separator}access_token={Uri.EscapeDataString(_token)}";
                    _ws.Options.SetRequestHeader("Authorization", "Bearer " + _token);
                }

                await _ws.ConnectAsync(new Uri(uri), _ctx.Token);
                _log.Info($"ChatQQ WebSocket 已连接: {_wsUrl} (第{attempt}次尝试, token={(string.IsNullOrWhiteSpace(_token) ? "未配置" : "已携带")})");

                // 连接后异步取机器人身份（昵称 + 账号）：桥推送，端口自动采用——
                // 昵称用于 @ 指向还原；账号用于 atBot 判定（免手动配置 bot_qq_numbers）
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var info = await SendApiAsync("get_login_info", new JsonObject(), 10);
                        var nick = info?["data"]?["nickname"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(nick)) { _botNickname = nick; _log.Debug($"ChatQQ 机器人昵称: {nick}"); }
                        var uid = info?["data"]?["user_id"]?.GetValue<long>() ?? 0;
                        if (uid > 0) RegisterBotId(uid.ToString());
                    }
                    catch { }
                });
                return;
            }
            catch (Exception ex)
            {
                _log.Error($"ChatQQ WebSocket 连接失败 ({attempt}/{_maxReconnectAttempts}): {ex.Message}");
                if (attempt < _maxReconnectAttempts)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(_reconnectIntervalSeconds), _ctx.Token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
        _log.Error($"ChatQQ WebSocket 连接失败，已达最大重试次数: {_wsUrl}");
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[1 << 16];
        while (!ct.IsCancellationRequested && _ws is { State: WebSocketState.Open })
        {
            try
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _log.Warn($"ChatQQ 服务端主动关闭了连接");
                    break;
                }

                var text = Encoding.UTF8.GetString(ms.ToArray());
                await HandleFrameAsync(text);
            }
            catch (OperationCanceledException) { break; }
            catch (WebSocketException ex)
            {
                _log.Warn($"ChatQQ WebSocket 连接异常: {ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                // 单帧处理异常不退出循环，继续读取后续消息
                _log.Error($"ChatQQ 消息帧处理异常: {ex.Message}");
            }
        }
        _log.Warn($"ChatQQ WebSocket 接收循环已退出（宿主监控将尝试重连）");
    }

    private async Task HandleFrameAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // 心跳/握手可能不是 JSON：ping 帧应答 pong，其余忽略
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            var trimmed = text.Trim();
            if (trimmed.Equals("ping", StringComparison.OrdinalIgnoreCase) && _ws is { State: WebSocketState.Open })
            {
                try
                {
                    var pong = Encoding.UTF8.GetBytes("pong");
                    await _ws.SendAsync(new ArraySegment<byte>(pong), WebSocketMessageType.Text, true, _ctx.Token);
                }
                catch { }
            }
            else
            {
                _log.Debug($"忽略非 JSON 帧: {text[..Math.Min(text.Length, 80)]}");
            }
            return;
        }

        if (node is not JsonObject obj) return;

        // 调试模式：记录原始帧内容（截断），便于排查协议差异
        _log.Debug($"收到 WS 帧: {text[..Math.Min(text.Length, 300)]}");

        // API 调用回执（get_image 等）：按 echo 匹配归还给等待者，不再作为事件处理
        var echo = obj["echo"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(echo) && _pendingApi.TryRemove(echo, out var pending))
        {
            pending.TrySetResult(obj);
            return;
        }

        // 上传接口的响应可能不带 echo：等待上传期间，任何带 status/retcode 的非事件帧视为上传响应
        if (_pendingUpload != null && obj["status"] != null && obj["retcode"] != null && obj["message_type"] == null)
        {
            var upload = _pendingUpload;
            _pendingUpload = null;
            _log.Debug($"上传响应（无 echo 匹配）: {obj.ToJsonString()}");
            upload.TrySetResult(obj);
            return;
        }

        // 事件消息入队即返回，由独立消费者处理（不阻塞接收循环）
        _eventChannel?.Writer.TryWrite(obj);
    }

    /// <summary>事件消费者：不等待单条消息处理完成（会话间并行由管线内部保证——
    /// 每条消息按会话分发；若在此 await 管线，一个会话的长任务（如沙箱命令）会阻塞其它会话的消息投递）。
    /// 事件风暴防护：并发闸门（最多 16 个在途）+ 有界队列（512，满时丢最旧）——风暴时丢弃超额事件而非拖垮线程池/GUI。</summary>
    private async Task ConsumeEventsAsync(CancellationToken ct)
    {
        var gate = new SemaphoreSlim(16, 16);
        var droppedSince = DateTime.MinValue;
        try
        {
            await foreach (var obj in _eventChannel!.Reader.ReadAllAsync(ct))
            {
                if (!await gate.WaitAsync(0))
                {
                    // 并发已满且队列还在出队 → 风暴：丢事件并节流告警
                    if (DateTime.UtcNow - droppedSince > TimeSpan.FromSeconds(30))
                    {
                        droppedSince = DateTime.UtcNow;
                        _log.Warn("ChatQQ 事件风暴：并发处理已满，丢弃部分事件（30 秒内只提示一次）");
                    }
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await HandleEventAsync(obj); }
                    catch (Exception ex) { _log.Error($"ChatQQ 事件处理异常: {ex.Message}"); }
                    finally { gate.Release(); }
                }, ct);
            }
        }
        catch (OperationCanceledException) { /* 停止 */ }
    }

    private async Task HandleEventAsync(JsonObject node)
    {
        try
        {
            var postType = node["post_type"]?.GetValue<string>();
            if (postType != "message") return;

            var messageType = node["message_type"]?.GetValue<string>();
            if (messageType is not ("private" or "group")) return;

            // 消息去重：同 message_id 的重复事件直接丢弃（防重复回复）。
            // ID 按字符串处理：QQ 的 19 位 msgId 超过 JS 安全整数，桥接以字符串发送——避免数字精度碰撞误杀。
            // 兼容数字/字符串两种形态：GetValue<string> 遇数字节点会抛异常，须先判节点类型
            var midNode = node["message_id"];
            var messageId = midNode?.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? midNode.GetValue<string>()
                : midNode?.ToString() ?? "";
            if (!string.IsNullOrEmpty(messageId) && messageId != "0")
            {
                if (!_dedupSeen.TryAdd(messageId, 0))
                {
                    _log.Debug($"已忽略重复事件: message_id={messageId}");
                    return;
                }
                if (Interlocked.Increment(ref _dedupCount) > 2048)
                {
                    _dedupSeen.Clear();
                    Interlocked.Exchange(ref _dedupCount, 0);
                }
            }

            // 账号段：取自事件 self_id（多账号时各账号会话天然隔离；缺失时回退已登记的机器人号）
            var selfId = node["self_id"]?.GetValue<long>() ?? 0;
            if (selfId > 0) RegisterBotId(selfId.ToString());
            if (selfId == 0 && _botIds.Keys.FirstOrDefault() is { } regQq && long.TryParse(regQq, out var parsedQq)) selfId = parsedQq;
            var accountSeg = selfId > 0 ? $"{selfId}_" : "";

            // 身份未就绪（机器人号还没从桥推送过来）：消息暂存，登记后自动放回处理，不丢触发
            if (_botIds.IsEmpty)
            {
                lock (_pendingLock) _pendingEvents.Add(node);
                _log.Debug("ChatQQ 机器人身份未就绪，消息暂存等待 get_login_info");
                return;
            }

            var rawSegments = node["message"] as JsonArray ?? new JsonArray();

            if (messageType == "private")
            {
                var userId = node["user_id"]?.GetValue<long>() ?? 0;
                var nickname = node["sender"]?["nickname"]?.GetValue<string>() ?? $"发言人{userId}";
                // 注意：取元组的 parts，不能把整个元组当内容（曾导致 content 序列化为 {}）
                var (parts, _) = await BuildContentAsync(rawSegments, nickname, "",
                    $"qq_{accountSeg}private_{userId}", group: false);
                await _ctx.MessageCallback(new MessageData
                {
                    ChatId = $"qq_{accountSeg}private_{userId}",
                    Content = parts,
                    IsRespond = true,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                });
            }
            else
            {
                var groupId = node["group_id"]?.GetValue<long>() ?? 0;
                var userId = node["user_id"]?.GetValue<long>() ?? 0;
                var card = node["sender"]?["card"]?.GetValue<string>() ?? "";
                var nickname = node["sender"]?["nickname"]?.GetValue<string>() ?? $"发言人{userId}";
                var displayName = string.IsNullOrWhiteSpace(card) ? nickname : card;

                var (parts, atBot) = await BuildContentAsync(rawSegments, displayName, userId > 0 ? userId.ToString() : "",
                    $"qq_{accountSeg}group_{groupId}", group: true);
                var isCommand = EssentialsText(parts).TrimStart().StartsWith('#');
                bool respond = atBot || isCommand || (_respondToAll && _random.NextDouble() < _respondToAllProbability);

                // Debug 级接收日志（仅宿主日志级别=Debug 时落盘）：诊断"消息是否到达、是否触发"
                _log.Debug($"收到群消息 chatId=qq_{accountSeg}group_{groupId} 发言人={displayName}({userId}) 内容={EssentialsText(parts)} respond={(respond ? "真" : "假")}");

                // 无论是否触发响应，都转发给宿主：
                // IsRespond=false 的消息会被记录到该群的上下文（不调用模型），
                // 保证之后突发响应时 AI 能结合此前群聊背景作答。
                await _ctx.MessageCallback(new MessageData
                {
                    ChatId = $"qq_{accountSeg}group_{groupId}",
                    Content = parts,
                    IsRespond = respond,
                    UserId = userId.ToString(),
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                });
            }
        }
        catch (Exception ex) { _log.Error($"ChatQQ 事件处理异常: {ex.Message}"); }
    }

    private async Task<(List<ContentPart> parts, bool atBot)> BuildContentAsync(JsonArray segments, string displayName, string userId, string chatId, bool group)
    {
        bool atBot = false;
        var parts = new List<ContentPart>();
        var texts = new List<string>();

        foreach (var seg in segments.OfType<JsonObject>())
        {
            var type = seg["type"]?.GetValue<string>();
            var data = seg["data"] as JsonObject ?? new JsonObject();
            switch (type)
            {
                case "text":
                    var t = data["text"]?.GetValue<string>() ?? "";
                    if (!string.IsNullOrWhiteSpace(t)) texts.Add(t);
                    break;
                case "image":
                    var url = data["url"]?.GetValue<string>() ?? "";
                    // 桥接路径 = Windows 风格（QQ 内核内部格式，反斜杠分隔）——读取时立即归一化，
                    // Linux 上反斜杠不是分隔符，不归一化则 File.Exists 永远失败
                    var localPath = (data["path"]?.GetValue<string>() ?? "").Replace('\\', '/');
                    var fileName = data["file"]?.GetValue<string>() ?? "";
                    var fileId = data["file_id"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrEmpty(url) && string.IsNullOrEmpty(localPath) && string.IsNullOrEmpty(fileId)) break;

                    // 商城/收藏大表情 CDN（gxh.vip.qq.com）：不可直链（无鉴权必 404），不下载；
                    // 优先保留文字标签 summary，否则降级为 [表情] 占位
                    if (url.Contains("gxh.vip.qq.com", StringComparison.OrdinalIgnoreCase))
                    {
                        var gxhSummary = data["summary"]?.GetValue<string>() ?? "";
                        texts.Add(string.IsNullOrEmpty(gxhSummary) ? "[表情]" : $"[表情：{gxhSummary}]");
                        break;
                    }

                    // 格式检查：仅拒绝"明确扩展名且不在支持列表"的本地资源；
                    // QQ 图片 CDN 或缓存命名（如 ChatQQ 的 <md5>.0）一律放行，由宿主按 MIME/大小校验
                    var qqImageCdn = url.Contains("multimedia.nt.qq.com.cn", StringComparison.OrdinalIgnoreCase)
                                    || url.Contains("qpic.cn", StringComparison.OrdinalIgnoreCase);
                    if (!qqImageCdn && !IsSupportedImage(fileName.Length > 0 ? fileName : localPath.Length > 0 ? localPath : url))
                    {
                        var shown = fileName.Length > 0 ? fileName : localPath.Length > 0 ? localPath : url[..Math.Min(url.Length, 60)];
                        _log.Debug($"忽略不支持的图片资源: {shown}");
                        break;
                    }

                    // 图片来源优先级：
                    // 1) 本地原图缓存 path（官方 [收] 字段）
                    // 2) 经 get_image 接口获取原图（CDN url 可能只是缩略图）
                    // 3) 兜底 CDN url
                    string? resolved = null;
                    if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
                    {
                        resolved = "file://" + localPath;
                    }

                    if (resolved == null && !string.IsNullOrEmpty(fileId))
                    {
                        if (_fetchedImages.TryGetValue(fileId, out var cached) && File.Exists(cached))
                            resolved = "file://" + cached;
                        else
                        {
                            var fetched = (await FetchOriginalImageAsync(fileId))?.Replace('\\', '/');
                            if (fetched != null && File.Exists(fetched))
                            {
                                _fetchedImages[fileId] = fetched;
                                resolved = "file://" + fetched;
                            }
                        }
                    }

                    if (resolved == null && !string.IsNullOrEmpty(url))
                    {
                        var u = System.Net.WebUtility.HtmlDecode(url);
                        if (u.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                        {
                            // 本地路径兜底：归一化 + 存在性校验；文件真不存在则丢弃（不产生死 file:/// URL）
                            var p = u["file:///".Length..].Replace('\\', '/');
                            if (File.Exists(p)) resolved = "file://" + p;
                        }
                        else
                        {
                            resolved = u;
                        }
                    }

                    if (resolved == null) break;

                    parts.Add(new ContentPart
                    {
                        Type = "image_url",
                        ImageUrl = new ImageUrlRef { Url = resolved },
                    });
                    break;
                case "at":
                    // @ 指向还原进消息文本：@ 机器人 → "@机器人昵称"（连接后取 get_login_info 昵称，取不到用"@机器人"）；
                    // @ 他人 → "@QQ号"。此前用"@我"占位，模型会把"我"误读成说话人自己，导致对象定位错乱。
                    var qq = data["qq"]?.GetValue<string>() ?? "";
                    if (_botIds.ContainsKey(qq)) { atBot = true; texts.Add($"@{BotNickname}"); }
                    else if (qq.Length > 0) texts.Add($"@{qq}");
                    break;
                case "face":
                    texts.Add($"[表情:{data["id"]?.GetValue<string>()}]");
                    break;
                case "mface":
                {
                    // 商城/收藏大表情：优先保留文字标签（QQ 消息列表摘要即 summary）；
                    // 带 md5/emoji_id 时尝试经 get_image 取真图，失败则降级占位
                    var summary = data["summary"]?.GetValue<string>() ?? "";
                    var md5 = data["md5"]?.GetValue<string>() ?? data["emoji_id"]?.GetValue<string>() ?? "";
                    string? mfaceResolved = null;
                    if (!string.IsNullOrEmpty(md5))
                    {
                        var fetched = (await FetchOriginalImageAsync(md5))?.Replace('\\', '/');
                        if (fetched != null && File.Exists(fetched))
                            mfaceResolved = "file://" + fetched;
                    }
                    if (mfaceResolved != null)
                    {
                        parts.Add(new ContentPart { Type = "image_url", ImageUrl = new ImageUrlRef { Url = mfaceResolved } });
                        if (!string.IsNullOrEmpty(summary)) texts.Add($"[表情：{summary}]");
                    }
                    else
                    {
                        texts.Add(string.IsNullOrEmpty(summary) ? "[表情]" : $"[表情：{summary}]");
                    }
                    break;
                }
                case "file":
                {
                    // 文件消息分流（v2.2.13）：
                    // 私聊 → 端口即时下载（/media 链接可能过期，私聊无群文件区兜底，必须当下抓下来），
                    //        消息里给正确的文件名 + 本机路径（AI 可直接交给沙箱/工具使用）；
                    // 群聊 → 只保留正确文件名的占位符（需要 AI 处理的文件由群友上传到群文件区，
                    //         AI 凭文件名在群文件区查找并下载，端口不做登记/下载）。
                    var fname = data["file"]?.GetValue<string>() ?? "";
                    var furl = data["url"]?.GetValue<string>() ?? "";
                    var fsize = data["size"]?.GetValue<long>() ?? 0;
                    if (!group && furl.Length > 0 && fname.Length > 0)
                    {
                        var local = await TryDownloadFileAsync(chatId, furl, fname, fsize);
                        texts.Add(local != null
                            ? $"[文件：{fname}（已下载到本机：{local}）]"
                            : $"[文件：{fname}（自动下载失败，可请对方重新发送）]");
                    }
                    else
                    {
                        texts.Add(string.IsNullOrEmpty(fname) ? "[文件]" : $"[文件：{fname}]");
                    }
                    break;
                }
                case "record":
                    texts.Add("[语音]");
                    break;
                case "video":
                    texts.Add("[视频]");
                    break;
                case "reply":
                    texts.Add($"[回复:{data["id"]?.GetValue<string>()}]");
                    break;
                default:
                    texts.Add($"[{type}]");
                    break;
            }
        }

        // 发言人行：昵称用于称呼，括号内账号 ID 用于唯一身份定位（拟人化工具集性格档案主键）
        var speaker = string.IsNullOrEmpty(userId) ? displayName : $"{displayName}({userId})";

        var combined = string.Join(" ", texts).Trim();
        if (group && combined.Length > 0)
            combined = $"发言人：{speaker}。\n发言内容：{combined}";
        if (combined.Length > 0)
            parts.Insert(0, new ContentPart { Type = "text", Text = combined });
        if (parts.Count == 0)
            parts.Add(new ContentPart { Type = "text", Text = group ? $"发言人：{speaker}。\n发言内容：[消息]" : "[消息]" });

        // 纯图消息的归属标注（方案 A：信息结构完全由客户端加工，主程序只认最终形态）：
        // 群聊 → 以普通 text 输出"发言人：xx。\n发言内容：[图片]"（LLM 剥图后保留痕迹、MLLM 随请求带归属）；
        // 私聊 → 不加任何文字（裸图，1对1 无归属需求，主程序按"有图且无文字"触发纯图提示）。
        var imageCount = parts.Count(p => p.Type == "image_url");
        if (group && imageCount > 0 && !parts.Any(p => p.Type == "text" && !string.IsNullOrWhiteSpace(p.Text)))
        {
            var note = imageCount == 1 ? "[图片]" : $"[图片×{imageCount}]";
            parts.Insert(0, new ContentPart
            {
                Type = "text",
                Text = $"发言人：{speaker}。\n发言内容：{note}",
            });
        }
        return (parts, atBot);
    }

    // ---------------- OneBot API（经同一 WebSocket，echo 匹配） ----------------

    /// <summary>通用 API 调用：发送 action 并等待 echo 匹配的响应。</summary>
    private async Task<JsonObject?> SendApiAsync(string action, JsonObject parameters, int timeoutSeconds)
    {
        if (_ws is not { State: WebSocketState.Open }) return null;
        var echo = $"api_{Interlocked.Increment(ref _echoCounter)}_{Environment.TickCount64}";
        var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingApi[echo] = tcs;
        try
        {
            var payload = new JsonObject
            {
                ["action"] = action,
                ["params"] = parameters,
                ["echo"] = echo,
            };
            var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _ctx.Token);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
        }
        catch (Exception ex)
        {
            _log.Debug($"API {action} 调用失败: {ex.Message}");
            return null;
        }
        finally
        {
            _pendingApi.TryRemove(echo, out _);
        }
    }

    /// <summary>经同一条 WebSocket 调用 get_image 接口获取原图，落盘后返回本地路径。</summary>
    private async Task<string?> FetchOriginalImageAsync(string fileId)
    {
        var resp = await SendApiAsync("get_image", new JsonObject { ["file"] = fileId }, 30);
        if (resp == null) return null;

        var status = resp["status"]?.GetValue<string>() ?? (resp["retcode"]?.GetValue<long>() == 0 ? "ok" : "");
        if (status != "ok") return null;

        var file = resp["data"]?["file"]?.GetValue<string>() ?? "";
        if (file.StartsWith("base64://", StringComparison.OrdinalIgnoreCase))
        {
            var data = Convert.FromBase64String(file["base64://".Length..]);
            var ext = GuessImageExtension(data);
            var path = Path.Combine(_imageCacheDir, $"orig_{Guid.NewGuid():N}{ext}");
            await File.WriteAllBytesAsync(path, data);
            return path;
        }
        if (file.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return new Uri(file).LocalPath;
        return null;
    }

    // ---------------- 文件上传（IFileSender，配合 qq_send_file 工具） ----------------

    public async Task<string> SendFileAsync(string chatId, string filePath, string fileName)
    {
        if (!File.Exists(filePath))
            return $"【上传失败】文件不存在: {filePath}";

        string action;
        JsonObject parameters;
        // 会话 ID 兼容两种形式：qq_private_123 / qq_<账号>_private_123（按后两段解析）
        var segs = chatId.Split('_');
        var kind = segs.Length >= 2 ? segs[^2] : "";
        var idText = segs.Length >= 1 ? segs[^1] : "";
        if (kind == "private")
        {
            if (!long.TryParse(idText, out var userId))
                return $"【上传失败】无法从 chat_id 解析用户号: {chatId}";
            action = "upload_private_file";
            parameters = new JsonObject
            {
                ["user_id"] = userId,
                ["file"] = filePath,
                ["name"] = fileName,
                ["upload_file"] = true,
            };
        }
        else if (kind == "group")
        {
            action = "upload_group_file";
            parameters = new JsonObject
            {
                ["group_id"] = idText,
                ["file"] = filePath,
                ["name"] = fileName,
                ["upload_file"] = true,
            };
        }
        else
        {
            return $"【上传失败】不支持的对话类型: {chatId}";
        }

        _log.Debug($"开始上传: {action} {filePath} -> {chatId}");
        var uploadTcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingUpload = uploadTcs;
        JsonObject? resp;
        try
        {
            resp = await SendApiAsync(action, parameters, _uploadTimeoutSeconds);
        }
        finally
        {
            if (ReferenceEquals(_pendingUpload, uploadTcs)) _pendingUpload = null;
        }
        _log.Debug($"上传调用返回: {resp?.ToJsonString() ?? "(超时/无响应)"}");

        if (resp == null)
            return $"【上传失败】ChatQQ 未响应（连接断开或超时 {_uploadTimeoutSeconds} 秒）";
        var status = resp["status"]?.GetValue<string>() ?? "";
        if (status != "ok")
        {
            var error = resp["message"]?.GetValue<string>()
                        ?? resp["wording"]?.GetValue<string>() ?? "未知错误";
            return $"【上传失败】{error}";
        }
        return $"【上传成功】文件 {fileName} 已发送到聊天";
    }

    private static string GuessImageExtension(byte[] data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return ".png";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ".jpg";
        if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F') return ".gif";
        if (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M') return ".bmp";
        if (data.Length >= 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P') return ".webp";
        return ".jpg";
    }

    /// <summary>原图临时缓存清理：仅清理本端口写入的 orig_* 文件（宿主图片库的 &lt;md5&gt;.bin/.b64 不动）。
    /// orig_* 只是「客户端取原图 → 宿主入库」的短暂交接文件，保留最近 300 个、1 小时内即可。</summary>
    private void CleanupImageCache()
    {
        try
        {
            if (!Directory.Exists(_imageCacheDir)) return;
            var files = Directory.GetFiles(_imageCacheDir)
                .Where(f => Path.GetFileName(f).StartsWith("orig_", StringComparison.OrdinalIgnoreCase))
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime)
                .ToList();
            foreach (var f in files.Skip(300))
                try { f.Delete(); } catch { }
            var cutoff = DateTime.Now.AddHours(-1);
            foreach (var f in files.Take(300).Where(f => f.LastWriteTime < cutoff))
                try { f.Delete(); } catch { }
        }
        catch { /* 清理失败不影响主流程 */ }
    }

    private static string EssentialsText(List<ContentPart> parts)
        => string.Join(" ", parts.Where(p => p.Type == "text").Select(p => p.Text ?? ""));

    /// <summary>私聊文件即时下载：/media 按需链接可能过期，私聊无群文件区兜底 → 收到即下载到本机。
    /// 保存位置：主程序 data/received_files/&lt;会话ID&gt;/&lt;文件名&gt;；失败返回 null（占位提示，不影响消息流程）。</summary>
    private async Task<string?> TryDownloadFileAsync(string chatId, string url, string fileName, long size)
    {
        const long MaxBytes = 2L * 1024 * 1024 * 1024;   // 2GB 上限，超大文件放弃即时下载
        if (size > MaxBytes) return null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(_uploadTimeoutSeconds) };
            var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var safe = new string(fileName.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '（' or '）' or ' ').ToArray()).Trim();
            if (safe.Length == 0) safe = "file";
            var safeChat = new string(chatId.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
            var dir = Path.Combine(_ctx.DataDir, "received_files", safeChat);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, safe);
            await using (var fs = File.Create(path))
                await resp.Content.CopyToAsync(fs);
            var len = new FileInfo(path).Length;
            if (len > MaxBytes) { try { File.Delete(path); } catch { } return null; }
            return path;
        }
        catch { return null; }
    }

    /// <summary>按 media.supported_formats 过滤图片资源。
    /// 规则：扩展名存在且不在支持列表 → 拒绝；无扩展名（QQ CDN 链接）→ 放行。</summary>
    private bool IsSupportedImage(string source)
    {
        var path = source.Split('?', '#')[0];
        var ext = System.IO.Path.GetExtension(path);
        return ext.Length == 0 || _supportedFormats.Contains(ext);
    }

    public async Task SendMessageAsync(ResponseData response)
    {
        // 会话 ID 兼容两种形式：qq_private_123 / qq_<账号>_private_123（按后两段解析）
        var parts = response.ChatId.Split('_');
        if (parts.Length < 3 || parts[0] != "qq") return;

        // 多客户端并存：只发送属于本客户端的会话（账号段=本机机器人 QQ 号）；
        // 官方QQBot 等其它客户端的会话 ID 由各自端口处理，避免越界解析失败刷错误日志
        var accountSeg = parts[1];
        if (!_botIds.IsEmpty && accountSeg != "private" && accountSeg != "group" && !_botIds.ContainsKey(accountSeg))
            return;

        var targetType = parts[^2];
        var targetId = parts[^1];

        var segments = new JsonArray();
        switch (response.Content)
        {
            case string s when s.Length > 0:
                segments.Add(Segment("text", new JsonObject { ["text"] = s }));
                break;
            case IEnumerable<ContentPart> contentParts:
                foreach (var p in contentParts)
                {
                    if (p.Type == "text" && !string.IsNullOrEmpty(p.Text))
                        segments.Add(Segment("text", new JsonObject { ["text"] = p.Text }));
                    else if (p.Type == "image_url" && !string.IsNullOrEmpty(p.ImageUrl?.Url))
                        segments.Add(Segment("image", new JsonObject
                        {
                            ["file"] = p.ImageUrl!.Url,
                            ["url"] = p.ImageUrl.Url,
                        }));
                }
                break;
        }
        if (segments.Count == 0) return;

        var action = targetType == "private" ? "send_private_msg" : "send_group_msg";
        var payload = new JsonObject
        {
            ["action"] = action,
            ["params"] = new JsonObject
            {
                [targetType == "private" ? "user_id" : "group_id"] = long.Parse(targetId),
                ["message"] = segments,
                ["auto_escape"] = false,
            },
        };

        if (_ws is { State: WebSocketState.Open })
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _ctx.Token);
                return;
            }
            catch (Exception ex) { _log.Warn($"WS 发送失败，回退 HTTP: {ex.Message}"); }
        }

        try
        {
            var httpResponse = await _http.PostAsync(
                $"{_apiUrl.TrimEnd('/')}/{action}",
                new StringContent(payload["params"]!.ToJsonString(), Encoding.UTF8, "application/json"));
            if (!httpResponse.IsSuccessStatusCode)
                _log.Error($"HTTP 发送失败: {(int)httpResponse.StatusCode}");
        }
        catch (Exception ex) { _log.Error($"HTTP 发送异常: {ex.Message}"); }
    }

    private static JsonObject Segment(string type, JsonObject data) => new()
    {
        ["type"] = type,
        ["data"] = data,
    };

    public Task<bool> IsConnectedAsync()
        => Task.FromResult(_ws is { State: WebSocketState.Open });

    public async Task StopAsync()
    {
        _receiveCts?.Cancel();
        _receiveCts?.Dispose();
        _receiveCts = null;
        if (_ws != null)
        {
            try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "stopping", CancellationToken.None); }
            catch { }
            _ws.Dispose();
            _ws = null;
        }
        try { _http.Dispose(); } catch { }
        _httpDisposed = true;
        _lastStartAt = DateTime.MinValue;   // 停止即清除重复启动护栏——宿主"停→起"序列必须能重新连接
        _log.Info($"ChatQQ 客户端端口已停止");
    }
}
