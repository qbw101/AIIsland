using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

public sealed record AssistantStageResult(int Added, IReadOnlyList<string> Errors)
{
    /// <summary>类型不支持而被跳过的文件。它们不是失败，也不会影响同批其他文件。</summary>
    public IReadOnlyList<string> Skipped { get; init; } = [];
}

/// <summary>One user task at a time. A cancelled operation can never replace a newer result.</summary>
public sealed class IslandAssistantService
{
    private readonly object _gate = new();
    private readonly IAssistantRecorder _recorder;
    private readonly IAssistantTranscriber _transcriber;
    private readonly AssistantResponder _respond;
    public AssistantSessionService? Sessions { get; }
    private bool _managingSessions;
    private readonly IAssistantTranscriptCleaner? _cleaner;
    private readonly Func<bool> _cleanupEnabled;
    private readonly AssistantAttachmentService? _attachmentStore;
    private readonly Func<string, string, CancellationToken, Task<string?>>? _islandSummary;

    private static readonly TimeSpan IslandSummaryTimeout = TimeSpan.FromSeconds(8);

    /// <summary>岛上摘要的系统提示：只允许输出一句不超过 20 字的中文。</summary>
    internal const string IslandSummarySystemPrompt =
        "你是课表软件的状态提示生成器。把用户提供的回答压缩成一句不超过 20 个汉字的中文提示，用于组件上的单行显示。"
        + "只输出这句话本身：不要引号、不要解释、不要换行，也不要复述问题。";
    private readonly Dictionary<Guid, string> _stagedPaths = new();
    private bool _staging;
    private AssistantState _state = new();
    private CancellationTokenSource? _active;
    private TaskCompletionSource<bool>? _approval;
    private TaskCompletionSource? _stopRecording;
    private Task _running = Task.CompletedTask;
    private Task _speechDownload = Task.CompletedTask;
    private readonly TimeProvider _timeProvider;
    private ITimer? _completionTimer;

    public IslandAssistantService(IAssistantRecorder recorder, IAssistantTranscriber transcriber, AssistantResponder respond,
        IAssistantTranscriptCleaner? cleaner = null, Func<bool>? cleanupEnabled = null, TimeProvider? timeProvider = null,
        AssistantAttachmentService? attachments = null,
        Func<string, string, CancellationToken, Task<string?>>? islandSummary = null)
    {
        (_recorder, _transcriber, _respond, _cleaner) = (recorder, transcriber, respond, cleaner);
        _cleanupEnabled = cleanupEnabled ?? (() => true);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _attachmentStore = attachments;
        _islandSummary = islandSummary;
    }

    public AssistantState State { get { lock (_gate) return _state; } }
    public event Action<AssistantState>? Changed;

    internal void RefreshShortcutHints() => Notify(State);

    public Task SubmitAsync(string prompt) => RunPromptAsync(prompt, null);
    public Task SubmitAsync(string prompt, IReadOnlyList<AssistantAttachment> attachments)
        => RunPromptAsync(string.IsNullOrWhiteSpace(prompt)
            ? attachments.Count > 0 && attachments.All(a => a.Screenshot != null)
                ? "请说明这些截图的主要内容，提取能够辨认的文字，并注明对应的截图。"
                : "请阅读这些附件，概括主要内容并指出值得关注的信息。"
            : prompt, null, attachments: attachments.ToArray());

    public IslandAssistantService(IAssistantRecorder recorder, IAssistantTranscriber transcriber, AssistantSessionService sessions,
        IAssistantTranscriptCleaner? cleaner = null, Func<bool>? cleanupEnabled = null, TimeProvider? timeProvider = null,
        AssistantAttachmentService? attachments = null,
        Func<string, string, CancellationToken, Task<string?>>? islandSummary = null)
        : this(recorder, transcriber, (_, _, _) => throw new InvalidOperationException(), cleaner, cleanupEnabled, timeProvider,
            attachments, islandSummary)
        => Sessions = sessions;

    public async Task ManageSessionAsync(Func<AssistantSessionService, Task> change)
    {
        AssistantAttachment[] staged;
        lock (_gate)
        {
            if (!_state.CanStart || _managingSessions || _staging || Sessions == null)
                throw new InvalidOperationException("请先结束当前任务，再管理会话。");
            _managingSessions = true;
            staged = _state.StagedAttachments.ToArray();
        }
        try
        {
            await change(Sessions).ConfigureAwait(false);
            AssistantState changed;
            lock (_gate)
            {
                _stagedPaths.Clear();
                _completionTimer?.Dispose(); _completionTimer = null;
                var last = Sessions.Current.Turns.LastOrDefault();
                _state = changed = new AssistantState
                {
                    OperationId = Guid.NewGuid(), Revision = _state.Revision + 1,
                    Phase = last == null ? AssistantPhase.Idle
                        : last.IsInterrupted ? AssistantPhase.Failed : AssistantPhase.Completed,
                    LastPrompt = last?.Prompt ?? "", Result = last?.Answer ?? "",
                    Message = last == null ? AssistantState.ReadyMessage
                        : last.IsInterrupted ? last.Error ?? "生成中断，请重试。" : "",
                    ComponentDismissed = true,
                    Details = last?.Details ?? new()
                };
            }
            Notify(changed);
            foreach (var file in staged) _attachmentStore?.DeleteDraft(file);
        }
        finally { lock (_gate) _managingSessions = false; }
    }

    public Task RegenerateAsync()
    {
        var state = State;
        // 重启后状态还是 Idle，但会话里已经有上一轮：先按会话补一次状态，否则首次点击会被静默忽略。
        if (!state.CanRegenerate && state.Phase == AssistantPhase.Idle) state = AdoptLastTurn();
        return state.CanRegenerate ? RunPromptAsync(state.LastPrompt, null, state.OperationId) : Task.CompletedTask;
    }

    /// <summary>
    /// 从当前会话的最后一轮恢复状态（打开窗口或重启后首次重新生成时使用）。
    /// 只在空闲且没有进行中的任务时生效，不清空已暂存的附件。
    /// </summary>
    internal AssistantState AdoptLastTurn()
    {
        AssistantState changed;
        lock (_gate)
        {
            if (_state.Phase != AssistantPhase.Idle || !_state.CanStart || Sessions == null) return _state;
            var last = Sessions.Current.Turns.LastOrDefault();
            if (last == null) return _state;
            _state = changed = _state with
            {
                OperationId = Guid.NewGuid(), Revision = _state.Revision + 1,
                Phase = last.IsInterrupted ? AssistantPhase.Failed : AssistantPhase.Completed,
                LastPrompt = last.Prompt, Result = last.Answer,
                Message = last.IsInterrupted ? last.Error ?? "上次生成中断，可重新生成。" : "",
                Details = last.Details ?? new(), ComponentDismissed = true
            };
        }
        Notify(changed);
        return changed;
    }

    // Clearing the island presentation never clears the answer retained in the main window.
    public void DismissCompleted(Guid? operationId = null)
    {
        AssistantState changed;
        lock (_gate)
        {
            if (_state.Phase != AssistantPhase.Completed || _state.ComponentDismissed
                || (operationId != null && _state.OperationId != operationId)) return;
            _completionTimer?.Dispose();
            _completionTimer = null;
            _state = changed = _state with { ComponentDismissed = true, Revision = _state.Revision + 1 };
        }
        Notify(changed);
    }

    public void ManageSpeech(Action action)
    {
        lock (_gate)
        {
            EnsureSpeechManagementAllowed();
            action();
        }
    }

    internal Task DownloadSpeechModelAsync(Action<SpeechPreparation> progress, CancellationToken ct)
    {
        lock (_gate)
        {
            EnsureSpeechManagementAllowed();
            return _speechDownload = Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                _transcriber.ValidateConfiguration();
                await _transcriber.PrepareAsync(progress, ct).ConfigureAwait(false);
            }, ct);
        }
    }

    private void EnsureSpeechManagementAllowed()
    {
        if (!_speechDownload.IsCompleted) throw new InvalidOperationException("语音模型正在下载，请等待完成。");
        if (!_state.CanStart) throw new InvalidOperationException("请先结束当前任务，再管理语音模型。");
    }

    /// <summary>
    /// 导入并暂存附件，不启动任务、不打开主窗口。投递窗和主窗口共用这份草稿，
    /// 之后由语音确认或发送按钮随问题一起提交。
    /// </summary>
    public async Task<AssistantStageResult> StageAttachmentsAsync(IEnumerable<string> paths,
        CancellationToken ct = default)
    {
        if (_attachmentStore == null) throw new InvalidOperationException("附件服务尚未就绪。");
        lock (_gate)
        {
            if (_managingSessions || !_state.CanStart || _staging)
                return new(0, ["请先结束当前任务，再添加附件。"]);
            _staging = true;
        }

        var added = new List<AssistantAttachment>();
        var errors = new List<string>();
        var skipped = new List<string>();
        try
        {
            foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (_stagedPaths.Values.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
                }
                // 类型不支持只跳过，不算失败：同批里能读的文件照常上传。
                if (Directory.Exists(path)) { skipped.Add(SafeName(path) + "（文件夹）"); continue; }
                if (!AssistantAttachmentService.Supports(Path.GetFileName(path))) { skipped.Add(SafeName(path)); continue; }
                try
                {
                    var file = await _attachmentStore.ImportAsync(path, ct).ConfigureAwait(false);
                    var duplicate = false;
                    lock (_gate)
                    {
                        if (_stagedPaths.Values.Contains(path, StringComparer.OrdinalIgnoreCase)) duplicate = true;
                        else { _stagedPaths[file.Id] = path; added.Add(file); }
                    }
                    if (duplicate) _attachmentStore.DeleteDraft(file);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(path)}：{(ex is InvalidOperationException ? ex.Message : "无法读取，请检查文件是否损坏、加密或被占用。")}");
                }
            }

            if (added.Count > 0)
            {
                AssistantState changed;
                lock (_gate) changed = AppendStagedAttachments(added);
                Notify(changed);
            }
        }
        finally
        {
            lock (_gate) _staging = false;
        }
        return new(added.Count, errors) { Skipped = skipped };
    }

    internal async Task StageScreenshotAsync(byte[] png, AssistantScreenshotInfo info, Guid? sessionId, CancellationToken ct)
    {
        var store = _attachmentStore ?? throw new InvalidOperationException("附件服务尚未就绪。");
        Guid operation;
        lock (_gate)
        {
            if (_managingSessions || _staging || !_state.CanStart || Sessions?.Current.Id != sessionId)
                throw new InvalidOperationException("会话或任务已变化，请重新截图。");
            _staging = true;
            operation = _state.OperationId;
        }
        AssistantAttachment? pending = null;
        try
        {
            pending = await store.ImportScreenshotAsync(png, info, ct).ConfigureAwait(false);
            AssistantState changed;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (!_state.CanStart || _state.OperationId != operation || Sessions?.Current.Id != sessionId)
                    throw new InvalidOperationException("会话或任务已变化，请重新截图。");
                changed = AppendStagedAttachments([pending]);
                pending = null;
            }
            Notify(changed);
        }
        finally
        {
            try { if (pending != null) store.DeleteDraft(pending); }
            finally { lock (_gate) _staging = false; }
        }
    }

    private AssistantState AppendStagedAttachments(IEnumerable<AssistantAttachment> added)
    {
        var all = _state.StagedAttachments.Concat(added).ToArray();
        var changed = _state with { Revision = _state.Revision + 1, StagedAttachments = all };
        if (_state.CanStart)
            changed = changed with
            {
                Phase = AssistantPhase.Idle, Message = StagedMessage(all), Result = "",
                Details = new(), LastPrompt = "", ComponentDismissed = false
            };
        return _state = changed;
    }

    /// <summary>去掉结尾分隔符再取名，避免拖入文件夹时显示空白。</summary>
    private static string SafeName(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    public void RemoveStagedAttachment(Guid id)
    {
        AssistantAttachment? removed = null;
        AssistantState? changed = null;
        lock (_gate)
        {
            removed = _state.StagedAttachments.FirstOrDefault(a => a.Id == id);
            if (removed == null) return;
            _stagedPaths.Remove(id);
            var left = _state.StagedAttachments.Where(a => a.Id != id).ToArray();
            _state = changed = _state with
            {
                Revision = _state.Revision + 1, StagedAttachments = left,
                Message = left.Length == 0 ? "已移除附件，可继续上传或提问。" : StagedMessage(left)
            };
        }
        if (changed != null) Notify(changed);
        if (removed != null) _attachmentStore?.DeleteDraft(removed);
    }

    /// <summary>取消尚未发送的附件；deleteFiles=false 用于附件已转交给新会话或失败恢复。</summary>
    public void ClearStagedAttachments(bool deleteFiles = true)
    {
        IReadOnlyList<AssistantAttachment> files;
        AssistantState? changed = null;
        lock (_gate)
        {
            if (_state.StagedAttachments.Count == 0) return;
            files = _state.StagedAttachments.ToArray();
            _stagedPaths.Clear();
            _state = changed = _state with
            {
                Revision = _state.Revision + 1, StagedAttachments = [],
                Message = _state.Phase == AssistantPhase.Idle ? "已取消上传的附件。" : _state.Message
            };
        }
        if (changed != null) Notify(changed);
        if (deleteFiles) foreach (var file in files) _attachmentStore?.DeleteDraft(file);
    }

    /// <summary>失败后把本次附件放回岛上草稿，便于重试。</summary>
    public void RestoreStagedAttachments(IReadOnlyList<AssistantAttachment> files)
    {
        if (files.Count == 0) return;
        AssistantState changed;
        lock (_gate)
        {
            _state = changed = _state with
            {
                Revision = _state.Revision + 1, Phase = AssistantPhase.Idle,
                StagedAttachments = files.ToArray(), Message = StagedMessage(files),
                Result = "", Details = new(), LastPrompt = "", ComponentDismissed = false
            };
        }
        Notify(changed);
    }

    private static string StagedMessage(IReadOnlyCollection<AssistantAttachment> files)
    {
        if (files.Any(file => file.Screenshot != null))
            return $"已加入 {files.Count} 个附件，随下一条消息发送。";
        var names = string.Join("、", files.Take(3).Select(f => f.Name));
        return files.Count switch
        {
            1 => $"文件已上传：{names}",
            <= 3 => $"文件已上传：{files.Count} 个 · {names}",
            _ => $"文件已上传：{files.Count} 个 · {names} 等"
        };
    }

    private Task RunPromptAsync(string prompt, Guid? confirmationId, Guid? regenerationId = null,
        IReadOnlyList<AssistantAttachment>? attachments = null)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return Task.CompletedTask;
        var effectiveAttachments = attachments is { Count: > 0 }
            ? attachments
            : regenerationId == null ? State.StagedAttachments : attachments;
        return Start(AssistantPhase.Processing, "正在连接 AI…", async (id, ct) =>
        {
            void ApplyUpdate(AIChatStreamUpdate update)
            {
                var message = update.Status switch
                {
                    "searching" => DescribeSearch(update.SearchQuery),
                    "answering" => "正在整理答案…",
                    _ when !string.IsNullOrEmpty(update.Content) => "正在生成回答…",
                    _ when !string.IsNullOrWhiteSpace(update.ReasoningDelta) => "正在思考…",
                    _ => "正在等待模型回复…"
                };
                Update(id, s => s with { Message = message, Result = update.Content });
            }
            var incomplete = false;
            var result = Sessions == null
                ? effectiveAttachments?.Any(a => a.IsImage) == true ? throw new InvalidOperationException("当前助手后端不支持图片附件。")
                    : await _respond(AssistantAttachment.UserMessage(prompt.Trim(), effectiveAttachments).Text, ApplyUpdate, ct).ConfigureAwait(false)
                : await Sessions.RunAsync(prompt.Trim(), id, regenerationId != null, update =>
                {
                    if (update.Kind == "task_incomplete")
                        incomplete = true;
                    else if (update.Kind is "context" or "runtime_setup")
                        Update(id, s => s with { Message = update.Text });
                    else if (update.Kind is "reasoning" or "tool" or "tool_result" or "tool_error")
                        Update(id, s => s with
                        {
                            Details = s.Details.Apply(update),
                            Message = update.Kind switch
                            {
                                "tool" => DescribeTool(update.Tool, update.Query),
                                "reasoning" when !string.IsNullOrWhiteSpace(update.Text) => "正在思考…",
                                "reasoning" => s.Message,
                                _ => "正在整理资料…"
                            }
                        });
                    else if (update.Kind == "snapshot")
                        ApplyUpdate(new AIChatStreamUpdate("", "", update.Text, "") { Status = update.Tool, SearchQuery = update.Query });
                }, ct, effectiveAttachments).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(result)) throw new InvalidOperationException("AI 没有返回正文，请重试。");
            var island = await BuildIslandSummaryAsync(id, prompt.Trim(), result, ct).ConfigureAwait(false);
            Update(id, s => s with
            {
                Phase = AssistantPhase.Completed,
                Message = incomplete ? "任务未完全完成，可打开助手查看原因。" : "回答已完成，可打开助手查看完整结果。",
                Result = result,
                IslandSummary = island
            });
        }, confirmationId, regenerationId, prompt.Trim(), attachments: effectiveAttachments);
    }

    /// <summary>把回答压成不超过 20 字的岛上摘要；失败、超时或超长时退回正文前 15 字。</summary>
    private async Task<string> BuildIslandSummaryAsync(Guid runId, string prompt, string answer, CancellationToken ct)
    {
        var plain = AssistantState.Normalize(answer);
        if (AssistantState.TextElements(plain) <= AssistantState.IslandSummaryLimit) return plain;
        if (_islandSummary == null) return AssistantState.FallbackSummary(plain);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IslandSummaryTimeout);
        try
        {
            var summary = AssistantState.Normalize(
                await _islandSummary(prompt, answer, timeout.Token).ConfigureAwait(false));
            if (AssistantState.TextElements(summary) is > 0 and <= AssistantState.IslandSummaryLimit)
                return summary;
            Logger.Info("[岛上助手] 摘要超过 20 字，改用正文前 15 字。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AssistantDiagnostics.Error(runId, "summary", "timeout");
            Logger.Info("[岛上助手] 摘要生成超时，改用正文前 15 字。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AssistantDiagnostics.Error(runId, "summary", "summary_failed", ex);
            Logger.Info($"[岛上助手] 摘要生成失败，改用正文前 15 字: {ex.GetType().Name}");
        }
        return AssistantState.FallbackSummary(plain);
    }

    /// <summary>
    /// 工具调用阶段显示实际内容：搜索给出关键词，抓取给出网址。岛上是单行，
    /// 网址去掉协议头并压到 60 个字符，避免只剩一串 https。
    /// </summary>
    internal static string DescribeTool(string tool, string target)
    {
        var text = NormalizeTarget(target);
        var hasTarget = text.Length > 0;
        return tool switch
        {
            "deepseek_search" => hasTarget ? $"正在通过 DeepSeek 搜索：{text}" : "正在通过 DeepSeek 搜索资料…",
            "deepseek_fetch" => hasTarget ? $"正在通过 DeepSeek 读取网页：{text}" : "正在通过 DeepSeek 读取网页…",
            "web_search" => hasTarget ? $"正在搜索：{text}" : "正在搜索资料…",
            "read_attachment" => "正在读取附件原文…",
            "search_attachment" => hasTarget ? $"正在检索附件：{text}" : "正在检索附件…",
            AssistantScreenshotTool.Name => "正在截取屏幕画面…",
            "web_fetch" => hasTarget ? $"正在读取网页：{text}" : "正在读取网页…",
            AssistantScheduleTools.GetDay => hasTarget ? $"正在查询 {text} 课表…" : "正在查询课表…",
            AssistantScheduleTools.GetCurrent => "正在查询当前课程…",
            AssistantScheduleTools.GetNext => "正在查询下一节课…",
            AssistantWorkspaceService.SearchTool => "正在搜索工作区…",
            AssistantWorkspaceService.ReadTool => "正在读取工作区文件…",
            AssistantWorkspaceService.OfficeReadTool => "正在读取 Office 文件…",
            AssistantWorkspaceService.OfficeEditTool => "正在准备 Office 修改预览…",
            AssistantWorkspaceService.OfficeCreatePresentationTool => "正在用 OfficeCLI 生成演示文稿…",
            AssistantWorkspaceService.BatchTool => "正在整理项目文件改动…",
            AssistantWorkspaceService.VerifyTool => "正在处理项目验证…",
            AssistantPluginLookup.Name => "正在核对本机插件清单…",
            AssistantWorkspaceService.CreateTool or AssistantWorkspaceService.EditTool => "正在准备文件草稿…",
            AssistantCommandTool.ToolName => hasTarget ? $"正在运行 {text}…" : "正在运行命令…",
            AssistantWorkspaceService.PluginConfigOpenTool => hasTarget ? $"正在打开插件配置：{text}" : "正在打开插件配置目录…",
            AssistantWorkspaceService.PluginConfigEditTool => hasTarget ? $"正在修改插件配置：{text}" : "正在修改插件配置…",
            AssistantInstalledPluginConfigTool.Name => "正在查询插件配置字段…",
            AssistantAiIslandSettingsTool.Name => "正在处理 AIIsland 设置…",
            AssistantClassIslandTools.SetDayPlanTool => hasTarget ? $"正在调整课表：{text}" : "正在调整课表…",
            AssistantClassIslandTools.DutyTool => "正在查询值日安排…",
            AssistantClassIslandTools.ReminderCreateTool => "正在创建提醒…",
            AssistantClassIslandTools.ReminderListTool => "正在查看提醒…",
            AssistantClassIslandTools.ExamModeTool => "正在切换考试模式…",
            AssistantClassIslandTools.ConfigTool => "正在读取配置…",
            AssistantClassIslandTools.AutomationListTool => "正在查看自动化规则…",
            AssistantClassIslandTools.WorkflowTool => "正在准备自动化规则…",
            AssistantClassIslandTools.SettingsTool => "正在查看 ClassIsland 设置…",
            AssistantClassIslandTools.ScheduleImportTool => "正在校对课表草稿…",
            AssistantClassIslandTools.ScheduleRecurringTool => "正在处理长期课表…",
            AssistantClassIslandTools.DutyWriteTool => "正在查看值日项目…",
            AssistantClassIslandTools.AutomationToggleTool => hasTarget ? $"正在调整自动化：{text}" : "正在调整自动化规则…",
            _ => "正在调用工具…"
        };
    }

    /// <summary>流式阶段：检索词与抓取网址共用 searching 状态，按是否 http 开头区分文案。</summary>
    internal static string DescribeSearch(string? query)
    {
        var text = (query ?? "").Trim();
        if (text.Length == 0) return "正在搜索资料…";
        return IsWebAddress(text)
            ? "正在读取网页：" + NormalizeTarget(text)
            : "正在搜索：" + AssistantState.Compact(text);
    }

    private static bool IsWebAddress(string text) =>
        text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeTarget(string? target)
    {
        var text = (target ?? "").Trim();
        if (text.Length == 0) return "";
        if (IsWebAddress(text))
            text = text[(text.IndexOf("://", StringComparison.Ordinal) + 3)..];
        return AssistantState.Compact(text, 60);
    }

    public Task StartRecordingAsync(bool holdToTalk = false) => Start(AssistantPhase.PreparingRecording, "正在准备录音…", async (id, ct) =>
    {
        _transcriber.ValidateConfiguration();
        Task stop;
        lock (_gate)
        {
            if (_state.OperationId != id || _active == null) return;
            stop = _stopRecording!.Task;
        }
        if (stop.IsCompleted) throw new InvalidOperationException("按键时间太短，请按住录音快捷键说完一句话再松开。");
        var audio = await _recorder.RecordAsync(meter =>
        {
            Update(id, s => s with
            {
                Phase = AssistantPhase.Recording,
                Message = holdToTalk ? "松开录音快捷键结束录音，最长 60 秒。" : "请在助手窗口结束录音，最长 60 秒。",
                RecordingSeconds = double.IsFinite(meter.Seconds) ? Math.Clamp(meter.Seconds, 0, 60) : 0,
                AudioLevel = double.IsFinite(meter.Level) ? Math.Clamp(meter.Level, 0, 1) : 0
            });
        }, stop, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (audio.Seconds < 0.25) throw new InvalidOperationException("录音太短，请说完一句话后再结束。");
        Update(id, s => s with { Phase = AssistantPhase.PreparingSpeech, Message = "正在准备本地语音识别…", AudioLevel = 0 });
        await PrepareRecordedSpeechAsync(progress => Update(id, s => s with
        {
            Message = progress.Message,
            Progress = progress.Progress is { } value && double.IsFinite(value) ? Math.Clamp(value, 0, 1) : null
        }), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Update(id, s => s with { Phase = AssistantPhase.Transcribing, Message = "正在本机识别，识别结果需要你确认", Progress = null });
        var text = (await _transcriber.TranscribeAsync(audio, ct).ConfigureAwait(false)).Trim();
        ct.ThrowIfCancellationRequested();
        if (text.Length == 0) throw new InvalidOperationException("没有识别到文字，请重录或直接打字。");
        var draft = text;
        var notice = "原始识别文字，请检查后确认。";
        if (_cleaner != null && _cleanupEnabled())
        {
            Update(id, s => s with { Phase = AssistantPhase.CleaningTranscript, Message = "正在调用当前 AI 整理重复、口头语和标点；不会执行请求", RawTranscript = text });
            try
            {
                draft = await _cleaner.CleanAsync(text, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(draft)) throw new InvalidOperationException("文字整理没有返回正文。");
                notice = "已由 AI 整理，请检查是否保留原意；可对照或恢复原文。";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Logger.Info($"语音文字整理未完成: {ex.GetType().Name}");
                draft = text;
                notice = "AI 文字整理未完成或结果未通过校验，已保留原始识别文字。";
            }
        }
        ct.ThrowIfCancellationRequested();
        Update(id, s => s with { Phase = AssistantPhase.AwaitingConfirmation, Message = "识别文字已显示在岛上，可确认或打开助手修改。", Draft = draft, RawTranscript = text, TranscriptNotice = notice });
    }, holdToTalk: holdToTalk);

    private async Task PrepareRecordedSpeechAsync(Action<SpeechPreparation> progress, CancellationToken ct)
    {
        Task download;
        lock (_gate) download = _speechDownload;
        if (!download.IsCompleted)
        {
            progress(new("正在等待语音模型下载完成…"));
            try
            {
                await download.WaitAsync(ct).ConfigureAwait(false);
                return;
            }
            catch when (!ct.IsCancellationRequested)
            {
                // The welcome wizard reports the explicit download's result. Recording can retry preparation.
            }
        }

        await _transcriber.PrepareAsync(progress, ct).ConfigureAwait(false);
    }

    public void StopRecording(Guid? operationId = null)
    {
        lock (_gate)
        {
            if (operationId != null && _state.OperationId != operationId) return;
            if (_state.Phase is AssistantPhase.PreparingRecording or AssistantPhase.Recording)
                _stopRecording?.TrySetResult();
        }
    }

    public async Task ShutdownAsync(CancellationToken ct)
    {
        Cancel();
        lock (_gate) { _completionTimer?.Dispose(); _completionTimer = null; }
        Task running;
        lock (_gate) running = _running;
        await running.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Keep edits visible on the island without submitting or reviving an old task.</summary>
    public void UpdateTranscript(Guid operationId, string text)
    {
        AssistantState changed;
        lock (_gate)
        {
            if (_state.OperationId != operationId || !_state.IsWaiting || _state.Draft == text) return;
            _state = changed = _state with
            {
                Draft = text, Revision = _state.Revision + 1,
                TranscriptNotice = text == _state.RawTranscript
                    ? "已恢复原始识别文字，请检查后确认。" : "文字已修改，请检查后确认。"
            };
        }
        Notify(changed);
    }

    /// <summary>Explicit confirmation from the island shortcut or the editable window.</summary>
    public async Task ConfirmTranscriptAsync(Guid operationId, string editedText, IReadOnlyList<AssistantAttachment>? attachments = null)
    {
        Task previous;
        lock (_gate)
        {
            if (_state.OperationId != operationId || !_state.IsWaiting || string.IsNullOrWhiteSpace(editedText)) return;
            previous = _running;
        }
        await previous.ConfigureAwait(false);
        await RunPromptAsync(editedText, operationId, attachments: attachments).ConfigureAwait(false);
    }

    /// <summary>
    /// 暂停当前生成，等待用户允许或拒绝一次敏感操作（文件写入等）。
    /// 拒绝返回 false；取消会抛 OperationCanceledException。调用方在拒绝后不要重试同一操作。
    /// </summary>
    public async Task<bool> RequestApprovalAsync(AssistantApproval approval, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource<bool> completion;
        AssistantState changed;
        lock (_gate)
        {
            // 同一时间只允许一个待确认操作，也不能脱离正在执行的任务。
            if (_state.Phase != AssistantPhase.Processing || _active == null || _approval != null) return false;
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _approval = completion;
            _state = changed = _state with
            {
                Revision = _state.Revision + 1, Approval = approval,
                Message = approval.Kind == "extension" ? "请在岛上助手的弹窗中确认导入。"
                    : string.IsNullOrWhiteSpace(approval.Detail) ? "需要你确认后才会继续生成。" : approval.Detail,
                ComponentDismissed = false
            };
        }
        using var registration = ct.Register(() => completion.TrySetCanceled(ct));
        Notify(changed);
        try
        {
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            AssistantState? cleared = null;
            lock (_gate)
            {
                if (ReferenceEquals(_approval, completion)) _approval = null;
                // 只有仍是这次确认、且任务还在跑时才清掉，避免覆盖后续状态。
                if (ReferenceEquals(_state.Approval, approval)
                    && _state.Phase is AssistantPhase.Processing or AssistantPhase.Cancelling or AssistantPhase.Cancelled)
                {
                    _state = cleared = _state with
                    {
                        Revision = _state.Revision + 1, Approval = null, Message = "继续生成…"
                    };
                }
            }
            if (cleared != null) Notify(cleared);
        }
    }

    /// <summary>通过全局确认快捷键或窗口按钮允许此次操作。</summary>
    public void ConfirmApproval() => ResolveApproval(State.Approval, true);

    /// <summary>通过全局拒绝快捷键或窗口按钮拒绝此次操作。</summary>
    public void RejectApproval() => ResolveApproval(State.Approval, false);

    internal void ResolveApproval(AssistantApproval? approval, bool accepted, Guid[]? selected = null, string? saveAs = null)
    {
        lock (_gate)
        {
            if (approval == null || !ReferenceEquals(_state.Approval, approval) ||
                _approval == null || _approval.Task.IsCompleted) return;
            if (accepted && approval.Batch is { } batch && (selected == null || !batch.Select(selected))) return;
            if (accepted && approval.CanSaveAs) approval.SaveAsPath = saveAs;
            _approval.TrySetResult(accepted);
        }
    }

    public void Cancel() => Cancel(null);
    internal void RejectTranscript(Guid operationId) => Cancel(operationId);

    private void Cancel(Guid? transcriptId)
    {
        CancellationTokenSource? cancellation = null;
        AssistantState changed;
        Task previous = Task.CompletedTask;
        AssistantAttachment[] staged;
        bool hadTask;
        lock (_gate)
        {
            if (transcriptId != null && (!_state.IsWaiting || _state.OperationId != transcriptId)) return;
            staged = _state.StagedAttachments.ToArray();
            hadTask = _state.CanCancel;
            if (!hadTask && staged.Length == 0) return;
            _stagedPaths.Clear();
            if (hadTask)
            {
                cancellation = _active;
                _active = null;
                previous = _running;
                _state = changed = new AssistantState
                {
                    OperationId = Guid.NewGuid(), Revision = _state.Revision + 1,
                    Phase = AssistantPhase.Cancelling, Message = "正在停止任务并释放录音资源…"
                };
            }
            else
            {
                _state = changed = _state with
                {
                    Revision = _state.Revision + 1, Phase = AssistantPhase.Idle,
                    StagedAttachments = [], Message = "已取消上传的附件。"
                };
            }
        }
        Notify(changed);
        foreach (var file in staged) _attachmentStore?.DeleteDraft(file);
        if (!hadTask) return;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        _ = FinishCancellationAsync(previous, changed.OperationId);
    }

    private async Task FinishCancellationAsync(Task previous, Guid cancellationId)
    {
        await previous.ConfigureAwait(false);
        AssistantState changed;
        lock (_gate)
        {
            if (_state.OperationId != cancellationId) return;
            _state = changed = _state with { Revision = _state.Revision + 1, Phase = AssistantPhase.Cancelled, Message = "任务已取消" };
        }
        Notify(changed);
    }

    private Task Start(AssistantPhase phase, string message, Func<Guid, CancellationToken, Task> work, Guid? confirmationId = null, Guid? regenerationId = null, string lastPrompt = "", bool holdToTalk = false,
        IReadOnlyList<AssistantAttachment>? attachments = null)
    {
        AssistantState changed;
        Task running;
        lock (_gate)
        {
            var acceptingConfirmation = confirmationId != null && _state.OperationId == confirmationId && _state.IsWaiting;
            // Terminal states are published after recording/transcription/AI work has returned.
            // Accept the next click even if the previous worker is still disposing its token.
            if (_managingSessions || (!_state.CanStart && !acceptingConfirmation)
                || (confirmationId != null && !acceptingConfirmation)
                || (regenerationId != null && (_state.OperationId != regenerationId || !_state.CanRegenerate))) return _running;
            _completionTimer?.Dispose();
            _completionTimer = null;
            var cts = new CancellationTokenSource();
            _active = cts;
            _stopRecording = phase == AssistantPhase.PreparingRecording
                ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            var id = Guid.NewGuid();
            var staged = _state.StagedAttachments.ToArray();
            var effectiveAttachments = regenerationId != null
                ? Sessions?.Current.Turns.LastOrDefault()?.Attachments?.ToArray() ?? []
                : attachments is { Count: > 0 } ? attachments.ToArray()
                : phase == AssistantPhase.Processing ? staged : [];
            var consumeStaged = phase == AssistantPhase.Processing && regenerationId == null;
            if (consumeStaged) _stagedPaths.Clear();
            _state = changed = new AssistantState { OperationId = id, Revision = _state.Revision + 1, Phase = phase, Message = message, LastPrompt = lastPrompt, IsHoldToTalk = holdToTalk,
                Attachments = effectiveAttachments,
                StagedAttachments = consumeStaged ? [] : staged };
            running = _running = Task.Run(async () =>
            {
                try { await work(id, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    if (phase == AssistantPhase.Processing && Sessions == null)
                    {
                        AssistantDiagnostics.Error(id, "task", "run_failed", ex);
                        var snapshot = State;
                        AssistantDiagnostics.Incomplete(id, "task", "run_failed", lastPrompt,
                            snapshot.OperationId == id ? snapshot.Result : "");
                    }
                    Logger.Info($"岛上助手任务失败: {ex.GetType().Name}");
                    Update(id, s => s with
                    {
                        Phase = AssistantPhase.Failed,
                        Message = ex is InvalidOperationException ? ex.Message : AssistantSessionService.DescribeFailure(ex),
                        AudioLevel = 0,
                        StagedAttachments = consumeStaged && effectiveAttachments.Length > 0
                            ? effectiveAttachments.Concat(s.StagedAttachments).ToArray()
                            : s.StagedAttachments,
                        ComponentDismissed = false
                    });
                }
                finally
                {
                    lock (_gate) { if (ReferenceEquals(_active, cts)) _active = null; }
                    cts.Dispose();
                }
            });
        }
        Notify(changed);
        return running;
    }

    private void Update(Guid id, Func<AssistantState, AssistantState> update)
    {
        AssistantState changed;
        lock (_gate)
        {
            if (_state.OperationId != id || _active == null || _active.IsCancellationRequested) return;
            _state = changed = update(_state) with { Revision = _state.Revision + 1 };
            if (changed.Phase is AssistantPhase.Completed or AssistantPhase.Failed or AssistantPhase.Cancelled)
            {
                // 任务已经结束，残留的确认卡片不能继续挂着。
                changed = _state = changed with { Approval = null };
                _approval?.TrySetResult(false);
                _approval = null;
            }
            if (changed.Phase == AssistantPhase.Completed)
            {
                _completionTimer?.Dispose();
                _completionTimer = _timeProvider.CreateTimer(_ => DismissCompleted(id), null,
                    TimeSpan.FromMinutes(3), Timeout.InfiniteTimeSpan);
            }
        }
        Notify(changed);
    }

    private void Notify(AssistantState state)
    {
        foreach (var subscriber in Changed?.GetInvocationList() ?? [])
        {
            try { ((Action<AssistantState>)subscriber)(state); }
            catch { /* A detached view must not interrupt task cleanup. */ }
        }
    }
}
