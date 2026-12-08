using System.Globalization;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Models;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>
/// 真实宿主桥接：课表来自 IProfileService/ILessonsService，提醒来自通知提供者的实时设置，
/// 考试模式复用自动化入口，其余只读能力按需查询服务，服务缺失时给出可读原因而不是抛异常。
/// </summary>
internal sealed partial class ClassIslandBridge : IClassIslandBridge
{
    public string? UnavailableReason
    {
        get
        {
            if (Plugin.ProfileService?.Profile == null || Plugin.LessonsService == null)
                return "ClassIsland 课表服务尚未就绪，请稍后再试。";
            return null;
        }
    }

    public IReadOnlyList<ClassPlanOption> Plans()
    {
        var profile = Plugin.ProfileService?.Profile;
        if (profile == null) return [];
        return OnUi(() => profile.ClassPlans
            .Where(pair => pair.Value.IsEnabled && !pair.Value.IsOverlay)
            .Select(pair => new ClassPlanOption(pair.Key, (pair.Value.Name ?? "").Trim()))
            .Where(option => option.Name.Length > 0)
            .OrderBy(option => option.Name, StringComparer.CurrentCulture)
            .ToArray());
    }

    public string? OrderedPlanName(DateTime date)
    {
        var profile = Plugin.ProfileService?.Profile;
        if (profile == null) return null;
        return OnUi(() => profile.OrderedSchedules.TryGetValue(date.Date, out var ordered)
                          && profile.ClassPlans.TryGetValue(ordered.ClassPlanId, out var plan)
            ? (plan.Name ?? "").Trim()
            : null);
    }

    public string? SetOrderedPlan(DateTime date, Guid? planId) => OnUi(() =>
    {
        ClassIslandHostSettings.EnsureEditable();
        var profile = Plugin.ProfileService?.Profile;
        var lessons = Plugin.LessonsService;
        if (profile == null || lessons == null) return "ClassIsland 课表服务尚未就绪。";
        profile.OrderedSchedules.TryGetValue(date.Date, out var original);
        if (planId is { } id)
        {
            if (!profile.ClassPlans.TryGetValue(id, out var plan)) return "目标课表已不存在，请重新查询可用课表。";
            if (!plan.IsEnabled || plan.IsOverlay) return "目标课表不是可用的普通课表。";
            profile.OrderedSchedules[date.Date] = new OrderedSchedule { ClassPlanId = id };
        }
        else
        {
            profile.OrderedSchedules.Remove(date.Date);
        }

        try
        {
            var applied = lessons.GetClassPlanByDate(date, out var actual);
            if (planId is { } target && actual != target)
                throw new InvalidOperationException($"该日实际生效的是「{applied?.Name ?? "无课表"}」，无法应用目标课表。");
            Plugin.ProfileService!.SaveProfile();
            VerifyOrderedPlan(Plugin.ProfileService.CurrentProfilePath, date, planId);
            return null;
        }
        catch
        {
            if (original == null) profile.OrderedSchedules.Remove(date.Date);
            else profile.OrderedSchedules[date.Date] = original;
            Plugin.ProfileService!.SaveProfile();
            throw;
        }
    });

    public DutySnapshot? ReadDuty(DateTime date)
    {
        var settings = Plugin.SmartClassNotifierInstance?.Settings;
        if (settings == null) return null;
        var allowed = PluginIntegrationService.GetAuthorizedDutyPluginIds(settings);
        // 今天沿用组件优先的实时读取；其他日期由 DutyList / DutyIsland 按配置推算。
        var info = DutyStudentService.GetDutyStudentsForDate(DateOnly.FromDateTime(date), allowed);
        return info == null ? null : new DutySnapshot(info.Source,
            string.IsNullOrWhiteSpace(info.PlanName) ? info.Source : info.PlanName,
            info.Mode, info.Students, info.Projects,
            info.Jobs.Select(job => new DutyJobSnapshot(job.Name, job.Workers)).ToArray());
    }

    public IReadOnlyList<ReminderSnapshot> Reminders()
    {
        var reminders = Plugin.SmartClassNotifierInstance?.Settings?.CustomReminders;
        if (reminders == null) return [];
        return OnUi(() => reminders.Select(ToSnapshot).ToArray());
    }

    public string? AddReminder(ReminderDraft draft) => OnUi(() =>
    {
        ClassIslandHostSettings.EnsureEditable();
        var provider = Plugin.SmartClassNotifierInstance;
        var settings = provider?.Settings;
        if (settings == null) return "通知服务尚未就绪，无法创建提醒。";
        if (draft.Type == "once" && draft.FixedTime <= BusinessTime.Now)
            return "确认时提醒时间已过去，请重新选择时间。";
        var reminder = new CustomReminder
        {
            Type = draft.Type switch
            {
                "daily" => ReminderType.DailyRepeat,
                "subject" => ReminderType.SubjectLinked,
                _ => ReminderType.FixedTime
            },
            Content = draft.Content,
            FixedDateTime = draft.FixedTime,
            SubjectName = draft.Subject,
            MinutesBefore = draft.MinutesBefore,
            IsEnabled = true,
            IsRepeating = draft.Type != "once"
        };
        if (settings.CustomReminders.Any(existing => existing.Type == reminder.Type && existing.IsEnabled
            && existing.Content == reminder.Content && existing.SubjectName == reminder.SubjectName
            && (reminder.Type == ReminderType.DailyRepeat
                ? existing.FixedDateTime?.TimeOfDay == reminder.FixedDateTime?.TimeOfDay
                : existing.FixedDateTime == reminder.FixedDateTime)
            && (reminder.Type != ReminderType.SubjectLinked || existing.MinutesBefore == reminder.MinutesBefore)))
            return "已有相同的启用提醒。";
        var file = ClassIslandSettingsFile.ForHost();
        settings.CustomReminders.Add(reminder);
        try
        {
            if (!ClassIslandHostSettings.TrySave("AIIsland 助手创建提醒"))
                file.AppendReminder(provider!.ProviderGuid, reminder);
            if (!file.ContainsReminder(provider!.ProviderGuid, reminder.Id))
                throw new IOException("提醒保存后未在本地配置找到。");
            return null;
        }
        catch
        {
            settings.CustomReminders.Remove(reminder);
            throw;
        }
    });

    public bool ExamModeRunning => ExamModeServer.GetOrCreate().IsRunning;

    public async Task<string?> SetExamModeAsync(bool enabled, CancellationToken ct)
    {
        var ok = await AIRegenerationService.SetExamModeAsync(enabled, openDashboard: false, ct)
            .ConfigureAwait(false);
        return ok ? null : "考试模式切换失败，请查看插件日志。";
    }

    public IReadOnlyList<AutomationSnapshot> Automations()
    {
        var service = ClassIsland.Shared.IAppHost.TryGetService<IAutomationService>();
        if (service?.Workflows == null) return [];
        return OnUi(() => service.Workflows.Select(workflow => new AutomationSnapshot(
            (workflow.ActionSet.Name ?? "").Trim(),
            workflow.ActionSet.IsEnabled,
            workflow.Triggers.Select(trigger => trigger.AssociatedTriggerInfo?.Name ?? trigger.Id).ToArray(),
            workflow.ActionSet.ActionItems.Count)
        {
            TriggerIds = workflow.Triggers.Select(trigger => trigger.Id).ToArray(),
            ActionIds = workflow.ActionSet.ActionItems.Select(action => action.Id).ToArray()
        }).ToArray());
    }

    public string? SetAutomationEnabled(string name, bool enabled) => OnUi(() =>
    {
        ClassIslandHostSettings.EnsureEditable();
        var service = ClassIsland.Shared.IAppHost.TryGetService<IAutomationService>();
        if (service?.Workflows == null) return "自动化服务尚未就绪。";
        var matches = service.Workflows
            .Where(workflow => string.Equals((workflow.ActionSet.Name ?? "").Trim(), name.Trim(),
                StringComparison.CurrentCultureIgnoreCase))
            .ToArray();
        if (matches.Length == 0) return $"未找到名为「{name}」的自动化规则。";
        if (matches.Length > 1) return $"有多条同名规则「{name}」，请在 ClassIsland 自动化设置里手动区分。";
        var previous = matches[0].ActionSet.IsEnabled;
        matches[0].ActionSet.IsEnabled = enabled;
        try
        {
            service.SaveConfig("AIIsland 助手调整自动化开关");
            VerifyWorkflowSaved(service, matches[0]);
        }
        catch
        {
            matches[0].ActionSet.IsEnabled = previous;
            service.SaveConfig("AIIsland 助手还原未通过核验的自动化开关");
            throw;
        }
        return matches[0].ActionSet.IsEnabled == enabled ? null : "开关状态没有生效，请稍后重试。";
    });

    public AssistantConfigSummary Config() => new(AiText(), ClassIslandText(), ReminderText());

    private static ReminderSnapshot ToSnapshot(CustomReminder reminder) => new(reminder.Id,
        reminder.Type switch
        {
            ReminderType.DailyRepeat when reminder.FixedDateTime is { } time => $"每天 {time:HH:mm}",
            ReminderType.SubjectLinked =>
                $"每节{reminder.SubjectName}课前 {Math.Max(0, reminder.MinutesBefore)} 分钟",
            ReminderType.FixedTime when reminder.FixedDateTime is { } fixedTime =>
                fixedTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            _ => "未设置时间"
        },
        reminder.Content, reminder.IsEnabled);

    private static string AiText()
    {
        var ai = Plugin.GetAISettings();
        if (ai == null) return "AI 设置尚未加载。";
        var key = string.IsNullOrWhiteSpace(ai.ApiKey) ? "未填写" : "已填写";
        var thinking = ai.EnableDeepThinking ? ai.ThinkingEffort.ToString() : "关闭";
        var tokens = ai.MaxTokens <= 0 ? "不限制" : ai.MaxTokens.ToString(CultureInfo.InvariantCulture);
        var timeout = ai.TimeoutSeconds <= 0 ? "不限制" : ai.TimeoutSeconds + " 秒";
        return string.Join('\n',
            $"模型：{ai.Model}",
            $"接口：{SafeEndpoint(ai.Endpoint)}",
            $"密钥：{key}",
            $"语气：{ToneName(ai.ToneStyle)}",
            $"深度思考：{thinking}",
            $"输出上限：{tokens}",
            $"超时：{timeout}",
            $"联网搜索：{(ai.EnableWebSearch ? "开启" : "关闭")}");
    }

    private string ClassIslandText()
    {
        var profile = Plugin.ProfileService?.Profile;
        if (profile == null) return "ClassIsland 档案尚未加载。";
        var group = profile.ClassPlanGroups.TryGetValue(profile.SelectedClassPlanGroupId, out var selected)
            ? (selected.Name ?? "默认分组")
            : "默认分组";
        var automations = Automations();
        var duty = PluginIntegrationService.GetInstalledPlugins()
            .Select(plugin => plugin.Name).ToArray();
        return string.Join('\n',
            $"档案：{profile.Name}",
            $"课表：{profile.ClassPlans.Count} 张",
            $"科目：{profile.Subjects.Count} 个",
            $"时间表：{profile.TimeLayouts.Count} 张",
            $"当前课表分组：{group}",
            $"自动化规则：{automations.Count} 条",
            "可管理设置：" + string.Join('、', ClassIslandHostSettings.List().Select(item => item.Key)),
            duty.Length == 0 ? "值日插件：未安装" : "可联动插件：" + string.Join('、', duty));
    }

    private static string ReminderText()
    {
        var reminders = Plugin.SmartClassNotifierInstance?.Settings?.CustomReminders;
        if (reminders == null) return "通知服务尚未就绪。";
        var enabled = reminders.Count(reminder => reminder.IsEnabled);
        var daily = reminders.Count(reminder => reminder.Type == ReminderType.DailyRepeat);
        var subject = reminders.Count(reminder => reminder.Type == ReminderType.SubjectLinked);
        return $"自定义提醒：共 {reminders.Count} 条（启用 {enabled} 条，每日重复 {daily} 条，课前关联 {subject} 条）";
    }

    private static string ToneName(int tone) => tone switch
    {
        0 => "活泼",
        2 => "严肃",
        _ => "标准"
    };

    /// <summary>只保留协议与主机，避免把查询串里的凭据写进模型上下文。</summary>
    internal static string SafeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return "未填写";
        return Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}"
            : "已填写";
    }

    private static T OnUi<T>(Func<T> action)
        => Dispatcher.UIThread.CheckAccess() ? action() : Dispatcher.UIThread.Invoke(action);
}
