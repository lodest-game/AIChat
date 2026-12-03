using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using AIChat.Core.Contracts;
using AIChat.Core.Util;

namespace AIChat.Ports.OfficialQQ;

/// <summary>
/// 官方 QQ 机器人客户端端口（腾讯 QQ 开放平台 API v2 自包含实现）。
/// - 凭证：AppID + AppSecret 自动换取 access_token（2 小时）并定时刷新，API 与网关均用 `QQBot &lt;token&gt;` 鉴权；
/// - 网关：WebSocket（op10 Hello → op2 Identify → op0 事件下发 → op1 心跳 → 断线 op6 Resume）；
/// - 事件：C2C_MESSAGE_CREATE（单聊）、GROUP_MESSAGE_CREATE（群消息全量模式，@ 判定 mentions.is_you）、
///   GROUP_AT_MESSAGE_CREATE（仅非全量模式使用）；
/// - 响应：被动回复（带 msg_id，5 分钟窗口）优先，过期自动退化为主动消息；
/// - 群聊消息解析：发言者昵称（member_nickname）前缀、@提及还原为昵称、图片/语音/视频/群文件/卡片占位、
///   纯图归属标注（方案 A：归属文字由客户端加工，主程序零加工）；
/// - 事件消费：逐消息独立分发（不等待管线），会话间并行由主程序保证。
/// 配置模板：与 dll 同名的 OfficialQQ_client.json（首次启动自动生成）。
/// </summary>
public sealed class OfficialQQClient : IClient, IConfigDefaults
{
    public string Id => "OfficialQQ";

    public IReadOnlyList<string> PlatformPrefixes { get; } = new[] { "qq" };

    /// <summary>配置默认值：宿主加载端口时即补齐（无需启动系统），设置页立即可见。</summary>
    public JsonObject ConfigDefaults => new()
    {
        ["auth"] = new JsonObject
        {
            ["app_id"] = "",
            ["app_secret"] = "",
        },
        ["connection"] = new JsonObject
        {
            ["api_base"] = "https://api.bot.qq.com",
            ["gateway_url"] = "",
            ["reconnect_interval"] = 5,
            ["max_reconnect_attempts"] = 3,
        },
        ["event"] = new JsonObject
        {
            ["full_mode"] = true,
        },
        ["response"] = new JsonObject
        {
            ["bot_qq"] = "",
            ["respond_to_all"] = false,
            ["respond_to_all_probability"] = 0.1,
        },
    };

    // 群聊与单聊事件（全量群消息 + @消息 + 单聊）统一为一个 intent 位
    private const int IntentGroupAndC2C = 1 << 25;   // GROUP_AND_C2C_EVENT = 33554432
    private const int MaxTextLength = 3800;          // 群消息长度上限（40054007 超限保护）

    private HttpClient _http = new();
    private bool _httpDisposed;                      // StopAsync 释放后端口被监控重启复用同一实例的标记
    private DateTime _lastStartAt = DateTime.MinValue;   // 短时间重复启动护栏（防监控重启循环刷屏）
    private ILogSink _log = null!;
    private ClientStartContext _ctx = null!;
    private CancellationTokenSource? _cts;

    private ClientWebSocket? _ws;
    private string _apiBase = "https://api.bot.qq.com";
    private string _gatewayUrl = "wss://api.bot.qq.com/websocket";
    private int _reconnectIntervalSeconds = 5;
    private int _maxReconnectAttempts = 3;
    private bool _fullMode = true;
    private string _appId = "";
    private string _appSecret = "";
    private bool _respondToAll;
    private double _respondToAllProbability = 0.1;
    private readonly Random _random = new();

    // access_token（AppID+AppSecret 换取，7200 秒有效期，到期前 120 秒自动刷新）
    private string _accessToken = "";
    private DateTime _tokenExpireAt = DateTime.MinValue;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);

    // 网关会话（断线 Resume 用）
    private string _sessionId = "";
    private long? _lastSeq;
    private string _botId = "";           // READY 返回的机器人 ID（会话 ID 标识）
    private int _heartbeatMs = 41250;
    private DateTime _lastAckAt = DateTime.MinValue;

    // 被动回复窗口：群 4 分钟 / 私聊 55 分钟（官方 5/60 分钟，留余量）
    private readonly ConcurrentDictionary<string, (string MsgId, int Seq, DateTime At)> _passive = new();

    // 事件去重 + 事件队列（接收循环只收帧，事件独立分发，不阻塞收帧）
    private readonly ConcurrentDictionary<string, byte> _dedupSeen = new();
    private long _dedupCount;
    private Channel<(string T, string S, JsonObject D)>? _eventChannel;

    public async Task StartAsync(ClientStartContext context)
    {
        _ctx = context;
        _log = context.Log;

        // 端口重启复用同一实例：重建已被 StopAsync 释放的 HttpClient，
        // 并防止监控在短时间内反复重启导致"连接失败/对象已释放"刷屏与无谓消耗
        if (_httpDisposed)
        {
            _http = new HttpClient();
            _httpDisposed = false;
        }
        if (DateTime.UtcNow - _lastStartAt < TimeSpan.FromSeconds(10))
        {
            _log.Debug("官方QQBot 短时间重复启动，跳过本轮连接尝试");
            return;
        }
        _lastStartAt = DateTime.UtcNow;

        EnsureConfigFields(context);

        _apiBase = context.Config["connection"]?["api_base"]?.GetValue<string>() ?? "https://api.bot.qq.com";
        _gatewayUrl = context.Config["connection"]?["gateway_url"]?.GetValue<string>() ?? "wss://api.bot.qq.com/websocket";
        _reconnectIntervalSeconds = context.Config["connection"]?["reconnect_interval"]?.GetValue<int>() ?? 5;
        _maxReconnectAttempts = context.Config["connection"]?["max_reconnect_attempts"]?.GetValue<int>() ?? 3;
        _fullMode = context.Config["event"]?["full_mode"]?.GetValue<bool>() ?? true;
        _appId = context.Config["auth"]?["app_id"]?.GetValue<string>() ?? "";
        _appSecret = context.Config["auth"]?["app_secret"]?.GetValue<string>() ?? "";
        _botId = context.Config["response"]?["bot_qq"]?.GetValue<string>() ?? "";
        _respondToAll = context.Config["response"]?["respond_to_all"]?.GetValue<bool>() ?? false;
        _respondToAllProbability = context.Config["response"]?["respond_to_all_probability"]?.GetValue<double>() ?? 0.1;

        if (string.IsNullOrWhiteSpace(_appId) || string.IsNullOrWhiteSpace(_appSecret))
        {
            _log.Warn("官方QQBot 未配置：请在端口配置中填写 auth.app_id 与 auth.app_secret（q.qq.com 管理端获取）");
            return;
        }

        try
        {
            await GetAccessTokenAsync(force: true);
        }
        catch (Exception ex)
        {
            _log.Error($"官方QQBot 获取 access_token 失败: {ex.Message}");
            return;
        }

        await ConnectWithRetryAsync();
        if (_ws is { State: WebSocketState.Open })
        {
            _cts = new CancellationTokenSource();
            _eventChannel = Channel.CreateBounded<(string, string, JsonObject)>(new BoundedChannelOptions(512)
            {
                FullMode = BoundedChannelFullMode.DropOldest,   // 事件风暴防护：队列满时丢最旧的，接收循环永不阻塞
                SingleReader = true,
            });
            _ = Task.Run(() => ConsumeEventsAsync(_cts.Token));
            _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
            _ = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
        }
    }

    /// <summary>配置模板 + 旧配置自动补齐。单一模板来源：ConfigDefaults。</summary>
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

    // ---------------- 凭证（AppID+AppSecret → access_token，自动刷新） ----------------

    private async Task GetAccessTokenAsync(bool force = false)
    {
        await _tokenGate.WaitAsync();
        try
        {
            if (!force && DateTime.UtcNow < _tokenExpireAt.AddSeconds(-120)) return;

            var payload = new JsonObject
            {
                ["appId"] = _appId,
                ["clientSecret"] = _appSecret,
            };
            var response = await _http.PostAsync(
                $"{_apiBase.TrimEnd('/')}/app/getAppAccessToken",
                new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
            var body = await response.Content.ReadAsStringAsync();
            var node = JsonNode.Parse(body) as JsonObject ?? new JsonObject();

            // 业务错误通过响应体 code 返回（HTTP 仍可能 200），不能只依赖状态码
            var bizCode = ReadNumber(node["code"]);
            if (bizCode is not null and not 0)
                throw new InvalidOperationException($"业务错误 {bizCode}: {node["message"]?.GetValue<string>() ?? ""}");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {body[..Math.Min(body.Length, 120)]}");

            _accessToken = node["access_token"]?.GetValue<string>() ?? "";
            var expires = ReadNumber(node["expires_in"]) ?? 7200;
            if (string.IsNullOrWhiteSpace(_accessToken))
                throw new InvalidOperationException("响应缺少 access_token");
            _tokenExpireAt = DateTime.UtcNow.AddSeconds(expires);
            _log.Info($"官方QQBot access_token 已获取（有效期 {expires} 秒）");
        }
        finally { _tokenGate.Release(); }
    }

    /// <summary>官方接口的数值字段可能以字符串下发（如 expires_in），统一按数字/数字字符串解析。</summary>
    private static long? ReadNumber(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var sp)) return sp;
        return null;
    }

    // ---------------- 网关连接 ----------------

    private async Task ConnectWithRetryAsync()
    {
        for (int attempt = 1; attempt <= _maxReconnectAttempts; attempt++)
        {
            try
            {
                await GetAccessTokenAsync();
                if (string.IsNullOrWhiteSpace(_gatewayUrl) ||
                    !_gatewayUrl.StartsWith("wss", StringComparison.OrdinalIgnoreCase))
                    _gatewayUrl = await FetchGatewayUrlAsync();

                _ws?.Dispose();
                _ws = new ClientWebSocket();
                await _ws.ConnectAsync(new Uri(_gatewayUrl), _ctx.Token);

                // 有会话 ID 则 Resume（补发遗漏事件），否则 Identify
                if (!string.IsNullOrEmpty(_sessionId))
                    await SendWsAsync(new JsonObject
                    {
                        ["op"] = 6,
                        ["d"] = new JsonObject
                        {
                            ["token"] = $"QQBot {_accessToken}",
                            ["session_id"] = _sessionId,
                            ["seq"] = _lastSeq ?? 0,
                        },
                    });
                else
                    await SendWsAsync(new JsonObject
                    {
                        ["op"] = 2,
                        ["d"] = new JsonObject
                        {
                            ["token"] = $"QQBot {_accessToken}",
                            ["intents"] = IntentGroupAndC2C,
                            ["shard"] = new JsonArray(0, 1),
                        },
                    });
                _log.Info($"官方QQBot WebSocket 已连接: {_gatewayUrl} (第{attempt}次尝试{(string.IsNullOrEmpty(_sessionId) ? "" : "，Resume")})");
                return;
            }
            catch (Exception ex)
            {
                _sessionId = "";   // 连接层失败时下次走全新 Identify
                _log.Error($"官方QQBot WebSocket 连接失败 ({attempt}/{_maxReconnectAttempts}): {ex.Message}");
                if (attempt < _maxReconnectAttempts)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(_reconnectIntervalSeconds), _ctx.Token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
        _log.Error($"官方QQBot WebSocket 连接失败，已达最大重试次数: {_gatewayUrl}");
    }

    /// <summary>调用 /gateway 接口获取网关地址（失败时保持默认值）。</summary>
    private async Task<string> FetchGatewayUrlAsync()
    {
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{_apiBase.TrimEnd('/')}/gateway");
            request.Headers.TryAddWithoutValidation("Authorization", $"QQBot {_accessToken}");
            var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            var node = JsonNode.Parse(body) as JsonObject;
            if (node?["url"]?.GetValue<string>() is { Length: > 0 } url && url.StartsWith("wss", StringComparison.OrdinalIgnoreCase))
                return url;
        }
        catch (Exception ex) { _log.Warn($"官方QQBot 获取网关地址失败，使用默认值: {ex.Message}"); }
        return "wss://api.bot.qq.com/websocket";
    }

    private async Task SendWsAsync(JsonObject payload)
    {
        if (_ws is not { State: WebSocketState.Open }) return;
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _ctx.Token);
    }

    // ---------------- 接收 / 心跳 ----------------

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
                    _log.Warn("官方QQBot 服务端主动关闭了连接");
                    break;
                }
                var text = Encoding.UTF8.GetString(ms.ToArray());
                await HandleFrameAsync(text);
            }
            catch (OperationCanceledException) { break; }
            catch (WebSocketException ex)
            {
                _log.Warn($"官方QQBot WebSocket 连接异常: {ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                _log.Error($"官方QQBot 消息帧处理异常: {ex.Message}");
            }
        }
        _log.Warn("官方QQBot WebSocket 接收循环已退出（宿主监控将尝试重连）");
    }

    private async Task HandleFrameAsync(string text)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch { _log.Debug($"官方QQBot 忽略非 JSON 帧: {text[..Math.Min(text.Length, 80)]}"); return; }
        if (node is not JsonObject obj) return;

        _log.Debug($"收到 WS 帧: {text[..Math.Min(text.Length, 1500)]}");

        var op = obj["op"]?.GetValue<int>() ?? -1;
        var d = obj["d"] as JsonObject ?? new JsonObject();
        var t = obj["t"]?.GetValue<string>() ?? "";
        if (obj["s"] is JsonValue s) _lastSeq = s.TryGetValue<long>(out var sv) ? sv : _lastSeq;

        switch (op)
        {
            case 10:   // Hello：心跳周期
                _heartbeatMs = d["heartbeat_interval"]?.GetValue<int>() ?? 41250;
                _log.Info($"官方QQBot 网关 Hello（心跳周期 {_heartbeatMs} ms）");
                break;
            case 0:    // 事件下发 / READY / RESUMED
                if (t == "READY")
                {
                    _sessionId = d["session_id"]?.GetValue<string>() ?? "";
                    _botId = d["user"]?["id"]?.GetValue<string>() ?? _botId;
                    _log.Info($"官方QQBot 就绪: 机器人ID={_botId}, 昵称={d["user"]?["username"]?.GetValue<string>() ?? ""}");
                }
                else if (t == "RESUMED")
                {
                    _log.Info("官方QQBot 会话已恢复（Resume 成功）");
                }
                else
                {
                    _eventChannel?.Writer.TryWrite((t, obj["s"]?.ToJsonString() ?? "", (JsonObject)d.DeepClone()));
                }
                break;
            case 11:   // 心跳 ACK
                _lastAckAt = DateTime.UtcNow;
                break;
            case 9:    // 会话失效
                _log.Warn($"官方QQBot 会话失效（{d.ToJsonString()[..Math.Min(d.ToJsonString().Length, 120)]}），需重新 Identify");
                _sessionId = "";
                try { await _ws!.CloseAsync(WebSocketCloseStatus.NormalClosure, "invalid session", CancellationToken.None); } catch { }
                break;
            default:
                _log.Debug($"官方QQBot 未处理帧 op={op}");
                break;
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(_heartbeatMs), ct); }
            catch (OperationCanceledException) { break; }

            // 凭证快到期的主动刷新（刷新窗口 120 秒）
            try { await GetAccessTokenAsync(); }
            catch (Exception ex) { _log.Warn($"官方QQBot 刷新 access_token 失败: {ex.Message}"); }

            if (_ws is not { State: WebSocketState.Open }) continue;
            try
            {
                await SendWsAsync(new JsonObject { ["op"] = 1, ["d"] = _lastSeq ?? 0 });
                // 长时间未收到 ACK 判定连接半开：主动断开，交给宿主监控重连
                if (_lastAckAt != DateTime.MinValue && (DateTime.UtcNow - _lastAckAt).TotalMilliseconds > _heartbeatMs * 2.5)
                {
                    _log.Warn("官方QQBot 心跳 ACK 超时，主动断开等待重连");
                    try { await _ws.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "heartbeat timeout", CancellationToken.None); } catch { }
                }
            }
            catch (Exception ex) { _log.Warn($"官方QQBot 心跳发送异常: {ex.Message}"); }
        }
    }

    // ---------------- 事件分发（逐消息独立，不阻塞；会话间并行由主程序保证） ----------------
    // 事件风暴防护：并发闸门（最多 16 个在途）+ 有界队列（512，满时丢最旧）——风暴时丢弃超额事件而非拖垮线程池/GUI。

    private async Task ConsumeEventsAsync(CancellationToken ct)
    {
        var gate = new SemaphoreSlim(16, 16);
        var droppedSince = DateTime.MinValue;
        try
        {
            await foreach (var (t, _, d) in _eventChannel!.Reader.ReadAllAsync(ct))
            {
                if (!await gate.WaitAsync(0))
                {
                    if (DateTime.UtcNow - droppedSince > TimeSpan.FromSeconds(30))
                    {
                        droppedSince = DateTime.UtcNow;
                        _log.Warn("官方QQBot 事件风暴：并发处理已满，丢弃部分事件（30 秒内只提示一次）");
                    }
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await HandleEventAsync(t, d); }
                    catch (Exception ex) { _log.Error($"官方QQBot 事件处理异常: {ex.Message}"); }
                    finally { gate.Release(); }
                }, ct);
            }
        }
        catch (OperationCanceledException) { /* 停止 */ }
    }

    private async Task HandleEventAsync(string eventType, JsonObject d)
    {
        switch (eventType)
        {
            case "GROUP_ADD_ROBOT":
                _log.Info($"官方QQBot 已加入群聊: group_openid={d["group_openid"]?.GetValue<string>() ?? ""}");
                return;
            case "C2C_MESSAGE_CREATE":
                await HandleC2CAsync(d);
                return;
            case "GROUP_MESSAGE_CREATE":
                await HandleGroupAsync(d, forceAt: false);
                return;
            case "GROUP_AT_MESSAGE_CREATE":
                if (!_fullMode) await HandleGroupAsync(d, forceAt: true);   // 全量模式下由 GROUP_MESSAGE_CREATE 统一处理，避免重复
                return;
            default:
                _log.Debug($"官方QQBot 忽略事件: {eventType}");
                return;
        }
    }

    private async Task HandleC2CAsync(JsonObject d)
    {
        var userOpenId = d["author"]?["id"]?.GetValue<string>() ?? d["user_openid"]?.GetValue<string>() ?? "";
        if (userOpenId.Length == 0) return;
        if (!Dedup(d["id"]?.GetValue<string>() ?? "")) return;

        var (parts, _) = BuildContent(d, group: false, forceAt: false);
        var chatId = $"{AccountSeg()}private_{userOpenId}";
        RememberPassive(chatId, d["id"]?.GetValue<string>() ?? "");
        await _ctx.MessageCallback(new MessageData
        {
            ChatId = chatId,
            Content = parts,
            IsRespond = true,
            UserId = userOpenId,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
    }

    private async Task HandleGroupAsync(JsonObject d, bool forceAt)
    {
        var groupOpenId = d["group_openid"]?.GetValue<string>() ?? "";
        if (groupOpenId.Length == 0) return;
        if (!Dedup(d["id"]?.GetValue<string>() ?? "")) return;

        var (parts, atBot) = BuildContent(d, group: true, forceAt: forceAt);
        var isCommand = parts.Where(p => p.Type == "text").Select(p => p.Text ?? "")
            .FirstOrDefault()?.TrimStart().StartsWith('#') == true;
        bool respond = atBot || isCommand || (_respondToAll && _random.NextDouble() < _respondToAllProbability);

        var chatId = $"{AccountSeg()}group_{groupOpenId}";
        if (respond) RememberPassive(chatId, d["id"]?.GetValue<string>() ?? "");
        var authorId = d["author"]?["member_openid"]?.GetValue<string>() ?? d["author"]?["id"]?.GetValue<string>() ?? "";
        await _ctx.MessageCallback(new MessageData
        {
            ChatId = chatId,
            Content = parts,
            IsRespond = respond,
            UserId = authorId,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
    }

    /// <summary>消息去重：同 id 的重复事件直接丢弃（网关重放/重复推送保护）。</summary>
    private bool Dedup(string id)
    {
        if (string.IsNullOrEmpty(id)) return true;
        if (!_dedupSeen.TryAdd(id, 0)) return false;
        if (Interlocked.Increment(ref _dedupCount) > 4096)
        {
            _dedupSeen.Clear();
            Interlocked.Exchange(ref _dedupCount, 0);
        }
        return true;
    }

    /// <summary>会话 ID 的账号段：qq_<机器人ID>_。</summary>
    private string AccountSeg()
    {
        var seg = !string.IsNullOrEmpty(_botId) ? _botId : _appId;
        return $"qq_{seg}_";
    }

    // ---------------- 消息内容构建（发言人前缀 + @还原 + 附件占位；纯图归属标注） ----------------

    private static readonly Regex AtRegex = new("<@([^>]+)>", RegexOptions.Compiled);

    private (List<ContentPart> Parts, bool AtBot) BuildContent(JsonObject d, bool group, bool forceAt)
    {
        var texts = new List<string>();
        var parts = new List<ContentPart>();
        bool atBot = forceAt;

        // @提及：member_openid → 昵称
        var mentionNames = new Dictionary<string, string>();
        if (d["mentions"] is JsonArray mentions)
        {
            foreach (var m in mentions.OfType<JsonObject>())
            {
                var mid = m["member_openid"]?.GetValue<string>() ?? m["id"]?.GetValue<string>() ?? "";
                var name = m["member_nickname"]?.GetValue<string>() ?? m["username"]?.GetValue<string>() ?? "";
                if (mid.Length > 0 && name.Length > 0) mentionNames[mid] = name;
                if (m["is_you"]?.GetValue<bool>() == true) atBot = true;
            }
        }

        var content = d["content"]?.GetValue<string>() ?? "";
        content = AtRegex.Replace(content, m =>
        {
            var id = m.Groups[1].Value;
            if (id == "all") return "@全体成员";
            return mentionNames.TryGetValue(id, out var name) ? $"@{name}" : "@成员";
        });
        if (!string.IsNullOrWhiteSpace(content)) texts.Add(content.Trim());

        AddAttachments(d["attachments"], texts, parts);
        FlattenElements(d["msg_elements"], texts, parts);

        var arkName = d["ark_data"]?["ark_name"]?.GetValue<string>() ?? "";
        if (arkName.Length > 0) texts.Add($"[卡片：{arkName}]");

        if (texts.Count == 0 && parts.Count == 0) texts.Add("[消息]");

        var nick = d["author"]?["member_nickname"]?.GetValue<string>()
                   ?? d["author"]?["username"]?.GetValue<string>() ?? "群成员";
        var uid = d["author"]?["member_openid"]?.GetValue<string>() ?? d["author"]?["id"]?.GetValue<string>() ?? "";
        // 发言人行：昵称用于称呼，括号内账号 ID 用于唯一身份定位（拟人化工具集性格档案主键）
        var speaker = string.IsNullOrEmpty(uid) ? nick : $"{nick}({uid})";
        var combined = string.Join(" ", texts).Trim();
        // 私聊与群聊都要携带文字部分；群聊加"发言人"前缀（与 SL 端口方案 A 一致）
        if (combined.Length > 0)
        {
            var text = group ? $"发言人：{speaker}。\n发言内容：{combined}" : combined;
            parts.Insert(0, new ContentPart { Type = "text", Text = text });
        }

        // 群聊纯图归属标注（方案 A：信息结构由客户端加工；私聊裸图不加文字）
        var imageCount = parts.Count(p => p.Type == "image_url");
        if (group && imageCount > 0 && !parts.Any(p => p.Type == "text" && !string.IsNullOrWhiteSpace(p.Text)))
        {
            var note = imageCount == 1 ? "[图片]" : $"[图片×{imageCount}]";
            parts.Insert(0, new ContentPart { Type = "text", Text = $"发言人：{speaker}。\n发言内容：{note}" });
        }
        return (parts, atBot);
    }

    private static void AddAttachments(JsonNode? node, List<string> texts, List<ContentPart> parts)
    {
        if (node is not JsonArray arr) return;
        foreach (var att in arr.OfType<JsonObject>())
        {
            var ct = att["content_type"]?.GetValue<string>() ?? "";
            var url = att["url"]?.GetValue<string>() ?? "";
            var fname = att["filename"]?.GetValue<string>() ?? "";
            if (ct.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && url.Length > 0)
            {
                parts.Add(new ContentPart { Type = "image_url", ImageUrl = new ImageUrlRef { Url = url } });
            }
            else if (ct.Equals("voice", StringComparison.OrdinalIgnoreCase)) texts.Add("[语音]");
            else if (ct.StartsWith("video", StringComparison.OrdinalIgnoreCase)) texts.Add("[视频]");
            else if (ct.Equals("file", StringComparison.OrdinalIgnoreCase)) texts.Add(string.IsNullOrEmpty(fname) ? "[群文件]" : $"[群文件：{fname}]");
            else if (url.Length > 0 && fname.Length > 0) texts.Add($"[附件：{fname}]");
            else texts.Add("[附件]");
        }
    }

    private static void FlattenElements(JsonNode? node, List<string> texts, List<ContentPart> parts)
    {
        if (node is not JsonArray arr) return;
        foreach (var el in arr.OfType<JsonObject>())
        {
            var c = el["content"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrWhiteSpace(c)) texts.Add(c.Trim());
            AddAttachments(el["attachments"], texts, parts);
            FlattenElements(el["msg_elements"], texts, parts);
        }
    }

    // ---------------- 被动回复记录 ----------------

    private void RememberPassive(string chatId, string msgId)
    {
        if (string.IsNullOrEmpty(msgId)) return;
        var seq = 0;
        if (_passive.TryGetValue(chatId, out var prev) && prev.MsgId == msgId) seq = prev.Seq + 1;
        _passive[chatId] = (msgId, seq, DateTime.UtcNow);
    }

    private (string? MsgId, int Seq) TakePassive(string chatId, bool isPrivate)
    {
        if (!_passive.TryGetValue(chatId, out var p)) return (null, 0);
        var window = isPrivate ? TimeSpan.FromMinutes(55) : TimeSpan.FromMinutes(4);
        if (DateTime.UtcNow - p.At > window) { _passive.TryRemove(chatId, out _); return (null, 0); }
        return (p.MsgId, p.Seq);
    }

    // ---------------- 发送回复 ----------------

    public async Task SendMessageAsync(ResponseData response)
    {
        var segs = response.ChatId.Split('_');
        if (segs.Length < 3 || segs[0] != "qq") return;

        // 多客户端并存：只发送属于本客户端的会话（账号段=本机器人 ID），
        // 避免与 SnowLuma/NapCat 的会话互相误发
        var mine = !string.IsNullOrEmpty(_botId) ? _botId : _appId;
        if (!string.IsNullOrEmpty(mine) && segs[1] != mine) return;

        var kind = segs[^2];                 // private / group
        var target = segs[^1];
        if (kind is not ("private" or "group")) return;

        var text = response.Content switch
        {
            string s => s,
            IEnumerable<ContentPart> ps => string.Join("", ps.Where(p => p.Type == "text").Select(p => p.Text ?? "")),
            _ => "",
        };
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length > MaxTextLength) text = text[..MaxTextLength] + "…";

        try { await GetAccessTokenAsync(); }
        catch (Exception ex) { _log.Error($"官方QQBot 发送失败（token 获取异常）: {ex.Message}"); return; }

        var payload = new JsonObject { ["msg_type"] = 0, ["content"] = text };
        var (msgId, seq) = TakePassive(response.ChatId, isPrivate: kind == "private");
        if (msgId != null)
        {
            payload["msg_id"] = msgId;
            payload["msg_seq"] = seq;
        }

        var url = $"{_apiBase.TrimEnd('/')}/v2/{(kind == "private" ? "users" : "groups")}/{Uri.EscapeDataString(target)}/messages";
        var (ok, code) = await PostJsonAsync(url, payload);
        // 被动回复窗口过期 → 去掉 msg_id 重发一次（主动消息）
        if (!ok && msgId != null && code is "304103" or "40034005")
        {
            payload.Remove("msg_id");
            payload.Remove("msg_seq");
            (ok, _) = await PostJsonAsync(url, payload);
        }
        if (!ok) _log.Warn($"官方QQBot 发送失败（code={code}）: {response.ChatId}");
    }

    /// <summary>POST JSON 并解析业务错误（官方错误经响应体 code 返回，HTTP 可能仍为 200）。</summary>
    private async Task<(bool Ok, string Code)> PostJsonAsync(string url, JsonObject payload)
    {
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Authorization", $"QQBot {_accessToken}");
            var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (body.Length == 0) return (response.IsSuccessStatusCode, "");
            var node = JsonNode.Parse(body) as JsonObject;
            var biz = ReadNumber(node?["code"]);
            if (biz is not null and not 0) return (false, biz.Value.ToString());
            return (response.IsSuccessStatusCode, "");
        }
        catch (Exception ex)
        {
            _log.Error($"官方QQBot HTTP 异常: {ex.Message}");
            return (false, "");
        }
    }

    public Task<bool> IsConnectedAsync()
        => Task.FromResult(_ws is { State: WebSocketState.Open });

    public async Task StopAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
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
        _log.Info("官方QQBot 客户端端口已停止");
    }
}
