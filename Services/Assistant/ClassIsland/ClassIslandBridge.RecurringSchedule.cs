using System.Text.Json;
using ClassIsland.Shared.Models.Profile;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class ClassIslandBridge
{
    public RecurringScheduleSnapshot ReadRecurringSchedule(IReadOnlyList<RecurringScheduleDay> days, bool replaceExisting) => OnUi(() =>
    {
        ClassIslandHostSettings.EnsureEditable();
        var service = Plugin.ProfileService ?? throw new InvalidOperationException("ClassIsland 档案尚未就绪。");
        return PreviewRecurringSchedule(service.Profile, ResolveProfilePath(service.CurrentProfilePath), days, replaceExisting);
    });

    internal static RecurringScheduleSnapshot PreviewRecurringSchedule(Profile profile, string path,
        IReadOnlyList<RecurringScheduleDay> days, bool replaceExisting)
    {
        var groupId = profile.SelectedClassPlanGroupId;
        var groupName = profile.ClassPlanGroups.TryGetValue(groupId, out var group) ? group.Name : "默认分组";
        var plans = profile.ClassPlans.Where(item => item.Value.IsEnabled && !item.Value.IsOverlay
            && item.Value.AssociatedGroup == groupId).ToArray();
        var conflicts = plans.Where(item => days.Any(day => (int)day.Weekday == item.Value.TimeRule.WeekDay
            && CyclesOverlap(day.Cycle, item.Value.TimeRule))).ToArray();
        if (conflicts.Length > 0 && !replaceExisting)
            throw new InvalidOperationException("当前分组有周次重叠的课表：" + string.Join("、", conflicts.Select(item => item.Value.Name))
                + "。确定要替换时，请明确说明。");
        foreach (var (_, plan) in conflicts)
        {
            var replacement = days.Where(day => (int)day.Weekday == plan.TimeRule.WeekDay).Select(day => day.Cycle).ToHashSet();
            var coversAll = replacement.Contains(0) || replacement.Contains(1) && replacement.Contains(2);
            if (!coversAll && !(plan.TimeRule.WeekCountDivTotal == 2 && plan.TimeRule.WeekCountDiv != 0
                    && replacement.Contains(plan.TimeRule.WeekCountDiv)))
                throw new InvalidOperationException($"只替换部分周次会停用「{plan.Name}」在其他周次的安排。请一并提供其余周次的课表。");
        }
        var replaced = conflicts.Select(item => item.Key).ToArray();
        if (plans.Any(item => !replaced.Contains(item.Key) && days.Any(day => SameName(item.Value.Name, day.Name))))
            throw new InvalidOperationException("当前分组已有同名的启用课表，请为新课表换一个名称。");
        var before = conflicts.Length == 0 ? null
            : "确认后停用以下课表，原课表保留在档案中。\n" + string.Join('\n', conflicts.Select(item => "• " + item.Value.Name));
        var version = JsonSerializer.Serialize(conflicts.Select(item => new
        {
            item.Key, item.Value.Name, item.Value.TimeLayoutId, item.Value.TimeRule.WeekDay,
            item.Value.TimeRule.WeekCountDiv, item.Value.TimeRule.WeekCountDivTotal,
            courses = LessonTimeline.Build(item.Value).Select(lesson => new
            {
                lesson.Class.SubjectId, lesson.Layout.StartTime, lesson.Layout.EndTime
            }).ToArray()
        }));
        return new(profile, path, groupId, groupName, replaced, before, version);
    }

    private static bool CyclesOverlap(int cycle, TimeRule existing) =>
        cycle == 0 || existing.WeekCountDiv == 0 || existing.WeekCountDivTotal != 2 || existing.WeekCountDiv == cycle;

    public void SaveRecurringSchedule(RecurringScheduleSnapshot expected, IReadOnlyList<RecurringScheduleDay> days,
        IReadOnlyList<string> newSubjects) => OnUi(() =>
    {
        ClassIslandHostSettings.EnsureEditable();
        var service = Plugin.ProfileService ?? throw new InvalidOperationException("ClassIsland 档案尚未就绪。");
        var lessonsService = Plugin.LessonsService ?? throw new InvalidOperationException("ClassIsland 课表服务尚未就绪。");
        var today = BusinessTime.Now.Date;
        if (days.Any(day => day.Cycle != 0) && lessonsService.GetCyclePositionsByDate(today).Count <= 2)
            throw new InvalidOperationException("当前 ClassIsland 未提供双周轮换，无法保存单双周课表。");
        var profile = service.Profile;
        var current = PreviewRecurringSchedule(profile, ResolveProfilePath(service.CurrentProfilePath), days, expected.Replaced.Count > 0);
        if (!ReferenceEquals(expected.Profile, current.Profile) || expected.Path != current.Path
            || expected.GroupId != current.GroupId || expected.GroupName != current.GroupName || expected.Version != current.Version)
            throw new InvalidOperationException("档案、课表分组或冲突课表在确认前发生变化，请重新预览。");

        WriteRecurringSchedule(profile, current, days, newSubjects, service.SaveProfile, (day, id) =>
        {
            // Ask the host to choose an ordinary plan on a matching date without temporary overrides.
            var date = today.AddDays(((int)day.Weekday - (int)today.DayOfWeek + 7) % 7);
            for (var week = 0; week < 8; week++, date = date.AddDays(7))
            {
                if (profile.OrderedSchedules.ContainsKey(date)
                    || profile.TempClassPlanId != null && profile.TempClassPlanSetupTime.Date >= date
                    || profile.IsTempClassPlanGroupEnabled && profile.TempClassPlanGroupExpireTime.Date >= date)
                    continue;
                if (day.Cycle != 0 && lessonsService.GetCyclePositionsByDate(date).ElementAtOrDefault(2) != day.Cycle)
                    continue;
                lessonsService.GetClassPlanByDate(date, out var actual);
                if (actual != id) throw new InvalidOperationException($"ClassIsland 未选中「{day.Name}」，请检查当前课表分组。");
                break;
            }
        });
        return true;
    });

    internal static void WriteRecurringSchedule(Profile profile, RecurringScheduleSnapshot snapshot,
        IReadOnlyList<RecurringScheduleDay> days, IReadOnlyList<string> newSubjects, Action save,
        Action<RecurringScheduleDay, Guid> verifySelection)
    {
        var addedSubjects = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var entries = days.Select(day =>
        {
            var layout = new TimeLayout { Name = day.Name + " · 时间表" };
            var plan = new ClassPlan
            {
                Name = day.Name, IsEnabled = true, AssociatedGroup = snapshot.GroupId, TimeLayoutId = Guid.NewGuid(),
                TimeRule = new TimeRule { WeekDay = (int)day.Weekday, WeekCountDiv = day.Cycle, WeekCountDivTotal = 2 }
            };
            PopulateLessons(profile, plan, layout, day.Lessons, newSubjects, addedSubjects, reuseLayout: false);
            return (Id: Guid.NewGuid(), Day: day, Plan: plan, Layout: layout);
        }).ToArray();
        var saveAttempted = false;
        try
        {
            foreach (var (name, id) in addedSubjects) profile.Subjects.Add(id, new Subject { Name = name });
            foreach (var entry in entries)
            {
                profile.TimeLayouts.Add(entry.Plan.TimeLayoutId, entry.Layout);
                profile.ClassPlans.Add(entry.Id, entry.Plan);
            }
            foreach (var id in snapshot.Replaced) profile.ClassPlans[id].IsEnabled = false;
            foreach (var entry in entries) verifySelection(entry.Day, entry.Id);
            saveAttempted = true;
            save();
            var json = new ClassIslandSettingsFile(snapshot.Path).Read();
            foreach (var entry in entries)
            {
                VerifySavedPlan(json, entry.Id, entry.Plan.TimeLayoutId);
                var persisted = json["ClassPlans"]?[entry.Id.ToString()];
                if (persisted?["Name"]?.GetValue<string>() != entry.Day.Name
                    || persisted["IsEnabled"]?.GetValue<bool>() != true
                    || persisted["IsOverlay"]?.GetValue<bool>() == true
                    || persisted["AssociatedGroup"]?.GetValue<Guid>() != snapshot.GroupId
                    || persisted["TimeRule"]?["WeekDay"]?.GetValue<int>() != (int)entry.Day.Weekday
                    || persisted["TimeRule"]?["WeekCountDiv"]?.GetValue<int>() != entry.Day.Cycle
                    || persisted["TimeRule"]?["WeekCountDivTotal"]?.GetValue<int>() != 2)
                    throw new IOException($"长期课表「{entry.Day.Name}」的分组或周期写入核验失败。");
            }
            if (snapshot.Replaced.Any(id => json["ClassPlans"]?[id.ToString()]?["IsEnabled"]?.GetValue<bool>() != false))
                throw new IOException("被替换的课表停用状态核验失败。");
        }
        catch
        {
            foreach (var entry in entries)
            {
                profile.ClassPlans.Remove(entry.Id);
                profile.TimeLayouts.Remove(entry.Plan.TimeLayoutId);
            }
            foreach (var id in addedSubjects.Values) profile.Subjects.Remove(id);
            foreach (var id in snapshot.Replaced) profile.ClassPlans[id].IsEnabled = true;
            if (saveAttempted) save();
            throw;
        }
    }
}
