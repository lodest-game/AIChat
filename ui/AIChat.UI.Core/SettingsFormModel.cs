using System.IO;
using System.Text.Json.Nodes;
using AIChat.Core;
using AIChat.Core.Plugins;
using AIChat.Core.Util;

namespace AIChat.UI.Core;

/// <summary>
/// 设置页共享表单模型：分类/字段定义、JSON 平铺、schema 说明解析、
/// 值读取/写回与输入解析。WPF 与 Avalonia 两套界面共用本层，
/// 各自只负责控件创建与渲染，杜绝双端逻辑漂移。
/// </summary>

public enum FormFieldType { Bool, Int, Double, Text, MultilineText, MultilineLines, List }

public enum FormCategoryKind { System, Image, Port, Json }

public sealed record FormFieldDef(string[] Path, string Label, string Desc, FormFieldType Type);

public sealed class FormCategory
{
    public required string Title { get; init; }
    public required string Desc { get; init; }
    public required string FilePath { get; init; }
    public required FormCategoryKind Kind { get; init; }
    public string[] RootPath { get; init; } = Array.Empty<string>();
    public Dictionary<string, PortFieldInfo>? Schema { get; init; }
    public PortEntry? Entry { get; init; }
    public List<FormFieldDef> Fields { get; } = new();
}

public static class SettingsFormModel
{
    // ---------------- 分类与字段定义（核心配置部分，端口部分动态生成） ----------------

    public static List<FormCategory> BuildCategories(AgentHost host)
    {
        var list = new List<FormCategory>();
        var systemPath = Path.Combine(host.DataDir, "plugins", "system.json");
        var imagePath = Path.Combine(host.DataDir, "plugins", "image_config.json");

        list.Add(new FormCategory
        {
            Title = "系统 · 模型与工具", Kind = FormCategoryKind.System, FilePath = systemPath,
            RootPath = new[] { "system" },
            Desc = "默认使用哪个模型、是否允许 AI 调用工具等基础行为。",
            Fields =
            {
                new(new[] { "context_manager", "default_model" }, "默认模型",
                    "新会话默认使用的模型（填写「供应商-模型名」全名，如 官方-deepseek-flash；可用 #模型列表 查看）。没有全局模型时自动取本会话可用清单第一个。", FormFieldType.Text),
                new(new[] { "context_manager", "default_tools_call" }, "默认允许工具调用",
                    "新会话默认允许 AI 调用工具（联网搜索、沙箱等）。", FormFieldType.Bool),
                new(new[] { "context_manager", "model", "max_tokens" }, "单次回复最大长度",
                    "AI 一次回复最多写多长。", FormFieldType.Int),
                new(new[] { "context_manager", "model", "temperature" }, "回答发散度 (0~2)",
                    "越高回答越发散，越低越严谨。建议 0.3~1.0。", FormFieldType.Double),
                new(new[] { "context_manager", "model", "stream" }, "流式输出",
                    "界面暂不支持，建议保持关闭。", FormFieldType.Bool),
                new(new[] { "agent", "progress_visible" }, "展示工具调用过程",
                    "开启后，AI 每一步「调用了什么工具、结果如何」都会实时发到对话里（不写入记忆）。方便观察与排查；群聊建议关闭避免刷屏。", FormFieldType.Bool),
                new(new[] { "agent", "max_tool_rounds" }, "工具调用轮次上限",
                    "一条消息最多让 AI 连续调用几轮工具（默认 30）。达到上限会让 AI 先用已查到的信息总结回答，防止无限调用浪费额度。", FormFieldType.Int),
                new(new[] { "task_agent", "max_tool_rounds" }, "后台子代理轮次上限",
                    "后台任务（子代理）最多连续调用几轮工具（默认 10，检索类可调大）。达到上限后子代理会把已收集的信息尽力汇总，而非整体失败。", FormFieldType.Int),
                new(new[] { "debug" }, "调试日志",
                    "开启后日志记录更详细（网络原始数据等），方便排查问题。平时建议关闭。", FormFieldType.Bool),
            }
        });

        list.Add(new FormCategory
        {
            Title = "系统 · 上下文", Kind = FormCategoryKind.System, FilePath = systemPath,
            RootPath = new[] { "system" },
            Desc = "聊天记录的保留与清理策略。",
            Fields =
            {
                new(new[] { "context_manager", "max_user_messages_per_chat" }, "每会话保留消息条数",
                    "每个群/会话最多记住多少条消息，超出自动裁剪最旧的。", FormFieldType.Int),
                new(new[] { "context_manager", "max_context_tokens" }, "记忆总长度上限",
                    "聊天记忆的长度上限（按字数估算），超出自动裁掉最旧内容。", FormFieldType.Int),
                new(new[] { "context_manager", "context_flush_seconds" }, "定时保存间隔（秒）",
                    "聊天记录每隔多少秒保存到硬盘一次（防意外退出丢记忆）。", FormFieldType.Int),
                new(new[] { "context_manager", "cache_inactive_unload_seconds" }, "不活跃释放时间（秒）",
                    "会话多少秒没人说话就从内存释放（记录仍保存在硬盘）。", FormFieldType.Int),
                new(new[] { "context_manager", "concurrent" }, "同会话并发处理",
                    "开启后，同一个群里的多个问题会同时处理（回答顺序可能与提问顺序不同）；此时 #上下文清理、#模型更换 等指令会先等正在进行的处理结束再执行。关闭=一个问题处理完才处理下一个（顺序不乱）。", FormFieldType.Bool),
                new(new[] { "context_manager", "core_prompt" }, "核心提示词",
                    "机器人的性格与行为准则，每行一条。", FormFieldType.MultilineLines),
            }
        });

        list.Add(new FormCategory
        {
            Title = "系统 · 会话与队列", Kind = FormCategoryKind.System, FilePath = systemPath,
            RootPath = new[] { "system" },
            Desc = "回答超时与同时处理数量等限制。",
            Fields =
            {
                new(new[] { "session_manager", "session_timeout_minutes" }, "回答超时（分钟）",
                    "一次回答最多处理多少分钟，超时自动放弃。", FormFieldType.Int),
                new(new[] { "session_manager", "max_sessions" }, "同时处理数量上限",
                    "同时处理的问题数量上限，也等于「最多同时向 AI 发几个请求」。群聊突发时调小可防止 API 被限流。", FormFieldType.Int),
            }
        });

        list.Add(new FormCategory
        {
            Title = "系统 · 权限", Kind = FormCategoryKind.System, FilePath = systemPath,
            RootPath = new[] { "system" },
            Desc = "指令权限分级：\n· #模型列表/#工具集/#提示词/#帮助、#设定提示词/#删除提示词、#上下文清理（只清本会话）→ 所有会话可用；\n· #模型更换/#工具支持/#工具启用禁用 → 仅私聊或管理员；\n· #重载/#热重载 → 仅下方管理员；\n· 管理员可在私聊发「#指令 <会话ID> 指令」远程管理其它会话。",
            Fields =
            {
                new(new[] { "essentials_manager", "admin_chats" }, "管理员会话 ID",
                    "逗号分隔，留空=无管理员。例：qq_private_10001。这些会话可执行 #重载 等管理员指令。", FormFieldType.List),
                new(new[] { "essentials_manager", "enable_model_management" }, "模型管理指令",
                    "控制 #模型更换/#模型查询/#模型列表 是否可用。关闭后这些指令会回复「已停用」提示。", FormFieldType.Bool),
                new(new[] { "essentials_manager", "enable_prompt_management" }, "提示词指令",
                    "控制 #设定提示词/#删除提示词/#提示词 是否可用。", FormFieldType.Bool),
                new(new[] { "essentials_manager", "enable_tool_management" }, "工具管理指令",
                    "控制 #工具集/#工具支持/#工具启用/#工具禁用 是否可用。", FormFieldType.Bool),
            }
        });

        list.Add(new FormCategory
        {
            Title = "图片处理", Kind = FormCategoryKind.Image, FilePath = imagePath,
            Desc = "群里的图片保存在本地，同一张图只存一份，重复表情不会重复占用空间。",
            Fields =
            {
                new(new[] { "storage", "max_gb" }, "图片库总配额（GB）",
                    "图片总共最多占用多少硬盘空间，0=不限制。满了自动删除「最久没用、且聊天记录里没再用」的图。", FormFieldType.Int),
                new(new[] { "concurrency", "max_image_mb" }, "单张图片大小上限（MB）",
                    "单张图超过多大就不接收（防内存不足）。群里的原图/长图较大可调大。", FormFieldType.Int),
                new(new[] { "concurrency", "max_concurrent_downloads" }, "同时下载数量上限",
                    "同时下载图片的数量上限。", FormFieldType.Int),
                new(new[] { "concurrency", "download_timeout" }, "下载超时（秒）",
                    "下载一张图最多等多少秒。", FormFieldType.Int),
            }
        });

        // 端口配置分类（按实际安装的端口动态生成）
        foreach (var entry in host.Registry.All())
        {
            var kindName = entry.Kind switch
            {
                PortKind.Client => "客户端",
                PortKind.Model => "服务端",
                _ => "工具",
            };
            var cat = new FormCategory
            {
                Title = $"端口 · {entry.Id}（{kindName}）",
                Desc = $"端口 {entry.Id} 的配置（保存后自动重新加载端口生效）。字段说明由端口包内自带的 schema 文件提供，主程序不做任何端口绑定。",
                FilePath = entry.ConfigFile,
                Kind = FormCategoryKind.Port,
                Schema = entry.ConfigSchema,
                Entry = entry,
            };
            Flatten(entry.Config, "", cat.Fields, cat.Schema);
            list.Add(cat);
        }

        list.Add(new FormCategory
        {
            Title = "高级 · 原始 JSON",
            Desc = "直接编辑配置文件的原始 JSON（适合高级用户；保存前校验格式）。",
            FilePath = "",
            Kind = FormCategoryKind.Json,
        });

        return list;
    }

    // ---------------- JSON 平铺与说明解析 ----------------

    /// <summary>把端口配置的 JSON 平铺成表单字段（兼容未来任意端口；说明来自端口 schema）。</summary>
    private static void Flatten(JsonObject obj, string prefix, List<FormFieldDef> fields,
        Dictionary<string, PortFieldInfo>? schema)
    {
        foreach (var (key, value) in obj)
        {
            var dotted = prefix.Length == 0 ? key : prefix + "." + key;
            var path = dotted.Split('.');
            var (label, desc) = ResolveFieldInfo(dotted, schema);
            switch (value)
            {
                case JsonObject child:
                    Flatten(child, dotted, fields, schema);
                    break;
                case JsonArray:
                    fields.Add(new FormFieldDef(path, label, desc, FormFieldType.List));
                    break;
                case JsonValue val:
                    if (val.TryGetValue<bool>(out _))
                        fields.Add(new FormFieldDef(path, label, desc, FormFieldType.Bool));
                    else if (val.TryGetValue<int>(out _) || val.TryGetValue<double>(out _))
                        fields.Add(new FormFieldDef(path, label, desc, FormFieldType.Double));
                    else
                        fields.Add(new FormFieldDef(path, label, desc,
                            (val.GetValue<string>()?.Length ?? 0) > 80 ? FormFieldType.MultilineText : FormFieldType.Text));
                    break;
            }
        }
    }

    /// <summary>端口字段说明解析顺序：① 端口 schema（随包分发）② 宿主通用约定字段 ③ 兜底文案。</summary>
    private static (string label, string desc) ResolveFieldInfo(string dotted, Dictionary<string, PortFieldInfo>? schema)
    {
        if (schema != null && schema.TryGetValue(dotted, out var info))
            return (info.Label, info.Desc.Length > 0 ? info.Desc : FallbackDesc(dotted));
        // 宿主自有约定字段（工具双重权限模型的一部分，所有工具端口通用）
        if (dotted == "enabled")
            return ("全局启用", "开启后所有会话都能用；关闭后只有「会话列表」里的会话能用。");
        if (dotted == "chats")
            return ("会话列表", "工具只对这里的会话开放（逗号分隔）。例：qq_private_10001, qq_group_20002");
        return (dotted.Split('.').Last(), FallbackDesc(dotted));
    }

    private static string FallbackDesc(string dotted)
        => "端口自定义配置项：当前端口包未附带此字段的说明文件（.schema.json）。功能不受影响；获取说明请使用包含 .schema.json 的最新端口包，或查阅《端口开发指南.md》。";

    /// <summary>敏感字段（api_key/token/password/secret）掩码显示。</summary>
    public static bool IsSensitive(FormFieldDef def)
    {
        var k = (def.Path.Length > 0 ? def.Path[^1] : "").ToLowerInvariant();
        return k is "api_key" or "apikey" or "api_keys" or "token" or "access_token" or "password" or "secret";
    }

    // ---------------- 值读取 / 写回 / 输入解析 ----------------

    public static JsonObject? LoadFileRoot(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>工具端口配置是否处于「无任何会话可用」状态（enabled=false 且 chats 空），保存前需二次确认。</summary>
    public static bool IsToolDisabledForAll(FormCategory cat, JsonObject root)
        => cat.Kind == FormCategoryKind.Port
           && cat.Entry?.Kind == PortKind.Tool
           && root["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var e) && !e
           && (root["chats"] is not JsonArray arr || arr.Count == 0);

    /// <summary>任意工具配置 JSON 是否处于「无任何会话可用」状态（供 JSON 编辑器保存前校验）。</summary>
    public static bool IsToolDisabledForAll(JsonObject root)
        => root["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var e) && !e
           && (root["chats"] is not JsonArray arr || arr.Count == 0);

    /// <summary>系统配置中管理员列表是否从非空变为空（供 JSON 编辑器保存前校验）。</summary>
    public static bool AdminCleared(JsonObject oldRoot, JsonObject newRoot)
        => oldRoot["essentials_manager"]?["admin_chats"] is JsonArray { Count: > 0 }
           && (newRoot["essentials_manager"]?["admin_chats"] is not JsonArray arr2 || arr2.Count == 0);

    public static JsonNode? GetValue(JsonObject root, string[] rootPath, string[] path)    {
        JsonNode? cur = root;
        foreach (var p in rootPath)
        {
            if (cur is not JsonObject o) return null;
            cur = o[p];
        }
        foreach (var p in path)
        {
            if (cur is not JsonObject o) return null;
            cur = o[p];
        }
        return cur;
    }

    public static void SetValue(JsonObject root, string[] rootPath, string[] path, JsonNode? value)
    {
        JsonObject cur = root;
        foreach (var p in rootPath)
        {
            if (cur[p] is not JsonObject o)
            {
                o = new JsonObject();
                cur[p] = o;
            }
            cur = o;
        }
        for (int i = 0; i < path.Length - 1; i++)
        {
            if (cur[path[i]] is not JsonObject o)
            {
                o = new JsonObject();
                cur[path[i]] = o;
            }
            cur = o;
        }
        cur[path[^1]] = value;
    }

    /// <summary>平台无关的输入解析：把控件值（文本/布尔）解析为对应类型的 JSON 值；非法返回 null。</summary>
    public static JsonNode? ParseInput(FormFieldDef def, string text, bool isChecked)
    {
        switch (def.Type)
        {
            case FormFieldType.Bool:
                return JsonValue.Create(isChecked);
            case FormFieldType.Int:
                return int.TryParse(text.Trim(), out var i) ? JsonValue.Create(i) : null;
            case FormFieldType.Double:
                return double.TryParse(text.Trim(), out var d) ? JsonValue.Create(d) : null;
            case FormFieldType.MultilineLines:
                var lines = text.Split('\n')
                    .Select(l => l.TrimEnd('\r').Trim())
                    .Where(l => l.Length > 0)
                    .ToList();
                return new JsonArray(lines.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray());
            case FormFieldType.List:
                var items = text.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(s => s.Length > 0)
                    .ToList();
                return new JsonArray(items.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
            default:
                return JsonValue.Create(text);
        }
    }

    /// <summary>值 → 表单显示文本（文本类字段）。</summary>
    public static string ToDisplayText(JsonNode? value)
    {
        if (value == null) return "";
        if (value is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            return v.ToJsonString();
        }
        return value.ToJsonString();
    }

    /// <summary>列表字段 → 逗号拼接文本。</summary>
    public static string ToListText(JsonNode? value)
    {
        if (value is JsonArray arr)
            return string.Join(", ", arr.Select(x =>
                x is JsonValue v && v.TryGetValue<string>(out var s) ? s : x?.ToJsonString() ?? ""));
        return string.Join(", ", ToDisplayText(value).Split('\n',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>多行字段 → 换行拼接文本（数组逐行；字符串原样）。</summary>
    public static string ToLinesText(JsonNode? value)
    {
        if (value is JsonArray arr)
            return string.Join("\n", arr.Select(x =>
                x is JsonValue v && v.TryGetValue<string>(out var s) ? s : x?.ToJsonString() ?? ""));
        return ToDisplayText(value);
    }
}
