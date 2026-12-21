using System.Text.Json;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Ports.PersonaTools;

/// <summary>
/// 拟人化工具集（PersonaTools）：情绪（即时）× 性格（长期档案）。
/// 工具独立、按需调用、可单独安装卸载——主程序零改动（设计文档见同目录 design.md / rationale.md）。
///   - emotion_assess      当前消息情绪基调 → WARM/NEUTRAL/RESERVED 语气建议（CEQ 客观计数器）
///   - personality_query   查询群成员档案（按群存档，主键=账号 ID）
///   - personality_update  累积性格观察（多轮证据 + 平滑 + 禁定性标签 + 可人工修订）
/// 存档：Persona_tools_data/（删除工具即删除存档）。
/// </summary>

/// <summary>工具集公共配置与存档（端口重载会重建类型，配置随之刷新）。</summary>
internal static class PersonaStore
{
    public static string RootDir { get; } =
        Path.Combine(Path.GetDirectoryName(typeof(PersonaStore).Assembly.Location)!, "Persona_tools_data");

    // 配置（Persona_tools.json，与 dll 同名）
    public static int MinEvidence { get; private set; } = 3;

    public static HashSet<string> ProfanityWords { get; private set; } =
        new(StringComparer.OrdinalIgnoreCase) { "傻逼", "煞笔", "脑残", "废物", "去死", "滚" };

    static PersonaStore()
    {
        try
        {
            var configPath = Path.ChangeExtension(typeof(PersonaStore).Assembly.Location, ".json");
            if (File.Exists(configPath))
            {
                var cfg = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
                MinEvidence = Math.Max(1, cfg?["persona"]?["min_evidence"]?.GetValue<int>() ?? 3);
                var words = (cfg?["emotion"]?["profanity_words"]?.GetValue<string>() ?? "")
                    .Split(new[] { ',', '，', ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (words.Length > 0) ProfanityWords = words.ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { /* 配置损坏用默认值 */ }
        try { Directory.CreateDirectory(RootDir); } catch { }
    }

    public static string Sanitize(string chatId)
    {
        var safe = new string(chatId.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        return safe.Length == 0 ? "default" : safe;
    }

    /// <summary>账号 ID 校验：昵称含中文等非 ASCII 字符，账号 ID 是纯 ASCII（QQ 数字号 / openid）。
    /// 模型误把昵称当 ID 时在此拦截并给出纠正指引。合法返回 null。</summary>
    public static string? CheckId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "user_id 不能为空。";
        if (id.Any(c => c > 127))
            return $"'{id}' 看起来是昵称，不是账号 ID。请从消息里【昵称后括号内】取账号数字 ID（如'发言人：腾讯网(1300000000)'中的 1300000000），昵称请填 nickname 字段。";
        return null;
    }

    /// <summary>友好度记账：情绪判定结果按 0.95 衰减后累计（WARM +1 / RESERVED −1），
    /// 存于该成员画像条目的 affinity 字段（未传 user_id 时记在会话级 #chat 键）。返回当前值与标签。</summary>
    public static (int Value, string Label) AdjustAffinity(string chatId, string userId, int delta)
    {
        var key = string.IsNullOrWhiteSpace(userId) ? "#chat" : userId;
        try
        {
            var path = PersonalityQueryTool.ArchivePath(chatId);
            lock (typeof(PersonaStore))
            {
                JsonObject archive = ReadJson(path) ?? new JsonObject();
                var entry = archive[key] as JsonObject ?? new JsonObject();
                var aff = (int)Math.Round((entry["affinity"]?.GetValue<int>() ?? 0) * 0.95) + delta;
                aff = Math.Clamp(aff, -50, 100);
                entry["affinity"] = aff;
                archive[key] = entry;
                WriteJson(path, archive);
                return (aff, AffinityLabel(aff));
            }
        }
        catch { return (0, "一般"); }
    }

    private static string AffinityLabel(int aff) => aff switch
    {
        >= 15 => "很熟，可以更亲昵",
        >= 5 => "比较熟",
        >= -4 => "一般",
        _ => "有点疏远，注意分寸",
    };

    /// <summary>带锁读 JSON 文件；不存在返回 null。</summary>
    public static JsonObject? ReadJson(string path)
    {
        try
        {
            lock (typeof(PersonaStore))
            {
                if (!File.Exists(path)) return null;
                return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            }
        }
        catch { return null; }
    }

    /// <summary>带锁原子写 JSON。</summary>
    public static void WriteJson(string path, JsonObject obj)
    {
        try
        {
            lock (typeof(PersonaStore))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, obj.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, path, true);
            }
        }
        catch { }
    }

    /// <summary>审计日志（每轮一行，可离线复盘）。</summary>
    public static void Audit(string tool, string chatId, JsonObject args, string result, bool ok)
    {
        try
        {
            lock (typeof(PersonaStore))
            {
                File.AppendAllText(Path.Combine(RootDir, "audit.log"),
                    new JsonObject
                    {
                        ["ts"] = DateTimeOffset.UtcNow.ToString("o"),
                        ["tool"] = tool,
                        ["chat"] = chatId,
                        ["args"] = args,
                        ["result"] = result,
                        ["ok"] = ok,
                    }.ToJsonString() + Environment.NewLine);
            }
        }
        catch { }
    }
}

/// <summary>情绪表达工具：CEQ 客观计数器 + 模型语义判断 → 情绪档 + 姿态档（友善/对等/反击），并累计友好度。</summary>
public sealed class EmotionAssessTool : ITool
{
    public string Name => "emotion_assess";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "判断一条聊天消息的情绪基调并给出「情绪档 + 姿态档」建议（姿态 = 友善/对等/反击：对方友好就活泼亲切、对方暴躁或带敌意就毒舌回怼——动态自适应，不附和）。每次回复前请按序调用：① emotion_assess（本消息）→ ② personality_query（发言人画像）→ ③ 输出回复；背景成员的新信息在回复前用 personality_update 顺带写入；纯表情/图片等无文本消息可全部跳过。请在每次回复前先调用本工具：把当前消息文本作为 message 传入，并把你自己对情绪的语义判断作为 judgment 传入（取值 happy/neutral/angry，正面=happy、负面或带敌意=angry、拿不准=neutral）；若消息有明确发言人，把其账号 ID 作为 user_id 传入（用于累计友好度）。本工具只影响语气与回应姿态，不影响事实性内容；工具调用与结果不要向群友播报。档位结果需结合该成员的画像（personality_query，含期望风格与成熟度）与友好度，映射为适合此人的回应姿态：同一档位对不同成员姿态可不同（喜欢被怼者可傲娇回怼、喜欢被宠者可亲昵安抚、玻璃心者可冷处理）；优先级：人设边界 > 期望风格 > 本档位+友好度。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["message"] = new JsonObject { ["type"] = "string", ["description"] = "要判断的消息文本（通常取自说话人当前发言内容）" },
                ["judgment"] = new JsonObject { ["type"] = "string", ["description"] = "可选：你自己对该消息情绪的语义判断，取值 happy / neutral / angry（负面或带敌意 = angry）" },
                ["user_id"] = new JsonObject { ["type"] = "string", ["description"] = "可选：说话人的账号数字 ID（消息里昵称后括号内），用于按成员累计友好度" },
            },
            ["required"] = new JsonArray("message"),
        },
        MaxRetries = 0,
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var text = request.Arguments.TryGetValue("message", out var m) ? m.GetString() ?? "" : "";
        var judgment = request.Arguments.TryGetValue("judgment", out var j) ? j.GetString() ?? "" : "";
        var userId = request.Arguments.TryGetValue("user_id", out var u) ? u.GetString() ?? "" : "";
        var (tier, _) = ComputeTier(text, judgment);
        var content = tier switch
        {
            "WARM" => "[情绪] WARM｜姿态：友善 —— 可以活泼一点：撒娇卖萌、多用语气词、回应放得开。（请结合该成员画像的期望风格与成熟度微调：低成熟度保持通用友善即可。）",
            "RESERVED" => "[情绪] RESERVED｜姿态：反击 —— 对方带敌意/暴躁时，可以带小脾气、毒舌回怼，不惯着；但底线是不歪曲事实、不主动辱骂、见好就收。（请结合该成员画像的期望风格微调：喜欢对线者可怼得更带劲，玻璃心者可冷处理。）",
            _ => "[情绪] NEUTRAL｜姿态：对等 —— 自然交流即可，活泼适中。（请结合该成员画像的期望风格与成熟度微调姿态。）",
        };

        // 友好度记账：WARM +1 / RESERVED −1 / NEUTRAL 0（带 0.95 衰减，防刷分）
        int delta = tier switch { "WARM" => 1, "RESERVED" => -1, _ => 0 };
        if (delta != 0)
            PersonaStore.AdjustAffinity(request.ChatId, userId, delta);

        PersonaStore.Audit(Name, request.ChatId,
            new JsonObject { ["len"] = text.Length, ["j"] = judgment, ["u"] = userId }, tier, true);
        return Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId, Name = Name, Content = content,
        });
    }

    private static (string Tier, bool Hostile) ComputeTier(string text, string? judgment)
    {
        if (string.IsNullOrWhiteSpace(text)) return ("NEUTRAL", false);
        double score = 0;

        // 负面词表命中：脏话直接进负档（单次命中即判敌意，修正此前"骂人判中性"的钝感）
        int hits = 0;
        foreach (var w in PersonaStore.ProfanityWords)
            if (text.Contains(w, StringComparison.OrdinalIgnoreCase)) hits++;
        if (hits > 0) score -= 0.55;

        // 模型语义判断通道（happy/neutral/angry）
        switch (judgment?.Trim().ToLowerInvariant())
        {
            case "angry" or "负面" or "生气" or "敌意": score -= 0.45; break;
            case "happy" or "正面" or "开心" or "友好": score += 0.45; break;
            default: break;
        }

        // CEQ 微调：感叹号占比（负面权重）与长度（轻度正面权重）
        int exclaim = text.Count(c => c == '!' || c == '！');
        double exclaimRatio = text.Length > 0 ? (double)exclaim / text.Length : 0;
        score -= 0.15 * Math.Clamp(exclaimRatio * 10, 0, 1);
        score += 0.2 * Math.Clamp(text.Length / 400.0, 0, 1);

        if (score < -0.35) return ("RESERVED", true);
        if (score > 0.30) return ("WARM", false);
        return ("NEUTRAL", false);
    }
}

/// <summary>性格画像查询工具：按群存档、主键=账号 ID、返回文字画像。</summary>
public sealed class PersonalityQueryTool : ITool
{
    public string Name => "personality_query";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "查询当前群聊某位成员的性格画像（按群分别存储，文字描述）。回复特定成员时请先调用本工具获取其画像，据此选择回复的语言风格。返回含画像成熟度（低/中/高）：低＝以通用风格为主、仅作参考；中＝适当融入画像特征；高＝以画像风格为主。并注意画像中的「期望风格」（该成员希望被如何回应，如喜欢被怼/被宠/被正经对待）。注意：昵称可能随时变化，账号 ID 唯一不变——请用账号 ID 查询（消息里昵称后括号中的部分，如 QQ 号或 openid），称呼成员时用昵称。画像只影响语气与措辞，不改变事实判断；工具调用与结果不要向群友播报。若同时安装了情绪工具（emotion_assess），请结合其情绪结果与期望风格一起决定回复姿态。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["user_id"] = new JsonObject { ["type"] = "string", ["description"] = "成员的账号 ID（消息里昵称后括号中的部分，如 QQ 号或 openid）" },
                ["nickname"] = new JsonObject { ["type"] = "string", ["description"] = "成员的当前昵称（可选，用于档案显示名更新）" },
            },
            ["required"] = new JsonArray("user_id"),
        },
        MaxRetries = 0,
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var id = request.Arguments.TryGetValue("user_id", out var i) ? i.GetString() ?? "" : "";
        var nick = request.Arguments.TryGetValue("nickname", out var n) ? n.GetString() ?? "" : "";
        var path = ArchivePath(request.ChatId);
        var archive = PersonaStore.ReadJson(path);
        string content;
        bool ok = true;

        if (id.Length == 0)
        {
            content = "缺少 user_id（账号 ID）。请从消息里昵称后括号中取。";
            ok = false;
        }
        else if (PersonaStore.CheckId(id) is string qIdErr)
        {
            content = qIdErr;
            ok = false;
        }
        else if (archive == null || archive[id] is not JsonObject entry)
        {
            content = $"【{nick} 暂无性格画像。请立即调用 personality_update，用 1-2 句写下你观察到的性格画像（说话风格、话题偏好等）。】";
        }
        else
        {
            // 显示名随手更新（不改主键）；旧版短标签档案迁移为文字画像
            bool dirty = false;
            if (!string.IsNullOrEmpty(nick)) { entry["display_name"] = nick; dirty = true; }
            var portrait = entry["portrait"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(portrait) && entry["traits"] is JsonArray legacy)
            {
                portrait = string.Join("；", legacy.Select(t => t?.GetValue<string>() ?? "").Where(s => s.Length > 0));
                entry["portrait"] = portrait;
                entry.Remove("traits");
                dirty = true;
            }
            if (dirty) PersonaStore.WriteJson(path, archive);
            var n_ev = entry["evidence_count"]?.GetValue<int>() ?? 0;
            var display = entry["display_name"]?.GetValue<string>() ?? id;
            if (string.IsNullOrWhiteSpace(portrait))
            {
                content = $"【{display} 的画像为空。请立即调用 personality_update 补写 1-2 句性格画像。】";
            }
            else
            {
                var aff = entry["affinity"]?.GetValue<int>() ?? 0;
                var affLabel = aff >= 15 ? "很熟，可以更亲昵"
                    : aff >= 5 ? "比较熟"
                    : aff >= -4 ? "一般"
                    : "有点疏远，注意分寸";
                // 画像成熟度：碎片次数 + 画像长度（渐进式启用：低=通用风格为主，高=画像为主）
                var nPortraitLen = portrait.Length;
                var (maturity, maturityHint) = (n_ev >= 8 && nPortraitLen >= 150) ? ("高", "以画像风格为主")
                    : (n_ev >= 3 || nPortraitLen >= 60) ? ("中", "适当融入画像特征")
                    : ("低", "以通用风格为主，画像仅作参考");
                content = $"{display} 的性格画像：{portrait}（画像成熟度：{maturity}——{maturityHint}；已互动 {n_ev} 次；友好度 {aff}，{affLabel}；仅供参考，不改变事实判断）";
            }
        }
        PersonaStore.Audit(Name, request.ChatId,
            new JsonObject { ["id"] = id }, ok ? "ok" : "fail", ok);
        return Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId, Name = Name, Content = content, Success = ok,
        });
    }

    internal static string ArchivePath(string chatId)
        => Path.Combine(PersonaStore.RootDir, "personas", PersonaStore.Sanitize(chatId) + ".json");
}

/// <summary>性格档案累积工具：多轮证据 + 平滑 + 禁定性标签 + 可人工修订。</summary>
public sealed class PersonalityUpdateTool : ITool
{
    public string Name => "personality_update";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "把某位群成员的性格画像写入档案（按群存储，账号 ID 定位——昵称可能变化，ID 唯一不变）。两种模式：① mode=full 整体改写——先调用 personality_query 读取旧画像，再传入修正后的完整画像文本（结合旧画像与本次新观察），用于画像质量提升；② mode=fragment 增量补充——无需先查，把你在背景消息中观察到该成员的新碎片信息写成 1-2 句传入，本工具会追加进其画像（自动去重、有长度上限）。碎片内容包括三类：a) 说话风格/话题偏好/性格特征；b) 期望风格——从该成员对 AI 的言行反推其希望被如何回应（总挑衅≈想被怼、总撒娇≈想被宠、正经提问≈要正经回答）；c) 成员间的互动关系（谁和谁爱斗嘴、关系亲近）。【每轮对话中，请务必顺带检查背景消息里除当前发言人以外的其他成员：凡其发言中有上述三类新信息，就分别为其调用本工具一次（mode=fragment，user_id 用其昵称后括号内的账号数字 ID）；无新信息或重复信息不写。】禁止侮辱性/定性标签（如\"蠢、坏\"）；工具调用与结果不要向群友播报。若同时安装了情绪工具（emotion_assess），可结合其情绪结果决定本次画像侧重。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["user_id"] = new JsonObject { ["type"] = "string", ["description"] = "成员的账号 ID（消息里昵称后括号中的部分）" },
                ["nickname"] = new JsonObject { ["type"] = "string", ["description"] = "成员的当前昵称" },
                ["portrait"] = new JsonObject { ["type"] = "string", ["description"] = "mode=full 时：修正后的完整画像文本（2-5 句文字描述，覆盖旧画像）" },
                ["observation"] = new JsonObject { ["type"] = "string", ["description"] = "mode=fragment 时：本次观察到的新信息（1-2 句；可含性格特征、期望风格或成员间互动关系，追加进现有画像）" },
                ["mode"] = new JsonObject { ["type"] = "string", ["description"] = "full=整体改写（默认，需先查询旧画像）；fragment=增量补充（无需先查）" },
            },
            ["required"] = new JsonArray("user_id"),
        },
        MaxRetries = 0,
    };

    // 定性/侮辱标签硬拦截（与情绪词表同源 + 扩展）
    private static readonly HashSet<string> Banned =
        new(StringComparer.OrdinalIgnoreCase) { "蠢", "坏", "傻", "垃圾", "弱智", "脑残", "不可理喻", "废物", "傻逼", "煞笔" };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var id = request.Arguments.TryGetValue("user_id", out var i) ? i.GetString() ?? "" : "";
        var nick = request.Arguments.TryGetValue("nickname", out var n) ? n.GetString() ?? "" : "";
        var portrait = request.Arguments.TryGetValue("portrait", out var p) ? p.GetString() ?? "" : "";
        var observation = request.Arguments.TryGetValue("observation", out var o) ? o.GetString() ?? "" : "";
        var mode = request.Arguments.TryGetValue("mode", out var m) ? m.GetString() ?? "" : "";
        bool isFragment = mode.Equals("fragment", StringComparison.OrdinalIgnoreCase)
                          || (!string.IsNullOrWhiteSpace(observation) && string.IsNullOrWhiteSpace(portrait));
        var writeText = isFragment ? observation : portrait;
        var path = PersonalityQueryTool.ArchivePath(request.ChatId);
        string content;

        if (id.Length == 0 || string.IsNullOrWhiteSpace(writeText))
        {
            content = isFragment ? "缺少 user_id 或 observation（增量描述）。" : "缺少 user_id 或 portrait（画像文本）。";
            PersonaStore.Audit(Name, request.ChatId, new JsonObject { ["id"] = id }, "fail", false);
            return Task.FromResult(new ToolCallResult
            {
                ToolCallId = request.ToolCallId, Name = Name, Content = content, Success = false,
            });
        }
        if (PersonaStore.CheckId(id) is string uIdErr)
        {
            PersonaStore.Audit(Name, request.ChatId, new JsonObject { ["id"] = id }, "bad_id", false);
            return Task.FromResult(new ToolCallResult
            {
                ToolCallId = request.ToolCallId, Name = Name, Content = uIdErr, Success = false,
            });
        }

        // 定性标签硬拦截
        foreach (var b in Banned)
            if (writeText.Contains(b, StringComparison.OrdinalIgnoreCase))
            {
                content = "画像被拒绝：请使用文字画像式描述（说话风格、话题偏好等），不要使用定性或侮辱性标签。";
                PersonaStore.Audit(Name, request.ChatId, new JsonObject { ["id"] = id }, "banned", false);
                return Task.FromResult(new ToolCallResult
                {
                    ToolCallId = request.ToolCallId, Name = Name, Content = content, Success = false,
                });
            }

        var archive = PersonaStore.ReadJson(path) ?? new JsonObject();
        var entry = archive[id] as JsonObject ?? new JsonObject();
        if (string.IsNullOrEmpty(nick)) nick = entry["display_name"]?.GetValue<string>() ?? id;
        entry["display_name"] = nick;
        entry["notes"] ??= "";   // 管理员手写备注，工具永不覆盖
        entry.Remove("traits");  // 旧版短标签结构清理

        if (isFragment)
        {
            // 增量补充：追加进现有画像（去重 + 长度上限 500 字，超限保留最近内容）
            var old = entry["portrait"]?.GetValue<string>() ?? "";
            var trimmed = writeText.Trim().TrimEnd('。', '.', '；', ';');
            if (old.Contains(trimmed, StringComparison.OrdinalIgnoreCase) || trimmed.Length == 0)
            {
                content = $"{nick} 的画像未变化（该信息已存在）。";
                PersonaStore.Audit(Name, request.ChatId, new JsonObject { ["id"] = id }, "dedup", true);
                return Task.FromResult(new ToolCallResult
                {
                    ToolCallId = request.ToolCallId, Name = Name, Content = content,
                });
            }
            var merged = string.IsNullOrWhiteSpace(old) ? trimmed : $"{old}；{trimmed}";
            if (merged.Length > 500) merged = merged[^500..];
            entry["portrait"] = merged;
        }
        else
        {
            entry["portrait"] = writeText.Trim();   // 整体改写：模型基于旧画像+新观察改写
        }
        entry["evidence_count"] = (entry["evidence_count"]?.GetValue<int>() ?? 0) + 1;
        entry["last_evidence"] = DateTimeOffset.UtcNow.ToString("o");
        archive[id] = entry;
        PersonaStore.WriteJson(path, archive);

        content = isFragment
            ? $"已补充 {nick} 的性格画像（互动 {entry["evidence_count"]!.GetValue<int>()} 次）。"
            : $"已更新 {nick} 的性格画像（互动 {entry["evidence_count"]!.GetValue<int>()} 次）。";
        PersonaStore.Audit(Name, request.ChatId, new JsonObject { ["id"] = id, ["mode"] = isFragment ? "fragment" : "full" }, "ok", true);
        return Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId, Name = Name, Content = content,
        });
    }
}
