using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace ClassIsland.AISmartClass.Views;

internal sealed class WizardContentEntrance
{
    private const string EntranceGroupTag = "entrance-group";
    private const double Rise = 14;
    private readonly List<(Control Control, TranslateTransform Offset, ITransform? OriginalTransform, double Opacity)> _targets = new();
    private DispatcherTimer? _timer;

    internal void Start(Control? content, Func<bool>? animationEnabled = null)
    {
        Stop();
        if (animationEnabled?.Invoke() == false) return;

        foreach (var control in CollectTargets(content))
        {
            var offset = new TranslateTransform(0, Rise);
            var originalTransform = control.RenderTransform;
            _targets.Add((control, offset, originalTransform, control.Opacity));
            control.Opacity = 0;
            control.RenderTransform = originalTransform == null
                ? offset
                : new TransformGroup { Children = { originalTransform as Transform ?? new MatrixTransform(originalTransform.Value), offset } };
        }

        if (_targets.Count == 0) return;
        var startedAt = Environment.TickCount64;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) =>
        {
            if (animationEnabled?.Invoke() == false)
            {
                Stop();
                return;
            }

            var elapsed = Environment.TickCount64 - startedAt;
            var complete = true;
            for (var i = 0; i < _targets.Count; i++)
            {
                var target = _targets[i];
                var progress = Math.Clamp((elapsed - 90 - i * 55) / 330d, 0, 1);
                var remaining = Math.Pow(1 - progress, 3);
                target.Control.Opacity = target.Opacity * (1 - remaining);
                target.Offset.Y = Rise * remaining;
                complete &= progress >= 1;
            }

            if (complete) Stop();
        };
        _timer.Start();
    }

    internal void Stop()
    {
        _timer?.Stop();
        _timer = null;
        foreach (var target in _targets)
        {
            target.Control.Opacity = target.Opacity;
            target.Control.RenderTransform = target.OriginalTransform;
        }

        _targets.Clear();
    }

    private static IEnumerable<Control> CollectTargets(Control? content)
    {
        if (content is not Panel panel)
        {
            if (content != null) yield return content;
            yield break;
        }

        foreach (var child in panel.Children)
        {
            if (child is Panel { Tag: EntranceGroupTag } group)
            {
                foreach (var item in group.Children) yield return item;
            }
            else
                yield return child;
        }
    }
}
