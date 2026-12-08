using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class AssistantWorkspaceService
{
    internal sealed partial class Workspace
    {
        private (WorkspaceDisk Disk, string Path)? _lastDelivery;

        internal string? DeliveryPath()
        {
            lock (_sync) return _lastDelivery is { } delivery ? delivery.Disk.ToAbsolute(delivery.Path) : null;
        }

        internal string OpenDelivery(CancellationToken ct)
        {
            lock (_sync)
            {
                CheckAccess(ct);
                if (_lastDelivery is not { } delivery) throw new WorkspaceException("暂无另存为文件。");
                delivery.Disk.ValidateFile(delivery.Path);
                return delivery.Disk.ToAbsolute(delivery.Path);
            }
        }

        internal string SaveAs(string path, Guid? draftId, string absolute, CancellationToken ct)
        {
            if (!Path.IsPathFullyQualified(absolute)) throw new WorkspaceException("请选择本机保存位置。");
            var target = WorkspaceDisk.Normalize(Path.GetFileName(absolute));
            if (!Path.GetExtension(path).Equals(Path.GetExtension(target), StringComparison.OrdinalIgnoreCase))
                throw new WorkspaceException("请保留原文件后缀。");

            lock (_sync)
            {
                CheckAccess(ct);
                var destination = WorkspaceDisk.Open(Path.GetDirectoryName(absolute)!);
                if (draftId is { } id)
                {
                    if (_batchDraftIds.Contains(id) || !_drafts.TryGetValue(id, out var draft) || draft.Path != path)
                        throw new WorkspaceException("草稿已处理或工作区已切换。");
                    if (draft.OfficeBytes is { } bytes) destination.SaveBinary(target, null, bytes, ct);
                    else
                    {
                        ValidateDeliveryFormat(target, draft.After);
                        destination.Save(target, null, draft.After, ct, bom: draft.Expected?.Bom ?? false);
                    }
                    _drafts.Remove(id);
                }
                else
                {
                    destination.SaveBinary(target, null, disk.ReadBinary(path, ct).Data, ct);
                }
                _lastDelivery = (destination, target);
                return destination.ToAbsolute(target);
            }
        }

        private static void ValidateDeliveryFormat(string path, string text)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".json":
                    try { using var json = JsonDocument.Parse(text); }
                    catch (JsonException ex) { throw new WorkspaceException("生成内容不是有效的 JSON。", ex); }
                    break;
                case ".csv":
                    using (var parser = new TextFieldParser(new StringReader(text)))
                    {
                        parser.SetDelimiters(",");
                        parser.HasFieldsEnclosedInQuotes = true;
                        int? columns = null;
                        try
                        {
                            while (!parser.EndOfData && parser.ReadFields() is { } row)
                            {
                                columns ??= row.Length;
                                if (columns != row.Length) throw new WorkspaceException("CSV 各行的列数必须一致。");
                            }
                        }
                        catch (MalformedLineException ex) { throw new WorkspaceException("CSV 引号格式无效。", ex); }
                        if (columns == null) throw new WorkspaceException("CSV 至少需要一行内容。");
                    }
                    break;
            }
        }
    }
}
