using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AIChat.Linux;

/// <summary>Linux 图形版入口（Avalonia）。</summary>
public partial class App : Application
{
    public static AgentHostHost Host { get; } = new();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
            // 默认手动启动（与 Windows 版一致，总览页点「启动系统」）；
            // 仅无人值守的服务器部署使用 --autostart 参数自动运行宿主。
            if (Environment.GetCommandLineArgs()
                .Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
            {
                _ = StartHostAndRefreshAsync();
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>--autostart 自动启动：启动完成后回到 UI 线程刷新状态（避免总览页停留在"已停止"）。</summary>
    private async Task StartHostAndRefreshAsync()
    {
        try { await Host.Host.StartAsync(); }
        finally
        {
            try
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                        && desktop.MainWindow is MainWindow w)
                        w.RefreshStatus();
                });
            }
            catch { /* 窗口已关闭等场景忽略 */ }
        }
    }
}

/// <summary>宿主包装：进程启动即准备宿主（目录/配置/端口扫描），窗口关闭时停止。</summary>
public sealed class AgentHostHost : IDisposable
{
    public AIChat.Core.AgentHost Host { get; }

    public AgentHostHost()
    {
        var baseDir = System.Environment.GetEnvironmentVariable("AICHAT_HOME") is { Length: > 0 } env
            ? env
            : System.AppContext.BaseDirectory;
        Host = new AIChat.Core.AgentHost(baseDir);
        Host.EnsureDirectories();
        Host.EnsureConfigFiles();
        Host.Registry.Rescan(Host.PortsDir, Host.Log);
    }

    public void Dispose() => Host.Dispose();
}
