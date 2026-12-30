using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace AIChat.Linux.Pages;

/// <summary>任务面板（P5 编排层 GUI）：全部会话的全部任务，每 3 秒自动刷新。</summary>
public partial class TasksPage : UserControl
{
    private readonly AIChat.Core.AgentHost _host = App.Host.Host;
    private readonly DispatcherTimer _timer;

    private sealed class TaskRow
    {
        public required string TaskId { get; init; }
        public required string ChatId { get; init; }
        public required string State { get; init; }
        public required string StatusText { get; init; }
        public required IBrush StatusBrush { get; init; }
        public required IBrush StatusForeground { get; init; }
        public required string Instruction { get; init; }
        public required string FireAt { get; init; }
        public required string UpdatedAt { get; init; }
        public required bool CanStop { get; init; }
    }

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
        if (TaskList == null || EmptyText == null) return;   // XAML 尚未加载完成时防御
        var rows = new List<TaskRow>();
        foreach (var t in _host.AllTasks())
        {
            var (text, bg, fg) = t.State switch
            {
                "PENDING" => ("待执行", "#FEF3C7", "#B45309"),
                "RUNNING" => ("执行中", "#DCFCE7", "#16A34A"),
                "DONE" => ("已完成", "#F3F4F6", "#6B7280"),
                "CANCELED" => ("已取消", "#F3F4F6", "#9CA3AF"),
                "FAILED" => ("失败", "#FEE2E2", "#DC2626"),
                _ => (t.State, "#F3F4F6", "#6B7280"),
            };
            rows.Add(new TaskRow
            {
                TaskId = t.TaskId,
                ChatId = t.ChatId,
                State = t.State,
                StatusText = text,
                StatusBrush = new SolidColorBrush(Color.Parse(bg)),
                StatusForeground = new SolidColorBrush(Color.Parse(fg)),
                Instruction = t.Instruction.Length > 60 ? t.Instruction[..60] + "…" : t.Instruction,
                FireAt = string.IsNullOrEmpty(t.FireAt) ? "-" : t.FireAt,
                UpdatedAt = t.UpdatedAt,
                CanStop = t.State is "PENDING" or "RUNNING",
            });
        }
        TaskList.ItemsSource = rows;
        EmptyText.IsVisible = rows.Count == 0;
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e) => Refresh();

    private void OnStopClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not TaskRow row) return;
        if (_host.CancelTask(row.ChatId, row.TaskId))
            _host.Log.Info($"任务 {row.TaskId} 已通过 GUI 面板取消（会话 {row.ChatId}）");
        Refresh();   // 停止后立即刷新列表
    }
}
