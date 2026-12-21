using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AIChat.App.Pages;

public partial class OverviewPage : UserControl
{
    public OverviewPage()
    {
        InitializeComponent();
        PortsDirText.Text = MainWindow.Runtime.Host.PortsDir;
        DataDirText.Text = MainWindow.Runtime.Host.DataDir;
    }

    public void Refresh()
    {
        var runtime = MainWindow.Runtime;
        var host = runtime.Host;

        bool running = host.IsRunning;
        StatusDot.Fill = new SolidColorBrush(running
            ? (Color)ColorConverter.ConvertFromString("#16A34A")
            : (Color)ColorConverter.ConvertFromString("#9CA3AF"));
        StatusText.Text = running ? "运行中" : "已停止";
        StartButton.IsEnabled = !running;
        StopButton.IsEnabled = running;

        ClientCount.Text = host.Registry.Clients.Count.ToString();
        ModelCount.Text = host.Registry.Models.Count.ToString();
        ToolCount.Text = host.Registry.Tools.Count.ToString();
        SessionCount.Text = host.Sessions.Count.ToString();
        ContextCount.Text = host.Context.GetStatus().chats.ToString();
        ImageCount.Text = host.Images.CachedCount.ToString();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        StartButton.IsEnabled = false;
        try { await MainWindow.Runtime.StartAsync(); }
        finally { Refresh(); MainWindow.Runtime.RaiseChanged(); }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        try { await MainWindow.Runtime.StopAsync(); }
        finally { Refresh(); MainWindow.Runtime.RaiseChanged(); }
    }

    private void GoPorts_Click(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this) as MainWindow;
        window?.NavigateTo("NavPorts");
    }
}
