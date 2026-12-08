using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class AssistantClassIslandTools
{
    private async Task<string> SaveRecurringScheduleAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(call.Arguments);
        var args = json.RootElement;
        if (!args.TryGetProperty("days", out var rows) || rows.ValueKind != JsonValueKind.Array
            || rows.GetArrayLength() is < 1 or > 14)
            return Error("请提供 1 到 14 张按星期和周次区分的日课表。");

        var knownSubjects = bridge.Subjects().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var createMissing = OptionalBoolean(args, "create_missing_subjects") == true;
        var replace = OptionalBoolean(args, "replace_existing") == true;
        var newSubjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var days = new List<RecurringScheduleDay>();
        var warnings = new List<string>();
        foreach (var row in rows.EnumerateArray())
        {
            var name = OptionalString(row, "name");
            var weekday = OptionalInt(row, "weekday", 0);
            var cycle = OptionalString(row, "cycle") switch { "every" => 0, "odd" => 1, "even" => 2, _ => -1 };
            if (name.Length is 0 or > 100 || !names.Add(name) || weekday is < 1 or > 7 || cycle < 0)
                return Error("请为每张课表提供唯一的名称、星期和明确的周次。星期一为 1，星期日为 7。");
            if (!row.TryGetProperty("lessons", out var lessons) || lessons.ValueKind != JsonValueKind.Array
                || lessons.GetArrayLength() is < 1 or > 64)
                return Error($"「{name}」需要 1 到 64 节课。");
            var (parsed, issues, subjects) = ReadScheduleRows(lessons, knownSubjects, createMissing);
            if (!HasContinuousPeriods(parsed)) issues.Add("节次须从 1 开始且连续。");
            warnings.AddRange(issues.Select(issue => $"{name} · {issue}"));
            newSubjects.UnionWith(subjects);
            days.Add(new(name, (DayOfWeek)(weekday % 7), cycle, parsed));
        }

        if (days.GroupBy(day => day.Weekday).Any(bucket =>
            bucket.Count() > 1 && (bucket.Any(day => day.Cycle == 0) || bucket.Select(day => day.Cycle).Distinct().Count() != bucket.Count())))
            return Error("同一个星期的课表周次重叠。可以分别提交单周和双周，或合并为一份每周课表。");
        if (warnings.Count > 0)
            return Serialize(new { status = "draft", warnings, message = "请先修正节次、科目和时间，再保存长期课表。" });

        var snapshot = bridge.ReadRecurringSchedule(days, replace);
        var preview = $"分组：{snapshot.GroupName}\n\n" + string.Join("\n\n", days.Select(day =>
            $"{day.Name} · {day.Timing}\n{DescribeLessons(day.Lessons)}"));
        if (newSubjects.Count > 0) preview += "\n\n新增科目：" + string.Join('、', newSubjects);
        const string title = "保存长期课表";
        var card = new AssistantApproval("schedule", title,
            $"保存 {days.Count} 张长期课表到「{snapshot.GroupName}」。现有单日调课仍优先。", snapshot.Path)
        {
            BeforeText = snapshot.Before, AfterText = preview
        };
        if (approve == null) return Error("当前没有可用的确认界面。");
        if (!await approve(card, ct).ConfigureAwait(false)) return Rejected("已取消长期课表写入。");
        ct.ThrowIfCancellationRequested();
        bridge.SaveRecurringSchedule(snapshot, days, newSubjects.ToArray());
        var message = $"已在「{snapshot.GroupName}」保存并核验 {days.Count} 张长期课表。";
        return Serialize(new { status = "ok", message, names = days.Select(day => day.Name).ToArray(),
            change = new AssistantClassIslandChange(title, message, snapshot.Before, preview, snapshot.Path) });
    }
}
