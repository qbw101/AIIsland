using System.Globalization;

namespace ClassIsland.AISmartClass.Services.Assistant;

public enum AssistantPhase
{
    Idle, PreparingRecording, Recording, PreparingSpeech, Transcribing, CleaningTranscript, Processing,
    AwaitingConfirmation, Completed, Cancelling, Cancelled, Failed
}

/// <summary>需要用户确认的敏感操作（文件写入等）。生成会暂停，直到允许或拒绝。</summary>
public sealed record AssistantApproval(string Kind, string Title, string Detail, string Path = "")
{
    public bool IsFileEdit => Kind == "file";
    public bool IsCommand => Kind is "command" or "danger";
    public bool HasPath => !string.IsNullOrWhiteSpace(Path);
    public string PreviewTitle => Kind == "extension" ? "查看导入配置" : IsCommand ? "查看完整命令" : "查看完整变更";
    public string PreviewContentLabel => Kind == "extension" ? "导入配置" : IsCommand ? "执行内容" : "写入内容";
    public string? BeforeText { get; init; }
    public string? AfterText { get; init; }
    public bool HasBeforeText => BeforeText != null;
    public bool HasPreview => AfterText != null;
    public bool CanSaveAs { get; init; }
    public string AcceptLabel => Batch == null ? "允许" : "审核文件";
    public string AcceptHint => Batch == null ? AssistantHotkeyService.Label(AssistantShortcut.Confirm) : "逐项勾选要保存的文件";
    internal WorkspaceBatchReview? Batch { get; init; }
    internal string? SaveAsPath { get; set; }
}

/// <summary>Immutable state shared by all assistant views. Revision protects against queued old UI events.</summary>
public sealed record AssistantState
{
    internal const string ReadyMessage = "助手已就绪，可输入问题或语音提问";
    public IReadOnlyList<Agent.AssistantAttachment> Attachments { get; init; } = [];
    /// <summary>已投递、尚未随问题发送的附件。可由快捷键投递窗或主窗口添加。</summary>
    public IReadOnlyList<Agent.AssistantAttachment> StagedAttachments { get; init; } = [];
    public bool HasStagedAttachments => StagedAttachments.Count > 0;
    public long Revision { get; init; }
    public Guid OperationId { get; init; }
    public AssistantPhase Phase { get; init; }
    public string Message { get; init; } = ReadyMessage;
    public string Result { get; init; } = "";
    /// <summary>生成完成时由模型压缩的岛上短摘要（不超过 20 字）。为空时退回正文前 15 字加提示。</summary>
    public string IslandSummary { get; init; } = "";
    public Agent.AssistantRunDetails Details { get; init; } = new();
    public string LastPrompt { get; init; } = "";
    public bool ComponentDismissed { get; init; }
    public bool IsHoldToTalk { get; init; }
    // 中断的一轮也允许重新生成：直接重跑同一个问题，成功后替换掉半截回答。
    public bool CanRegenerate => Phase is AssistantPhase.Completed or AssistantPhase.Failed && LastPrompt.Length > 0;
    public AssistantState ForComponent => Phase == AssistantPhase.Completed && ComponentDismissed
        ? new AssistantState { Revision = Revision, OperationId = OperationId } : this;
    public string Draft { get; init; } = "";
    public string RawTranscript { get; init; } = "";
    public string TranscriptNotice { get; init; } = "";
    public double AudioLevel { get; init; }
    public double RecordingSeconds { get; init; }
    public double? Progress { get; init; }
    public bool IsRecording => Phase == AssistantPhase.Recording;
    public bool IsWaiting => Phase == AssistantPhase.AwaitingConfirmation;
    /// <summary>正在等待用户允许或拒绝一次敏感操作；此时生成保持暂停。</summary>
    public AssistantApproval? Approval { get; init; }
    public bool HasApproval => Approval != null;
    public bool HasInlineApproval => Approval is { Kind: not "extension" };
    public bool IsBusy => Phase is AssistantPhase.PreparingRecording or AssistantPhase.Recording
        or AssistantPhase.PreparingSpeech or AssistantPhase.Transcribing or AssistantPhase.CleaningTranscript or AssistantPhase.Processing or AssistantPhase.Cancelling;
    public bool CanCancel => Phase != AssistantPhase.Cancelling && (IsBusy || IsWaiting);
    public bool CanStart => !IsBusy && !IsWaiting;
    public bool ShowProgress => !HasApproval && Phase is (AssistantPhase.PreparingRecording or AssistantPhase.PreparingSpeech or AssistantPhase.Transcribing or AssistantPhase.CleaningTranscript or AssistantPhase.Processing);
    public bool IsIndeterminate => Progress == null;
    public string Title => HasApproval ? "等待确认" : Phase == AssistantPhase.Idle && HasStagedAttachments ? "文件已上传" : Phase switch
    {
        AssistantPhase.PreparingRecording => "正在打开麦克风",
        AssistantPhase.Recording => "正在录音",
        AssistantPhase.PreparingSpeech => "准备语音识别",
        AssistantPhase.Transcribing => "正在识别语音",
        AssistantPhase.CleaningTranscript => "正在整理文字",
        AssistantPhase.Processing => "正在处理",
        AssistantPhase.AwaitingConfirmation => "等待确认",
        AssistantPhase.Completed => "已完成",
        AssistantPhase.Cancelling => "正在取消",
        AssistantPhase.Cancelled => "已取消",
        AssistantPhase.Failed => "需要处理",
        _ => "岛上助手"
    };
    public string Summary => HasApproval ? Compact(Approval!.Title)
        : IsWaiting ? string.Join(" ", Draft.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        : Phase == AssistantPhase.Completed ? CompletedSummary()
        : Compact(Message);

    /// <summary>岛上短摘要上限；超过就换用正文前 15 字加提示。</summary>
    internal const int IslandSummaryLimit = 20;
    internal const int IslandFallbackPreview = 15;

    private string CompletedSummary()
        => IslandSummary.Length > 0 ? IslandSummary : FallbackSummary(Result);

    /// <summary>模型摘要不可用时的岛上文案：正文前 15 字 + 快捷键提示。</summary>
    internal static string FallbackSummary(string? result)
    {
        var preview = Compact(result, IslandFallbackPreview);
        return preview.Length == 0 ? "" : $"{preview} 按 {AssistantHotkeyService.Label(AssistantShortcut.Open)} 查看全文";
    }

    /// <summary>按字素计算长度，避免把组合字符算成两个。</summary>
    internal static int TextElements(string? text)
        => StringInfo.ParseCombiningCharacters(Normalize(text)).Length;

    /// <summary>把换行和连续空白压成单个空格，便于单行显示与字数判断。</summary>
    internal static string Normalize(string? text)
        => string.Join(" ", (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public string RecordingTime => TimeSpan.FromSeconds(Math.Max(0, RecordingSeconds)).ToString(@"mm\:ss");
    public string ActionText => HasApproval ? "查看并确认"
        : IsWaiting ? "查看并确认" : Phase == AssistantPhase.Completed ? "查看结果" : "打开助手";
    public string ShortcutHint
    {
        get
        {
            var open = AssistantHotkeyService.Label(AssistantShortcut.Open);
            var talk = AssistantHotkeyService.Label(AssistantShortcut.Talk);
            var cancel = AssistantHotkeyService.Label(AssistantShortcut.Cancel);
            var confirm = AssistantHotkeyService.Label(AssistantShortcut.Confirm);
            var reject = AssistantHotkeyService.Label(AssistantShortcut.Reject);
            var drop = AssistantHotkeyService.Label(AssistantShortcut.FileDrop);
            if (Approval?.Batch != null) return $"{confirm} 打开审核 · {reject} 拒绝";
            if (HasApproval) return $"{confirm} 允许 · {reject} 拒绝 · {open} 查看";
            return Phase switch
            {
                AssistantPhase.AwaitingConfirmation => $"{confirm} 确认 · {reject} 拒绝 · {open} 修改",
                AssistantPhase.Completed => $"{open} 全文 · {talk} 说话 · {AssistantHotkeyService.Label(AssistantShortcut.Regenerate)} 重生成 · {drop} 上传文件",
                AssistantPhase.Recording when IsHoldToTalk => $"松开 {talk} 结束 · {cancel} 取消",
                AssistantPhase.Recording => $"{open} 结束录音 · {cancel} 取消",
                AssistantPhase.PreparingRecording when IsHoldToTalk => $"按住 {talk} 说话 · {cancel} 取消",
                _ when CanCancel => $"{open} 查看 · {cancel} 取消",
                _ when HasStagedAttachments => $"{talk} 说话下发 · {open} 查看 · {cancel} 取消",
                _ => $"{open} 打开 · 按住 {talk} 说话 · {drop} 上传文件"
            };
        }
    }

    public static string Compact(string? text, int maxElements = 48)
    {
        var normalized = Normalize(text);
        var positions = StringInfo.ParseCombiningCharacters(normalized);
        var limit = Math.Max(1, maxElements);
        return positions.Length <= limit ? normalized : normalized[..positions[limit]] + "…";
    }
}

public readonly record struct RecordingMeter(double Seconds, double Level);
public sealed record RecordedAudio(byte[] Wave, double Seconds);

public interface IAssistantRecorder
{
    Task<RecordedAudio> RecordAsync(Action<RecordingMeter> onMeter, Task stop, CancellationToken ct);
}

public interface IAssistantTranscriber
{
    void ValidateConfiguration();
    Task PrepareAsync(Action<SpeechPreparation> progress, CancellationToken ct)
    {
        ValidateConfiguration();
        return Task.CompletedTask;
    }
    Task<string> TranscribeAsync(RecordedAudio audio, CancellationToken ct);
}

public readonly record struct SpeechPreparation(string Message, double? Progress = null);

public delegate Task<string> AssistantResponder(string prompt, Action<AIChatStreamUpdate> onUpdate, CancellationToken ct);
