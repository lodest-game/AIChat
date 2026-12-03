using System.Windows;
using System.Windows.Controls;

namespace AIChat.App.Pages;

public partial class LogsPage : UserControl
{
    private const int MaxLines = 4000;

    public LogsPage()
    {
        InitializeComponent();
        foreach (var line in MainWindow.Runtime.Host.Log.Recent.TakeLast(500))
            Append(line);
        MainWindow.Runtime.LogLine += Append;
    }

    private void Append(string line)
    {
        Dispatcher.Invoke(() =>
        {
            LogBox.AppendText(line + Environment.NewLine);
            var lines = LogBox.LineCount;
            if (lines > MaxLines)
            {
                LogBox.Text = LogBox.Text[(LogBox.GetCharacterIndexFromLineIndex(lines - MaxLines))..];
            }
            LogBox.ScrollToEnd();
        });
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => LogBox.Clear();
}
