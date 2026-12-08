using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>按会话保存的工作区授权。目录身份用于确认重启后仍是同一个目录。</summary>
internal sealed record SavedWorkspace(Guid SessionId, string Path, string Identity);

/// <summary>
/// 把工作区授权写入插件配置目录，重启 ClassIsland 后按会话恢复。
/// 只保存路径和目录身份；读写失败不影响当前会话，也不会阻止撤销。
/// </summary>
internal sealed class AssistantWorkspaceStore(Func<string?> directory)
{
    private const int Version = 1;
    private const int Limit = 50;
    private readonly object _sync = new();
    private Dictionary<Guid, SavedWorkspace>? _items;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private string? FilePath
    {
        get
        {
            var root = directory();
            return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, "assistant-workspaces.json");
        }
    }

    internal IReadOnlyDictionary<Guid, SavedWorkspace> Items
    {
        get
        {
            lock (_sync) return Load();
        }
    }

    internal SavedWorkspace? Find(Guid sessionId)
    {
        lock (_sync) return Load().GetValueOrDefault(sessionId);
    }

    internal void Save(Guid sessionId, string path, string identity)
    {
        lock (_sync)
        {
            var items = Load();
            if (items.Count >= Limit && !items.ContainsKey(sessionId))
                items.Remove(items.Keys.First());
            items[sessionId] = new SavedWorkspace(sessionId, path, identity);
            Write(items);
        }
    }

    internal void Remove(Guid sessionId)
    {
        lock (_sync)
        {
            if (Load().Remove(sessionId)) Write(_items!);
        }
    }

    private Dictionary<Guid, SavedWorkspace> Load()
    {
        if (_items != null) return _items;
        _items = new Dictionary<Guid, SavedWorkspace>();
        var path = FilePath;
        if (path == null || !File.Exists(path)) return _items;
        try
        {
            var archive = JsonSerializer.Deserialize<Archive>(File.ReadAllText(path), Json);
            if (archive is not { Version: Version, Items: { } items }) return _items;
            foreach (var item in items.Take(Limit))
            {
                if (item == null || item.SessionId == Guid.Empty || string.IsNullOrWhiteSpace(item.Path)
                    || string.IsNullOrWhiteSpace(item.Identity)) continue;
                _items[item.SessionId] = item;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            // 授权文件损坏时按“没有授权”处理，用户重新选择一次即可。
            _items.Clear();
        }
        return _items;
    }

    private void Write(IReadOnlyDictionary<Guid, SavedWorkspace> items)
    {
        var path = FilePath;
        if (path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var archive = new Archive(Version, items.Values.ToArray());
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(archive, Json));
            File.Move(temporary, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 保存失败只影响下次启动的恢复，当前会话继续可用。
        }
    }

    private sealed record Archive(int Version, SavedWorkspace[] Items);
}
