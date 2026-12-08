using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

internal enum WorkspaceWindowResult { Closed, Change, Remove }

internal sealed class AssistantWorkspaceWindow : Window
{
    private readonly AssistantWorkspaceService.Workspace _workspace;
    private readonly ListBox _entries = new();
    private readonly TextBlock _fileTitle = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _searchStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _receipts = new() { Spacing = 5 };
    private readonly ContentControl _preview = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly CancellationTokenSource _lifetime = new();
    private bool _closed;
    private bool _busy;
    private int _selectionVersion;
    private WorkspaceSearchResult? _search;

    internal AssistantWorkspaceWindow(AssistantWorkspaceService.Workspace workspace)
    {
        _workspace = workspace;
        Title = "工作区 · AIIsland";
        Width = 950;
        Height = 620;
        MinWidth = 660;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Styles.Add(new StyleInclude(new Uri("avares://ClassIsland.AISmartClass/"))
        { Source = new Uri("avares://ClassIsland.AISmartClass/Styles/AssistantUiStyles.axaml") });
        var layout = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), Margin = new Thickness(20), RowSpacing = 12 };
        var header = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
        header.Children.Add(new SelectableTextBlock { Text = workspace.Root, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center });
        var directories = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        directories.Children.Add(Action("更换目录", () => ExitAsync(WorkspaceWindowResult.Change)));
        directories.Children.Add(Action("解除授权", () => ExitAsync(WorkspaceWindowResult.Remove)));
        Grid.SetColumn(directories, 1);
        header.Children.Add(directories);
        layout.Children.Add(header);

        var search = SearchControls();
        Grid.SetRow(search, 1);
        layout.Children.Add(search);

        var body = new Grid { ColumnDefinitions = new("220,*"), ColumnSpacing = 16 };
        Grid.SetRow(body, 2);
        _entries.SelectionChanged += async (_, _) => await RenderSelectedAsync();
        body.Children.Add(_entries);
        var details = new Grid { RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 10 };
        Grid.SetColumn(details, 1);
        details.Children.Add(_fileTitle);
        Grid.SetRow(_preview, 1);
        Grid.SetRow(_status, 2);
        Grid.SetRow(_actions, 3);
        details.Children.Add(_preview);
        details.Children.Add(_status);
        details.Children.Add(_actions);
        body.Children.Add(details);
        layout.Children.Add(body);
        Grid.SetRow(_receipts, 3);
        layout.Children.Add(_receipts);
        Content = layout;
        Closed += (_, _) => { _closed = true; _lifetime.Cancel(); _lifetime.Dispose(); };
        Refresh();
    }

    private Control SearchControls()
    {
        var query = new TextBox { Watermark = "搜索工作区" };
        var mode = new ComboBox { ItemsSource = new[] { "文件名", "正文" }, SelectedIndex = 0 };
        var search = new Button { Content = "搜索", Classes = { "primary" } };
        var clear = new Button { Content = "清除" };
        var directory = new TextBox { Watermark = "相对目录（可选）", Width = 155 };
        var type = new TextBox { Watermark = "后缀，如 md, csv", Width = 155 };
        var from = new TextBox { Watermark = "开始日期 YYYY-MM-DD", Width = 174 };
        var to = new TextBox { Watermark = "结束日期 YYYY-MM-DD", Width = 174 };
        var min = new TextBox { Watermark = "最小字节数", Width = 122 };
        var max = new TextBox { Watermark = "最大字节数", Width = 122 };
        var sort = new ComboBox { ItemsSource = new[] { "按路径", "最新修改优先" }, SelectedIndex = 0 };
        var filters = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var control in new Control[] { directory, type, from, to, min, max, sort }) filters.Children.Add(control);
        var bar = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto"), ColumnSpacing = 8 };
        bar.Children.Add(query);
        Grid.SetColumn(mode, 1); bar.Children.Add(mode);
        Grid.SetColumn(search, 2); bar.Children.Add(search);
        Grid.SetColumn(clear, 3); bar.Children.Add(clear);
        var section = new StackPanel { Spacing = 7 };
        section.Children.Add(bar);
        section.Children.Add(new Expander { Header = "筛选和排序", Content = filters, HorizontalAlignment = HorizontalAlignment.Stretch });
        section.Children.Add(_searchStatus);
        search.Click += async (_, _) => await RunSearchAsync();
        query.KeyDown += async (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            e.Handled = true;
            await RunSearchAsync();
        };
        clear.Click += (_, _) =>
        {
            foreach (var input in new[] { query, directory, type, from, to, min, max }) input.Text = "";
            mode.SelectedIndex = sort.SelectedIndex = 0;
            _search = null;
            _searchStatus.Text = "";
            Refresh();
        };
        return section;

        async Task RunSearchAsync()
        {
            if (_busy || _closed) return;
            _busy = true;
            clear.IsEnabled = search.IsEnabled = _actions.IsEnabled = false;
            _searchStatus.Text = "正在搜索…";
            try
            {
                var input = new WorkspaceSearch(query.Text?.Trim() ?? "", mode.SelectedIndex == 1 ? "text" : "name",
                    directory.Text?.Trim() ?? "", (type.Text ?? "").Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries),
                    from.Text?.Trim() ?? "", to.Text?.Trim() ?? "", Size(min.Text), Size(max.Text),
                    sort.SelectedIndex == 1 ? "newest" : "path");
                var token = _lifetime.Token;
                var result = await Task.Run(() => _workspace.Find(input, token), token);
                if (_closed) return;
                _search = result;
                _searchStatus.Text = $"{result.Items.Length} 个匹配文件" + (result.Truncated ? " · 可缩小范围查看其余结果" : "")
                    + (result.Skipped > 0 ? $" · 跳过 {result.Skipped} 项" : "");
                Refresh();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { if (!_closed) _searchStatus.Text = ex is WorkspaceException ? ex.Message : "无法搜索此目录。"; }
            finally { _busy = false; clear.IsEnabled = search.IsEnabled = _actions.IsEnabled = true; }
        }
    }

    private static long? Size(string? text) => string.IsNullOrWhiteSpace(text) ? null
        : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size
        : throw new WorkspaceException("文件大小请填写非负的整数（字节）。");

    private void Refresh(string? selectedPath = null)
    {
        var (drafts, files) = _workspace.Snapshot();
        if (_search != null)
        {
            var saved = files.Where(file => file.Saved).Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            files = _search.Items.Select(file => file with { Saved = saved.Contains(file.Path) }).ToArray();
        }
        var items = drafts.Select(draft => new Entry(draft.Path, draft, null)).Concat(files.Select(file => new Entry(file.Path, null, file))).ToArray();
        var rows = items.Select(item => new ListBoxItem { Tag = item, Content = new TextBlock
        {
            Text = item.ToString(), TextWrapping = TextWrapping.Wrap
        } }).ToArray();
        _entries.ItemsSource = rows;
        _entries.SelectedItem = rows.FirstOrDefault(row => ((Entry)row.Tag!).Path == selectedPath) ?? rows.FirstOrDefault();
        if (rows.Length == 0) _fileTitle.Text = "暂无匹配文件或待确认草稿";
        RefreshReceipts();
    }

    private void RefreshReceipts()
    {
        _receipts.Children.Clear();
        if (_workspace.DeliveryPath() is { } delivery)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(Action("打开交付文件", () => OpenFileAsync(null, locate: false)));
            row.Children.Add(Action("定位交付文件", () => OpenFileAsync(null, locate: true)));
            row.Children.Add(new SelectableTextBlock { Text = delivery, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, MaxWidth = 480 });
            _receipts.Children.Add(row);
        }
        var batch = _workspace.LastBatch();
        if (batch.Length > 0)
        {
            var list = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap,
                Text = string.Join('\n', batch.Select(item => $"{item.Path} · {item.Message}")) };
            var scroll = new ScrollViewer { Content = list, MaxHeight = 110 };
            _receipts.Children.Add(new Expander { Header = $"上次审核 · 保存 {batch.Count(item => item.Status == "saved")}/{batch.Length} 项",
                Content = scroll, HorizontalAlignment = HorizontalAlignment.Stretch });
        }
    }

    private async Task RenderSelectedAsync()
    {
        var version = ++_selectionVersion;
        _actions.Children.Clear();
        _preview.Content = null;
        _status.Text = "";
        if (_entries.SelectedItem is not ListBoxItem { Tag: Entry item }) return;
        _fileTitle.Text = item.Path;
        if (item.Draft is { } draft)
        {
            _status.Text = draft.OfficeElement is { } element ? $"修改元素 {element} · 待确认"
                : draft.Expected == null ? "新建文件 · 待确认" : "修改现有文件 · 待确认";
            _preview.Content = Comparison(draft);
            _actions.Children.Add(Action("确认并保存", () => ApplyAsync(draft), primary: true));
            _actions.Children.Add(Action("另存为", () => SaveAsAsync(item.Path, draft.Id)));
            _actions.Children.Add(Action("丢弃草稿", () => { _workspace.Discard(draft.Id); Refresh(); return Task.CompletedTask; }));
            return;
        }

        _status.Text = string.Join(" · ", new[] { item.File?.Saved == true ? "已保存" : null,
            item.File?.Line is { } line ? $"匹配第 {line} 行" : null,
            item.File?.SizeBytes is { } size ? $"{size:N0} 字节" : null,
            item.File?.ModifiedAt?.ToString("g", CultureInfo.CurrentCulture) }.OfType<string>());
        _actions.Children.Add(Action("打开文件", () => OpenFileAsync(item.Path, locate: false), primary: true));
        _actions.Children.Add(Action("在资源管理器中定位", () => OpenFileAsync(item.Path, locate: true)));
        _actions.Children.Add(Action("另存为", () => SaveAsAsync(item.Path, null)));
        try
        {
            var text = await _workspace.PreviewAsync(item.Path, _lifetime.Token);
            if (!_closed && version == _selectionVersion) _preview.Content = TextPane("文件内容", text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_closed && version == _selectionVersion)
                _preview.Content = new TextBlock { Text = ex is WorkspaceException ? ex.Message : "无法预览此文件。", TextWrapping = TextWrapping.Wrap };
        }
        catch (OperationCanceledException) { }
    }

    private async Task ApplyAsync(WorkspaceDraft draft)
    {
        if (_busy || !Plugin.Assistant.State.CanStart) return;
        _busy = true;
        _entries.IsEnabled = false;
        _actions.IsEnabled = false;
        try
        {
            var path = await Task.Run(() => _workspace.Apply(draft.Id, _lifetime.Token), _lifetime.Token);
            if (!_closed)
            {
                _search = null;
                _searchStatus.Text = "";
                Refresh(path);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { if (!_closed) _status.Text = ex is WorkspaceException ? ex.Message : "保存失败，草稿仍可查看。"; }
        catch (OperationCanceledException) { }
        finally
        {
            _busy = false;
            _entries.IsEnabled = true;
            _actions.IsEnabled = true;
        }
    }

    private async Task OpenFileAsync(string? path, bool locate)
    {
        try
        {
            var token = _lifetime.Token;
            var file = await Task.Run(() => path == null ? _workspace.OpenDelivery(token) : _workspace.FilePath(path, token), token);
            if (_closed) return;
            if (locate) AssistantWorkspaceFiles.Locate(file);
            else await AssistantWorkspaceFiles.OpenAsync(this, file);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { if (!_closed) _status.Text = ex is WorkspaceException ? ex.Message : "无法打开或定位文件。"; }
        catch (OperationCanceledException) { }
    }

    private async Task SaveAsAsync(string path, Guid? draftId)
    {
        if (_busy || !Plugin.Assistant.State.CanStart) return;
        _busy = true;
        _entries.IsEnabled = _actions.IsEnabled = false;
        try
        {
            var destination = await AssistantWorkspaceFiles.PickDestinationAsync(this, path);
            if (_closed || destination == null) return;
            var token = _lifetime.Token;
            await Task.Run(() => _workspace.SaveAs(path, draftId, destination, token), token);
            if (!_closed) Refresh(path);
        }
        catch (WorkspaceConflictException)
        { if (!_closed) _status.Text = "目标文件已存在，请用另存为选择新的文件名。"; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { if (!_closed) _status.Text = ex is WorkspaceException ? ex.Message : "另存为失败。"; }
        catch (OperationCanceledException) { }
        finally { _busy = false; _entries.IsEnabled = _actions.IsEnabled = true; }
    }

    private async Task ExitAsync(WorkspaceWindowResult result)
    {
        if (_busy) return;
        if (_workspace.Snapshot().Drafts.Length > 0 &&
            !await AssistantUiDialogs.ConfirmAsync(this, "工作区还有草稿", "更换目录或解除授权会丢弃当前目录的待确认草稿。", "继续")) return;
        Close(result);
    }

    private static Control TextPane(string title, string text)
    {
        var container = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 6 };
        container.Children.Add(new TextBlock { Text = title, FontSize = 12 });
        var content = new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"), FontSize = 13, VerticalContentAlignment = VerticalAlignment.Top };
        Grid.SetRow(content, 1);
        container.Children.Add(content);
        return container;
    }

    internal static Control Comparison(WorkspaceDraft draft)
    {
        var comparison = new Grid { ColumnDefinitions = new(draft.Expected == null ? "*" : "*,*"), ColumnSpacing = 10 };
        if (draft.Expected != null) comparison.Children.Add(TextPane("修改前", draft.Expected.Text));
        var after = TextPane(draft.Expected == null ? "文件预览" : "修改后", draft.After);
        if (draft.Expected != null) Grid.SetColumn(after, 1);
        comparison.Children.Add(after);
        return comparison;
    }

    private static Button Action(string text, Func<Task> execute, bool primary = false)
    {
        var button = new Button { Content = text };
        if (primary) button.Classes.Add("primary");
        button.Click += async (_, _) => await execute();
        return button;
    }

    private sealed record Entry(string Path, WorkspaceDraft? Draft, WorkspaceItem? File)
    {
        public override string ToString() => Draft != null ? $"待确认 · {Path}" : File?.Saved == true ? $"已保存 · {Path}" : Path;
    }
}
