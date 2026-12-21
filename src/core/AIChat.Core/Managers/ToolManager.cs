using System.Text.Json;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;
using AIChat.Core.Plugins;
using AIChat.Core.Util;

namespace AIChat.Core.Managers;

/// <summary>工具管理器：会话可见性过滤（工具配置双重权限）、定义生成、超时/重试执行。</summary>
public sealed class ToolManager
{
    private readonly PluginRegistry _registry;
    private readonly ILogSink _log;

    public ToolManager(PluginRegistry registry, ILogSink log)
    {
        _registry = registry;
        _log = log;
    }

    public void ApplyConfig(AIChat.Core.Config.HostSettings s)
    {
        // 工具超时以各工具 Definition.TimeoutSeconds 为准（本管理器无独立默认超时字段）
    }

    public IReadOnlyList<string> AllToolNames() => _registry.Tools.Select(t => t.Id).ToList();

    /// <summary>
    /// 工具对某会话是否可用（双重权限模型，与原始设计一致）：
    ///  - 工具配置文件 enabled=true  → 所有会话启用；
    ///  - 工具配置文件 enabled=false → 仅配置文件中 chats 会话列表内的会话启用；
    ///  - 配置文件无 enabled 字段    → 按工具定义的默认 Enabled（true=全启用，false=全禁用）。
    /// 会话级白名单（#工具启用）由外层优先处理，可覆盖全局禁用。
    /// </summary>
    private static bool ToolEnabledForChat(PortEntry entry, string chatId)
    {
        var cfg = entry.Config;
        if (cfg["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var global))
        {
            if (global) return true;
            var chats = (cfg["chats"] as JsonArray)?
                .Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToHashSet()
                ?? new HashSet<string>();
            return chats.Contains(chatId);
        }
        return entry.AsTool!.Definition.Enabled;
    }

    /// <summary>返回该会话可见的工具定义（按工具配置双重权限过滤，配置为唯一依据）。</summary>
    public List<PortEntry> ToolsForChat(string chatId)
        => _registry.Tools.Where(t => ToolEnabledForChat(t, chatId)).ToList();

    /// <summary>
    /// 按会话启用/禁用工具：直接修改该工具配置文件（enabled=false + chats 会话列表）。
    /// 这就是"工具配置文件存在的原因"——每个会话能使用哪些工具，由工具配置持久化决定，
    /// 不存在跳过配置的会话级覆盖。仅私聊/管理员可调用（权限校验在 EssentialsManager 层）。
    /// </summary>
    public string SetToolChatEnabled(string toolName, string chatId, bool enable)
    {
        var entry = Find(toolName);
        if (entry == null) return $"工具不存在: {toolName}";
        var cfg = entry.Config;
        bool globally = cfg["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var g) && g;
        bool defaultEnabled = cfg["enabled"] == null && entry.AsTool!.Definition.Enabled;
        var chats = ((cfg["chats"] as JsonArray) ?? new JsonArray())
            .Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList();

        if (enable)
        {
            if (globally || defaultEnabled)
                return $"工具 {toolName} 已对所有会话启用（无需按会话开启）";
            if (!chats.Contains(chatId)) chats.Add(chatId);
            cfg["enabled"] = false;
            cfg["chats"] = new JsonArray(chats.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
            if (!string.IsNullOrEmpty(entry.ConfigFile)) JsonFile.SaveObject(entry.ConfigFile, cfg);
            return $"已将会话 {chatId} 加入工具 {toolName} 的会话列表（已持久化到工具配置）";
        }
        else
        {
            if (globally || defaultEnabled)
                return $"工具 {toolName} 为全局启用，无法按单个会话禁用；如需限制，请在「设置 → 端口 · {entry.Id}」把 enabled 改为 false 并配置会话列表";
            chats.RemoveAll(c => c == chatId);
            cfg["chats"] = new JsonArray(chats.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
            if (!string.IsNullOrEmpty(entry.ConfigFile)) JsonFile.SaveObject(entry.ConfigFile, cfg);
            return $"已将会话 {chatId} 从工具 {toolName} 的会话列表移除";
        }
    }

    public PortEntry? Find(string toolName) => _registry.Tools.FirstOrDefault(t => t.Id == toolName);

    /// <summary>把消息通知给该会话已启用、且实现了 IMessageObserver 的工具（RAG 增量索引等）。</summary>
    public async Task NotifyMessageAsync(MessageData message)
    {
        foreach (var entry in ToolsForChat(message.ChatId))
        {
            if (entry.Instance is not IMessageObserver observer) continue;
            try
            {
                await observer.OnMessageAsync(message, _log);
            }
            catch (Exception ex)
            {
                _log.Error($"消息观察者 {entry.Id} 处理失败: {ex.Message}");
            }
        }
    }

    /// <summary>生成 OpenAI 兼容的 tools 数组。
    /// chatMode 用于按会话模式过滤：image_read 等识图专属工具仅 MLLM 会话可见（LLM 会话看不了图）。</summary>
    public JsonArray BuildDefinitions(string chatId, string chatMode = "LLM")
    {
        var arr = new JsonArray();
        foreach (var entry in ToolsForChat(chatId))
        {
            if (entry.Id == "image_read" && chatMode != "MLLM") continue;   // 识图工具仅识图会话可用
            var def = entry.AsTool!.Definition;
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = def.Name,
                    ["description"] = def.Description,
                    ["parameters"] = def.Parameters.DeepClone(),
                },
            });
        }
        return arr;
    }

    /// <summary>执行工具（超时 + 重试），返回结构化结果。</summary>
    public async Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var entry = Find(request.Name);
        if (entry == null)
            return new ToolCallResult { ToolCallId = request.ToolCallId, Name = request.Name, Content = $"工具不存在: {request.Name}", Success = false };

        // 工具配置为唯一权限依据（enabled/chats），不存在会话级强制覆盖
        if (!ToolEnabledForChat(entry, request.ChatId))
        {
            return new ToolCallResult { ToolCallId = request.ToolCallId, Name = request.Name, Content = $"工具已禁用: {request.Name}", Success = false };
        }

        var def = entry.AsTool!.Definition;
        double timeout = def.TimeoutSeconds;
        if (entry.Config["timeout"] is JsonValue tv && tv.TryGetValue<double>(out var t)) timeout = t;

        int maxRetries = def.MaxRetries;
        if (entry.Config["max_retries"] is JsonValue rv && rv.TryGetValue<int>(out var r)) maxRetries = r;

        var attempt = 0;
        while (true)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
            try
            {
                var result = await entry.AsTool.ExecuteAsync(request with { HostLog = _log });
                return result;
            }
            catch (OperationCanceledException)
            {
                attempt++;
                _log.Warn($"工具执行超时: {request.Name} (第{attempt}次, {timeout}s)");
                if (attempt > maxRetries)
                    return new ToolCallResult
                    {
                        ToolCallId = request.ToolCallId, Name = request.Name,
                        Content = $"工具执行超时 (超时{timeout}s，已重试{maxRetries}次)", Success = false,
                    };
            }
            catch (Exception ex)
            {
                attempt++;
                _log.Error($"工具执行失败 {request.Name} (第{attempt}次): {ex.Message}");
                if (attempt > maxRetries)
                    return new ToolCallResult
                    {
                        ToolCallId = request.ToolCallId, Name = request.Name,
                        Content = $"工具执行失败: {ex.Message}", Success = false,
                    };
            }
        }
    }
}
