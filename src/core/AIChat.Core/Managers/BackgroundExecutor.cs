using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Core.Managers;

/// <summary>
/// 后台执行器（任务型 Agent 编排层 P1/P3/P4）：每个任务一个后台子代理循环。
/// 不占会话消息队列；并发上限 4；单任务超时 10 分钟；每轮检查取消状态。
/// 完成后由宿主回注会话，模型自然语言向用户汇报。
/// </summary>
public sealed class BackgroundExecutor
{
    private readonly AgentHost _host;
    private readonly ILogSink _log;
    private const int MaxConcurrentTasks = 4;
    private readonly SemaphoreSlim _slots = new(MaxConcurrentTasks, MaxConcurrentTasks);
    private static readonly TimeSpan TaskTimeout = TimeSpan.FromMinutes(10);
    /// <summary>后台子代理工具轮数上限：随 system.json 的 task_agent.max_tool_rounds 可配（默认 10）。</summary>
    private const int DefaultMaxToolRounds = 10;
    private const int MinToolRounds = 3;
    private const int MaxToolRounds = 50;
    private int _maxToolRounds = DefaultMaxToolRounds;
    /// <summary>父任务汇总全文交付的安全阈值（字符数，≈8k token）；超过才启用分块 map-reduce 摘要。</summary>
    private const int MergeFullThreshold = 32000;
    /// <summary>map-reduce 分块字符上限（每块约 8000 字，先各自摘要、再合并摘要）。</summary>
    private const int MapReduceChunkChars = 8000;
    /// <summary>子循环懒式压缩阈值（字符数）与保留的最近轮次（较早轮次的工具结果就地截断）。</summary>
    private const int ChildCompactThreshold = 24000;
    private const int ChildKeepRecentTools = 4;
    /// <summary>工具结果文本就地截断长度（轮数兜底汇总与懒式压缩共用）。</summary>
    private const int ToolResultTruncateChars = 800;

    public void UpdateMaxToolRounds(int max)
    {
        if (max >= MinToolRounds) _maxToolRounds = Math.Min(max, MaxToolRounds);   // 下限 3（保底），上限 50（防失控）
    }
    // P4 父任务汇总：轮询间隔 2 秒、20 分钟超时
    private static readonly TimeSpan FanOutTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan FanOutPollInterval = TimeSpan.FromSeconds(2);

    public BackgroundExecutor(AgentHost host)
    {
        _host = host;
        _log = host.Log;
    }

    /// <summary>启动后台执行（登记为 RUNNING 前的排队不影响会话）。
    /// reportBack=false = 完成后不回注会话（P4 子任务：只由父任务汇总回注，避免刷屏）。</summary>
    public void Start(TaskRecord task, string modelName, bool reportBack = true)
        => _ = Task.Run(() => RunAsync(task, modelName, reportBack));

    private async Task RunAsync(TaskRecord task, string modelName, bool reportBack)
    {
        await _slots.WaitAsync();
        try
        {
            if (task.State == TaskStates.Canceled) return;   // 排队期间已被取消，静默
            task.State = TaskStates.Running;
            task.Progress.Add($"{TaskTime.Now()} 任务开始（模型 {modelName}）");
            _host.Tasks.Upsert(task);

            using var cts = new CancellationTokenSource(TaskTimeout);
            var messages = new List<JsonObject> { BuildSystem(task), BuildUser(task) };
            // P3：把该会话启用的工具清单交给后台子代理（tasks_report 等可在后台调用）；
            // 会话不可用时仅用系统指令（不给工具）。
            JsonArray? tools = null;
            try
            {
                var chatMode = _host.Context.GetAsync(task.ChatId).GetAwaiter().GetResult().ChatMode;
                tools = _host.Tools.BuildDefinitions(task.ChatId, chatMode);
            }
            catch { /* 会话不可用时不给工具 */ }
            var finalText = "";
            try
            {
                for (var round = 0; round <= _maxToolRounds; round++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (task.State == TaskStates.Canceled) return;   // 状态保持 CANCELED（记录级取消已由宿主落盘）

                    var response = await _host.Ports.SendToModelAsync(new ModelRequestData
                    {
                        ChatId = task.ChatId,
                        SessionData = BuildSession(modelName, messages, tools),
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                    });
                    if (response == null) throw new Exception("模型无响应");
                    if (!string.IsNullOrEmpty(response.FailureHint)) throw new Exception(response.FailureHint);

                    if (response.ToolCalls.Count > 0 && round < _maxToolRounds)
                    {
                        // 工具轮：追加 assistant(tool_calls) 与各 tool 结果，进入下一轮
                        messages.Add(BuildAssistant(response));
                        foreach (var call in response.ToolCalls)
                        {
                            if (task.State == TaskStates.Canceled) return;
                            var result = await _host.Tools.ExecuteAsync(new ToolCallRequest
                            {
                                ToolCallId = call.Id,
                                Name = call.Function.Name,
                                Arguments = ParseArgs(call.Function.Arguments),
                                ChatId = task.ChatId,
                                SessionId = task.TaskId,
                                Host = _host,
                            });
                            messages.Add(new JsonObject
                            {
                                ["role"] = "tool",
                                ["tool_call_id"] = call.Id,
                                ["content"] = result.Content,
                            });
                            task.Progress.Add($"{TaskTime.Now()} 工具 {call.Function.Name}: {(result.Success ? "完成" : "失败")}");
                            _host.Tasks.Upsert(task);
                            _log.Debug($"后台任务 {task.TaskId} 工具轮: {call.Function.Name} ({(result.Success ? "ok" : "fail")})");
                        }
                        CompactChildMessages(messages);
                        continue;
                    }

                    finalText = response.Content?.Trim() ?? "";
                    if (finalText.Length > 0) break;
                    // 无正文且无工具（纯思考/空响应）→ 再转一轮；轮次耗尽由下方兜底
                }

                if (finalText.Length == 0) finalText = BuildFallbackSummary(messages);
                if (finalText.Length == 0) throw new Exception("模型未产出最终结果");
                task.State = TaskStates.Done;
                task.Result = finalText;
                task.Progress.Add($"{TaskTime.Now()} 任务完成");
                _host.Tasks.Upsert(task);
                _log.Info($"后台任务完成: {task.TaskId}（{task.ChatId}）");
            }
            catch (OperationCanceledException)
            {
                task.State = TaskStates.Failed;
                task.Result = "任务超时（10 分钟）";
                task.Progress.Add($"{TaskTime.Now()} 任务超时");
                _host.Tasks.Upsert(task);
            }
            catch (Exception ex)
            {
                task.State = TaskStates.Failed;
                task.Result = ex.Message;
                task.Progress.Add($"{TaskTime.Now()} 任务失败: {ex.Message}");
                _host.Tasks.Upsert(task);
                _log.Error($"后台任务失败: {task.TaskId}（{ex.Message}）");
            }
            finally
            {
                // DONE/FAILED 回注会话；CANCELED 静默（用户已主动停止）
                if (reportBack && task.State is TaskStates.Done or TaskStates.Failed) _host.EnqueueTaskResult(task);
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    // ---------------- P4 并发 fan-out：父任务汇总循环 ----------------

    /// <summary>启动父任务汇总循环（P4）：不占执行槽，轮询子任务直到全部终态
    /// （DONE/FAILED/CANCELED，间隔 2 秒，20 分钟超时），合并结果经父模型摘要压缩后写入父任务并回注。</summary>
    public void StartFanOut(TaskRecord parent, IReadOnlyList<TaskRecord> children, string modelName)
        => _ = Task.Run(() => AggregateAsync(parent, children, modelName));

    private async Task AggregateAsync(TaskRecord parent, IReadOnlyList<TaskRecord> children, string modelName)
    {
        using var cts = new CancellationTokenSource(FanOutTimeout);
        try
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (parent.State == TaskStates.Canceled)
                {
                    // 父任务被取消：尚未终态的子任务一并取消（子任务不回注，静默收尾）
                    CancelRemaining(children, "父任务已取消");
                    return;
                }
                if (children.All(c => c.State is TaskStates.Done or TaskStates.Failed or TaskStates.Canceled)) break;
                await Task.Delay(FanOutPollInterval, cts.Token);
            }

            // 全文合并（不预压缩，与 DSH 一致：父代 = 最终合成者）。
            // 仅当合并体超过安全阈值（≈8k token）时，才启用分块 map-reduce 摘要兜底
            var sb = new StringBuilder();
            for (var i = 0; i < children.Count; i++)
            {
                var c = children[i];
                sb.AppendLine($"子任务{i + 1}（{c.Instruction.Truncate(30)}）：{ChildResultText(c)}");
            }
            var merged = sb.ToString().TrimEnd();
            parent.Result = merged.Length <= MergeFullThreshold
                ? merged
                : await SummarizeMapReduceAsync(parent, modelName, children);
            parent.State = TaskStates.Done;
            parent.Progress.Add($"{TaskTime.Now()} 父任务汇总完成（{children.Count} 个子任务"
                + (parent.Result == merged ? "，全文交付" : "，已分块摘要") + "）");
            _host.Tasks.Upsert(parent);
            _host.EnqueueTaskResult(parent);
            _log.Info($"父任务汇总完成: {parent.TaskId}（{parent.ChatId}）");
        }
        catch (OperationCanceledException)
        {
            parent.State = TaskStates.Failed;
            parent.Result = "汇总超时（20 分钟）：未完成的子任务已取消";
            parent.Progress.Add($"{TaskTime.Now()} 父任务汇总超时");
            CancelRemaining(children, "父任务汇总超时");
            _host.Tasks.Upsert(parent);
            _host.EnqueueTaskResult(parent);
            _log.Warn($"父任务汇总超时: {parent.TaskId}");
        }
        catch (Exception ex)
        {
            parent.State = TaskStates.Failed;
            parent.Result = ex.Message;
            parent.Progress.Add($"{TaskTime.Now()} 父任务汇总失败: {ex.Message}");
            CancelRemaining(children, "父任务汇总失败");
            _host.Tasks.Upsert(parent);
            _host.EnqueueTaskResult(parent);
            _log.Error($"父任务汇总失败: {parent.TaskId}（{ex.Message}）");
        }
    }

    /// <summary>把尚未终态的子任务置为 CANCELED（父任务取消/超时收尾）。</summary>
    private void CancelRemaining(IReadOnlyList<TaskRecord> children, string reason)
    {
        foreach (var c in children)
        {
            if (c.State is not (TaskStates.Pending or TaskStates.Running)) continue;
            c.State = TaskStates.Canceled;
            c.Progress.Add($"{TaskTime.Now()} {reason}，子任务被取消");
            _host.Tasks.Upsert(c);
        }
    }

    /// <summary>子任务结果行文本：DONE = 结果正文；FAILED = 「失败：」前缀；其余（CANCELED）= 已取消。</summary>
    private static string ChildResultText(TaskRecord child)
        => child.State switch
        {
            TaskStates.Done => child.Result,
            TaskStates.Failed => "失败：" + child.Result,
            _ => "已取消",
        };

    /// <summary>父模型单次摘要压缩（防拼接体撞 token 上限）；调用失败时退回原文拼接。
    /// 分块 map-reduce 的块摘要与最终合并摘要都调用本方法（失败兜底口径一致）。</summary>
    private async Task<string> SummarizeAsync(TaskRecord parent, string modelName, string collected)
    {
        try
        {
            var response = await _host.Ports.SendToModelAsync(new ModelRequestData
            {
                ChatId = parent.ChatId,
                SessionData = BuildSession(modelName, new List<JsonObject>
                {
                    new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = "你是任务汇总者：把下列各子任务的结果合并为一个简明、结构化、信息无损的中文总结"
                            + "（保留关键数据与结论，去除过程噪音；不要寒暄）。",
                    },
                    new JsonObject { ["role"] = "user", ["content"] = collected },
                }, null),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            });
            var summary = response?.Content?.Trim();
            if (!string.IsNullOrEmpty(summary)) return summary;
        }
        catch (Exception ex)
        {
            _log.Warn($"父任务摘要失败，退回原文拼接: {parent.TaskId}（{ex.Message}）");
        }
        return collected.TrimEnd();
    }

    /// <summary>合并体超安全阈值时的分块 map-reduce：每块约 8000 字各自摘要，块摘要再合并摘要一次。
    /// 仅物理装不下时才走这条路（损失有界，且远小于单点截断）。
    /// 错误处理与单次摘要统一：块摘要均经 SummarizeAsync（内部失败自动退回原文），无需额外兜底。</summary>
    private async Task<string> SummarizeMapReduceAsync(TaskRecord parent, string modelName, IReadOnlyList<TaskRecord> children)
    {
        var pieces = new List<string>();
        var cur = new StringBuilder();
        foreach (var c in children)
        {
            var line = $"子任务（{c.Instruction.Truncate(30)}）：{ChildResultText(c)}";
            if (cur.Length > 0 && cur.Length + line.Length > MapReduceChunkChars) { pieces.Add(cur.ToString()); cur.Clear(); }
            cur.AppendLine(line);
        }
        if (cur.Length > 0) pieces.Add(cur.ToString());

        var summaries = new List<string>();
        foreach (var piece in pieces)
            summaries.Add(await SummarizeAsync(parent, modelName, piece));
        return await SummarizeAsync(parent, modelName,
            "以下是各分块摘要，请合并为一份最终总结（信息无损、结构化）：\n" + string.Join("\n---\n", summaries));
    }

    /// <summary>后台子代理请求体（messages 深拷贝 + 工具清单深拷贝——tools 数组跨轮复用，
    /// 必须 DeepClone 防"already has a parent"）。</summary>
    private static JsonObject BuildSession(string modelName, List<JsonObject> messages, JsonArray? tools)
    {
        var session = new JsonObject
        {
            ["model"] = modelName,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)m.DeepClone()).ToArray()),
        };
        if (tools is { Count: > 0 }) session["tools"] = tools.DeepClone();
        return session;
    }

    /// <summary>轮数耗尽兜底：把已收集的工具结果尽力汇总成"部分成果"文本（不做整体失败），
    /// 与 3x 管线"基于已检索内容尽力回答"的口径一致。无任何工具结果时返回空串（仍判失败）。</summary>
    private static string BuildFallbackSummary(List<JsonObject> messages)
    {
        var parts = new List<string>();
        foreach (var m in messages)
        {
            if (m["role"]?.GetValue<string>() != "tool") continue;
            var content = m["content"]?.GetValue<string>() ?? "";
            if (content.Length == 0) continue;
            parts.Add(content.Length > ToolResultTruncateChars ? content[..ToolResultTruncateChars] + "…" : content);
        }
        if (parts.Count == 0) return "";
        return "（已达工具轮数上限，未产出终稿；以下为已收集到的信息，请用户参考）\n"
            + string.Join("\n---\n", parts);
    }

    /// <summary>宿主侧懒式压缩（对齐 DSH 检查点哲学）：消息总字符数超阈值时，
    /// 把较早轮次的 tool 结果就地截断（最近的保持全文）——旧→压、新→全；无额外模型调用。</summary>
    private static void CompactChildMessages(List<JsonObject> messages)
    {
        var total = 0;
        foreach (var m in messages)
            total += JsonSize(m);
        if (total <= ChildCompactThreshold) return;
        var toolIdx = new List<int>();
        for (var i = 0; i < messages.Count; i++)
            if (messages[i]["role"]?.GetValue<string>() == "tool") toolIdx.Add(i);
        var keep = Math.Max(0, toolIdx.Count - ChildKeepRecentTools);
        for (var t = 0; t < keep; t++)
        {
            var msg = messages[toolIdx[t]];
            var content = msg["content"]?.GetValue<string>() ?? "";
            if (content.Length > ToolResultTruncateChars)
                msg["content"] = content[..ToolResultTruncateChars] + "…（较早轮次，已压缩）";
        }
    }

    private static int JsonSize(JsonObject node)
        => node.ToJsonString().Length;

    /// <summary>子代理系统消息：会话当前系统提示词（核心 + 专属，Context 已组合）+ 执行者指令。</summary>
    private JsonObject BuildSystem(TaskRecord task)
    {
        var sys = "";
        try
        {
            var ctx = _host.Context.GetAsync(task.ChatId).GetAwaiter().GetResult();
            sys = ctx.Messages.FirstOrDefault(m => m.Role == "system")?.Content as string ?? "";
        }
        catch { /* 会话不可用时仅用执行者指令 */ }
        const string extra = "【后台任务执行者】你正在后台执行一个用户委托的任务。请直接推进工作（按需调用工具），"
            + "完成后输出最终结果文本；不要寒暄、不要分段试探、不要询问确认。"
            + "需要向用户汇报进度时调用 tasks_report 工具，仅在重大节点报告（如阶段完成/遇到阻塞/即将产出结果），"
            + "同一节点只报一次，不要重复或连续发多条相近进度。"
            + "如需拆分子任务：相互独立的子任务才可并行（同一次 sub_tasks 内各子任务互不可见结果），"
            + "有依赖关系的步骤必须串行——先完成前一步并拿到结果，再派发下一步并把前一步结果写入 note。";
        return new JsonObject { ["role"] = "system", ["content"] = sys + "\n" + extra };
    }

    private static JsonObject BuildUser(TaskRecord task)
    {
        var content = $"任务指令：{task.Instruction}";
        if (!string.IsNullOrEmpty(task.Snapshot)) content += $"\n附加上下文要点：{task.Snapshot}";
        return new JsonObject { ["role"] = "user", ["content"] = content };
    }

    private static JsonObject BuildAssistant(ModelResponseData response)
    {
        var calls = new JsonArray(response.ToolCalls.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id,
            ["type"] = c.Type,
            ["function"] = new JsonObject { ["name"] = c.Function.Name, ["arguments"] = c.Function.Arguments },
        }).ToArray());
        var msg = new JsonObject { ["role"] = "assistant" };
        if (!string.IsNullOrEmpty(response.Content)) msg["content"] = response.Content;
        else msg["content"] = null;
        if (calls.Count > 0) msg["tool_calls"] = calls;
        return msg;
    }

    private static Dictionary<string, JsonElement> ParseArgs(string arguments)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments) ?? new();
        }
        catch { return new(); }
    }

}
