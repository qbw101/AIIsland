using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>Native loading artwork, available before the browser or its document exists.</summary>
public sealed class AssistantLoadingAnimation : Control
{
    private Bitmap? _atlas;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly Stopwatch _elapsed = new();
    private int[] _durations = [];
    private int _frameSize, _columns, _frame;

    public AssistantLoadingAnimation()
    {
        Width = Height = 160;
        IsHitTestVisible = false;
        _timer.Tick += (_, _) =>
        {
            if (!IsEffectivelyVisible) { Stop(); return; }
            var frame = 0;
            if (AssistantAppearance.Animate && _durations.Length > 0)
            {
                var position = _elapsed.ElapsedMilliseconds % _durations.Sum();
                while (frame < _durations.Length - 1 && (position -= _durations[frame]) >= 0) frame++;
            }
            if (_frame == frame) return;
            _frame = frame; InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (IsEffectivelyVisible) Start();
    }

    private void LoadArtwork()
    {
        if (_atlas != null) return;
        using var metadata = AssetLoader.Open(new Uri("avares://ClassIsland.AISmartClass/Assets/AssistantLoading/animation.json"));
        using var json = JsonDocument.Parse(metadata);
        _frameSize = json.RootElement.GetProperty("frameSize").GetInt32();
        _columns = json.RootElement.GetProperty("columns").GetInt32();
        _durations = json.RootElement.GetProperty("durations").EnumerateArray().Select(v => v.GetInt32()).ToArray();
        using var image = AssetLoader.Open(new Uri("avares://ClassIsland.AISmartClass/Assets/AssistantLoading/ganyu-loading.webp"));
        _atlas = new Bitmap(image);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Stop(); _atlas?.Dispose(); _atlas = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        if (IsEffectivelyVisible && this.GetVisualRoot() != null) Start(); else Stop();
    }

    private void Start() { LoadArtwork(); _frame = 0; _elapsed.Restart(); _timer.Start(); InvalidateVisual(); }
    private void Stop() { _timer.Stop(); _elapsed.Stop(); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_atlas == null) return;
        var size = Math.Min(Bounds.Width, Bounds.Height);
        context.DrawImage(_atlas, new Rect((_frame % _columns) * _frameSize, (_frame / _columns) * _frameSize, _frameSize, _frameSize),
            new Rect((Bounds.Width - size) / 2, (Bounds.Height - size) / 2, size, size));
    }
}
