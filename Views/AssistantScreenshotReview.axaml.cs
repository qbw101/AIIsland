using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using ClassIsland.AISmartClass.Services.Assistant;
using SkiaSharp;

namespace ClassIsland.AISmartClass.Views;

public partial class AssistantScreenshotReview : Window
{
    internal enum Result { Cancel, Retake, Add }
    private enum EditMode { None, Crop, Mask, Mark }
    private EditMode _mode;
    private IPointer? _pointer;
    private Point _start;
    private Bitmap? _preview;
    internal AssistantScreenshot Screenshot { get; private set; } = null!;

    public AssistantScreenshotReview()
    {
        InitializeComponent();
        PreviewSurface.PointerPressed += BeginSelection;
        PreviewSurface.PointerMoved += MoveSelection;
        PreviewSurface.PointerReleased += EndSelection;
        PreviewSurface.PointerCaptureLost += (_, _) => ClearSelection();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_mode == EditMode.None) Close(Result.Cancel);
            else SetMode(EditMode.None);
            e.Handled = true;
        };
        Closed += (_, _) => { PreviewImage.Source = null; _preview?.Dispose(); };
    }

    internal AssistantScreenshotReview(AssistantScreenshot screenshot) : this() => ShowScreenshot(screenshot);

    private void ShowScreenshot(AssistantScreenshot screenshot)
    {
        using var stream = new MemoryStream(screenshot.Png, writable: false);
        var image = new Bitmap(stream);
        PreviewImage.Source = image;
        _preview?.Dispose();
        _preview = image;
        Screenshot = screenshot;
        CaptureInfo.Text = screenshot.Info.Description;
        ToolTip.SetTip(CaptureInfo, CaptureInfo.Text);
    }

    private void OnCrop(object? sender, RoutedEventArgs e) => SetMode(EditMode.Crop);
    private void OnMask(object? sender, RoutedEventArgs e) => SetMode(EditMode.Mask);
    private void OnMark(object? sender, RoutedEventArgs e) => SetMode(EditMode.Mark);
    private void OnRetake(object? sender, RoutedEventArgs e) => Close(Result.Retake);
    private void OnCancel(object? sender, RoutedEventArgs e) => Close(Result.Cancel);
    private void OnAdd(object? sender, RoutedEventArgs e) => Close(Result.Add);

    private void SetMode(EditMode mode)
    {
        _pointer?.Capture(null);
        ClearSelection();
        _mode = mode;
        PreviewSurface.Cursor = mode == EditMode.None ? Cursor.Default : new Cursor(StandardCursorType.Cross);
        EditHint.IsVisible = mode != EditMode.None;
        EditHint.Text = mode switch
        {
            EditMode.Crop => "拖动选择要保留的区域",
            EditMode.Mask => "拖动选择要用实色遮挡的区域",
            EditMode.Mark => "拖动绘制矩形标注",
            _ => ""
        };
    }

    private Rect ImageBounds()
    {
        if (_preview == null) return default;
        var size = _preview.PixelSize;
        var canvas = PreviewSurface.Bounds.Size;
        var scale = Math.Min(canvas.Width / size.Width, canvas.Height / size.Height);
        var width = size.Width * scale;
        var height = size.Height * scale;
        return new((canvas.Width - width) / 2, (canvas.Height - height) / 2, width, height);
    }

    private void BeginSelection(object? sender, PointerPressedEventArgs e)
    {
        if (_mode == EditMode.None || _pointer != null || !e.GetCurrentPoint(PreviewSurface).Properties.IsLeftButtonPressed) return;
        _start = e.GetPosition(PreviewSurface);
        if (!ImageBounds().Contains(_start)) return;
        _pointer = e.Pointer;
        e.Pointer.Capture(PreviewSurface);
        e.Handled = true;
    }

    private void MoveSelection(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _pointer) return;
        var rect = new Rect(_start, e.GetPosition(PreviewSurface)).Normalize().Intersect(ImageBounds());
        Canvas.SetLeft(Selection, rect.X);
        Canvas.SetTop(Selection, rect.Y);
        Selection.Width = rect.Width;
        Selection.Height = rect.Height;
        Selection.IsVisible = true;
    }

    private void EndSelection(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _pointer || _preview == null) return;
        var imageBounds = ImageBounds();
        var rect = new Rect(_start, e.GetPosition(PreviewSurface)).Normalize().Intersect(imageBounds);
        e.Pointer.Capture(null);
        ClearSelection();
        e.Handled = true;
        if (rect.Width <= 0 || rect.Height <= 0 || imageBounds.Width <= 0) return;
        var scale = _preview.PixelSize.Width / imageBounds.Width;
        var pixels = new SKRectI(
            (int)Math.Floor((rect.Left - imageBounds.Left) * scale),
            (int)Math.Floor((rect.Top - imageBounds.Top) * scale),
            Math.Min(_preview.PixelSize.Width, (int)Math.Ceiling((rect.Right - imageBounds.Left) * scale)),
            Math.Min(_preview.PixelSize.Height, (int)Math.Ceiling((rect.Bottom - imageBounds.Top) * scale)));
        try
        {
            ApplyEdit(pixels);
            SetMode(EditMode.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            EditHint.Text = "无法修改此截图，可重新选择区域或重新截图。";
        }
    }

    private void ApplyEdit(SKRectI rect)
    {
        using var original = SKBitmap.Decode(Screenshot.Png) ??
            throw new InvalidOperationException("无法读取截图。");
        using var subset = new SKBitmap();
        if (_mode == EditMode.Crop && !original.ExtractSubset(subset, rect))
            throw new InvalidOperationException("截图裁剪失败。");
        if (_mode is EditMode.Mask or EditMode.Mark)
        {
            using var canvas = new SKCanvas(original);
            using var paint = new SKPaint
            {
                Style = _mode == EditMode.Mask ? SKPaintStyle.Fill : SKPaintStyle.Stroke,
                Color = _mode == EditMode.Mask ? SKColors.Black : new SKColor(220, 30, 30),
                StrokeWidth = Math.Max(2, original.Width / 320f),
                IsAntialias = _mode == EditMode.Mark
            };
            canvas.DrawRect(rect, paint);
            canvas.Flush();
        }
        var image = _mode == EditMode.Crop ? subset : original;
        using var data = image.Encode(SKEncodedImageFormat.Png, 100) ??
            throw new InvalidOperationException("截图编码失败。");
        ShowScreenshot(new(data.ToArray(), Screenshot.Info with { Width = image.Width, Height = image.Height }));
    }

    private void ClearSelection()
    {
        _pointer = null;
        Selection.IsVisible = false;
    }
}
