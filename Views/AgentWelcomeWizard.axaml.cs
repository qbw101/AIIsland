using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using ClassIsland.AISmartClass.Models;
using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Services.Assistant;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using ClassIsland.AISmartClass.Services.WebSearch;
using ClassIsland.AISmartClass.Views.SettingsPages;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using FluentAvalonia.UI.Controls;
using InputKey = Avalonia.Input.Key;

namespace ClassIsland.AISmartClass.Views;

public sealed partial class AgentWelcomeWizard : Window
{
    private enum Step { Welcome, Checks, Shortcuts, Experience }
    private sealed record ModelConfig(string Endpoint, string Key, string Model)
    {
        public ApiConnectionTester.Result Validation => ApiConnectionTester.ValidateFields(Endpoint, Key, Model);
    }

    private static AgentWelcomeWizard? _instance;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly AgentWelcomeAnimation _demo;
    private readonly WizardPageTransition _transition = new();
    private readonly WizardContentEntrance _contentEntrance = new();
    private readonly TranslateTransform _tabIndicatorOffset = new();
    private double _tabIndicatorPosition;
    private Step _step;
    private bool _closed;
    private bool _runningCheck;
    private bool _loadingDesktopButton;
    private bool _hostChecked;
    private bool _checkingHost;
    private string? _hostError;
    private string? _runtimeProgress;
    private string? _runtimeError;
    private (ModelConfig Config, bool Success)? _connection;
    private (ModelConfig Config, string Message)? _vision;
    private (WebSearchConfig Config, bool Success, string Message)? _search;
    private AssistantSpeechModel? _failedSpeechDownload;

    public AgentWelcomeWizard()
    {
        InitializeComponent();
        DesktopButtonSetting.IsVisible = OperatingSystem.IsWindows();
        _demo = new AgentWelcomeAnimation();
        TabIndicator.RenderTransform = _tabIndicatorOffset;
        ShowStep(Step.Welcome);
        StepTabs.SelectionChanged += OnTabSelected;
        StepTabs.SizeChanged += (_, _) => PositionTabIndicator(_tabIndicatorPosition);
        StepTabs.AddHandler(KeyDownEvent, OnTabKeyDown, RoutingStrategies.Tunnel);
    }

    internal static void Open()
    {
        if (_instance is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var wizard = new AgentWelcomeWizard();
        _instance = wizard;
        try
        {
            wizard.Show();
        }
        catch
        {
            _instance = null;
            wizard.Close();
            throw;
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        Plugin.AISettingsChanged += SettingsChanged;
        AssistantHotkeyService.Status.PropertyChanged += ShortcutsChanged;
        AssistantDesktopButton.EnabledChanged += UpdateDesktopButton;
        Activated += OnActivated;
        Deactivated += OnDeactivated;
        _contentEntrance.Start(PageFor(_step), static () => AssistantAppearance.Animate);
        base.OnOpened(e);
        IAppHost.TryGetService<AssistantWelcomeStartup>()?.MarkSeen();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        StopTutorial();
        _contentEntrance.Stop();
        _transition.Finish();
        _lifetime.Cancel();
        _lifetime.Dispose();
        Plugin.AISettingsChanged -= SettingsChanged;
        AssistantHotkeyService.Status.PropertyChanged -= ShortcutsChanged;
        AssistantDesktopButton.EnabledChanged -= UpdateDesktopButton;
        Activated -= OnActivated;
        Deactivated -= OnDeactivated;
        if (ReferenceEquals(_instance, this)) _instance = null;
        base.OnClosed(e);
    }

    private void SettingsChanged(AISettings _) => Dispatcher.UIThread.Post(Refresh);
    private void ShortcutsChanged(object? sender, PropertyChangedEventArgs e) => Refresh();
    private void OnActivated(object? sender, EventArgs e) => Refresh();

    private void ShowStep(Step step)
    {
        StopTutorial();
        var previous = _step;
        var indicatorStart = _tabIndicatorPosition;
        _contentEntrance.Stop();
        _transition.Finish();
        _step = step;
        StepTabs.SelectedIndex = (int)step;
        if (step == Step.Welcome) WelcomeDemo.Content = _demo;
        WatchIntroVideoButton.IsVisible = step == Step.Welcome;
        PreviousButton.IsVisible = step != Step.Welcome;
        ActionNotice.Text = "";
        ExperienceStatus.IsVisible = false;
        PageScroll.Offset = default;
        Refresh();

        if (step == Step.Checks && !_hostChecked) CheckHost();
        if (step == Step.Shortcuts && !_tutorialOffered) StartTutorial();

        var nextPage = PageFor(step);
        if (step != previous && IsVisible && AssistantAppearance.Animate)
        {
            PositionTabIndicator(indicatorStart);
            _transition.Start(PageFor(previous), nextPage, step > previous, () =>
            {
                PositionTabIndicator((int)step);
                if (previous == Step.Welcome) WelcomeDemo.Content = null;
            }, static () => AssistantAppearance.Animate,
                progress => PositionTabIndicator(indicatorStart + ((int)step - indicatorStart) * progress));
            _contentEntrance.Start(nextPage, static () => AssistantAppearance.Animate);
            return;
        }

        PositionTabIndicator((int)step);
        WelcomePage.IsVisible = step == Step.Welcome;
        ChecksPage.IsVisible = step == Step.Checks;
        ShortcutsPage.IsVisible = step == Step.Shortcuts;
        ExperiencePage.IsVisible = step == Step.Experience;
        nextPage.Opacity = 1;
        if (step != Step.Welcome) WelcomeDemo.Content = null;
    }

    private void OnTabSelected(object? sender, SelectionChangedEventArgs e)
    {
        var index = StepTabs.SelectedIndex;
        if (index >= 0 && index != (int)_step) ShowStep((Step)index);
    }

    private void OnTabKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return;
        var count = StepTabs.Items.Count;
        var current = StepTabs.SelectedIndex;
        var next = e.Key switch
        {
            InputKey.Left => (current + count - 1) % count,
            InputKey.Right => (current + 1) % count,
            InputKey.Home => 0,
            InputKey.End => count - 1,
            _ => -1
        };
        if (next < 0) return;

        StepTabs.SelectedIndex = next;
        (StepTabs.SelectedItem as Control)?.Focus(NavigationMethod.Directional);
        e.Handled = true;
    }

    private void PositionTabIndicator(double step)
    {
        _tabIndicatorPosition = step;
        _tabIndicatorOffset.X = StepTabs.Bounds.Width * step / StepTabs.Items.Count;
    }

    private Control PageFor(Step step) => step switch
    {
        Step.Welcome => WelcomePage,
        Step.Checks => ChecksPage,
        Step.Shortcuts => ShortcutsPage,
        _ => ExperiencePage
    };

    private void Refresh()
    {
        if (_closed) return;
        NextButton.Content = _step switch
        {
            Step.Welcome => "检查我的配置",
            Step.Checks => "观看语音教学",
            Step.Shortcuts => "下一步",
            _ => "完成"
        };
        if (_step == Step.Checks)
        {
            if (DesktopButtonSetting.IsVisible) UpdateDesktopButton(AssistantDesktopSettings.Load().Enabled);
            BuildChecks();
        }
        if (_step == Step.Shortcuts) BuildShortcuts();
        if (_step == Step.Experience) BuildExperience();
    }

    private void UpdateDesktopButton(bool enabled)
    {
        _loadingDesktopButton = true;
        try { DesktopButtonSwitch.IsChecked = enabled; }
        finally { _loadingDesktopButton = false; }
    }

    private void OnDesktopButtonChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingDesktopButton || !DesktopButtonSetting.IsVisible || _closed) return;
        try { AssistantDesktopButton.SetEnabled(DesktopButtonSwitch.IsChecked == true); }
        catch (Exception ex)
        {
            Logger.Info($"向导无法更新悬浮按钮设置: {ex.GetType().Name}");
            UpdateDesktopButton(AssistantDesktopSettings.Load().Enabled);
            Toast.Show("无法更新悬浮按钮设置，请重试。", ToastKind.Error);
        }
    }

    private static ModelConfig CurrentModel()
    {
        var settings = Plugin.GetAISettings();
        return new(settings?.Endpoint?.Trim() ?? "", settings?.ApiKey?.Trim() ?? "", settings?.Model?.Trim() ?? "");
    }

    private bool ModelNeedsSetup()
    {
        var model = CurrentModel();
        return !model.Validation.Success || !IsHttpEndpoint(model.Endpoint) || _connection == (model, false);
    }

    private static bool IsHttpEndpoint(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && !string.IsNullOrWhiteSpace(uri.Host);

    private static BusinessDayPlan TodayPlan() => Plugin.ProfileService is { } profile
        ? ScheduleQueryHelper.ResolvePlanForDate(profile, BusinessTime.Today.ToDateTime(TimeOnly.MinValue))
        : new(null, false);

    private void BuildChecks()
    {
        PendingChecks.Children.Clear();
        CompletedChecks.Children.Clear();
        var settings = Plugin.GetAISettings();
        var model = CurrentModel();
        var configured = model.Validation.Success && IsHttpEndpoint(model.Endpoint);
        var apiStatus = configured
            ? _connection is { } connection && connection.Config == model
                ? (connection.Success ? "连接测试已通过" : "连接测试失败，请检查接口、模型与密钥")
                : "资料已填写，连接待测试"
            : model.Validation.Success ? "请填写有效的 HTTP 或 HTTPS 接口地址" : model.Validation.Message;
        var platform = IsHttpEndpoint(model.Endpoint) ? new Uri(model.Endpoint).IdnHost : "未配置平台";
        AddCheck(configured && _connection == (model, true), "模型连接",
            $"{platform} · {(model.Model.Length == 0 ? "未选择模型" : model.Model)} · {apiStatus}",
            configured ? "测试连接" : null, TestConnection, "配置 AI", OpenModelSetup);
        var runtime = AgentHostRuntime.Locate();
        var canInstallRuntime = AgentHostRuntime.ManagedRoot != null;
        var runtimeReady = runtime?.Version != null;
        var runtimeProgress = AgentHostRuntimeInstaller.Current;
        var runtimeDetail = runtime?.Version is { } version
            ? runtime.IsManaged ? $"已为当前用户安装 .NET {version}。" : $"已检测到 .NET {version}。"
            : runtimeProgress?.Message ?? _runtimeProgress ?? _runtimeError ?? (runtime != null ? "已找到 dotnet，由后端检测确认能否启动。"
                : canInstallRuntime ? "未检测到兼容运行时，将尝试自动下载安装。" : "可在运行时安装窗口查看安装方法。");
        AddRow(runtimeReady ? CompletedChecks : PendingChecks, "Agent .NET 运行时", runtimeDetail,
            "运行时安装", OpenRuntimeInstallWindow, complete: runtimeReady);
        AddCheck(_hostChecked && _hostError == null, "Agent 后端", _hostChecked ? _hostError ?? "本地启动和通信检查已通过"
            : _checkingHost ? "正在检查运行时与后端…" : "待检测，使用本地测试消息", "检测后端", CheckHost);

        var componentAdded = ComponentDataAccessService.IsComponentInCurrentLayout(IslandAssistant.ComponentId);
        AddCheck(componentAdded == true, "岛上助手组件", componentAdded switch
        {
            true => "已添加到 ClassIsland 当前组件布局。",
            false => "请从 ClassIsland 组件库添加「AIIsland 岛上助手」。",
            _ => "暂时无法读取 ClassIsland 当前组件布局。"
        }, null, null);

        var search = Plugin.GetWebSearchService();
        var searchEnabled = search?.IsEnabled ?? (settings?.EnableWebSearch == true);
        var searchStatus = search switch
        {
            null => "搜索服务暂未就绪",
            { IsEnabled: false } => "未开启。课表查询仍可使用。",
            { IsAvailable: false } => "已开启，缺少可用搜索服务。",
            _ => search.IsDeepSeekAvailable ? "已开启，DeepSeek 官方联网已配置。" : "已开启，搜索服务已配置。"
        };
        var searchReady = false;
        if (search is { IsAvailable: true })
        {
            if (_search is { } result && result.Config == search.CurrentConfig)
            {
                searchReady = result.Success;
                searchStatus += " " + result.Message;
            }
            else searchStatus += " 等待测试。";
        }
        AddCheck(searchReady, "联网搜索", searchStatus,
            !searchEnabled ? "一键打开" : search is { IsAvailable: true } ? "测试搜索" : null,
            !searchEnabled ? EnableWebSearch : TestSearch, "联网设置", OpenAISettings);
        var fetchAvailable = Plugin.GetAIService()?.GetAssistantTools().Any(tool => tool.Name is "web_fetch" or "deepseek_fetch") == true;
        var fetchEnabled = settings?.EnableWebFetch == true;
        AddCheck(fetchAvailable, "网页读取", fetchAvailable ? "可用，搜索后可继续读取网页正文。"
            : !fetchEnabled ? "未开启。" : !searchEnabled ? "需要先开启联网搜索。" : "开关已开启，等待联网搜索服务可用。",
            !fetchEnabled || !searchEnabled ? "一键打开" : null, EnableWebFetch, "联网设置", OpenAISettings);

        var vision = settings == null ? VisionCapabilityInfo.Unknown : VisionCapabilityService.Evaluate(settings);
        var canReadImage = configured && vision.IsConfirmedSupported;
        var readImage = configured
            ? canReadImage ? "已实测支持读取图片。"
                : _vision is { } probe && probe.Config == model ? probe.Message : VisionCapabilityService.DescribeSupportDetail(vision)
            : "配置 AI 后可用测试图检查。";
        AddCheck(canReadImage, "图片识别", readImage, configured ? "检测读图" : null, TestVision);

        var (integrationEnabled, selectedIds) = Plugin.ReadExternalPluginAuthorization();
        var authorized = integrationEnabled ? selectedIds.Count : 0;
        AddCheck(authorized > 0, "外部插件数据", authorized > 0 ? $"已授权 {authorized} 个外部插件。" : "暂无授权，可按需连接值日等插件。",
            "授权设置", ConfigureExternalPlugins);
        var speech = Plugin.AssistantSpeech;
        var speechModel = speech.Selected;
        var speechName = speechModel == AssistantSpeechModel.SenseVoice ? "SenseVoice Small INT8" : "Whisper small Q8";
        var speechStatus = speech.ReadStatus();
        var speechDownloadFailed = _failedSpeechDownload == speechModel;
        var speechReady = speechStatus.FilesPresent && !speechDownloadFailed;
        var speechDetail = speechDownloadFailed ? "模型准备未完成，可重新下载。" : speechStatus.Text;
        AddCheck(speechReady, "语音输入", $"{speechName} · {speechDetail} AI 整理识别文字{(AssistantCleanupSettings.Load().Enabled ? "已开启" : "已关闭")}。",
            "Agent 设置", () => OpenSettings("aisettings.agent"), speechReady ? null : "下载模型", DownloadSpeechModel);
        var shortcuts = AssistantHotkeyService.Status;
        AddCheck(shortcuts.AreAllRegistered, "全局快捷键", shortcuts.HasError ? shortcuts.Error
            : shortcuts.AreAllRegistered ? $"打开助手 {Key(AssistantShortcut.Open)} · 按住说话 {Key(AssistantShortcut.Talk)}"
            : "等待快捷键注册。",
            OperatingSystem.IsWindows() ? "更改快捷键" : null, ConfigureShortcuts);

        UpdateCheckGroups();

        var sessions = Plugin.Assistant.Sessions;
        var hasWorkspace = sessions != null && Plugin.AssistantWorkspaces.Get(sessions.Current.Id) != null;
        PermissionSummary.Text = $"会话与上下文保存{(sessions?.SaveHistory == true ? "已开启" : "已关闭")}。当前会话{(hasWorkspace ? "已选择" : "尚未选择")}工作区。已授权 {authorized} 个外部插件。";
        CheckSummary.Text = (ModelNeedsSetup() ? "完成 AI 接入后即可体验提问。"
            : _hostError != null ? "模型资料已填写，Agent 后端需要修复。"
            : "课表查询与文字提问使用当前模型。") + " 联网、读图、语音和插件授权可按需配置。";
    }

    private void UpdateCheckGroups()
    {
        var completed = CompletedChecks.Children.Count;
        var pending = PendingChecks.Children.Count;
        CompletedHeading.Text = $"已完成 · {completed} 项";
        PendingHeading.Text = $"未完成 · {pending} 项";
        CompletedEmpty.IsVisible = completed == 0;
        PendingHeadingRow.IsVisible = PendingChecks.IsVisible = pending > 0;
        PendingEmpty.IsVisible = pending == 0;
    }

    private void BuildShortcuts()
    {
        ShortcutNotice.Text = AssistantHotkeyService.Status.Error;
        ShortcutNotice.IsVisible = AssistantHotkeyService.Status.HasError;
        ComponentShortcutRows.Children.Clear();
        AddShortcutRow(ComponentShortcutRows, "打开助手", Key(AssistantShortcut.Open), "打开窗口或查看完整回答。");
        AddShortcutRow(ComponentShortcutRows, "按住说话", Key(AssistantShortcut.Talk), "松开后开始转写。");
        AddShortcutRow(ComponentShortcutRows, "确认并发送", Key(AssistantShortcut.Confirm), "发送语音草稿或允许待确认的操作。");
        AddShortcutRow(ComponentShortcutRows, "取消任务", Key(AssistantShortcut.Cancel), "取消正在进行的录音或任务。");

        ComponentSpecialShortcutRows.Children.Clear();
        AddShortcutRow(ComponentSpecialShortcutRows, "截图提问", Key(AssistantShortcut.Screenshot), "读图检测通过后可用。");
        AddShortcutRow(ComponentSpecialShortcutRows, "文件投递", Key(AssistantShortcut.FileDrop), "打开文件投递窗。");
        AddShortcutRow(ComponentSpecialShortcutRows, "重新生成", Key(AssistantShortcut.Regenerate), "重新生成上一条回答。");
        AddShortcutRow(ComponentSpecialShortcutRows, "拒绝操作", Key(AssistantShortcut.Reject), "拒绝语音草稿或待确认的操作。");

        WindowShortcutRows.Children.Clear();
        AddShortcutRow(WindowShortcutRows, "发送消息", "Enter", "在输入框发送。Ctrl+Enter 也可以发送。");
        AddShortcutRow(WindowShortcutRows, "输入换行", "Shift+Enter", "接着输入下一行。");
        AddShortcutRow(WindowShortcutRows, "新建会话", "Ctrl+N", "开启新的对话。");
        AddShortcutRow(WindowShortcutRows, "添加附件", "Ctrl+U", "打开文件选择器。");

        WindowSpecialShortcutRows.Children.Clear();
        AddShortcutRow(WindowSpecialShortcutRows, "取消任务", "Esc", "停止当前任务或取消等待中的确认。");
        AddShortcutRow(WindowSpecialShortcutRows, "确认语音草稿", "Ctrl+Enter", "草稿待确认时，在输入框按下即可发送。");
        ShortcutSettings.IsEnabled = OperatingSystem.IsWindows();
    }

    private static void AddShortcutRow(StackPanel rows, string title, string shortcut, string note)
    {
        var chips = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Tag = shortcut
        };
        foreach (var label in shortcut.Split('+')) chips.Children.Add(CreateKeychip(label));
        var details = new StackPanel
        {
            Spacing = 3,
            Children =
            {
                new TextBlock { Text = title, Classes = { "wizard-label" } },
                new TextBlock { Text = note, Classes = { "wizard-detail" } }
            }
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(details);
        Grid.SetColumn(chips, 1);
        grid.Children.Add(chips);
        rows.Children.Add(new Border { Classes = { "wizard-card" }, Padding = new Thickness(12, 8), Child = grid });
    }

    private void BuildExperience()
    {
        var schedule = TodayPlan().HostAuthoritative;
        ConfigureExampleModel.IsVisible = ModelNeedsSetup();
        var questions = new (string Text, bool UsesSchedule)[]
        {
            (schedule ? "今天有哪些课？" : "帮我列一个晚自习复习计划。", schedule),
            (schedule ? "下一节课是什么？" : "帮我准备一份课前预习清单。", schedule),
            ("帮我安排这周的复习任务。", false),
            ("用简单的例子讲讲二次函数。", false),
            ("帮我梳理一篇读书笔记的提纲。", false),
            ("给我出三道英语词汇练习题。", false)
        };
        ExperienceQuestions.Children.Clear();
        foreach (var question in questions)
        {
            var button = new Button { Classes = { "welcome-question" },
                Content = new TextBlock { Text = question.Text, TextWrapping = TextWrapping.Wrap } };
            if (question.UsesSchedule) ToolTip.SetTip(button, "发送后，助手会查询 ClassIsland 课表。");
            button.Click += (_, _) => OpenExample(question.Text, question.UsesSchedule);
            ExperienceQuestions.Children.Add(button);
        }
    }

    private void AddCheck(bool complete, string title, string detail, string? label, Action? action,
        string? extraLabel = null, Action? extraAction = null)
        => AddRow(complete ? CompletedChecks : PendingChecks, title, detail, label, action, extraLabel, extraAction,
            !_runningCheck, complete);

    private static void AddRow(StackPanel rows, string title, string detail, string? label = null, Action? action = null,
        string? extraLabel = null, Action? extraAction = null, bool enabled = true, bool? complete = null)
    {
        var titleText = new TextBlock { Text = title, Classes = { "wizard-label" }, TextWrapping = TextWrapping.Wrap };
        Control heading = titleText;
        if (complete is { } done)
        {
            heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children =
            {
                new FontIcon { Classes = { "check-status", done ? "check-completed" : "check-pending" } },
                titleText
            } };
        }
        var details = new StackPanel { Spacing = 5, Children = { heading, new TextBlock { Text = detail, Classes = { "wizard-detail" } } } };
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        AddButton(label, action);
        AddButton(extraLabel, extraAction);
        if (actions.Children.Count > 0) details.Children.Add(actions);
        rows.Children.Add(new Border { Classes = { "wizard-card" }, Child = details });

        void AddButton(string? text, Action? execute)
        {
            if (text == null || execute == null) return;
            var button = new Button { Content = text, IsEnabled = enabled, Margin = new Thickness(0, 0, 6, 0) };
            button.Click += (_, _) => execute();
            actions.Children.Add(button);
        }
    }

    private static string Key(AssistantShortcut shortcut) => AssistantHotkeyService.Label(shortcut);

    private void EnableWebSearch() => EnableWeb(includeFetch: false);
    private void EnableWebFetch() => EnableWeb(includeFetch: true);

    private void EnableWeb(bool includeFetch)
    {
        if (Plugin.GetAISettings() is not { } current)
        {
            ShowCheckResult("AIIsland 设置尚未就绪，请稍后重试。", ToastKind.Error);
            return;
        }

        try
        {
            var updated = CloneSettings(current);
            updated.EnableWebSearch = true;
            if (includeFetch) updated.EnableWebFetch = true;
            Plugin.SaveAISettingsFile(updated);
            Plugin.SyncAISettings(updated);
            _search = null;
            Refresh();
            ShowCheckResult(includeFetch
                ? current.EnableWebSearch ? "已开启网页读取。" : "已开启联网搜索和网页读取。"
                : "已开启联网搜索。", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Logger.Info($"Agent 向导保存联网设置失败: {ex.GetType().Name}");
            ShowCheckResult("无法保存联网设置，请检查插件配置目录后重试。", ToastKind.Error);
        }
    }

    private async void ConfigureExternalPlugins()
    {
        try
        {
            var dialog = new PluginAuthorizationDialog(Plugin.ReadExternalPluginAuthorization().SelectedIds, defaultSelectAll: false);
            if (await dialog.ShowDialog<bool?>(this) != true || _closed) return;

            var count = dialog.AuthorizedPluginIds.Count;
            Plugin.ApplyExternalPluginAuthorization(count > 0, dialog.AuthorizedPluginIds);
            Refresh();
            ShowCheckResult(count > 0 ? $"已授权 {count} 个外部插件。" : "已关闭外部插件数据授权。", ToastKind.Success);
        }
        catch (Exception ex)
        {
            Logger.Info($"Agent 向导打开外部插件授权失败: {ex.GetType().Name}");
            if (!_closed) ShowCheckResult("无法打开或保存外部插件授权，请重试。", ToastKind.Error);
        }
    }

    private void DownloadSpeechModel() => RunCheck(async ct =>
    {
        var model = Plugin.AssistantSpeech.Selected;
        var downloading = true;
        try
        {
            await Plugin.Assistant.DownloadSpeechModelAsync(progress => Dispatcher.UIThread.Post(() =>
            {
                if (downloading && !ct.IsCancellationRequested) ActionNotice.Text = progress.Message;
            }), ct);
            _failedSpeechDownload = null;
            return ("语音模型已准备好。", ToastKind.Success);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _failedSpeechDownload = model;
            Logger.Info($"Agent 向导下载语音模型失败: {ex.GetType().Name}");
            return (ex is InvalidOperationException ? ex.Message : "语音模型下载失败，请检查网络和目录权限后重试。", ToastKind.Error);
        }
        finally { downloading = false; }
    }, "正在准备语音模型…");

    private void TestConnection() => RunCheck(async ct =>
    {
        var model = CurrentModel();
        var result = await ApiConnectionTester.TestAsync(model.Endpoint, model.Key, model.Model, cancellationToken: ct);
        if (ct.IsCancellationRequested || model != CurrentModel()) return ("模型配置已变化，请重新测试。", ToastKind.Info);
        _connection = (model, result.Success);
        return result.Success ? ("模型连接测试通过。", ToastKind.Success)
            : ("模型连接测试失败，请检查接口、模型与密钥。", ToastKind.Error);
    }, "正在测试连接…");

    private void CheckHost() => RunCheck(async ct =>
    {
        _checkingHost = true;
        _runtimeError = null;
        Refresh();
        try
        {
            var error = await AgentHostBackend.CheckStartupAsync(ct, progress => Dispatcher.UIThread.Post(() =>
            {
                if (_closed || !_checkingHost) return;
                _runtimeProgress = progress;
                if (_step == Step.Checks) Refresh();
            }));
            ct.ThrowIfCancellationRequested();
            _hostError = error;
            _hostChecked = true;
            if (_runtimeProgress != null && AgentHostRuntime.Locate() == null) _runtimeError = error;
            return error == null ? ("Agent 后端可以运行。", ToastKind.Success) : (error, ToastKind.Error);
        }
        finally
        {
            _checkingHost = false;
            _runtimeProgress = null;
        }
    }, "正在检测 Agent 后端…");

    private async void OpenRuntimeInstallWindow()
    {
        await new AgentRuntimeInstallWindow().ShowDialog(this);
        if (_closed) return;
        Refresh();
        if (!_runningCheck && (!_hostChecked || _hostError != null) && AgentHostRuntime.Locate()?.Version != null)
            CheckHost();
    }

    private void TestVision() => RunCheck(async ct =>
    {
        var model = CurrentModel();
        var result = await VisionCapabilityService.DetectAsync(model.Endpoint, model.Key, model.Model, ct);
        if (ct.IsCancellationRequested || model != CurrentModel() || Plugin.GetAISettings() is not { } settings)
            return ("模型配置已变化，请重新检测读图。", ToastKind.Info);
        if (result.IsConclusion)
        {
            var updated = CloneSettings(settings);
            VisionCapabilityService.ApplyDetection(updated, result.Support, model.Endpoint, model.Model);
            Plugin.SaveAISettingsFile(updated);
            Plugin.SyncAISettings(updated);
        }
        _vision = (model, result.IsConclusion ? result.Message : "这次未能确认读图能力，可以重试。");
        return result.Support switch
        {
            VisionSupport.Supported => ("读图检测通过，当前模型支持图片识别。", ToastKind.Success),
            VisionSupport.Unsupported => ("当前模型不支持图片识别，可以更换模型。", ToastKind.Error),
            _ => ("这次未能确认读图能力，可以重试。", ToastKind.Info)
        };
    }, "正在向模型发送测试图…");

    private void TestSearch() => RunCheck(async ct =>
    {
        if (Plugin.GetWebSearchService() is not { IsAvailable: true } service)
            return ("联网搜索暂不可用，请检查联网设置。", ToastKind.Error);
        var config = service.CurrentConfig;
        var result = await service.SearchAsync("ClassIsland 官方文档", ct);
        if (ct.IsCancellationRequested || config != service.CurrentConfig || !service.IsAvailable)
            return ("联网配置已变化，请重新测试。", ToastKind.Info);
        var ok = result.Success && result.Items.Count > 0;
        _search = (config, ok, ok ? $"测试通过，响应来自 {result.ProviderName}。" : "测试未返回有效结果，可以重试。");
        return ok ? ("搜索测试通过。", ToastKind.Success) : ("搜索测试未返回有效结果，可以重试。", ToastKind.Error);
    }, "正在发送公开测试关键词…");

    private async void RunCheck(Func<CancellationToken, Task<(string Message, ToastKind Kind)>> check, string status)
    {
        if (_runningCheck || _closed) return;
        _runningCheck = true;
        ActionNotice.Text = status;
        Toast.Show(status, ToastKind.Info, 0);
        Refresh();
        var ct = _lifetime.Token;
        try
        {
            var (message, kind) = await check(ct);
            if (!ct.IsCancellationRequested) ShowCheckResult(message, kind);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Info($"Agent 向导检测失败: {ex.GetType().Name}");
            if (!_closed) ShowCheckResult("检测未完成，请检查配置后重试。", ToastKind.Error);
        }
        finally
        {
            _runningCheck = false;
            Refresh();
        }
    }

    private void ShowCheckResult(string message, ToastKind kind)
    {
        ActionNotice.Text = message;
        Toast.Show(message, kind);
    }

    private static AISettings CloneSettings(AISettings settings) =>
        System.Text.Json.JsonSerializer.Deserialize<AISettings>(System.Text.Json.JsonSerializer.Serialize(settings))!;

    private async void OpenModelSetup()
    {
        if (_runningCheck || _closed) return;
        try
        {
            var draft = CloneSettings(Plugin.GetAISettings() ?? new AISettings());
            var wizard = WelcomeWizard.ForModelSetup(draft, setup =>
            {
                var settings = CloneSettings(Plugin.GetAISettings() ?? new AISettings());
                settings.Endpoint = setup.Endpoint;
                settings.ApiKey = setup.ApiKey;
                settings.Model = setup.Model;
                settings.SetupMode = setup.SetupMode;
                settings.VisionSupport = setup.VisionSupport;
                settings.VisionSupportSignature = setup.VisionSupportSignature;
                settings.VisionSupportCheckedAt = setup.VisionSupportCheckedAt;
                settings.EnableDeepSeekSearchFallback = setup.EnableDeepSeekSearchFallback;
                if (settings.EnableDeepSeekSearchFallback) settings.EnableWebSearch = settings.EnableWebFetch = true;
                Plugin.SaveAISettingsFile(settings);
                Plugin.SyncAISettings(settings);
                _connection = null;
                _vision = null;
            });
            await wizard.ShowDialog(this);
            Refresh();
        }
        catch (Exception ex)
        {
            Logger.Info($"无法打开 AI 接入步骤: {ex.GetType().Name}");
            if (!_closed) ActionNotice.Text = "无法打开配置，请从 ClassIsland 设置进入 AIIsland。";
        }
    }

    private void OpenAISettings() => OpenSettings("aisettings.aisettingspage");
    private void OpenSettings(string page)
    {
        try
        {
            if (IAppHost.TryGetService<IUriNavigationService>() is { } navigation)
            {
                navigation.NavigateWrapped(new Uri($"classisland://app/settings/{page}"), out _);
                return;
            }
        }
        catch (Exception ex) { Logger.Info($"Agent 向导打开设置失败: {ex.GetType().Name}"); }
        ActionNotice.Text = "请从 ClassIsland 设置打开对应页面。";
    }

    private async void ConfigureShortcuts()
    {
        if (!OperatingSystem.IsWindows() || _closed) return;
        try
        {
            if (await AssistantHotkeyDialog.ShowAsync(this, Plugin.AssistantHotkeys.SaveAsync)) Refresh();
        }
        catch (Exception ex)
        {
            Logger.Info($"Agent 向导打开快捷键配置失败: {ex.GetType().Name}");
            if (!_closed) ActionNotice.Text = "无法打开快捷键配置，请从 Agent 设置重试。";
        }
    }

    private void OnConfigureShortcuts(object? sender, RoutedEventArgs e) => ConfigureShortcuts();
    private void OnPracticeOpen(object? sender, RoutedEventArgs e) => IslandAssistantWindow.Open();
    private async void OnWatchIntroVideo(object? sender, RoutedEventArgs e)
    {
        var uri = new Uri("https://www.bilibili.com/video/BV1i7CBz4ELP/?share_source=copy_web&vd_source=756c1400834d2126eebf435a339fc67a");
        try
        {
            if (await Launcher.LaunchUriAsync(uri)) return;
        }
        catch (Exception ex)
        {
            Logger.Info($"Agent 向导打开介绍视频失败: {ex.GetType().Name}");
        }

        if (!_closed) Toast.Show("无法打开介绍视频，请检查默认浏览器设置。", ToastKind.Error);
    }

    private void OnDismiss(object? sender, RoutedEventArgs e) => Close();
    private void OnPrevious(object? sender, RoutedEventArgs e) => ShowStep(_step - 1);
    private void OnOpenWithoutPrompt(object? sender, RoutedEventArgs e)
    {
        IslandAssistantWindow.Open();
        Close();
    }

    private void OnConfigureExampleModel(object? sender, RoutedEventArgs e) => OpenModelSetup();

    private void OnNext(object? sender, RoutedEventArgs e)
    {
        if (_step == Step.Experience)
        {
            Close();
            return;
        }
        ShowStep(_step + 1);
    }

    private void OpenExample(string question, bool usesSchedule)
    {
        ExperienceStatus.IsVisible = false;
        if (IslandAssistantWindow.TryOpenWelcomeExample(question, usesSchedule))
        {
            Close();
            return;
        }
        ExperienceStatus.Text = "助手有正在处理的任务、草稿或未发送附件，已保留原内容。可直接打开助手。";
        ExperienceStatus.IsVisible = true;
    }
}
