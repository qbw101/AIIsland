using System.Text;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class AssistantWorkspaceService
{
    internal sealed partial class Workspace
    {
        internal static bool IsOfficePath(string path) =>
            Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".xlsx" or ".pptx";

        private async Task<object> ExecuteOfficeAsync(AssistantToolCall call, CancellationToken ct)
        {
            CheckAccess(ct);
            using var json = JsonDocument.Parse(call.Arguments);
            var args = json.RootElement;
            var path = WorkspaceDisk.Normalize(Required(args, "path"));
            if (call.Name == OfficeCreatePresentationTool)
                return await CreatePresentationAsync(path, args, ct).ConfigureAwait(false);
            if (!IsOfficePath(path)) throw new WorkspaceException("请选择工作区内的 DOCX、XLSX 或 PPTX 文件。");
            var edit = call.Name == OfficeEditTool;
            var element = edit || args.TryGetProperty("element", out _) ? Required(args, "element") : null;
            var value = edit ? Required(args, "value") : null;
            var file = disk.ReadBinary(path, ct);
            if (edit)
            {
                if (string.IsNullOrWhiteSpace(element)) throw new WorkspaceException("请指定要修改的 Office 元素。");
                lock (_sync)
                {
                    if (!_observed.TryGetValue(path, out var previous))
                        throw new WorkspaceException("请先用 workspace_office_read 读取目标文件。");
                    if (previous.Version != file.Version || previous.Digest != file.Digest) throw WorkspaceDisk.Conflict();
                }
            }
            var temp = Directory.CreateTempSubdirectory("aiisland-office-");
            try
            {
                var staged = Path.Combine(temp.FullName, "document" + Path.GetExtension(path).ToLowerInvariant());
                await File.WriteAllBytesAsync(staged, file.Data, ct).ConfigureAwait(false);
                var before = await OfficeCliDocument.ReadAsync(staged, element, ct).ConfigureAwait(false);
                CheckAccess(ct);
                if (!edit)
                {
                    lock (_sync)
                    {
                        CheckAccess(ct);
                        if (_observed.Count >= RetainedFiles && !_observed.ContainsKey(path))
                            _observed.Remove(_observed.Keys.First());
                        _observed[path] = new Observation(file.Version, file.Digest);
                        Remember(new WorkspaceItem(path));
                    }
                    return new { status = "ok", path = ModelPath(path), element, content = before };
                }
                var after = await OfficeCliDocument.SetAsync(staged, element!, value!, ct).ConfigureAwait(false);
                var bytes = await File.ReadAllBytesAsync(staged, ct).ConfigureAwait(false);
                var expected = new WorkspaceDisk.FileSnapshot(before, false, file.Version, file.Digest);
                var draft = new WorkspaceDraft(Guid.NewGuid(), path, expected, after) { OfficeElement = element, OfficeBytes = bytes };
                return Review(draft, new AssistantApproval("file", "修改 Office 文件 · " + path,
                    "目标元素：" + element, disk.ToAbsolute(path)) { BeforeText = before, AfterText = after }, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
            {
                throw new WorkspaceException(ex.Message, ex);
            }
            finally { temp.Delete(recursive: true); }
        }

        private async Task<PendingReview> CreatePresentationAsync(string path, JsonElement args, CancellationToken ct)
        {
            if (!Path.GetExtension(path).Equals(".pptx", StringComparison.OrdinalIgnoreCase))
                throw new WorkspaceException("请使用 .pptx 扩展名保存 PowerPoint 演示文稿。");
            var title = PresentationText(Required(args, "title"), "演示文稿标题");
            if (!args.TryGetProperty("slides", out var pages) || pages.ValueKind != JsonValueKind.Array || pages.GetArrayLength() == 0)
                throw new WorkspaceException("请在 slides 中提供至少一页幻灯片。");

            var slides = new List<OfficePresentationSlide>(pages.GetArrayLength());
            var preview = new StringBuilder(title);
            foreach (var page in pages.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("bullets", out var items) || items.ValueKind != JsonValueKind.Array)
                    throw new WorkspaceException("每页幻灯片需要 title 和 bullets 数组；纯标题页的 bullets 可为空数组。");
                var slideTitle = PresentationText(Required(page, "title"), "幻灯片标题");
                preview.AppendLine().AppendLine().Append($"第 {slides.Count + 1} 页 · ").Append(slideTitle);
                var bullets = new List<string>(items.GetArrayLength());
                foreach (var item in items.EnumerateArray())
                {
                    var bullet = PresentationText(item.ValueKind == JsonValueKind.String ? item.GetString() : null, "幻灯片要点");
                    bullets.Add(bullet);
                    preview.AppendLine().Append("• ").Append(bullet);
                }
                slides.Add(new(slideTitle, bullets));
            }

            disk.ValidateNewFile(path);
            var temp = Directory.CreateTempSubdirectory("aiisland-pptx-");
            try
            {
                var staged = Path.Combine(temp.FullName, "presentation.pptx");
                await OfficeCliDocument.CreatePresentationAsync(staged, title, slides, ct).ConfigureAwait(false);
                var bytes = await File.ReadAllBytesAsync(staged, ct).ConfigureAwait(false);
                var content = preview.ToString();
                var draft = new WorkspaceDraft(Guid.NewGuid(), path, null, content) { OfficeBytes = bytes };
                return Review(draft, new AssistantApproval("file", "新建 PowerPoint · " + path,
                    $"{title} · {slides.Count} 页", disk.ToAbsolute(path)) { AfterText = content }, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
            {
                throw new WorkspaceException(ex.Message, ex);
            }
            finally { temp.Delete(recursive: true); }
        }

        private static string PresentationText(string? value, string field)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new WorkspaceException(field + "须为非空文字。");
            try { return System.Xml.XmlConvert.VerifyXmlChars(value); }
            catch (System.Xml.XmlException) { throw new WorkspaceException(field + "包含 PowerPoint 无法保存的字符。"); }
        }

        internal async Task<string> PreviewAsync(string path, CancellationToken ct)
        {
            if (!IsOfficePath(path)) return await Task.Run(() => Preview(path, ct), ct).ConfigureAwait(false);
            var call = new AssistantToolCall("preview", OfficeReadTool, JsonSerializer.Serialize(new { path }));
            using var result = JsonDocument.Parse(await ExecuteAsync(call, ct).ConfigureAwait(false));
            return result.RootElement.TryGetProperty("content", out var content) ? content.GetString() ?? ""
                : throw new WorkspaceException(result.RootElement.GetProperty("message").GetString() ?? "无法预览 Office 文件。");
        }
    }
}
