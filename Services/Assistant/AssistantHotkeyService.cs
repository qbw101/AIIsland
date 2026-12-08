using Avalonia.Threading;
using ClassIsland.AISmartClass.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Hosting;

namespace ClassIsland.AISmartClass.Services.Assistant;

public sealed class AssistantShortcutStatus : ObservableObject
{
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;
    internal bool AreAllRegistered { get; private set; }
    public string Help => string.Join('\n', AssistantHotkeyService.Bindings.Select(item => $"{item.Label} · {AssistantHotkeySettings.ActionLabel(item.Shortcut)}"));
    public string Reject => AssistantHotkeyService.Label(AssistantShortcut.Reject);

    internal void SetRegistration(string message, bool areAllRegistered)
    {
        Error = message;
        AreAllRegistered = areAllRegistered;
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }

    internal void RefreshBindings()
    {
        OnPropertyChanged(nameof(Help));
        OnPropertyChanged(nameof(Reject));
    }
}

internal sealed class AssistantHotkeyService(IslandAssistantService assistant, Func<string?> configurationDirectory) : IHostedService, IDisposable
{
    internal static AssistantShortcutStatus Status { get; } = new();
    private static IReadOnlyList<AssistantHotkeyBinding> _bindings = AssistantHotkeySettings.Defaults;
    private static int _suspensions;
    internal static IReadOnlyList<AssistantHotkeyBinding> Bindings => Volatile.Read(ref _bindings);
    internal static string Label(AssistantShortcut shortcut) => Bindings.Single(binding => binding.Shortcut == shortcut).Label;
    internal static event Action<AssistantShortcut>? SuspendedShortcutPressed;

    /// <summary>欢迎向导教学期间暂停响应全局快捷键，避免演示按键真的触发录音或打开窗口。</summary>
    internal static bool IsSuspended => Volatile.Read(ref _suspensions) > 0;

    internal static IDisposable Suspend()
    {
        Interlocked.Increment(ref _suspensions);
        return new Suspension();
    }

    private sealed class Suspension : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Interlocked.Decrement(ref _suspensions);
        }
    }

    private readonly AssistantShortcutController _controller = new(assistant, IslandAssistantWindow.Open);
    private readonly SemaphoreSlim _update = new(1);
    private WindowsAssistantHotkeys? _native;
    private volatile bool _stopped;
    private string ConfigDirectory => configurationDirectory() ?? throw new InvalidOperationException("AIIsland 配置目录尚未就绪。");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _update.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await StartNativeAsync(cancellationToken).ConfigureAwait(false); }
        finally { _update.Release(); }
    }

    private async Task StartNativeAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            SetError("当前平台暂不支持全局快捷键，请从组件设置打开助手。");
            return;
        }
        var initial = AssistantHotkeySettings.Defaults;
        var loadError = "";
        try { initial = AssistantHotkeySettings.Load(ConfigDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            loadError = "无法读取已保存的快捷键，当前使用默认配置。";
            Logger.Info($"快捷键配置读取失败：{ex.GetType().Name}");
        }
        _native = new WindowsAssistantHotkeys(shortcut =>
        {
            if (IsSuspended)
            {
                // Windows 注册的快捷键可能不会送达向导的普通键盘事件。
                var listener = SuspendedShortcutPressed;
                if (listener != null) Post(() => listener(shortcut));
                return;
            }
            Post(() =>
            {
                if (IsSuspended) return;
                if (IslandAssistantWindow.ScreenshotInProgress && shortcut != AssistantShortcut.Cancel) return;
                switch (shortcut)
                {
                    case AssistantShortcut.Regenerate: _ = _controller.RegenerateAsync(); break;
                    case AssistantShortcut.FileDrop: AssistantDropWindow.Open(); break;
                    case AssistantShortcut.Screenshot: _ = IslandAssistantWindow.StartScreenshotAsync(); break;
                    case AssistantShortcut.Open: _controller.Open(); break;
                    case AssistantShortcut.Talk: _controller.BeginTalk(); break;
                    case AssistantShortcut.Cancel: if (!IslandAssistantWindow.CancelManualScreenshot()) _controller.Cancel(); break;
                    case AssistantShortcut.Confirm: _ = _controller.ConfirmAsync(); break;
                    case AssistantShortcut.Reject: _controller.Reject(); break;
                }
            });
        }, () => Post(_controller.EndTalk), initial);
        try
        {
            var occupied = await _native.StartAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            Publish(initial, loadError + (occupied.Length == 0 ? "" : $"{string.Join("、", occupied)} 注册失败，可能被系统或其他应用占用。可在快捷键设置中更改。"), occupied.Length == 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { Dispose(); throw; }
        catch (Exception ex)
        {
            Dispose();
            SetError("全局快捷键初始化失败，请从组件设置打开助手。");
            Logger.Info($"助手全局快捷键不可用: {ex.GetType().Name}");
        }
    }

    internal async Task SaveAsync(IReadOnlyList<AssistantHotkeyBinding> requested)
    {
        var next = AssistantHotkeySettings.Validate(requested);
        await _update.WaitAsync().ConfigureAwait(false);
        try
        {
            var native = _native;
            if (_stopped || native == null) throw new InvalidOperationException("全局快捷键服务尚未就绪。");
            var conflicts = await native.ApplyAsync(next, () => AssistantHotkeySettings.Save(ConfigDirectory, next)).ConfigureAwait(false);
            if (conflicts.Length > 0) throw new InvalidOperationException($"{string.Join("、", conflicts)} 注册失败，可能被系统或其他应用占用。");
            Publish(next, "", true);
        }
        finally { _update.Release(); }
    }

    private void Publish(IReadOnlyList<AssistantHotkeyBinding> bindings, string error, bool areAllRegistered)
    {
        Volatile.Write(ref _bindings, bindings);
        Dispatcher.UIThread.Post(() =>
        {
            Status.SetRegistration(error, areAllRegistered);
            Status.RefreshBindings();
            assistant.RefreshShortcutHints();
        });
    }

    private void Post(Action action) => Dispatcher.UIThread.Post(() => { if (!_stopped) action(); });
    private static void SetError(string message) => Dispatcher.UIThread.Post(() => Status.SetRegistration(message, false));

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        Dispatcher.UIThread.Post(() =>
        {
            IslandAssistantWindow.CancelManualScreenshot();
            AssistantDropWindow.CloseCurrent();
        });
        assistant.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _stopped = true;
        _native?.Dispose();
        _native = null;
    }
}
