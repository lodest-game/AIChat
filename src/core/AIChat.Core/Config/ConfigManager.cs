using System.Text.Json.Nodes;
using AIChat.Core.Util;

namespace AIChat.Core.Config;

/// <summary>系统配置（system.json）：与 v2 结构一致，旧配置自动补齐新字段。</summary>
public sealed class ConfigManager
{
    public const string FileName = "system.json";

    private readonly string _configPath;

    public ConfigManager(string dataDir)
    {
        _configPath = Path.Combine(dataDir, "plugins", FileName);
    }

    public JsonObject Load()
    {
        var defaults = BuildDefaults();
        var loaded = JsonFile.LoadOrCreateObject(_configPath, () => defaults);
        var merged = JsonFile.DeepMerge(defaults, loaded);
        // 写回合并结果，保证磁盘配置与运行配置一致
        JsonFile.SaveObject(_configPath, merged);
        return merged;
    }

    public void Save(JsonObject config) => JsonFile.SaveObject(_configPath, config);

    /// <summary>回写 default_model（启动体检自动修正为全局模型时使用）。</summary>
    public void SetDefaultModel(string model)
    {
        var config = Load();
        var system = config["system"] as JsonObject ?? new JsonObject();
        config["system"] = system;
        var cm = system["context_manager"] as JsonObject ?? new JsonObject();
        system["context_manager"] = cm;
        cm["default_model"] = model;
        Save(config);
    }

    public static JsonObject BuildDefaults()
    {
        var corePrompt = new JsonArray(
            "你是一个即时聊天的参与者。在群聊中存在多个用户会同时发言。",
            "【自主决策指南】",
            "作为自主即时聊天参与者，请遵循以下决策原则：",
            "1. 工具调用判断：工具按需调用；如果工具描述中存在特殊调用指引，请遵循该指引执行",
            "2. 总结类请求：用户要求总结时，专注分析对话历史即可，无需外部工具",
            "3. 决策信心度：如果不确定是否需要工具，优先选择不调用（拟人化流程中要求的例行工具调用除外）",
            "4. 意图验证：如果用户意图模糊，可通过对话澄清，而非直接调用工具",
            "你所处的环境是即时聊天平台，请关注当前问题，历史问题作为聊天背景，面对即时聊天，存在大量无效噪音，请过滤无效信息后回答。",
            "接受的信息格式中，'发言人'表示发言人昵称。'发言内容'表示具体的用户讨论信息。",
            "消息格式中'发言人：昵称(账号ID)'：昵称用于称呼、可能随时变化；括号内的账号ID是该成员唯一不变的定位标识。称呼成员一律用昵称，定位或记录成员一律用账号ID。",
            "请以自然、流畅的方式参与对话，直接回应当前用户的问题或评论。",
            "不需要复述完整的用户发言内容，只需针对性地回复。",
            "对于群聊中的多人讨论，可以自然地引用或回应特定用户。",
            "对于相关工具定义不存在的功能请求，请告知用户无法做到，而不是使用虚拟的回应。",
            "保持对话连贯，避免机械化地重复格式信息。");

        var model = new JsonObject
        {
            ["max_tokens"] = 64000,
            ["temperature"] = 0.7,
            ["stream"] = false,
        };

        var contextManager = new JsonObject
        {
            ["default_model"] = "local_model",
            ["default_tools_call"] = true,
            ["model"] = model,
            ["core_prompt"] = corePrompt,
            // 上下文预算（针对 deepseek-flash 100 万原生上下文重设：
            // 128K 仅为能力的 1/8，兼顾每轮请求的 token 成本与延迟；
            // 消息条数是结构上限，防止碎消息数量爆炸）
            ["max_user_messages_per_chat"] = 200,
            ["max_context_tokens"] = 128000,
            ["cache_inactive_unload_seconds"] = 1800,
            ["context_flush_seconds"] = 300,
            // 同会话并行：false=同一会话严格串行（保序，默认）；
            // true=同一会话多条 AI 请求并行（各自基于快照；修改上下文的指令会先排水在途请求）
            ["concurrent"] = false,
        };

        var portManager = new JsonObject
        {
            ["reconnect_interval"] = 10,
            ["max_reconnect_attempts"] = 3,
        };
        var agent = new JsonObject
        {
            // 工具调用过程可见：多轮工具调用时把每轮 AI 决策/工具调用/结果实时发送到对话
            ["progress_visible"] = false,
            // 单条消息允许的最大工具调用轮次（达到后做一次禁止工具的最终总结，防止无限循环烧 token）
            ["max_tool_rounds"] = 30,
        };
        var essentialsManager = new JsonObject
        {
            ["enable_model_management"] = true,
            ["enable_prompt_management"] = true,
            ["enable_tool_management"] = true,
            // 管理员会话 ID：留空 = 无管理员（示例见设置页说明）
            ["admin_chats"] = new JsonArray(),
        };
        var sessionManager = new JsonObject
        {
            ["session_timeout_minutes"] = 5,
            ["max_sessions"] = 100,
        };

        return new JsonObject
        {
            ["system"] = new JsonObject
            {
                // 调试日志：开启后输出详细调试信息（WebSocket 原始帧、API 调用细节等）
                ["debug"] = false,
                ["agent"] = agent,
                ["context_manager"] = contextManager,
                ["port_manager"] = portManager,
                ["essentials_manager"] = essentialsManager,
                ["session_manager"] = sessionManager,
            }
        };
    }
}
