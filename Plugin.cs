using System.IO;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.AISmartClass.Models;
using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Services.WebFetch;
using ClassIsland.AISmartClass.Services.WebSearch;
using ClassIsland.AISmartClass.Services.ExamMode;
using ClassIsland.AISmartClass.Services.NotificationProviders;
using ClassIsland.AISmartClass.Services.Telemetry;
using ClassIsland.AISmartClass.Controls.NotificationProviders;
using ClassIsland.AISmartClass.Controls.Automation;
using ClassIsland.AISmartClass.Views;
using ClassIsland.AISmartClass.Views.SettingsPages;
using ClassIsland.AISmartClass.Services.Automation.Actions;
using ClassIsland.AISmartClass.Services.Assistant;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClassIsland.AISmartClass;

/// <summary>
/// AIIsland 插件入口。
/// 整合课表助手 + 学习仪表盘 + 智能提醒管家。
/// </summary>
[PluginEntrance]
public class Plugin : PluginBase
{
    internal static AssistantSpeechModels AssistantSpeech { get; } = new(() => Path.Combine(ConfigFolderPath
        ?? throw new InvalidOperationException("插件配置目录尚未就绪，请稍后重试。"), "speech"));

    /// <summary>会话级上下文占用与自动整理。模型名在调用时读取，方便设置切换后立即生效。</summary>
    internal static AssistantContextService AssistantContext { get; } = new(() => GetAIService()?.Model ?? "");
    internal static AssistantAttachmentService AssistantAttachments { get; } = new(() => Path.Combine(ConfigFolderPath
        ?? throw new InvalidOperationException("插件配置目录尚未就绪。"), "assistant-attachments"));
    internal static AssistantSkillCatalog AssistantSkills { get; } = new(() => ConfigFolderPath, ClassIslandHostSettings.ConfigPaths);
    internal static AssistantMcpService AssistantMcp { get; } = new(() => ConfigFolderPath);
    internal static AssistantWorkspaceService AssistantWorkspaces { get; } =
        new((approval, ct) => Assistant.RequestApprovalAsync(approval, ct),
            new AssistantWorkspaceStore(() => ConfigFolderPath), presentationOutputFolder: () =>
            {
                var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (string.IsNullOrWhiteSpace(documents)) throw new WorkspaceException("找不到系统文档目录，请先选择工作区。");
                return Path.Combine(documents, "AIIsland");
            });

    /// <summary>本机命令：任意目录、任意命令；执行前确认，危险命令再确认一次。</summary>
    internal static AssistantCommandTool AssistantCommands { get; } =
        new((approval, ct) => Assistant.RequestApprovalAsync(approval, ct),
            sessionId => AssistantWorkspaces.Get(sessionId)?.Root);

    private static readonly Lazy<IslandAssistantService> AssistantInstance = new(CreateAssistant);
    private static readonly Lazy<AssistantHotkeyService> AssistantHotkeyInstance = new(() => new(Assistant, () => ConfigFolderPath));
    internal static AssistantHotkeyService AssistantHotkeys => AssistantHotkeyInstance.Value;

    private static IslandAssistantService CreateAssistant()
    {
        var schedule = new AssistantScheduleTools(() => BusinessTime.Now, date =>
        {
            if (ProfileService?.Profile == null || LessonsService is not { } lessons)
                return new BusinessDayPlan(null, false);
            return ScheduleQueryHelper.ResolvePlanForDateCore(new LessonsServiceClassPlanSource(lessons), _ => null, date);
        }, id => ScheduleQueryHelper.GetSubjectName(ProfileService, id), date =>
        {
            // 单双周：第一个位置对应两周循环（1=单周，2=双周），宿主未就绪时留空。
            try { return LessonsService?.GetCyclePositionsByDate(date).ToArray() ?? []; }
            catch (Exception) { return []; }
        });
        var scheduleTools = AssistantScheduleTools.Definitions.Select(definition =>
            new AssistantToolRegistration(definition, async (call, ct) =>
                await Dispatcher.UIThread.InvokeAsync(() => schedule.Execute(call, ct), DispatcherPriority.Normal, ct))).ToArray();
        var classIslandBridge = new ClassIslandBridge();
        var classIslandTools = new AssistantClassIslandTools(() => BusinessTime.Now,
            (approval, ct) => Assistant.RequestApprovalAsync(approval, ct), classIslandBridge);
        var pluginRoster = new AssistantPluginRosterTool(classIslandBridge, (approval, ct) => Assistant.RequestApprovalAsync(approval, ct));
        var pluginConfig = new AssistantInstalledPluginConfigTool(AssistantPluginLookup.ResolveConfigRoot,
            (approval, ct) => Assistant.RequestApprovalAsync(approval, ct));
        var aiIslandSettings = AssistantAiIslandSettingsTool.CreateNative((approval, ct) => Assistant.RequestApprovalAsync(approval, ct));
        var extensionImport = new AssistantExtensionImportTool(AssistantSkills, AssistantMcp,
            IslandAssistantWindow.ConfirmExtensionImportAsync, IslandAssistantWindow.ShowExtensionNoticeAsync,
            IslandAssistantWindow.PromptExtensionMcpTokenAsync);
        var sessions = new AssistantSessionService(new AgentHostBackend(sessionId =>
            {
                var ai = GetAIService() ?? throw new InvalidOperationException("AI 服务尚未就绪，请稍后再试。");
                var screenshots = OperatingSystem.IsWindows()
                    ? new AssistantScreenshotTool(IslandAssistantWindow.CaptureForModelAsync) : null;
                var transport = ai.CreateAssistantTransportForSession(sessionId, screenshots);
                return transport with { RegisteredTools = [.. transport.RegisteredTools ?? [], .. scheduleTools,
                    .. classIslandTools.Tools(), AssistantPluginLookup.Registration, aiIslandSettings.Registration, pluginRoster.Registration, pluginConfig.Registration,
                    .. AssistantSkills.Tools(), .. AssistantMcp.Tools(), extensionImport.Registration,
                    .. AssistantWorkspaces.Tools(sessionId), .. AssistantCommands.Tools(sessionId)] };
            }),
            new FileAssistantHistoryStore(() => ConfigFolderPath
                ?? throw new InvalidOperationException("插件配置目录尚未就绪。")),
            businessNow: () => BusinessTime.Now, context: AssistantContext);
        // 清空或删除会话后，旧的上下文摘要不能继续套用到新内容上。
        sessions.SessionReset += id => AssistantContext.Forget(id);
        sessions.SessionReset += AssistantWorkspaces.Forget;
        return new IslandAssistantService(
            new SoundFlowAssistantRecorder(),
            AssistantSpeech,
            sessions,
            new AssistantTranscriptCleaner(async (system, input, ct) =>
            {
                var ai = GetAIService() ?? throw new InvalidOperationException("AI 服务尚未就绪。");
                var result = await ai.ChatAsync(system, input, temperature: 0, ct: ct, throwOnError: true,
                    bypassCache: true, enableDeepThinking: false).ConfigureAwait(false);
                if (ai.IsFallbackResult(result)) throw new InvalidOperationException("文字整理请求未完成。");
                return result;
            }),
            () => AssistantCleanupSettings.Load().Enabled,
            attachments: AssistantAttachments,
            islandSummary: async (prompt, answer, ct) =>
            {
                // 单独一次短请求：关掉深度思考、禁用缓存，只要一句 20 字以内的提示。
                var ai = GetAIService() ?? throw new InvalidOperationException("AI 服务尚未就绪。");
                var input = "用户问题：" + AssistantState.Compact(prompt, 200)
                    + "\n\n助手回答：" + AssistantState.Compact(answer, 600);
                var summary = await ai.ChatAsync(IslandAssistantService.IslandSummarySystemPrompt, input,
                        temperature: 0, ct: ct, throwOnError: true, bypassCache: true, enableDeepThinking: false)
                    .ConfigureAwait(false);
                return ai.IsFallbackResult(summary) ? null : summary;
            });
    }
    internal static IslandAssistantService Assistant => AssistantInstance.Value;

    /// <summary>全局 AI 服务引用，供设置页面保存后实时同步。</summary>
    private static AIChatService? _sharedAiService;

    /// <summary>已加载的 AI 设置快照，供启动后状态检查。</summary>
    private static AISettings? _sharedSettings;

    /// <summary>AI 调用日志服务引用，供保留期设置实时同步。</summary>
    private static AIInvocationLogger? _sharedInvocationLogger;

    /// <summary>授权守卫引用，供设置同步时更新。</summary>
    private static AuthGuard? _sharedAuthGuard;

    private static readonly object SettingsFileLock = new();

    /// <summary>自然语言解析服务引用。</summary>
    private static ReminderParserService? _sharedReminderParser;

    /// <summary>匿名遥测服务引用。</summary>
    private static TelemetryService? _sharedTelemetry;

    /// <summary>插件配置文件夹路径，供其他组件使用。</summary>
    public static string? ConfigFolderPath { get; private set; }

    /// <summary>ClassIsland 核心服务引用，经 SmartClassNotifier 构造函数注入后可用。</summary>
    public static IProfileService? ProfileService { get; internal set; }
    public static ILessonsService? LessonsService { get; internal set; }

    /// <summary>SmartClassNotifier 单例，供自动化模块复用其通知通道。</summary>
    private static SmartClassNotifier? _smartClassNotifierInstance;
    private static PendingPluginAuthorization? _pendingPluginAuthorization;
    private static SmartClassNotifierSettings? _pendingWelcomeReminderSettings;

    public static SmartClassNotifier? SmartClassNotifierInstance
    {
        get => _smartClassNotifierInstance;
        set
        {
            _smartClassNotifierInstance = value;
            if (value != null)
            {
                value.Settings.AuthorizedPluginIds =
                    PluginIntegrationService.NormalizeAuthorizedPluginIds(value.Settings.AuthorizedPluginIds);
            }
            if (value != null && _pendingWelcomeReminderSettings is { } reminderSettings)
            {
                CopyWelcomeReminderSettings(reminderSettings, value.Settings);
                _pendingWelcomeReminderSettings = null;
            }
            if (value != null && _pendingPluginAuthorization is { } pending)
            {
                ApplyExternalPluginAuthorization(pending.Enabled, pending.PluginIds, pending.Confirmed);
                _pendingPluginAuthorization = null;
            }
        }
    }

    private sealed record PendingPluginAuthorization(bool Enabled, HashSet<string> PluginIds, bool Confirmed);

    /// <summary>AI 设置发生变更时触发，供设置页面等 UI 自动刷新。</summary>
    public static event Action<AISettings>? AISettingsChanged;

    /// <summary>外部插件授权记录发生变化时触发。</summary>
    public static event Action? PluginAuthorizationsChanged;

    /// <summary>检查配置 JSON 是否来自尚未记录托盘默认版本的旧版。</summary>
    public static bool IsLegacyTrayMenuSettings(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return !document.RootElement.TryGetProperty("trayMenuDefaultsVersion", out _);
        }
        catch
        {
            return false;
        }
    }


    /// <summary>将旧版托盘菜单默认值迁移为当前默认组合。</summary>
    public static bool MigrateAISettings(AISettings settings, bool isLegacyConfig)
    {
        var changed = false;

        var normalizedTimeSource = settings.TimeSource.Normalize();
        if (normalizedTimeSource != settings.TimeSource)
        {
            settings.TimeSource = normalizedTimeSource;
            changed = true;
            Logger.Info($"已修正无效的时间来源，回退为 {normalizedTimeSource}");
        }

        if (string.Equals(
                settings.Endpoint?.TrimEnd('/'),
                "https://api.deepseek.com/v1/chat/completions",
                StringComparison.OrdinalIgnoreCase))
        {
            settings.Endpoint = "https://api.deepseek.com/chat/completions";
            changed = true;
            Logger.Info("已迁移 DeepSeek API 地址");
        }

        // 预设模型名更新：DeepSeek 官方渠道为 deepseek-flash，阿里百炼渠道为 deepseek-v4.1-flash。
        // 只迁移「模型名正好是旧预设值 deepseek-v4-flash 且端点匹配对应渠道」的组合，不动用户手填的其他模型名。
        if (string.Equals(settings.Model?.Trim(), "deepseek-v4-flash", StringComparison.OrdinalIgnoreCase))
        {
            if (settings.Endpoint?.Contains("dashscope.aliyuncs.com", StringComparison.OrdinalIgnoreCase) == true)
            {
                settings.Model = "deepseek-v4.1-flash";
                changed = true;
                Logger.Info("已迁移阿里百炼预设模型名：deepseek-v4-flash → deepseek-v4.1-flash");
            }
            else if (settings.Endpoint?.Contains("api.deepseek.com", StringComparison.OrdinalIgnoreCase) == true)
            {
                settings.Model = "deepseek-flash";
                changed = true;
                Logger.Info("已迁移 DeepSeek 预设模型名：deepseek-v4-flash → deepseek-flash");
            }
        }

        // 遥测接入点不再暴露在设置页，旧版默认端点统一迁移到内置接入点。
        settings.Telemetry ??= new TelemetrySettings();
        var telemetryHost = (settings.Telemetry.ServerHost ?? "").Trim();
        if (telemetryHost.Length == 0 ||
            (string.Equals(telemetryHost, TelemetrySettings.LegacyServerHost, StringComparison.OrdinalIgnoreCase) &&
             settings.Telemetry.ServerPort == TelemetrySettings.LegacyServerPort))
        {
            settings.Telemetry.ServerHost = TelemetrySettings.DefaultServerHost;
            settings.Telemetry.ServerPort = TelemetrySettings.DefaultServerPort;
            changed = true;
            Logger.Info("已迁移遥测服务器地址");
        }

        if (string.IsNullOrWhiteSpace(settings.Telemetry.Token))
        {
            settings.Telemetry.Token = TelemetrySettings.DefaultToken;
            changed = true;
            Logger.Info("已补齐遥测接入令牌");
        }

        if (isLegacyConfig || settings.TrayMenuDefaultsVersion < 1)
        {
            settings.TrayShowBeforeClassReminder = false;
            settings.TrayShowAfterSchoolSummary = false;
            settings.TrayShowRegenerateHomework = false;
            settings.TrayShowExamMode = true;
            settings.TrayShowRegenerateSummary = true;
            settings.TrayShowRegenerateHint = true;
            settings.TrayMenuDefaultsVersion = 1;
            changed = true;
            Logger.Info("已迁移托盘菜单默认选项");
        }

        return changed;
    }

    /// <summary>当前联网搜索服务，供设置页「测试搜索」直接验证配置。</summary>
    internal static WebSearchService? GetWebSearchService() => _sharedAiService?.WebSearch;

    /// <summary>设置页面保存后调用，实时同步 API 配置到 AI 服务并通知所有订阅者刷新 UI。</summary>
    public static void SyncAISettings(AISettings settings)
    {
        _sharedSettings = settings;
        _sharedAiService?.SyncFrom(settings);
        _sharedAuthGuard?.UpdateSettings(settings);
        if (_sharedInvocationLogger != null)
        {
            _sharedInvocationLogger.RetentionDays = settings.AiLogRetentionDays;
            _ = _sharedInvocationLogger.CleanupExpiredLogsAsync();
        }

        try
        {
            settings.Telemetry ??= new Models.TelemetrySettings();
            _sharedTelemetry?.ApplySettings(settings.Telemetry);
        }
        catch (Exception ex)
        {
            Logger.Info($"同步遥测设置失败: {ex.Message}");
        }

        try
        {
            var examServer = ExamModeServer.GetOrCreate();
            examServer.Enabled = settings.EnableExamModeLocalServer;
            TrayMenuRegistrar.Refresh(settings);
            AISettingsChanged?.Invoke(settings);
        }
        catch (Exception ex)
        {
            Logger.Error($"实时应用设置失败: {ex}");
        }

        Logger.Info("设置已实时同步到 AI 服务与托盘菜单");
    }

    /// <summary>获取全局 AI 服务实例，供测试按钮使用。</summary>
    public static AIChatService? GetAIService() => _sharedAiService;

    /// <summary>获取授权守卫实例，供设置页面管理插件授权。</summary>
    public static AuthGuard? GetAuthGuard() => _sharedAuthGuard;

    /// <summary>获取运行中使用的设置对象。</summary>
    public static AISettings? GetAISettings() => _sharedSettings;

    internal static (bool Enabled, IReadOnlyCollection<string> SelectedIds) ReadExternalPluginAuthorization()
    {
        if (_smartClassNotifierInstance?.Settings is { } settings)
            return (settings.EnableExternalPluginIntegration, settings.AuthorizedPluginIds);
        if (_pendingPluginAuthorization is { } pending)
            return (pending.Enabled, pending.PluginIds);
        return (false, Array.Empty<string>());
    }

    public static void ApplyExternalPluginAuthorization(
        bool enabled,
        IEnumerable<string> pluginIds,
        bool confirmed = true)
    {
        var ids = PluginIntegrationService.NormalizeAuthorizedPluginIds(pluginIds);
        if (_smartClassNotifierInstance == null)
        {
            _pendingPluginAuthorization = new PendingPluginAuthorization(enabled, ids, confirmed);
            Logger.Info("外部插件授权已暂存，等待提醒服务初始化");
            return;
        }

        var settings = _smartClassNotifierInstance.Settings;
        settings.AuthorizedPluginIds = ids;
        settings.EnableExternalPluginIntegration = enabled && ids.Count > 0;
        settings.PluginAuthorizationConfirmed = confirmed;
        TrySaveClassIslandSettings();
    }

    public static void ApplyWelcomeReminderSettings(SmartClassNotifierSettings source)
    {
        if (_smartClassNotifierInstance == null)
        {
            _pendingWelcomeReminderSettings = source;
            return;
        }
        CopyWelcomeReminderSettings(source, _smartClassNotifierInstance.Settings);
        TrySaveClassIslandSettings();
    }

    private static void CopyWelcomeReminderSettings(
        SmartClassNotifierSettings source,
        SmartClassNotifierSettings target)
    {
        target.EnableThoughtfulReminder = source.EnableThoughtfulReminder;
        target.EnableBeforeSchoolReminder = source.EnableBeforeSchoolReminder;
        target.EnableBeforeClassReminder = source.EnableBeforeClassReminder;
        target.EnableAfterSchoolSummary = source.EnableAfterSchoolSummary;
        target.EnableClassChangeAlert = source.EnableClassChangeAlert;
        target.EnableWeatherReminder = source.EnableWeatherReminder;
        target.EnableTemperatureReminder = source.EnableTemperatureReminder;
        target.EnableWeatherAlertReminder = source.EnableWeatherAlertReminder;
        target.EnableMusicReminder = source.EnableMusicReminder;
        target.EnableMusicIsland = source.EnableMusicIsland;
        target.EnableCustomReminder = source.EnableCustomReminder;
        target.EnableDailyBriefingHoliday = source.EnableDailyBriefingHoliday;
        target.EnableDailyBriefingNews = source.EnableDailyBriefingNews;
    }

    private static void TrySaveClassIslandSettings()
    {
        try
        {
            var settingsServiceType = AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(assembly =>
                {
                    try { return assembly.GetTypes(); }
                    catch { return Array.Empty<Type>(); }
                })
                .FirstOrDefault(type => type.FullName == "ClassIsland.Services.SettingsService");
            var settingsService = settingsServiceType == null
                ? null
                : ClassIsland.Shared.IAppHost.Host?.Services.GetService(settingsServiceType);
            settingsServiceType?.GetMethod("SaveSettings")
                ?.Invoke(settingsService, new object?[] { "保存 AIIsland 外部插件授权" });
        }
        catch (Exception ex)
        {
            Logger.Info($"立即保存外部插件授权失败，将由 ClassIsland 稍后保存: {ex.Message}");
        }
    }

    internal static void SaveAISettingsFile(AISettings settings, string? directory = null)
    {
        var configFolder = directory ?? ConfigFolderPath
            ?? throw new InvalidOperationException("插件配置目录尚未初始化");
        Directory.CreateDirectory(configFolder);
        var configPath = Path.Combine(configFolder, "aisettings.json");

        lock (SettingsFileLock)
        {
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            var temporary = configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, json);
                if (File.Exists(configPath)) File.Replace(temporary, configPath, null);
                else File.Move(temporary, configPath);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static void OnPluginAuthorizationsChanged(object? sender, EventArgs e)
    {
        try
        {
            if (_sharedSettings != null)
                SaveAISettingsFile(_sharedSettings);
        }
        catch (Exception ex)
        {
            Logger.Error($"保存外部插件授权记录失败: {ex.Message}");
        }

        try
        {
            PluginAuthorizationsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Error($"刷新外部插件授权界面失败: {ex.Message}");
        }
    }

    /// <summary>获取自然语言解析服务实例。</summary>
    public static ReminderParserService? GetReminderParser() => _sharedReminderParser;

    /// <summary>获取遥测服务实例，供设置页展示状态与测试。</summary>
    public static TelemetryService? GetTelemetry() => _sharedTelemetry;

    /// <summary>IHostedService：在应用启动后获取核心服务，写入静态属性供各组件使用。</summary>
    internal class PluginInitializer : IHostedService
    {
        private readonly IProfileService _profileService;
        private readonly ILessonsService _lessonsService;
        private readonly ClassIsland.Core.Abstractions.Services.ITaskBarIconService? _taskBarIconService;
        private readonly Microsoft.Extensions.Logging.ILoggerFactory? _loggerFactory;
        private readonly AssistantWelcomeStartup _welcome;
        private readonly ClassIslandWelcomeIntegration _classIslandWelcome;
        private Action? _stopWaitingForAgentWelcome;
        private WelcomeWizard? _originalWelcome;
        private bool _showingOnboardingOffer;
        private volatile bool _stopping;

        public PluginInitializer(
            IProfileService profileService,
            ILessonsService lessonsService,
            ClassIsland.Core.Abstractions.Services.ITaskBarIconService? taskBarIconService,
            Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory,
            AssistantWelcomeStartup welcome,
            ClassIslandWelcomeIntegration classIslandWelcome)
        {
            _profileService = profileService;
            _lessonsService = lessonsService;
            _taskBarIconService = taskBarIconService;
            _loggerFactory = loggerFactory;
            _welcome = welcome;
            _classIslandWelcome = classIslandWelcome;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // 初始化日志服务，使日志自动写入 ClassIsland 日志系统
            Logger.Initialize(_loggerFactory);
            _classIslandWelcome.OnboardingCompleted += OnClassIslandOnboardingCompleted;
            Dispatcher.UIThread.Post(_classIslandWelcome.ObserveOpenWindows);

            // 启动匿名遥测（未启用或未配置服务器时自动跳过）
            try
            {
                _sharedTelemetry?.Start();
            }
            catch (Exception ex)
            {
                Logger.Error($"[Telemetry] 启动失败: {ex.Message}");
            }
            
            ProfileService = _profileService;
            LessonsService = _lessonsService;
            Logger.Info("ProfileService / LessonsService 已写入静态属性");

            // 统一业务时钟：设置读取是委托调用，ClassIsland 时间服务只解析一次并缓存。
            // 服务未注册或读取异常时 BusinessTime 自动回退系统时间。
            try
            {
                BusinessTime.Configure(
                    () => GetAISettings()?.TimeSource ?? Models.BusinessTimeSource.ClassIslandTime,
                    () => ClassIsland.Shared.IAppHost.TryGetService<IExactTimeService>());
                Logger.Info("业务时钟已接入 ClassIsland 时间服务");
            }
            catch (Exception ex)
            {
                Logger.Error($"业务时钟初始化失败，将使用系统时间: {ex.Message}");
            }

            // 注册托盘菜单快捷操作（IHostedService 启动阶段主窗口尚未初始化，
            // TaskBarIconService.MoreOptionsMenu 为 null，需等待 AppStarted 事件后再注册）
            if (_taskBarIconService != null)
                RegisterTrayMenuWhenReady(_taskBarIconService);
            else
                Logger.Info("ITaskBarIconService 未注入，跳过托盘菜单注册");

            ExternalPluginAuthorizationCoordinator.Initialize();
            StartAssistantDesktopWhenReady();
            StartWelcomeWhenReady();

            return Task.CompletedTask;
        }

        private void StartWelcomeWhenReady()
        {
            if (ClassIsland.Core.AppBase.Current is not { } app) return;
            var scheduled = 0;

            void Show() => Dispatcher.UIThread.Post(() =>
            {
                if (_stopping) return;
                try
                {
                    var owner = app.MainWindow as Window;
                    if (_welcome.ShouldShowOnboardingOffer(_sharedSettings?.ShowWelcomeAfterClassIslandOnboarding != false))
                    {
                        ContinueAfterClassIslandOnboarding(app);
                        return;
                    }

                    switch (_welcome.StartupGuide)
                    {
                        case AssistantWelcomeStartup.Guide.Agent when owner != null:
                            var hostSettings = app.GetType().GetProperty("Settings")?.GetValue(app);
                            _stopWaitingForAgentWelcome = _welcome.WaitForMainWindow(owner, hostSettings, () =>
                            {
                                _stopWaitingForAgentWelcome = null;
                                if (_stopping) return;
                                try { AgentWelcomeWizard.Open(); }
                                catch (Exception ex) { Logger.Error($"Agent 欢迎向导启动失败: {ex.GetType().Name}"); }
                            });
                            break;
                        case AssistantWelcomeStartup.Guide.Original:
                            ShowOriginalWelcome(owner);
                            break;
                    }
                }
                catch (Exception ex) { Logger.Error($"欢迎向导启动失败: {ex.GetType().Name}"); }
            }, DispatcherPriority.Background);

            app.AppStarted += OnStarted;
            if (app.MainWindow != null) OnStarted(app, EventArgs.Empty);

            void OnStarted(object? sender, EventArgs e)
            {
                app.AppStarted -= OnStarted;
                if (Interlocked.Exchange(ref scheduled, 1) == 0) Show();
            }
        }

        private void OnClassIslandOnboardingCompleted()
        {
            if (ClassIsland.Core.AppBase.Current is { MainWindow: not null } app)
                Dispatcher.UIThread.Post(() => ContinueAfterClassIslandOnboarding(app), DispatcherPriority.Background);
        }

        private void ContinueAfterClassIslandOnboarding(ClassIsland.Core.AppBase app)
        {
            if (_stopping || _showingOnboardingOffer) return;
            try
            {
                if (_welcome.ShouldShowOnboardingOffer(_sharedSettings?.ShowWelcomeAfterClassIslandOnboarding != false)
                    && app.GetRootWindow() is { IsVisible: true } owner)
                    _ = OfferOnboardingWelcomeAsync(owner);
                else if (_welcome.IsFirstRunRequested)
                    ShowOriginalWelcome(app.MainWindow as Window);
            }
            catch (Exception ex) { Logger.Error($"继续 AIIsland 欢迎流程失败: {ex.GetType().Name}"); }
        }

        private async Task OfferOnboardingWelcomeAsync(Window owner)
        {
            if (_stopping || _showingOnboardingOffer) return;
            _showingOnboardingOffer = true;
            try
            {
                // The ClassIsland timetable window can be only one row high. Use a separate window.
                var dialog = new TaskDialog
                {
                    XamlRoot = owner,
                    Title = "AIIsland",
                    Header = "要打开 AIIsland 欢迎向导吗？",
                    Content = AssistantUiDialogs.MessageContent("AIIsland 为 ClassIsland 提供智能课表提醒、学习总结和可随时提问的岛上助手。"),
                    Buttons =
                    [
                        new TaskDialogButton("确定", TaskDialogStandardResult.OK),
                        new TaskDialogButton("取消", TaskDialogStandardResult.Cancel) { IsDefault = true }
                    ]
                };
                var confirmed = Equals(await dialog.ShowAsync(showHosted: false), TaskDialogStandardResult.OK);
                if (_stopping || !owner.IsVisible) return;
                if (confirmed)
                {
                    if (_sharedSettings is { } current)
                    {
                        var updated = JsonSerializer.Deserialize<AISettings>(JsonSerializer.Serialize(current))!;
                        updated.WizardCompleted = false;
                        SaveAISettingsFile(updated);
                        SyncAISettings(updated);
                    }

                    _welcome.RequestFirstRun();
                }

                _welcome.DismissOnboardingOffer();
                if (!confirmed) return;

                _stopWaitingForAgentWelcome?.Invoke();
                _stopWaitingForAgentWelcome = null;
                _originalWelcome?.Close();
                ShowOriginalWelcome(owner);
            }
            catch (Exception ex)
            {
                Logger.Error($"处理 ClassIsland 迎新确认失败: {ex.GetType().Name}");
                await AssistantUiDialogs.ShowMessageAsync(owner, "无法打开欢迎向导", "请检查 AIIsland 配置目录的权限。");
            }
            finally { _showingOnboardingOffer = false; }
        }

        private void ShowOriginalWelcome(Window? owner)
        {
            if (_originalWelcome != null) return;
            var wizard = _welcome.IsFirstRunRequested && _sharedSettings is { } existing
                ? new WelcomeWizard(_welcome, JsonSerializer.Deserialize<AISettings>(JsonSerializer.Serialize(existing))!)
                : new WelcomeWizard(_welcome);
            wizard.WizardCompleted += settings =>
            {
                try
                {
                    SaveAISettingsFile(settings);
                    SyncAISettings(settings);
                    _welcome.MarkSetupCompleted();
                }
                catch (Exception ex)
                {
                    Logger.Error($"欢迎向导保存设置失败: {ex.GetType().Name}");
                    wizard.ShowSaveFailure();
                }
            };
            if (owner is not { IsVisible: true }) wizard.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (owner is { IsVisible: true }) wizard.Show(owner);
            else wizard.Show();
            _originalWelcome = wizard;
            wizard.Closed += (_, _) => _originalWelcome = null;
        }

        private void StartAssistantDesktopWhenReady()
        {
            if (!OperatingSystem.IsWindows() || ClassIsland.Core.AppBase.Current is not { } app) return;
            void Show() => Dispatcher.UIThread.Post(() =>
            {
                if (_stopping) return;
                try { AssistantDesktopButton.ShowIfEnabled(); }
                catch (Exception ex) { Logger.Info($"无法打开助手悬浮按钮: {ex.GetType().Name}"); }
            });
            if (app.MainWindow != null) Show();
            else app.AppStarted += OnStarted;

            void OnStarted(object? sender, EventArgs e)
            {
                app.AppStarted -= OnStarted;
                Show();
            }
        }

        private void RegisterTrayMenuWhenReady(ITaskBarIconService taskBarService)
        {
            try
            {
                var app = ClassIsland.Core.AppBase.Current;
                if (app?.MainWindow is not null)
                {
                    TrayMenuRegistrar.Register(taskBarService);
                    Logger.Info("[TrayMenu] 主窗口已存在，直接注册托盘菜单");
                    return;
                }

                if (app is null)
                {
                    Logger.Warn("[TrayMenu] AppBase.Current 为空，无法注册托盘菜单");
                    return;
                }

                Logger.Info("[TrayMenu] 主窗口尚未初始化，等待 AppStarted 事件后注册");
                EventHandler? handler = null;
                handler = (_, _) =>
                {
                    try
                    {
                        TrayMenuRegistrar.Register(taskBarService);
                        Logger.Info("[TrayMenu] AppStarted 事件触发，托盘菜单已注册");
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"[TrayMenu] AppStarted 中注册托盘菜单失败: {ex.Message}");
                    }
                    finally
                    {
                        app.AppStarted -= handler;
                    }
                };
                app.AppStarted += handler;
            }
            catch (Exception ex)
            {
                Logger.Error($"[TrayMenu] 准备托盘菜单注册失败: {ex.Message}");
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping = true;
            _classIslandWelcome.OnboardingCompleted -= OnClassIslandOnboardingCompleted;
            Dispatcher.UIThread.Post(() =>
            {
                _stopWaitingForAgentWelcome?.Invoke();
                _stopWaitingForAgentWelcome = null;
                _classIslandWelcome.Dispose();
                AssistantDesktopButton.CloseCurrent();
            });
            BusinessTime.Reset();

            var telemetry = _sharedTelemetry;
            if (telemetry == null) return;

            try
            {
                await telemetry.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(6), cancellationToken);
            }
            catch (Exception ex)
            {
                Logger.Info($"[Telemetry] 关闭时出现异常: {ex.Message}");
            }
        }
    }

    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        try
        {
            Logger.Info("插件初始化开始...");

            // 0. 存储配置文件夹路径供其他组件使用
            ConfigFolderPath = PluginConfigFolder;
            var welcomeStartup = new AssistantWelcomeStartup(PluginConfigFolder);
            services.AddSingleton(welcomeStartup);
            // The host can open its welcome wizard before hosted services finish starting.
            var isOnboardingLaunch = Environment.GetCommandLineArgs().Contains("--onboarding");
            services.AddSingleton(new ClassIslandWelcomeIntegration(
                () => welcomeStartup.MarkOnboardingCompleted(
                    _sharedSettings?.ShowWelcomeAfterClassIslandOnboarding != false, isOnboardingLaunch),
                isOnboardingLaunch));

            // 1. 初始化 AI 报错文案生成器（不再内置预设句子，失败时明确报错）
            var fallback = new AiErrorPhraseService();
            services.AddSingleton(fallback);
            Logger.Info("AiErrorPhraseService 初始化完成");

            // 1.5. 加载 3 套语气风格提示词 JSON
            PromptTemplates.Load(PluginConfigFolder);
            Logger.Info("PromptTemplates 初始化完成");

            // 2. 初始化 AI 聊天服务（统一后端：缓存 + 重试 + 降级 + 本地调用日志）
            var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var invocationLogDirectory = Path.Combine(PluginConfigFolder, "Logs", "AIRequests");
            var invocationLogger = new AIInvocationLogger(invocationLogDirectory);
            var aiService = new AIChatService(http, fallback, invocationLogger);
            // 联网搜索服务：开关默认关闭，未配置时所有入口自动退化为普通对话
            var webSearchService = new WebSearchService();
            aiService.WebSearch = webSearchService;
            // 网页抓取服务（web_fetch 工具）：搜索摘要不够时由模型自主打开原文
            aiService.WebFetch = new WebFetchService();
            // DeepSeek 官方抓取兜底：本地抓不到（JS 渲染、反爬）时改由服务端抓
            aiService.DeepSeekFetch = new DeepSeekFetchProvider();
            // 站点内置 Tavily 抓取：本地抓不到时先走自己的实例（无需 API Key），再考虑 DeepSeek
            aiService.TavilyExtract = new TavilyExtractProvider();
            _sharedInvocationLogger = invocationLogger;
            _sharedAiService = aiService;
            services.AddSingleton(invocationLogger);
            services.AddSingleton(aiService);
            services.AddSingleton(webSearchService);
            Logger.Info($"AIChatService 初始化完成，调用日志目录: {invocationLogDirectory}");

            // 3. 启动时从配置文件加载 AI 设置并同步到服务
            try
            {
                var configPath = Path.Combine(PluginConfigFolder, "aisettings.json");
                if (File.Exists(configPath))
                {
                    var json = File.ReadAllText(configPath);
                    var settings = JsonSerializer.Deserialize<AISettings>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AISettings();
                    settings.TimeSource = settings.TimeSource.Normalize();
                    if (MigrateAISettings(settings, IsLegacyTrayMenuSettings(json)))
                    {
                        File.WriteAllText(configPath, JsonSerializer.Serialize(settings,
                            new JsonSerializerOptions { WriteIndented = true }));
                    }
                    aiService.SyncFrom(settings);
                    invocationLogger.RetentionDays = settings.AiLogRetentionDays;
                    _sharedSettings = settings;
                    Logger.Info($"已加载 AI 设置，调用日志保留 {invocationLogger.RetentionDays} 天");
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"加载 AI 设置失败: {ex.Message}");
            }

            _ = invocationLogger.CleanupExpiredLogsAsync();

            // 4.5 注册托管服务：应用启动后自动获取 IProfileService / ILessonsService
            services.AddHostedService<PluginInitializer>();
            Logger.Info("PluginInitializer 已注册");

            // 4.6 匿名遥测：只上报在线状态、错误与崩溃，关闭后不建立任何连接
            try
            {
                _sharedSettings ??= new AISettings();
                _sharedSettings.Telemetry ??= new Models.TelemetrySettings();
                var telemetry = new TelemetryService(
                    _sharedSettings.Telemetry,
                    PluginConfigFolder,
                    () => SaveAISettingsFile(_sharedSettings!));
                _sharedTelemetry = telemetry;
                services.AddSingleton(telemetry);
                Logger.Info($"TelemetryService 已创建（启用={_sharedSettings.Telemetry.Enabled}，" +
                            $"服务器={_sharedSettings.Telemetry.ServerHost}:{_sharedSettings.Telemetry.ServerPort}）");
            }
            catch (Exception ex)
            {
                Logger.Error($"初始化遥测服务失败: {ex.Message}");
            }

            // 5. 注册自然语言解析服务
            var parser = new ReminderParserService(aiService);
            services.AddSingleton(parser);
            _sharedReminderParser = parser;
            Logger.Info("ReminderParserService 已注册");

            // 5.5. 初始化授权守卫并注册公开 API
            var settingsForAuth = _sharedSettings ?? new AISettings();
            _sharedSettings = settingsForAuth;
            var authGuard = new AuthGuard(settingsForAuth);
            authGuard.EntriesChanged += OnPluginAuthorizationsChanged;
            _sharedAuthGuard = authGuard;
            var publicApi = new AIIslandApi(aiService, authGuard, parser);
            services.AddSingleton(authGuard);
            services.AddSingleton<AIIslandApi>(publicApi);
            services.AddSingleton<ClassIsland.AISmartClass.PublicApi.IAIIslandApi>(publicApi);
            Logger.Info("AIIslandApi / AuthGuard 已注册，外部插件可通过 IAIIslandApi 调用 AI 能力");

            // 5. 注册提醒提供方（课前提醒 / 放学总结 / 换课提醒 / 定时提醒）
            services.AddNotificationProvider<SmartClassNotifier, SmartClassNotifierSettingsControl>();
            services.AddNotificationProvider<ExamModeScheduler>();
            services.AddSingleton<ExamNotificationFilterService>();
            services.AddHostedService(provider => provider.GetRequiredService<ExamNotificationFilterService>());
            Logger.Info("SmartClassNotifier / ExamModeScheduler / ExamNotificationFilterService 已注册");

            services.AddAction<GenerateAiNotificationAction, GenerateAiNotificationActionSettingsControl>();
            services.AddAction<RefreshAiIslandComponentsAction, RefreshAiIslandComponentsActionSettingsControl>();
            services.AddAction<ShowTomorrowScheduleAction>();
            services.AddAction<TriggerAiIslandReminderAction, TriggerAiIslandReminderActionSettingsControl>();
            services.AddAction<SetAiIslandExamModeAction, SetAiIslandExamModeActionSettingsControl>();
            Logger.Info("4 个 ClassIsland 自动化动作已注册");

            // 6. 注册主界面组件（每个功能独立为一个组件，用户可自由排列，带设置控件）
            services.AddComponent<Controls.ScheduleInsight.ScheduleInsight, Controls.ScheduleInsight.ScheduleInsightSettingsControl>();
            services.AddComponent<Controls.HomeworkEstimate.HomeworkEstimate, Controls.HomeworkEstimate.HomeworkEstimateSettingsControl>();
            services.AddComponent<Controls.ClassCountdown.ClassCountdown, Controls.ClassCountdown.ClassCountdownSettingsControl>();
            services.AddComponent<Controls.CurrentHint.CurrentHint, Controls.CurrentHint.CurrentHintSettingsControl>();
            services.AddComponent<Controls.DifficultyInfo.DifficultyInfo, Controls.DifficultyInfo.DifficultyInfoSettingsControl>();
            services.AddComponent<Controls.IslandAssistant.IslandAssistant, Controls.IslandAssistant.IslandAssistantSettingsControl>();
            services.AddSingleton(_ => Assistant);
            services.AddHostedService<AssistantLifetimeService>();
            services.AddHostedService(_ => AssistantHotkeys);
            Logger.Info("6 个主界面组件已注册");

            // 6.5. 反射替换组件图标为自定义字体图标（主题感知自动变色）
            IconPatcher.PatchAll();

            // 7. 注册 AI 设置页面（API 端点 / Key / 模型配置），以及岛上助手的独立设置页
            services.AddSingleton(new AiIslandConfigPath(PluginConfigFolder));
            services.AddSettingsPage<AISettingsPage>();
            services.AddSettingsPage<AgentSettingsPage>();
            SettingsPageIconPatcher.Initialize();
            AutomationIconPatcher.Initialize();
            Logger.Info("AISettingsPage 与 AgentSettingsPage 已注册");

            // 8. 考试模式 HTTP 服务器由 ExamModeServer.GetOrCreate() 统一管理进程级单例，
            // 避免依赖注入容器再构造第二个未被实际使用的实例。
            Logger.Info("ExamModeServer 进程级单例已就绪");

            // 9.5. 启动时配置状态提醒（ShowConfigStatusOnStartup）
            try
            {
                if (_sharedSettings is { ShowConfigStatusOnStartup: true } && string.IsNullOrWhiteSpace(_sharedSettings.ApiKey))
                {
                    Logger.Info("未配置 API Key，将在启动后显示状态提醒");
                    // 稍后在 UI 线程弹出提醒（等待主窗口就绪）
                    Task.Run(async () =>
                    {
                        await Task.Delay(2500); // 等待 ClassIsland 主窗口就绪
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            Logger.Info("API Key 未配置：建议在设置中填入以启用 AI 功能");
                        });
                    });
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"启动状态提醒失败: {ex.Message}");
            }

        // 10. 同步 ExamModeServer 开关（无需构建独立 ServiceProvider）
        try
        {
            var examServer = ExamModeServer.GetOrCreate();
            if (_sharedSettings != null)
            {
                examServer.Enabled = _sharedSettings.EnableExamModeLocalServer;
                Logger.Info($"ExamModeServer Enabled={examServer.Enabled}");
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"同步 ExamModeServer 开关失败: {ex.Message}");
        }

        Logger.Info("插件初始化完成 ✓");
        }
        catch (Exception ex)
        {
            Logger.Error($"插件初始化失败: {ex.GetType().Name}: {ex.Message}");
            Logger.Info($"堆栈: {ex.StackTrace}");
        }
    }
}
