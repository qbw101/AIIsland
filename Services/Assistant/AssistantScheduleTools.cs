using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using ClassIsland.Shared.Models.Profile;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed class AssistantScheduleTools(
    Func<DateTime> now,
    Func<DateTime, BusinessDayPlan> resolve,
    Func<Guid, string> subjectName,
    Func<DateTime, int[]>? cycle = null)
{
    internal const string GetDay = "schedule_get_day";
    internal const string GetCurrent = "schedule_get_current";
    internal const string GetNext = "schedule_get_next";
    private const int LookAheadDays = 7;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal static IReadOnlyList<AssistantToolDefinition> Definitions { get; } =
    [
        new(GetDay, "查询 ClassIsland 指定日期实际生效的课表（含临时安排），返回节次、科目和起止时间，并给出单双周位置（week_type）。今天、明天等相对日期以当前业务时间换算。", JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = new { date = new { type = "string", description = "业务日期，YYYY-MM-DD" } },
            required = new[] { "date" }, additionalProperties = false
        })),
        new(GetCurrent, "查询 ClassIsland 当前业务时间、上课或课间状态。只有正在上课时才返回当前课程。", EmptySchema()),
        new(GetNext, "查询 ClassIsland 下一节尚未开始的课，先查今天，再查未来最多 7 天，返回实际日期和时间。", EmptySchema())
    ];

    internal string Execute(AssistantToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var businessNow = now();
        var today = DateOnly.FromDateTime(businessNow);
        DateOnly requested = today;
        try
        {
            using var args = JsonDocument.Parse(call.Arguments);
            if (args.RootElement.ValueKind != JsonValueKind.Object)
                return Serialize(new("invalid_arguments", today, "参数应为 JSON 对象。"));
            if (call.Name == GetDay &&
                (!args.RootElement.TryGetProperty("date", out var date) || date.ValueKind != JsonValueKind.String
                    || !DateOnly.TryParseExact(date.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out requested)))
                return Serialize(new("invalid_arguments", today, "请提供 YYYY-MM-DD 格式的有效日期。"));
        }
        catch (JsonException)
        {
            return Serialize(new("invalid_arguments", today, "课表查询参数无法解析。"));
        }

        var day = ReadDay(requested, ct);
        var result = call.Name switch
        {
            GetDay => day.Result,
            GetCurrent => Current(day, businessNow),
            GetNext => Next(day, businessNow, ct),
            _ => throw new InvalidOperationException("未知课表工具。")
        };
        var positions = CyclePositions(businessNow);
        return Serialize(result with
        {
            BusinessTime = businessNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            CyclePositions = positions,
            WeekType = positions.Length == 0 ? null : positions[0] switch
            {
                1 => "单周",
                2 => "双周",
                _ => null
            }
        });
    }

    /// <summary>单双周位置：第一个元素对应两周循环，1 为单周、2 为双周；宿主未就绪时返回空。</summary>
    private int[] CyclePositions(DateTime date)
    {
        if (cycle == null) return [];
        try { return cycle(date); }
        catch (Exception) { return []; }
    }

    private (ClassPlan? Plan, ScheduleResult Result) ReadDay(DateOnly date, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var resolution = resolve(date.ToDateTime(TimeOnly.MinValue));
        if (!resolution.HostAuthoritative)
            return (null, new("unavailable", date, "ClassIsland 课表服务尚未就绪或读取失败，请稍后再试。"));
        var plan = resolution.Plan;
        if (plan == null || !LessonTimeline.HasEnabledClasses(plan))
            return (null, new("no_courses", date, "该日期没有启用课程。"));

        var courses = plan.Classes.Where(item => item.IsEnabled)
            .Select(item => ToCourse(item, LessonTimeline.ResolveLayoutItem(plan, item)))
            .OrderBy(course => course.StartTime == null).ThenBy(course => course.StartTime)
            .ThenBy(course => course.Period).ToArray();
        var missingTime = courses.Any(course => course.StartTime == null);
        return (plan, missingTime
            ? new("layout_incomplete", date, "部分或全部课程的时间布局不可用。可报告已知课程与时间，不能推断缺失时间。", Courses: courses)
            : new("ok", date, "已读取该日期实际生效的课表。", Courses: courses));
    }

    private ScheduleResult Current((ClassPlan? Plan, ScheduleResult Result) day, DateTime businessNow)
    {
        if (day.Result.Status != "ok") return day.Result with { Courses = null };
        var state = LessonClock.Evaluate(day.Plan, businessNow);
        if (state is { Phase: LessonPhase.OnClass, CurrentClass: { } current })
            return new("on_class", day.Result.Date, "当前正在上课。", Course: ToCourse(current, state.Layout));
        var message = state.Phase switch
        {
            LessonPhase.Breaking => "当前为课间。",
            LessonPhase.BeforeFirstClass => "今天第一节课尚未开始。",
            _ => "今天的课程已经结束。"
        };
        return new(JsonNamingPolicy.SnakeCaseLower.ConvertName(state.Phase.ToString()), day.Result.Date, message);
    }

    private ScheduleResult Next((ClassPlan? Plan, ScheduleResult Result) first, DateTime businessNow, CancellationToken ct)
    {
        var today = first.Result.Date;
        var lastDate = today;
        for (var offset = 0; offset <= LookAheadDays && offset <= DateOnly.MaxValue.DayNumber - today.DayNumber; offset++)
        {
            lastDate = today.AddDays(offset);
            var day = offset == 0 ? first : ReadDay(lastDate, ct);
            if (day.Result.Status == "no_courses") continue;
            if (day.Result.Status != "ok") return day.Result with { Courses = null };
            var next = LessonTimeline.Build(day.Plan).FirstOrDefault(item => offset > 0
                || item.Layout.StartTime > businessNow.TimeOfDay);
            if (next != null) return new("ok", lastDate, "已找到下一节课。", Course: ToCourse(next.Class, next.Layout));
        }
        return new("no_next_course", today, "在本次查询范围内没有找到下一节课。", SearchedThrough: lastDate);
    }

    private Course ToCourse(ClassInfo item, TimeLayoutItem? layout)
    {
        var subject = ScheduleQueryHelper.NormalizeSubjectName(subjectName(item.SubjectId), "未知科目");
        var validTime = layout != null && layout.StartTime >= TimeSpan.Zero && layout.EndTime <= TimeSpan.FromDays(1)
            && layout.EndTime > layout.StartTime;
        return new(item.Index >= 0 ? item.Index + 1 : null, subject,
            validTime ? FormatTime(layout!.StartTime) : null, validTime ? FormatTime(layout!.EndTime) : null);
    }

    private static string FormatTime(TimeSpan time)
        => time == TimeSpan.FromDays(1) ? "24:00:00" : time.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

    private static JsonElement EmptySchema() => JsonSerializer.SerializeToElement(new
    {
        type = "object", properties = new Dictionary<string, object>(), additionalProperties = false
    });

    private static string Serialize(ScheduleResult result) => JsonSerializer.Serialize(result, JsonOptions);

    private sealed record Course(int? Period, string Subject, string? StartTime, string? EndTime);
    private sealed record ScheduleResult(string Status, DateOnly Date, string Message, string? BusinessTime = null,
        Course? Course = null, Course[]? Courses = null, DateOnly? SearchedThrough = null,
        int[]? CyclePositions = null, string? WeekType = null);

    internal static string DescribeResult(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<ScheduleResult>(json, JsonOptions) is not { } result) return json;
            var lines = new List<string>
            {
                $"{result.Date:yyyy-MM-dd}{(result.WeekType is { } week ? " · " + week : "")} · {result.Message}"
            };
            if (result.SearchedThrough is { } end) lines.Add($"已查至 {end:yyyy-MM-dd}");
            foreach (var course in result.Courses ?? (result.Course is { } single ? [single] : []))
            {
                var period = course.Period is { } number ? $"第 {number} 节 " : "";
                var time = course.StartTime is { } start && course.EndTime is { } finish
                    ? $"{ShortTime(start)}–{ShortTime(finish)}" : "时间未就绪";
                lines.Add($"{period}{course.Subject} · {time}");
            }
            return string.Join('\n', lines);
        }
        catch (JsonException) { return json; }
    }

    private static string ShortTime(string time) => time.EndsWith(":00", StringComparison.Ordinal) ? time[..^3] : time;
}
