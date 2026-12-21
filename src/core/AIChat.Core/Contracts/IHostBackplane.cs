namespace AIChat.Core.Contracts;

/// <summary>
/// 宿主能力面（供管理器注入）：统一替代散装回调，
/// 让 EssentialsManager 等模块只依赖接口而非具体宿主实现。
/// </summary>
public interface IHostBackplane
{
    /// <summary>宿主日志。</summary>
    ILogSink Log { get; }

    /// <summary>重载全部端口（#重载 指令入口）。</summary>
    Task<string> ReloadPortsAsync();
}
