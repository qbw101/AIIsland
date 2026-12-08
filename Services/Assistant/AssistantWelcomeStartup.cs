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
    private readonly string _setupVersionPath = Path.Combine(folder, $"assistant-welcome-setup-{version}");
    private bool _seenThisRun;
    private bool _setupCompletedThisRun;

    public AssistantWelcomeStartup(string folder) : this(folder, GetPluginVersion()) { }

    internal bool HasSeenAgent => Volatile.Read(ref _seenThisRun) || File.Exists(_seenPath);

    internal Guide StartupGuide => Volatile.Read(ref _setupCompletedThisRun) ? Guide.None
        : !_hadSettings ? Guide.Original
        : HasSeenAgent || File.Exists(_setupVersionPath) ? Guide.None : Guide.Agent;

    internal void MarkSeen()
    {
        Volatile.Write(ref _seenThisRun, true);
        SaveMarker(_seenPath);
    }

    internal void MarkSetupCompleted()
    {
        Volatile.Write(ref _setupCompletedThisRun, true);
        SaveMarker(_setupVersionPath);
    }

    internal Action WaitForMainWindow(Window mainWindow, object? hostSettings, Action openAgent)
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
            openAgent();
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
        try
        {
            Directory.CreateDirectory(folder);
            using var marker = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (Exception ex) { Logger.Info($"记录欢迎向导状态失败: {ex.GetType().Name}"); }
    }

    private static Version GetPluginVersion()
    {
        var assembly = typeof(AssistantWelcomeStartup).Assembly;
        return Version.TryParse(assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version, out var version)
            ? version : assembly.GetName().Version!;
    }
}
