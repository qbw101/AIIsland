using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Services.Assistant;
using ClassIsland.AISmartClass.Views;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.AISmartClass.Views.SettingsPages;

public partial class McpSettingsControl : UserControl
{
    internal static readonly Uri HubAddress = new("https://cloud.tencent.com/developer/mcp");
    private readonly AssistantMcpService _mcp = Plugin.AssistantMcp;
    private readonly Dictionary<Guid, ServerRowControls> _rows = [];
    private readonly Dictionary<Guid, bool> _pendingConnections = [];
    private Guid? _selectedId;
    private bool _updating;
    private bool _testing;

    public McpSettingsControl()
    {
        InitializeComponent();
        SearchBox.TextChanged += (_, _) => Refresh();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        _mcp.Changed += OnMcpChanged;
        Refresh();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        _mcp.Changed -= OnMcpChanged;
        base.OnUnloaded(e);
    }

    private McpServerInfo? Selected() => Find(_selectedId);
    private McpServerInfo? Find(Guid? id) => _mcp.Snapshot().SingleOrDefault(server => server.Settings.Id == id);
    private void OnMcpChanged() => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        _updating = true;
        try
        {
            var servers = _mcp.Snapshot();
            var query = SearchBox.Text?.Trim() ?? "";
            var visible = servers.Where(server => server.Settings.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            var activeIds = servers.Select(server => server.Settings.Id).ToHashSet();
            foreach (var id in _rows.Keys.Where(id => !activeIds.Contains(id)).ToArray()) _rows.Remove(id);
            var rows = visible.Select(UpdateRow).ToArray();
            if (_selectedId == null) _selectedId = visible.FirstOrDefault()?.Settings.Id;
            if (ServerList.ItemsSource is not ListBoxItem[] previous || !previous.SequenceEqual(rows)) ServerList.ItemsSource = rows;
            var selectedRow = rows.FirstOrDefault(row => row.Tag is Guid id && id == _selectedId);
            if (!ReferenceEquals(ServerList.SelectedItem, selectedRow)) ServerList.SelectedItem = selectedRow;
            ServerCounts.Text = query.Length == 0 ? $"{servers.Count} 个服务 · {servers.Count(server => server.Settings.Enabled)} 个已启用"
                : $"找到 {visible.Length} 个服务 · 共 {servers.Count} 个";
            ServerEmpty.IsVisible = visible.Length == 0;
            ServerEmpty.Text = servers.Count == 0 ? "尚未添加 MCP 服务" : "没有匹配的服务";
            var ai = Plugin.GetAIService();
            ModelStatus.Text = ai == null || string.IsNullOrWhiteSpace(ai.ApiKey) || string.IsNullOrWhiteSpace(ai.Model)
                ? "模型未配置" : ai.Model;
            RefreshDetails(visible.SingleOrDefault(server => server.Settings.Id == _selectedId));
        }
        finally { _updating = false; }
    }

    private void RefreshDetails(McpServerInfo? selected)
    {
        Editor.IsVisible = selected != null;
        DetailEmpty.IsVisible = selected == null;
        ServerTitle.Text = selected?.Settings.Name;
        ConnectionStatus.Text = selected == null ? "" : Status(selected);
        SetToken.IsVisible = selected?.Settings.Transport == McpTransport.StreamableHttp;
        SetToken.IsEnabled = !_testing && selected?.Status != McpStatus.Connecting;
        TestConnection.IsVisible = selected is { Settings.Enabled: false };
        TestConnection.IsEnabled = !_testing;
        RefreshConnection.IsVisible = selected?.Settings.Enabled == true;
        RefreshConnection.IsEnabled = !_testing && selected?.Status != McpStatus.Connecting;
        RefreshConnection.Content = selected?.Status == McpStatus.Connected ? "重新发现工具" : "重新连接";
        AllowResources.IsChecked = selected?.Settings.AllowResources == true;
        AllowResources.IsEnabled = selected is { Status: McpStatus.Connected, HasResources: true };
        AllowResources.IsVisible = selected?.HasResources == true || selected?.Settings.AllowResources == true;
        RefreshTools(selected);
    }

    private ListBoxItem UpdateRow(McpServerInfo server)
    {
        var id = server.Settings.Id;
        if (!_rows.TryGetValue(id, out var row)) _rows.Add(id, row = CreateRow(id));
        row.Title.Text = server.Settings.Name;
        var enabledTools = server.Tools.Count(tool => AssistantMcpService.IsApproved(server.Settings, tool));
        row.Status.Text = server.Status == McpStatus.Connected
            ? $"{Status(server)} · {enabledTools}/{server.Tools.Count} 个工具已启用" : Status(server);
        var pending = _pendingConnections.TryGetValue(id, out var enabled);
        row.Toggle.IsChecked = pending ? enabled : server.Settings.Enabled;
        row.Toggle.IsEnabled = !pending && server.Status != McpStatus.Connecting;
        Avalonia.Automation.AutomationProperties.SetName(row.Toggle, $"启停 {server.Settings.Name}");
        return row.Item;
    }

    private ServerRowControls CreateRow(Guid id)
    {
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        var details = new StackPanel { Spacing = 4 };
        var title = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var status = new TextBlock { Classes = { "extension-caption" }, TextTrimming = TextTrimming.CharacterEllipsis };
        details.Children.Add(title);
        details.Children.Add(status);
        row.Children.Add(details);
        var toggle = new ToggleSwitch { Classes = { "extension-switch" }, OnContent = "启用", OffContent = "停用",
            VerticalAlignment = VerticalAlignment.Center };
        toggle.IsCheckedChanged += async (_, _) =>
        {
            if (!_updating && Find(id)?.Settings is { } current) await ChangeConnectionAsync(current, toggle.IsChecked == true);
        };
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        var item = new ListBoxItem { Tag = id, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new Border { Classes = { "extension-card" }, Child = row } };
        return new ServerRowControls(item, title, status, toggle);
    }

    private sealed record ServerRowControls(ListBoxItem Item, TextBlock Title, TextBlock Status, ToggleSwitch Toggle);

    private static string Status(McpServerInfo server) => server.Status switch
    {
        McpStatus.Disabled => "已停用",
        McpStatus.Connecting => "正在连接…",
        McpStatus.Connected => "已连接",
        McpStatus.MissingDependency => "缺少依赖",
        _ => "连接失败"
    };

    private void RefreshTools(McpServerInfo? selected)
    {
        ToolList.Children.Clear();
        if (selected?.Status != McpStatus.Connected) return;
        var enabled = selected.Tools.Count(tool => AssistantMcpService.IsApproved(selected.Settings, tool));
        ToolList.Children.Add(new TextBlock { Text = $"已启用 {enabled} / {selected.Tools.Count} 个工具", Classes = { "row-title" } });
        foreach (var tool in selected.Tools)
        {
            var row = new StackPanel { Spacing = 2 };
            var toggle = new CheckBox
            {
                IsChecked = AssistantMcpService.IsApproved(selected.Settings, tool),
                Content = new TextBlock { Text = tool.Name, TextWrapping = TextWrapping.Wrap }
            };
            toggle.Click += async (_, _) =>
            {
                try { _mcp.SetToolEnabled(selected.Settings.Id, tool.Name, toggle.IsChecked == true); }
                catch (Exception ex)
                {
                    Refresh();
                    await AssistantUiDialogs.ShowMessageAsync(this, "无法更新 MCP 工具", ex.Message);
                }
            };
            row.Children.Add(toggle);
            var description = tool.Description;
            if (tool.ReadOnly) description = string.IsNullOrEmpty(description) ? "服务标记为只读" : $"服务标记为只读 · {description}";
            if (selected.Settings.EnabledTools.ContainsKey(tool.Name) && !AssistantMcpService.IsApproved(selected.Settings, tool))
                description = $"工具定义已变更，请重新启用。{description}";
            if (!string.IsNullOrWhiteSpace(description)) row.Children.Add(new TextBlock { Text = description, Classes = { "row-description" } });
            ToolList.Children.Add(row);
        }
    }

    private void SetSelection(McpServerSettings? settings)
    {
        _selectedId = settings?.Id;
        Refresh();
    }

    private void OnSelect(object? sender, SelectionChangedEventArgs e)
    {
        if (!_updating && ServerList.SelectedItem is ListBoxItem { Tag: Guid id })
        {
            _selectedId = id;
            _updating = true;
            try { RefreshDetails(Find(id)); }
            finally { _updating = false; }
        }
    }

    private async void OnOpenHub(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is { } owner && await owner.Launcher.LaunchUriAsync(HubAddress)) return;
            throw new InvalidOperationException();
        }
        catch { await AssistantUiDialogs.ShowMessageAsync(this, "无法打开 MCP Hub", HubAddress.AbsoluteUri); }
    }

    private async void OnAdd(object? sender, RoutedEventArgs e) => await ShowConfigDialogAsync(null);

    private async void OnEdit(object? sender, RoutedEventArgs e)
    {
        if (Selected()?.Settings is { } current) await ShowConfigDialogAsync(current);
    }

    private async Task ShowConfigDialogAsync(McpServerSettings? original)
    {
        if (_mcp.ConfigurationError is { } configurationError)
        {
            ShowToast($"无法读取 MCP 配置 · {configurationError}", ToastKind.Error);
            return;
        }

        var code = new TextBox
        {
            Text = original == null ? McpJsonConfiguration.Template : McpJsonConfiguration.Write(original),
            AcceptsReturn = true, FontFamily = new FontFamily("Cascadia Mono,Consolas"),
            MinHeight = 250, MaxHeight = 360, TextWrapping = TextWrapping.NoWrap
        };
        Avalonia.Automation.AutomationProperties.SetName(code, "MCP JSON 配置");
        var localToast = new ToastHostControl { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
        var form = new Grid
        {
            Width = 480,
            Children = { new StackPanel { Spacing = 8, Children =
                { new SelectableTextBlock { Text = _mcp.ConfigurationFile, TextWrapping = TextWrapping.Wrap }, code } }, localToast }
        };
        var dialog = new ContentDialog
        {
            Title = original == null ? "添加 MCP" : "编辑 MCP 配置", Content = form,
            PrimaryButtonText = original == null ? "导入并测试" : "保存并测试",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        var working = false;
        (string Message, ToastKind Kind, McpServerSettings? Selection)? outcome = null;
        dialog.Closing += (_, args) => args.Cancel = working;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (working) return;
            IReadOnlyList<McpJsonConfiguration.Entry> entries;
            try { entries = McpJsonConfiguration.Read(code.Text ?? "", original); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
            {
                localToast.Show($"配置有误 · {ex.Message}", ToastKind.Error);
                return;
            }

            var deferral = args.GetDeferral();
            working = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.CloseButtonText = null;
            code.IsReadOnly = true;
            localToast.Show("正在保存 MCP 配置并测试连接…", durationMs: 0);
            try
            {
                outcome = await Task.Run(() => ApplyConfigurationAsync(entries, original != null));
                args.Cancel = false;
            }
            catch (Exception ex)
            {
                localToast.Show($"无法保存 MCP 配置 · {ex.Message}", ToastKind.Error);
                dialog.CloseButtonText = "取消";
                dialog.IsPrimaryButtonEnabled = true;
                code.IsReadOnly = false;
            }
            finally
            {
                working = false;
                deferral.Complete();
            }
        };
        await AssistantUiDialogs.ShowAsync(this, dialog);
        if (outcome is { } result)
        {
            if (result.Selection != null)
            {
                SearchBox.Clear();
                SetSelection(result.Selection);
            }
            ShowToast(result.Message, result.Kind);
        }
    }

    private async Task<(string Message, ToastKind Kind, McpServerSettings? Selection)> ApplyConfigurationAsync(
        IReadOnlyList<McpJsonConfiguration.Entry> entries, bool editing)
    {
        string? firstFailure = null;
        string? singleResult = null;
        McpServerSettings? selection = null;
        var passed = 0;
        foreach (var entry in entries)
        {
            try
            {
                McpServerInfo test;
                if (editing)
                {
                    if (_mcp.Snapshot().Any(server => server.Settings.Id != entry.Settings.Id &&
                        server.Settings.Name.Equals(entry.Settings.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("已存在同名 MCP 服务，请使用其他名称。");
                    await _mcp.SaveAsync(entry.Settings);
                    test = await _mcp.TestAsync(entry.Settings.Id);
                }
                else
                {
                    test = (await _mcp.ImportAndTestAsync(entry.Settings, packageDirectory: entry.PackageDirectory)).Test;
                    if (entry.Enabled is { } enabled && enabled != test.Settings.Enabled && (!enabled || test.Status == McpStatus.Connected))
                    {
                        await _mcp.SaveAsync(test.Settings with { Enabled = enabled });
                        var current = Find(test.Settings.Id);
                        if (enabled && current != null) test = current;
                    }
                }
                selection ??= Find(test.Settings.Id)?.Settings ?? test.Settings;
                if (test.Status == McpStatus.Connected) passed++;
                var result = ConnectionResult(test, test.Settings.Name, "配置已保存。");
                if (test.Status != McpStatus.Connected) firstFailure ??= result.Message;
                if (entries.Count == 1) singleResult = result.Message;
            }
            catch (Exception ex)
            {
                if (entries.Count == 1) throw;
                firstFailure ??= $"{entry.Settings.Name} · 保存失败。{ex.Message}";
            }
        }
        var summary = singleResult ?? $"MCP 测试通过 {passed}/{entries.Count}" + (firstFailure == null ? "。" : $"\n{firstFailure}");
        return (summary, passed == entries.Count ? ToastKind.Success : ToastKind.Error, selection);
    }

    private async void OnTest(object? sender, RoutedEventArgs e)
    {
        if (Selected()?.Settings is not { } current) return;
        await TestWithToastAsync(current.Name, async () => await _mcp.TestAsync(current.Id));
    }

    private static (string Message, ToastKind Kind) ConnectionResult(McpServerInfo? result, string name, string prefix = "")
    {
        if (result?.Status == McpStatus.Connected)
            return ($"{name} · {prefix}测试通过，发现 {result.Tools.Count} 个工具。", ToastKind.Success);
        return ($"{name} · {prefix}{result?.Message ?? "连接未通过，请检查服务状态。"}", ToastKind.Error);
    }

    private async Task ChangeConnectionAsync(McpServerSettings current, bool enabled)
    {
        if (!_pendingConnections.TryAdd(current.Id, enabled)) return;
        _selectedId = current.Id;
        Refresh();
        try
        {
            ShowToast(enabled ? $"正在连接 {current.Name}…" : $"正在断开 {current.Name}…");
            await Task.Run(() => _mcp.SaveAsync(current with { Enabled = enabled }));
            var result = enabled ? ConnectionResult(Find(current.Id), current.Name) : ($"已停用 {current.Name}。", ToastKind.Success);
            ShowToast(result.Item1, result.Item2);
        }
        catch (Exception ex) { ShowToast($"无法更新 {current.Name} · {ex.Message}", ToastKind.Error); }
        finally
        {
            _pendingConnections.Remove(current.Id);
            Refresh();
        }
    }

    private async void OnRefresh(object? sender, RoutedEventArgs e)
    {
        if (Selected()?.Settings is not { } current) return;
        await TestWithToastAsync(current.Name, async () =>
        {
            await _mcp.RefreshAsync(current.Id);
            return Find(current.Id);
        });
    }

    private async Task TestWithToastAsync(string name, Func<Task<McpServerInfo?>> test)
    {
        if (_testing) return;
        _testing = true;
        Refresh();
        try
        {
            ShowToast($"正在测试 {name}…");
            var result = ConnectionResult(await Task.Run(test), name);
            ShowToast(result.Message, result.Kind);
        }
        catch (Exception ex) { ShowToast($"{name} · 测试失败。{ex.Message}", ToastKind.Error); }
        finally { _testing = false; Refresh(); }
    }

    private void ShowToast(string message, ToastKind kind = ToastKind.Info)
    {
        if (TopLevel.GetTopLevel(this) is AssistantExtensionsWindow owner)
            owner.ShowExtensionToast(AssistantState.Compact(message, 280), kind);
    }

    private async void OnRemove(object? sender, RoutedEventArgs e)
    {
        if (Selected()?.Settings is not { } current) return;
        if (!await AssistantUiDialogs.ConfirmAsync(this, "移除 MCP 服务",
            $"移除「{current.Name}」后，助手将断开连接并移除此服务的配置和在本机保存的 Token。", "移除服务")) return;
        try
        {
            await _mcp.RemoveAsync(current.Id);
            if (Selected()?.Settings.Id == current.Id) SetSelection(null);
            ShowToast($"已移除 MCP 服务 · {current.Name}", ToastKind.Success);
        }
        catch (Exception ex) { ShowToast(ex.Message, ToastKind.Error); }
    }

    private async void OnSetToken(object? sender, RoutedEventArgs e)
    {
        if (_testing || Selected()?.Settings is not { Transport: McpTransport.StreamableHttp } current) return;
        try
        {
            var decision = await AssistantUiDialogs.PromptMcpTokenAsync(this, current.Name, current.Address, required: true, importing: false);
            if (decision is { Confirmed: true, Token: { } token })
                await TestWithToastAsync(current.Name, async () => await _mcp.SaveTokenAndTestAsync(current, token));
        }
        catch (Exception ex) { ShowToast(ex.Message, ToastKind.Error); }
    }

    private async void OnAllowResources(object? sender, RoutedEventArgs e)
    {
        if (_updating || Selected()?.Settings is not { } current) return;
        try { await _mcp.SaveAsync(current with { AllowResources = AllowResources.IsChecked == true }); }
        catch (Exception ex)
        {
            Refresh();
            await AssistantUiDialogs.ShowMessageAsync(this, "无法更新 MCP 资料权限", ex.Message);
        }
    }

}
