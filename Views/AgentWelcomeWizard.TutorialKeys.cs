using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

/// <summary>教学场景与快捷键清单共用的键帽、进度条构建。</summary>
public sealed partial class AgentWelcomeWizard
{
    private sealed record TutorialKeycap(Border Frame, int VirtualKey);

    // 与 AssistantShortcut 的主键虚拟键码保持一致，便于和物理按键状态比对。
    private const int CtrlVirtualKey = 0x11;
    private const int AltVirtualKey = 0x12;
    private const int ShiftVirtualKey = 0x10;
    private const int WinVirtualKey = 0x5B;

    private static readonly string[] ModifierOrder = ["Ctrl", "Alt", "Shift", "Win"];

    private void BuildTutorialProgress()
    {
        TipProgress.Children.Clear();
        _stepBars.Clear();
        for (var index = 0; index < 5; index++)
        {
            var bar = new Border
            {
                Width = 38, Height = 3, CornerRadius = new CornerRadius(1.5),
                Margin = new Thickness(0, 0, 5, 0), Classes = { "tutorial-step" },
                VerticalAlignment = VerticalAlignment.Center
            };
            TipProgress.Children.Add(bar);
            _stepBars.Add(bar);
        }
    }

    private void ShowTutorialProgress(int index)
    {
        for (var i = 0; i < _stepBars.Count; i++)
        {
            _stepBars[i].Classes.Set("done", i < index);
            _stepBars[i].Classes.Set("current", i == index);
        }
    }

    /// <summary>展示一组待按下的键帽；用户按下哪个键，哪个键就亮起。</summary>
    private void ShowChord(AssistantShortcut shortcut)
    {
        var binding = AssistantHotkeyService.Bindings.Single(item => item.Shortcut == shortcut);
        ShowChord(ChordParts(binding));
    }

    private void ShowChord(IReadOnlyList<(string Label, int VirtualKey)> parts)
    {
        AutoStepChip.IsVisible = false;
        KeycapHost.IsVisible = true;
        KeycapHost.Children.Clear();
        _keycaps.Clear();
        foreach (var part in parts)
        {
            var text = new TextBlock
            {
                Text = part.Label, Classes = { "keycap-label" },
                // 长标签（Space、Enter、Page Up）缩小一档，保证仍然居中不出框。
                FontSize = part.Label.Length > 5 ? 14 : part.Label.Length > 4 ? 17 : 20
            };
            var cap = new Border { Classes = { "keycap" }, Child = text };
            KeycapHost.Children.Add(cap);
            _keycaps.Add(new TutorialKeycap(cap, part.VirtualKey));
        }
    }

    /// <summary>不需要按键的阶段，用同样高度的占位条保持提示框高度稳定。</summary>
    private void ShowAutoStep(string text)
    {
        _keycaps.Clear();
        KeycapHost.Children.Clear();
        KeycapHost.IsVisible = false;
        AutoStepText.Text = text;
        AutoStepChip.IsVisible = true;
    }

    private static IReadOnlyList<(string Label, int VirtualKey)> ChordParts(AssistantHotkeyBinding binding)
    {
        var parts = new List<(string, int)>();
        foreach (var modifier in ModifierOrder)
        {
            var (flag, virtualKey) = modifier switch
            {
                "Ctrl" => (HotkeyModifiers.Ctrl, CtrlVirtualKey),
                "Alt" => (HotkeyModifiers.Alt, AltVirtualKey),
                "Shift" => (HotkeyModifiers.Shift, ShiftVirtualKey),
                _ => (HotkeyModifiers.Win, WinVirtualKey)
            };
            if (binding.Modifiers.HasFlag(flag)) parts.Add((modifier, virtualKey));
        }

        parts.Add((AssistantHotkeySettings.KeyLabel(binding.Key), binding.Key));
        return parts;
    }

    /// <summary>“Ctrl + Alt + Space”这样的分隔写法，用于提示文案。</summary>
    private static string SpacedKeys(AssistantShortcut shortcut) => Key(shortcut).Replace("+", " + ");

    private static Border CreateKeychip(string label) => new()
    {
        Classes = { "keychip" },
        Child = new TextBlock { Text = label, Classes = { "keychip-label" } }
    };
}
