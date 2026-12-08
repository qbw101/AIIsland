using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

/// <summary>教学最后一步的示例回答：优先真实调用当前模型，失败或超时回退到本地课表答案。</summary>
public sealed partial class AgentWelcomeWizard
{
    private CancellationTokenSource? _answerCancellation;
    private Task<string?>? _answerTask;
    private bool _replyPending;

    private void StartDemoAnswer()
    {
        CancelDemoAnswer();
        if (ModelNeedsSetup() || Plugin.GetAIService() is not { } ai || _tutorial is not { } session) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        cancellation.CancelAfter(TimeSpan.FromSeconds(18));
        _answerCancellation = cancellation;
        _answerTask = LoadDemoAnswerAsync(ai, cancellation.Token);
    }

    private void CancelDemoAnswer()
    {
        _answerCancellation?.Cancel();
        _answerCancellation = null;
        _answerTask = null;
        _replyPending = false;
    }

    /// <summary>回答到达后切换到「已完成」；等待期间岛上显示「正在生成回答…」。</summary>
    private void UpdateDemoAnswer(long now)
    {
        if (!_replyPending) return;
        if (_answerTask is not { } task)
        {
            // 没有可用模型时直接回退，避免停在「正在生成回答…」。
            ShowReply(LocalScheduleAnswer());
            return;
        }

        if (!task.IsCompleted)
        {
            if (now - _stageStartedAt < 20000) return;
            ShowReply(LocalScheduleAnswer());
            return;
        }

        ShowReply(TryTakeAnswer(out var answer) ? answer : LocalScheduleAnswer());
    }

    private void ShowReply(string answer)
    {
        _replyPending = false;
        _answerTask = null;
        SetTip("收到回复", "你已经完成语音提问教学。以后可以用同样的方式向岛上助手提问。");
        TutorialStepIllustration.IsVisible = false;
        TutorialReplyIllustration.IsVisible = true;
        TipActionRow.IsVisible = false;
        TipFooter.IsVisible = true;
        ShowIsland(new AssistantState
        {
            Phase = AssistantPhase.Completed,
            Message = "回答已完成，可打开助手查看完整结果。",
            Result = answer,
            IslandSummary = answer
        });
    }

    private bool TryTakeAnswer(out string answer)
    {
        answer = "";
        if (_answerTask is not { IsCompletedSuccessfully: true } task) return false;
        _answerTask = null;
        if (string.IsNullOrWhiteSpace(task.Result)) return false;
        answer = task.Result!;
        return true;
    }

    private static async Task<string?> LoadDemoAnswerAsync(AIChatService ai, CancellationToken token)
    {
        try
        {
            var reply = await ai.ChatAsync(BuildDemoSystemPrompt(), DemoPrompt, 0.4, token, throwOnError: true)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(reply) ? null : AssistantState.Compact(reply, 60);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            Logger.Info($"欢迎教学示例回答生成失败: {ex.GetType().Name}");
            return null;
        }
    }

    private static string LocalScheduleAnswer()
    {
        var subjects = TodaySubjects();
        return subjects.Count == 0 ? "今天没有课，好好休息。" : $"今天有{string.Join("、", subjects)}。";
    }

    private static List<string> TodaySubjects()
    {
        if (Plugin.ProfileService is not { } profile) return [];
        return ScheduleQueryHelper.GetFullSchedule(profile)
            .Select(entry => entry.Split(' ')[0])
            .Where(name => name.Length > 0)
            .Distinct()
            .ToList();
    }

    private static string BuildDemoSystemPrompt()
    {
        var subjects = TodaySubjects();
        var list = subjects.Count > 0 ? string.Join("、", subjects) : "没有安排课程";
        return $"你是 ClassIsland 的「岛上助手」。用户今天的课表是：{list}。" +
               "请用一句不超过 40 字的中文直接回答，不要反问，不要解释。";
    }
}
