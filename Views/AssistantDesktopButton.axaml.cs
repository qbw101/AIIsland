using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

public partial class AssistantDesktopButton : Window
{
    private const double ButtonSize = 56;
    private const double DefaultBottomMargin = 44;
    private const double MoveDurationMilliseconds = 64;
    private static readonly TimeSpan FirstMoveFrame = TimeSpan.FromMilliseconds(16);
    private static AssistantDesktopButton? _instance;
    internal static event Action<bool>? EnabledChanged;
    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan ResultDuration = TimeSpan.FromMinutes(2);
    private readonly IslandAssistantService _assistant;
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(360) };
    private readonly DispatcherTimer _autoDismiss = new();
    private AssistantDesktopPanel? _panel;
    private IPointer? _pointer;
    private PixelPoint _pointerStart;
    private Point _grabOffset;
    private PixelPoint? _moveCursor;
    private PixelPoint? _moveTarget;
    private PixelPoint? _positionToSave;
    private PixelPoint? _animatedTarget;
    private PixelPoint _moveStart;
    private TimeSpan _moveStarted;
    private TimeSpan? _lastMoveFrame;
    private bool _moveFrameQueued;
    private bool _readyToMove;
    private bool _dragging;
    private bool _tapCancelled;
    private bool _tracking;
    private bool _editInMain;
    private bool _closed;
    private bool _importing;
    private bool _hoveringFiles;
    private Guid? _timedOperation;
    private MenuFlyout DesktopMenu => (MenuFlyout)VoiceButton.ContextFlyout!;

    public AssistantDesktopButton() : this(Plugin.Assistant) { }

    internal AssistantDesktopButton(IslandAssistantService assistant)
    {
        _assistant = assistant;
        InitializeComponent();
        RegenerateIcon.Data = Geometry.Parse(AssistantActionIcons.Regenerate);
        OpenItem.Click += (_, _) => Dispatcher.UIThread.Post(OpenMain);
        UploadItem.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && !_importing && _assistant.State.CanStart)
                AssistantDropWindow.OpenFromDesktop(VoiceButton);
        });
        ScreenshotItem.Click += (_, _) => Dispatcher.UIThread.Post(() => _ = IslandAssistantWindow.StartScreenshotAsync());
        RegenerateItem.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && !_importing && CanRegenerate(_assistant.State))
                Track(_assistant.RegenerateAsync);
        });
        DesktopMenu.Opening += (_, _) =>
        {
            ToolTip.SetIsOpen(VoiceButton, false);
            RefreshScreenshotItem();
        };
        VoiceButton.AddHandler(ContextRequestedEvent, (_, e) =>
        {
            if (_pointer != null) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        ToolTip.AddToolTipOpeningHandler(VoiceButton, (_, e) =>
        {
            e.Cancel = _pointer != null || DesktopMenu.IsOpen;
        });
        ToolTip.SetCustomPopupPlacementCallback(VoiceButton, PositionHint);
        _hold.Tick += (_, _) =>
        {
            _hold.Stop();
            _readyToMove = _pointer != null;
            if (!_readyToMove) return;
            VoiceButton.Classes.Set("held", false);
            VoiceButton.Classes.Set("moving", true);
        };
        _autoDismiss.Tick += (_, _) => DismissPanel();
        VoiceButton.AddHandler(PointerPressedEvent, BeginGesture, RoutingStrategies.Tunnel);
        VoiceButton.AddHandler(PointerMovedEvent, MoveGesture, RoutingStrategies.Tunnel);
        VoiceButton.AddHandler(PointerReleasedEvent, EndGesture, RoutingStrategies.Tunnel, handledEventsToo: true);
        VoiceButton.AddHandler(KeyUpEvent, OnMenuKey, RoutingStrategies.Tunnel);
        VoiceButton.PointerCaptureLost += (_, _) => FinishGesture();
        VoiceButton.Click += (_, _) => OnTap();
        AssistantFileDrop.Attach(VoiceButton, () => !_importing && _assistant.State.CanStart, files => _ = ImportFilesAsync(files),
            hovering =>
            {
                _hoveringFiles = hovering;
                Refresh();
            });
        PositionChanged += (_, _) =>
        {
            if (!_dragging && _moveTarget == null) PlacePanel();
        };
        _assistant.Changed += OnAssistantChanged;
        var screens = Screens;
        screens.Changed += OnScreensChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            _assistant.Changed -= OnAssistantChanged;
            screens.Changed -= OnScreensChanged;
            FinishGesture();
            StopMoveAnimation();
            DismissPanel(animate: false);
            if (ReferenceEquals(_instance, this)) _instance = null;
        };
        Refresh();
    }

    internal static void ShowIfEnabled()
    {
        if (!OperatingSystem.IsWindows() || _instance != null) return;
        var settings = AssistantDesktopSettings.Load();
        if (!settings.Enabled) return;
        var window = new AssistantDesktopButton();
        _instance = window;
        try
        {
            window.RestorePosition(settings);
            window.Show();
        }
        catch
        {
            window.Close();
            _instance = null;
            throw;
        }
    }

    internal static void CloseCurrent() => _instance?.Close();

    internal static void SetEnabled(bool enabled)
    {
        var previous = AssistantDesktopSettings.Load();
        (previous with { Enabled = enabled }).Save();
        try { ApplyEnabled(enabled); }
        catch
        {
            previous.Save();
            ApplyEnabled(previous.Enabled);
            throw;
        }
        foreach (var listener in EnabledChanged?.GetInvocationList() ?? [])
        {
            try { ((Action<bool>)listener)(enabled); }
            catch (Exception ex) { Logger.Info($"无法刷新悬浮按钮设置: {ex.GetType().Name}"); }
        }
    }

    private static void ApplyEnabled(bool enabled)
    {
        if (enabled) ShowIfEnabled();
        else CloseCurrent();
    }

    internal static IEnumerable<Window> GetScreenshotWindows()
    {
        if (_instance is not { } button) yield break;
        button.DesktopMenu.Hide();
        ToolTip.SetIsOpen(button.VoiceButton, false);
        if (button._panel is { IsVisible: true } panel) yield return panel;
        if (button.IsVisible) yield return button;
    }

    private void BeginGesture(object? sender, PointerPressedEventArgs e)
    {
        if (_pointer != null ||
            e.GetCurrentPoint(VoiceButton).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        StopMoveAnimation();
        _pointer = e.Pointer;
        ToolTip.SetIsOpen(VoiceButton, false);
        _pointerStart = ScreenPointer(e);
        _grabOffset = new Point((_pointerStart.X - Position.X) / RenderScaling, (_pointerStart.Y - Position.Y) / RenderScaling);
        e.Pointer.Capture(VoiceButton);
        VoiceButton.Classes.Set("held", true);
        _hold.Start();
        e.Handled = true;
    }

    private void MoveGesture(object? sender, PointerEventArgs e)
    {
        if (_pointer != e.Pointer) return;
        e.Handled = true;
        var point = ScreenPointer(e);
        if (!_dragging)
        {
            var delta = point - _pointerStart;
            if (!_readyToMove)
            {
                var threshold = Pixels(5, RenderScaling);
                _tapCancelled |= Math.Abs(delta.X) >= threshold || Math.Abs(delta.Y) >= threshold;
                return;
            }
            if (delta == default) return;
            _dragging = true;
        }
        _moveCursor = point;
        QueueMoveFrame();
    }

    private void EndGesture(object? sender, PointerReleasedEventArgs e)
    {
        var kind = e.GetCurrentPoint(VoiceButton).Properties.PointerUpdateKind;
        if (_pointer != e.Pointer || kind != PointerUpdateKind.LeftButtonReleased) return;
        var tap = !_readyToMove && !_tapCancelled && new Rect(VoiceButton.Bounds.Size).Contains(e.GetPosition(VoiceButton));
        if (_dragging) _moveCursor = ScreenPointer(e);
        FinishGesture();
        e.Pointer.Capture(null);
        e.Handled = true;
        if (tap) OnTap();
    }

    private void FinishGesture()
    {
        var dragged = _dragging && !_closed;
        _dragging = false;
        _pointer = null;
        _readyToMove = _tapCancelled = false;
        _hold.Stop();
        VoiceButton.Classes.Set("held", false);
        VoiceButton.Classes.Set("moving", false);
        if (!dragged) return;
        UpdateMoveTarget();
        _positionToSave = _moveTarget ?? Position;
        if (_positionToSave == Position) StopMoveAnimation();
        else QueueMoveFrame();
    }

    private void UpdateMoveTarget()
    {
        if (_moveCursor is not { } cursor) return;
        _moveCursor = null;
        var screen = Screens.ScreenFromPoint(cursor) ?? Screens.ScreenFromWindow(this);
        var scale = screen?.Scaling ?? RenderScaling;
        var anchor = new PixelPoint(cursor.X - (int)Math.Round(_grabOffset.X * scale),
            cursor.Y - (int)Math.Round(_grabOffset.Y * scale));
        _moveTarget = screen == null ? anchor :
            Fit(screen.WorkingArea, anchor, Pixels(ButtonSize, scale), Pixels(ButtonSize, scale));
    }

    private void QueueMoveFrame()
    {
        if (_moveFrameQueued) return;
        _moveFrameQueued = true;
        RequestAnimationFrame(AnimateMove);
    }

    private void AnimateMove(TimeSpan timestamp)
    {
        _moveFrameQueued = false;
        if (_closed) return;
        UpdateMoveTarget();
        if (_moveTarget is not { } target) return;
        if (_animatedTarget != target)
        {
            // Retarget from the position currently on screen and advance on this frame.
            _moveStart = Position;
            var earliestStart = timestamp - FirstMoveFrame;
            _moveStarted = _lastMoveFrame is { } previous && previous > earliestStart ? previous : earliestStart;
            _animatedTarget = target;
        }
        _lastMoveFrame = timestamp;
        var remaining = 1 - Math.Clamp((timestamp - _moveStarted).TotalMilliseconds / MoveDurationMilliseconds, 0, 1);
        var progress = 1 - remaining * remaining * remaining;
        var next = new PixelPoint(
            _moveStart.X + (int)Math.Round((target.X - _moveStart.X) * progress),
            _moveStart.Y + (int)Math.Round((target.Y - _moveStart.Y) * progress));
        MoveSurfacesTo(next);
        if (next == target && _moveCursor == null && _moveTarget == target) StopMoveAnimation();
        else QueueMoveFrame();
    }

    private void StopMoveAnimation()
    {
        _moveCursor = _moveTarget = _animatedTarget = null;
        _lastMoveFrame = null;
        SaveReleasedPosition();
    }

    private void SaveReleasedPosition()
    {
        if (_positionToSave is not { } position) return;
        _positionToSave = null;
        try { (AssistantDesktopSettings.Load() with { X = position.X, Y = position.Y }).Save(); }
        catch (Exception ex) { Logger.Info($"无法保存助手悬浮按钮位置: {ex.GetType().Name}"); }
    }

    private void MoveSurfacesTo(PixelPoint anchor)
    {
        var panelPosition = _panel is { IsVisible: true } panel ? PanelPosition(panel, anchor) : null;
        if (Position == anchor && (panelPosition == null || _panel!.Position == panelPosition.Value)) return;
        if (MoveSurfacesTogether(anchor, panelPosition)) return;

        if (Position != anchor) Position = anchor;
        PlacePanel();
    }

    private void OnMenuKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F10 || e.KeyModifiers != KeyModifiers.Shift || _pointer != null) return;
        e.Handled = true;
        DesktopMenu.ShowAt(VoiceButton);
    }

    private static void PositionHint(CustomPopupPlacement placement)
    {
        const double gap = 6;
        placement.AnchorRectangle = placement.AnchorRectangle.Inflate(new Thickness(0, gap));
        placement.Anchor = PopupAnchor.Bottom;
        placement.Gravity = PopupGravity.Bottom;
        placement.Offset = default;
        placement.ConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX |
            PopupPositionerConstraintAdjustment.FlipY;
    }

    private void OnScreensChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed) return;
        StopMoveAnimation();
        if (_dragging && Screens.All.Any(screen => screen.WorkingArea.Contains(Position))) return;
        DesktopMenu.Hide();
        ToolTip.SetIsOpen(VoiceButton, false);
        RestorePosition(new AssistantDesktopSettings { X = Position.X, Y = Position.Y });
        PlacePanel();
    });

    private void OnTap()
    {
        if (_importing) return;
        var state = _assistant.State;
        if (ShowingAnswer(state)) DismissPanel();
        else if (EditingTranscript(state) && _panel is { } editor) editor.SendTranscript();
        else if (state.Phase is AssistantPhase.PreparingRecording or AssistantPhase.Recording)
        {
            _tracking = true;
            _editInMain = false;
            _assistant.StopRecording(state.OperationId);
            Refresh();
        }
        else if (state.CanStart)
        {
            AssistantDropWindow.CloseFromDesktop();
            Track(() => _assistant.StartRecordingAsync());
        }
        else if (state.CanCancel && !_tracking)
        {
            _tracking = true;
            _editInMain = false;
            Refresh();
        }
        else if (state.HasApproval) _panel?.Activate();
        else if (state.IsWaiting) OpenMain();
    }

    private void Track(Func<Task> start)
    {
        _autoDismiss.Stop();
        var previous = _assistant.State.OperationId;
        _ = start();
        var state = _assistant.State;
        _tracking = state.OperationId != previous;
        _editInMain = false;
        Refresh();
    }

    private async Task ImportFilesAsync(string[] paths)
    {
        if (_importing || !_assistant.State.CanStart) return;
        _importing = true;
        _autoDismiss.Stop();
        _tracking = false;
        ShowNotice("正在导入附件", "", importing: true);
        Refresh();
        string title;
        string detail;
        try
        {
            var result = await _assistant.StageAttachmentsAsync(paths);
            title = result.Added > 0 ? $"已添加 {result.Added} 个附件" : "没有新增附件";
            var details = new List<string>();
            if (result.Errors.Count > 0) details.Add(result.Errors[0]);
            if (result.Skipped.Count > 0) details.Add($"已跳过 {result.Skipped.Count} 个不支持的项目");
            if (result.Added > 0) details.Add("单击圆钮提问，附件随消息发送");
            if (details.Count == 0) details.Add("所选文件已在当前会话的附件列表中");
            detail = string.Join("\n", details);
        }
        catch (Exception ex)
        {
            title = "导入附件失败";
            detail = ex is InvalidOperationException ? ex.Message : "请检查文件是否可以读取。";
        }
        finally { _importing = false; }
        if (_closed) return;
        ShowNotice(title, detail, importing: false);
        Refresh();
        ScheduleDismiss(NoticeDuration);
    }

    private void ShowNotice(string title, string detail, bool importing)
    {
        var panel = GetPanel();
        panel.ShowNotice(title, detail, importing);
        ShowPanel(panel);
    }

    private void OpenMain()
    {
        if (_closed) return;
        _editInMain = true;
        if (_assistant.State.Phase == AssistantPhase.Failed) DismissPanel();
        else Refresh();
        IslandAssistantWindow.Open();
    }

    private bool CanRegenerate(AssistantState state) => state.CanRegenerate ||
        (state.Phase == AssistantPhase.Idle && _assistant.Sessions?.Current.Turns.Length > 0);

    private void OnAssistantChanged(AssistantState _) => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed) Refresh();
    });

    private void Refresh()
    {
        var state = _assistant.State;
        if (state.HasApproval && !_importing) _tracking = true;
        RefreshButton(state);
        UploadItem.IsEnabled = state.CanStart && !_importing;
        if (DesktopMenu.IsOpen) RefreshScreenshotItem();
        RegenerateItem.IsEnabled = CanRegenerate(state) && !_importing;
        if (!_tracking) return;

        if (state.Phase is AssistantPhase.Idle or AssistantPhase.Cancelled)
        {
            DismissPanel();
            return;
        }

        var panel = GetPanel();
        var focusEditor = panel.Apply(state, !_editInMain);
        ShowPanel(panel);
        if (focusEditor) panel.FocusTranscript();
        if (state.CanStart && _timedOperation != state.OperationId)
        {
            _timedOperation = state.OperationId;
            ScheduleDismiss(state.Phase == AssistantPhase.Completed ? ResultDuration : NoticeDuration);
        }
        else if (!state.CanStart && _autoDismiss.IsEnabled)
        {
            _autoDismiss.Stop();
            _timedOperation = null;
        }
    }

    private bool ShowingAnswer(AssistantState state) => _tracking && state.Phase == AssistantPhase.Completed;
    private bool EditingTranscript(AssistantState state) => _tracking && !_editInMain && state.IsWaiting;

    private void RefreshScreenshotItem()
    {
        ScreenshotItem.IsEnabled = _assistant.State.CanStart && !_importing && IslandAssistantWindow.CanUseScreenshots;
        ToolTip.SetTip(ScreenshotItem, IslandAssistantWindow.ScreenshotHint);
    }

    private void RefreshButton(AssistantState state)
    {
        var recording = state.Phase is AssistantPhase.PreparingRecording or AssistantPhase.Recording;
        var sending = EditingTranscript(state);
        var closing = ShowingAnswer(state);
        var review = !sending && (state.IsWaiting || state.HasApproval);
        var busy = !recording && (state.ShowProgress || state.Phase == AssistantPhase.Cancelling || _importing);
        var dropping = _hoveringFiles && state.CanStart && !_importing;
        Microphone.IsVisible = !recording && !review && !busy && !dropping && !sending && !closing;
        StopIcon.IsVisible = recording;
        ReviewIcon.IsVisible = review;
        SendIcon.IsVisible = sending;
        SendIcon.Opacity = string.IsNullOrWhiteSpace(state.Draft) ? .55 : 1;
        CloseIcon.IsVisible = closing && !dropping;
        ProcessingRing.IsVisible = busy;
        DropIcon.IsVisible = dropping;
        VoiceButton.Classes.Set("drop-target", dropping);
        HintText.Text = dropping ? "松开添加附件" : sending ? "单击发送识别文字" : closing ? "单击关闭回答" : recording ? "单击结束录音"
            : state.HasApproval ? "单击查看待确认操作" : busy ? state.Title
            : state.CanStart ? "单击录音或拖入文件以上传" : "单击查看识别文字";
        AutomationProperties.SetName(VoiceButton, HintText.Text);
    }

    private AssistantDesktopPanel GetPanel()
    {
        if (_panel is { } existing) return existing;
        var panel = _panel = new AssistantDesktopPanel(_assistant);
        panel.OpenMain += OpenMain;
        panel.Dismiss += () => DismissPanel(animate: true);
        panel.Submit += (id, text) => _ = _assistant.ConfirmTranscriptAsync(id, text);
        panel.SizeChanged += (_, _) => PlacePanel();
        panel.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_panel, panel)) return;
            _panel = null;
            var wasTracking = _tracking;
            _tracking = false;
            _autoDismiss.Stop();
            RefreshButton(_assistant.State);
            if (wasTracking && _assistant.State.IsWaiting && !_editInMain) IslandAssistantWindow.Open();
        };
        return panel;
    }

    private void ShowPanel(AssistantDesktopPanel panel)
    {
        if (panel.IsVisible || IslandAssistantWindow.IsCapturingScreen) return;
        PlacePanel();
        panel.Show();
        panel.Reveal();
    }

    private void ScheduleDismiss(TimeSpan duration)
    {
        _autoDismiss.Stop();
        _autoDismiss.Interval = duration;
        _autoDismiss.Start();
    }

    private void DismissPanel(bool animate = true)
    {
        _tracking = false;
        _timedOperation = null;
        _autoDismiss.Stop();
        var panel = _panel;
        _panel = null;
        if (animate && panel?.IsVisible == true) panel.FadeAndClose();
        else panel?.Close();
        if (!_closed) RefreshButton(_assistant.State);
    }

    private void RestorePosition(AssistantDesktopSettings settings)
    {
        var primary = Screens.Primary;
        if (primary == null) return;
        var saved = settings.X is int x && settings.Y is int y ? new PixelPoint(x, y) : (PixelPoint?)null;
        if (saved is { } point && Screens.All.Any(screen => screen.WorkingArea.Contains(point)))
        {
            Position = point;
            ClampPosition();
            return;
        }
        var area = primary.WorkingArea;
        var scale = primary.Scaling;
        Position = Fit(area, new PixelPoint(area.Right - Pixels(ButtonSize + 20, scale),
            area.Bottom - Pixels(ButtonSize + DefaultBottomMargin, scale)), Pixels(ButtonSize, scale), Pixels(ButtonSize, scale));
    }

    private void ClampPosition()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.ScreenFromPoint(Position) ?? Screens.Primary) is not { } screen) return;
        Position = Fit(screen.WorkingArea, Position, Pixels(ButtonSize, screen.Scaling), Pixels(ButtonSize, screen.Scaling));
    }

    private void PlacePanel()
    {
        if (_panel is { } panel && PanelPosition(panel, Position) is { } target && panel.Position != target)
            panel.Position = target;
    }

    private PixelPoint? PanelPosition(AssistantDesktopPanel panel, PixelPoint anchor)
    {
        var screen = Screens.ScreenFromPoint(anchor) ?? Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null) return null;
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var width = Pixels(panel.Width, scale);
        var measuredHeight = panel.Bounds.Height > 0 ? panel.Bounds.Height : 110;
        var height = Pixels(measuredHeight, scale);
        var x = anchor.X + Pixels(ButtonSize, scale) - width;
        var y = anchor.Y - height - Pixels(10, scale);
        if (y < area.Y) y = anchor.Y + Pixels(ButtonSize + 10, scale);
        return Fit(area, new PixelPoint(x, y), width, height);
    }

    private static PixelPoint Fit(PixelRect area, PixelPoint point, int width, int height) => new(
        Math.Clamp(point.X, area.X, Math.Max(area.X, area.Right - width)),
        Math.Clamp(point.Y, area.Y, Math.Max(area.Y, area.Bottom - height)));

    private static int Pixels(double size, double scale) => (int)Math.Ceiling(size * scale);
}
