using System.Runtime.InteropServices;
using Avalonia.Input;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Services.Assistant;
using InputKey = Avalonia.Input.Key;

namespace ClassIsland.AISmartClass.Views;

/// <summary>教学遮罩的按键检测：Windows 下用物理键状态轮询，键事件作为兜底。</summary>
public sealed partial class AgentWelcomeWizard
{
    private AssistantShortcut? _lastTutorialShortcut;
    private long _lastTutorialShortcutAt;

    private bool IsKeyDown(int virtualKey)
    {
        if (_eventKeys.Contains(virtualKey) || ModifierHeld(virtualKey)) return true;
        return OperatingSystem.IsWindows() && _pollingTrusted && PollKey(virtualKey);
    }

    private bool ModifierHeld(int virtualKey) => virtualKey switch
    {
        CtrlVirtualKey => _eventModifiers.HasFlag(KeyModifiers.Control),
        AltVirtualKey => _eventModifiers.HasFlag(KeyModifiers.Alt),
        ShiftVirtualKey => _eventModifiers.HasFlag(KeyModifiers.Shift),
        WinVirtualKey => _eventModifiers.HasFlag(KeyModifiers.Meta),
        _ => false
    };

    private static bool PollKey(int virtualKey) =>
        (GetAsyncKeyState(virtualKey) & 0x8000) != 0 ||
        (virtualKey == WinVirtualKey && (GetAsyncKeyState(0x5C) & 0x8000) != 0);

    private static KeyModifiers ModifierMask(int virtualKey) => virtualKey switch
    {
        CtrlVirtualKey => KeyModifiers.Control,
        AltVirtualKey => KeyModifiers.Alt,
        ShiftVirtualKey => KeyModifiers.Shift,
        WinVirtualKey => KeyModifiers.Meta,
        _ => KeyModifiers.None
    };

    private static int VirtualKey(InputKey key) => key switch
    {
        InputKey.LeftCtrl or InputKey.RightCtrl => CtrlVirtualKey,
        InputKey.LeftAlt or InputKey.RightAlt => AltVirtualKey,
        InputKey.LeftShift or InputKey.RightShift => ShiftVirtualKey,
        InputKey.LWin or InputKey.RWin => WinVirtualKey,
        InputKey.Space => 0x20,
        InputKey.Enter => 0x0D,
        InputKey.Back => 0x08,
        InputKey.Tab => 0x09,
        InputKey.Escape => 0x1B,
        InputKey.Delete => 0x2E,
        InputKey.Insert => 0x2D,
        InputKey.Home => 0x24,
        InputKey.End => 0x23,
        InputKey.PageUp => 0x21,
        InputKey.PageDown => 0x22,
        InputKey.Left => 0x25,
        InputKey.Up => 0x26,
        InputKey.Right => 0x27,
        InputKey.Down => 0x28,
        >= InputKey.A and <= InputKey.Z => 0x41 + (key - InputKey.A),
        >= InputKey.D0 and <= InputKey.D9 => 0x30 + (key - InputKey.D0),
        >= InputKey.F1 and <= InputKey.F24 => 0x70 + (key - InputKey.F1),
        _ => 0
    };

    private void ResetKeyInput()
    {
        _eventKeys.Clear();
        _eventModifiers = KeyModifiers.None;
        _lastTutorialShortcut = null;
        _pollingTrusted = false;
        _holdStartedAt = 0;
        _chordArmed = false;
    }

    private void OnDeactivated(object? sender, EventArgs e) => ResetKeyInput();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (TutorialOverlay.IsVisible)
        {
            // 教学遮罩期间吞掉普通按键，避免空格误触“跳过”等按钮。
            e.Handled = true;
            if (_tutorialExit != null) return;
            _eventModifiers = e.KeyModifiers;
            var virtualKey = VirtualKey(e.Key);
            if (virtualKey != 0 && _eventKeys.Add(virtualKey)) CheckTutorialShortcut(virtualKey, e.KeyModifiers);
        }

        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (TutorialOverlay.IsVisible)
        {
            var virtualKey = VirtualKey(e.Key);
            if (virtualKey != 0) _eventKeys.Remove(virtualKey);
            // 松开修饰键时立即熄灭对应键帽，不能只依赖平台上报的 KeyModifiers。
            _eventModifiers = e.KeyModifiers & ~ModifierMask(virtualKey);
            e.Handled = true;
        }

        base.OnKeyUp(e);
    }

    private void CheckTutorialShortcut(int virtualKey, KeyModifiers keys)
    {
        var modifiers = (HotkeyModifiers)0;
        if (keys.HasFlag(KeyModifiers.Control)) modifiers |= HotkeyModifiers.Ctrl;
        if (keys.HasFlag(KeyModifiers.Alt)) modifiers |= HotkeyModifiers.Alt;
        if (keys.HasFlag(KeyModifiers.Shift)) modifiers |= HotkeyModifiers.Shift;
        if (keys.HasFlag(KeyModifiers.Meta)) modifiers |= HotkeyModifiers.Win;
        if (modifiers == 0) return;

        foreach (var binding in AssistantHotkeyService.Bindings)
        {
            if (binding.Key != virtualKey || binding.Modifiers != modifiers) continue;
            OnTutorialShortcutPressed(binding.Shortcut);
            break;
        }
    }

    private void OnSuspendedShortcutPressed(AssistantShortcut shortcut)
    {
        if (IsActive) OnTutorialShortcutPressed(shortcut);
    }

    private void OnTutorialShortcutPressed(AssistantShortcut shortcut)
    {
        if (!TutorialOverlay.IsVisible || _tutorialExit != null) return;
        var now = Environment.TickCount64;
        // 同一个组合键可能同时收到 Avalonia 键事件和 Windows 热键消息。
        if (_lastTutorialShortcut == shortcut && now - _lastTutorialShortcutAt < 150) return;
        _lastTutorialShortcut = shortcut;
        _lastTutorialShortcutAt = now;

        if ((_stage == TutorialStage.Record && shortcut == AssistantShortcut.Talk) ||
            (_stage == TutorialStage.Review && shortcut == AssistantShortcut.Confirm)) return;

        if (!TutorialShortcutToast.IsShowing)
            TutorialShortcutToast.ShowAction("这个快捷键暂不可用。教学正在进行，请等教学结束后再使用此功能。",
                ToastKind.Warning, "跳过教程", CompleteTutorial, durationMs: 5000);
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
