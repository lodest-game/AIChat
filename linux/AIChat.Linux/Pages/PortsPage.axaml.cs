using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AIChat.Core.Plugins;

namespace AIChat.Linux.Pages;

public partial class PortsPage : UserControl
{
    private readonly AIChat.Core.AgentHost _host = App.Host.Host;
    private PortKind _kind = PortKind.Client;

    private sealed class PortRow
    {
        public required string Id { get; init; }
        public required string FileName { get; init; }
        public required string FullPath { get; init; }
        public required string Version { get; init; }
        public required string StatusText { get; init; }
        public required IBrush StatusBrush { get; init; }
        public required bool Enabled { get; init; }
        public bool ShowEnable => !Enabled;
        public bool ShowDisable => Enabled;
    }

    public PortsPage()
    {
        InitializeComponent();
        // 拖放安装：.zip/.dll 拖到本页任意位置（含端口列表上方）即可安装
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(PortList, true);
        Refresh();
    }

    public void Refresh()
    {
        DirText.Text = PluginRegistry.DirFor(_kind, _host.PortsDir);
        var rows = new List<PortRow>();
        var files = new List<string>();
        var dir = PluginRegistry.DirFor(_kind, _host.PortsDir);
        if (Directory.Exists(dir))
            files = Directory.GetFiles(dir, "*.dll*").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var f in files)
        {
            var enabled = !f.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            var stem = enabled ? f : f[..^".disabled".Length];
            var entry = _host.Registry.All().FirstOrDefault(e =>
                string.Equals(e.AssemblyFile, stem, StringComparison.OrdinalIgnoreCase));
            var id = entry?.Id ?? Path.GetFileNameWithoutExtension(stem);
            var isConnected = entry is { IsConnected: true };
            rows.Add(new PortRow
            {
                Id = id,
                FileName = Path.GetFileName(stem),
                FullPath = f,
                Version = entry?.Version is { Length: > 0 } v ? $"v{v}" : "未加载",
                StatusText = !enabled ? "已禁用" : isConnected ? "运行中" : "已加载",
                StatusBrush = new SolidColorBrush(Color.Parse(!enabled ? "#9CA3AF" : isConnected ? "#DCFCE7" : "#F3F4F6")),
                Enabled = enabled,
            });
        }
        PortList.ItemsSource = rows;
        EmptyText.IsVisible = rows.Count == 0;
    }

    private void OnKindChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DirText == null) return;   // XAML 初始化期间 SelectedIndex 触发，控件尚未就绪
        _kind = KindCombo.SelectedIndex switch
        {
            1 => PortKind.Model,
            2 => PortKind.Tool,
            _ => PortKind.Client,
        };
        Refresh();
    }

    private async void OnInstallClick(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择端口包（.dll 或 .zip，可多选）",
            AllowMultiple = true,
            FileTypeFilter = new[] { new FilePickerFileType("端口包") { Patterns = new[] { "*.zip", "*.dll" } } },
        });
        if (files.Count == 0) return;
        await InstallPathsAsync(files.Select(f => f.TryGetLocalPath()).Where(p => p != null)!);
    }

    /// <summary>安装一个或多个端口包（文件选择器多选 / 拖放共用）。</summary>
    private async Task InstallPathsAsync(IEnumerable<string> paths)
    {
        var files = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (files.Count == 0) return;

        int total = 0;
        var failures = new List<string>();
        foreach (var path in files)
        {
            var (count, message) = PluginRegistry.InstallPackage(path, _kind, _host.PortsDir);
            if (count > 0) total += count;
            else failures.Add($"{Path.GetFileName(path)}: {message}");
            _host.Log.Info(message);
        }

        // ① 立即刷新列表：新文件马上可见（尚未加载时显示「未加载」状态），
        //    不等待下方可能耗时数秒的端口重载完成
        Refresh();

        // ② 后台重载端口（完成/失败后 ReloadAsync 内部会再次刷新状态）
        try
        {
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            _host.Log.Error($"端口重载异常: {ex.Message}");
        }

        if (VisualRoot is not Window win) return;
        if (total > 0 && failures.Count > 0)
            await MsgBox.ShowAsync(win, "部分安装失败", $"已安装 {total} 个端口，以下文件失败：\n{string.Join("\n", failures)}");
        else if (total == 0)
            await MsgBox.ShowAsync(win, "安装失败", $"安装失败：\n{string.Join("\n", failures)}");
    }

    // ---------------- 拖放安装 ----------------

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.Data.Contains(DataFormats.Files))
            e.DragEffects = DragDropEffects.Copy;
        else
            e.DragEffects = DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.Data.GetFiles();
        if (files == null) return;
        var paths = files.Select(f => f.TryGetLocalPath()).Where(p => p != null).Cast<string>().ToList();
        if (paths.Count == 0) return;
        await InstallPathsAsync(paths);
    }

    private async void OnRescanClick(object? sender, RoutedEventArgs e) => await ReloadAsync();

    private void OnOpenDirClick(object? sender, RoutedEventArgs e)
    {
        var dir = PluginRegistry.DirFor(_kind, _host.PortsDir);
        Directory.CreateDirectory(dir);
        try
        {
            Process.Start(new ProcessStartInfo("xdg-open", $"\"{dir}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            _host.Log.Error($"打开目录失败: {ex.Message}");
        }
    }

    private async void OnToggleClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not PortRow row) return;
        var enable = !row.Enabled;
        await ChangePortFileAsync(
            $"端口 {row.Id} 已{(enable ? "启用" : "禁用")}",
            () => PluginRegistry.SetEnabled(row.FullPath, enable));
    }

    private async void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not PortRow row) return;
        if (VisualRoot is not Window win) return;
        if (!await MsgBox.ConfirmAsync(win, "删除端口", $"确定删除端口 {row.Id}？\n（删除文件: {row.FileName}）")) return;
        await ChangePortFileAsync($"端口 {row.Id} 已删除", () => PluginRegistry.DeletePort(row.FullPath));
    }

    /// <summary>端口文件操作统一流程：停止端口 → 卸载释放文件锁 → 操作 → 重载（与 Windows 版一致）。</summary>
    private async Task ChangePortFileAsync(string logMessage, Action fileOperation)
    {
        var wasRunning = _host.IsRunning;
        try
        {
            if (wasRunning) await _host.Ports.StopAllAsync();
            _host.Registry.UnloadAll();
            fileOperation();
            _host.Log.Info(logMessage);
            await _host.ReloadPortsAsync();   // 宿主兼容未运行态（仅重扫）
        }
        catch (Exception ex)
        {
            _host.Log.Error($"{logMessage}失败: {ex.Message}");
            if (VisualRoot is Window win)
                await MsgBox.ShowAsync(win, "端口操作失败",
                    $"操作失败：{ex.Message}\n\n若文件仍被占用，请停止系统后重试，或重启应用。");
            try { await _host.ReloadPortsAsync(); } catch { }
        }
        Refresh();
    }

    private async Task ReloadAsync()
    {
        try
        {
            await _host.ReloadPortsAsync();   // 宿主兼容未运行态（仅重扫）
        }
        catch (Exception ex)
        {
            _host.Log.Error($"端口重载失败: {ex.Message}");
        }
        Refresh();
    }
}
