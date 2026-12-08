using System.Globalization;
using System.Text.Json.Nodes;
using ClassIsland.Core;
using ClassIsland.Shared.Models.Profile;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class ClassIslandBridge
{
    public ScheduleImportSnapshot ReadScheduleImport(DateTime date) => OnUi(() =>
    {
        var profile = Plugin.ProfileService?.Profile
            ?? throw new InvalidOperationException("ClassIsland 档案尚未就绪。");
        var service = Plugin.LessonsService ?? throw new InvalidOperationException("ClassIsland 课表服务尚未就绪。");
        var effective = service.GetClassPlanByDate(date, out var id);
        profile.OrderedSchedules.TryGetValue(date.Date, out var ordered);
        var active = LessonTimeline.Build(effective).Select(item => new ScheduleImportLesson(item.Class.Index + 1,
            ScheduleQueryHelper.GetSubjectName(Plugin.ProfileService, item.Class.SubjectId),
            item.Layout.StartTime.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
            item.Layout.EndTime.ToString(@"hh\:mm", CultureInfo.InvariantCulture))).ToArray();
        var lines = active.Select(item => $"{item.Subject} {item.Start}–{item.End}");
        var baseline = new ScheduleBaseline(ordered, id, effective?.Name, string.Join('\n', lines),
            profile.IsOverlayClassPlanEnabled);
        return new ScheduleImportSnapshot(profile, baseline, $"档案：{profile.Name}\n日期：{date:yyyy-MM-dd}\n"
            + (effective == null ? "当前无课表" : $"当前课表：{effective.Name}\n{baseline.Timeline}"))
        {
            Lessons = active
        };
    });

    public void ApplyScheduleImport(DateTime date, ScheduleImportSnapshot expected, IReadOnlyList<ScheduleImportLesson> lessons,
        IReadOnlyList<string> newSubjects) => OnUi(() =>
    {
        ClassIslandHostSettings.EnsureEditable();
        var service = Plugin.ProfileService ?? throw new InvalidOperationException("ClassIsland 档案尚未就绪。");
        var lessonsService = Plugin.LessonsService ?? throw new InvalidOperationException("ClassIsland 课表服务尚未就绪。");
        var current = ReadScheduleImport(date);
        if (!ReferenceEquals(expected.Profile, current.Profile) || !Equals(expected.Baseline, current.Baseline))
            throw new InvalidOperationException("目标日期的课表已变化，请重新预览。");
        if (date.Date < BusinessTime.Now.Date) throw new InvalidOperationException("无法为已经过去的日期录入临时课表。");

        var profile = service.Profile;
        var original = (ScheduleBaseline)current.Baseline!;
        if (!original.OverlaysEnabled && profile.OrderedSchedules.Any(pair =>
                pair.Key.Date != date.Date && profile.ClassPlans.TryGetValue(pair.Value.ClassPlanId, out var other) && other.IsOverlay))
            throw new InvalidOperationException("档案中有其他日期的临时层处于关闭状态，请先在 ClassIsland 中检查临时层设置。");
        var planId = Guid.NewGuid();
        var name = $"{date:yyyy-MM-dd} AIIsland 临时课表";
        var source = original.EffectiveId is { } sourceId ? profile.ClassPlans.GetValueOrDefault(sourceId) : null;
        var existingLayout = source == null ? null : profile.TimeLayouts.GetValueOrDefault(source.TimeLayoutId);
        var reuseLayout = existingLayout != null
            && existingLayout.Layouts.Where(item => item.TimeType == 0)
                .Select(item => (item.StartTime, item.EndTime))
                .SequenceEqual(lessons.Select(row => (ParseTime(row.Start), ParseTime(row.End))));
        // Preserve breaks and action time points when the lesson slots match the existing layout.
        var timeId = reuseLayout ? source!.TimeLayoutId : Guid.NewGuid();
        var layout = reuseLayout ? existingLayout! : new TimeLayout { Name = name };
        if (!reuseLayout)
        {
            var overlayProperty = layout.GetType().GetProperty("IsOverlay");
            if (overlayProperty is { CanWrite: true } && overlayProperty.PropertyType == typeof(bool))
                overlayProperty.SetValue(layout, true);
        }
        var plan = new ClassPlan { Name = name, IsEnabled = true, IsOverlay = true, TimeLayoutId = timeId,
            OverlaySetupTime = date.Date, OverlaySourceId = original.EffectiveId };
        var addedSubjects = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        PopulateLessons(profile, plan, layout, lessons, newSubjects, addedSubjects, reuseLayout);
        try
        {
            foreach (var (subject, id) in addedSubjects) profile.Subjects.Add(id, new Subject { Name = subject });
            if (!reuseLayout) profile.TimeLayouts.Add(timeId, layout);
            profile.ClassPlans.Add(planId, plan);
            profile.IsOverlayClassPlanEnabled = true;
            profile.OrderedSchedules[date.Date] = new OrderedSchedule { ClassPlanId = planId };
            lessonsService.GetClassPlanByDate(date, out var effective);
            if (effective != planId || LessonTimeline.Build(plan).Count != lessons.Count)
                throw new InvalidOperationException("新课表未成为指定日期的生效课表，或时间布局未完整关联。");
            service.SaveProfile();
            VerifyOrderedPlan(service.CurrentProfilePath, date, planId, timeId);
        }
        catch
        {
            if (original.Ordered == null) profile.OrderedSchedules.Remove(date.Date);
            else profile.OrderedSchedules[date.Date] = original.Ordered;
            profile.ClassPlans.Remove(planId);
            if (!reuseLayout) profile.TimeLayouts.Remove(timeId);
            foreach (var id in addedSubjects.Values) profile.Subjects.Remove(id);
            profile.IsOverlayClassPlanEnabled = original.OverlaysEnabled;
            service.SaveProfile();
            throw;
        }
        return true;
    });

    private static void PopulateLessons(Profile profile, ClassPlan plan, TimeLayout layout,
        IReadOnlyList<ScheduleImportLesson> lessons, IReadOnlyList<string> newSubjects,
        Dictionary<string, Guid> addedSubjects, bool reuseLayout)
    {
        for (var index = 0; index < lessons.Count; index++)
        {
            var row = lessons[index];
            var subjects = profile.Subjects.Where(item => SameName(item.Value.Name, row.Subject)).ToArray();
            if (subjects.Length > 1 || subjects.Length == 0 && !newSubjects.Contains(row.Subject, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"科目「{row.Subject}」未唯一匹配，请先校对档案科目。");
            if (subjects.Length > 0 && newSubjects.Contains(row.Subject, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"科目「{row.Subject}」在确认期间已创建，请重新预览。");
            var subjectId = subjects.Length > 0 ? subjects[0].Key : Guid.Empty;
            if (subjectId == Guid.Empty && !addedSubjects.TryGetValue(row.Subject, out subjectId))
                addedSubjects.Add(row.Subject, subjectId = Guid.NewGuid());
            if (!reuseLayout)
            {
                var start = ParseTime(row.Start);
                if (!plan.IsOverlay && index > 0)
                {
                    var previousEnd = ParseTime(lessons[index - 1].End);
                    if (previousEnd < start)
                        layout.Layouts.Add(new TimeLayoutItem { StartTime = previousEnd, EndTime = start, TimeType = 1 });
                }
                layout.Layouts.Add(new TimeLayoutItem { StartTime = start, EndTime = ParseTime(row.End) });
            }
            plan.Classes.Add(new ClassInfo { SubjectId = subjectId, Index = index, IsEnabled = true, CurrentTimeLayout = layout });
        }
    }

    private static TimeSpan ParseTime(string value) =>
        TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan();

    internal static void VerifyOrderedPlan(string profilePath, DateTime date, Guid? expected, Guid? timeLayout = null)
    {
        var json = new ClassIslandSettingsFile(ResolveProfilePath(profilePath)).Read();
        if (json["OrderedSchedules"] is not JsonObject schedules)
        {
            if (expected == null && !json.ContainsKey("OrderedSchedules")) return;
            throw new IOException("档案中的日期调课格式不兼容。");
        }
        var entry = schedules.FirstOrDefault(item => DateTime.TryParse(item.Key, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var savedDate) && savedDate.Date == date.Date);
        if (expected == null ? entry.Value != null
            : entry.Value?["ClassPlanId"] is not JsonValue id || !id.TryGetValue<Guid>(out var saved) || saved != expected)
            throw new IOException("日期课表写盘后核验失败。");
        if (timeLayout is { } layoutId)
            VerifySavedPlan(json, expected!.Value, layoutId);
    }

    private static string ResolveProfilePath(string profilePath)
    {
        if (string.IsNullOrWhiteSpace(profilePath))
            throw new InvalidOperationException("ClassIsland 当前档案路径不可用。");
        return Path.IsPathFullyQualified(profilePath) ? profilePath
            : Path.Combine(CommonDirectories.AppRootFolderPath, "Profiles", profilePath);
    }

    private static void VerifySavedPlan(JsonObject json, Guid planId, Guid layoutId)
    {
        if (json["ClassPlans"]?[planId.ToString()]?["TimeLayoutId"] is not JsonValue savedLayout
            || !savedLayout.TryGetValue<Guid>(out var actualLayout) || actualLayout != layoutId
            || json["TimeLayouts"]?[layoutId.ToString()]?["Layouts"] is not JsonArray savedLayoutItems
            || json["ClassPlans"]?[planId.ToString()]?["Classes"] is not JsonArray savedClasses)
            throw new IOException("录入课表、课程和时间表没有完整写入档案。");
        var savedPeriods = savedLayoutItems.OfType<JsonObject>()
            .Where(item => (item["TimeType"]?.GetValue<int>() ?? 0) == 0).ToArray();
        if (savedPeriods.Length == 0 || savedClasses.Count != savedPeriods.Length)
            throw new IOException("档案中的课程数与时间表节次不一致。");
        for (var index = 0; index < savedPeriods.Length; index++)
        {
            if (savedClasses[index]?["SubjectId"] is not JsonValue subject
                || !subject.TryGetValue<Guid>(out var subjectId) || subjectId == Guid.Empty
                || savedClasses[index]?["IsEnabled"]?.GetValue<bool>() != true
                || savedPeriods[index]["StartTime"] == null || savedPeriods[index]["EndTime"] == null)
                throw new IOException("档案中的课程节次或时间布局不完整。");
        }
    }

    private sealed record ScheduleBaseline(OrderedSchedule? Ordered, Guid? EffectiveId, string? Name,
        string Timeline, bool OverlaysEnabled);
}
