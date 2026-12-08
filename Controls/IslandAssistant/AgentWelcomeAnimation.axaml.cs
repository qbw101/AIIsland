using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Services;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

public sealed partial class AgentWelcomeAnimation : UserControl
{
    private const double ScheduleStart = 1.55;
    private const double ScreenshotStart = 3.65;
    private const double SearchStart = 5.85;
    private const double CloudStart = 7.8;
    private const double GatherStart = 9.7;
    private const double TitleStart = 11.02;
    private const double Duration = 12.5;
    private static readonly Point LogoCenter = new(329, 147);

    private readonly Stopwatch _elapsed = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly TranslateTransform _assistantOffset = new();
    private readonly TranslateTransform _scheduleOffset = new();
    private readonly ScaleTransform _screenshotScale = new();
    private readonly ScaleTransform _closingLogoScale = new();
    private readonly TranslateTransform _closingTitleOffset = new();
    private readonly FeatureWord[] _featureWords;
    private int _scene = -1;
    private bool _played;
    private string _scheduleSummary = "课表暂未就绪";

    private sealed record FeatureWord(Point Center, Border Chip, ScaleTransform Scale, TranslateTransform Offset);

    public AgentWelcomeAnimation()
    {
        InitializeComponent();
        AssistantCard.RenderTransform = _assistantOffset;
        TodayCard.RenderTransform = _scheduleOffset;
        ScreenshotTile.RenderTransform = _screenshotScale;
        ClosingLogo.RenderTransform = _closingLogoScale;
        ClosingTitle.RenderTransform = _closingTitleOffset;
        _featureWords = BuildFeatureCloud();
        _timer.Tick += (_, _) =>
        {
            var position = AssistantAppearance.Animate ? _elapsed.Elapsed.TotalSeconds : Duration;
            if (IsEffectivelyVisible) RenderFrame(position);
            if (position >= Duration || !IsEffectivelyVisible) Stop();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LoadToday();
        var animate = !_played && IsEffectivelyVisible && AssistantAppearance.Animate;
        _played = true;
        RenderFrame(animate ? 0 : Duration);
        if (!animate) return;
        _elapsed.Restart();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void Stop()
    {
        _timer.Stop();
        _elapsed.Stop();
    }

    private void LoadToday()
    {
        var date = BusinessTime.Today;
        var profile = Plugin.ProfileService;
        var resolution = profile == null
            ? new BusinessDayPlan(null, false)
            : ScheduleQueryHelper.ResolvePlanForDate(profile, date.ToDateTime(TimeOnly.MinValue));
        DisplayDay(date, resolution, subjectId => ScheduleQueryHelper.GetSubjectName(profile, subjectId));
    }

    private void DisplayDay(DateOnly date, BusinessDayPlan resolution, Func<Guid, string> subjectName)
    {
        if (!resolution.HostAuthoritative)
        {
            ApplySchedule(date, [], "课表暂未就绪");
            return;
        }

        var courses = new List<(string Subject, string Time)>();
        if (resolution.Plan is { } plan)
        {
            var scheduled = plan.Classes.Where(item => item.IsEnabled)
                .Select(item => (item.SubjectId, Layout: LessonTimeline.ResolveLayoutItem(plan, item)))
                .OrderBy(item => item.Layout?.StartTime ?? TimeSpan.MaxValue)
                .Take(2);
            foreach (var (subjectId, layout) in scheduled)
            {
                var name = ScheduleQueryHelper.NormalizeSubjectName(subjectName(subjectId), "未命名课程");
                var time = layout == null ? "时间未就绪" : $"{FormatTime(layout.StartTime)}–{FormatTime(layout.EndTime)}";
                courses.Add((name, time));
            }
        }
        ApplySchedule(date, courses, courses.Count == 0 ? "今天没有课程" : null);
    }

    private static string FormatTime(TimeSpan value)
        => value == TimeSpan.FromDays(1) ? "24:00" : value.ToString(@"hh\:mm");

    private void ApplySchedule(DateOnly date, IReadOnlyList<(string Subject, string Time)> courses, string? message)
    {
        ScheduleDate.Text = date.ToString("M月d日");
        SetCourse(FirstCourse, FirstSubject, FirstTime, 0);
        SetCourse(SecondCourse, SecondSubject, SecondTime, 1);
        ScheduleMessage.IsVisible = message != null;
        ScheduleMessage.Text = message;
        _scheduleSummary = message ?? "已读取当天课表";

        void SetCourse(Border row, TextBlock subject, TextBlock time, int index)
        {
            row.IsVisible = index < courses.Count;
            if (!row.IsVisible) return;
            (subject.Text, time.Text) = courses[index];
        }
    }

    private void RenderFrame(double seconds)
    {
        DemoScenes.IsVisible = seconds < CloudStart + .48;
        DemoScenes.Opacity = 1 - Entrance(seconds, CloudStart, .48);
        if (DemoScenes.IsVisible) RenderDemo(seconds);

        FinishScene.IsVisible = seconds >= CloudStart;
        if (FinishScene.IsVisible) RenderFinish(seconds);
    }

    private void RenderDemo(double seconds)
    {
        var scene = seconds < ScheduleStart ? 0 : seconds < ScreenshotStart ? 1 : seconds < SearchStart ? 2 : 3;
        var hasTranscript = seconds >= .85;
        if (_scene != scene)
        {
            _scene = scene;
            VoiceScene.IsVisible = scene == 0;
            ScheduleScene.IsVisible = scene == 1;
            ScreenshotScene.IsVisible = scene == 2;
            SearchScene.IsVisible = scene == 3;
            TodayCard.IsVisible = scene >= 1;
            var icon = scene switch
            {
                1 => "WelcomeCalendar",
                2 => "FluentScreenshot",
                3 => "FluentGlobe",
                _ => "FluentMicrophone"
            };
            if (this.TryFindResource(icon, ActualThemeVariant, out var drawing) && drawing is Geometry geometry)
                IslandIcon.Data = geometry;
        }

        var islandStatus = scene switch
        {
            0 => hasTranscript ? "检查识别文字" : "正在听你说话",
            1 => "查询今日课表",
            2 => "截图读图",
            _ => "联网查资料"
        };
        if (IslandStatus.Text != islandStatus) IslandStatus.Text = islandStatus;
        Waveform.IsVisible = scene == 0 && !hasTranscript;

        switch (scene)
        {
            case 0:
                for (var i = 0; i < Waveform.Children.Count && !hasTranscript; i++)
                    Waveform.Children[i].Height = 5 + 14 * Math.Abs(Math.Sin(seconds * 14 + i * .75));
                var transcript = Entrance(seconds, .85, .30);
                Transcript.Opacity = VoiceSend.Opacity = transcript;
                break;
            case 1:
                ScheduleStatus.Text = seconds < 2 ? "正在查询 ClassIsland 课表…" : _scheduleSummary;
                var schedule = Entrance(seconds, 1.95, .38);
                TodayCard.Opacity = schedule;
                _scheduleOffset.X = 14 * (1 - schedule);
                FirstCourse.Opacity = Entrance(seconds, 2.10, .26);
                SecondCourse.Opacity = Entrance(seconds, 2.28, .26);
                break;
            case 2:
                _screenshotScale.ScaleX = _screenshotScale.ScaleY = 1.16 - .16 * Entrance(seconds, ScreenshotStart, .48);
                RecognizedText.Opacity = Entrance(seconds, ScreenshotStart + .38, .40);
                break;
            case 3:
                SourceCard.Opacity = Entrance(seconds, SearchStart + .32, .38);
                break;
        }

        if (scene >= 2)
        {
            TodayCard.Opacity = FirstCourse.Opacity = SecondCourse.Opacity = 1;
            _scheduleOffset.X = 0;
        }

        var startsAt = scene switch { 1 => ScheduleStart, 2 => ScreenshotStart, 3 => SearchStart, _ => 0 };
        var entrance = Entrance(seconds, startsAt, .32);
        if (scene == 0)
        {
            AssistantCard.Opacity = entrance;
            _assistantOffset.Y = -12 * (1 - entrance);
        }
        else
        {
            AssistantCard.Opacity = 1;
            _assistantOffset.Y = 0;
            if (scene == 1) ScheduleScene.Opacity = entrance;
            if (scene == 2) ScreenshotScene.Opacity = entrance;
            if (scene == 3) SearchScene.Opacity = entrance;
        }
    }

    private FeatureWord[] BuildFeatureCloud()
    {
        (string Text, int X, int Y, int Width, int FontSize)[] labels =
        [
            ("文字整理", 132, 49, 104, 14), ("多轮对话", 260, 49, 126, 17),
            ("语音输入", 398, 49, 126, 17), ("上下文管理", 528, 49, 108, 14),
            ("文件投递", 100, 98, 106, 15), ("联网搜索", 223, 98, 122, 17),
            ("截图读图", 435, 98, 122, 17), ("附件阅读", 558, 98, 106, 15),
            ("网页读取", 91, 151, 100, 14), ("今日课表", 211, 151, 120, 18),
            ("课表编辑", 447, 151, 120, 18), ("本机命令", 567, 151, 100, 14),
            ("值日查询", 95, 205, 102, 14), ("自定义提醒", 214, 205, 116, 16),
            ("思考过程", 329, 225, 96, 14),
            ("工作区文件", 444, 205, 116, 16), ("考试模式", 563, 205, 102, 14),
            ("插件联动", 132, 265, 104, 14), ("Skills 与 MCP", 254, 265, 128, 16),
            ("宿主设置", 403, 265, 112, 14), ("自动化规则", 530, 265, 120, 15)
        ];
        const int height = 34;
        return labels.Select(label =>
        {
            var scale = new ScaleTransform();
            var offset = new TranslateTransform();
            var chip = new Border
            {
                Width = label.Width, Height = height, Classes = { "feature-word" },
                RenderTransform = new TransformGroup { Children = { scale, offset } },
                Child = new TextBlock
                {
                    Text = label.Text, FontSize = label.FontSize,
                    FontWeight = label.FontSize >= 16 ? FontWeight.SemiBold : FontWeight.Medium,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                }
            };
            chip.Classes.Set("primary-word", label.FontSize >= 16);
            Canvas.SetLeft(chip, label.X - label.Width / 2d);
            Canvas.SetTop(chip, label.Y - height / 2d);
            FeatureCloud.Children.Add(chip);
            return new FeatureWord(new Point(label.X, label.Y), chip, scale, offset);
        }).ToArray();
    }

    private void RenderFinish(double seconds)
    {
        FinishScene.Opacity = Entrance(seconds, CloudStart, .45);
        FeatureCloud.IsVisible = seconds < TitleStart;
        if (FeatureCloud.IsVisible)
        {
            for (var i = 0; i < _featureWords.Length; i++)
            {
                var word = _featureWords[i];
                var appear = Entrance(seconds, CloudStart + i * .023, .36);
                var start = GatherStart + i * .013;
                var phase = Math.Clamp((seconds - start) / .92, 0, 1);
                var converge = phase * phase * (3 - 2 * phase);
                word.Offset.X = (LogoCenter.X - word.Center.X) * converge;
                word.Offset.Y = (LogoCenter.Y - word.Center.Y) * converge;
                word.Scale.ScaleX = word.Scale.ScaleY = (.86 + .14 * appear) * (1 - .94 * converge);
                word.Chip.Opacity = appear * (1 - Entrance(seconds, start + .68, .24));
            }
        }

        var pulse = Math.Clamp((seconds - (GatherStart + .64)) / .56, 0, 1);
        _closingLogoScale.ScaleX = _closingLogoScale.ScaleY = 1 + .085 * Math.Sin(Math.PI * pulse);
        var title = Entrance(seconds, TitleStart, .50);
        ClosingTitle.IsVisible = title > 0;
        ClosingTitle.Opacity = title;
        _closingTitleOffset.Y = 10 * (1 - title);
    }

    private static double Entrance(double seconds, double start, double duration)
    {
        var remaining = 1 - Math.Clamp((seconds - start) / duration, 0, 1);
        return 1 - remaining * remaining * remaining;
    }
}
