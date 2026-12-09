using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ClassIsland.Core.Helpers.UI;

namespace ClassIsland.AISmartClass.Services;

internal sealed class ClassIslandWelcomeIntegration : IDisposable
{
    private const string WelcomeWindowType = "ClassIsland.Views.WelcomeWindow";
    private const string RefreshingPageType = "ClassIsland.Views.WelcomePages.RefreshingPage";
    private readonly IDisposable _windowOpened;
    private readonly IDisposable _buttonClicked;
    private readonly Action _recordOnboardingCompleted;
    private readonly bool _isOnboardingLaunch;
    private readonly HashSet<Window> _onboardingWindows = new();

    internal event Action? OnboardingCompleted;

    internal ClassIslandWelcomeIntegration(Action recordOnboardingCompleted, bool isOnboardingLaunch)
    {
        _recordOnboardingCompleted = recordOnboardingCompleted;
        _isOnboardingLaunch = isOnboardingLaunch;
        // ClassIsland does not expose public events from IRefreshingService.
        _windowOpened = Window.WindowOpenedEvent.AddClassHandler(
            typeof(Window), OnWindowOpened, RoutingStrategies.Direct);
        _buttonClicked = Button.ClickEvent.AddClassHandler(
            typeof(Button), OnButtonClicked, RoutingStrategies.Bubble);
    }

    internal void ObserveOpenWindows()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime) return;
        foreach (var window in lifetime.Windows.ToArray())
            if (window.IsVisible) Observe(window);
    }

    private void OnWindowOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is Window window) Observe(window);
    }

    private void Observe(Window window)
    {
        if (!IsClassIslandType(window, WelcomeWindowType)
            || !ReadFlag(window, "IsOnboarding") || !(_isOnboardingLaunch || ReadFlag(window, "IsRefreshing"))
            || !_onboardingWindows.Add(window)) return;

        window.Closing += OnOnboardingClosing;
        window.Closed += OnOnboardingClosed;
    }

    private void OnOnboardingClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.Cancel || e.CloseReason != WindowCloseReason.WindowClosing || sender is not Window window) return;
        var model = window.GetType().GetProperty("ViewModel")?.GetValue(window);
        if (model == null || !ReadFlag(model, "IsWizardCompleted") || ReadFlag(model, "IsManuallyRestarted")) return;

        // Record before the window closes. ClassIsland may restart immediately after it closes.
        try
        {
            _recordOnboardingCompleted();
            OnboardingCompleted?.Invoke();
        }
        catch (Exception ex) { Logger.Error($"记录 ClassIsland 迎新状态失败: {ex.GetType().Name}"); }
    }

    private void OnOnboardingClosed(object? sender, EventArgs e)
    {
        if (sender is Window window) Detach(window);
    }

    private static void OnButtonClicked(object? sender, RoutedEventArgs e)
    {
        var settings = Plugin.GetAISettings();
        if (settings is not { ClearApiKeyOnClassIslandRefresh: true } || string.IsNullOrEmpty(settings.ApiKey)
            || sender is not Button button || !ReferenceEquals(e.Source, button)
            || button.GetType() != typeof(Button) || !button.Classes.Contains("accent")
            || !button.GetVisualAncestors().Any(parent => IsClassIslandType(parent, RefreshingPageType))) return;

        try
        {
            // This source's class handler runs before RefreshingPage.ButtonNext_OnClick starts the backup.
            if (ClearApiKey(settings, current => Plugin.SaveAISettingsFile(current)))
                Plugin.SyncAISettings(settings);
        }
        catch (Exception ex)
        {
            e.Handled = true;
            Logger.Error($"翻新前清除 API Key 失败: {ex.GetType().Name}");
            button.ShowErrorToast("无法清除 AIIsland 的 API Key。请检查插件配置目录权限后重试翻新。");
        }
    }

    internal static bool ClearApiKey(Models.AISettings settings, Action<Models.AISettings> save)
    {
        if (!settings.ClearApiKeyOnClassIslandRefresh || string.IsNullOrEmpty(settings.ApiKey)) return false;
        var key = settings.ApiKey;
        settings.ApiKey = "";
        try { save(settings); }
        catch
        {
            settings.ApiKey = key;
            throw;
        }

        return true;
    }

    private static bool IsClassIslandType(object instance, string fullName)
    {
        var type = instance.GetType();
        return type.FullName == fullName && type.Assembly.GetName().Name == "ClassIsland";
    }

    private static bool ReadFlag(object instance, string name) =>
        instance.GetType().GetProperty(name, typeof(bool))?.GetValue(instance) is true;

    private void Detach(Window window)
    {
        window.Closing -= OnOnboardingClosing;
        window.Closed -= OnOnboardingClosed;
        _onboardingWindows.Remove(window);
    }

    public void Dispose()
    {
        _windowOpened.Dispose();
        _buttonClicked.Dispose();
        foreach (var window in _onboardingWindows.ToArray()) Detach(window);
    }
}
