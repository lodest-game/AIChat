using System.Windows;
using System.Windows.Controls;
using AIChat.App.Pages;
using AIChat.App.Runtime;

namespace AIChat.App;

public partial class MainWindow : Window
{
    public static AppRuntime Runtime { get; private set; } = null!;

    private OverviewPage? _overview;
    private PortsPage? _ports;
    private ChatPage? _chat;
    private TasksPage? _tasks;
    private LogsPage? _logs;
    private SettingsPage? _settings;

    public MainWindow()
    {
        InitializeComponent();
        VersionLabel.Text = $"AIChat Host v{Runtime.Version}";

        _overview = new OverviewPage();
        _ports = new PortsPage();
        _chat = new ChatPage();
        _tasks = new TasksPage();
        _logs = new LogsPage();
        _settings = new SettingsPage();

        Runtime.EnsureDirectories();
        Runtime.Changed += OnRuntimeChanged;   // 先订阅再刷新：--autostart 完成时的事件不丢失
        PageHost.Content = _overview;
        _overview.Refresh();
    }

    internal static void SetRuntime(AppRuntime runtime) => Runtime = runtime;

    internal void NavigateTo(string navName)
    {
        switch (navName)
        {
            case "NavPorts": NavPorts.IsChecked = true; break;
            case "NavChat": NavChat.IsChecked = true; break;
            case "NavTasks": NavTasks.IsChecked = true; break;
            case "NavLogs": NavLogs.IsChecked = true; break;
            case "NavConfig": NavConfig.IsChecked = true; break;
            default: NavOverview.IsChecked = true; break;
        }
    }

    private void OnRuntimeChanged() => Dispatcher.Invoke(() =>
    {
        _overview?.Refresh();
        _ports?.Refresh();
        _tasks?.Refresh();
    });

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHost == null || _overview == null) return;
        PageHost.Content = (sender as RadioButton)?.Name switch
        {
            "NavPorts" => _ports!,
            "NavChat" => _chat!,
            "NavTasks" => _tasks!,
            "NavLogs" => _logs!,
            "NavConfig" => _settings!,
            _ => _overview!,
        };
        _overview?.Refresh();
        _ports?.Refresh();
        _tasks?.Refresh();
        // 设置页：进入时重建分类（安装/删除端口后立即反映，无需重启程序）
        if ((sender as RadioButton)?.Name == "NavConfig")
            _settings?.RefreshCategories();
    }

    protected override void OnClosed(EventArgs e)
    {
        _ = Runtime.StopAsync();
        Runtime.Host.Dispose();
        base.OnClosed(e);
    }
}
