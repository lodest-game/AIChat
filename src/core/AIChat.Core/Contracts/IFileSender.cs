namespace AIChat.Core.Contracts;

/// <summary>
/// 可选扩展：客户端端口支持把本地文件发送到聊天
/// （如 NapCat 经 OneBot 的 upload_private_file / upload_group_file 上传）。
/// 工具通过 IHostServices.SendFileToChatAsync 触发，由宿主路由到实现了本接口的客户端。
/// </summary>
public interface IFileSender
{
    /// <summary>发送本地文件到指定聊天，返回用户可读的结果描述。</summary>
    Task<string> SendFileAsync(string chatId, string filePath, string fileName);
}
