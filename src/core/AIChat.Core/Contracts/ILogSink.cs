namespace AIChat.Core.Contracts;

/// <summary>轻量日志接口：宿主把日志路由到界面与文件。</summary>
public interface ILogSink
{
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}
