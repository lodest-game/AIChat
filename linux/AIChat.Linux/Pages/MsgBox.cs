using Avalonia.Controls;
using Avalonia.Layout;

namespace AIChat.Linux.Pages;

/// <summary>简易消息框（Avalonia 无 MessageBox）。</summary>
internal static class MsgBox
{
    public static Task<bool> ConfirmAsync(Window owner, string title, string message)
        => ShowCore(owner, title, message, confirm: true);

    public static Task ShowAsync(Window owner, string title, string message)
        => ShowCore(owner, title, message, confirm: false);

    private static Task<bool> ShowCore(Window owner, string title, string message, bool confirm)
    {
        var tcs = new TaskCompletionSource<bool>();
        var win = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Margin = new Avalonia.Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(0, 0, 0, 16),
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var ok = new Button { Content = "确定" };
        ok.Click += (_, _) => { tcs.TrySetResult(true); win.Close(); };
        buttons.Children.Add(ok);
        if (confirm)
        {
            var cancel = new Button { Content = "取消" };
            cancel.Click += (_, _) => { tcs.TrySetResult(false); win.Close(); };
            buttons.Children.Add(cancel);
        }
        panel.Children.Add(buttons);
        win.Content = panel;
        win.Closed += (_, _) => tcs.TrySetResult(false);
        win.Show(owner);
        return tcs.Task;
    }
}
