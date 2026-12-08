using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record ClassPlanOption(Guid Id, string Name);

internal sealed record DutyJobSnapshot(string Name, IReadOnlyList<string> Workers);

internal sealed record DutySnapshot(string Source, string PlanName, string Mode,
    IReadOnlyList<string> Students, IReadOnlyList<string> Projects, IReadOnlyList<DutyJobSnapshot> Jobs);

internal sealed record ReminderSnapshot(Guid Id, string Label, string Content, bool Enabled);

internal sealed record ReminderDraft(string Type, string Content, DateTime? FixedTime, string? Subject, int MinutesBefore);

internal sealed record AutomationSnapshot(string Name, bool Enabled, IReadOnlyList<string> Triggers, int ActionCount)
{
    public IReadOnlyList<string> ActionIds { get; init; } = [];
    public IReadOnlyList<string> TriggerIds { get; init; } = [];
}
internal sealed record AutomationOption(string Id, string Name);
internal sealed record WorkflowItemDraft(string Id, JsonElement? Settings);
internal sealed record WorkflowConditionDraft(string Id, JsonElement? Settings, bool Reversed);
internal sealed record WorkflowConditionGroupDraft(string Mode, IReadOnlyList<WorkflowConditionDraft> Rules);
internal sealed record WorkflowConditionsDraft(string Mode, IReadOnlyList<WorkflowConditionGroupDraft> Groups);
internal sealed record WorkflowDraft(string Name, string? Trigger, string? Target, bool? Enabled)
{
    public IReadOnlyList<WorkflowItemDraft>? Triggers { get; init; }
    public IReadOnlyList<WorkflowItemDraft>? Actions { get; init; }
    public IReadOnlyList<WorkflowItemDraft>? AppendActions { get; init; }
    public WorkflowConditionsDraft? Conditions { get; init; }
}
internal sealed record WorkflowEditSnapshot(object Collection, object? Workflow, string? Version, string Description);
internal sealed record ScheduleImportLesson(int Period, string Subject, string Start, string End);
internal sealed record RecurringScheduleDay(string Name, DayOfWeek Weekday, int Cycle, IReadOnlyList<ScheduleImportLesson> Lessons)
{
    public string Timing => $"周{"日一二三四五六"[(int)Weekday]} · {Cycle switch { 1 => "单周", 2 => "双周", _ => "每周" }}";
}
internal sealed record RecurringScheduleSnapshot(object Profile, string Path, Guid GroupId, string GroupName,
    IReadOnlyList<Guid> Replaced, string? Before, string Version);
internal sealed record ScheduleImportSnapshot(object Profile, object? Baseline, string Description)
{
    public IReadOnlyList<ScheduleImportLesson> Lessons { get; init; } = [];
}
internal sealed record DutyEditSnapshot(string Group, int Day, int Slot, string Time, string Project,
    string[] People, bool LocalFile, object Identity);
internal sealed record DutySlot(string Group, int Day, int Slot, string Time, string[] Projects);

/// <summary>配置摘要：只放可以给模型看的字段，密钥只报告是否已填写。</summary>
internal sealed record AssistantConfigSummary(string Ai, string ClassIsland, string Reminders);

/// <summary>
/// Agent 与 ClassIsland 宿主之间的最小桥接面。真实实现走宿主服务，测试里可以整体替换。
/// 所有会改动宿主状态的方法只负责执行并核验，返回 null 表示成功，否则返回给模型看的错误说明。
/// </summary>
internal interface IClassIslandBridge
{
    /// <summary>宿主服务是否可用；不可用时返回原因。</summary>
    string? UnavailableReason { get; }

    IReadOnlyList<ClassPlanOption> Plans();

    /// <summary>指定日期当前是否被单日调课覆盖；返回被覆盖到的课表名。</summary>
    string? OrderedPlanName(DateTime date);

    /// <summary>写入或清除单日课表覆盖（planId 为 null 表示恢复按周期自动），并回读核验。</summary>
    string? SetOrderedPlan(DateTime date, Guid? planId);

    DutySnapshot? ReadDuty(DateTime date);

    IReadOnlyList<ReminderSnapshot> Reminders();

    string? AddReminder(ReminderDraft draft);

    bool ExamModeRunning { get; }

    Task<string?> SetExamModeAsync(bool enabled, CancellationToken ct);

    IReadOnlyList<AutomationSnapshot> Automations();
    IReadOnlyList<AutomationOption> AutomationActions() => [];
    IReadOnlyList<AutomationOption> AutomationTriggers() => [];
    IReadOnlyList<AutomationOption> AutomationConditions() => [];
    JsonElement? AutomationConditionSettings(string id) => null;
    IReadOnlyList<AutomationOption>? AutomationConditionOptions(string id) => null;
    JsonElement? AutomationSettings(string id, bool trigger) => null;

    string? SetAutomationEnabled(string name, bool enabled);

    AssistantConfigSummary Config();
    IReadOnlyList<HostSetting> HostSettings();
    void SetHostSetting(HostSetting expected, object value);
    WorkflowEditSnapshot ReadWorkflow(string? name);
    string PreviewWorkflow(WorkflowDraft draft) => ClassIslandBridge.DescribeWorkflow(draft);
    void SaveWorkflow(WorkflowEditSnapshot expected, WorkflowDraft draft);
    IReadOnlyList<string> Subjects();
    ScheduleImportSnapshot ReadScheduleImport(DateTime date);
    void ApplyScheduleImport(DateTime date, ScheduleImportSnapshot expected, IReadOnlyList<ScheduleImportLesson> lessons,
        IReadOnlyList<string> newSubjects);
    RecurringScheduleSnapshot ReadRecurringSchedule(IReadOnlyList<RecurringScheduleDay> days, bool replaceExisting);
    void SaveRecurringSchedule(RecurringScheduleSnapshot expected, IReadOnlyList<RecurringScheduleDay> days,
        IReadOnlyList<string> newSubjects);
    DutyEditSnapshot ReadDutyEdit(string group, int day, int slot, string project);
    IReadOnlyList<DutySlot> DutySlots();
    void SaveDutyEdit(DutyEditSnapshot expected, string[] people);
}
