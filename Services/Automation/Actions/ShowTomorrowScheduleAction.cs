using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;

namespace ClassIsland.AISmartClass.Services.Automation.Actions;

[ActionInfo(ActionId, "静默显示明日课表", "\U000F00ED", addDefaultToMenu: true, defaultGroupToMenu: "AIIsland")]
public sealed class ShowTomorrowScheduleAction : ActionBase
{
    internal const string ActionId = "aiisland.show-tomorrow-schedule";

    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        var ct = InterruptCancellationToken;
        var body = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var today = BusinessTime.Today;
            if (today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return null;
            var profile = Plugin.ProfileService ?? throw new InvalidOperationException("ClassIsland 档案尚未就绪。");
            var lessons = Plugin.LessonsService ?? throw new InvalidOperationException("ClassIsland 课表服务尚未就绪。");
            if (profile.Profile == null) throw new InvalidOperationException("ClassIsland 档案尚未就绪。");
            var date = today.AddDays(1);
            var resolved = ScheduleQueryHelper.ResolvePlanForDateCore(new LessonsServiceClassPlanSource(lessons),
                _ => null, date.ToDateTime(TimeOnly.MinValue));
            if (!resolved.HostAuthoritative) throw new InvalidOperationException("未能读取明日课表。");
            var plan = resolved.Plan;
            if (plan == null || !LessonTimeline.HasEnabledClasses(plan)) return $"{date:MM月dd日}没有课程安排。";
            var schedule = LessonTimeline.Build(plan);
            var rows = schedule.Select(item =>
            {
                var name = ScheduleQueryHelper.NormalizeSubjectName(ScheduleQueryHelper.GetSubjectName(profile, item.Class.SubjectId), "未知科目");
                return $"{item.Layout.StartTime:hh\\:mm} {name}";
            }).ToList();
            if (schedule.Count < plan.Classes.Count(item => item.IsEnabled)) rows.Add("部分课程的时间布局尚未就绪。");
            return $"{date:MM月dd日} · " + string.Join("，", rows);
        }, DispatcherPriority.Normal, ct);
        if (body == null) return;
        var notifier = Plugin.SmartClassNotifierInstance ?? throw new InvalidOperationException("AIIsland 通知服务尚未就绪。");
        await notifier.ShowAutomationNotificationAsync("明日课表", body, enableTts: false, ct: ct);
    }
}
