using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace ContinuationTools;

/// <summary>
/// 分层回复工具（任务循环：快照续答）。配合角色设定的"回复长度硬限制"使用：
/// 模型一次说不完时，先调用本工具预约下一层（快照转交、上下文完整保留），
/// 再输出本层内容——逐层推进直到说完，最后一层直接输出收尾。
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

    public string Name => "layered_reply";

    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description =
            "分层回复工具：当你的回答预计会超过回复长度限制（见你的专属提示词）时，用它逐层交付回答。" +
            "每一层输出前，先调用本工具预约下一层（remaining 填剩余分层计划，简短列出接下来每层讲什么），" +
            "收到工具结果后再输出本层内容——每层只讲一个要点（一个方面/一个意思），不超过你的长度限制。" +
            "每轮只预约一层、逐层推进；只有当你确认用户请求的全部要点都已覆盖，才在最后一层直接输出一句简短收尾（该层不再调用）。" +
            "续答会沿用本回合完整上下文（含已发出的各层内容），语气保持一致。",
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
                    ["description"] = "你剩余的分层计划（接下来每层讲什么，简短列出，如：人文、西班牙收尾）。用于让后续各层按计划输出、不遗漏、不多讲。",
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
            return new ToolCallResult
            {
                ToolCallId = request.ToolCallId,
                Name = Name,
                Content = "本层已预约过下一层，忽略重复调用。请直接输出本层内容（只输出一个要点）。",
            };
        }
        SweepBookedSessions();

        var maxHops = 5;
        if (request.Arguments.TryGetValue("max_hops", out var m)
            && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var v))
            maxHops = Math.Clamp(v, 1, 20);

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
        return new ToolCallResult
        {
            ToolCallId = request.ToolCallId,
            Name = Name,
            Content = result,
        };
    }

    // 同一临时会话只允许预约一次（SessionId 每次推理回合唯一）；定期清理过期条目防泄漏
    private static readonly ConcurrentDictionary<string, DateTime> _bookedSessions = new();
    private static void SweepBookedSessions()
    {
        if (_bookedSessions.Count < 512) return;
        var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        foreach (var kv in _bookedSessions)
            if (kv.Value < cutoff) _bookedSessions.TryRemove(kv.Key, out _);
    }

    // 进度锚：工具侧每会话分段计数（仅用于返回文本的"第 N 段"提示；5 分钟窗口后重置，与宿主护栏窗口一致）
    private static readonly ConcurrentDictionary<string, (int Count, DateTime Last)> _segmentCounts = new();
    private static int NextSegment(string chatId)
    {
        var now = DateTime.UtcNow;
        var (count, last) = _segmentCounts.GetOrAdd(chatId, (0, now));
        if (now - last > TimeSpan.FromMinutes(5)) count = 0;
        count++;
        _segmentCounts[chatId] = (count, now);
        return count;
    }
}
