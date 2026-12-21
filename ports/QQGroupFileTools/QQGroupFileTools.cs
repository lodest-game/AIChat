using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Ports.QQGroupFiles;

/// <summary>
/// ChatQQ/OneBot v11 群文件工具集：
///  - qq_group_file_list      列出群文件（根目录 / 指定文件夹）
///  - qq_group_file_download  下载群文件区指定文件（get_group_file_url → 按需下载 → 本地落盘）
/// 设计：工具端口自带最小 OneBot WS 客户端（连接 ws_url、发 action 等 echo、事件帧忽略），主程序零改动。
/// 私聊文件由客户端端口即时下载（消息中直接给本机路径）；群聊消息文件仅保留文件名占位，
/// 需要 AI 处理的文件由群友上传到群文件区，经本工具集下载。
/// 下载文件保存在本端口目录 QQGroupFile_tools_data/downloads/&lt;会话ID&gt;/ 下，可交给沙箱工具等后续处理。
/// </summary>

/// <summary>公共配置与工具集静态状态。</summary>
internal static class QQGroupFileStore
{
    public static string RootDir { get; } =
        Path.Combine(Path.GetDirectoryName(typeof(QQGroupFileStore).Assembly.Location)!, "QQGroupFile_tools_data");

    public static string WsUrl { get; private set; } = "ws://127.0.0.1:3001";
    public static string Token { get; private set; } = "";
    public static int TimeoutSeconds { get; private set; } = 90;
    public static long MaxBytes { get; private set; } = 2L * 1024 * 1024 * 1024;

    static QQGroupFileStore()
    {
        try
        {
            var configPath = Path.ChangeExtension(typeof(QQGroupFileStore).Assembly.Location, ".json");
            if (File.Exists(configPath))
            {
                var cfg = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
                WsUrl = cfg?["connection"]?["ws_url"]?.GetValue<string>() ?? WsUrl;
                Token = cfg?["connection"]?["token"]?.GetValue<string>() ?? "";
                TimeoutSeconds = Math.Clamp(cfg?["connection"]?["timeout_seconds"]?.GetValue<int>() ?? 90, 10, 300);
                MaxBytes = cfg?["download"]?["max_bytes"]?.GetValue<long>() ?? MaxBytes;
            }
        }
        catch { /* 配置损坏用默认值 */ }
        try { Directory.CreateDirectory(RootDir); } catch { }
    }

    /// <summary>从会话 ID 解析群号（qq_&lt;bot&gt;_group_&lt;gid&gt;）；非群聊返回 null。</summary>
    public static long? TryParseGroup(string chatId)
    {
        var m = System.Text.RegularExpressions.Regex.Match(chatId, @"^qq_\d+_group_(\d+)$");
        return m.Success && long.TryParse(m.Groups[1].Value, out var gid) ? gid : null;
    }

    public static string DownloadDir(string chatId)
    {
        var safe = new string(chatId.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        if (safe.Length == 0) safe = "default";
        return Path.Combine(RootDir, "downloads", safe);
    }

    /// <summary>文件名清洗（保留常见安全字符与中文）。</summary>
    public static string Sanitize(string name)
    {
        var s = new string(name.Where(c => char.IsLetterOrDigit(c)
            || c is '.' or '-' or '_' or '（' or '）' or '，' or ' ' or '·').ToArray()).Trim();
        return s.Length == 0 ? "download" : s;
    }
}

/// <summary>最小 OneBot v11 WS 客户端：连接 → 发 action（带 echo）→ 等待匹配响应；事件帧直接忽略。</summary>
internal sealed class OneBotClient : IAsyncDisposable
{
    private ClientWebSocket? _ws;
    private readonly Dictionary<string, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _echo;

    private async Task ConnectAsync()
    {
        if (_ws is { State: WebSocketState.Open }) return;
        try { _ws?.Dispose(); } catch { }
        var ws = new ClientWebSocket();
        if (!string.IsNullOrEmpty(QQGroupFileStore.Token))
            ws.Options.SetRequestHeader("Authorization", $"Bearer {QQGroupFileStore.Token}");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(new Uri(QQGroupFileStore.WsUrl), cts.Token);
        _ws = ws;
        _ = Task.Run(DrainAsync);
    }

    private async Task DrainAsync()
    {
        var buf = new byte[64 * 1024];
        var ms = new MemoryStream();
        try
        {
            while (_ws is { } ws && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                var text = Encoding.UTF8.GetString(ms.ToArray());
                JsonObject? obj = null;
                try { obj = JsonNode.Parse(text) as JsonObject; } catch { }
                var echo = obj?["echo"]?.GetValue<string>();
                if (echo != null && _pending.TryGetValue(echo, out var tcs))
                {
                    _pending.Remove(echo);
                    tcs.TrySetResult(obj!);
                }
                // 事件帧：本工具不消费，忽略
            }
        }
        catch { /* 连接断开 */ }
        lock (_pending)
        {
            foreach (var kv in _pending.ToList())
            {
                _pending.Remove(kv.Key);
                kv.Value.TrySetResult(new JsonObject
                {
                    ["status"] = "failed",
                    ["retcode"] = 1,
                    ["data"] = new JsonObject { ["message"] = "OneBot WebSocket 连接断开" },
                });
            }
        }
        try { _ws?.Dispose(); } catch { }
        _ws = null;
    }

    public async Task<JsonObject> CallAsync(string action, JsonObject parameters)
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await ConnectAsync();
                var echo = "f" + Interlocked.Increment(ref _echo);
                var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_pending) _pending[echo] = tcs;
                var req = new JsonObject { ["action"] = action, ["params"] = parameters, ["echo"] = echo };
                var bytes = Encoding.UTF8.GetBytes(req.ToJsonString());
                await _sendLock.WaitAsync();
                try
                {
                    await _ws!.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
                }
                finally { _sendLock.Release(); }
                var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(QQGroupFileStore.TimeoutSeconds)));
                if (done != tcs.Task)
                {
                    lock (_pending) _pending.Remove(echo);
                    return new JsonObject
                    {
                        ["status"] = "failed",
                        ["retcode"] = 1,
                        ["data"] = new JsonObject { ["message"] = $"动作 {action} 超时（{QQGroupFileStore.TimeoutSeconds} 秒）" },
                    };
                }
                return await tcs.Task;
            }
            catch { /* 连接失败 → 重试一次 */ }
        }
        return new JsonObject
        {
            ["status"] = "failed",
            ["retcode"] = 1,
            ["data"] = new JsonObject { ["message"] = $"动作 {action} 失败：无法连接 OneBot 服务 {QQGroupFileStore.WsUrl}" },
        };
    }

    public async ValueTask DisposeAsync()
    {
        try { _ws?.Dispose(); } catch { }
        await Task.CompletedTask;
    }
}

/// <summary>共享的 OneBot 连接（进程级单例）。</summary>
internal static class OneBot
{
    private static readonly Lazy<OneBotClient> Lazy = new(() => new OneBotClient());
    public static OneBotClient Client => Lazy.Value;
}

/// <summary>列出群文件（根目录或指定文件夹）。</summary>
public sealed class ChatQQGroupFileListTool : ITool
{
    public string Name => "qq_group_file_list";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "列出本群「群文件」区域的文件与文件夹（根目录或指定文件夹）。当群友要求你处理群文件区的文件（例如'用群里上传的 MC 服务端开服'），先用本工具列出文件，再用 qq_group_file_download 下载指定文件。返回 file_id 与 folder_id 供后续工具使用。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["folder_id"] = new JsonObject { ["type"] = "string", ["description"] = "可选：文件夹 ID；不填则列根目录" },
            },
        },
        TimeoutSeconds = 180,
        MaxRetries = 1,
    };

    public async Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var gid = QQGroupFileStore.TryParseGroup(request.ChatId);
        if (gid == null)
            return Fail(request, "本工具仅群聊可用。");
        var folder = request.Arguments.TryGetValue("folder_id", out var f) ? f.GetString() ?? "" : "";
        var parameters = new JsonObject { ["group_id"] = gid.Value, ["file_count"] = 50 };
        if (folder.Length > 0) parameters["folder_id"] = folder;
        var action = folder.Length > 0 ? "get_group_files_by_folder" : "get_group_root_files";
        var resp = await OneBot.Client.CallAsync(action, parameters);
        if ((resp["status"]?.GetValue<string>() ?? "") != "ok")
            return Fail(request, (resp["data"]?["message"]?.GetValue<string>() ?? resp["message"]?.GetValue<string>()) ?? "未知错误");

        var lines = new List<string>();
        var folders = resp["data"]?["folders"] as JsonArray ?? new JsonArray();
        foreach (var node in folders)
            if (node is JsonObject fo)
                lines.Add($"📁 {fo["folder_name"]?.GetValue<string>()} | folder_id={fo["folder_id"]?.GetValue<string>()} | 文件数 {fo["total_file_count"]?.GetValue<int>() ?? 0}");
        var files = resp["data"]?["files"] as JsonArray ?? new JsonArray();
        foreach (var node in files)
        {
            if (node is not JsonObject fi) continue;
            lines.Add($"{fi["file_name"]?.GetValue<string>()} | file_id={fi["file_id"]?.GetValue<string>()} | {fi["file_size"]?.GetValue<long>() ?? 0} 字节 | 上传者:{fi["uploader_name"]?.GetValue<string>() ?? "未知"}");
        }
        if (lines.Count == 0) lines.Add("（群文件区为空）");
        if (lines.Count > 60)
        {
            var more = lines.Count - 60;
            lines = lines.Take(60).ToList();
            lines.Add($"……还有 {more} 项未列出，可用 folder_id 缩小范围");
        }
        return new ToolCallResult
        {
            ToolCallId = request.ToolCallId,
            Name = request.Name,
            Content = "群文件列表：\n" + string.Join("\n", lines),
        };
    }

    private static ToolCallResult Fail(ToolCallRequest request, string message)
        => new()
        {
            ToolCallId = request.ToolCallId,
            Name = request.Name,
            Content = $"【群文件】{message}",
            Success = false,
        };
}

/// <summary>下载群文件区的指定文件（get_group_file_url → 按需下载 → 本地落盘）。</summary>
public sealed class ChatQQGroupFileDownloadTool : ITool
{
    public string Name => "qq_group_file_download";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "下载本群「群文件」区域中的指定文件到本机。典型场景：群友把文件上传到群文件区（如 MC 服务端整合包），请求你用该文件做事——先用 qq_group_file_list 拿到 file_id（或用文件名匹配），再调用本工具下载；返回本地绝对路径，可交给沙箱工具或其它工具继续处理。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["file_id"] = new JsonObject { ["type"] = "string", ["description"] = "群文件的 file_id（来自 qq_group_file_list）；或直接填文件名（大小写不敏感）按列表匹配" },
                ["file_name"] = new JsonObject { ["type"] = "string", ["description"] = "可选：保存时使用的文件名（缺省用 file_id 命名或自动匹配到的文件名）" },
            },
            ["required"] = new JsonArray("file_id"),
        },
        TimeoutSeconds = 600,
        MaxRetries = 1,
    };

    public async Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var gid = QQGroupFileStore.TryParseGroup(request.ChatId);
        if (gid == null)
            return Fail(request, "本工具仅群聊可用。");
        var target = request.Arguments.TryGetValue("file_id", out var f) ? f.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(target))
            return Fail(request, "缺少 file_id（或文件名）参数。");

        // 若是文件名而非 file_id：拉取根目录列表匹配
        string fileId = target;
        string saveName = request.Arguments.TryGetValue("file_name", out var n) ? n.GetString() ?? "" : "";
        if (fileId.Contains('/') || !fileId.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
        {
            var listResp = await OneBot.Client.CallAsync("get_group_root_files",
                new JsonObject { ["group_id"] = gid.Value, ["file_count"] = 50 });
            if ((listResp["status"]?.GetValue<string>() ?? "") == "ok")
            {
                var files = listResp["data"]?["files"] as JsonArray ?? new JsonArray();
                foreach (var node in files)
                {
                    if (node is not JsonObject fi) continue;
                    var name = fi["file_name"]?.GetValue<string>() ?? "";
                    if (name.Contains(fileId, StringComparison.OrdinalIgnoreCase))
                    {
                        fileId = fi["file_id"]?.GetValue<string>() ?? "";
                        if (saveName.Length == 0) saveName = name;
                        break;
                    }
                }
            }
            if (fileId == target)
                return Fail(request, $"未在群文件根目录找到名为“{target}”的文件（子文件夹里的文件请先用 qq_group_file_list 列出再取 file_id）。");
        }

        var resp = await OneBot.Client.CallAsync("get_group_file_url",
            new JsonObject { ["group_id"] = gid.Value, ["file_id"] = fileId });
        if ((resp["status"]?.GetValue<string>() ?? "") != "ok")
            return Fail(request, (resp["data"]?["message"]?.GetValue<string>() ?? resp["message"]?.GetValue<string>()) ?? "获取下载链接失败");
        var url = resp["data"]?["url"]?.GetValue<string>() ?? "";
        if (url.Length == 0) return Fail(request, "返回的下载链接为空。");
        if (saveName.Length == 0) saveName = fileId;
        saveName = QQGroupFileStore.Sanitize(saveName);
        return await DownloadToDisk(request, url, saveName);
    }

    private static async Task<ToolCallResult> DownloadToDisk(ToolCallRequest request, string url, string saveName)
    {
        if (url.Length == 0) return Fail(request, "下载链接为空。");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
                return Fail(request, $"下载失败：HTTP {(int)resp.StatusCode}（下载链接可能已失效，可重新获取后再试）");
            var dir = QQGroupFileStore.DownloadDir(request.ChatId);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, saveName);
            await using (var fs = File.Create(path))
                await resp.Content.CopyToAsync(fs);
            var len = new FileInfo(path).Length;
            if (len > QQGroupFileStore.MaxBytes)
            {
                try { File.Delete(path); } catch { }
                return Fail(request, $"下载完成但文件 {len} 字节超过上限 {QQGroupFileStore.MaxBytes} 字节，已删除。");
            }
            return new ToolCallResult
            {
                ToolCallId = request.ToolCallId,
                Name = request.Name,
                Content = $"已下载：{path}（{len} 字节）。文件已保存到本机，可交给沙箱工具或其它工具继续处理。",
            };
        }
        catch (Exception ex)
        {
            return Fail(request, $"下载异常：{ex.Message}");
        }
    }

    private static ToolCallResult Fail(ToolCallRequest request, string message)
        => new()
        {
            ToolCallId = request.ToolCallId,
            Name = request.Name,
            Content = $"【群文件下载失败】{message}",
            Success = false,
        };
}
