using System.Text.Json.Nodes;

namespace AIChat.Core.Contracts;

/// <summary>客户端端口上下文：由宿主在启动客户端时注入。</summary>
public sealed class ClientStartContext
{
    /// <summary>客户端配置（端口目录下与 dll 同名的 .json，首次运行自动生成模板）。</summary>
    public required JsonObject Config { get; init; }

    public required ILogSink Log { get; init; }

    /// <summary>收到消息后调用，把消息交给宿主管线。</summary>
    public required Func<MessageData, Task> MessageCallback { get; init; }

    /// <summary>宿主数据目录（可存放客户端自己的持久化数据）。</summary>
    public required string DataDir { get; init; }

    /// <summary>端口配置文件路径（与 dll 同名的 .json，端口可在此写入配置模板）。</summary>
    public required string ConfigPath { get; init; }

    public CancellationToken Token { get; init; }
}

/// <summary>
/// 客户端端口契约。端口补充包放在 ports/clients/ 目录，宿主自动发现并加载。
/// </summary>
public interface IClient
{
    /// <summary>唯一标识，如 "NapCat"。</summary>
    string Id { get; }

    /// <summary>该客户端处理的平台前缀（如 ["qq"]），用于回复路由。</summary>
    IReadOnlyList<string> PlatformPrefixes { get; }

    Task StartAsync(ClientStartContext context);

    /// <summary>发送回复：{ ChatId, Content(字符串或分段列表), Timestamp }。</summary>
    Task SendMessageAsync(ResponseData response);

    Task<bool> IsConnectedAsync();

    Task StopAsync();
}
