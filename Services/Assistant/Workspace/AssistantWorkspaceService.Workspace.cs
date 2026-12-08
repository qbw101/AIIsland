using System.Globalization;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>工作区工具的执行体：搜索、读取、文件草稿与确认后落盘。</summary>
internal sealed partial class AssistantWorkspaceService
{
    internal sealed partial class Workspace(WorkspaceDisk disk, Func<AssistantApproval, CancellationToken, Task<bool>>? approve = null,
        Func<string, (string Name, string Directory)>? resolvePluginRoot = null, bool showAbsolutePaths = false)
    {
        private sealed record Observation(WorkspaceDisk.FileVersion Version, string Digest);

        private const int SearchLimit = 35;
        private const int EntryBudget = 5000;
        private const int ContentBudget = 12 * 1024 * 1024;
        private const int RetainedFiles = 100;
        private const int DraftLimit = 16;

        private readonly object _sync = new();
        private readonly Dictionary<string, Observation> _observed = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, WorkspaceItem> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, WorkspaceDraft> _drafts = [];

        private volatile bool _revoked;

        internal string Root => disk.Root;
        internal string ModelPath(string relative) => showAbsolutePaths ? disk.ToAbsolute(relative) : relative;

        /// <summary>目录身份（卷 + 文件索引），用于重启后确认仍是同一个目录。</summary>
        internal string IdentityText => disk.IdentityText;

        internal void Revoke()
        {
            lock (_sync)
            {
                _revoked = true;
                _drafts.Clear();
                _observed.Clear();
            }
        }

        internal (WorkspaceDraft[] Drafts, WorkspaceItem[] Files) Snapshot()
        {
            lock (_sync) return (_drafts.Values.Where(draft => !_batchDraftIds.Contains(draft.Id)).ToArray(),
                _files.Values.Reverse().ToArray());
        }

        /// <summary>
        /// 工具入口：文件写入先返回草稿并暂停等待确认；没有确认界面时只返回草稿，不产生副作用。
        /// </summary>
        internal async Task<string> ExecuteAsync(AssistantToolCall call, CancellationToken ct)
        {
            try
            {
                if (call.Name == VerifyTool) return await VerifyProjectAsync(call.Arguments, ct).ConfigureAwait(false);
                var result = call.Name is OfficeReadTool or OfficeEditTool or OfficeCreatePresentationTool
                    ? await Task.Run(() => ExecuteOfficeAsync(call, ct), ct).ConfigureAwait(false)
                    : await Task.Run(() => Execute(call, ct), ct).ConfigureAwait(false);
                return result switch
                {
                    PendingReview pending => await ConfirmAsync(pending, call.Name, ct).ConfigureAwait(false),
                    AssistantApproval { Batch: { } batch } review => await ConfirmBatchAsync(review, batch, ct).ConfigureAwait(false),
                    _ => JsonSerializer.Serialize(result)
                };
            }
            catch (WorkspaceException ex) { return Error(ex.Message); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
            {
                return Error("工作区工具参数无效。");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Error("无法访问工作区中的文件或目录。");
            }
        }

        private async Task<string> ConfirmAsync(PendingReview pending, string tool, CancellationToken ct)
        {
            if (approve == null) return JsonSerializer.Serialize(pending.ToWire());
            bool approved;
            try { approved = await approve(pending.Approval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { Discard(pending.DraftId); throw; }
            if (!approved)
            {
                Discard(pending.DraftId);
                return JsonSerializer.Serialize(new
                {
                    status = "rejected", path = pending.Path,
                    message = "用户拒绝了这次修改，文件没有写入。不要重复提交同一修改；先说明打算改什么，再询问用户希望怎么调整。"
                });
            }
            string saved;
            try
            {
                if (pending.Approval.SaveAsPath is { } destination && pending.Approval.CanSaveAs)
                {
                    var relative = showAbsolutePaths ? WorkspaceDisk.Normalize(Path.GetRelativePath(Root, pending.Path)) : pending.Path;
                    saved = SaveAs(relative, pending.DraftId, destination, ct);
                    return JsonSerializer.Serialize(new { status = "saved", path = pending.Path, output_path = saved,
                        message = "用户已确认，文件已另存为 " + saved });
                }
                if (tool == PluginConfigEditTool) EnsurePluginSettingsEditable();
                saved = Apply(pending.DraftId, ct, verifyOutput: tool == PluginConfigEditTool);
            }
            catch (WorkspaceConflictException ex) when (pending.Approval.CanSaveAs)
            {
                if (showAbsolutePaths) Discard(pending.DraftId);
                return JsonSerializer.Serialize(new { status = "conflict", path = pending.Path,
                    message = ex.Message + (showAbsolutePaths ? " 请指定新路径再提交。" : " 草稿仍在工作区，可以预览后另存为新文件。") });
            }
            catch (OperationCanceledException) { Discard(pending.DraftId); throw; }
            catch (IOException) when (showAbsolutePaths) { Discard(pending.DraftId); throw; }
            catch (IOException) when (tool is OfficeCreatePresentationTool or PluginConfigEditTool) { Discard(pending.DraftId); throw; }
            if (tool == PluginConfigEditTool)
                return JsonSerializer.Serialize(new
                {
                    status = "ok", path = saved, message = "插件配置已保存并回读核验。",
                    change = new AssistantClassIslandChange(pending.Approval.Title, "设置已写入本机配置。按插件说明重新加载后可核对界面。",
                        pending.Approval.BeforeText, pending.Approval.AfterText!, disk.ToAbsolute(saved))
                }, AgentWireMessage.Json);
            if (tool == OfficeCreatePresentationTool)
                return JsonSerializer.Serialize(new
                {
                    status = "saved", path = ModelPath(saved), output_path = pending.Approval.Path,
                    message = "用户已确认，PowerPoint 演示文稿已保存。"
                });
            return JsonSerializer.Serialize(new
            {
                status = "saved", path = ModelPath(saved), output_path = disk.ToAbsolute(saved),
                message = "用户已确认，修改已经写入该文件。"
            });
        }

        private object Execute(AssistantToolCall call, CancellationToken ct)
        {
            CheckAccess(ct);
            using var document = JsonDocument.Parse(call.Arguments);
            var args = document.RootElement;
            var result = call.Name switch
            {
                SearchTool => SearchForModel(args, ct),
                ReadTool => ReadForModel(Required(args, "path"), Integer(args, "start_line", 1),
                    Integer(args, "line_count", 0), ct),
                CreateTool => Propose(Required(args, "path"), null, Required(args, "content"), ct),
                EditTool => Propose(Required(args, "path"), Required(args, "old_text"), Required(args, "new_text"), ct),
                PluginConfigEditTool => ProposePluginSetting(args, ct),
                BatchTool => ProposeBatch(args.TryGetProperty("changes", out var changes) ? changes : default, ct),
                _ => throw new WorkspaceException("工作区工具不可用。")
            };
            CheckAccess(ct);
            return result;
        }

        private object SearchForModel(JsonElement args, CancellationToken ct)
        {
            string Optional(string name, string fallback = "") => args.TryGetProperty(name, out _)
                ? Required(args, name) : fallback;
            long? Size(string name) => args.TryGetProperty(name, out var value) ? value.GetInt64() : null;
            var extensions = args.TryGetProperty("extensions", out var values)
                ? values.EnumerateArray().Select(value => value.GetString() ?? "").ToArray() : null;
            var found = Find(new WorkspaceSearch(Required(args, "query"), Required(args, "mode"), Optional("directory"),
                extensions, Optional("modified_from"), Optional("modified_to"), Size("min_bytes"), Size("max_bytes"),
                Optional("sort", "path")), ct);
            return new { status = "ok", results = found.Items.Select(item => item with { Path = ModelPath(item.Path) }), truncated = found.Truncated, skipped = found.Skipped };
        }

        internal WorkspaceSearchResult Find(WorkspaceSearch search, CancellationToken ct)
        {
            CheckAccess(ct);
            if (search.Query.Length > 256 || search.Mode is not ("name" or "text") ||
                (search.Mode == "text" && string.IsNullOrWhiteSpace(search.Query)) || search.Sort is not ("path" or "newest"))
                throw new WorkspaceException("请输入有效搜索词和排序方式。正文搜索需要 1 至 256 个字符。");
            var from = SearchDate(search.From);
            var to = SearchDate(search.To);
            if (from > to || search.MinBytes < 0 || search.MaxBytes < 0 || search.MinBytes > search.MaxBytes)
                throw new WorkspaceException("日期或文件大小范围无效。");
            var extensions = (search.Extensions ?? []).Select(value => "." + value.Trim().TrimStart('.'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (extensions.Any(ext => ext.Length < 2 || ext.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new WorkspaceException("请填写有效的文件后缀，例如 .md 或 .csv。");
            var start = WorkspaceDisk.Normalize(search.Directory, allowRoot: true);
            var results = new List<WorkspaceItem>();
            var pending = new Stack<string>();
            pending.Push(start);
            var entries = 0;
            long contentBytes = 0;
            var skipped = 0;
            var truncated = false;
            while (pending.Count > 0 && !truncated)
            {
                var current = pending.Pop();
                try
                {
                    CheckAccess(ct);
                    using (disk.Pin(current, isDirectory: true))
                    {
                        foreach (var item in new DirectoryInfo(disk.ToAbsolute(current)).EnumerateFileSystemInfos())
                        {
                            CheckAccess(ct);
                            if (++entries > EntryBudget)
                            {
                                truncated = true;
                                break;
                            }
                            if (WorkspaceDisk.IsProtected(item.Name)
                                || item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                            string path;
                            try
                            {
                                path = WorkspaceDisk.Normalize(current.Length == 0 ? item.Name : current + "/" + item.Name);
                            }
                            catch (WorkspaceException) { skipped++; continue; }
                            if (item is DirectoryInfo) { pending.Push(path); continue; }
                            if (item is not FileInfo file) continue;
                            if (extensions.Count > 0 && !extensions.Contains(file.Extension)) continue;
                            if (search.Mode == "name" && !file.Name.Contains(search.Query, StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                var length = file.Length;
                                var modified = file.LastWriteTime;
                                var date = DateOnly.FromDateTime(modified);
                                if (length < search.MinBytes || length > search.MaxBytes || date < from || date > to) continue;
                                if (search.Mode == "name")
                                {
                                    disk.ValidateFile(path);
                                    results.Add(new WorkspaceItem(path, SizeBytes: length, ModifiedAt: modified));
                                    continue;
                                }
                                if (length > ContentBudget - contentBytes) { skipped++; continue; }
                                var snapshot = disk.Read(path, ct) ?? throw WorkspaceDisk.Conflict();
                                contentBytes += snapshot.Version.Length;
                                using var reader = new StringReader(snapshot.Text);
                                for (var line = 1; reader.ReadLine() is { } text; line++)
                                {
                                    var index = text.IndexOf(search.Query, StringComparison.OrdinalIgnoreCase);
                                    if (index < 0) continue;
                                    var snippetStart = Math.Max(0, index - 60);
                                    results.Add(new WorkspaceItem(path, line,
                                        text.Substring(snippetStart, Math.Min(320, text.Length - snippetStart)),
                                        SizeBytes: snapshot.Version.Length, ModifiedAt: modified));
                                    break;
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
                        }
                    }
                }
                catch (Exception ex) when (current != start && (ex is IOException or UnauthorizedAccessException))
                {
                    skipped++;
                }
            }
            var ordered = search.Sort == "newest"
                ? results.OrderByDescending(file => file.ModifiedAt).ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                : results.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase);
            var shown = ordered.Take(SearchLimit).ToArray();
            lock (_sync)
            {
                CheckAccess(ct);
                foreach (var item in shown) Remember(item);
            }
            return new(shown, truncated || results.Count > SearchLimit, skipped);
        }

        private static DateOnly? SearchDate(string text) => text.Length == 0 ? null
            : DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
            : throw new WorkspaceException("日期格式为 YYYY-MM-DD。");

        private object ReadForModel(string path, int first, int count, CancellationToken ct)
        {
            if (first < 1) throw new WorkspaceException("请选择有效行号。");
            path = WorkspaceDisk.Normalize(path);
            var snapshot = disk.Read(path, ct) ?? throw WorkspaceDisk.Conflict();
            var lines = new List<object>();
            var lineNumber = 0;
            var readToEnd = count <= 0;
            using (var reader = new StringReader(snapshot.Text))
            {
                while (reader.ReadLine() is { } text)
                {
                    ct.ThrowIfCancellationRequested();
                    lineNumber++;
                    if (lineNumber >= first && (readToEnd || lines.Count < count))
                        lines.Add(new { line = lineNumber, text });
                }
            }
            lock (_sync)
            {
                if (_observed.Count >= RetainedFiles && !_observed.ContainsKey(path))
                    _observed.Remove(_observed.Keys.First());
                _observed[path] = new Observation(snapshot.Version, snapshot.Digest);
                Remember(new WorkspaceItem(path, first));
            }
            int? nextLine = !readToEnd && first + lines.Count <= lineNumber ? first + lines.Count : null;
            return new
            {
                status = "ok", path = ModelPath(path), lines, totalLines = lineNumber, nextLine, partialLine = false
            };
        }

        private object Propose(string path, string? oldText, string replacement, CancellationToken ct)
        {
            var draft = PrepareDraft(path, oldText, replacement, ct);
            var approval = new AssistantApproval("file",
                (draft.Expected == null ? "新建文件" : "修改文件") + " · " + draft.Path,
                DescribeChange(draft.Expected?.Text, draft.After), disk.ToAbsolute(draft.Path))
            {
                BeforeText = draft.Expected?.Text,
                AfterText = draft.After,
                CanSaveAs = draft.Expected == null
            };
            return Review(draft, approval, ct);
        }

        private WorkspaceDraft PrepareDraft(string path, string? oldText, string replacement, CancellationToken ct)
        {
            path = WorkspaceDisk.Normalize(path);
            if (oldText == null && Path.GetExtension(path).Equals(".pptx", StringComparison.OrdinalIgnoreCase))
                throw new WorkspaceException("请使用 workspace_office_create_pptx 生成 PowerPoint 演示文稿。");
            using var parents = disk.Pin(path);
            var current = oldText == null ? null : disk.Read(path, ct, allowMissing: true);
            string text;
            if (oldText == null)
            {
                text = replacement;
            }
            else
            {
                Observation? seen;
                lock (_sync) _observed.TryGetValue(path, out seen);
                if (seen == null) throw new WorkspaceException("请先通过工作区读取目标文件，再提出修改。");
                if (current == null || seen.Version != current.Version || seen.Digest != current.Digest)
                    throw WorkspaceDisk.Conflict();
                var newline = current.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                var oldNormalized = oldText.ReplaceLineEndings(newline);
                var newNormalized = replacement.ReplaceLineEndings(newline);
                var index = oldNormalized.Length == 0
                    ? -1
                    : current.Text.IndexOf(oldNormalized, StringComparison.Ordinal);
                if (index < 0 || current.Text.IndexOf(oldNormalized, index + 1, StringComparison.Ordinal) >= 0)
                    throw new WorkspaceException("原文必须在文件中精确匹配一次。请重新读取并提供唯一的原文片段。");
                if (oldNormalized == newNormalized) throw new WorkspaceException("草稿与原文相同。");
                text = string.Concat(current.Text.AsSpan(0, index), newNormalized,
                    current.Text.AsSpan(index + oldNormalized.Length));
            }
            WorkspaceDisk.ValidateText(text, current?.Bom ?? false);
            if (oldText == null) ValidateDeliveryFormat(path, text);
            return new WorkspaceDraft(Guid.NewGuid(), path, current, text);
        }

        private PendingReview ProposePluginSetting(JsonElement args, CancellationToken ct)
        {
            EnsurePluginSettingsEditable();
            var pluginId = Required(args, "plugin_id");
            if (AssistantAiIslandSettingsTool.IsAiIsland(pluginId))
                throw new WorkspaceException("请用 aiisland_settings 修改 AIIsland 设置，以便保存后同步运行状态。");
            var (pluginName, directory) = (resolvePluginRoot ?? AssistantPluginLookup.ResolveConfigRoot)(pluginId);
            if (!string.Equals(Root, Path.TrimEndingDirectorySeparator(directory), StringComparison.OrdinalIgnoreCase))
                throw new WorkspaceException(
                    "当前会话工作区不是该插件的配置目录。请先调用 " + PluginConfigOpenTool
                    + " 申请切换，或让用户在输入框上方选择该目录。");
            var path = WorkspaceDisk.Normalize(Required(args, "path"));
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is not (".json" or ".yaml" or ".yml" or ".toml" or ".ini" or ".cfg" or ".xml"))
                throw new WorkspaceException("此工具仅适用于已确认格式的文本配置文件。请使用插件自己的设置或导入入口处理其他文件。");
            var previous = Required(args, "old_text");
            var proposed = Required(args, "new_text");
            var draft = PrepareDraft(path, previous, proposed, ct);
            try
            {
                if (extension == ".json")
                {
                    using var parsed = JsonDocument.Parse(draft.After);
                }
                if (extension == ".xml") System.Xml.Linq.XDocument.Parse(draft.After);
            }
            catch (Exception ex) when (ex is JsonException or System.Xml.XmlException)
            { throw new WorkspaceException("改动后配置文件语法无效，请重新生成草稿。", ex); }
            var approval = new AssistantApproval("file", $"{pluginName} · {path}", "更改经过确认后写入插件配置文件。部分插件需要重新加载。",
                disk.ToAbsolute(path)) { BeforeText = previous, AfterText = proposed.Length == 0 ? "（删除所选片段）" :
                    string.IsNullOrWhiteSpace(proposed) ? "（空白字符）" : proposed };
            return Review(draft, approval, ct);
        }

        private static void EnsurePluginSettingsEditable()
        {
            try { ClassIslandHostSettings.EnsureEditable(); }
            catch (InvalidOperationException ex) { throw new WorkspaceException(ex.Message, ex); }
        }

        private PendingReview Review(WorkspaceDraft draft, AssistantApproval approval, CancellationToken ct)
        {
            lock (_sync)
            {
                CheckAccess(ct);
                if (_drafts.Count >= DraftLimit) throw new WorkspaceException("请先处理工作区中已有的待确认草稿。");
                _drafts.Add(draft.Id, draft);
            }
            return new PendingReview(draft.Id, ModelPath(draft.Path), approval);
        }

        private static string DescribeChange(string? before, string after)
        {
            var source = before ?? "";
            var beforeLines = LineCount(source);
            var afterLines = LineCount(after);
            var delta = afterLines - beforeLines;
            var summary = $"{beforeLines} → {afterLines} 行（{(delta >= 0 ? "+" : "")}{delta}）";
            var changed = FirstChangedLine(source, after);
            return changed.Length == 0 ? summary : summary + "\n" + changed;
        }

        private static int LineCount(string text)
            => text.Length == 0 ? 0 : text.ReplaceLineEndings("\n").Split('\n').Length;

        private static string FirstChangedLine(string before, string after)
        {
            var oldLines = before.ReplaceLineEndings("\n").Split('\n');
            var newLines = after.ReplaceLineEndings("\n").Split('\n');
            var index = 0;
            while (index < oldLines.Length && index < newLines.Length && oldLines[index] == newLines[index]) index++;
            if (index >= newLines.Length) return "";
            var text = newLines[index].Trim();
            if (text.Length == 0) return $"第 {index + 1} 行（空行）";
            return $"第 {index + 1} 行：{(text.Length <= 90 ? text : text[..90] + "…")}";
        }

        internal string Apply(Guid id, CancellationToken ct, bool verifyOutput = false)
        {
            lock (_sync)
            {
                CheckAccess(ct);
                if (_batchDraftIds.Contains(id)) throw new WorkspaceException("请在批量审核窗口选择这个文件。");
                if (!_drafts.TryGetValue(id, out var draft)) throw new WorkspaceException("草稿已处理或工作区已切换。");
                if (draft.OfficeBytes is { } bytes)
                    disk.SaveBinary(draft.Path, draft.Expected, bytes, ct);
                else
                    disk.Save(draft.Path, draft.Expected, draft.After, ct);
                _drafts.Remove(id);
                _observed.Remove(draft.Path);
                if (verifyOutput && disk.Read(draft.Path, CancellationToken.None)?.Text != draft.After)
                    throw new WorkspaceException("配置已尝试写入，回读结果与预览不一致，请重新读取文件。");
                Remember(new WorkspaceItem(draft.Path, null, null, Saved: true));
                return draft.Path;
            }
        }

        internal void Discard(Guid id)
        {
            lock (_sync) _drafts.Remove(id);
        }

        internal string Preview(string path, CancellationToken ct)
        {
            CheckAccess(ct);
            return disk.Read(path, ct)?.Text ?? throw WorkspaceDisk.Conflict();
        }

        internal string FilePath(string path, CancellationToken ct)
        {
            CheckAccess(ct);
            disk.ValidateFile(path);
            return disk.ToAbsolute(path);
        }

        private void Remember(WorkspaceItem file)
        {
            if (_files.Remove(file.Path, out var existing))
                file = file with { Saved = existing.Saved || file.Saved, SizeBytes = file.SizeBytes ?? existing.SizeBytes,
                    ModifiedAt = file.ModifiedAt ?? existing.ModifiedAt };
            if (_files.Count >= RetainedFiles) _files.Remove(_files.Keys.First());
            _files.Add(file.Path, file);
        }

        private void CheckAccess(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_revoked) throw new WorkspaceException("该会话的工作区权限已撤销。");
        }

        private static string Required(JsonElement args, string name)
        {
            if (!args.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
                throw new WorkspaceException("缺少参数 " + name + "。");
            return value.GetString()!;
        }

        private static int Integer(JsonElement args, string name, int fallback)
        {
            if (!args.TryGetProperty(name, out var value)) return fallback;
            if (!value.TryGetInt32(out var parsed))
                throw new WorkspaceException("参数 " + name + " 必须为整数。");
            return parsed;
        }

        private static string Error(string message)
            => JsonSerializer.Serialize(new { status = "error", message });
    }
}
