using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.AISmartClass.Services.Assistant;
using ClassIsland.AISmartClass.Views;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>Owns one WebView, the native fallback and the host appearance bridge.</summary>
public sealed class AssistantConversationView : ContentControl
{
    private readonly Grid _layout = new() { ClipToBounds = true };
    private readonly AssistantLoadingAnimation _loadingArtwork = new() { IsVisible = false };
    private readonly StackPanel _loadingPanel;
    private readonly DispatcherTimer _loadingTimeout;
    private readonly ScrollViewer _fallbackScroll = new();
    private readonly StackPanel _fallback = new() { Spacing = 16 };
    private readonly HashSet<AssistantMessage> _observed = [];
    private readonly Dictionary<string, (string Text, string Html, string Reasoning, string ReasoningHtml)> _renderCache = [];
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _appearanceTimer;
    private AssistantWebView? _web;
    private AssistantWindowModel? _model;
    private string _session = "", _lastTheme = "", _lastMessages = "";
    private string? _fontSource;
    private bool _failed;
    private string? _rendererError;
    private bool _messagesDirty = true;
    private bool _loading;
    private bool _browserSuspended;
    private bool _canRegenerate;
    public AssistantConversationView()
    {
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        _fallbackScroll.Content = _fallback;
        _layout.Children.Add(_fallbackScroll);
        var loadingText = new TextBlock { Text = "正在打开岛上助手…", Opacity = .72, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        _loadingPanel = new StackPanel
        {
            Spacing = 8, IsVisible = false,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children = { _loadingArtwork, loadingText }
        };
        Avalonia.Automation.AutomationProperties.SetName(_loadingPanel, "正在加载岛上助手");
        _layout.Children.Add(_loadingPanel);
        Content = _layout;
        _loadingTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _loadingTimeout.Tick += (_, _) => ShowFallback(new TimeoutException("回答渲染器启动超时。"));
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, _) => Flush());
        _timer.Stop();
        // The host animation switches are static interface properties, without a change event.
        _appearanceTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => SendTheme());
        _appearanceTimer.Stop();
        AttachedToVisualTree += (_, _) =>
        {
            ResourcesChanged += OnResourcesChanged;
            _appearanceTimer.Start();
            EnsureWebView(); Schedule();
            if (_web != null && !_web.IsReady) SetLoading(true);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            ResourcesChanged -= OnResourcesChanged;
            _timer.Stop(); _appearanceTimer.Stop(); _loadingTimeout.Stop();
            _loadingArtwork.IsVisible = false;
        };
        ActualThemeVariantChanged += (_, _) => SendTheme();
        DataContextChanged += (_, _) => BindModel(DataContext as AssistantWindowModel);
    }

    private void EnsureWebView()
    {
        if (_web != null || _failed || !IsEffectivelyVisible || !OperatingSystem.IsWindows()
            || TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.HandleDescriptor != "HWND") return;
        // Keep a minimal visible viewport: WebView2 suspends paint callbacks at zero size.
        // Expand only after the document has painted its first themed message snapshot.
        _web = new AssistantWebView
        {
            Html = CreateShell(), Width = 1, Height = 1,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
        };
        SetLoading(true);
        _web.Ready += () => { _fallbackScroll.IsVisible = false; _fontSource = null; _lastMessages = _lastTheme = ""; _messagesDirty = true; Flush(); };
        _web.Failed += ex => Dispatcher.UIThread.Post(() => ShowFallback(ex));
        _web.Message += OnWebMessage;
        _web.FocusExited += () => (TopLevel.GetTopLevel(this) as IslandAssistantWindow)?.FocusComposer();
        _web.FilesDropped += paths => { if (TopLevel.GetTopLevel(this) is IslandAssistantWindow window) _ = window.AddFilesAsync(paths); };
        _layout.Children.Insert(1, _web);
    }

    private void BindModel(AssistantWindowModel? model)
    {
        if (ReferenceEquals(model, _model)) return;
        if (_model != null)
        {
            _model.Messages.CollectionChanged -= OnCollectionChanged;
            _model.PropertyChanged -= OnModelChanged;
            _model.Presentation.PropertyChanged -= OnPresentationChanged;
        }
        foreach (var m in _observed) m.PropertyChanged -= OnMessageChanged;
        _observed.Clear(); _model = model;
        if (_model != null)
        {
            _model.Messages.CollectionChanged += OnCollectionChanged;
            _model.PropertyChanged += OnModelChanged;
            _model.Presentation.PropertyChanged += OnPresentationChanged;
            SetCanRegenerate(_model.Presentation.State.CanRegenerate);
        }
        ObserveMessages(); Schedule();
    }

    private void OnPresentationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AssistantPresentation.State))
            SetCanRegenerate(_model?.Presentation.State.CanRegenerate == true);
    }

    private void ObserveMessages()
    {
        var messages = _model?.Messages.ToHashSet() ?? [];
        foreach (var m in _observed.Except(messages).ToArray()) { m.PropertyChanged -= OnMessageChanged; _observed.Remove(m); }
        foreach (var m in messages.Except(_observed)) { m.PropertyChanged += OnMessageChanged; _observed.Add(m); }
        var ids = messages.Select(m => m.Id).ToHashSet();
        foreach (var id in _renderCache.Keys.Where(id => !ids.Contains(id)).ToArray()) _renderCache.Remove(id);
    }
    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) { ObserveMessages(); Schedule(); }
    private void OnMessageChanged(object? sender, PropertyChangedEventArgs e) => Schedule();
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AssistantWindowModel.CanAddAttachments)) Schedule();
    }
    private void OnResourcesChanged(object? sender, ResourcesChangedEventArgs e) => SendTheme();
    private void Schedule() { _messagesDirty = true; if (this.GetVisualRoot() != null && !_timer.IsEnabled) _timer.Start(); }

    public void SetSession(Guid? id)
    {
        var value = id?.ToString() ?? "";
        if (_session == value) return;
        _session = value; _lastMessages = ""; Schedule();
    }

    /// <summary>只有最后一条助手回答显示“重新生成”，由窗口在状态变化时同步。</summary>
    public void SetCanRegenerate(bool value)
    {
        if (_canRegenerate == value) return;
        _canRegenerate = value;
        Schedule();
    }
    public void ScrollToEnd()
    {
        if (_web?.IsReady == true) _web.Send("{\"type\":\"end\"}");
        else _fallbackScroll.ScrollToEnd();
    }

    internal void SuspendBrowser(bool suspend)
    {
        _browserSuspended = suspend;
        if (_web != null) _web.IsVisible = !suspend;
    }

    private void SetLoading(bool loading)
    {
        _loading = loading;
        _loadingPanel.IsVisible = loading;
        _loadingArtwork.IsVisible = loading;
        _fallbackScroll.IsVisible = !loading && _web?.IsReady != true;
        if (loading) _loadingTimeout.Start(); else _loadingTimeout.Stop();
        if (_web != null)
        {
            _web.Width = _web.Height = loading ? 1 : double.NaN;
            _web.HorizontalAlignment = loading ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Stretch;
            _web.VerticalAlignment = loading ? Avalonia.Layout.VerticalAlignment.Top : Avalonia.Layout.VerticalAlignment.Stretch;
            _web.IsVisible = !_browserSuspended;
        }
    }
    private void Flush()
    {
        _timer.Stop();
        if (!_messagesDirty) { SendTheme(); return; }
        _messagesDirty = false;
        try
        {
            if (_web?.IsReady == true)
            {
                SendTheme();
                if (_web?.IsReady != true) return;
                var lastAssistantId = _model?.Messages.LastOrDefault(m => !m.IsUser)?.Id;
                var messages = _model?.Messages.Select(m =>
                {
                    _renderCache.TryGetValue(m.Id, out var cached);
                    var reasoning = m.HasReasoning ? m.Details.Reasoning : "";
                    var html = m.IsUser ? "" : cached.Text == m.Text ? cached.Html : AssistantMarkdown.Render(m.Text);
                    var reasoningHtml = cached.Reasoning == reasoning ? cached.ReasoningHtml : AssistantMarkdown.Render(reasoning);
                    _renderCache[m.Id] = (m.Text, html, reasoning, reasoningHtml);
                    return new { id = m.Id, isUser = m.IsUser, time = m.TimeLabel, text = m.Text, html, reasoning = reasoningHtml,
                        search = m.HasSearchLog ? m.Details.SearchLog : "", error = m.Error ?? "",
                        changes = (m.Details.Changes ?? []).Select(change => new
                        {
                            title = change.Title, summary = change.Summary, before = change.Before,
                            after = change.After, path = change.Path
                        }), canRegenerate = !m.IsUser && m.Id == lastAssistantId && _canRegenerate,
                        canUpload = !m.IsUser && m.CanUpload };
                }).ToArray();
                var json = JsonSerializer.Serialize(new { type = "messages", session = _session, messages = messages ?? [], canAttach = _model?.CanAddAttachments == true });
                if (json != _lastMessages) { _web.Send(json); _lastMessages = json; }
            }
            else RenderFallback();
        }
        catch (Exception ex) { ShowFallback(ex); }
    }
    private void SendTheme()
    {
        if (_web?.IsReady != true) return;
        try
        {
            SendEmbeddedFonts();
            var json = JsonSerializer.Serialize(new { type = "theme", values = AssistantAppearance.Read(this, FontFamily, FontSize, FontWeight) });
            if (json == _lastTheme) return;
            _web.Send(json); _lastTheme = json;
        }
        catch (Exception ex) { ShowFallback(ex); }
    }

    private void SendEmbeddedFonts()
    {
        var specification = AssistantAppearance.FontSpecification(FontFamily);
        if (_web == null || _fontSource == specification) return;
        _fontSource = specification;
        var faces = new List<object>();
        foreach (Match match in Regex.Matches(_fontSource, @"(avares://[^,#]+/)#([^,]+)"))
        {
            var family = match.Groups[2].Value.Trim();
            var normalized = Regex.Replace(family, @"[^\p{L}\p{N}]", "").ToLowerInvariant();
            foreach (var uri in AssetLoader.GetAssets(new Uri(match.Groups[1].Value), null))
            {
                var name = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
                if (!name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Regex.Replace(name, @"[^\p{L}\p{N}]", "").ToLowerInvariant().StartsWith(normalized)) continue;
                var weight = name.Contains("Bold", StringComparison.OrdinalIgnoreCase) ? "700" : name.Contains("Medium", StringComparison.OrdinalIgnoreCase) ? "500"
                    : name.Contains("Light", StringComparison.OrdinalIgnoreCase) ? "300" : "400";
                faces.Add(new { family, url = _web.RegisterFont(uri), weight });
            }
        }
        _web.Send(JsonSerializer.Serialize(new { type = "fonts", faces }));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && _loadingPanel != null && this.GetVisualRoot() != null)
        {
            if (IsEffectivelyVisible)
            {
                EnsureWebView();
                if (_loading) { _loadingArtwork.IsVisible = true; _loadingTimeout.Start(); }
            }
            else
            {
                _loadingArtwork.IsVisible = false;
                _loadingTimeout.Stop();
            }
        }
        if (change.Property == FontFamilyProperty || change.Property == FontSizeProperty || change.Property == FontWeightProperty)
            SendTheme();
    }

    private void ShowFallback(Exception error)
    {
        _rendererError = error.ToString();
        System.Diagnostics.Trace.WriteLine($"AIIsland Markdown fallback: {_rendererError}");
        _failed = true;
        if (_web != null) { _layout.Children.Remove(_web); _web = null; }
        SetLoading(false);
        _fallbackScroll.IsVisible = true;
        RenderFallback();
        Toast()?.Show("回答渲染器暂不可用，已切换为文字显示。请检查 Microsoft Edge WebView2 Runtime。", ToastKind.Error);
    }

    private void RenderFallback()
    {
        _fallback.Children.Clear();
        var messages = _model?.Messages ?? [];
        var lastAssistant = messages.LastOrDefault(m => !m.IsUser);
        foreach (var message in messages)
        {
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(new TextBlock { Text = message.RoleLabel + " · " + message.TimeLabel, Opacity = .65 });
            if (message.HasReasoning) stack.Children.Add(new Expander { Header = "思考过程", Content = Text(message.Details.Reasoning) });
            if (message.HasSearchLog) stack.Children.Add(new Expander { Header = "工具过程", Content = Text(message.Details.SearchLog) });
            stack.Children.Add(Text(message.Text));
            foreach (var change in message.Details.Changes ?? [])
            {
                var card = new StackPanel { Spacing = 6 };
                card.Children.Add(new TextBlock { Text = change.Title, FontWeight = FontWeight.SemiBold });
                card.Children.Add(Text(change.Summary));
                if (change.Before != null)
                {
                    card.Children.Add(new TextBlock { Text = "修改前", Opacity = .7 });
                    card.Children.Add(Text(change.Before));
                }
                card.Children.Add(new TextBlock { Text = change.Before == null ? "保存内容" : "修改后", Opacity = .7 });
                card.Children.Add(Text(change.After));
                if (change.Path != null) card.Children.Add(Text(change.Path));
                var border = new Border
                {
                    Child = card, CornerRadius = new CornerRadius(10), Padding = new Thickness(12), BorderThickness = new Thickness(1)
                };
                border.Bind(Border.BackgroundProperty,
                    new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("CardBackgroundFillColorDefaultBrush"));
                border.Bind(Border.BorderBrushProperty,
                    new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("CardStrokeColorDefaultBrush"));
                stack.Children.Add(border);
            }
            if (!string.IsNullOrWhiteSpace(message.Error))
            {
                var error = Text(message.Error);
                error.FontSize = 12;
                error.Opacity = .85;
                error.Bind(TextBlock.ForegroundProperty,
                    new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemFillColorCriticalBrush"));
                stack.Children.Add(error);
            }
            if (!message.IsUser)
            {
                var actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
                var copy = new Button { Content = "复制回答", Classes = { "quiet" } };
                copy.Click += async (_, _) => await CopyAsync(message.Text);
                actions.Children.Add(copy);
                if (message.CanUpload)
                {
                    var upload = new Button { Content = "反馈", Classes = { "quiet" } };
                    upload.Click += async (_, _) =>
                    {
                        if (TopLevel.GetTopLevel(this) is IslandAssistantWindow window)
                            await window.UploadConversationAsync(message.Id);
                    };
                    actions.Children.Add(upload);
                }
                if (_canRegenerate && ReferenceEquals(message, lastAssistant))
                {
                    var regenerate = new Button
                    {
                        Content = new PathIcon { Data = Geometry.Parse(AssistantActionIcons.Regenerate), Width = 16, Height = 16 },
                        Classes = { "quiet", "icon-action" }
                    };
                    Avalonia.Automation.AutomationProperties.SetName(regenerate, "重新生成");
                    ToolTip.SetTip(regenerate, "重新生成");
                    regenerate.Click += (_, _) => (TopLevel.GetTopLevel(this) as IslandAssistantWindow)?.HandleConversationShortcut("regenerate");
                    actions.Children.Add(regenerate);
                }
                stack.Children.Add(actions);
            }
            _fallback.Children.Add(stack);
        }
        static SelectableTextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
    }

    private async void OnWebMessage(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var data = document.RootElement;
            switch (data.GetProperty("type").GetString())
            {
                case "rendered":
                    if (_loading && _web?.IsReady == true) SetLoading(false);
                    break;
                case "link":
                    if (AssistantMarkdown.TryGetWebUri(data.GetProperty("url").GetString(), out var uri))
                    {
                        var top = TopLevel.GetTopLevel(this);
                        if (top == null || !await top.Launcher.LaunchUriAsync(uri)) throw new InvalidOperationException("无法打开链接。");
                    }
                    break;
                case "copy-code": await CopyAsync(data.GetProperty("text").GetString() ?? ""); break;
                case "copy-message":
                    var id = data.GetProperty("id").GetString();
                    if (_model?.Messages.FirstOrDefault(m => m.Id == id) is { } message) await CopyAsync(message.Text);
                    break;
                case "upload-message":
                    if (TopLevel.GetTopLevel(this) is IslandAssistantWindow owner)
                        await owner.UploadConversationAsync(data.GetProperty("id").GetString());
                    break;
                case "shortcut":
                    (TopLevel.GetTopLevel(this) as IslandAssistantWindow)?.HandleConversationShortcut(data.GetProperty("action").GetString());
                    break;
                case "attachment-drop-unavailable":
                    Toast()?.Show($"此 WebView2 版本暂不支持文件拖入。请使用回形针、输入框拖放，或按 {AssistantHotkeyService.Label(AssistantShortcut.FileDrop)} 打开文件投递窗。", ToastKind.Info);
                    break;
            }
        }
        catch
        {
            Toast()?.Show("操作失败，请重试。", ToastKind.Error);
        }
    }
    private async Task CopyAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException("剪贴板不可用。");
        await clipboard.SetTextAsync(text);
        Toast()?.Show("已复制。", ToastKind.Success);
    }

    private ToastHostControl? Toast() => TopLevel.GetTopLevel(this)?.GetVisualDescendants().OfType<ToastHostControl>().FirstOrDefault();

    internal static string CreateShell()
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">"
            + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + $"<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; img-src 'none'; connect-src 'none'; font-src https://aiisland.local; form-action 'none'; base-uri 'none'\">"
            + "<style>" + ReadAsset("conversation.css") + "</style></head><body><main aria-label=\"对话记录\"></main>"
            + $"<script nonce=\"{nonce}\">" + ReadAsset("highlight.min.js") + "</script>"
            + $"<script nonce=\"{nonce}\">" + ReadAsset("conversation.js") + "</script></body></html>";
    }
    private static string ReadAsset(string name)
    {
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("ClassIsland.AISmartClass.Data.AssistantWeb." + name)
            ?? throw new InvalidOperationException("缺少回答渲染资源：" + name);
        using var reader = new StreamReader(source); return reader.ReadToEnd();
    }
}
