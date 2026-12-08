using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

/// <summary>Separate non-transparent drop surface; never changes ClassIsland's click-through mode.</summary>
public sealed class AssistantDropWindow : Window
{
    private static AssistantDropWindow? _instance;
    internal static AssistantDropWindow? VisibleWindow => _instance is { IsVisible: true } window ? window : null;
    private static WeakReference<Control>? _islandAnchor;
    private bool _receiving;
    private bool _picking;
    private bool _desktop;
    private readonly Func<Task> _pickFiles;
    private readonly AssistantHostAppearance _appearance;

    public AssistantDropWindow()
    {
        Title = "AIIsland · 文件投递";
        Width = 340; Height = 250; MinWidth = 300; MinHeight = 230;
        CanResize = false; Topmost = true; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this.Bind(BackgroundProperty, new DynamicResourceExtension("SolidBackgroundFillColorBaseBrush"));
        this.Bind(ForegroundProperty, new DynamicResourceExtension("TextFillColorPrimaryBrush"));
        this.Bind(FontFamilyProperty, new DynamicResourceExtension("AppFont"));
        Styles.Add(new StyleInclude(new Uri("avares://ClassIsland.AISmartClass/"))
            { Source = new Uri("avares://ClassIsland.AISmartClass/Styles/AssistantUiStyles.axaml") });
        _appearance = new AssistantHostAppearance(this);
        var hint = new TextBlock { Text = "拖入文件，自动加入助手附件", FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center };
        var description = new TextBlock
        {
            Text = "上传后岛上显示「文件已上传」\n可用录音快捷键说话下发，或用取消任务快捷键清除附件。",
            FontSize = 12, MaxWidth = 264, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            TextAlignment = Avalonia.Media.TextAlignment.Center
        };
        var choose = new Button { Content = "选择文件", HorizontalAlignment = HorizontalAlignment.Center };
        _pickFiles = async () =>
        {
            if (_picking || _receiving || !Plugin.Assistant.State.CanStart) return;
            _picking = true;
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "添加 Agent 附件", AllowMultiple = true,
                    FileTypeFilter = [new("支持的附件") { Patterns = ["*.txt", "*.md", "*.csv", "*.json", "*.xml", "*.yaml", "*.yml", "*.log", "*.cs", "*.js", "*.ts", "*.py", "*.pdf", "*.docx", "*.xlsx", "*.pptx", "*.png", "*.jpg", "*.jpeg", "*.webp"] }, FilePickerFileTypes.All]
                });
                var paths = files.Select(f => f.TryGetLocalPath()).Where(p => p != null).Cast<string>().ToArray();
                if (IsVisible && paths.Length > 0) await ReceiveAsync(paths, hint, description);
            }
            catch { hint.Text = "无法打开文件选择器，请尝试拖入文件"; }
            finally { _picking = false; }
        };
        choose.Click += async (_, _) => await _pickFiles();
        var panel = new StackPanel { Spacing = 14, Margin = new Thickness(18), VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(hint); panel.Children.Add(description); panel.Children.Add(choose);
        var surface = new Border { Child = panel, Padding = new Thickness(4), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(2), Margin = new Thickness(8) };
        surface.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("ControlStrokeColorDefaultBrush"));
        Content = surface;
        AssistantFileDrop.Attach(this, () => !_receiving && Plugin.Assistant.State.CanStart,
            paths => _ = ReceiveAsync(paths, hint, description), hovering =>
        {
            surface.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(hovering ? "AccentFillColorDefaultBrush" : "ControlStrokeColorDefaultBrush"));
            if (!_receiving) hint.Text = hovering ? "松开以加入附件" : "拖入文件，自动加入助手附件";
        });
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => { _appearance.Dispose(); if (ReferenceEquals(_instance, this)) _instance = null; };
    }

    private async Task ReceiveAsync(IReadOnlyList<string> paths, TextBlock hint, TextBlock description)
    {
        _receiving = true;
        hint.Text = "正在导入附件…";
        description.Text = "支持文本、代码、PDF、DOCX、XLSX、PPTX 与常见图片";
        try
        {
            var result = await IslandAssistantWindow.ReceiveFilesAsync(paths.ToArray());
            if (result.Added > 0)
            {
                hint.Text = $"文件已上传（{result.Added} 个）";
                description.Text = SkippedLine(result.Skipped)
                    + (result.Errors.Count > 0 ? ErrorLine(result.Errors) + "\n" : "")
                    + (_desktop ? "单击桌面圆钮开始录音，附件随确认后的消息发送" : "使用录音快捷键说话下发，或使用取消任务快捷键清除附件。");
            }
            else if (result.Errors.Count > 0)
            {
                hint.Text = "没有新增附件";
                description.Text = ErrorLine(result.Errors);
            }
            else if (result.Skipped.Count > 0)
            {
                // 只是类型不支持，不是错误：说明跳过数量与可用类型即可。
                hint.Text = "暂不支持该文件类型";
                description.Text = SkippedLine(result.Skipped) + "可上传文本、代码、PDF、Office 文档或图片";
            }
            else hint.Text = "没有新增附件";
        }
        catch (Exception ex)
        {
            hint.Text = "导入失败";
            description.Text = ex is InvalidOperationException ? ex.Message : "请检查文件是否损坏、加密或被占用后重试";
        }
        finally { _receiving = false; }
    }

    private static string SkippedLine(IReadOnlyList<string> skipped)
        => skipped.Count == 0 ? "" : $"已跳过 {skipped.Count} 个不支持的文件：{ShortNames(skipped)}\n";

    private static string ErrorLine(IReadOnlyList<string> errors)
        => errors.Count == 0 ? "" : errors[0] + (errors.Count > 1 ? $"\n另有 {errors.Count - 1} 个失败" : "");

    private static string ShortNames(IReadOnlyList<string> names)
        => string.Join("、", names.Take(2)) + (names.Count > 2 ? " 等" : "");

    public static void Open() => Open(null);

    internal static void OpenFromDesktop(Control anchor)
    {
        Open(anchor);
        if (_instance is { } window) _ = window._pickFiles();
    }

    private static void Open(Control? desktopAnchor)
    {
        if (_instance == null)
        {
            _instance = new AssistantDropWindow();
            Control? anchor = desktopAnchor;
            if (anchor == null) _islandAnchor?.TryGetTarget(out anchor);
            if (anchor is { IsEffectivelyVisible: true } && anchor.GetVisualRoot() != null)
            {
                try
                {
                    var position = anchor.PointToScreen(new Point(0, anchor.Bounds.Height + 8));
                    var area = (_instance.Screens.ScreenFromPoint(position) ?? _instance.Screens.Primary)?.WorkingArea;
                    var scale = TopLevel.GetTopLevel(anchor)?.RenderScaling ?? 1;
                    if (area is { } bounds)
                    {
                        var height = (int)Math.Ceiling(_instance.Height * scale);
                        var y = desktopAnchor != null && position.Y + height > bounds.Bottom
                            ? anchor.PointToScreen(new Point(0, -8)).Y - height : position.Y;
                        position = new PixelPoint(
                            Math.Clamp(position.X, bounds.X, Math.Max(bounds.X, bounds.Right - (int)(_instance.Width * scale))),
                            Math.Clamp(y, bounds.Y, Math.Max(bounds.Y, bounds.Bottom - height)));
                    }
                    _instance.WindowStartupLocation = WindowStartupLocation.Manual;
                    _instance.Position = position;
                }
                catch { /* Center-screen positioning remains available if the host is moving. */ }
            }
            _instance.Show();
        }
        _instance._desktop = desktopAnchor != null;
        _instance.Activate();
    }
    internal static void SetIslandAnchor(Control control) => _islandAnchor = new(control);
    internal static void CloseFromDesktop()
    {
        if (_instance is { _desktop: true, _receiving: false, _picking: false } window) window.Close();
    }
    internal static void CloseCurrent() => _instance?.Close();
}
