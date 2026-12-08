using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

public sealed record AssistantTurn(Guid RunId, string Prompt, string Answer, DateTimeOffset CreatedAt,
    string? StateBefore, string StateAfter, string BackendId, AssistantRunDetails? Details = null,
    AssistantAttachment[]? Attachments = null, string? Error = null)
{
    /// <summary>生成失败或中断的轮次：正文可能是半截回答，只用于显示与重新生成，不进入模型历史。</summary>
    public bool IsInterrupted => !string.IsNullOrWhiteSpace(Error);
    public string? IncompleteReason { get; init; }
}
public sealed record AssistantSession(Guid Id, string Title, DateTimeOffset UpdatedAt, AssistantTurn[] Turns,
    AssistantContextMemory? ContextMemory = null);
public sealed record AssistantSessionArchive(int Version, bool SaveHistory, Guid CurrentId, AssistantSession[] Sessions,
    int PersistenceVersion = 0);

public interface IAssistantHistoryStore
{
    AssistantSessionArchive? Load();
    Task SaveAsync(AssistantSessionArchive archive, CancellationToken ct);
}

/// <summary>Successful turns are committed atomically. Failed/cancelled attempts cannot poison history.</summary>
public sealed class AssistantSessionService
{
    private readonly IAssistantAgentBackend _backend;
    private readonly IAssistantHistoryStore? _store;
    private readonly Func<IReadOnlyList<AssistantToolDefinition>> _tools;
    private readonly Func<DateTime> _now;
    private readonly AssistantContextService? _context;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _snapshots = new();
    private AssistantSession[] _sessions;
    private Guid _currentId;
    private bool _saveHistory;
    private bool _historyReadFailed;
    public string StorageNotice { get; private set; } = "";
    public event Action? Changed;

    /// <summary>会话被清空或删除。上下文摘要不能跨内容复用，订阅方应按会话 ID 丢弃缓存。</summary>
    public event Action<Guid>? SessionReset;

    public AssistantSessionService(IAssistantAgentBackend backend, IAssistantHistoryStore? store = null,
        Func<IReadOnlyList<AssistantToolDefinition>>? tools = null, Func<DateTime>? businessNow = null,
        AssistantContextService? context = null)
    {
        (_backend, _store) = (backend, store);
        _tools = tools ?? (() => []);
        _now = businessNow ?? (() => DateTime.Now);
        _context = context;
        _saveHistory = true;
        var initial = Empty(); _sessions = [initial]; _currentId = initial.Id;
        try
        {
            var archive = store?.Load();
            if (archive != null && archive.Version != 1) throw new InvalidDataException("Unsupported history schema.");
            if (archive is { Version: 1 } && archive.Sessions.Length > 0)
            {
                _saveHistory = archive.SaveHistory || archive.PersistenceVersion == 0;
                if (_saveHistory)
                {
                    _sessions = archive.Sessions;
                    _currentId = _sessions.Any(s => s.Id == archive.CurrentId) ? archive.CurrentId : _sessions[0].Id;
                    foreach (var session in _sessions) _context?.Restore(session.Id, session.ContextMemory);
                }
            }
            else if (archive != null) _saveHistory = archive.SaveHistory || archive.PersistenceVersion == 0;
            if (store is FileAssistantHistoryStore { RecoveredFromBackup: true })
                StorageNotice = "历史主文件损坏，已从备份恢复；损坏文件会保留以便检查。";
        }
        catch { StorageNotice = "历史记录读取失败，当前使用新会话；重新启用保存前保留原文件。"; _saveHistory = false; _historyReadFailed = true; }
    }

    public AssistantSession Current { get { lock (_snapshots) return Snapshot(_sessions.Single(s => s.Id == _currentId)); } }
    public AssistantSession[] Sessions { get { lock (_snapshots) return _sessions.OrderByDescending(s => s.UpdatedAt).Select(Snapshot).ToArray(); } }
    public bool SaveHistory { get { lock (_snapshots) return _saveHistory; } }
    public string Transcript => string.Join("\n\n", Current.Turns.Select(t => "你：" + t.Prompt + "\n\n助手：" + t.Answer));

    public async Task<string> RunAsync(string prompt, Guid runId, bool regenerate, Action<AssistantAgentEvent> onEvent, CancellationToken ct,
        IReadOnlyList<AssistantAttachment>? attachments = null)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) throw new InvalidOperationException("会话正在处理另一个任务。");
        var input = prompt.Trim();
        var partial = "";
        try
        {
            var session = Current;
            if (session.Turns.Length >= 100 && !regenerate) throw new InvalidOperationException("当前会话已达 100 轮，请新建会话后继续。");
            var previous = session.Turns.LastOrDefault();
            if (regenerate && previous == null) throw new InvalidOperationException("当前会话还没有可重新生成的回答。");
            if (regenerate) input = previous!.Prompt;
            var files = (regenerate ? previous!.Attachments : attachments?.ToArray()) ?? [];
            if (string.IsNullOrWhiteSpace(input) || input.Length > 80_000)
                throw new InvalidOperationException("请输入问题，单次输入最多 80000 字符。");
            var state = regenerate ? previous!.StateBefore : previous?.StateAfter;
            var compatible = previous == null || previous.BackendId == _backend.Id
                || previous.BackendId.StartsWith(_backend.Id + "-", StringComparison.Ordinal);
            if (!compatible) state = null;
            _context?.Restore(session.Id, session.ContextMemory);
            var retainedTurns = regenerate ? session.Turns[..^1] : session.Turns;
            var history = retainedTurns.Where(t => !t.IsInterrupted).SelectMany(t => new[]
            {
                AssistantAttachment.UserMessage(t.Prompt, t.Attachments), new AssistantModelMessage("assistant", t.Answer)
            }).ToArray();
            var tools = _tools();
            var details = new AssistantRunDetails();
            AssistantAgentResult response;
            try
            {
                var businessNow = _now();
                response = await _backend.RunAsync(new(session.Id, runId, input, state,
                    AssistantAgentPrompt.Build(tools, businessNow), tools, history, files) { BusinessNow = businessNow }, update =>
                    {
                        if (update.Kind == "snapshot" && !string.IsNullOrWhiteSpace(update.Text)) partial = update.Text;
                        details = details.Apply(update);
                        onEvent(update);
                    }, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(response.Content))
                    throw AssistantDiagnostics.Failure("model", "empty_response", "AI 没有返回正文，请重试。");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // 中途失败也把已生成的部分写回会话，重开窗口时能看到回答停在哪、为什么停。
                await CommitInterruptedAsync(session, runId, input, partial, state, details, files, regenerate, ex)
                    .ConfigureAwait(false);
                throw;
            }
            ct.ThrowIfCancellationRequested();
            var turn = new AssistantTurn(runId, input, response.Content, DateTimeOffset.UtcNow, state, response.BackendState, _backend.Id, details, files.Length > 0 ? files : null)
            {
                IncompleteReason = response.IncompleteReason
            };
            var turns = (regenerate ? session.Turns[..^1] : session.Turns).Append(turn).ToArray();
            // Only the latest before/after state is needed for continuation and regeneration.
            // Older cumulative framework snapshots duplicate all history quadratically.
            for (var i = 0; i < turns.Length - 1; i++) turns[i] = turns[i] with { StateBefore = null, StateAfter = "" };
            var updated = session with { Turns = turns, UpdatedAt = DateTimeOffset.UtcNow, ContextMemory = _context?.Export(session.Id),
                Title = turns.Length == 1 ? AssistantState.Compact(input, 24) : session.Title };
            lock (_snapshots) _sessions = _sessions.Select(s => s.Id == session.Id ? updated : s).ToArray();
            if (response.IncompleteReason is { } incomplete)
                AssistantDiagnostics.Incomplete(runId, "task", incomplete, input, response.Content);
            await PersistAsync(runId: runId).ConfigureAwait(false);
            Notify();
            return response.Content;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var (stage, code) = AssistantDiagnostics.FailureReason(ex, "task", "run_failed");
            AssistantDiagnostics.Error(runId, stage, code, ex);
            AssistantDiagnostics.Incomplete(runId, stage, code, input, partial);
            throw;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 把中断的一轮写回会话：保留已生成的半截回答和失败原因，重开窗口仍能看到停在哪；
    /// 该轮不进入模型历史，重新生成时整轮替换，不会重复堆叠。
    /// </summary>
    /// <summary>把流式失败翻译成用户能看懂的一句话；中断不丢已生成内容，提示可以重新生成。</summary>
    internal static string DescribeFailure(Exception error) => error switch
    {
        InvalidOperationException op => op.Message,
        TimeoutException => "等待 AI 响应超时，已保留已生成的内容，可重新生成。",
        HttpRequestException { StatusCode: { } status } => $"AI 接口返回 HTTP {(int)status}，已保留已生成的内容。",
        HttpRequestException => "连接 AI 接口失败，请检查网络和接口地址。已保留已生成的内容。",
        AIResponseFormatException or JsonException => "AI 接口返回的响应格式无法解析，已保留已生成的内容。",
        IOException => "回答生成中断，已保留已生成的内容，可重新生成。",
        _ => "生成中断，请重试。"
    };

    private async Task CommitInterruptedAsync(AssistantSession session, Guid runId, string input, string partial,
        string? state, AssistantRunDetails details, AssistantAttachment[] files, bool regenerate, Exception error)
    {
        var message = DescribeFailure(error);
        var turn = new AssistantTurn(runId, input, partial, DateTimeOffset.UtcNow, state, state ?? "", _backend.Id,
            details, files.Length > 0 ? files : null, message)
        {
            IncompleteReason = AssistantDiagnostics.FailureReason(error, "task", "run_failed").Code
        };
        AssistantSession? updated = null;
        lock (_snapshots)
        {
            var current = _sessions.FirstOrDefault(s => s.Id == session.Id);
            if (current == null) return;
            var turns = (regenerate && current.Turns.Length > 0 ? current.Turns[..^1] : current.Turns)
                .Append(turn).ToArray();
            for (var i = 0; i < turns.Length - 1; i++) turns[i] = turns[i] with { StateBefore = null, StateAfter = "" };
            updated = current with
            {
                Turns = turns, UpdatedAt = DateTimeOffset.UtcNow,
                Title = turns.Length == 1 ? AssistantState.Compact(input, 24) : current.Title
            };
        }
        lock (_snapshots) _sessions = _sessions.Select(s => s.Id == updated.Id ? updated : s).ToArray();
        await PersistAsync().ConfigureAwait(false);
        Notify();
    }

    public Task NewAsync() => MutateAsync(() =>
    {
        if (_sessions.Length >= 50) throw new InvalidOperationException("已有 50 个会话，请先删除不需要的会话。");
        var session = Empty(); _sessions = _sessions.Append(session).ToArray(); _currentId = session.Id;
    });
    public Task SelectAsync(Guid id) => MutateAsync(() =>
    {
        if (!_sessions.Any(s => s.Id == id)) throw new InvalidOperationException("会话不存在。");
        _currentId = id;
    });
    public Task ClearCurrentAsync() => ClearAsync(Current.Id);
    public async Task ClearAsync(Guid id)
    {
        await MutateAsync(() =>
        {
            if (!_sessions.Any(s => s.Id == id)) throw new InvalidOperationException("会话不存在。");
            _sessions = _sessions.Select(s => s.Id == id ? s with { Turns = [], ContextMemory = null, Title = "新会话", UpdatedAt = DateTimeOffset.UtcNow } : s).ToArray();
        }).ConfigureAwait(false);
        SessionReset?.Invoke(id);
    }
    public Task DeleteCurrentAsync() => DeleteAsync(Current.Id);
    public async Task DeleteAsync(Guid id)
    {
        await MutateAsync(() =>
        {
            if (!_sessions.Any(s => s.Id == id)) throw new InvalidOperationException("会话不存在。");
            _sessions = _sessions.Where(s => s.Id != id).ToArray();
            if (_sessions.Length == 0) _sessions = [Empty()];
            if (_currentId == id) _currentId = _sessions[0].Id;
        }).ConfigureAwait(false);
        SessionReset?.Invoke(id);
    }
    public Task SetSaveHistoryAsync(bool enabled) => MutateAsync(() => _saveHistory = enabled, failOnSave: true);

    private async Task MutateAsync(Action change, bool failOnSave = false)
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) throw new InvalidOperationException("请先结束当前任务，再管理会话。");
        try
        {
            AssistantSession[] old; Guid oldId; bool oldSave;
            lock (_snapshots)
            {
                (old, oldId, oldSave) = (_sessions, _currentId, _saveHistory);
                change();
            }
            try { await PersistAsync(failOnSave).ConfigureAwait(false); }
            catch { lock (_snapshots) (_sessions, _currentId, _saveHistory) = (old, oldId, oldSave); throw; }
            Notify();
        }
        finally { _gate.Release(); }
    }
    private async Task PersistAsync(bool fail = false, Guid? runId = null)
    {
        if (_store == null || (_historyReadFailed && !fail)) return;
        if (_historyReadFailed && fail) throw new InvalidOperationException("历史文件无法读取，已保留原文件。请先备份并修复或移走该文件，再重启后启用保存。");
        try
        {
            await _store.SaveAsync(new(1, SaveHistory, _currentId, SaveHistory ? Sessions : [], 1), default).ConfigureAwait(false);
            _historyReadFailed = false;
            StorageNotice = "";
        }
        catch (Exception ex)
        {
            if (runId is { } id) AssistantDiagnostics.Error(id, "context", "history_save_failed", ex);
            StorageNotice = "历史记录保存失败，当前结果仍保留在内存中。";
            if (fail) throw new InvalidOperationException("无法保存历史设置，请检查配置目录权限。");
        }
    }
    private void Notify() { foreach (var subscriber in Changed?.GetInvocationList() ?? []) try { ((Action)subscriber)(); } catch { } }
    private static AssistantSession Empty() => new(Guid.NewGuid(), "新会话", DateTimeOffset.UtcNow, []);
    private static AssistantSession Snapshot(AssistantSession session) => session with { Turns = session.Turns.Select(t => t with { Attachments = t.Attachments?.ToArray() }).ToArray() };
}

public sealed class FileAssistantHistoryStore(Func<string> directory) : IAssistantHistoryStore
{
    private string FilePath => Path.Combine(Path.GetFullPath(directory()), "assistant-sessions.json");
    public bool RecoveredFromBackup { get; private set; }
    public AssistantSessionArchive? Load()
    {
        var path = FilePath;
        RecoveredFromBackup = false;
        try { return File.Exists(path) ? Read(path) : File.Exists(path + ".bak") ? Recover(path) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            if (!File.Exists(path + ".bak")) throw;
            return Recover(path);
        }
    }

    private AssistantSessionArchive Recover(string path)
    {
        var archive = Read(path + ".bak");
        RecoveredFromBackup = true;
        return archive;
    }

    private static AssistantSessionArchive Read(string path)
    {
        if (new FileInfo(path).Length > 32_000_000) throw new InvalidDataException("History is too large.");
        var archive = JsonSerializer.Deserialize<AssistantSessionArchive>(File.ReadAllText(path)) ?? throw new InvalidDataException();
        // A future schema must never be overwritten with an older backup.
        if (archive.Version != 1) throw new NotSupportedException("历史格式来自更高版本，请升级插件后读取。");
        if (archive.Sessions == null || archive.Sessions.Length > 50
            || archive.Sessions.Any(s => s == null || s.Id == Guid.Empty || s.Title == null || s.Turns == null
                || s.Turns.Length > 100 || s.Turns.Any(t => t == null || t.Prompt == null || t.Answer == null
                    || t.StateAfter == null || t.BackendId == null || t.Error is { Length: > 4000 }
                    || t.Attachments is { } files && files.Any(a => a == null || a.Id == Guid.Empty || a.Name == null || a.Text == null
                        || a.Size <= 0
                        || a.ImageSha256 != null && (a.ImageSha256.Length != 64 || a.MediaType is not ("image/png" or "image/jpeg" or "image/webp")))
                    || t.Details is { } d && (d.Reasoning == null || d.SearchLog == null
                    || d.Reasoning.Length > AssistantRunDetails.ReasoningLimit || d.SearchLog.Length > AssistantRunDetails.SearchLogLimit
                    || d.Changes is { } changes && (changes.Length > AssistantRunDetails.ChangeLimit
                        || changes.Any(change => change == null || string.IsNullOrWhiteSpace(change.Title)
                            || string.IsNullOrWhiteSpace(change.Summary) || string.IsNullOrWhiteSpace(change.After))))))
            || archive.Sessions.Select(s => s.Id).Distinct().Count() != archive.Sessions.Length) throw new InvalidDataException();
        return archive;
    }
    public async Task SaveAsync(AssistantSessionArchive archive, CancellationToken ct)
    {
        var path = FilePath; Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(archive);
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        if (bytes.Length > 32_000_000) throw new InvalidOperationException("会话历史过大，请清理历史。");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                if (RecoveredFromBackup) File.Copy(path, path + ".corrupt-" + Guid.NewGuid().ToString("N"));
                else
                {
                    Read(path); // Preserve unreadable/future data instead of replacing it.
                    if (archive.SaveHistory) File.Copy(path, path + ".bak", true);
                }
            }
            File.Move(temporary, path, true);
            if (archive.SaveHistory && !File.Exists(path + ".bak")) File.Copy(path, path + ".bak");
            // Opting out also removes the automatic backup that contains conversation text.
            if (!archive.SaveHistory && File.Exists(path + ".bak")) File.Delete(path + ".bak");
            RecoveredFromBackup = false;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

internal sealed class DelegateAssistantBackend(AssistantResponder responder) : IAssistantAgentBackend
{
    public string Id => "legacy-chat-v1";
    public async Task<AssistantAgentResult> RunAsync(AssistantAgentRequest request, Action<AssistantAgentEvent> emit, CancellationToken ct)
        => new(await responder(request.Prompt, u => emit(new("snapshot", u.Content, u.Status, u.SearchQuery)), ct).ConfigureAwait(false), "");
}
