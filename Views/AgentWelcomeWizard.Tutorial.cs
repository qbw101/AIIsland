using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

public sealed partial class AgentWelcomeWizard
{
    private enum TutorialStage { Record, Transcribe, Review, Send, Reply }

    private const string DemoPrompt = "今天课程是什么。";
    private const long ShortHoldMilliseconds = 1150;
    private const long LongHoldMilliseconds = 6000;
    private const long TipEnterMilliseconds = 320;
    private const double TutorialExitMilliseconds = 280;

    private readonly List<TutorialKeycap> _keycaps = [];
    private readonly List<Border> _stepBars = [];
    private readonly HashSet<int> _eventKeys = [];
    private readonly WizardContentEntrance _tutorialOfferEntrance = new();
    private IslandAssistant? _tutorialIsland;
    private CancellationTokenSource? _tutorial;
    private DispatcherTimer? _ticker;
    private DispatcherTimer? _tutorialExit;
    private IDisposable? _hotkeySuspension;
    private KeyModifiers _eventModifiers;
    private TutorialStage _stage;
    private AssistantState _recordingState = new();
    private long _stageStartedAt;
    private long _overlayShownAt;
    private long _tipShownAt;
    private long _holdStartedAt;
    private long _recordingStateAt;
    private bool _chordArmed;
    private bool _pollingTrusted;
    private bool _recording;
    private bool _tutorialOffered;

    private async void StartTutorial()
    {
        if (_closed || _step != Step.Shortcuts || _tutorial != null) return;
        var playback = new CancellationTokenSource();
        var token = playback.Token;
        _tutorial = playback;
        try
        {
            if (!_tutorialOffered && AssistantAppearance.Animate) await Task.Delay(560, token);
            token.ThrowIfCancellationRequested();
            _tutorialOffered = true;
            WizardChrome.IsVisible = false;
            _tutorialOfferEntrance.Start(TutorialOffer, static () => AssistantAppearance.Animate);
            TutorialOffer.IsVisible = true;
            SkipTutorialOffer.Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Info($"欢迎向导快捷键教学询问无法打开: {ex.GetType().Name}");
            if (ReferenceEquals(_tutorial, playback)) StopTutorial();
        }
    }

    private void OnConfirmTutorial(object? sender, RoutedEventArgs e)
    {
        if (!TutorialOffer.IsVisible || _tutorial == null) return;
        try
        {
            TutorialOffer.IsVisible = false;
            _tutorialOfferEntrance.Stop();
            BuildTutorialProgress();
            ResetKeyInput();
            EnterAcrylicMode();
            TutorialOverlay.Opacity = 0;
            TipRoot.Opacity = 0;
            TutorialOverlay.IsVisible = true;
            TutorialOverlay.Focus();
            _overlayShownAt = Environment.TickCount64;
            // 教学期间暂停实际快捷键操作，避免跟练时真的录音或打开窗口。
            _hotkeySuspension = AssistantHotkeyService.Suspend();
            AssistantHotkeyService.SuspendedShortcutPressed += OnSuspendedShortcutPressed;
            _ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _ticker.Tick += OnTutorialTick;
            _ticker.Start();
            EnterStage(TutorialStage.Record);
            AdvanceIntro(_overlayShownAt);
        }
        catch (Exception ex)
        {
            Logger.Info($"欢迎向导快捷键教学无法开始: {ex.GetType().Name}");
            StopTutorial();
        }
    }

    private void EnterStage(TutorialStage stage)
    {
        _stage = stage;
        _stageStartedAt = Environment.TickCount64;
        _tipShownAt = Environment.TickCount64;
        _holdStartedAt = 0;
        _chordArmed = false;
        _recording = false;
        TutorialShortcutToast.HideImmediately();
        TutorialStepIllustration.IsVisible = true;
        TutorialReplyIllustration.IsVisible = false;
        TipFooter.IsVisible = false;
        TipActionRow.IsVisible = true;

        switch (stage)
        {
            case TutorialStage.Record:
                ShowTutorialProgress(0);
                SetTip("按住后说话", $"你可以按住 {SpacedKeys(AssistantShortcut.Talk)} 三个键；提示正在录音后说话（这里只是演示，不用真的说话）。");
                ShowIsland(new AssistantState { Phase = AssistantPhase.Idle, Message = AssistantState.ReadyMessage });
                ShowChord(AssistantShortcut.Talk);
                break;
            case TutorialStage.Transcribe:
                ShowTutorialProgress(1);
                SetTip("正在转写", "松开后会自动把刚才的录音转成文字。");
                ShowIsland(new AssistantState { Phase = AssistantPhase.Transcribing, Message = "正在本机识别，识别结果需要你确认" });
                ShowAutoStep("自动识别中…");
                break;
            case TutorialStage.Review:
                ShowTutorialProgress(2);
                SetTip("检查草稿", $"接下来检查一下转写结果，确认无误后按 {Key(AssistantShortcut.Confirm)} 发送。");
                ShowIsland(new AssistantState
                {
                    Phase = AssistantPhase.AwaitingConfirmation,
                    Message = "识别文字已显示在岛上，可确认或打开助手修改。",
                    Draft = DemoPrompt,
                    RawTranscript = "嗯，今天课程是什么",
                    TranscriptNotice = "转写草稿，确认后才会发送"
                });
                ShowChord(AssistantShortcut.Confirm);
                break;
            case TutorialStage.Send:
                ShowTutorialProgress(3);
                SetTip("发送指令", "指令已发送，正在生成回答。");
                ShowIsland(new AssistantState { Phase = AssistantPhase.Processing, Message = "正在连接 AI…" });
                ShowAutoStep("等待回答中…");
                StartDemoAnswer();
                break;
            default:
                ShowTutorialProgress(4);
                if (TryTakeAnswer(out var answer)) ShowReply(answer);
                else if (_answerTask is null || _answerTask.IsCompleted) ShowReply(LocalScheduleAnswer());
                else
                {
                    SetTip("等待回复", "回答生成后会显示在岛上助手上。");
                    ShowAutoStep("等待回答中…");
                    ShowIsland(new AssistantState { Phase = AssistantPhase.Processing, Message = "正在生成回答…" });
                    _replyPending = true;
                }
                break;
        }
    }

    /// <summary>首次进入教学时才实例化岛上助手组件，避免拖慢向导打开速度。</summary>
    private IslandAssistant TutorialIslandView
    {
        get
        {
            if (_tutorialIsland != null) return _tutorialIsland;
            _tutorialIsland = new IslandAssistant(isTutorial: true) { FontSize = 14 };
            TutorialIsland.Child = _tutorialIsland;
            return _tutorialIsland;
        }
    }

    /// <summary>把演示状态灌给真实的岛上助手组件，文案沿用组件当前使用的同一套字符串。</summary>
    private void ShowIsland(AssistantState state)
    {
        var presentation = TutorialIslandView.Presentation;
        presentation.Apply(state with { Revision = presentation.State.Revision + 1 });
    }

    private void OnTutorialTick(object? sender, EventArgs e)
    {
        if (!TutorialOverlay.IsVisible || _tutorialExit != null) return;
        try
        {
            Tick();
        }
        catch (Exception ex)
        {
            // 定时器里的异常会打断整个界面，这里退回快捷键清单而不是让宿主崩溃。
            Logger.Info($"欢迎向导快捷键教学中断: {ex.GetType().Name}");
            CompleteTutorial();
        }
    }

    private void Tick()
    {
        var now = Environment.TickCount64;
        UpdateAcrylicFallback();
        AdvanceIntro(now);
        if (OperatingSystem.IsWindows() && !_pollingTrusted && _keycaps.Any(cap => PollKey(cap.VirtualKey)))
            _pollingTrusted = true;
        foreach (var cap in _keycaps) cap.Frame.Classes.Set("pressed", IsKeyDown(cap.VirtualKey));
        if (_recording) UpdateRecordingState(now);
        if (_replyPending) UpdateDemoAnswer(now);

        switch (_stage)
        {
            case TutorialStage.Record:
                TickRecord(now);
                break;
            case TutorialStage.Transcribe when now - _stageStartedAt >= 1600:
                EnterStage(TutorialStage.Review);
                break;
            case TutorialStage.Review:
                TickChord(() => EnterStage(TutorialStage.Send));
                break;
            case TutorialStage.Send when now - _stageStartedAt >= 1200:
                EnterStage(TutorialStage.Reply);
                break;
        }
    }

    /// <summary>教学时把窗口切成 DWM 亚克力；不支持时退回自带渐变背景。</summary>
    private void EnterAcrylicMode()
    {
        try
        {
            Classes.Set("tutorial-acrylic", true);
            TutorialBackdrop.IsVisible = false;
            // 稍等一帧等 DWM 生效，把实际材质记进日志，方便排查"没看到毛玻璃"。
            DispatcherTimer.RunOnce(() =>
                Logger.Info($"教学背景材质: {ActualTransparencyLevel}"), TimeSpan.FromMilliseconds(400));
        }
        catch (Exception ex)
        {
            Logger.Info($"教学亚克力背景不可用: {ex.GetType().Name}");
            Classes.Set("tutorial-acrylic", false);
            TutorialBackdrop.IsVisible = true;
        }
    }

    private void ExitAcrylicMode()
    {
        Classes.Set("tutorial-acrylic", false);
        TutorialBackdrop.IsVisible = true;
    }

    private void UpdateAcrylicFallback()
    {
        var level = ActualTransparencyLevel;
        var blurred = level == WindowTransparencyLevel.AcrylicBlur || level == WindowTransparencyLevel.Blur;
        if (TutorialBackdrop.IsVisible != !blurred) TutorialBackdrop.IsVisible = !blurred;
    }

    /// <summary>遮罩淡入和提示框上浮，时长与缓动对齐 ClassIsland 教程的入场动画。</summary>
    private void AdvanceIntro(long now)
    {
        var animate = AssistantAppearance.Animate;
        TutorialOverlay.Opacity = animate ? Math.Clamp((now - _overlayShownAt) / 220d, 0, 1) : 1;

        var tipProgress = animate ? Math.Clamp((now - _tipShownAt) / (double)TipEnterMilliseconds, 0, 1) : 1;
        var tipEase = 1 - Math.Pow(1 - tipProgress, 3);
        TipRoot.Opacity = tipEase;
        if (TipRoot.RenderTransform is TranslateTransform tipOffset) tipOffset.Y = 12 * (1 - tipEase);
    }

    /// <summary>录音阶段让真实组件显示 00:0x 和跳动的音量条。</summary>
    private void UpdateRecordingState(long now)
    {
        if (now - _recordingStateAt < 120) return;
        _recordingStateAt = now;
        ShowIsland(_recordingState with
        {
            RecordingSeconds = (now - _holdStartedAt) / 1000d,
            AudioLevel = 0.35 + 0.45 * Math.Abs(Math.Sin(now / 170d))
        });
    }

    private void TickRecord(long now)
    {
        var pressed = ChordPressed();
        if (pressed && _holdStartedAt == 0)
        {
            _holdStartedAt = now;
            BeginRecording();
            return;
        }

        // 一直按住不放时，超过上限自动进入转写，避免用户被卡住。
        if (pressed && now - _holdStartedAt >= LongHoldMilliseconds)
        {
            EnterStage(TutorialStage.Transcribe);
            return;
        }

        if (pressed || _holdStartedAt == 0) return;
        var held = now - _holdStartedAt;
        _holdStartedAt = 0;
        _recording = false;
        if (held >= ShortHoldMilliseconds)
        {
            EnterStage(TutorialStage.Transcribe);
            return;
        }

        ShowIsland(new AssistantState { Phase = AssistantPhase.Idle, Message = AssistantState.ReadyMessage });
        TipSubtitle.Text = "你松开得太快了，再来一次试试。";
        ShowChord(AssistantShortcut.Talk);
    }

    private void TickChord(Action action)
    {
        if (!ChordPressed())
        {
            _chordArmed = true;
            return;
        }

        if (!_chordArmed) return;
        _chordArmed = false;
        action();
    }

    private bool ChordPressed() => _keycaps.Count > 0 && _keycaps.All(cap => IsKeyDown(cap.VirtualKey));

    private void BeginRecording()
    {
        _recording = true;
        _recordingState = new AssistantState
        {
            Phase = AssistantPhase.Recording,
            IsHoldToTalk = true,
            Message = "松开录音快捷键结束录音，最长 60 秒。"
        };
        _recordingStateAt = 0;
        ShowIsland(_recordingState);
    }

    private void SetTip(string title, string subtitle)
    {
        TipTitle.Text = title;
        TipSubtitle.Text = subtitle;
    }

    private void StopTutorial()
    {
        _tutorialOfferEntrance.Stop();
        _tutorialExit?.Stop();
        _tutorialExit = null;
        _ticker?.Stop();
        _ticker = null;
        CancelDemoAnswer();
        _tutorial?.Cancel();
        _tutorial?.Dispose();
        _tutorial = null;
        TutorialShortcutToast.HideImmediately();
        TutorialOffer.IsVisible = false;
        // 延迟恢复全局快捷键，避免尚未松开的跟练按键触发真实操作。
        if (_hotkeySuspension is { } suspension)
        {
            AssistantHotkeyService.SuspendedShortcutPressed -= OnSuspendedShortcutPressed;
            _hotkeySuspension = null;
            DispatcherTimer.RunOnce(suspension.Dispose, TimeSpan.FromMilliseconds(900));
        }
        _recording = false;
        _keycaps.Clear();
        _stepBars.Clear();
        KeycapHost.Children.Clear();
        TipProgress.Children.Clear();
        TutorialOverlay.IsVisible = false;
        TutorialOverlay.Opacity = 1;
        TutorialOverlay.IsHitTestVisible = true;
        TutorialScene.RenderTransform = null;
        SkipTutorial.Opacity = 1;
        SkipTutorial.IsHitTestVisible = true;
        TipRoot.Opacity = 1;
        if (TipRoot.RenderTransform is TranslateTransform tipOffset) tipOffset.Y = 0;
        WizardChrome.Opacity = 1;
        WizardChrome.IsHitTestVisible = true;
        WizardChrome.IsVisible = true;
        ExitAcrylicMode();
        ResetKeyInput();
    }

    private void CompleteTutorial()
    {
        if (_tutorial == null || _tutorialExit != null) return;
        if (!TutorialOverlay.IsVisible || !AssistantAppearance.Animate)
        {
            FinishTutorialExit();
            return;
        }

        _ticker?.Stop();
        TutorialShortcutToast.HideImmediately();
        TutorialOverlay.Focus();
        TutorialOverlay.IsHitTestVisible = false;
        SkipTutorial.IsHitTestVisible = false;
        WizardChrome.Opacity = 0;
        WizardChrome.IsHitTestVisible = false;
        WizardChrome.IsVisible = true;
        PageScroll.Offset = default;

        var exitOffset = new TranslateTransform();
        TutorialScene.RenderTransform = exitOffset;
        var startOpacity = TutorialOverlay.Opacity;
        var startedAt = Environment.TickCount64;
        _tutorialExit = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _tutorialExit.Tick += (_, _) =>
        {
            var progress = (Environment.TickCount64 - startedAt) / TutorialExitMilliseconds;
            if (progress >= 1 || !AssistantAppearance.Animate)
            {
                FinishTutorialExit();
                return;
            }

            var ease = 1 - Math.Pow(1 - progress, 3);
            WizardChrome.Opacity = ease;
            TutorialOverlay.Opacity = startOpacity * (1 - ease);
            SkipTutorial.Opacity = 1 - ease;
            exitOffset.Y = -12 * ease;
        };
        _tutorialExit.Start();
    }

    private void FinishTutorialExit()
    {
        StopTutorial();
        PageScroll.Offset = default;
        BuildShortcuts();
        NextButton.Focus();
    }

    private void OnSkipTutorial(object? sender, RoutedEventArgs e) => CompleteTutorial();

    private void OnFinishTutorial(object? sender, RoutedEventArgs e) => CompleteTutorial();

    private void OnReplayTutorial(object? sender, RoutedEventArgs e)
    {
        PageScroll.Offset = default;
        StartTutorial();
    }
}
