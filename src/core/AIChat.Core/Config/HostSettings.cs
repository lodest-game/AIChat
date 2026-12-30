using System.Text.Json.Nodes;

namespace AIChat.Core.Config;

/// <summary>
/// 宿主运行配置的类型化快照：system.json 解析一次、单一来源，
/// 各管理器只消费强类型值，不再各自解析 + 各自维护默认值。
/// 文件默认值仍由 ConfigManager.BuildDefaults 负责（用于首次生成配置文件）。
/// v2 起：模型清单由服务端端口声明（四类清单 + 供应商前缀），
/// system.json 不再维护 chat_mode 手写名单；default_model 为「供应商-模型名」全名。
/// </summary>
public sealed class HostSettings
{
    // ---- agent ----
    public bool ProgressVisible { get; init; }
    public bool Debug { get; init; }
    public int MaxToolRounds { get; init; } = 30;

    // ---- 任务型 Agent（4x 编排层）----
    /// <summary>后台子代理的工具轮数上限（默认 10；检索类可再调大）。</summary>
    public int TaskAgentMaxToolRounds { get; init; } = 10;

    // ---- 模型请求 ----
    public int MaxTokens { get; init; }
    public double Temperature { get; init; }
    public bool Stream { get; init; }

    // ---- 上下文 ----
    public string DefaultModel { get; init; } = "local_model";
    public bool DefaultToolsCall { get; init; } = true;
    public string CorePrompt { get; init; } = "";
    public int MaxUserMessagesPerChat { get; init; } = 200;
    public int MaxContextTokens { get; init; } = 128000;
    public int CacheInactiveUnloadSeconds { get; init; } = 1800;
    public int ContextFlushSeconds { get; init; } = 300;
    public bool ConcurrentSameChat { get; init; }

    // ---- 会话 ----
    public int SessionTimeoutMinutes { get; init; } = 5;
    public int MaxSessions { get; init; } = 100;

    // ---- 端口 ----
    public int ReconnectInterval { get; init; } = 10;
    public int MaxReconnectAttempts { get; init; } = 3;

    // ---- 权限 ----
    public HashSet<string> AdminChats { get; init; } = new();
    public bool EnableModelManagement { get; init; } = true;
    public bool EnablePromptManagement { get; init; } = true;
    public bool EnableToolManagement { get; init; } = true;

    /// <summary>从 system.json 解析（缺失键使用与 BuildDefaults 一致的默认值）。</summary>
    public static HostSettings FromJson(JsonObject system)
    {
        var agent = system["agent"] as JsonObject ?? new JsonObject();
        var cm = system["context_manager"] as JsonObject ?? new JsonObject();
        var model = cm["model"] as JsonObject ?? new JsonObject();
        var sm = system["session_manager"] as JsonObject ?? new JsonObject();
        var pm = system["port_manager"] as JsonObject ?? new JsonObject();
        var em = system["essentials_manager"] as JsonObject ?? new JsonObject();

        return new HostSettings
        {
            ProgressVisible = agent["progress_visible"]?.GetValue<bool>() ?? false,
            Debug = system["debug"]?.GetValue<bool>() ?? false,
            MaxToolRounds = agent["max_tool_rounds"]?.GetValue<int>() ?? 30,
            TaskAgentMaxToolRounds = (system["task_agent"] as JsonObject)?["max_tool_rounds"]?.GetValue<int>() ?? 10,

            MaxTokens = model["max_tokens"]?.GetValue<int>() ?? 64000,
            Temperature = model["temperature"]?.GetValue<double>() ?? 0.7,
            Stream = model["stream"]?.GetValue<bool>() ?? false,

            DefaultModel = string.IsNullOrWhiteSpace(cm["default_model"]?.GetValue<string>())
                ? "local_model" : cm["default_model"]!.GetValue<string>(),
            DefaultToolsCall = cm["default_tools_call"]?.GetValue<bool>() ?? true,
            CorePrompt = string.Join("\n", (cm["core_prompt"] as JsonArray)?
                .Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0)
                ?? Enumerable.Empty<string>()),
            MaxUserMessagesPerChat = cm["max_user_messages_per_chat"]?.GetValue<int>() ?? 200,
            MaxContextTokens = cm["max_context_tokens"]?.GetValue<int>() ?? 128000,
            CacheInactiveUnloadSeconds = cm["cache_inactive_unload_seconds"]?.GetValue<int>() ?? 1800,
            ContextFlushSeconds = cm["context_flush_seconds"]?.GetValue<int>() ?? 300,
            ConcurrentSameChat = cm["concurrent"]?.GetValue<bool>() ?? false,

            SessionTimeoutMinutes = sm["session_timeout_minutes"]?.GetValue<int>() ?? 5,
            MaxSessions = sm["max_sessions"]?.GetValue<int>() ?? 100,

            ReconnectInterval = pm["reconnect_interval"]?.GetValue<int>() ?? 10,
            MaxReconnectAttempts = pm["max_reconnect_attempts"]?.GetValue<int>() ?? 3,

            AdminChats = (em["admin_chats"] as JsonArray)?
                .Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToHashSet()
                ?? new HashSet<string>(),
            EnableModelManagement = em["enable_model_management"]?.GetValue<bool>() ?? true,
            EnablePromptManagement = em["enable_prompt_management"]?.GetValue<bool>() ?? true,
            EnableToolManagement = em["enable_tool_management"]?.GetValue<bool>() ?? true,
        };
    }
}
