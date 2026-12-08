using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>Shows the whole pending transcript in one line, without a scrollbar or island buttons.</summary>
public sealed class AssistantTranscriptLine : ScrollViewer
{
    protected override Type StyleKeyOverride => typeof(ScrollViewer);
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<AssistantTranscriptLine, string?>(nameof(Text));
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.NoWrap };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private DateTimeOffset _lastTick, _resumeAt;
    private bool _attached, _atEnd;

    public AssistantTranscriptLine()
    {
        Content = _text;
        Padding = new Thickness(0);
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        _timer.Tick += (_, _) => Tick();
        ScrollChanged += (_, _) => RefreshTimer();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            _text.Text = Text;
            Offset = default;
            _atEnd = false;
            _resumeAt = DateTimeOffset.UtcNow.AddSeconds(1.5);
        }
        if (change.Property == TextProperty || change.Property == IsVisibleProperty) RefreshTimer();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _resumeAt = DateTimeOffset.UtcNow.AddSeconds(1.5);
        RefreshTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void RefreshTimer()
    {
        var overflow = Extent.Width - Viewport.Width;
        if (!_attached || !IsVisible || overflow <= 1) { _timer.Stop(); return; }
        if (_timer.IsEnabled) return;
        _lastTick = DateTimeOffset.UtcNow;
        _timer.Start();
    }

    private void Tick()
    {
        var now = DateTimeOffset.UtcNow;
        var elapsed = Math.Clamp((now - _lastTick).TotalSeconds, 0, .1);
        _lastTick = now;
        if (!IsEffectivelyVisible || now < _resumeAt) return;
        if (_atEnd)
        {
            Offset = default;
            _atEnd = false;
            _resumeAt = now.AddSeconds(1.5);
            return;
        }
        var end = Math.Max(0, Extent.Width - Viewport.Width);
        Offset = new Vector(Math.Min(end, Offset.X + elapsed * 35), 0);
        if (Offset.X >= end)
        {
            _atEnd = true;
            _resumeAt = now.AddSeconds(1.5);
        }
    }
}
