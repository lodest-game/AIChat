using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AIChat.Core.Plugins;
using Microsoft.Win32;

namespace AIChat.App.Pages;

/// <summary>端口列表行模型。</summary>
public sealed class PortRow
{
    public required string Id { get; init; }
    public required string FileName { get; init; }
    public required string FullPath { get; init; }
    public required bool Enabled { get; init; }
    public required bool Connected { get; init; }
    public string Version { get; init; } = "";

    public string StatusText => !Enabled ? "已禁用"
        : Connected ? "已启用 · 已连接" : "已启用 · 未连接";

    public Brush StatusBrush => new SolidColorBrush((Color)ColorConverter.ConvertFromString(
        !Enabled ? "#F3F4F6" : Connected ? "#DCFCE7" : "#FEF3C7"));

    public Brush StatusForeground => new SolidColorBrush((Color)ColorConverter.ConvertFromString(
        !Enabled ? "#6B7280" : Connected ? "#16A34A" : "#D97706"));

    public Visibility ShowEnable => Enabled ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ShowDisable => Enabled ? Visibility.Visible : Visibility.Collapsed;
}

public partial class PortsPage : UserControl
{
    private PortKind _kind = PortKind.Client;

    public PortsPage()
    {
        InitializeComponent();
        // 在界面全部加载完成后再选中，避免 XAML 解析期间触发 SelectionChanged
        // 访问尚未创建的控件（历史崩溃点）
        KindCombo.SelectedIndex = 0;
        Refresh();
    }

    private void KindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var tag = ((sender as ComboBox)?.SelectedItem as ComboBoxItem)?.Tag as string;
        _kind = tag switch
        {
            "model" => PortKind.Model,
            "tool" => PortKind.Tool,
            _ => PortKind.Client,
        };
        Refresh();
    }

    public void Refresh()
    {
        // 防御：XAML 尚未加载完成时（SelectionChanged 提前触发）直接返回
        if (DirText == null || PortList == null || EmptyText == null) return;

        var host = MainWindow.Runtime.Host;
        var dir = PluginRegistry.DirFor(_kind, host.PortsDir);
        DirText.Text = dir;

        var rows = new List<PortRow>();
        if (Directory.Exists(dir))
        {
            var registryEntries = (_kind switch
            {
                PortKind.Client => host.Registry.Clients,
                PortKind.Model => host.Registry.Models,
                _ => host.Registry.Tools,
            }).ToList();

            foreach (var file in Directory.GetFiles(dir, "*.dll").OrderBy(f => f))
            {
                var entry = registryEntries.FirstOrDefault(e =>
                    string.Equals(e.AssemblyFile, file, StringComparison.OrdinalIgnoreCase));
                rows.Add(new PortRow
                {
                    Id = entry?.Id ?? Path.GetFileNameWithoutExtension(file),
                    FileName = Path.GetFileName(file),
                    FullPath = file,
                    Enabled = true,
                    Connected = entry?.IsConnected ?? false,
                    Version = entry?.Version is null ? "" : "v" + entry.Version,
                });
            }
            foreach (var file in Directory.GetFiles(dir, "*.dll.disabled").OrderBy(f => f))
            {
                rows.Add(new PortRow
                {
                    Id = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(file)),
                    FileName = Path.GetFileName(file),
                    FullPath = file,
                    Enabled = false,
                    Connected = false,
                });
            }
        }

        PortList.ItemsSource = rows;
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ReloadAsync()
    {
        var message = await MainWindow.Runtime.ReloadPortsAsync();
        MainWindow.Runtime.Host.Log.Info(message);
        Refresh();
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = PluginRegistry.DirFor(_kind, MainWindow.Runtime.Host.PortsDir);
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择端口包（.dll 或 .zip，可多选）",
            Filter = "端口包 (*.dll;*.zip)|*.dll;*.zip",
            Multiselect = true,
        };
        if (dialog.ShowDialog() != true || dialog.FileNames.Length == 0) return;
        _ = InstallPathsAsync(dialog.FileNames);
    }

    /// <summary>安装一个或多个端口包（文件选择器多选 / 拖放共用）。</summary>
    private async Task InstallPathsAsync(IEnumerable<string> paths)
    {
        var host = MainWindow.Runtime.Host;
        var files = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (files.Count == 0) return;

        int total = 0;
        var failures = new List<string>();
        foreach (var path in files)
        {
            var (count, message) = PluginRegistry.InstallPackage(path, _kind, host.PortsDir);
            if (count > 0) total += count;
            else failures.Add($"{Path.GetFileName(path)}: {message}");
            host.Log.Info(message);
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
            host.Log.Error($"端口重载异常: {ex.Message}");
            MessageBox.Show($"端口重载出现异常：{ex.Message}\n\n已安装的端口文件已出现在列表中，可稍后点「重新扫描」重试。",
                "重载提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        if (total > 0 && failures.Count > 0)
            MessageBox.Show($"已安装 {total} 个端口，以下文件失败：\n{string.Join("\n", failures)}",
                "部分安装失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (total == 0)
            MessageBox.Show($"安装失败：\n{string.Join("\n", failures)}",
                "安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    // ---------------- 拖放安装：把 .zip/.dll 直接拖到本页任意位置 ----------------

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Page_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        _ = InstallPathsAsync(paths);
    }

    private void Rescan_Click(object sender, RoutedEventArgs e) => _ = ReloadAsync();

    /// <summary>端口文件操作统一流程：停止端口 → 卸载释放文件锁 → 执行操作 → 重新加载。
    /// 修复"已加载 DLL 被 Windows 锁定导致删除/重命名报拒绝访问"的问题。</summary>
    private async Task ChangePortFileAsync(string logMessage, Action fileOperation)
    {
        var runtime = MainWindow.Runtime;
        var host = runtime.Host;
        var wasRunning = host.IsRunning;

        try
        {
            if (wasRunning)
            {
                await host.Ports.StopAllAsync();
            }
            host.Registry.UnloadAll();   // 释放 DLL 文件锁

            fileOperation();
            host.Log.Info(logMessage);

            await runtime.ReloadPortsAsync();   // 宿主兼容未运行态（仅重扫）
        }
        catch (Exception ex)
        {
            host.Log.Error($"{logMessage}失败: {ex.Message}");
            MessageBox.Show($"端口操作失败：{ex.Message}\n\n若文件仍被占用，请停止系统后重试，或重启应用。",
                "端口操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
            // 尽力恢复
            try { await runtime.ReloadPortsAsync(); } catch { }
        }
        Refresh();
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not PortRow row) return;
        var enable = !row.Enabled;
        _ = ChangePortFileAsync(
            $"端口 {row.Id} 已{(enable ? "启用" : "禁用")}",
            () => PluginRegistry.SetEnabled(row.FullPath, enable));
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not PortRow row) return;
        if (MessageBox.Show($"确定删除端口 {row.Id}？\n（删除文件: {row.FileName}）", "删除端口",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _ = ChangePortFileAsync(
            $"端口 {row.Id} 已删除",
            () => PluginRegistry.DeletePort(row.FullPath));
    }
}
