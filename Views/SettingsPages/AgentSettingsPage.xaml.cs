using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Services.Assistant;
using ClassIsland.AISmartClass.Views;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;

namespace ClassIsland.AISmartClass.Views.SettingsPages;

/// <summary>
/// 岛上助手的独立设置页：语音识别、文字整理与上下文窗口。
/// 这些设置原先挤在助手窗口的折叠面板里，现在按 ClassIsland 设置页的习惯单独成页。
/// </summary>
[SettingsPageInfo(
    "aisettings.agent",
    "AIIsland agent设置",
    "\ue006",
    "\ue006"
)]
public partial class AgentSettingsPage : SettingsPageBase
{
    private readonly AssistantSpeechModel[] _choices = AssistantSpeechModels.SupportsSenseVoice
        ? [AssistantSpeechModel.SenseVoice, AssistantSpeechModel.Whisper]
        : [AssistantSpeechModel.Whisper];

    private ComboBox? _speechBox;
    private TextBlock? _speechStatus;
    private Button? _uninstallButton;
    private ToggleSwitch? _cleanupSwitch;
    private TextBlock? _cleanupNotice;
    private NumericUpDown? _contextWindowBox;
    private ToggleSwitch? _autoCompactSwitch;
    private ToggleSwitch? _saveHistorySwitch;

    private bool _applying;
    private bool _savingHistory;
    private bool _loadingDesktopButton;
    private bool _subscribed;
    private bool _confirmingUninstall;
    private Controls.IslandAssistant.AssistantHostAppearance? _appearance;

    public AgentSettingsPage()
    {
        AvaloniaXamlLoader.Load(this);
        _speechBox = this.FindControl<ComboBox>("SpeechModelBox");
        _speechStatus = this.FindControl<TextBlock>("SpeechModelStatus");
        _uninstallButton = this.FindControl<Button>("UninstallModelButton");
        _cleanupSwitch = this.FindControl<ToggleSwitch>("CleanupEnabledSwitch");
        _cleanupNotice = this.FindControl<TextBlock>("CleanupNotice");
        _contextWindowBox = this.FindControl<NumericUpDown>("ContextWindowBox");
        _autoCompactSwitch = this.FindControl<ToggleSwitch>("AutoCompactSwitch");
        _saveHistorySwitch = this.FindControl<ToggleSwitch>("SaveHistorySwitch");

        if (_speechBox != null)
        {
            _speechBox.ItemsSource = _choices.Select(Describe).ToArray();
            _speechBox.SelectedIndex = Array.IndexOf(_choices, Plugin.AssistantSpeech.Selected);
            _speechBox.SelectionChanged += OnSpeechModelChanged;
        }
        if (_cleanupSwitch != null) _cleanupSwitch.IsCheckedChanged += OnCleanupChanged;
        if (_contextWindowBox != null) _contextWindowBox.ValueChanged += OnContextWindowChanged;
        if (_autoCompactSwitch != null) _autoCompactSwitch.IsCheckedChanged += OnAutoCompactChanged;
        if (_saveHistorySwitch != null) _saveHistorySwitch.IsCheckedChanged += OnSaveHistoryChanged;
        LoadCleanup();
        LoadContext();
        this.FindControl<Border>("DesktopButtonSetting")!.IsVisible = OperatingSystem.IsWindows();
        this.FindControl<Button>("ConfigureShortcuts")!.IsEnabled = OperatingSystem.IsWindows();
        LoadDesktopButton();
        RefreshSpeechStatus();
        RefreshShortcuts();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        _appearance ??= new Controls.IslandAssistant.AssistantHostAppearance(this);
        SettingsPageIconPatcher.PatchNavigationIcon(this);
        if (!_subscribed)
        {
            Plugin.Assistant.Changed += OnAssistantChanged;
            AssistantHotkeyService.Status.PropertyChanged += OnShortcutStatusChanged;
            AssistantAiIslandSettingsTool.AssistantPreferencesChanged += OnExternalPreferencesChanged;
            _subscribed = true;
        }
        ApplyBusyState(Plugin.Assistant.State.CanStart);
        RefreshSpeechStatus();
        LoadContext();
        LoadDesktopButton();
        RefreshShortcuts();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        _appearance?.Dispose(); _appearance = null;
        if (_subscribed)
        {
            Plugin.Assistant.Changed -= OnAssistantChanged;
            AssistantHotkeyService.Status.PropertyChanged -= OnShortcutStatusChanged;
            AssistantAiIslandSettingsTool.AssistantPreferencesChanged -= OnExternalPreferencesChanged;
            _subscribed = false;
        }
    }

    private void OnShortcutStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshShortcuts();

    private void RefreshShortcuts()
    {
        this.FindControl<TextBlock>("ShortcutList")!.Text = AssistantHotkeyService.Status.Help;
        var notice = this.FindControl<TextBlock>("ShortcutNotice")!;
        notice.Text = AssistantHotkeyService.Status.Error;
        notice.IsVisible = AssistantHotkeyService.Status.HasError;
    }

    private async void OnConfigureShortcuts(object? sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (await AssistantHotkeyDialog.ShowAsync(this, Plugin.AssistantHotkeys.SaveAsync))
            ShowToast("快捷键已保存并生效。", ToastKind.Success);
    }

    private static string Describe(AssistantSpeechModel model) => model == AssistantSpeechModel.SenseVoice
        ? "SenseVoice Small INT8（中文优先）"
        : "Whisper small Q8（多语言）";

    private void LoadDesktopButton()
    {
        _loadingDesktopButton = true;
        try { this.FindControl<ToggleSwitch>("DesktopButtonSwitch")!.IsChecked = AssistantDesktopSettings.Load().Enabled; }
        finally { _loadingDesktopButton = false; }
    }

    private void OnDesktopButtonChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingDesktopButton || !OperatingSystem.IsWindows() || sender is not ToggleSwitch toggle) return;
        var previous = AssistantDesktopSettings.Load();
        var enabled = toggle.IsChecked == true;
        try
        {
            (previous with { Enabled = enabled }).Save();
        }
        catch
        {
            LoadDesktopButton();
            ShowToast("无法保存悬浮按钮设置，请检查配置目录权限。", ToastKind.Error);
            return;
        }
        try { AssistantDesktopButton.ApplyEnabled(enabled); }
        catch { ShowToast("无法更新悬浮按钮，请重试或重新启动 ClassIsland。", ToastKind.Error); }
    }

    private void OnExternalPreferencesChanged()
    {
        LoadCleanup();
        LoadContext();
        LoadDesktopButton();
    }

    private void OnAssistantChanged(AssistantState state) => Dispatcher.UIThread.Post(() =>
    {
        ApplyBusyState(state.CanStart);
        RefreshSpeechStatus();
    });

    /// <summary>模型下载与识别期间不允许换模型或卸载，避免文件被占用。</summary>
    private void ApplyBusyState(bool canManage)
    {
        if (_speechBox != null) _speechBox.IsEnabled = canManage;
        if (_uninstallButton != null) _uninstallButton.IsEnabled = canManage;
        if (_cleanupSwitch != null) _cleanupSwitch.IsEnabled = canManage;
        this.FindControl<TextBlock>("BusyNotice")!.IsVisible = !canManage;
    }

    private void RefreshSpeechStatus()
    {
        if (_speechStatus != null) _speechStatus.Text = Plugin.AssistantSpeech.Status;
    }

    private void OnSpeechModelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_applying || _speechBox == null || _speechBox.SelectedIndex < 0) return;
        try
        {
            var model = _choices[_speechBox.SelectedIndex];
            Plugin.Assistant.ManageSpeech(() => Plugin.AssistantSpeech.Select(model));
            RefreshSpeechStatus();
            ShowToast("已切换为 " + Describe(model) + "，下次录音生效。", ToastKind.Success);
        }
        catch (Exception ex)
        {
            _applying = true;
            _speechBox.SelectedIndex = Array.IndexOf(_choices, Plugin.AssistantSpeech.Selected);
            _applying = false;
            RefreshSpeechStatus();
            ShowToast(ex is InvalidOperationException ? ex.Message : "模型设置保存失败，请检查目录权限。", ToastKind.Error);
        }
    }

    private async void OnUninstallModel(object? sender, RoutedEventArgs e)
    {
        if (_confirmingUninstall) return;
        var selected = Plugin.AssistantSpeech.Selected;
        _confirmingUninstall = true;
        try
        {
            if (!await AssistantUiDialogs.ConfirmAsync(this, "卸载语音模型？",
                $"将删除 {Describe(selected)} 的模型文件，保留运行组件。下次语音输入需要重新下载模型。", "卸载模型")) return;
            if (Plugin.AssistantSpeech.Selected != selected)
            { ShowToast("所选模型已变化，请重新操作。"); return; }
            Plugin.Assistant.ManageSpeech(Plugin.AssistantSpeech.UninstallSelected);
            RefreshSpeechStatus();
            ShowToast("所选模型已卸载，下次使用时会重新下载。", ToastKind.Success);
        }
        catch (Exception ex)
        {
            ShowToast(ex is InvalidOperationException
                    ? ex.Message
                    : "卸载未完成，请检查模型文件是否被占用以及目录权限。", ToastKind.Error);
        }
        finally { _confirmingUninstall = false; RefreshSpeechStatus(); }
    }

    private void LoadCleanup()
    {
        _applying = true;
        try
        {
            var enabled = AssistantCleanupSettings.Load().Enabled;
            if (_cleanupSwitch != null) _cleanupSwitch.IsChecked = enabled;
            UpdateCleanupNotice(enabled);
        }
        finally { _applying = false; }
    }

    private void OnCleanupChanged(object? sender, RoutedEventArgs e)
    {
        if (_applying || _cleanupSwitch == null) return;
        var enabled = _cleanupSwitch.IsChecked == true;
        try
        {
            AssistantCleanupSettings.Save(enabled);
            UpdateCleanupNotice(enabled);
            ShowToast(enabled ? "已开启 AI 文字整理，下次语音输入生效。" : "已关闭 AI 文字整理。", ToastKind.Success);
        }
        catch
        {
            _applying = true;
            _cleanupSwitch.IsChecked = !enabled;
            _applying = false;
            UpdateCleanupNotice(!enabled);
            ShowToast("无法保存文字整理设置，请检查配置目录权限。", ToastKind.Error);
        }
    }

    private void UpdateCleanupNotice(bool enabled)
    {
        if (_cleanupNotice == null) return;
        _cleanupNotice.Text = enabled
            ? "开启后，确认前会将转写文字发送给当前 AI 模型整理；确认后才处理你的请求。"
            : "已关闭 AI 整理；转写文字在确认前不会发送给 AI。";
    }

    private void OnOpenAssistant(object? sender, RoutedEventArgs e) => IslandAssistantWindow.Open();
    private void OnOpenWelcomeGuide(object? sender, RoutedEventArgs e)
    {
        try { AgentWelcomeWizard.Open(); }
        catch (Exception ex)
        {
            Logger.Info($"Agent 向导打开失败: {ex.GetType().Name}");
            ShowToast("无法打开使用引导，请重试。", ToastKind.Error);
        }
    }
    private void OnOpenFileDrop(object? sender, RoutedEventArgs e) => AssistantDropWindow.Open();

    private void OnOpenExtensions(object? sender, RoutedEventArgs e) => AssistantExtensionsWindow.Open(TopLevel.GetTopLevel(this) as Window);

    private void LoadContext()
    {
        _applying = true;
        try
        {
            var settings = Plugin.AssistantContext.Settings;
            if (_contextWindowBox != null) _contextWindowBox.Value = settings.ContextWindowTokens;
            if (_autoCompactSwitch != null) _autoCompactSwitch.IsChecked = settings.AutoCompact;
            if (_saveHistorySwitch != null) _saveHistorySwitch.IsChecked = Plugin.Assistant.Sessions?.SaveHistory == true;
            if (this.FindControl<ToggleSwitch>("AutoUploadAgentConversationSwitch") is { } upload)
            {
                var telemetry = Plugin.GetAISettings()?.Telemetry;
                upload.IsEnabled = telemetry != null;
                upload.IsChecked = telemetry?.AutoUploadAgentConversation == true;
            }
            UpdateContextLimitNotice();
        }
        finally { _applying = false; }
    }

    private void OnContextWindowChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_applying || _contextWindowBox == null) return;
        var value = (int)Math.Clamp(_contextWindowBox.Value ?? 0, 0, 2_000_000);
        try
        {
            AssistantContextSettings.Save(Plugin.AssistantContext.Settings with { ContextWindowTokens = value });
            Plugin.AssistantContext.Reload();
            UpdateContextLimitNotice();
            ShowToast(value == 0 ? "已改为按当前模型推断上下文窗口。" :
                $"上下文窗口已设为 {AssistantContextService.FormatTokens(value)} tokens。", ToastKind.Success);
        }
        catch
        {
            LoadContext();
            ShowToast("无法保存上下文设置，请检查配置目录权限。", ToastKind.Error);
        }
    }

    private async void OnSaveHistoryChanged(object? sender, RoutedEventArgs e)
    {
        if (_applying || _savingHistory || _saveHistorySwitch == null || Plugin.Assistant.Sessions is not { } sessions) return;
        var enabled = _saveHistorySwitch.IsChecked == true;
        _savingHistory = true;
        _saveHistorySwitch.IsEnabled = false;
        try
        {
            if (!enabled && !await AssistantUiDialogs.ConfirmAsync(this, "关闭会话保存",
                    "将清除本机历史文件中的对话、摘要和自动备份，本次运行内的会话仍保留。是否继续？", "关闭并清除")) return;
            await sessions.SetSaveHistoryAsync(enabled);
            ShowToast(enabled ? "会话与上下文将自动保存，重启或升级后恢复。" : "已关闭保存并清除本机历史与自动备份。", ToastKind.Success);
        }
        catch (Exception ex) { ShowToast(ex.Message, ToastKind.Error); }
        finally { _savingHistory = false; _saveHistorySwitch.IsEnabled = true; LoadContext(); }
    }

    private void OnAutoCompactChanged(object? sender, RoutedEventArgs e)
    {
        if (_applying || _autoCompactSwitch == null) return;
        var enabled = _autoCompactSwitch.IsChecked == true;
        try
        {
            AssistantContextSettings.Save(Plugin.AssistantContext.Settings with { AutoCompact = enabled });
            Plugin.AssistantContext.Reload();
            UpdateContextLimitNotice();
            ShowToast(enabled ? "已开启：上下文达到 90% 时自动整理。" : "已关闭自动整理上下文。", ToastKind.Success);
        }
        catch
        {
            LoadContext();
            ShowToast("无法保存上下文设置，请检查配置目录权限。", ToastKind.Error);
        }
    }

    private void OnAutoUploadAgentConversationChanged(object? sender, RoutedEventArgs e)
    {
        if (_applying || sender is not ToggleSwitch toggle ||
            Plugin.GetAISettings() is not { Telemetry: { } telemetry } settings) return;
        var previous = telemetry.AutoUploadAgentConversation;
        var enabled = toggle.IsChecked == true;
        if (previous == enabled) return;
        try
        {
            telemetry.AutoUploadAgentConversation = enabled;
            Plugin.SaveAISettingsFile(settings);
            ShowToast(enabled ? "已开启自动上传脱敏问答。" : "已关闭自动上传脱敏问答。", ToastKind.Success);
        }
        catch
        {
            telemetry.AutoUploadAgentConversation = previous;
            LoadContext();
            ShowToast("无法保存上传设置，请检查配置目录权限。", ToastKind.Error);
        }
    }

    private void UpdateContextLimitNotice()
    {
        var notice = this.FindControl<TextBlock>("ContextLimitNotice");
        if (notice == null) return;
        var settings = Plugin.AssistantContext.Settings;
        var limit = Plugin.AssistantContext.ResolveLimit();
        var model = Plugin.GetAISettings()?.Model;
        var source = settings.ContextWindowTokens > 0
            ? "手动设置"
            : string.IsNullOrWhiteSpace(model) ? "按默认模型推断" : $"按 {model} 推断";
        notice.Text = $"当前窗口 {AssistantContextService.FormatTokens(limit)} tokens（{source}）；" +
                      $"达到 90% {(settings.AutoCompact ? "自动整理" : "不自动整理")}。";
    }

    private void ShowToast(string message, ToastKind kind = ToastKind.Info)
        => this.FindControl<ToastHostControl>("Toast")?.Show(message, kind);

    private void OnOpenAISettings(object? sender, RoutedEventArgs e)
    {
        try
        {
            var navigation = IAppHost.TryGetService<IUriNavigationService>();
            if (navigation == null) { ShowToast("设置入口暂不可用，请从 ClassIsland 设置中打开 AIIsland 设置。", ToastKind.Error); return; }
            navigation.NavigateWrapped(new Uri("classisland://app/settings/aisettings.aisettingspage"), out _);
        }
        catch { ShowToast("打开 AIIsland 设置失败，请重试。", ToastKind.Error); }
    }
}
