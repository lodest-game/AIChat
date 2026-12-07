using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AIChat.Linux.Pages;

public partial class OverviewPage : UserControl
{
    private readonly AIChat.Core.AgentHost _host = App.Host.Host;

    public OverviewPage()
    {
        InitializeComponent();
        PortsDirText.Text = _host.PortsDir;
        DataDirText.Text = _host.DataDir;
    }

    public void Refresh()
    {
        bool running = _host.IsRunning;
        StatusDot.Fill = new SolidColorBrush(Color.Parse(running ? "#16A34A" : "#9CA3AF"));
        StatusText.Text = running ? "运行中" : "已停止";
        StartButton.IsEnabled = !running;
        StopButton.IsEnabled = running;

        ClientCount.Text = _host.Registry.Clients.Count.ToString();
        ModelCount.Text = _host.Registry.Models.Count.ToString();
        ToolCount.Text = _host.Registry.Tools.Count.ToString();
        SessionText.Text = $"活动会话: {_host.Sessions.Count}";
        ContextText.Text = $"上下文缓存: {_host.Context.GetStatus().chats}";
        ImageText.Text = $"图片缓存: {_host.Images.CachedCount}";
    }

    private async void OnStartClick(object? sender, RoutedEventArgs e)
    {
        StartButton.IsEnabled = false;
        try { await _host.StartAsync(); }
        finally { Refresh(); }
    }

    private async void OnStopClick(object? sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        try { await _host.StopAsync(); }
        finally { Refresh(); }
    }

    private void OnGoPortsClick(object? sender, RoutedEventArgs e)
    {
        (VisualRoot as MainWindow)?.NavigateToPorts();
    }
}
