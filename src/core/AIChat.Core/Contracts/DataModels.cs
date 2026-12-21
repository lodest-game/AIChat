using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AIChat.Core.Contracts;

/// <summary>多模态消息分段（OpenAI 风格）。</summary>
public sealed class ContentPart
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "text";

    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    [JsonPropertyName("image_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImageUrlRef? ImageUrl { get; set; }
}

public sealed class ImageUrlRef
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";
}

/// <summary>客户端传入的规范化消息。</summary>
public sealed class MessageData
{
    [JsonPropertyName("chat_id")]
    public string ChatId { get; set; } = "";

    /// <summary>文本字符串 或 ContentPart 列表。</summary>
    [JsonPropertyName("content")]
    public object? Content { get; set; }

    [JsonPropertyName("is_respond")]
    public bool IsRespond { get; set; }

    [JsonPropertyName("timestamp")]
    public double Timestamp { get; set; }

    [JsonPropertyName("role")]
    public string Role { get; set; } = "user";

    [JsonPropertyName("user_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UserId { get; set; }

    /// <summary>续答请求标记（主程式内部使用）：跳过前导录入（用户消息/长期记忆/指令），
    /// 直接进入核心循环，并用 ContinuationSnapshot 构建会话快照。</summary>
    [JsonIgnore]
    public bool IsContinuation { get; set; }

    /// <summary>续答快照：续答入口转交的临时会话数据（含工具调用/结果/思考块），仅内存传递。</summary>
    [JsonIgnore]
    public System.Text.Json.Nodes.JsonObject? ContinuationSnapshot { get; set; }
}

/// <summary>发送给客户端的回复。</summary>
public sealed class ResponseData
{
    [JsonPropertyName("chat_id")]
    public string ChatId { get; set; } = "";

    [JsonPropertyName("content")]
    public object Content { get; set; } = "";

    [JsonPropertyName("timestamp")]
    public double Timestamp { get; set; }
}

/// <summary>发给模型端口的请求。</summary>
public sealed class ModelRequestData
{
    [JsonPropertyName("chat_id")]
    public string ChatId { get; set; } = "";

    /// <summary>OpenAI 兼容请求体。</summary>
    [JsonPropertyName("session_data")]
    public System.Text.Json.Nodes.JsonObject SessionData { get; set; } = new();

    [JsonPropertyName("timestamp")]
    public double Timestamp { get; set; }
}

/// <summary>模型返回的工具调用。</summary>
public sealed class ToolCall
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "function";

    [JsonPropertyName("function")]
    public ToolCallFunction Function { get; set; } = new();
}

public sealed class ToolCallFunction
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("arguments")]
    public string Arguments { get; set; } = "{}";
}

/// <summary>模型端口的响应（OpenAI 兼容解析结果）。</summary>
public sealed class ModelResponseData
{
    /// <summary>文本内容（可能为空，当只有工具调用时）。</summary>
    public string? Content { get; set; }

    /// <summary>思考内容（thinking 模式）。DeepSeek 思考模式要求后续请求把历史 assistant 消息的
    /// reasoning_content 原样回传，否则报 400 "must be passed back to the API"。</summary>
    public string ReasoningContent { get; set; } = "";

    /// <summary>失败提示（非 null 时表示请求未成功，管线据此自愈而不是当作普通失败）。
    /// "reasoning_required"：思考模式会话携带了旧版无 reasoning_content 的历史消息。</summary>
    public string? FailureHint { get; set; }

    public List<ToolCall> ToolCalls { get; set; } = new();

    /// <summary>从 OpenAI 兼容响应 JSON 解析。</summary>
    public static ModelResponseData Parse(string json)
    {
        var result = new ModelResponseData();
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var message = choices[0].GetProperty("message");
            if (message.TryGetProperty("content", out var content))
            {
                if (content.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    result.Content = content.GetString();
                }
                else if (content.ValueKind != System.Text.Json.JsonValueKind.Null)
                {
                    result.Content = content.GetRawText();
                }
            }
            if (message.TryGetProperty("reasoning_content", out var reasoning)
                && reasoning.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                result.ReasoningContent = reasoning.GetString() ?? "";
            }
            if (message.TryGetProperty("tool_calls", out var toolCalls))
            {
                foreach (var tc in toolCalls.EnumerateArray())
                {
                    var call = new ToolCall();
                    if (tc.TryGetProperty("id", out var id)) call.Id = id.GetString() ?? "";
                    if (tc.TryGetProperty("type", out var type)) call.Type = type.GetString() ?? "function";
                    if (tc.TryGetProperty("function", out var fn))
                    {
                        if (fn.TryGetProperty("name", out var name)) call.Function.Name = name.GetString() ?? "";
                        if (fn.TryGetProperty("arguments", out var args))
                            call.Function.Arguments = args.ValueKind == System.Text.Json.JsonValueKind.String
                                ? args.GetString() ?? "{}"
                                : args.GetRawText();
                    }
                    result.ToolCalls.Add(call);
                }
                // 兜底：个别服务端返回的 tool_calls 不带 id（或为空），补齐序号 id，
                // 否则后续 tool 消息的 tool_call_id 无法匹配，模型 API 会报
                // "insufficient tool messages following tool_calls message"。
                for (int i = 0; i < result.ToolCalls.Count; i++)
                    if (string.IsNullOrEmpty(result.ToolCalls[i].Id))
                        result.ToolCalls[i].Id = $"call_{i}";
            }
        }
        else if (root.TryGetProperty("content", out var directContent)
                 && directContent.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            result.Content = directContent.GetString();
        }
        return result;
    }
}

/// <summary>
/// ChatEntry.Content 的自定义转换器：字符串还原为 string、数组还原为 List&lt;ContentPart&gt;、
/// 其它还原为 JsonNode——修复 object 类型反序列化成 JsonElement 后
/// 既不是 string 也不是 List&lt;ContentPart&gt;，导致历史图片消息/核心提示词同步失效的问题。
/// </summary>
public sealed class ContentObjectConverter : JsonConverter<object?>
{
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        return root.ValueKind switch
        {
            JsonValueKind.String => root.GetString(),
            JsonValueKind.Array => JsonSerializer.Deserialize<List<ContentPart>>(root.GetRawText(), options),
            _ => JsonNode.Parse(root.GetRawText()),
        };
    }

    public override void Write(Utf8JsonWriter writer, object? value, JsonSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNullValue();
            return;
        }
        JsonSerializer.Serialize(writer, value, value.GetType(), options);
    }
}

/// <summary>上下文历史中的一条消息。</summary>
public sealed class ChatEntry
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "user";

    [JsonPropertyName("content")]
    [JsonConverter(typeof(ContentObjectConverter))]
    public object? Content { get; set; }

    [JsonPropertyName("tool_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ToolCall>? ToolCalls { get; set; }

    /// <summary>思考内容（thinking 模式回传用，不发往用户界面）。</summary>
    [JsonPropertyName("reasoning_content")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningContent { get; set; }
}
