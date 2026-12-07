using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Core.Util;

/// <summary>
/// 服务端端口模型清单解析助手：把端口配置 models 节的四类清单
/// （global_mllm / global_llm / chat_mllm+chat_mllm_chats / chat_llm+chat_llm_chats）
/// 统一解析为 ModelDecl 声明列表。
/// 附带能力：
///  - 旧版兼容迁移：chat_* 若为 [{models,chats}] 数组对象，自动拆成「模型名清单 + 会话ID清单」；
///  - 旧 accepts_models 清单已废弃：调用方负责 cfg.Remove("accepts_models")。
/// </summary>
public static class ModelDeclParser
{
    /// <summary>解析 models 节 → (供应商显示名, 声明列表)。models 缺失时视为空清单（=无模型）。</summary>
    public static (string Supplier, IReadOnlyList<ModelDecl> Declared) Parse(JsonObject? models, string defaultSupplier)
    {
        models ??= new JsonObject();
        var supplier = (models["supplier"]?.GetValue<string>() ?? "").Trim();
        if (supplier.Length == 0) supplier = defaultSupplier;

        MigrateGroups(models, "chat_mllm");
        MigrateGroups(models, "chat_llm");

        var decl = new List<ModelDecl>();
        void AddNames(JsonNode? listNode, bool multimodal, bool global, IReadOnlyList<string> chats)
        {
            if (listNode is not JsonArray arr) return;
            foreach (var n in arr)
            {
                var name = n?.GetValue<string>() ?? "";
                if (name.Length == 0 || name == "*") continue;
                if (decl.Any(d => d.Name == name)) continue;
                decl.Add(new ModelDecl { Name = name, IsMultimodal = multimodal, Global = global, Chats = chats });
            }
        }
        AddNames(models["global_mllm"], multimodal: true, global: true, Array.Empty<string>());
        AddNames(models["global_llm"], multimodal: false, global: true, Array.Empty<string>());
        AddNames(models["chat_mllm"], multimodal: true, global: false, ReadList(models["chat_mllm_chats"]));
        AddNames(models["chat_llm"], multimodal: false, global: false, ReadList(models["chat_llm_chats"]));
        return (supplier, decl);
    }

    private static List<string> ReadList(JsonNode? n) => (n as JsonArray)?
        .Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList()
        ?? new List<string>();

    /// <summary>旧版 [{models,chats}] 数组对象 → 模型名清单 + 会话ID清单（就地改写并回写）。</summary>
    private static void MigrateGroups(JsonObject models, string key)
    {
        if (models[key] is not JsonArray arr) return;
        var names = new List<string>();
        var chats = new List<string>();
        bool legacy = false;
        foreach (var item in arr)
        {
            if (item is JsonObject go)
            {
                legacy = true;
                names.AddRange((go["models"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0) ?? Enumerable.Empty<string>());
                chats.AddRange((go["chats"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0) ?? Enumerable.Empty<string>());
            }
            else if (item is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0)
            {
                names.Add(s);
            }
        }
        if (legacy)
        {
            models[key] = new JsonArray(names.Distinct().Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
            models[key + "_chats"] = new JsonArray(chats.Distinct().Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
        }
    }
}
