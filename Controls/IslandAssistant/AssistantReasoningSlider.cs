using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>Native Slider input/accessibility with an independently animated presentation.</summary>
public sealed class AssistantReasoningSlider : Slider
{
    private ReasoningSliderSurface? _surface;
    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _surface = e.NameScope.Find<ReasoningSliderSurface>("PART_Surface");
        if (_surface != null) _surface.Owner = this;
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == IsPointerOverProperty || change.Property == IsKeyboardFocusWithinProperty)
            _surface?.RefreshTarget();
    }
}

/// <summary>Paints a white circular thumb above the capsule fill and drifting particles.</summary>
public sealed class ReasoningSliderSurface : Control
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private DispatcherTimer? _timer;
    private readonly DispatcherTimer _appearanceTimer;
    private bool _animate = AssistantAppearance.Animate;
    private AssistantReasoningSlider? _owner;
    private double _shown, _from, _target, _valueAt, _hover, _hoverFrom, _hoverTo, _hoverAt, _maximum, _maxFrom, _maxTo, _maxAt;
    public double DisplayedValue => _shown;
    public double HoverAmount => _hover;
    public bool IsAnimationRunning => _timer?.IsEnabled == true;
    public AssistantReasoningSlider? Owner
    {
        get => _owner;
        set
        {
            _owner = value;
            _shown = _from = _target = value?.Value ?? 0;
            _maximum = _maxFrom = _maxTo = _target >= 4 ? 1 : 0;
            RefreshTarget();
        }
    }

    public ReasoningSliderSurface()
    {
        IsHitTestVisible = false;
        _appearanceTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) =>
        {
            var animate = AssistantAppearance.Animate;
            if (_animate == animate) return;
            _animate = animate; RefreshTarget();
        });
        _appearanceTimer.Stop();
        AttachedToVisualTree += (_, _) => { _appearanceTimer.Start(); RefreshTarget(); };
        DetachedFromVisualTree += (_, _) => { _timer?.Stop(); _appearanceTimer.Stop(); };
        ResourcesChanged += (_, _) => InvalidateVisual();
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public void RefreshTarget()
    {
        if (_owner == null) return;
        var now = _clock.Elapsed.TotalSeconds;
        if (_target != _owner.Value) { _from = _shown; _target = _owner.Value; _valueAt = now; }
        var hover = _owner.IsPointerOver || _owner.IsKeyboardFocusWithin ? 1d : 0;
        if (_hoverTo != hover) { _hoverFrom = _hover; _hoverTo = hover; _hoverAt = now; }
        var maximum = _target >= 4 ? 1d : 0;
        if (_maxTo != maximum) { _maxFrom = _maximum; _maxTo = maximum; _maxAt = now; }
        _animate = AssistantAppearance.Animate;
        if (!_animate)
        {
            _shown = _from = _target; _hover = _hoverFrom = _hoverTo; _maximum = _maxFrom = _maxTo;
            _timer?.Stop(); InvalidateVisual(); return;
        }
        if (this.GetVisualRoot() == null) return;
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => Advance());
        _timer.Start();
        InvalidateVisual();
    }

    private void Advance()
    {
        if (!IsEffectivelyVisible) { _timer?.Stop(); return; }
        var now = _animate ? _clock.Elapsed.TotalSeconds : 0;
        var position = Math.Clamp((now - _valueAt) / .24, 0, 1);
        _shown = _from + (_target - _from) * (1 - Math.Pow(1 - position, 3));
        // Hover uses a linear ramp in both directions, independent of value easing.
        _hover = _hoverFrom + (_hoverTo - _hoverFrom) * Math.Clamp((now - _hoverAt) / .16, 0, 1);
        var blend = Math.Clamp((now - _maxAt) / .28, 0, 1);
        _maximum = _maxFrom + (_maxTo - _maxFrom) * blend * blend * (3 - 2 * blend);
        InvalidateVisual();
        if (_maximum == 0 && Math.Abs(_shown - _target) < .0001 && Math.Abs(_hover - _hoverTo) < .0001)
            _timer?.Stop();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width - 16;
        if (width < 28) return;
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var midY = Bounds.Height / 2;
        var track = new Rect(8, midY - 12, width, 24);
        var now = _animate ? _clock.Elapsed.TotalSeconds : 0;
        var scale = 1 + .025 * _hover;
        using var transform = context.PushTransform(Matrix.CreateTranslation(-Bounds.Width / 2, -midY)
            * Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(Bounds.Width / 2, midY));
        var background = AssistantAppearance.Brush(this, "ControlStrongFillColorDefaultBrush", new SolidColorBrush(dark ? Colors.DimGray : Colors.LightGray));
        context.DrawRectangle(background, null, track, 12, 12);
        var centerX = 22 + (width - 28) * Math.Clamp(_shown / 4, 0, 1);
        var filled = new Rect(8, track.Y, Math.Max(14, centerX + 14 - 8), 24);
        var accent = AssistantAppearance.Color(this, "AccentFillColorDefaultBrush", Colors.DodgerBlue);
        var light = Color.FromRgb((byte)(accent.R + (255 - accent.R) * .3), (byte)(accent.G + (255 - accent.G) * .3), (byte)(accent.B + (255 - accent.B) * .3));
        var gradient = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new(accent, 0),
                new(light, .48 + .12 * Math.Sin(now * .8)),
                new(accent, 1)
            }
        };
        using (context.PushOpacity(.18 * _maximum))
            context.DrawRectangle(new SolidColorBrush(accent), null, track.Inflate(3), 15, 15);
        using (context.PushClip(new RoundedRect(track, 12)))
        {
            context.DrawRectangle(new SolidColorBrush(accent), null, filled, 12, 12);
            using (context.PushOpacity(_maximum))
            {
                context.DrawRectangle(gradient, null, filled, 12, 12);
                for (var i = 0; i < 18; i++)
                {
                    var x = 8 + ((i * .137 + now * (.025 + i % 3 * .008)) % 1) * width;
                    var y = midY + Math.Sin(now * (1 + i % 4 * .2) + i * 2.1) * (5 + i % 4);
                    var radius = i % 4 == 0 ? 1.5 : .8;
                    using (context.PushOpacity(.35 + .55 * (.5 + .5 * Math.Sin(now * 1.9 + i))))
                        context.DrawEllipse(Brushes.White, null, new Point(x, y), radius, radius);
                }
            }
            for (var i = 0; i <= 4; i++)
            {
                var x = 22 + (width - 28) * i / 4;
                using (context.PushOpacity(.45))
                    context.DrawEllipse(i <= _shown ? Brushes.White : AssistantAppearance.Brush(this, "TextFillColorSecondaryBrush", Brushes.Gray), null, new Point(x, midY), 1.6, 1.6);
            }
        }
        // Paint the opaque white thumb last so it covers the fill, particles and ticks underneath.
        context.DrawEllipse(Brushes.White,
            new Pen(AssistantAppearance.Brush(this, "ControlStrokeColorDefaultBrush", Brushes.Gray), 1),
            new Point(centerX, midY), 16, 16);
        var grip = new Pen(AssistantAppearance.Brush(this, "TextFillColorSecondaryBrush", Brushes.Gray), 1.3, lineCap: PenLineCap.Round);
        context.DrawLine(grip, new Point(centerX - 2, midY - 4), new Point(centerX - 2, midY + 4));
        context.DrawLine(grip, new Point(centerX + 2, midY - 4), new Point(centerX + 2, midY + 4));
        if (_owner?.IsKeyboardFocusWithin == true)
            context.DrawRectangle(null, new Pen(new SolidColorBrush(accent), 1.5), track.Inflate(5), 16, 16);
    }
}
