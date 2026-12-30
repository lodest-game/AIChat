using System.Text.Json.Nodes;
using AIChat.Core.Contracts;
using AIChat.Core.Util;

namespace AIChat.Core.Managers;

/// <summary>指令处理：中文基础指令 + 权限分级（只读/操作/管理员）。</summary>
public sealed class EssentialsManager
{
    private readonly ContextManager _context;
    private readonly ToolManager _tools;
    private readonly PortManager _ports;
    private readonly ILogSink _log;
    private readonly Func<Task<string>> _reloadPorts; // 重载端口回调（由宿主提供）
    private readonly IHostServices _hostServices;     // 任务型 Agent 控制指令（查看/停止/继续）走宿主服务

    private HashSet<string> _adminChats = new();

    private static readonly HashSet<string> SensitiveCommands = new()
    {
        "工具支持", "工具启用", "工具禁用",
    };
    private static readonly HashSet<string> AdminCommands = new() { "重载", "热重载" };

    /// <summary>会修改上下文/系统状态的指令集合（并发模式下执行前需先排水在途请求）。</summary>
    private static readonly HashSet<string> MutatingCommands = new()
    {
        "设定提示词", "删除提示词", "上下文清理", "模型更换",
        "工具支持", "工具启用", "工具禁用", "重载", "热重载",
    };

    /// <summary>全部已实现的指令名：以 # 开头但不是指令的内容按普通聊天处理，不再回复「未知指令」。</summary>
    private static readonly HashSet<string> KnownCommands = new()
    {
        "模型列表", "模型查询", "模型更换", "工具支持", "工具集", "工具启用", "工具禁用",
        "提示词", "设定提示词", "删除提示词", "上下文清理", "删除上下文",
        "重载", "热重载", "帮助",
        "查看任务", "停止", "继续",
    };

    // 指令分组开关（设置页「系统 · 权限」可关）
    private bool _enableModelManagement = true;
    private bool _enablePromptManagement = true;
    private bool _enableToolManagement = true;

    /// <summary>该消息是否携带会修改上下文/系统状态的指令。</summary>
    public static bool IsMutatingCommand(MessageData msg)
    {
        var text = ExtractText(msg.Content);
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var kw in MutatingCommands)
        {
            if (text.Contains("#" + kw, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public EssentialsManager(ContextManager context, ToolManager tools, PortManager ports,
        IHostBackplane backplane, IHostServices hostServices)
    {
        _context = context;
        _tools = tools;
        _ports = ports;
        _log = backplane.Log;
        _reloadPorts = backplane.ReloadPortsAsync;
        _hostServices = hostServices;
    }

    public void ApplyConfig(AIChat.Core.Config.HostSettings s)
    {
        _adminChats = s.AdminChats;
        _enableModelManagement = s.EnableModelManagement;
        _enablePromptManagement = s.EnablePromptManagement;
        _enableToolManagement = s.EnableToolManagement;
    }

    /// <summary>指令是否属于已停用的分组（停用后回复明确提示，不进入 AI 聊天）。</summary>
    private string? DisabledCommandReason(string command)
    {
        bool modelGroup = command is "模型列表" or "模型查询" or "模型更换";
        bool promptGroup = command is "提示词" or "设定提示词" or "删除提示词";
        bool toolGroup = command is "工具支持" or "工具集" or "工具启用" or "工具禁用";
        if (modelGroup && !_enableModelManagement) return "模型管理指令已停用";
        if (promptGroup && !_enablePromptManagement) return "提示词指令已停用";
        if (toolGroup && !_enableToolManagement) return "工具管理指令已停用";
        return null;
    }

    private static string ExtractText(object? content) => ContentText.Extract(content);

    private static (string command, List<string> args) Parse(string text)
    {
        // 群聊消息按核心提示词约定携带「发言人：…。\n发言内容：」前缀（客户端端口实现该约定，
        // 见 ConfigManager 核心提示词与 ChatId 会话约定），先剥离前缀再识别 #
        text = System.Text.RegularExpressions.Regex.Replace(text,
            @"^\s*发言人：.+?。\r?\n\s*发言内容：\s*", "");
        text = text.Trim();
        if (!text.StartsWith('#')) return ("", new List<string>());
        var parts = text[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0) return ("", new List<string>());
        var cmd = parts[0];
        parts.RemoveAt(0);
        return (cmd, parts);
    }

    private bool CheckPermission(string chatId, string command)
    {
        if (AdminCommands.Contains(command)) return _adminChats.Contains(chatId);
        if (SensitiveCommands.Contains(command))
            return _adminChats.Contains(chatId) || ChatId.IsPrivate(chatId);
        return true; // 只读指令与模型指令所有人可用（模型指令受「本会话可见集」约束）
    }

    /// <summary>执行指令；不是指令返回 null（# 开头但未识别的命令按普通聊天处理）。</summary>
    public async Task<ResponseData?> ExecuteAsync(MessageData msg)
    {
        var text = ExtractText(msg.Content);
        var (command, args) = Parse(text);
        if (command.Length == 0) return null;

        // 仅识别真实指令：# 开头的其它内容不是指令，交给正常聊天流程（不再回复「未知指令」）
        if (!KnownCommands.Contains(command)) return null;

        // 目标会话语法：管理员可在自己的私聊会话中，用「#指令 <会话ID> ...」远程管理其它会话
        // （如群聊的模型/工具/上下文）。非管理员使用该语法按普通参数处理。
        string targetChat = msg.ChatId;
        string? targetNote = null;
        if ((SensitiveCommands.Contains(command) || AdminCommands.Contains(command) || command == "模型更换")
            && args.Count > 0 && ChatId.IsSessionId(args[0]) && _adminChats.Contains(msg.ChatId))
        {
            targetChat = args[0];
            args.RemoveAt(0);
            targetNote = $"（目标会话 {targetChat}）";
        }

        string content;
        if (!CheckPermission(msg.ChatId, command))
        {
            content = AdminCommands.Contains(command)
                ? "权限不足，此指令仅限管理员使用"
                : SensitiveCommands.Contains(command)
                    ? "权限不足，此指令仅限私聊或管理员使用"
                    : "权限不足";
        }
        else if (DisabledCommandReason(command) is { } disabledReason)
        {
            content = $"{disabledReason}：可在「设置 → 系统 · 权限」中重新开启";
        }
        else
        {
            content = command switch
            {
                "模型列表" => await HandleModelListAsync(targetChat),
                "模型查询" => await HandleModelQueryAsync(targetChat),
                "模型更换" => await HandleModelChangeAsync(targetChat, args),
                "工具支持" => await HandleToolsToggleAsync(targetChat, args),
                "工具集" => await HandleToolListAsync(targetChat),
                "工具启用" => await HandleToolToggleAsync(targetChat, args, true),
                "工具禁用" => await HandleToolToggleAsync(targetChat, args, false),
                "提示词" => HandlePromptQuery(targetChat),
                "设定提示词" => await _context.SetCustomPromptAsync(targetChat, string.Join(" ", args)),
                "删除提示词" => await _context.SetCustomPromptAsync(targetChat, null),
                "上下文清理" or "删除上下文" => await HandleContextClearAsync(targetChat),
                "重载" or "热重载" => HandleReload(),
                "帮助" => HandleHelp(),
                "查看任务" => HandleListTasks(targetChat),
                "停止" => HandleStopTask(targetChat, args),
                "继续" => HandleContinueTask(targetChat, args),
                _ => "指令未实现",
            };
            if (targetNote != null) content = targetNote + "\n" + content;
        }

        return new ResponseData
        {
            ChatId = msg.ChatId,
            Content = content,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        };
    }

    // ---------------- 模型指令（按会话可见集） ----------------

    private async Task<string> HandleModelListAsync(string chatId)
    {
        var visible = _ports.ModelsForChat(chatId);
        var ctx = await _context.GetAsync(chatId);
        if (visible.Count == 0)
        {
            return "本会话没有可用模型：管理员未配置全局模型，也未授权本会话。\n"
                 + "请在服务端端口配置的「模型清单」中设置全局模型，或把本会话加入指定会话清单。";
        }
        var lines = new List<string> { "本会话可用模型:" };
        foreach (var m in visible)
        {
            var current = m.FullName == ctx.Model ? " ← 当前" : "";
            lines.Add($"  - {m.FullName}（{(m.IsMultimodal ? "识图" : "纯文本")}）{current}");
        }
        lines.Add("使用 #模型更换 <模型名> 切换（仅限本清单内的模型）");
        return string.Join("\n", lines);
    }

    private async Task<string> HandleModelQueryAsync(string chatId)
    {
        var ctx = await _context.GetAsync(chatId);
        return $"当前对话使用的模型: {ctx.Model}";
    }

    private async Task<string> HandleModelChangeAsync(string chatId, List<string> args)
    {
        if (args.Count == 0) return "请指定要更换的模型名称（用 #模型列表 查看本会话可用模型）";
        var input = args[0];

        var info = _ports.ResolveModel(input);
        if (info == null)
        {
            var ambiguous = _ports.AllModels().Where(m => m.BareName == input).ToList();
            if (ambiguous.Count > 1)
                return $"模型名 '{input}' 有歧义，请用全名：{string.Join(" 或 ", ambiguous.Select(m => m.FullName))}";
            return $"模型 '{input}' 不存在或未连接，请用 #模型列表 查看可用模型";
        }

        var visible = _ports.ModelsForChat(chatId);
        if (!visible.Any(m => m.FullName == info.FullName))
            return $"模型 '{info.FullName}' 未对本会话开放（#模型列表 可查看本会话可用模型）";

        return await _context.UpdateModelAsync(chatId, info.FullName);
    }

    // ---------------- 工具指令（双重权限） ----------------

    private async Task<string> HandleToolsToggleAsync(string chatId, List<string> args)
    {
        if (args.Count == 0) return "请指定 true 或 false";
        var value = args[0].ToLowerInvariant();
        if (value is not ("true" or "false")) return "参数必须是 true 或 false";
        return await _context.UpdateToolsCallAsync(chatId, value == "true");
    }

    private async Task<string> HandleToolListAsync(string chatId)
    {
        var visible = _tools.ToolsForChat(chatId).Select(t => t.Id).ToHashSet();
        // image_read 仅识图会话可用：纯文本会话不显示（也拿不到该工具）
        var chatMode = (await _context.GetAsync(chatId)).ChatMode;
        var lines = new List<string> { "📦 工具列表（本会话）:" };
        foreach (var name in _tools.AllToolNames())
        {
            if (name == "image_read" && chatMode != "MLLM") continue;
            var entry = _tools.Find(name);
            var desc = entry?.AsTool?.Definition.Description?.Split('\n')[0] ?? "";
            lines.Add(visible.Contains(name) ? $"✅ 启用 {name}" : $"⛔ 禁用 {name}");
            if (desc.Length > 0) lines.Add($"     {FirstSentence(desc)}");
        }
        lines.Add("使用 #工具启用 <名称> / #工具禁用 <名称> 调整本会话（会写入工具配置文件；仅私聊或管理员）");
        return string.Join("\n", lines);
    }

    /// <summary>工具描述显示截取：取第一句（截至句末标点，含标点）——第一句即完整功能概述；
    /// 任何情况下超过 200 字时截断补省略号。</summary>
    private static string FirstSentence(string text)
    {
        var s = text;
        foreach (var ch in new[] { '。', '.', '！', '？', '!', '?' })
        {
            var idx = text.IndexOf(ch);
            if (idx > 0) { s = text[..(idx + 1)]; break; }
        }
        return s.Length > 200 ? s[..200] + "…" : s;
    }

    private Task<string> HandleToolToggleAsync(string chatId, List<string> args, bool enable)
    {
        if (args.Count == 0) return Task.FromResult("请指定工具名称（用 #工具集 查看）");
        var name = args[0];
        return Task.FromResult(_tools.SetToolChatEnabled(name, chatId, enable));
    }

    // ---------------- 提示词 / 上下文 / 重载 ----------------

    // ---------------- 任务控制指令（4x 编排层 P2：仅作用当前会话） ----------------

    /// <summary>#查看任务：直接回该会话任务清单（不经模型）。</summary>
    private string HandleListTasks(string chatId) => _hostServices.ListTasks(chatId);

    /// <summary>#停止 / #停止 &lt;任务编号&gt;：无编号停最近一个 RUNNING/PENDING 任务，有编号停指定任务。</summary>
    private string HandleStopTask(string chatId, List<string> args)
    {
        if (args.Count == 0)
        {
            var recent = _hostServices.AllTasks()
                .Where(t => t.ChatId == chatId && t.State is TaskStates.Running or TaskStates.Pending)
                .OrderByDescending(t => t.UpdatedAt)
                .FirstOrDefault();
            if (recent == null) return "当前会话没有正在进行的任务";
            return _hostServices.CancelTask(chatId, recent.TaskId)
                ? $"已停止任务 {recent.TaskId}（{recent.Instruction.Truncate(40)}）"
                : $"停止任务 {recent.TaskId} 失败：任务已结束或不存在";
        }
        var taskId = args[0];
        return _hostServices.CancelTask(chatId, taskId)
            ? $"已停止任务 {taskId}"
            : $"停止任务 {taskId} 失败：任务不存在或已结束（用 #查看任务 核对编号）";
    }

    /// <summary>#继续 &lt;任务编号&gt;：对 DONE/CANCELED/FAILED 的任务重新派发
    /// （新任务编号，Instruction 前加「继续任务（上次结果）：」，上次 Result 摘要作 Snapshot）。</summary>
    private string HandleContinueTask(string chatId, List<string> args)
    {
        if (args.Count == 0) return "请指定任务编号：#继续 <任务编号>（用 #查看任务 查看编号）";
        var taskId = args[0];
        var task = _hostServices.AllTasks()
            .FirstOrDefault(t => t.ChatId == chatId && t.TaskId == taskId);
        if (task == null) return $"任务 {taskId} 不存在（用 #查看任务 核对编号）";
        if (task.State is TaskStates.Pending or TaskStates.Running)
            return $"任务 {taskId} 仍在进行中（{task.State}），无需重新执行";

        var instruction = "继续任务（上次结果）：" + task.Instruction;
        var snapshot = $"上次任务 {task.TaskId}（{task.State}）结果：\n{task.Result}".Truncate(800);
        var result = _hostServices.SpawnBackgroundTask(chatId, instruction, snapshot);
        return result.StartsWith("任务登记失败", StringComparison.Ordinal)
            ? result
            : $"已重新派发任务（新编号 {result}）";
    }

    private string HandlePromptQuery(string chatId)
    {
        var custom = _context.GetCustomPrompt(chatId);
        return string.IsNullOrWhiteSpace(custom)
            ? "当前对话没有设置专属提示词，使用默认核心提示词"
            : $"当前对话的专属提示词:\n{custom}";
    }

    private async Task<string> HandleContextClearAsync(string chatId)
    {
        await _context.ClearAsync(chatId);
        return "对话上下文已清理";
    }

    /// <summary>重载端口：先回复用户再执行——端口重启期间客户端会短暂断开，
    /// 若等重载完成才回复，回复会丢失在重连窗口里。</summary>
    private string HandleReload()
    {
        _ = Task.Run(async () =>
        {
            // 先让宿主把「正在重载」回复发出去，再执行重载（端口重启会断开客户端连接）
            await Task.Delay(TimeSpan.FromSeconds(3));
            try
            {
                var result = await _reloadPorts();
                _log.Info(result);
            }
            catch (Exception ex)
            {
                _log.Error($"重载端口失败: {ex.Message}");
            }
        });
        return "🔄 正在重新加载端口（客户端将短暂断开后自动重连，约 10~20 秒后恢复，稍后可在「总览」页查看状态）";
    }

    private static string HandleHelp()
    {
        return """
        📚 可用指令列表:

        📝 #模型列表 / #模型查询          查看本会话可用模型 / 当前模型（所有人）
        📝 #模型更换 <模型名>            更换本会话模型（所有人，仅限本会话可用模型）
        🔒 #工具支持 <true/false>        开关工具调用（私聊/管理员）
        📝 #工具集                       查看本会话工具与启用状态（所有人）
        🔒 #工具启用/禁用 <工具名>       按会话启用/禁用工具（私聊/管理员）
        📝 #提示词                       查看专属提示词（所有人）
        📝 #设定提示词 <内容> / #删除提示词（所有人，仅影响本会话体验）
        📝 #上下文清理                   清理本会话对话历史（所有人，仅本会话）
        🔒 #重载 / #热重载               重新加载端口（管理员）
        👑 管理员远程管理：在管理员私聊中把目标会话 ID 作为指令第一个参数，如 #模型更换 qq_group_123 官方-deepseek-flash、#工具启用 qq_group_123 sandbox_run_command
        📝 #帮助                         显示本帮助（所有人）
        📝 #查看任务                     查看本会话后台任务清单（所有人，仅本会话）
        📝 #停止 / #停止 <任务编号>      停止本会话最近任务 / 指定任务（所有人，仅本会话）
        📝 #继续 <任务编号>              重新执行已结束的任务（所有人，仅本会话）
        """;
    }
}
