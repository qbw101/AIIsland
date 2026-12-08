using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace ClassIsland.AISmartClass.Controls;

public sealed class WelcomeGuideButton : Button
{
    private bool? _plainSpacePress;
    private bool _suppressClick;

    protected override Type StyleKeyOverride => typeof(Button);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None && _plainSpacePress != null) _plainSpacePress = false;
        if (e.Key == Key.Space)
        {
            _plainSpacePress ??= e.KeyModifiers == KeyModifiers.None;
            if (_plainSpacePress != true) { e.Handled = true; return; }
        }
        if (e.Key == Key.Enter && e.KeyModifiers != KeyModifiers.None) { e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key != Key.Space)
        {
            base.OnKeyUp(e);
            return;
        }

        // The base button clicks on Space release even when it did not handle the press.
        _suppressClick = _plainSpacePress != true || e.KeyModifiers != KeyModifiers.None;
        _plainSpacePress = null;
        try { base.OnKeyUp(e); }
        finally { _suppressClick = false; }
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        _plainSpacePress = null;
        base.OnLostFocus(e);
    }

    protected override void OnClick()
    {
        if (!_suppressClick) base.OnClick();
    }
}
