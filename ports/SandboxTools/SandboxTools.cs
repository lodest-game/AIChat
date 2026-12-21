using System.Diagnostics;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Ports.SandboxTools;

/// <summary>
/// 沙箱工具集：为每个会话建立独立工作区，创建/编辑/运行/测试文件与程序。
///  - 工作区目录：本工具目录下 Sandbox_tools_data/workspaces/&lt;会话&gt;/（删除工具即删除全部工作区）；
///  - 路径约束：文件读写只能落在该会话工作区内（防越权访问）；
///  - 命令执行：cmd 解释执行，带超时强杀与输出上限（防挂死/防内存溢出）；
///  - 注意：命令在运行本程序的机器上执行，请仅在可信会话启用本工具。
/// </summary>

/// <summary>沙箱公共逻辑。</summary>
internal static class Sandbox
{
    public static string RootDir { get; } =
        Path.Combine(Path.GetDirectoryName(typeof(Sandbox).Assembly.Location)!, "Sandbox_tools_data", "workspaces");

    /// <summary>外部挂载：{名称 → 目标目录}。路径以挂载名作为首段访问（如 tools/QQFileTools/design.md）。</summary>
    public static List<KeyValuePair<string, string>> Mounts { get; private set; } = new();

    /// <summary>本端口所在目录 = 部署后的 ports/tools（全部工具文件夹）。</summary>
    public static string OwnToolsDir => Path.GetDirectoryName(typeof(Sandbox).Assembly.Location) ?? "";

    // 首次使用沙箱时读取 Sandbox_tools.json 配置；端口重载会重建类型，配置随之刷新
    static Sandbox()
    {
        try
        {
            var configPath = Path.ChangeExtension(typeof(Sandbox).Assembly.Location, ".json");
            if (File.Exists(configPath))
                ApplyConfig(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject);
        }
        catch { /* 配置损坏则用默认值 */ }
        if (Mounts.Count == 0)
            Mounts.Add(new("tools", OwnToolsDir));   // 默认挂载：整个工具文件夹
    }

    public static string WorkspaceFor(string chatId)
    {
        var safe = new string(chatId.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        if (safe.Length == 0) safe = "default";
        return Path.Combine(RootDir, safe);
    }

    /// <summary>挂载目标目录（path 留空 = 本端口所在目录）。</summary>
    public static string MountTarget(string mountPath)
        => string.IsNullOrWhiteSpace(mountPath) ? OwnToolsDir : mountPath;

    /// <summary>内嵌的端口工具开发手册（随 dll 分发；read_file 以虚拟路径提供，磁盘无需此文件）。
    /// 内容 = 主框架配套端口工具的开发流程（含"动手前先向用户澄清工具类型"的规则）。</summary>
    public const string GuideVirtualPath = "tools/AIChat端口工具开发指南.md";

    public static string? ReadEmbeddedGuide()
    {
        try
        {
            using var s = typeof(Sandbox).Assembly.GetManifestResourceStream("AIChat.Ports.SandboxTools.AI工具开发指南.md");
            if (s == null) return null;
            using var r = new System.IO.StreamReader(s, System.Text.Encoding.UTF8);
            return r.ReadToEnd();
        }
        catch { return null; }
    }

    /// <summary>解析相对路径：首段为挂载名时解析到挂载点；否则按工作区解析。违规返回 null。</summary>
    public static string? Resolve(string workspace, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        if (Path.IsPathRooted(relativePath)) return null;   // 拒绝绝对路径
        var first = relativePath;
        var rest = "";
        var seg = relativePath.IndexOf(Path.DirectorySeparatorChar);
        if (seg > 0) { first = relativePath[..seg]; rest = relativePath[(seg + 1)..]; }
        var mount = Mounts.FirstOrDefault(m => string.Equals(m.Key, first, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(mount.Key))
        {
            var root = MountTarget(mount.Value);
            var full = Path.GetFullPath(Path.Combine(root, rest));
            var prefix = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && full != Path.GetFullPath(root))
                return null;   // 防 .. 逃逸出挂载点
            return full;
        }
        // 工作区解析
        var wsFull = Path.GetFullPath(Path.Combine(workspace, relativePath));
        var wsPrefix = Path.GetFullPath(workspace) + Path.DirectorySeparatorChar;
        if (!wsFull.StartsWith(wsPrefix, StringComparison.OrdinalIgnoreCase) && wsFull != Path.GetFullPath(workspace))
            return null;
        return wsFull;
    }

    public static int TimeoutSeconds { get; set; } = 600;
    public static int MaxOutputBytes { get; set; } = 32 * 1024;
    public static long MaxFileBytes { get; set; } = 1024 * 1024;

    public static void ApplyConfig(JsonObject? config)
    {
        TimeoutSeconds = config?["command_timeout_seconds"]?.GetValue<int>() ?? 600;
        MaxOutputBytes = config?["max_output_bytes"]?.GetValue<int>() ?? 32 * 1024;
        MaxFileBytes = config?["max_file_bytes"]?.GetValue<long>() ?? 1024 * 1024;
        // 挂载：mount1..mount3（{name, path}）；name 非空才生效；path 留空 = 本端口所在目录
        var mounts = new List<KeyValuePair<string, string>>();
        foreach (var key in new[] { "mount1", "mount2", "mount3" })
        {
            if (config?[key] is not JsonObject m) continue;
            var n = m["name"]?.GetValue<string>()?.Trim() ?? "";
            if (n.Length == 0) continue;
            mounts.Add(new(n, m["path"]?.GetValue<string>()?.Trim() ?? ""));
        }
        if (mounts.Count > 0) Mounts = mounts;
    }

    /// <summary>在工作区内执行命令，返回 退出码/超时 + 输出（含合并的 stderr）。
    /// 跨平台：Windows 用 cmd（chcp 65001 保证 UTF-8 输出），Linux/macOS 用 /bin/sh。</summary>
    public static string Run(string workspace, string command, int timeoutSeconds)
    {
        if (string.IsNullOrWhiteSpace(command)) return "命令不能为空";
        try
        {
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
            {
                // chcp 65001：让 cmd/批处理输出为 UTF-8，避免中文乱码
                psi = new ProcessStartInfo("cmd.exe", "/C chcp 65001 >nul && " + command);
            }
            else
            {
                psi = new ProcessStartInfo("/bin/sh");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
            }
            psi.WorkingDirectory = workspace;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = System.Text.Encoding.UTF8;
            psi.StandardErrorEncoding = System.Text.Encoding.UTF8;
            // PYTHONIOENCODING：让 Python 管道输出也是 UTF-8（Windows 默认 GBK 会乱码）
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("无法启动命令解释器");
            var sb = new System.Text.StringBuilder();
            proc.OutputDataReceived += (_, e) => AppendCapped(sb, e.Data);
            proc.ErrorDataReceived += (_, e) => AppendCapped(sb, e.Data);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            if (!proc.WaitForExit(timeoutSeconds * 1000))
            {
                // 跨平台整进程树终止（Windows 等效 taskkill /T /F，Unix 杀进程组）
                try { proc.Kill(entireProcessTree: true); } catch { }
                return $"【执行超时】命令超过 {timeoutSeconds} 秒未结束，已强制终止。\n输出（已捕获部分）：\n{Tail(sb.ToString())}";
            }
            proc.WaitForExit();
            var output = Tail(sb.ToString());
            if (output.Length == 0) output = "(无输出)";
            return $"【退出码 {proc.ExitCode}】\n{output}";
        }
        catch (Exception ex)
        {
            return $"【执行失败】{ex.Message}";
        }
    }

    private static void AppendCapped(System.Text.StringBuilder sb, string? line)
    {
        if (line == null) return;
        if (sb.Length < MaxOutputBytes) sb.AppendLine(line);
    }

    private static string Tail(string text)
    {
        if (text.Length <= MaxOutputBytes) return text.TrimEnd();
        return "……（输出过长，只显示末尾）\n" + text[^MaxOutputBytes..].TrimEnd();
    }
}

/// <summary>沙箱工具公共结果构造。</summary>
internal static class SandboxResult
{
    public static ToolCallResult Make(ToolCallRequest r, string name, string content, bool ok = true)
        => new() { ToolCallId = r.ToolCallId, Name = name, Content = content, Success = ok };
}

public sealed class SandboxWriteFileTool : ITool, IConfigDefaults
{
    /// <summary>配置默认值：宿主加载时补齐缺失键（设置页展示全部配置项）。</summary>
    public JsonObject ConfigDefaults => new()
    {
        ["command_timeout_seconds"] = 600,
        ["max_output_bytes"] = 32 * 1024,
        ["max_file_bytes"] = 1024 * 1024,
        ["mount1"] = new JsonObject { ["name"] = "tools", ["path"] = "" },   // 默认挂载：整个工具文件夹
        ["mount2"] = new JsonObject { ["name"] = "", ["path"] = "" },
        ["mount3"] = new JsonObject { ["name"] = "", ["path"] = "" },
    };

    public string Name => "sandbox_write_file";
    public ToolDefinition Definition => new()
    {
        Enabled = false,   // 安全敏感：默认不启用，需 #工具启用 或配置 chats 显式开放
        Name = Name,
        Description = "在当前对话的沙箱工作区内创建或覆盖一个文件（内容由你生成，如代码/脚本/文档）。path 是工作区内的相对路径（如 src/main.py）；以挂载名开头可写入外部挂载目录（如 tools/xxx，用 sandbox_list_files 查看挂载点）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "工作区内的相对文件路径" },
                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "完整文件内容" },
            },
            ["required"] = new JsonArray("chat_id", "path", "content"),
        },
        MaxRetries = 0,   // 有副作用：写入失败不重试
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        try
        {
            var workspace = Sandbox.WorkspaceFor(request.ChatId);
            var path = Sandbox.Resolve(workspace, Arg(request, "path"));
            var content = Arg(request, "content");
            if (path == null)
                return Task.FromResult(SandboxResult.Make(request, Name, "路径非法：只允许工作区内的相对路径", false));
            if (content.Length > Sandbox.MaxFileBytes)
                return Task.FromResult(SandboxResult.Make(request, Name, $"内容超过大小上限（{Sandbox.MaxFileBytes} 字节）", false));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, System.Text.Encoding.UTF8);
            return Task.FromResult(SandboxResult.Make(request, Name,
                $"【写入成功】{Path.GetRelativePath(workspace, path)}（{content.Length} 字符）"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(SandboxResult.Make(request, Name, $"【写入失败】{ex.Message}", false));
        }
    }

    private static string Arg(ToolCallRequest r, string key)
        => r.Arguments.TryGetValue(key, out var v) ? v.GetString() ?? "" : "";
}

public sealed class SandboxReadFileTool : ITool
{
    public string Name => "sandbox_read_file";
    public ToolDefinition Definition => new()
    {
        Enabled = false,   // 安全敏感：默认不启用，需 #工具启用 或配置 chats 显式开放
        Name = Name,
        Description = "读取当前对话沙箱工作区内的文本文件内容；以挂载名开头可读取外部挂载目录（如 tools/QQFileTools/design.md，挂载点用 sandbox_list_files 查看）。大文件(>500KB)不要整读——优先用 sandbox_run_command 里的 grep/sed 定位后取片段。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "工作区内的相对文件路径" },
            },
            ["required"] = new JsonArray("chat_id", "path"),
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        try
        {
            var workspace = Sandbox.WorkspaceFor(request.ChatId);
            var rawPath = request.Arguments.TryGetValue("path", out var v) ? v.GetString() ?? "" : "";
            // 内嵌手册虚拟路径：随 dll 分发的端口工具开发手册（磁盘无此文件）
            if (rawPath == Sandbox.GuideVirtualPath || rawPath == "AI工具开发指南.md" || rawPath == "tools/AI工具开发指南.md")
            {
                var guide = Sandbox.ReadEmbeddedGuide();
                return guide != null
                    ? Task.FromResult(SandboxResult.Make(request, Name, $"【内嵌手册】AIChat 端口工具开发指南（主框架配套工具，随端口包分发）：\n{guide}"))
                    : Task.FromResult(SandboxResult.Make(request, Name, "内嵌手册不可用", false));
            }
            var path = Sandbox.Resolve(workspace, rawPath);
            if (path == null)
                return Task.FromResult(SandboxResult.Make(request, Name, "路径非法：只允许工作区内的相对路径", false));
            if (!File.Exists(path))
                return Task.FromResult(SandboxResult.Make(request, Name, $"文件不存在: {path}", false));
            var info = new FileInfo(path);
            if (info.Length > Sandbox.MaxFileBytes)
                return Task.FromResult(SandboxResult.Make(request, Name,
                    $"文件过大（{info.Length} 字节），超过读取上限 {Sandbox.MaxFileBytes} 字节", false));
            return Task.FromResult(SandboxResult.Make(request, Name,
                $"文件 {Path.GetRelativePath(workspace, path)} 的内容：\n{File.ReadAllText(path, System.Text.Encoding.UTF8)}"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(SandboxResult.Make(request, Name, $"【读取失败】{ex.Message}", false));
        }
    }
}

public sealed class SandboxListFilesTool : ITool
{
    public string Name => "sandbox_list_files";
    public ToolDefinition Definition => new()
    {
        Enabled = false,   // 安全敏感：默认不启用，需 #工具启用 或配置 chats 显式开放
        Name = Name,
        Description = "列出当前对话沙箱工作区内的全部文件与目录，以及可用的外部挂载点（挂载目录用「挂载名/相对路径」访问，如 tools/xxx）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
            },
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var workspace = Sandbox.WorkspaceFor(request.ChatId);
        try
        {
            var lines = new List<string> { $"沙箱工作区: {workspace}" };
            foreach (var m in Sandbox.Mounts)
                lines.Add($"挂载点: {m.Key} → {Sandbox.MountTarget(m.Value)}");
            if (!Directory.Exists(workspace))
            {
                lines.Add("（工作区为空）");
            }
            else
            {
                foreach (var f in Directory.GetFiles(workspace, "*", SearchOption.AllDirectories).OrderBy(f => f))
                {
                    var rel = Path.GetRelativePath(workspace, f);
                    lines.Add($"{rel}  ({new FileInfo(f).Length} 字节)");
                }
            }
            return Task.FromResult(SandboxResult.Make(request, Name, string.Join("\n", lines)));
        }
        catch (Exception ex)
        {
            return Task.FromResult(SandboxResult.Make(request, Name, $"【列目录失败】{ex.Message}", false));
        }
    }
}

public sealed class SandboxRunCommandTool : ITool
{
    public string Name => "sandbox_run_command";
    public ToolDefinition Definition => new()
    {
        Enabled = false,   // 安全敏感：默认不启用，需 #工具启用 或配置 chats 显式开放
        Name = Name,
        Description = "在当前对话的沙箱工作区内执行命令（Windows cmd 语法，如 python main.py、dotnet build、npm test 等），返回退出码与输出，带超时强杀与输出上限。沙箱使用守则：① 大文件(>500KB)禁止整读，用 grep -n -C2 关键词 / sed -n '起,止p' 定位片段；② 二进制先转换：unzip x.zip -d 目录、pandoc 输入.docx -t plain -o 输出.txt、pdftotext -layout 输入.pdf 输出.txt；③ 缺工具自己装：sudo apt-get install -y <包名>（常用：pandoc poppler-utils ripgrep unzip；sudo 密码按本会话专属提示词提供）；④ 输出过长加 | head -50 截断；⑤ 需要编译环境时在 tools 文件夹内建 _build-env（隔离环境），不要改动其中已装好的 .dotnet 与 .nuget；⑥ 被要求「开发一个工具」时，先向用户确认是「AIChat 框架内配套端口工具」还是「独立程序/脚本」；确认是前者后，先用 sandbox_read_file 读取 tools/AIChat端口工具开发指南.md（内嵌手册）再动手。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
                ["command"] = new JsonObject { ["type"] = "string", ["description"] = "要执行的命令" },
                ["timeout_seconds"] = new JsonObject { ["type"] = "integer", ["description"] = "超时秒数（默认按配置）" },
            },
            ["required"] = new JsonArray("chat_id", "command"),
        },
        TimeoutSeconds = 1200,   // 工具级超时上限（命令内部另有 command_timeout_seconds 强杀）；
                                 // 不能低于内部超时，否则宿主会先于命令超时取消整个工具
        MaxRetries = 0,   // 有副作用：执行失败不重试（避免命令重复运行）
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var workspace = Sandbox.WorkspaceFor(request.ChatId);
        Directory.CreateDirectory(workspace);
        var command = request.Arguments.TryGetValue("command", out var c) ? c.GetString() ?? "" : "";
        int timeout = request.Arguments.TryGetValue("timeout_seconds", out var t) && t.TryGetInt32(out var tv)
            ? Math.Clamp(tv, 1, 3600) : Sandbox.TimeoutSeconds;
        var content = $"执行命令: {command}\n工作目录: {workspace}\n" + Sandbox.Run(workspace, command, timeout);
        return Task.FromResult(SandboxResult.Make(request, Name, content));
    }
}

public sealed class SandboxCleanTool : ITool
{
    public string Name => "sandbox_clean";
    public ToolDefinition Definition => new()
    {
        Enabled = false,   // 安全敏感：默认不启用，需 #工具启用 或配置 chats 显式开放
        Name = Name,
        Description = "清空当前对话的沙箱工作区（删除全部文件，不可恢复）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
            },
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var workspace = Sandbox.WorkspaceFor(request.ChatId);
        try
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, true);
            return Task.FromResult(SandboxResult.Make(request, Name, "【已清空】沙箱工作区已删除。"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(SandboxResult.Make(request, Name, $"【清空失败】{ex.Message}", false));
        }
    }
}
