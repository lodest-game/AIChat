using System.IO;
using System.Windows;
using AIChat.App.Runtime;

namespace AIChat.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        RegisterCrashHandlers();

        try
        {
            // 宿主以 exe 所在目录为根（端口目录 ports/、数据目录 data/ 均在其下）
            global::AIChat.App.MainWindow.SetRuntime(new AppRuntime(AppContext.BaseDirectory));

            // 无界面自检模式：AIChat.exe --selftest
            if (e.Args.Contains("--selftest"))
            {
                var code = SelfTest.Run(AppContext.BaseDirectory);
                Shutdown(code);
                return;
            }

            // 无人值守服务器部署：AIChat.exe --autostart 自动运行宿主（默认手动启动）
            if (e.Args.Contains("--autostart"))
            {
                _ = global::AIChat.App.MainWindow.Runtime.StartAsync();
            }

            base.OnStartup(e);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
            try
            {
                MessageBox.Show(
                    "程序启动失败。\n\n" + ex.Message + "\n\n详细信息已写入 crash.log（exe 同目录）。",
                    "AI Chat 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { }
            Shutdown(1);
        }
    }

    private void RegisterCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            try
            {
                MessageBox.Show(
                    "程序发生未处理异常，已写入 crash.log：\n\n" + args.Exception.Message,
                    "AI Chat 错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { }
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) WriteCrashLog(ex);
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.SetObserved();
        };
    }

    private static void WriteCrashLog(Exception ex)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "crash.log");
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }
}
