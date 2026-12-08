using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using ClassIsland.AISmartClass.Services.Assistant;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.AISmartClass.Views;

public partial class AssistantExtensionsWindow : Window
{
    private static AssistantExtensionsWindow? _instance;
    private readonly AssistantSkillCatalog _skills = Plugin.AssistantSkills;
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SkillCardControls> _cards = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBlock _emptySkills = new() { Classes = { "extension-caption" } };
    private IReadOnlyList<(AssistantSkill Skill, bool Enabled)> _skillSnapshot = [];
    private bool _batchMode;
    private bool _closed;
    private bool _updatingCards;

    public AssistantExtensionsWindow()
    {
        InitializeComponent();
        var appearance = new AssistantHostAppearance(this);
        SkillSearch.TextChanged += (_, _) => RenderSkills();
        _skills.Changed += OnSkillsChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            _skills.Changed -= OnSkillsChanged;
            appearance.Dispose();
            if (ReferenceEquals(_instance, this)) _instance = null;
        };
        RefreshSkills();
    }

    internal static void Open(Window? owner)
    {
        if (_instance == null)
        {
            _instance = new AssistantExtensionsWindow();
            if (owner != null) _instance.Show(owner);
            else _instance.Show();
        }
        if (_instance.WindowState == WindowState.Minimized) _instance.WindowState = WindowState.Normal;
        _instance.Activate();
    }

    private void OnSkillsChanged() => Dispatcher.UIThread.Post(() => { if (!_closed) RefreshSkills(); });

    private void RefreshSkills()
    {
        _skillSnapshot = _skills.ManagementSnapshot();
        RenderSkills();
        RefreshLegacyDirectories();
    }

    private void RenderSkills()
    {
        var all = _skillSnapshot;
        var query = SkillSearch.Text?.Trim() ?? "";
        var visible = all.Where(item => item.Skill.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.Skill.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var activeNames = all.Select(item => item.Skill.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _selected.IntersectWith(activeNames);
        foreach (var name in _cards.Keys.Where(name => !activeNames.Contains(name)).ToArray()) _cards.Remove(name);
        SkillCounts.Text = query.Length == 0 ? $"{all.Count} 个 Skill · {all.Count(item => item.Enabled)} 个已启用"
            : $"找到 {visible.Length} 个 Skill · 共 {all.Count} 个";
        Control[] cards;
        _updatingCards = true;
        try { cards = visible.Select(item => UpdateSkillCard(item.Skill, item.Enabled)).ToArray(); }
        finally { _updatingCards = false; }
        if (cards.Length == 0)
        {
            _emptySkills.Text = all.Count == 0 ? "尚未安装 Skill" : "没有匹配的 Skill";
            cards = [_emptySkills];
        }
        if (!SkillCards.Children.SequenceEqual(cards))
        {
            SkillCards.Children.Clear();
            SkillCards.Children.AddRange(cards);
        }
        RefreshBatchActions();
    }

    private Control UpdateSkillCard(AssistantSkill skill, bool enabled)
    {
        if (!_cards.TryGetValue(skill.Name, out var card) || card.Skill != skill) _cards[skill.Name] = card = CreateSkillCard(skill);
        card.Selection.IsVisible = _batchMode;
        card.Selection.IsChecked = _selected.Contains(skill.Name);
        card.Toggle.IsEnabled = !_batchMode;
        card.Toggle.IsChecked = enabled;
        return card.Root;
    }

    private SkillCardControls CreateSkillCard(AssistantSkill skill)
    {
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12 };
        var selected = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(selected, $"选择 {skill.Name}");
        selected.Click += (_, _) =>
        {
            if (selected.IsChecked == true) _selected.Add(skill.Name);
            else _selected.Remove(skill.Name);
            RefreshBatchActions();
        };
        row.Children.Add(selected);
        var details = new StackPanel { Spacing = 4 };
        details.Children.Add(new TextBlock { Text = skill.Name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        details.Children.Add(new TextBlock { Text = skill.Description, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "extension-caption" } });
        var source = skill.Directory == null ? "内置" : AssistantExtensionFiles.IsWithin(_skills.InstallDirectory, skill.Directory) ? "已安装" : "旧版挂载";
        details.Children.Add(new TextBlock { Text = string.Join(" · ", new[] { source, skill.Version, skill.Author, skill.License }
            .Where(value => !string.IsNullOrWhiteSpace(value))), Classes = { "extension-caption" } });
        ToolTip.SetTip(details, skill.Directory == null ? skill.Description : $"{skill.Description}\n{skill.Directory}");
        Grid.SetColumn(details, 1);
        row.Children.Add(details);
        var toggle = new ToggleSwitch { Classes = { "extension-switch" }, OnContent = "启用", OffContent = "停用",
            VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(toggle, $"启停 {skill.Name}");
        toggle.IsCheckedChanged += async (_, _) =>
        {
            if (!_updatingCards) await SetSkillStateAsync([skill.Name], toggle.IsChecked == true, false);
        };
        Grid.SetColumn(toggle, 2);
        row.Children.Add(toggle);
        return new(skill, new Border { Classes = { "extension-card" }, Child = row }, selected, toggle);
    }

    private sealed record SkillCardControls(AssistantSkill Skill, Border Root, CheckBox Selection, ToggleSwitch Toggle);

    internal void ShowExtensionToast(string message, ToastKind kind = ToastKind.Info, int? durationMs = null) =>
        ExtensionToast.Show(message, kind, durationMs);

    private void RefreshBatchActions()
    {
        BatchActions.IsVisible = _batchMode;
        BatchEnable.IsEnabled = BatchDisable.IsEnabled = _selected.Count > 0;
        BatchToggle.Content = _batchMode ? $"结束批量管理（{_selected.Count}）" : "批量管理";
    }

    private void OnToggleBatch(object? sender, RoutedEventArgs e)
    {
        _batchMode = !_batchMode;
        _selected.Clear();
        RenderSkills();
    }

    private async void OnEnableSelected(object? sender, RoutedEventArgs e) => await SetSkillStateAsync(_selected.ToArray(), true, true);
    private async void OnDisableSelected(object? sender, RoutedEventArgs e) => await SetSkillStateAsync(_selected.ToArray(), false, true);

    private async Task SetSkillStateAsync(string[] names, bool enabled, bool showResult)
    {
        try
        {
            _skills.SetEnabled(names, enabled);
            if (showResult) await AssistantUiDialogs.ShowMessageAsync(this, enabled ? "Skill 已启用" : "Skill 已停用", string.Join("、", names));
        }
        catch (Exception ex)
        {
            RefreshSkills();
            await AssistantUiDialogs.ShowMessageAsync(this, "无法更新 Skill 状态", ex.Message);
        }
    }

    private void RefreshLegacyDirectories()
    {
        var roots = _skills.Roots.Skip(1).ToArray();
        LegacyDirectories.IsVisible = roots.Length > 0;
        LegacyRoots.Children.Clear();
        foreach (var path in roots)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(new SelectableTextBlock { Text = path, TextWrapping = TextWrapping.Wrap });
            var remove = new Button { Content = "移除挂载" };
            remove.Click += async (_, _) =>
            {
                try { _skills.RemoveRoot(path); await AssistantUiDialogs.ShowMessageAsync(this, "已移除 Skill 挂载", path); }
                catch (Exception ex) { await AssistantUiDialogs.ShowMessageAsync(this, "无法移除 Skill 挂载", ex.Message); }
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            LegacyRoots.Children.Add(row);
        }
    }

    private async void OnAddSkill(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择包含 SKILL.md 的目录" });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
            await AssistantUiDialogs.RunOperationAsync(this, "安装 Skill", "正在复制文件并检查 SKILL.md…", async () =>
            {
                var installed = await Task.Run(() => _skills.ImportAndTest(path));
                return ("Skill 安装和测试通过", string.Join("\n\n", installed.Select(skill => $"{skill.Name}\n{skill.Directory}")));
            });
        }
        catch (Exception ex) { await AssistantUiDialogs.ShowMessageAsync(this, "无法选择 Skill 目录", ex.Message); }
    }

    private async void OnQuickImport(object? sender, RoutedEventArgs e)
    {
        var prompt = AssistantExtensionImportTool.QuickPrompt;
        var dialog = new ContentDialog { Title = "AI 快速导入", Content = AssistantUiDialogs.MessageContent(prompt),
            PrimaryButtonText = "填入岛上助手", SecondaryButtonText = "复制提示词", CloseButtonText = "取消" };
        var choice = await AssistantUiDialogs.ShowAsync(this, dialog);
        if (choice == ContentDialogResult.Primary && !IslandAssistantWindow.TryOpenWithPrompt(prompt))
            await AssistantUiDialogs.ShowMessageAsync(this, "暂时无法填入提示词", "助手正忙或有未发送的草稿，可以复制提示词稍后使用。");
        if (choice != ContentDialogResult.Secondary) return;
        try
        {
            if (Clipboard == null) throw new InvalidOperationException();
            await Clipboard.SetTextAsync(prompt);
            await AssistantUiDialogs.ShowMessageAsync(this, "已复制提示词", "粘贴到岛上助手，再补充 MCP 配置或 Skill 路径。");
        }
        catch { await AssistantUiDialogs.ShowMessageAsync(this, "无法复制提示词", "可选中提示词后按 Ctrl+C。"); }
    }
}
