using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using AIChat.Linux.Pages;

namespace AIChat.Linux;

public partial class MainWindow : Window
{
    private sealed record NavItem(string Icon, string Label);

    private readonly OverviewPage _overview;
    private readonly PortsPage _ports;
    private readonly ChatPage _chat;
    private readonly TasksPage _tasks;
    private readonly LogsPage _logs;
    private readonly SettingsPage _settings;

    public MainWindow()
    {
        InitializeComponent();
        // 版本号与图标都在代码中赋值（C# 字符串由 Roslyn 按 UTF-8 编译，绕开 XAML 编译器编码歧义——
        // 曾出现"跨平台 AI 代理宿主"乱码与窗口图标不生效问题）
        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        version = version.Split('+')[0];
        VersionText.Text = $"跨平台 AI 代理宿主 v{version}";
        try { Icon = new WindowIcon(new Bitmap("avares://aichat-gui/Assets/AI.png")); } catch { /* 图标加载失败不阻塞启动 */ }

        _overview = new OverviewPage();
        _ports = new PortsPage();
        _chat = new ChatPage();
        _tasks = new TasksPage();
        _logs = new LogsPage();
        _settings = new SettingsPage();
        // 侧边栏：图标列固定宽度，保证各条目文字左对齐一致（不再依赖空格凑间距）
        NavList.ItemsSource = new[]
        {
            new NavItem("📊", "总览"),
            new NavItem("🔌", "端口管理"),
            new NavItem("💬", "聊天"),
            new NavItem("🗂️", "任务"),
            new NavItem("📋", "运行日志"),
            new NavItem("⚙️", "设置"),
        };
        NavList.SelectedIndex = 0;
        PageHost.Content = _overview;
        _overview.Refresh();
    }

    private void OnNavChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (PageHost == null || _overview == null) return;
        PageHost.Content = NavList.SelectedIndex switch
        {
            1 => _ports,
            2 => _chat,
            3 => _tasks,
            4 => _logs,
            5 => _settings,
            _ => _overview,
        };
        _overview.Refresh();
        _ports.Refresh();
        _tasks.Refresh();
        // 设置页：进入时重建分类（安装/删除端口后立即反映，无需重启程序）
        if (NavList.SelectedIndex == 5)
            _settings.RefreshCategories();
    }

    /// <summary>供其它页面跳转到端口管理。</summary>
    public void NavigateToPorts()
    {
        NavList.SelectedIndex = 1;
    }

    /// <summary>刷新总览/端口页状态（--autostart 自动启动完成后由 App 调用）。</summary>
    public void RefreshStatus()
    {
        _overview.Refresh();
        _ports.Refresh();
        _tasks.Refresh();
    }

    protected override void OnClosed(EventArgs e)
    {
        _ = App.Host.Host.StopAsync();
        base.OnClosed(e);
    }
}
