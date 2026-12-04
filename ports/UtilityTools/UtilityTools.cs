using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Ports.UtilityTools;

/// <summary>实用小工具集：当前时间。</summary>

public sealed class TimeTool : ITool
{
    public string Name => "time_now";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "获取当前日期与时间",
        Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
        => Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId,
            Name = Name,
            Content = $"当前时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}（{TimeZoneInfo.Local.StandardName}）",
        });
}
