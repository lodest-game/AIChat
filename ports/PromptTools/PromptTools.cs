using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Ports.PromptTools;

/// <summary>提示词工具集：查看/设置当前会话的专属提示词。</summary>

public sealed class PromptViewTool : ITool
{
    public string Name => "prompt_view";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "查看当前对话的专属提示词",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
            },
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        if (request.Host == null)
            return Task.FromResult(Result(request, "宿主服务不可用", false));
        var prompt = request.Host.GetCustomPrompt(request.ChatId);
        return Task.FromResult(Result(request,
            string.IsNullOrWhiteSpace(prompt) ? "当前对话没有设置专属提示词，使用默认核心提示词" : $"当前对话的专属提示词：{prompt}"));
    }

    private ToolCallResult Result(ToolCallRequest r, string content, bool ok = true) =>
        new() { ToolCallId = r.ToolCallId, Name = Name, Content = content, Success = ok };
}

public sealed class PromptSetTool : ITool
{
    public string Name => "prompt_set";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "设置当前对话的专属提示词",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chat_id"] = new JsonObject { ["type"] = "string", ["description"] = "对话ID（系统自动注入）" },
                ["prompt_content"] = new JsonObject { ["type"] = "string", ["description"] = "要设置的提示词内容" },
            },
            ["required"] = new JsonArray("chat_id", "prompt_content"),
        },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        if (request.Host == null)
            return Task.FromResult(Result(request, "宿主服务不可用", false));
        var content = request.Arguments.TryGetValue("prompt_content", out var v) ? v.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(content))
            return Task.FromResult(Result(request, "提示词内容不能为空", false));
        return Task.FromResult(Result(request, request.Host.SetCustomPrompt(request.ChatId, content)));
    }

    private ToolCallResult Result(ToolCallRequest r, string content, bool ok = true) =>
        new() { ToolCallId = r.ToolCallId, Name = Name, Content = content, Success = ok };
}
