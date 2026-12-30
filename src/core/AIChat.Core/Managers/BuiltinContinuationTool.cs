using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Core.Managers;

/// <summary>
/// 主程式内置的续答工具（4x 内置化）：单模型自驱动的多轮循环（自问自答）。
/// 同一会话、上下文延续——两种用途：
/// ① 回答超长 = 分层续发；② 串行依赖型工作 = 清单式逐步推进。
/// 计划清单写入 remaining（内部指令，随快照流转），不进回复文本（不向用户暴露）。
/// </summary>
public sealed class LayeredReplyTool : ITool
{
    /// <summary>每层续答回合注入的指令：锁定"同一回答的续写"定位（防重答）。
    /// 语气设计：预约 = 默认动作（正向引导），停止 = 模型自己的判断权（收尾门槛），不用禁令压制。</summary>
    private const string ContinuationInstruction =
        "（分层续答）继续完成你刚才没有说完的同一段回答：接着上面已发出的内容输出下一层——" +
        "每层只讲一个要点（一个方面/一个意思），不要把多个主题塞进同一层，也不要重复已说过的内容或重新开头。" +
        "输出本层前先自问：用户的请求还有要点没讲吗？有 → 必须先调用 layered_reply 预约下一层（这是默认动作）；没有 → 直接输出一句简短收尾。" +
        "停止的决定权在你：只有当你确认已覆盖用户请求的全部要点、且本层就是收束语时，才停止预约。";

    /// <summary>分层上限默认值与钳制区间（与工具参数说明一致：1-20，默认 5）。</summary>
    private const int DefaultMaxHops = 5;
    private const int MaxHopsMin = 1;
    private const int MaxHopsMax = 20;

    public string Name => "layered_reply";

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Enabled = true,
        Description =
            "续答工具（同一会话继续、上下文延续）：当需要分轮推进时调用。适用两种场景：" +
            "① 回答预计超过回复长度限制——每层输出前先调用本工具预约下一层（remaining 填剩余分层计划），" +
            "收到结果后再输出本层内容，每层只讲一个要点，逐层推进直到说完；" +
            "② 需要按步骤逐步推进的复杂工作——调用前先在 remaining 中列出编号计划清单，每完成一步就" +
            "调用本工具预约下一步（remaining 更新进度与剩余步骤），逐步解决并汇报。" +
            "注意：计划清单只写入 remaining（内部流转），不要在回复文本中向用户展示完整清单，只播报进度。" +
            "续答沿用本回合完整上下文，语气保持一致；只有确认全部要点已覆盖才在最后一层直接收尾（不再调用）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["max_hops"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "本回复允许的最大分层数（1-20，默认 5）；用于防止无限分层。",
                },
                ["remaining"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "剩余计划清单（内部流转、不向用户展示）：场景①=接下来每层讲什么；"
                        + "场景②=编号计划 + 各步进度标注（如：①检索数据[已完成] ②对照历史[进行中] ③给结论）。",
                },
            },
            ["required"] = new JsonArray(),
            ["additionalProperties"] = false,
        },
        TimeoutSeconds = 10,
    };

    public async Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        // 防双链：同一临时会话只允许预约一次（模型偶发重复调用 → 第二个请求会再开一条链）
        if (!_bookedSessions.TryAdd(request.SessionId, DateTime.UtcNow))
        {
            return ToolResults.Make(request, Name,
                "本层已预约过下一层，忽略重复调用。请直接输出本层内容（只输出一个要点）。");
        }
        SweepBookedSessions();

        var maxHops = DefaultMaxHops;
        if (request.Arguments.TryGetValue("max_hops", out var m)
            && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var v))
            maxHops = Math.Clamp(v, MaxHopsMin, MaxHopsMax);

        var remaining = "";
        if (request.Arguments.TryGetValue("remaining", out var r) && r.ValueKind == JsonValueKind.String)
            remaining = r.GetString()?.Trim() ?? "";
        var instruction = string.IsNullOrWhiteSpace(remaining)
            ? ContinuationInstruction
            : ContinuationInstruction + $" 你剩余的分层计划是：{remaining}。请按计划输出下一层，不要遗漏计划中的层，也不要新增计划外的层。";

        string result;
        if (request.Host == null)
        {
            result = "宿主不支持分层回复（旧版本）。请把本层内容直接输出并结束。";
        }
        else
        {
            try
            {
                await request.Host.EnqueueContinuationAsync(request.ChatId, instruction, maxHops);
                // 进度锚（工具侧计数，仅用于返回文本）：给模型一个外部序号，防跨层数串
                var seg = NextSegment(request.ChatId);
                result = $"已预约下一层（本轮第 {seg} 段）。现在请只输出本层内容（一个要点/一个方面），" +
                         $"一句话或一小段即可，不要把剩余内容一次说完。";
            }
            catch (Exception ex)
            {
                result = $"分层回复失败（{ex.Message}）。请把本层内容直接输出并结束。";
            }
        }
        return ToolResults.Make(request, Name, result);
    }

    // 同一临时会话只允许预约一次（SessionId 每次推理回合唯一）；定期清理过期条目防泄漏
    private const int BookingSweepThreshold = 512;
    private static readonly TimeSpan BookingRetention = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, DateTime> _bookedSessions = new();
    private static void SweepBookedSessions()
    {
        if (_bookedSessions.Count < BookingSweepThreshold) return;
        var cutoff = DateTime.UtcNow - BookingRetention;
        foreach (var kv in _bookedSessions)
            if (kv.Value < cutoff) _bookedSessions.TryRemove(kv.Key, out _);
    }

    // 进度锚：工具侧每会话分段计数（仅用于返回文本的"第 N 段"提示；5 分钟窗口后重置，与宿主护栏窗口一致）
    private static readonly TimeSpan SegmentResetWindow = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, (int Count, DateTime Last)> _segmentCounts = new();
    private static int NextSegment(string chatId)
    {
        var now = DateTime.UtcNow;
        var (count, last) = _segmentCounts.GetOrAdd(chatId, (0, now));
        if (now - last > SegmentResetWindow) count = 0;
        count++;
        _segmentCounts[chatId] = (count, now);
        return count;
    }
}
