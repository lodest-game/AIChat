using System.Text.Json.Nodes;
using System.Text.Json;
using AIChat.Core.Contracts;

namespace AIChat.Core.Managers;

/// <summary>内置工具共用的 ToolCallResult 构造工厂（编排层统一风格，Success 默认 true）。</summary>
internal static class ToolResults
{
    public static ToolCallResult Make(ToolCallRequest request, string name, string content, bool success = true)
        => new() { ToolCallId = request.ToolCallId, Name = name, Content = content, Success = success };
}

/// <summary>
/// 主程式内置的任务型 Agent 工具集（4x 编排层）：
/// 任务派发/查询/取消/进度 = Agent 核心能力，随主程式内置（不随端口分发、始终可用）。
/// 与 DeepSeek Harness 的内置工具同构：模型通过函数调用委派后台任务。
/// </summary>
public sealed class TasksListTool : ITool
{
    public string Name => "tasks_list";

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Enabled = true,
        Description = "列出当前会话（本群/本私聊、本账号）的后台任务清单与状态。"
            + "当用户用自然语言询问任务进展时调用（如「我有哪些任务」「还在干什么」「任务完成了吗」），"
            + "把结果用自然语言转述给用户。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        try
        {
            var text = request.Host?.ListTasks(request.ChatId) ?? "任务服务不可用";
            return Task.FromResult(ToolResults.Make(request, Name, text));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResults.Make(request, Name, $"【查询失败】{ex.Message}", false));
        }
    }
}

public sealed class TasksCancelTool : ITool
{
    public string Name => "tasks_cancel";

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Enabled = true,
        Description = "停止/取消当前会话的某个后台任务。"
            + "当用户要求停止、取消、中断任务时调用（如「停止第一个任务」「别查了」「取消后台任务」）——"
            + "先调 tasks_list 获取任务编号（task_id），再传入本工具。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["task_id"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "任务编号（来自 tasks_list 的清单，如 T20241229-XXXX）",
                },
            },
            ["required"] = new JsonArray("task_id"),
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        try
        {
            var taskId = request.Arguments.TryGetValue("task_id", out var v) ? v.GetString()?.Trim() ?? "" : "";
            if (taskId.Length == 0)
                return Task.FromResult(ToolResults.Make(request, Name, "【取消失败】缺少任务编号（先调 tasks_list 获取）", false));
            var ok = request.Host?.CancelTask(request.ChatId, taskId) ?? false;
            return Task.FromResult(ok
                ? ToolResults.Make(request, Name, $"任务 {taskId} 已取消。")
                : ToolResults.Make(request, Name, $"任务 {taskId} 不存在或已结束（先调 tasks_list 核对编号）", false));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResults.Make(request, Name, $"【取消失败】{ex.Message}", false));
        }
    }
}

public sealed class TasksSpawnTool : ITool
{
    public string Name => "tasks_spawn";

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Enabled = true,
        Description = "派发一个后台任务（长时/耗时工作）：任务在后台执行，立即返回任务编号，"
            + "完成后会自动向用户汇报结果。按预计耗时判断：需要多步操作、多次检索、长时间等待、"
            + "批量处理等耗时较长的工作都派发后台任务，并在派发后用 tasks_report 立即告知用户"
            + "「已开始后台处理」；能快速完成的轻量请求直接处理；拿不准是否耗时时一律派发。"
            + "特别注意：任何联网检索/网页抓取（web_search、web_fetch）都涉及网络等待，"
            + "一律视为耗时工作，必须派发后台任务执行，不得同步直接调用。"
            + "instruction 写清任务要求（自包含，后台执行时看不到完整聊天历史）；note 可附关键上下文要点。"
            + "sub_tasks 非空 = 并发执行（每个子任务一个后台子代理，父任务汇总后一次汇报）——"
            + "注意：子任务相互独立、互不可见结果，只有互不依赖的活才放进同一次 sub_tasks；"
            + "有依赖关系的任务（如「先查 A，再基于 A 的结果写 B」）必须分步派发：先 spawn 第一步，"
            + "等它完成汇报后再 spawn 第二步并把前一步结果写进 note；"
            + "fire_at / delay_minutes = 定时执行（到点自动开始，如「一天后提醒」）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["instruction"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "任务指令（自包含：目标、要求、期望的产出形式）",
                },
                ["note"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "附加上下文要点（可选：相关背景、约束、来源信息）",
                },
                ["sub_tasks"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "可选的子任务清单：提供后本任务不亲自执行，而是为每个子任务"
                        + "启动一个后台子代理并发执行，全部完成后父任务汇总一次汇报。与 fire_at/delay_minutes 互斥。",
                },
                ["fire_at"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "可选的定时执行时间（格式 yyyy-MM-dd HH:mm，24 小时制；"
                        + "与 delay_minutes 二选一，与 sub_tasks 互斥）。如用户说「一天后提醒我」时计算目标时间。",
                },
                ["delay_minutes"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "可选的延迟分钟数（如 1440 = 一天后；与 fire_at 二选一，与 sub_tasks 互斥）",
                },
            },
            ["required"] = new JsonArray("instruction"),
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        try
        {
            var instruction = request.Arguments.TryGetValue("instruction", out var v) ? v.GetString()?.Trim() ?? "" : "";
            var note = request.Arguments.TryGetValue("note", out var n) ? n.GetString()?.Trim() ?? "" : "";
            if (instruction.Length == 0)
                return Task.FromResult(ToolResults.Make(request, Name, "【派发失败】缺少任务指令（instruction）", false));

            var subTasks = new List<string>();
            if (request.Arguments.TryGetValue("sub_tasks", out var sv) && sv.ValueKind == JsonValueKind.Array)
                subTasks = sv.EnumerateArray()
                    .Select(e => e.GetString() ?? "")
                    .Where(s => s.Trim().Length > 0)
                    .ToList();
            var fireAt = "";
            if (request.Arguments.TryGetValue("fire_at", out var fv) && fv.ValueKind == JsonValueKind.String)
                fireAt = fv.GetString()?.Trim() ?? "";
            var delayMinutes = 0;
            if (request.Arguments.TryGetValue("delay_minutes", out var dv)
                && dv.ValueKind == JsonValueKind.Number && dv.TryGetInt32(out var dm))
                delayMinutes = dm;

            if (subTasks.Count > 0 && (fireAt.Length > 0 || delayMinutes > 0))
                return Task.FromResult(ToolResults.Make(request, Name,
                    "【派发失败】sub_tasks 与 fire_at/delay_minutes 不能同时使用", false));

            var result = request.Host?.SpawnBackgroundTask(request.ChatId, instruction, note,
                subTasks.Count > 0 ? subTasks : null,
                fireAt.Length > 0 ? fireAt : null,
                delayMinutes) ?? "任务服务不可用";
            return Task.FromResult(ToolResults.Make(request, Name, result));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResults.Make(request, Name, $"【派发失败】{ex.Message}", false));
        }
    }
}

/// <summary>
/// 任务进度汇报（4x 编排层 P3）：后台子代理在执行中调用，把进度文本直接发送到会话
/// （宿主响应通道，不进管线、不触发模型）。仅在重大节点调用，避免刷屏。
/// </summary>
public sealed class TasksReportTool : ITool
{
    public string Name => "tasks_report";

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Enabled = true,
        Description = "向用户汇报后台任务的当前进度：把 message 直接发给用户（不等待任务完成）。"
            + "仅在后台任务执行期间、到达重大节点时调用（如阶段完成、遇到阻塞、即将产出结果）。"
            + "同一节点只报告一次，不要重复内容或连续发送多条相近进度（避免刷屏）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "要发给用户的进度文本（简洁、用用户语言）",
                },
            },
            ["required"] = new JsonArray("message"),
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        try
        {
            var message = request.Arguments.TryGetValue("message", out var v) ? v.GetString()?.Trim() ?? "" : "";
            if (message.Length == 0)
                return Task.FromResult(ToolResults.Make(request, Name, "【汇报失败】缺少进度文本（message）", false));
            request.Host?.ReportTaskProgress(request.ChatId, message);
            return Task.FromResult(ToolResults.Make(request, Name, "已向用户汇报进度。"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(ToolResults.Make(request, Name, $"【汇报失败】{ex.Message}", false));
        }
    }
}
