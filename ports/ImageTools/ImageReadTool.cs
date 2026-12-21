using System.Text.Json;
using System.Text.Json.Nodes;
using AIChat.Core.Contracts;

namespace AIChat.Ports.ImageTools;

/// <summary>
/// 历史图片读取工具（仅识图模型可用）：
/// 会话历史中的图片只保留寻址编号（[图片 image:md5]），模型在用户提到历史图片时
/// 调用本工具读取具体内容。宿主负责安全校验：仅允许读取本会话历史中引用过的图片编号。
/// </summary>
public sealed class ImageReadTool : ITool, IConfigDefaults
{
    public JsonObject ConfigDefaults => new()
    {
        ["enabled"] = true,
        ["chats"] = new JsonArray(),
    };

    public string Name => "image_read";
    public ToolDefinition Definition => new()
    {
        Name = Name,
        Description = "【仅识图模型可用】读取当前会话历史中某张图片的具体内容。当用户提到之前发过的图片（历史消息中形如 [图片 image:xxx] 的引用）并要求查看、评价、描述它时，必须先调用本工具读取图片，再基于读取结果回答；禁止凭空描述未读取的图片。参数 image_id 为图片寻址编号（例如历史消息里的 image:abc123 或直接 abc123）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["image_id"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "图片寻址编号，取自历史消息中的 [图片 image:xxx]（填 image:xxx 或 xxx 均可）",
                },
            },
            ["required"] = new JsonArray("image_id"),
        },
        MaxRetries = 0,
    };

    public Task<ToolCallResult> ExecuteAsync(ToolCallRequest request)
    {
        var id = request.Arguments.TryGetValue("image_id", out var v) ? v.GetString()?.Trim() ?? "" : "";
        if (string.IsNullOrEmpty(id))
            return Task.FromResult(Fail(request, "请提供图片寻址编号 image_id（见历史消息中的 [图片 image:xxx]）"));

        var b64 = request.Host?.ReadImageBase64(request.ChatId, id);
        if (b64 == null)
            return Task.FromResult(Fail(request,
                $"无法读取图片 {id}：该编号不存在，或不在本会话的历史消息中（历史图片引用形如 [图片 image:xxx]）。"));

        return Task.FromResult(new ToolCallResult
        {
            ToolCallId = request.ToolCallId,
            Name = Name,
            Content = $"已读取图片 {id} 的内容（图片附在下方，请据此回答用户）",
            Success = true,
            ImageUrl = b64,
        });
    }

    private static ToolCallResult Fail(ToolCallRequest request, string message) => new()
    {
        ToolCallId = request.ToolCallId,
        Name = "image_read",
        Content = message,
        Success = false,
    };
}
