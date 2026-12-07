using System.IO;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using AIChat.Core.Util;
using AIChat.UI.Core;

namespace AIChat.Linux.Pages;

/// <summary>
/// 图形化设置页（Avalonia 渲染层）：表单模型与分类定义来自共享层 AIChat.UI.Core，
/// 本页只负责控件创建、渲染与保存交互，双端逻辑不再重复。
/// </summary>
public partial class SettingsPage : UserControl
{
    private sealed record FileChoice(string Label, string Path);

    private static readonly IBrush SecondaryBrush = new SolidColorBrush(Color.Parse("#6B7280"));

    private readonly List<FormCategory> _categories = new();
    private readonly List<(FormFieldDef def, Control control)> _currentFields = new();
    private FormCategory? _current;
    private ComboBox? _jsonFileCombo;
    private TextBox? _jsonEditor;

    public SettingsPage()
    {
        InitializeComponent();
        RebuildCategories();
        CategoryList.ItemsSource = _categories;
        CategoryList.ItemTemplate = new FuncDataTemplate<FormCategory>((cat, _) =>
            new TextBlock
            {
                [!TextBlock.TextProperty] = new Binding("Title"),
                Padding = new Avalonia.Thickness(10, 9),
            });
        CategoryList.SelectedIndex = 0;
    }

    /// <summary>重建配置分类（安装/删除端口后调用，保持选中分类）。</summary>
    public void RefreshCategories()
    {
        var selectedTitle = (CategoryList.SelectedItem as FormCategory)?.Title;
        RebuildCategories();
        // 关键：赋给全新 List 实例，强制列表控件完全重建——
        // 同一实例不触发刷新，旧容器仍绑定旧分类对象，会导致点击其它分类无法切换。
        CategoryList.ItemsSource = new List<FormCategory>(_categories);
        var idx = _categories.FindIndex(c => c.Title == selectedTitle);
        CategoryList.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void RebuildCategories()
    {
        _categories.Clear();
        _categories.AddRange(SettingsFormModel.BuildCategories(App.Host.Host));
    }

    // ---------------- 渲染 ----------------

    private void OnCategoryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CategoryTitle == null) return;   // XAML 初始化期间触发，控件尚未就绪
        if (CategoryList.SelectedItem is FormCategory cat) Render(cat);
    }

    private void Render(FormCategory cat)
    {
        _current = cat;
        _currentFields.Clear();
        CategoryTitle.Text = cat.Title;
        CategoryDesc.Text = cat.Desc;
        HintText.Text = "";
        FormPanel.Children.Clear();

        if (cat.Kind == FormCategoryKind.Json)
        {
            RenderJsonEditor();
            return;
        }

        // 端口分类与核心配置一致：一律从磁盘配置文件读取显示。
        // 此前端口分类读内存快照，保存重载期间内存与文件短暂不一致时界面会显示旧值，
        // 造成"保存被还原"的错觉；统一读文件后，界面显示即持久化真相。
        var root = SettingsFormModel.LoadFileRoot(cat.FilePath);
        if (root == null)
        {
            FormPanel.Children.Add(new TextBlock
            {
                Text = "配置文件尚未生成。请先启动一次系统（会自动生成默认配置），再回到本页设置。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = SecondaryBrush,
            });
            return;
        }

        foreach (var def in cat.Fields)
        {
            var value = SettingsFormModel.GetValue(root, cat.RootPath, def.Path);
            FormPanel.Children.Add(BuildFieldRow(def, value));
        }
    }

    private Control BuildFieldRow(FormFieldDef def, JsonNode? value)
    {
        var row = new StackPanel
        {
            Margin = new Avalonia.Thickness(0, 0, 0, 16),
            MaxWidth = 700,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        row.Children.Add(new TextBlock { Text = def.Label, FontSize = 13.5, FontWeight = FontWeight.SemiBold });
        row.Children.Add(new TextBlock
        {
            Text = def.Desc,
            FontSize = 11,
            Foreground = SecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(0, 2, 0, 6),
        });

        Control control;
        switch (def.Type)
        {
            case FormFieldType.Bool:
                control = new CheckBox
                {
                    Content = "开启",
                    IsChecked = value is JsonValue bv && bv.TryGetValue<bool>(out var b) && b,
                    Margin = new Avalonia.Thickness(0, 2, 0, 0),
                };
                break;
            case FormFieldType.MultilineText:
                control = MakeTextBox(SettingsFormModel.ToDisplayText(value), height: 90, multiline: true);
                break;
            case FormFieldType.MultilineLines:
                control = MakeTextBox(SettingsFormModel.ToLinesText(value), height: 140, multiline: true);
                break;
            case FormFieldType.List:
                control = MakeTextBox(SettingsFormModel.ToListText(value));
                break;
            default:
                control = MakeTextBox(SettingsFormModel.ToDisplayText(value));
                if (SettingsFormModel.IsSensitive(def) && control is TextBox sensitiveBox)
                    sensitiveBox.PasswordChar = '●';
                break;
        }

        row.Children.Add(control);
        _currentFields.Add((def, control));
        return row;
    }

    private static TextBox MakeTextBox(string text, int height = 32, bool multiline = false)
    {
        return new TextBox
        {
            Text = text,
            FontSize = 13,
            Height = height,
            MaxWidth = 640,
            HorizontalAlignment = HorizontalAlignment.Left,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            [ScrollViewer.VerticalScrollBarVisibilityProperty] = multiline
                ? ScrollBarVisibility.Auto
                : ScrollBarVisibility.Disabled,
            VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
        };
    }

    // ---------------- 保存 ----------------

    private async void OnSaveClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var cat = _current;
        if (cat == null) return;

        if (cat.Kind == FormCategoryKind.Json)
        {
            SaveJsonEditor();
            return;
        }

        var root = SettingsFormModel.LoadFileRoot(cat.FilePath);
        if (root == null)
        {
            await MsgBox.ShowAsync((VisualRoot as Window)!, "保存失败", "配置文件不存在，无法保存。");
            return;
        }

        foreach (var (def, control) in _currentFields)
        {
            var (text, isChecked) = control switch
            {
                TextBox tb => (tb.Text ?? "", false),
                CheckBox cb => ("", cb.IsChecked == true),
                _ => ("", false),
            };
            var node = SettingsFormModel.ParseInput(def, text, isChecked);
            if (node == null)
            {
                await MsgBox.ShowAsync((VisualRoot as Window)!, "保存失败",
                    $"配置项「{def.Label}」的输入格式不正确，请检查后重试。");
                return;
            }
            SettingsFormModel.SetValue(root, cat.RootPath, def.Path, node);
        }

        // 保护：清空管理员列表前二次确认（误清后 #重载 等管理员指令将无人可执行）
        var adminField = _currentFields.FirstOrDefault(f => f.def.Path is [_, "admin_chats"]);
        if (cat.Title == "系统 · 权限"
            && root["essentials_manager"]?["admin_chats"] is JsonArray { Count: > 0 }
            && adminField.control is TextBox adminBox
            && string.IsNullOrWhiteSpace(adminBox.Text)
            && !await MsgBox.ConfirmAsync((VisualRoot as Window)!, "确认清空管理员",
                "管理员列表将被清空：清空后 #重载 等管理员指令将无人可执行。确定保存吗？"))
        {
            return;
        }

        // 保护：工具「未全局启用且会话列表为空」时二次确认（保存后将没有任何会话可用）
        if (SettingsFormModel.IsToolDisabledForAll(cat, root)
            && !await MsgBox.ConfirmAsync((VisualRoot as Window)!, "确认禁用工具",
                "该工具未全局启用且「会话列表」为空：保存后没有任何会话可以使用它。确定保存吗？"))
        {
            return;
        }

        try
        {
            JsonFile.SaveObject(cat.FilePath, root);
        }
        catch (Exception ex)
        {
            await MsgBox.ShowAsync((VisualRoot as Window)!, "保存失败", $"写入配置文件失败: {ex.Message}");
            return;
        }

        var host = App.Host.Host;
        if (cat.Kind == FormCategoryKind.Port)
        {
            var message = await host.ReloadPortsAsync();
            host.Log.Info("端口配置已保存，" + message);
            HintText.Text = "已保存并重新加载端口。";
        }
        else
        {
            host.ReloadSystemConfig();
            HintText.Text = "已保存，配置立即生效（无需重启）。";
        }
    }

    // ---------------- 高级 JSON 分类 ----------------

    private void RenderJsonEditor()
    {
        var host = App.Host.Host;
        var files = new List<FileChoice>
        {
            new("系统配置  data/plugins/system.json", Path.Combine(host.DataDir, "plugins", "system.json")),
            new("图片配置  data/plugins/image_config.json", Path.Combine(host.DataDir, "plugins", "image_config.json")),
        };
        foreach (var entry in host.Registry.All())
            files.Add(new FileChoice($"{entry.Id} 配置  ({entry.ConfigFile})", entry.ConfigFile));

        _jsonFileCombo = new ComboBox
        {
            ItemsSource = files,
            ItemTemplate = new FuncDataTemplate<FileChoice>((f, _) =>
                new TextBlock { [!TextBlock.TextProperty] = new Binding("Label") }),
            Width = 480,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Avalonia.Thickness(0, 0, 0, 10),
            SelectedIndex = 0,
        };
        _jsonFileCombo.SelectionChanged += (_, _) => LoadJsonIntoEditor();
        FormPanel.Children.Add(_jsonFileCombo);

        _jsonEditor = new TextBox
        {
            AcceptsReturn = true,
            FontFamily = new FontFamily("monospace"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.NoWrap,
            [ScrollViewer.VerticalScrollBarVisibilityProperty] = ScrollBarVisibility.Auto,
            [ScrollViewer.HorizontalScrollBarVisibilityProperty] = ScrollBarVisibility.Auto,
            MinHeight = 420,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        FormPanel.Children.Add(_jsonEditor);
        LoadJsonIntoEditor();
    }

    private void LoadJsonIntoEditor()
    {
        if (_jsonFileCombo?.SelectedItem is not FileChoice choice || _jsonEditor == null) return;
        _jsonEditor.Text = File.Exists(choice.Path) ? File.ReadAllText(choice.Path) : "// 配置文件尚未生成";
    }

    private async void SaveJsonEditor()
    {
        if (_jsonFileCombo?.SelectedItem is not FileChoice choice || _jsonEditor == null) return;
        var path = choice.Path;
        JsonObject root;
        try
        {
            var node = JsonNode.Parse(_jsonEditor.Text ?? "");
            if (node is not JsonObject obj)
            {
                await MsgBox.ShowAsync((VisualRoot as Window)!, "保存失败", "配置必须是 JSON 对象格式（{...}）");
                return;
            }
            root = obj;
        }
        catch (Exception ex)
        {
            await MsgBox.ShowAsync((VisualRoot as Window)!, "保存失败", $"JSON 格式错误: {ex.Message}");
            return;
        }

        // 与表单保存一致的防护：工具「未全局启用且会话列表为空」二次确认
        if (SettingsFormModel.IsToolDisabledForAll(root)
            && !await MsgBox.ConfirmAsync((VisualRoot as Window)!, "确认禁用工具",
                "该工具配置「未全局启用且会话列表为空」：保存后没有任何会话可以使用它。确定保存吗？"))
            return;

        // 系统配置：管理员列表由非空变空时二次确认
        var oldRoot = File.Exists(path) ? SettingsFormModel.LoadFileRoot(path) : null;
        if (oldRoot != null && SettingsFormModel.AdminCleared(oldRoot, root)
            && !await MsgBox.ConfirmAsync((VisualRoot as Window)!, "确认清空管理员",
                "管理员列表将被清空：清空后 #重载 等管理员指令将无人可执行。确定保存吗？"))
            return;

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, _jsonEditor.Text);

        var host = App.Host.Host;
        var isPortConfig = path.StartsWith(host.PortsDir, StringComparison.OrdinalIgnoreCase);
        if (isPortConfig)
        {
            await host.ReloadPortsAsync();
            HintText.Text = "已保存并重新加载端口。";
        }
        else
        {
            host.ReloadSystemConfig();
            HintText.Text = "已保存，配置立即生效（无需重启）。";
        }
    }
}
