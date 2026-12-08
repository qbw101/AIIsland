using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Services.Assistant;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Views;

public partial class IslandAssistantWindow
{
    private const string ScreenshotUnavailable = "截图需要已确认支持读图的模型。请在 AI 设置中检测当前模型的图片识别能力。";
    private static CancellationTokenSource? _manualScreenshot;
    internal static bool IsCapturingScreen { get; private set; }
    internal static bool ScreenshotInProgress => _manualScreenshot != null || IsCapturingScreen;
    internal static bool CanUseScreenshots => OperatingSystem.IsWindows()
        && Plugin.GetAISettings() is { } settings && VisionCapabilityService.Evaluate(settings).IsConfirmedSupported;
    internal static string ScreenshotHint => CanUseScreenshots
        ? $"截图提问 ({AssistantHotkeyService.Label(AssistantShortcut.Screenshot)})" : ScreenshotUnavailable;
    private readonly Dictionary<Guid, Bitmap> _screenshotThumbnails = [];

    private async void OnScreenshot(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await StartScreenshotAsync();

    internal static bool CancelManualScreenshot()
    {
        if (_manualScreenshot == null) return false;
        _manualScreenshot.Cancel();
        return true;
    }

    internal static async Task StartScreenshotAsync()
    {
        if (_manualScreenshot != null || IsCapturingScreen) return;
        if (!CanUseScreenshots)
        {
            Open();
            _instance?.ShowToast(ScreenshotUnavailable);
            return;
        }
        var assistant = Plugin.Assistant;
        if (!assistant.State.CanStart || _instance is { CanReceiveFiles: false })
        {
            Open();
            _instance?.ShowToast("请先结束当前任务，再截图提问。");
            return;
        }

        var session = assistant.Sessions?.Current.Id;
        using var cancellation = new CancellationTokenSource();
        _manualScreenshot = cancellation;
        var ct = cancellation.Token;
        try
        {
            while (true)
            {
                var screenshot = await CaptureDesktopAsync(interactive: true, display: null, ct);
                if (screenshot == null) return;
                CheckScreenshotState(assistant, session, ct);
                Open();
                var owner = _instance!;
                var review = new AssistantScreenshotReview(screenshot);
                using var closeOnCancel = ct.Register(() => Dispatcher.UIThread.Post(() =>
                {
                    if (review.IsVisible) review.Close(AssistantScreenshotReview.Result.Cancel);
                }));
                var result = await review.ShowDialog<AssistantScreenshotReview.Result>(owner);
                if (result == AssistantScreenshotReview.Result.Retake) continue;
                if (result != AssistantScreenshotReview.Result.Add || owner._closed) return;
                CheckScreenshotState(assistant, session, ct);
                await assistant.StageScreenshotAsync(review.Screenshot.Png, review.Screenshot.Info, session, ct);
                if (!owner._closed)
                {
                    owner.SyncAttachments(assistant.State.StagedAttachments);
                    owner.RefreshAttachmentCards();
                    owner.FocusComposer();
                    owner.ShowToast("截图已加入附件，发送消息时会一同提交。", ToastKind.Success);
                }
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Info($"助手截图未完成: {ex.GetType().Name}");
            Open();
            _instance?.ShowToast(ex is InvalidOperationException ? ex.Message : "截图未完成，请重试。", ToastKind.Error);
        }
        finally { _manualScreenshot = null; }
    }

    private static void CheckScreenshotState(IslandAssistantService assistant, Guid? session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanUseScreenshots) throw new InvalidOperationException(ScreenshotUnavailable);
        if (!assistant.State.CanStart || assistant.Sessions?.Current.Id != session)
            throw new InvalidOperationException("会话或任务已变化，请重新截图。");
    }

    internal static async Task<AssistantScreenshot> CaptureForModelAsync(bool foregroundWindow, int? display, CancellationToken ct)
    {
        var pending = await Dispatcher.UIThread.InvokeAsync(() => CaptureDesktopAsync(false, display, ct, foregroundWindow),
            DispatcherPriority.Normal, ct);
        var screenshot = await pending.ConfigureAwait(false);
        return screenshot ?? throw new InvalidOperationException("没有可截取的显示器。");
    }

    private static async Task<AssistantScreenshot?> CaptureDesktopAsync(bool interactive, int? display, CancellationToken ct,
        bool foregroundWindow = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanUseScreenshots) throw new InvalidOperationException(ScreenshotUnavailable);
        if (IsCapturingScreen) throw new InvalidOperationException("已有截图正在进行，请稍后重试。");
        var windows = AssistantDesktopButton.GetScreenshotWindows().ToList();
        if (AssistantDropWindow.VisibleWindow is { } drop) windows.Add(drop);
        if (_instance is { IsVisible: true } window) windows.Add(window);
        var active = windows.FirstOrDefault(w => w.IsActive);
        var probe = windows.Count == 0 ? new Window() : null;
        var screens = (probe ?? windows[0]).Screens;
        var hidden = new List<Window>();
        IsCapturingScreen = true;
        try
        {
            foreach (var visible in windows)
            {
                hidden.Add(visible);
                visible.Hide();
            }
            var selection = interactive ? await AssistantScreenshotSelection.SelectAsync(screens, ct)
                : foregroundWindow ? SelectForegroundWindow(screens) : SelectDisplay(screens, display);
            if (selection == null) return null;
            if (!CanUseScreenshots) throw new InvalidOperationException(ScreenshotUnavailable);
            return await Task.Run(() =>
            {
                WindowsAssistantScreenshot.CheckWindow(selection.WindowHandle);
                return WindowsAssistantScreenshot.Capture(selection.Area, selection.Source, ct);
            }, ct);
        }
        finally
        {
            IsCapturingScreen = false;
            probe?.Close();
            foreach (var visible in hidden)
            {
                if (visible.TryGetPlatformHandle() == null || visible.IsVisible) continue;
                var activate = visible.ShowActivated;
                try { visible.ShowActivated = false; visible.Show(); }
                finally { visible.ShowActivated = activate; }
            }
            if (active is { IsVisible: true }) active.Activate();
        }
    }

    private static AssistantScreenshotSelection SelectDisplay(Screens screens, int? display)
    {
        var monitors = screens.All.DistinctBy(s => s.Bounds).ToArray();
        if (monitors.Length == 0) throw new InvalidOperationException("找不到可截图的显示器。");
        var index = display.HasValue ? display.Value - 1
            : Array.FindIndex(monitors, screen => screen.Bounds.Contains(WindowsAssistantScreenshot.CursorPosition()));
        if (index < 0 && !display.HasValue) index = Array.FindIndex(monitors, screen => screen.IsPrimary);
        if (index < 0 || index >= monitors.Length)
            throw new InvalidOperationException($"请选择存在的显示器，当前可用范围为 1–{monitors.Length}。");
        return new(monitors[index].Bounds, $"显示器 {index + 1}");
    }

    private static AssistantScreenshotSelection SelectForegroundWindow(Screens screens)
    {
        if (screens.All.Count == 0) throw new InvalidOperationException("找不到可截图的显示器。");
        var target = WindowsAssistantScreenshot.ForegroundWindow()
            ?? throw new InvalidOperationException("当前没有可截取的前台窗口。");
        return AssistantScreenshotSelection.ForWindow(target,
            AssistantScreenshotSelection.DesktopBounds(screens.All.Select(screen => screen.Bounds)));
    }

    private Bitmap? ScreenshotThumbnail(AssistantAttachment attachment)
    {
        if (attachment.Screenshot == null) return null;
        if (_screenshotThumbnails.TryGetValue(attachment.Id, out var cached)) return cached;
        try
        {
            using var input = Plugin.AssistantAttachments.OpenImageSnapshot(attachment.Id);
            return _screenshotThumbnails[attachment.Id] = Bitmap.DecodeToWidth(input, 144);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private void PruneScreenshotThumbnails(IReadOnlyList<AssistantAttachment> attachments)
    {
        foreach (var id in _screenshotThumbnails.Keys.Where(id => !attachments.Any(a => a.Id == id)).ToArray())
        {
            _screenshotThumbnails.Remove(id, out var bitmap);
            bitmap?.Dispose();
        }
    }
}
