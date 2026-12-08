using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace ClassIsland.AISmartClass.Views;

internal sealed class WizardPageTransition
{
    private DispatcherTimer? _timer;
    private (Control Outgoing, Control Incoming, Action? OnFinished)? _pages;

    internal bool IsRunning => _timer != null;

    internal void Start(Control outgoing, Control incoming, bool forward, Action? onFinished = null,
        Func<bool>? animationEnabled = null, Action<double>? onProgress = null)
    {
        Finish();
        _pages = (outgoing, incoming, onFinished);
        var startOffset = forward ? 48d : -48d;

        incoming.IsVisible = true;
        incoming.IsHitTestVisible = true;
        incoming.Opacity = 0;
        incoming.RenderTransformOrigin = RelativePoint.Center;
        var incomingTranslate = new TranslateTransform(startOffset, 0);
        var incomingScale = new ScaleTransform(0.985, 0.985);
        incoming.RenderTransform = new TransformGroup { Children = { incomingScale, incomingTranslate } };

        outgoing.IsVisible = true;
        outgoing.IsHitTestVisible = false;
        outgoing.RenderTransformOrigin = RelativePoint.Center;
        var outgoingTranslate = new TranslateTransform();
        var outgoingScale = new ScaleTransform(1, 1);
        outgoing.RenderTransform = new TransformGroup { Children = { outgoingScale, outgoingTranslate } };

        var startedAt = Environment.TickCount64;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) =>
        {
            var progress = Math.Clamp((Environment.TickCount64 - startedAt) / 280d, 0, 1);
            if (progress >= 1 || animationEnabled?.Invoke() == false)
            {
                Finish();
                return;
            }
            var remaining = 1 - progress;
            var ease = 1 - remaining * remaining * remaining;
            incoming.Opacity = Math.Min(1, ease * 1.2);
            incomingTranslate.X = startOffset * (1 - ease);
            incomingScale.ScaleX = incomingScale.ScaleY = 0.985 + 0.015 * ease;
            outgoing.Opacity = Math.Max(0, 1 - progress * 1.35);
            outgoingTranslate.X = -startOffset * ease * 0.28;
            outgoingScale.ScaleX = outgoingScale.ScaleY = 1 - 0.012 * ease;
            onProgress?.Invoke(ease);
        };
        _timer.Start();
    }

    internal void Finish()
    {
        _timer?.Stop();
        _timer = null;
        if (_pages is not { } pages) return;
        _pages = null;
        pages.Incoming.Opacity = 1;
        pages.Incoming.RenderTransform = null;
        pages.Outgoing.IsVisible = false;
        pages.Outgoing.IsHitTestVisible = true;
        pages.Outgoing.Opacity = 0;
        pages.Outgoing.RenderTransform = null;
        pages.OnFinished?.Invoke();
    }
}
