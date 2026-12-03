namespace AIChat.Core.Contracts;

/// <summary>
/// 可选扩展：工具端口可订阅消息流。
/// 宿主在该会话启用了该工具的前提下，把用户/AI 消息转发给实现本接口的工具
/// （用于 RAG 语义索引等需要随消息增量更新的场景）。
/// </summary>
public interface IMessageObserver
{
    /// <summary>收到一条消息（宿主已写入上下文/长期记忆之后调用）。</summary>
    Task OnMessageAsync(MessageData message, ILogSink log);
}
