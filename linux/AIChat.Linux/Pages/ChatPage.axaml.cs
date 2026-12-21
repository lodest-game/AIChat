using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AIChat.Core.Contracts;

namespace AIChat.Linux.Pages;

public partial class ChatPage : UserControl
{
    private const string ConsoleChat = "shell_console";
    private readonly AIChat.Core.AgentHost _host = App.Host.Host;

    public ChatPage()
    {
        InitializeComponent();
        // 只显示「控制台聊天」本会话的回复；群聊等其它会话的回复不进入本页
        _host.ResponseSent += r => Dispatcher.UIThread.Post(() =>
        {
            if (r.ChatId != ConsoleChat) return;
            var content = (r.Content as string) ?? r.Content?.ToString() ?? "";
            ChatLogBox.Text += $"[AI] {content}\n\n";
            ChatLogBox.CaretIndex = ChatLogBox.Text?.Length ?? 0;
        });
    }

    private async void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;   // Shift+Enter 换行
        e.Handled = true;
        await SendAsync();
    }

    private async Task SendAsync()
    {
        var text = ChatInputBox.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        ChatInputBox.Text = "";
        ChatLogBox.Text += $"[我] {text}\n";
        if (!_host.IsRunning) await _host.StartAsync();
        await _host.SubmitMessageAsync(new MessageData
        {
            ChatId = ConsoleChat,
            Content = text,
            IsRespond = true,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
    }
}
