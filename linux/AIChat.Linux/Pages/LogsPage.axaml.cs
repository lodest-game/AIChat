using Avalonia.Controls;
using Avalonia.Threading;

namespace AIChat.Linux.Pages;

public partial class LogsPage : UserControl
{
    private readonly AIChat.Core.AgentHost _host = App.Host.Host;

    public LogsPage()
    {
        InitializeComponent();
        foreach (var line in _host.Log.Recent)
            LogsBox.Text += line + "\n";
        _host.Log.Line += line => Dispatcher.UIThread.Post(() =>
        {
            LogsBox.Text += line + "\n";
            if (LogsBox.Text is { Length: > 30000 } t)
                LogsBox.Text = t[^20000..];
            LogsBox.CaretIndex = LogsBox.Text?.Length ?? 0;
        });
    }
}
