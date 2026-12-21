using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Ports.QQFileTools;

/// <summary>
/// QQ 文件上传工具集（OneBot v11 专属通道）：把本地文件（如沙箱构建产物）发送到 QQ 会话。适用于 NapCat、SnowLuma 等 OneBot v11 QQ 客户端端口。
///  - 仅适用于 QQ/OneBot 平台：经宿主路由到 QQ 客户端端口（NapCat/SnowLuma）
///    （OneBot 的 upload_private_file / upload_group_file），其它平台客户端不支持；
///  - file_path 支持绝对路径（如沙箱工作区产物），也支持相对文件名
///    （在本工具目录下 QQFile_tools_data/cached_files/&lt;会话&gt;/ 中查找）；
///  - 大小上限由本工具配置 max_file_size_mb 控制（默认 20MB）。
/// </summary>

public sealed class QQSendFileTool : ITool, IConfigDefaults
{
    /// <summary>配置默认值：宿主加载时补齐缺失键（设置页展示全部配置项）。</summary>
    public JsonObject ConfigDefaults => new()
    {
        ["max_file_size_mb"] = 20,
        ["allow_any_path"] = false,
    };

    public string Name => "qq_send_file";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "【QQ/OneBot 专属】通过 QQ 客户端端口（OneBot upload_private_file / upload_group_file）把本地文件上传到当前 QQ 会话（私聊或群聊）。适用于 NapCat、SnowLuma 等 OneBot v11 QQ 客户端端口，其它平台客户端没有此上传通道。file_path 填沙箱工具给出的绝对路径，或本工具缓存目录下的文件名。用于交付构建产物、导出文件等场景。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入，如 qq_private_123 / qq_group_456）" },
                ["file_path"] = new JsonObject { ["type"] = "string", ["description"] = "本地文件绝对路径，或缓存目录中的文件名" },
            },
            ["required"] = new JsonArray("chat_id", "file_path"),
        },
        // 上传是幂等性弱的有副作用操作：失败不重试（避免重复上传同一文件）
        MaxRetries = 0,
    };

    private static long MaxFileBytes => ReadConfig("max_file_size_mb", 20) * 1024 * 1024;

    public async Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        // 平台护栏：本工具是 QQ/OneBot 专属上传通道，非 qq 会话直接拒绝
        if (!request.ChatId.StartsWith("qq_", StringComparison.OrdinalIgnoreCase))
            return Make(request, "【上传失败】qq_send_file 是 QQ/OneBot 专属上传工具，仅支持 qq_ 会话（当前会话平台不支持此通道）", false);

        var raw = request.Arguments.TryGetValue("file_path", out var v) ? v.GetString()?.Trim() ?? "" : "";
        if (string.IsNullOrWhiteSpace(raw))
            return Make(request, "file_path 不能为空", false);

        string filePath;
        if (Path.IsPathRooted(raw))
        {
            // 安全护栏：绝对路径仅允许当前会话沙箱工作区与上传工具缓存目录
            //（防止 AI 把本机任意文件——如端口配置/密钥——上传到聊天外泄）
            filePath = Path.GetFullPath(raw);
            var workspaceRoot = Path.GetFullPath(SandboxWorkspaceFor(request.ChatId));
            var cacheRoot = Path.GetFullPath(CachedDirFor(request.ChatId));
            bool inAllowedRoot = filePath.Equals(workspaceRoot, StringComparison.OrdinalIgnoreCase)
                || filePath.Equals(cacheRoot, StringComparison.OrdinalIgnoreCase)
                || filePath.StartsWith(workspaceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || filePath.StartsWith(cacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (!inAllowedRoot && !AllowAnyPath())
                return Make(request,
                    "【上传失败】出于安全考虑，仅允许上传当前会话沙箱工作区与上传工具缓存目录内的文件（防止把本机任意文件外发到聊天）。", false);
        }
        else
        {
            // 相对文件名 → 依次尝试：本工具缓存目录、该会话的沙箱工作区（与原始 Python 行为兼容）
            var name = Path.GetFileName(raw);
            var candidates = new List<string>
            {
                Path.Combine(CachedDirFor(request.ChatId), name),
                Path.Combine(SandboxWorkspaceFor(request.ChatId), name),
            };
            filePath = candidates.FirstOrDefault(File.Exists)
                       ?? candidates[0];
        }

        try
        {
            if (!File.Exists(filePath))
                return Make(request,
                    $"【上传失败】文件不存在: {filePath}\n（已查找本工具缓存目录与该会话沙箱工作区；请用 sandbox_list_files 确认路径后再试）", false);
            var size = new FileInfo(filePath).Length;
            if (size > MaxFileBytes)
                return Make(request,
                    $"【上传失败】文件 {size / 1024.0 / 1024.0:F1} MB 超过上限 {MaxFileBytes / 1024 / 1024} MB", false);
            if (request.Host == null)
                return Make(request, "【上传失败】宿主服务不可用", false);

            var message = await request.Host.SendFileToChatAsync(request.ChatId, filePath, Path.GetFileName(filePath));
            return Make(request, message, message.Contains("上传成功"));
        }
        catch (Exception ex)
        {
            return Make(request, $"【上传失败】{ex.Message}", false);
        }
    }

    private static ToolCallResult Make(ToolCallRequest r, string content, bool ok = true)
        => new() { ToolCallId = r.ToolCallId, Name = "qq_send_file", Content = content, Success = ok };

    private static string CachedDirFor(string chatId)
        => Path.Combine(Path.GetDirectoryName(typeof(QQSendFileTool).Assembly.Location)!,
            "QQFile_tools_data", "cached_files", SafeChat(chatId));

    /// <summary>该会话的沙箱工作区（沙箱工具集同目录的 Sandbox_tools_data）。</summary>
    private static string SandboxWorkspaceFor(string chatId)
        => Path.Combine(Path.GetDirectoryName(typeof(QQSendFileTool).Assembly.Location)!,
            "Sandbox_tools_data", "workspaces", SafeChat(chatId));

    private static string SafeChat(string chatId)
    {
        var safe = new string(chatId.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        return safe.Length == 0 ? "default" : safe;
    }

    /// <summary>配置 allow_any_path=true 时放开绝对路径限制（默认关闭，谨慎使用）。</summary>
    private static bool AllowAnyPath()
    {
        try
        {
            var configPath = Path.ChangeExtension(typeof(QQSendFileTool).Assembly.Location, ".json");
            if (!File.Exists(configPath)) return false;
            if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath)) is JsonObject config
                && config["allow_any_path"] is JsonValue val && val.TryGetValue<bool>(out var v))
                return v;
        }
        catch { }
        return false;
    }

    private static long ReadConfig(string key, long fallback)
    {
        try
        {
            var configPath = Path.ChangeExtension(typeof(QQSendFileTool).Assembly.Location, ".json");
            if (!File.Exists(configPath)) return fallback;
            if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath)) is JsonObject config
                && config[key] is JsonValue val && val.TryGetValue<long>(out var v))
                return v;
        }
        catch { }
        return fallback;
    }
}
