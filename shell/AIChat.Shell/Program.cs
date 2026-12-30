using System.Reflection;
using AIChat.Core;
using AIChat.Core.Contracts;

namespace AIChat.Shell;

/// <summary>
/// AIChat Shell（无 GUI 控制台版）：
///  - 跨平台（Windows/Linux/macOS），配置完全通过配置文件（data/plugins/system.json、
///    各端口同名 json）修改，本程序不提供图形配置界面；
///  - 交互命令：start/stop/reload/status/chat/help/quit；直接输入文本即与模型对话；
///  - 支持单次调用：aichat chat "你好" 发一条消息后退出（便于脚本化）。
/// </summary>
internal static class Program
{
    private static AgentHost? _host;
    private static string _consoleChat = "shell_console";

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.InputEncoding = System.Text.Encoding.UTF8;

        var baseDir = ResolveBaseDir();
        _host = new AgentHost(baseDir);
        _host.Log.Line += line => Console.WriteLine($"[日志] {line}");
        _host.ResponseSent += r =>
        {
            // 控制台只回显「shell_console」本会话的回复；群聊等其它会话回复不打印
            if (r.ChatId != _consoleChat) return;
            Console.WriteLine($"\n[回复] {(r.Content as string) ?? r.Content?.ToString() ?? ""}\n");
        };

        _host.EnsureDirectories();
        _host.EnsureConfigFiles();
        _host.Registry.Rescan(_host.PortsDir, _host.Log);

        // 单次调用模式：aichat chat "文本"
        if (args.Length >= 2 && args[0].Equals("chat", StringComparison.OrdinalIgnoreCase))
        {
            var text = string.Join(" ", args.Skip(1));
            await StartIfNeededAsync();
            await _host.SubmitMessageAsync(new MessageData
            {
                ChatId = _consoleChat,
                Content = text,
                IsRespond = true,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            });
            await Task.Delay(1500);   // 等待异步管线完成
            _host.Dispose();
            return 0;
        }

        PrintBanner();
        while (true)
        {
            Console.Write("aichat> ");
            var line = Console.ReadLine();
            if (line == null) break;
            line = line.Trim();
            if (line.Length == 0) continue;

            if (line.Equals("quit", StringComparison.OrdinalIgnoreCase)
                || line.Equals("exit", StringComparison.OrdinalIgnoreCase)) break;

            try
            {
                if (!await HandleCommandAsync(line)) break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"命令执行失败: {ex.Message}");
            }
        }

        Console.WriteLine("正在停止系统…");
        await _host.StopAsync();
        _host.Dispose();
        return 0;
    }

    /// <summary>版本号运行时读当前程序集信息版本（由 csproj Version 属性统一驱动）。</summary>
    private static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            return v.Split('+')[0];
        }
    }
    private static void PrintBanner()
    {
        Console.WriteLine("==============================================================");
        Console.WriteLine($"  AIChat Shell {Version}  —  无 GUI 控制台版（跨平台）");
        Console.WriteLine("==============================================================");
        Console.WriteLine("  配置方式：直接编辑配置文件（无需图形界面）");
        Console.WriteLine($"   - 系统配置: {Path.Combine(_host!.DataDir, "plugins", "system.json")}");
        Console.WriteLine($"   - 端口目录: {_host.PortsDir}（各端口同名 .json 为端口配置）");
        Console.WriteLine("  命令：start 启动 | stop 停止 | reload 重载端口 | status 状态");
        Console.WriteLine("        chat <文本> 与模型对话（直接输入文本亦可）");
        Console.WriteLine("        help 帮助 | quit 退出");
        Console.WriteLine("==============================================================");
    }

    private static async Task<bool> HandleCommandAsync(string line)
    {
        switch (line.Split(' ')[0].ToLowerInvariant())
        {
            case "help":
                PrintBanner();
                return true;
            case "start":
                await StartIfNeededAsync();
                return true;
            case "stop":
                if (_host!.IsRunning)
                {
                    await _host.StopAsync();
                    Console.WriteLine("系统已停止。");
                }
                else Console.WriteLine("系统未在运行。");
                return true;
            case "reload":
                Console.WriteLine(await _host!.ReloadPortsAsync());
                return true;
            case "status":
                PrintStatus();
                return true;
            case "chat":
            case "say":
                var firstSpace = line.IndexOf(' ');
                var text = firstSpace >= 0 ? line[(firstSpace + 1)..].Trim() : "";
                if (text.Length == 0) { Console.WriteLine("用法: chat <文本>"); return true; }
                await StartIfNeededAsync();
                await _host!.SubmitMessageAsync(new MessageData
                {
                    ChatId = _consoleChat,
                    Content = text,
                    IsRespond = true,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                });
                return true;
            default:
                // 其它输入（含 # 指令）透传给模型管线
                await StartIfNeededAsync();
                await _host!.SubmitMessageAsync(new MessageData
                {
                    ChatId = _consoleChat,
                    Content = line,
                    IsRespond = true,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                });
                return true;
        }
    }

    private static async Task StartIfNeededAsync()
    {
        if (_host!.IsRunning) return;
        await _host.StartAsync();
        Console.WriteLine("系统已启动。");
    }

    private static void PrintStatus()
    {
        var h = _host!;
        Console.WriteLine($"系统状态: {(h.IsRunning ? "运行中" : "已停止")}");
        Console.WriteLine($"客户端端口: {h.Registry.Clients.Count(c => c.IsConnected)}/{h.Registry.Clients.Count} 已连接");
        Console.WriteLine($"服务端端口: {h.Registry.Models.Count(c => c.IsConnected)}/{h.Registry.Models.Count} 已连接");
        Console.WriteLine($"工具端口: {h.Registry.Tools.Count} 已加载");
        var status = h.Context.GetStatus();
        Console.WriteLine($"上下文缓存: {status.chats} 个会话（{status.dirty} 个待落盘）");
        Console.WriteLine($"基础目录: {h.BaseDir}");
        Console.WriteLine($"数据目录: {h.DataDir}");
    }

    /// <summary>基础目录：默认 exe 所在目录；可用环境变量 AICHAT_HOME 覆盖。</summary>
    private static string ResolveBaseDir()
    {
        var env = Environment.GetEnvironmentVariable("AICHAT_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return AppContext.BaseDirectory;
    }
}
