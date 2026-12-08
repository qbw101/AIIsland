using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

internal sealed record AssistantScreenshotSelection(PixelRect Area, string Source, nint WindowHandle = 0)
{
    internal static AssistantScreenshotSelection ForWindow(ScreenshotWindow window, PixelRect desktop) =>
        new(window.Area.Intersect(desktop), $"窗口可见区域 · {window.Title}", window.Handle);

    internal static async Task<AssistantScreenshotSelection?> SelectAsync(Screens screens, CancellationToken ct)
    {
        var monitors = screens.All.DistinctBy(s => s.Bounds).ToArray();
        if (monitors.Length == 0) throw new InvalidOperationException("找不到可截图的显示器。");
        var completion = new TaskCompletionSource<AssistantScreenshotSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlays = new List<Window>();
        var surfaces = new List<SelectionSurface>();
        var cursor = WindowsAssistantScreenshot.CursorPosition();
        var current = monitors.FirstOrDefault(s => s.Bounds.Contains(cursor)) ?? monitors[0];
        var virtualBounds = DesktopBounds(monitors.Select(s => s.Bounds));
        var choices = WindowsAssistantScreenshot.VisibleWindows();
        var labels = new List<TextBlock>();
        var windowButtons = new List<Button>();
        var windowMode = false;
        IPointer? pointer = null;
        PixelPoint start = default;
        void Cancel(object? sender, EventArgs e) => completion.TrySetResult(null);
        screens.Changed += Cancel;
        using var cancel = ct.Register(() => completion.TrySetCanceled(ct));
        try
        {
            Window? active = null;
            for (var index = 0; index < monitors.Length; index++)
            {
                var monitor = monitors[index];
                var area = monitor.Bounds;
                var displayName = $"显示器 {index + 1}";
                var surface = new SelectionSurface(area, monitor.Scaling);
                var window = new Window
                {
                    Title = "AIIsland 截图", Position = area.Position,
                    Width = area.Width / monitor.Scaling, Height = area.Height / monitor.Scaling,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    SystemDecorations = SystemDecorations.None, CanResize = false,
                    ShowActivated = false, ShowInTaskbar = false, Topmost = true,
                    Background = Brushes.Transparent, TransparencyLevelHint = [WindowTransparencyLevel.Transparent]
                };
                overlays.Add(window);
                surfaces.Add(surface);
                window.Closed += Cancel;
                window.KeyDown += (_, e) => { if (e.Key == Key.Escape) completion.TrySetResult(null); };
                surface.PointerPressed += (_, e) =>
                {
                    if (pointer != null || !e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
                    start = surface.PointToScreen(e.GetPosition(surface));
                    if (windowMode)
                    {
                        if (choices.FirstOrDefault(choice => choice.Area.Contains(start)) is { } choice)
                            completion.TrySetResult(ForWindow(choice, virtualBounds));
                        e.Handled = true;
                        return;
                    }
                    pointer = e.Pointer;
                    e.Pointer.Capture(surface);
                    e.Handled = true;
                };
                surface.PointerMoved += (_, e) =>
                {
                    var point = surface.PointToScreen(e.GetPosition(surface));
                    if (windowMode)
                    {
                        var choice = choices.FirstOrDefault(choice => choice.Area.Contains(point));
                        foreach (var item in surfaces) item.DrawSelection(choice?.Area);
                        return;
                    }
                    if (e.Pointer != pointer) return;
                    var region = FromPoints(start, point).Intersect(virtualBounds);
                    foreach (var item in surfaces) item.DrawSelection(region);
                };
                surface.PointerReleased += (_, e) =>
                {
                    if (e.Pointer != pointer) return;
                    var region = FromPoints(start, surface.PointToScreen(e.GetPosition(surface))).Intersect(virtualBounds);
                    pointer = null;
                    e.Pointer.Capture(null);
                    e.Handled = true;
                    if (region.Width > 0 && region.Height > 0)
                        completion.TrySetResult(new(region, "区域截图"));
                    else foreach (var item in surfaces) item.DrawSelection(null);
                };
                surface.PointerCaptureLost += (_, _) =>
                {
                    pointer = null;
                    foreach (var item in surfaces) item.DrawSelection(null);
                };
                var screen = new Button { Content = "截取此显示器" };
                screen.Click += (_, _) => completion.TrySetResult(new(area, displayName));
                var modeButton = new Button { Content = "选择窗口", IsEnabled = choices.Count > 0 };
                var label = new TextBlock { Text = "拖动框选截图区域", VerticalAlignment = VerticalAlignment.Center };
                windowButtons.Add(modeButton);
                labels.Add(label);
                modeButton.Click += (_, _) =>
                {
                    windowMode = !windowMode;
                    foreach (var item in surfaces) item.DrawSelection(null);
                    foreach (var item in labels) item.Text = windowMode ? "点击窗口截取可见区域" : "拖动框选截图区域";
                    foreach (var item in windowButtons) item.Content = windowMode ? "框选区域" : "选择窗口";
                };
                var close = new Button { Content = "取消" };
                close.Click += Cancel;
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                actions.Children.Add(label);
                actions.Children.Add(modeButton);
                actions.Children.Add(screen);
                actions.Children.Add(close);
                var toolbar = new Border
                {
                    Child = actions, Padding = new Thickness(12, 6), Margin = new Thickness(12),
                    CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top
                };
                toolbar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("SolidBackgroundFillColorBaseBrush"));
                toolbar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("ControlStrokeColorDefaultBrush"));
                window.Content = new Grid { Children = { surface, toolbar } };
                window.Show();
                if (ReferenceEquals(monitor, current)) active = window;
            }
            active?.Activate();
            return await completion.Task;
        }
        finally
        {
            screens.Changed -= Cancel;
            foreach (var window in overlays)
            {
                window.Closed -= Cancel;
                if (window.TryGetPlatformHandle() != null) window.Close();
            }
        }
    }

    internal static PixelRect FromPoints(PixelPoint start, PixelPoint end) => new(
        Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));

    internal static PixelRect DesktopBounds(IEnumerable<PixelRect> screens) => screens.Aggregate((a, b) =>
        FromPoints(new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new(Math.Max(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom))));

    private sealed class SelectionSurface(PixelRect display, double scale) : Control
    {
        private static readonly IBrush Shade = new SolidColorBrush(Color.FromArgb(100, 0, 0, 0));
        // Keep the hole hit-testable while showing the selected desktop pixels underneath.
        private static readonly IBrush Clear = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        private static readonly Pen Outline = new(Brushes.White, 1);
        private PixelRect? _region;

        internal void DrawSelection(PixelRect? region)
        {
            _region = region;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            var canvas = new Rect(Bounds.Size);
            if (_region is not { } region || region.Intersect(display) is not { Width: > 0, Height: > 0 })
            {
                context.FillRectangle(Shade, canvas);
                return;
            }
            var selected = new Rect((region.X - display.X) / scale, (region.Y - display.Y) / scale,
                region.Width / scale, region.Height / scale);
            var cutout = selected.Intersect(canvas);
            context.FillRectangle(Shade, new Rect(0, 0, canvas.Width, cutout.Top));
            context.FillRectangle(Shade, new Rect(0, cutout.Bottom, canvas.Width, canvas.Bottom - cutout.Bottom));
            context.FillRectangle(Shade, new Rect(0, cutout.Top, cutout.Left, cutout.Height));
            context.FillRectangle(Shade, new Rect(cutout.Right, cutout.Top, canvas.Right - cutout.Right, cutout.Height));
            context.FillRectangle(Clear, cutout);
            context.DrawRectangle(Outline, selected);
        }
    }
}
