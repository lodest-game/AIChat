using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIChat.Core.Contracts;

/// <summary>工具的 OpenAI 风格定义。</summary>
public sealed record ToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required JsonObject Parameters { get; init; }
    /// <summary>全局启用开关（用户可在会话内用指令覆盖）。</summary>
    public bool Enabled { get; init; } = true;
    public double TimeoutSeconds { get; init; } = 30;
    public int MaxRetries { get; init; } = 1;
}

/// <summary>一次工具调用请求（宿主把 chat_id/session_id 一并注入）。</summary>
public sealed record ToolCallRequest
{
    public required string ToolCallId { get; init; }
    public required string Name { get; init; }
    public required Dictionary<string, JsonElement> Arguments { get; init; }
    public required string ChatId { get; init; }
    public required string SessionId { get; init; }
    /// <summary>宿主服务：提示词管理、长期记忆检索等。</summary>
    public IHostServices? Host { get; init; }
    /// <summary>宿主日志（供工具记录详细信息，配合系统调试开关）。</summary>
    public ILogSink? HostLog { get; init; }
}

/// <summary>工具执行结果。</summary>
public sealed record ToolCallResult
{
    public required string ToolCallId { get; init; }
    public required string Name { get; init; }
    /// <summary>返回给模型的内容（字符串）。</summary>
    public required string Content { get; init; }
    public bool Success { get; init; } = true;
    /// <summary>随结果附带的图片（data URI；如 image_read 读取的历史图片）。宿主会把它注入下一轮对话。</summary>
    public string? ImageUrl { get; init; }
}

/// <summary>
/// 工具端口契约。一个端口程序集可包含多个 ITool 实现。
/// 放在 ports/tools/ 目录由宿主自动发现。
/// </summary>
public interface ITool
{
    string Name { get; }
    ToolDefinition Definition { get; }
    Task<ToolCallResult> ExecuteAsync(ToolCallRequest request);
}
