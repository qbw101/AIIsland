using System.ComponentModel;
using System.IO;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed class AssistantWelcomeStartup(string folder, Version version)
{
    internal enum Guide { Original, Agent, None }

    // Capture this before the host or a settings page can write a fresh configuration.
    private readonly bool _hadSettings = File.Exists(Path.Combine(folder, "aisettings.json"));
    private readonly string _seenPath = Path.Combine(folder, "assistant-welcome-seen-v1");
    private const string SetupMarkerPrefix = "assistant-welcome-setup-";
    private readonly string _setupVersionPath = Path.Combine(folder, $"{SetupMarkerPrefix}{version}");
    private readonly string _firstRunPath = Path.Combine(folder, "assistant-welcome-first-run-pending");
    private readonly string _onboardingOfferPath = Path.Combine(folder, "assistant-welcome-onboarding-offer");
    private readonly string _legacyOnboardingDecisionPath = Path.Combine(folder, "assistant-welcome-onboarding-answered");
    private bool _seenThisRun;
    private bool _setupCompletedThisRun;

    public AssistantWelcomeStartup(string folder) : this(folder, GetPluginVersion()) { }

    internal bool HasSeenAgent => Volatile.Read(ref _seenThisRun) || File.Exists(_seenPath);
    internal bool IsFirstRunRequested => File.Exists(_firstRunPath);
    internal bool HasOnboardingOffer => File.Exists(_onboardingOfferPath);

    internal Guide StartupGuide => Volatile.Read(ref _setupCompletedThisRun) ? Guide.None
        : IsFirstRunRequested || !_hadSettings ? Guide.Original
        : HasSeenAgent || File.Exists(_setupVersionPath) ? Guide.None : Guide.Agent;

    internal void MarkSeen()
    {
        Volatile.Write(ref _seenThisRun, true);
        SaveMarker(_seenPath);
    }

    internal void MarkSetupCompleted()
    {
        if (IsFirstRunRequested)
        {
            WriteMarker(_setupVersionPath);
            File.Delete(_firstRunPath);
        }
        else SaveMarker(_setupVersionPath);
        Volatile.Write(ref _setupCompletedThisRun, true);
    }

    internal void MarkOnboardingCompleted(bool showPrompt = true, bool isContinuing = false)
    {
        // Earlier local test builds could ask before ClassIsland restarted to continue onboarding.
        var alreadyAnswered = isContinuing && File.Exists(_legacyOnboardingDecisionPath);
        File.Delete(_legacyOnboardingDecisionPath);
        if (showPrompt && !IsFirstRunRequested && !alreadyAnswered)
            WriteMarker(_onboardingOfferPath);
        else
            DismissOnboardingOffer();
    }

    internal bool ShouldShowOnboardingOffer(bool showPrompt)
    {
        if (!HasOnboardingOffer) return false;
        if (showPrompt) return true;
        DismissOnboardingOffer();
        return false;
    }

    internal void DismissOnboardingOffer() => File.Delete(_onboardingOfferPath);

    internal void RequestFirstRun()
    {
        WriteMarker(_firstRunPath);
        foreach (var marker in Directory.EnumerateFiles(folder, SetupMarkerPrefix + "*"))
            File.Delete(marker);
        File.Delete(_seenPath);
        Volatile.Write(ref _seenThisRun, false);
        Volatile.Write(ref _setupCompletedThisRun, false);
    }

    internal Action WaitForMainWindow(Window mainWindow, object? hostSettings, Action openGuide)
    {
        // ClassIsland's tray toggle can hide the main interface while its Window stays open.
        const string visibilitySettingName = "IsMainWindowVisible";
        var visibilitySetting = hostSettings?.GetType().GetProperty(visibilitySettingName, typeof(bool));
        var settingsChanges = hostSettings as INotifyPropertyChanged;
        var waiting = true;
        mainWindow.PropertyChanged += WindowChanged;
        mainWindow.Closed += WindowClosed;
        if (settingsChanges != null) settingsChanges.PropertyChanged += SettingsChanged;
        ScheduleCheck();
        return Stop;

        void ScheduleCheck() => Dispatcher.UIThread.Post(() =>
        {
            if (!waiting) return;
            if (StartupGuide != Guide.Agent)
            {
                Stop();
                return;
            }

            if (!mainWindow.IsVisible || mainWindow.WindowState == WindowState.Minimized
                || visibilitySetting?.GetValue(hostSettings) is false) return;

            Stop();
            openGuide();
        }, DispatcherPriority.Background);

        void WindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Window.IsVisibleProperty || e.Property == Window.WindowStateProperty) ScheduleCheck();
        }

        void SettingsChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == visibilitySettingName) ScheduleCheck();
        }

        void WindowClosed(object? sender, EventArgs e) => Stop();

        void Stop()
        {
            if (!waiting) return;
            waiting = false;
            mainWindow.PropertyChanged -= WindowChanged;
            mainWindow.Closed -= WindowClosed;
            if (settingsChanges != null) settingsChanges.PropertyChanged -= SettingsChanged;
        }
    }

    private void SaveMarker(string path)
    {
        try { WriteMarker(path); }
        catch (Exception ex) { Logger.Info($"记录欢迎向导状态失败: {ex.GetType().Name}"); }
    }

    private void WriteMarker(string path)
    {
        Directory.CreateDirectory(folder);
        using var marker = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
    }

    private static Version GetPluginVersion()
    {
        var assembly = typeof(AssistantWelcomeStartup).Assembly;
        return Version.TryParse(assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version, out var version)
            ? version : assembly.GetName().Version!;
    }
}
