using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AIChat.App.Runtime;

namespace AIChat.App.Pages;

public partial class ChatPage : UserControl
{
    public ChatPage()
    {
        InitializeComponent();
        MainWindow.Runtime.TestReply += OnTestReply;
    }

    private void Append(string speaker, string text, bool mine)
    {
        var bubble = new Border
        {
            Background = new SolidColorBrush(mine
                ? (Color)ColorConverter.ConvertFromString("#2D7FF9")
                : (Color)ColorConverter.ConvertFromString("#F3F4F6")),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            MaxWidth = 640,
        };
        var label = new TextBlock
        {
            Text = $"{speaker}：{text}",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = new SolidColorBrush(mine
                ? Colors.White
                : (Color)ColorConverter.ConvertFromString("#1F2937")),
        };
        bubble.Child = label;
        MessagePanel.Children.Add(bubble);
        MessageScroll.ScrollToEnd();
    }

    private void OnTestReply(string text) => Append("AI", text, false);

    private void Send_Click(object sender, RoutedEventArgs e) => Send();

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        // Enter 发送；Shift+Enter 换行
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            Send();
            e.Handled = true;
        }
    }

    private void Send()
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        InputBox.Clear();

        if (!MainWindow.Runtime.Host.IsRunning)
        {
            Append("系统", "系统未运行，请先到「总览」页启动系统（并安装服务端端口）", false);
            return;
        }

        Append("我", text, true);
        _ = MainWindow.Runtime.SubmitMessageAsync(new MessageDataAlias
        {
            ChatId = AppRuntime.TestChatId,
            Content = text,
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => MessagePanel.Children.Clear();
}
