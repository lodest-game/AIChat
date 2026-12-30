using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AIChat.App.Pages;

/// <summary>任务列表行模型（颜色用字符串，绑定层自动转 Brush）。</summary>
public sealed class TaskRow
{
    public required string TaskId { get; init; }
    public required string ChatId { get; init; }
    public required string State { get; init; }
    public required string StatusText { get; init; }
    public required string StatusForeground { get; init; }
    public required string Instruction { get; init; }
    public required string FireAt { get; init; }
    public required string UpdatedAt { get; init; }
    public required bool CanStop { get; init; }
}

/// <summary>任务面板（P5 编排层 GUI）：全部会话的全部任务，每 3 秒自动刷新。</summary>
public partial class TasksPage : UserControl
{
    private readonly DispatcherTimer _timer;

    public TasksPage()
    {
        InitializeComponent();
        // 自动刷新：与其它面板的轮询风格一致（3 秒）
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }

    public void Refresh()
    {
        if (TaskList == null) return;   // XAML 尚未加载完成时防御
        var rows = new List<TaskRow>();
        foreach (var t in MainWindow.Runtime.Host.AllTasks())
        {
            var (text, fg) = t.State switch
            {
                "PENDING" => ("待执行", "#B45309"),
                "RUNNING" => ("执行中", "#16A34A"),
                "DONE" => ("已完成", "#6B7280"),
                "CANCELED" => ("已取消", "#9CA3AF"),
                "FAILED" => ("失败", "#DC2626"),
                _ => (t.State, "#6B7280"),
            };
            rows.Add(new TaskRow
            {
                TaskId = t.TaskId,
                ChatId = t.ChatId,
                State = t.State,
                StatusText = text,
                StatusForeground = fg,
                Instruction = t.Instruction.Length > 60 ? t.Instruction[..60] + "…" : t.Instruction,
                FireAt = string.IsNullOrEmpty(t.FireAt) ? "-" : t.FireAt,
                UpdatedAt = t.UpdatedAt,
                CanStop = t.State is "PENDING" or "RUNNING",
            });
        }
        TaskList.ItemsSource = rows;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not TaskRow row) return;
        if (MainWindow.Runtime.Host.CancelTask(row.ChatId, row.TaskId))
            MainWindow.Runtime.Host.Log.Info($"任务 {row.TaskId} 已通过 GUI 面板取消（会话 {row.ChatId}）");
        Refresh();   // 停止后立即刷新列表
    }
}
