using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed class WorkspaceBatchReview(WorkspaceDraft[] drafts, Func<string, string>? displayPath = null)
{
    internal IReadOnlyList<WorkspaceDraft> Drafts { get; } = Array.AsReadOnly(drafts);
    internal string DisplayPath(WorkspaceDraft draft) => displayPath?.Invoke(draft.Path) ?? draft.Path;
    internal HashSet<Guid> Selected { get; private set; } = [];

    internal bool Select(IEnumerable<Guid> ids)
    {
        var selection = ids.ToHashSet();
        if (selection.Count == 0 || selection.Any(id => Drafts.All(draft => draft.Id != id))) return false;
        Selected = selection;
        return true;
    }
}

internal sealed record WorkspaceBatchFile(string Path, string Status, string Message);

internal sealed partial class AssistantWorkspaceService
{
    internal sealed partial class Workspace
    {
        private WorkspaceBatchFile[] _lastBatch = [];
        private readonly HashSet<Guid> _batchDraftIds = [];

        internal WorkspaceBatchFile[] LastBatch()
        {
            lock (_sync) return _lastBatch;
        }

        private AssistantApproval ProposeBatch(JsonElement changes, CancellationToken ct)
        {
            if (changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() is < 2 or > DraftLimit)
                throw new WorkspaceException($"请选择 2 至 {DraftLimit} 个文件。");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var drafts = new List<WorkspaceDraft>();
            foreach (var change in changes.EnumerateArray())
            {
                CheckAccess(ct);
                var path = WorkspaceDisk.Normalize(Required(change, "path"));
                if (!paths.Add(path)) throw new WorkspaceException("同一批草稿中的文件路径必须唯一。");
                if (change.TryGetProperty("content", out _))
                {
                    if (change.TryGetProperty("old_text", out _) || change.TryGetProperty("new_text", out _))
                        throw new WorkspaceException("请为每个文件选择新建或替换原文。");
                    drafts.Add(PrepareDraft(path, null, Required(change, "content"), ct));
                }
                else
                    drafts.Add(PrepareDraft(path, Required(change, "old_text"), Required(change, "new_text"), ct));
            }
            lock (_sync)
            {
                CheckAccess(ct);
                if (_drafts.Count + drafts.Count > DraftLimit)
                    throw new WorkspaceException("请先处理现有草稿，再提交这批修改。");
                foreach (var draft in drafts)
                {
                    _drafts.Add(draft.Id, draft);
                    if (approve != null) _batchDraftIds.Add(draft.Id);
                }
            }
            return new AssistantApproval("file", $"审核 {drafts.Count} 个文件", "逐项查看改动并勾选要保存的文件。", Root)
            { Batch = new WorkspaceBatchReview(drafts.ToArray(), ModelPath) };
        }

        private async Task<string> ConfirmBatchAsync(AssistantApproval approval, WorkspaceBatchReview review, CancellationToken ct)
        {
            if (approve == null)
                return JsonSerializer.Serialize(new { status = "pending_review", paths = review.Drafts.Select(draft => draft.Path),
                    message = "文件尚未写入，请在工作区逐项查看草稿。" });

            var report = new List<WorkspaceBatchFile>();
            try
            {
                var accepted = await approve(approval, ct).ConfigureAwait(false);
                foreach (var draft in review.Drafts)
                {
                    var result = !accepted || !review.Selected.Contains(draft.Id)
                        ? new WorkspaceBatchFile(draft.Path, "rejected", "未获确认")
                        : ApplyReviewedDraft(draft, ct);
                    report.Add(result with { Path = ModelPath(result.Path) });
                }
            }
            finally
            {
                lock (_sync)
                {
                    foreach (var draft in review.Drafts)
                    {
                        _batchDraftIds.Remove(draft.Id);
                        _drafts.Remove(draft.Id);
                    }
                    if (ct.IsCancellationRequested)
                        foreach (var draft in review.Drafts.Skip(report.Count)) report.Add(new(ModelPath(draft.Path), "cancelled", "已取消"));
                    _lastBatch = report.ToArray();
                }
            }
            var saved = report.Count(item => item.Status == "saved");
            var status = saved == report.Count ? "saved" : saved > 0 ? "partial"
                : report.All(item => item.Status == "rejected") ? "rejected" : "failed";
            return JsonSerializer.Serialize(new
            {
                status,
                message = $"实际保存 {saved}/{report.Count} 个文件",
                files = report.Select(item => new { path = item.Path, status = item.Status, message = item.Message })
            });
        }

        private WorkspaceBatchFile ApplyReviewedDraft(WorkspaceDraft draft, CancellationToken ct)
        {
            try
            {
                lock (_sync)
                {
                    _batchDraftIds.Remove(draft.Id);
                    Apply(draft.Id, ct);
                }
                return new(draft.Path, "saved", "已保存");
            }
            catch (WorkspaceConflictException ex) { return new(draft.Path, "conflict", ex.Message); }
            catch (WorkspaceException ex) { return new(draft.Path, "failed", ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return new(draft.Path, "failed", "无法写入此文件。"); }
        }
    }
}
