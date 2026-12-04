namespace AIChat.Core.Contracts;

/// <summary>
/// 宿主提供给工具端口的服务：专属提示词管理、长期记忆。
/// 工具在 ToolCallRequest.Host 中拿到本接口。
/// </summary>
public interface IHostServices
{
    string GetCustomPrompt(string chatId);
    string SetCustomPrompt(string chatId, string content);
    string DeleteCustomPrompt(string chatId);

    /// <summary>把消息写入长期记忆（宿主维护，供 memory_search 检索）。</summary>
    void RememberMessage(string chatId, string role, string text);

    /// <summary>检索长期记忆，返回格式化文本。</summary>
    string SearchMemory(string chatId, string query, int maxResults);

    /// <summary>长期记忆统计信息。</summary>
    string MemoryStats(string chatId);

    /// <summary>把本地文件发送到聊天（宿主路由到支持文件发送的客户端端口，如 NapCat）。</summary>
    Task<string> SendFileToChatAsync(string chatId, string filePath, string fileName);

    /// <summary>读取会话历史中引用过的图片（image_read 工具用）。
    /// 安全边界：仅当 imageId 出现在该会话历史里才返回 data URI，否则返回 null（防任意图片库探测）。</summary>
    string? ReadImageBase64(string chatId, string imageId);
}
