using System.Text.Json.Nodes;
using AIChat.Core;

namespace AIChat.App.Runtime;

/// <summary>
/// 应用运行时：持有宿主，把日志/状态事件封送到 UI 线程。
/// 本体 exe 不含端口——端口全部来自 exe 根目录 ports/ 文件夹。
/// </summary>
public sealed class AppRuntime
{
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;

    public AgentHost Host { get; }
    /// <summary>版本号运行时读当前程序集信息版本（由 csproj Version 属性统一驱动，无需手工同步）。</summary>
    public string Version { get; } = (System.Reflection.Assembly.GetExecutingAssembly()
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];

    /// <summary>日志行（已封送到 UI 线程）。</summary>
    public event Action<string>? LogLine;

    public const string TestChatId = "app_test_chat";

    /// <summary>状态变化（启动/停止/重载后触发，UI 线程）。</summary>
    public event Action? Changed;

    /// <summary>测试聊天收到的回复（UI 线程）。</summary>
    public event Action<string>? TestReply;

    public AppRuntime(string baseDir)
    {
        Host = new AgentHost(baseDir);
        Host.Log.Line += line => _ui?.Post(_ => LogLine?.Invoke(line), null);
        Host.ResponseSent += resp =>
        {
            if (resp.ChatId == TestChatId)
            {
                var text = resp.Content is string s ? s : resp.Content?.ToString() ?? "";
                _ui?.Post(_ => TestReply?.Invoke(text), null);
            }
            _ui?.Post(_ => Changed?.Invoke(), null);
        };
    }

    public void EnsureDirectories()
    {
        Host.EnsureDirectories();
        // 启动即生成默认配置（system.json / image_config.json），设置页首次打开即可编辑
        Host.EnsureConfigFiles();
    }

    public async Task StartAsync()
    {
        await Host.StartAsync();
        RaiseChanged();   // 启动/停止完成后通知界面刷新（含 --autostart 自动启动路径）
    }

    public async Task StopAsync()
    {
        await Host.StopAsync();
        RaiseChanged();
    }

    /// <summary>重载端口（宿主自身兼容未运行态：退化为仅重新扫描）。</summary>
    public async Task<string> ReloadPortsAsync()
    {
        var message = await Host.ReloadPortsAsync();
        _ui?.Post(_ => Changed?.Invoke(), null);
        return message;
    }

    public void RaiseChanged() => _ui?.Post(_ => Changed?.Invoke(), null);

    public Task SubmitMessageAsync(MessageDataAlias msg)
    {
        return Host.SubmitMessageAsync(new Core.Contracts.MessageData
        {
            ChatId = msg.ChatId,
            Content = msg.Content,
            IsRespond = msg.IsRespond,
            Role = msg.Role,
            Timestamp = msg.Timestamp,
        });
    }
}

/// <summary>界面向宿主提交消息的简化结构（避免界面层直接依赖核心数据类）。</summary>
public sealed class MessageDataAlias
{
    public string ChatId { get; set; } = "";
    public string Content { get; set; } = "";
    public bool IsRespond { get; set; } = true;
    public string Role { get; set; } = "user";
    public double Timestamp { get; set; }
}
