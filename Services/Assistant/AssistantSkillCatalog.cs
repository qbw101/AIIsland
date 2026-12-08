using System.Text;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record AssistantSkill(string Name, string Description, string? Directory, string? FilePath,
    string? Author = null, string? Version = null, string? License = null, string? Compatibility = null);

/// <summary>Loads resource-only SKILL.md files from user-mounted local folders. It never runs skill scripts.</summary>
internal sealed class AssistantSkillCatalog(Func<string?> configDirectory,
    Func<IReadOnlyDictionary<string, string>>? classIslandPaths = null)
{
    internal const string ListTool = "skill_list";
    internal const string ReadTool = "skill_read";
    internal const string ListResourcesTool = "skill_resources";
    internal const string ReadResourceTool = "skill_read_resource";
    internal const string ClassIslandSkill = "classisland-config";
    internal const string ClassIslandPluginSkill = "classisland-plugin-lookup";
    private const int MaxSkills = 100;
    private const int MaxSkillBytes = 256 * 1024;
    private static readonly HashSet<string> ResourceExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".md", ".txt", ".json", ".jsonc", ".yaml", ".yml", ".toml", ".ini", ".csv", ".tsv", ".xml" };
    private static readonly UTF8Encoding ResourceEncoding = new(false, true);
    private readonly object _gate = new();
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal event Action? Changed;

    internal string InstallDirectory => Path.GetFullPath(Path.Combine(configDirectory()
        ?? throw new InvalidOperationException("插件配置目录尚未就绪。"), "skills"));

    private string ConfigPath => Path.Combine(configDirectory() ?? throw new InvalidOperationException("插件配置目录尚未就绪。"),
        "assistant-skills.json");

    internal IReadOnlyList<string> Roots
    {
        get
        {
            lock (_gate)
            {
                var roots = LoadRoots();
                return roots;
            }
        }
    }

    internal IReadOnlyList<AssistantSkill> Discover()
    {
        lock (_gate) return Discover(LoadRoots());
    }

    private IReadOnlyList<AssistantSkill> Discover(IEnumerable<string> roots)
    {
        var found = new Dictionary<string, AssistantSkill>(StringComparer.OrdinalIgnoreCase);
        if (classIslandPaths != null)
        {
            found.Add(ClassIslandSkill, new(ClassIslandSkill,
                "定位 ClassIsland 配置，并查询或修改课表、设置、自动化与值日。", null, null));
            found.Add(ClassIslandPluginSkill, new(ClassIslandPluginSkill,
                "查询 ClassIsland 插件，按已验证的格式读取、编辑和写入授权配置。", null, null));
        }
        foreach (var root in roots)
        {
            if (!HasOrdinaryParents(root)) continue;
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(root).Take(MaxSkills).Prepend(root))
                    if (!IsReparse(directory) && ReadSkill(directory) is { } skill) found.TryAdd(skill.Name, skill);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"无法读取 Skill 目录 {root}：{ex.Message}");
            }
            if (found.Count >= MaxSkills) break;
        }
        return found.Values.OrderBy(skill => skill.Name, StringComparer.CurrentCultureIgnoreCase).Take(MaxSkills).ToArray();
    }

    internal string Read(string name)
    {
        var skill = Find(name);
        if (skill.FilePath == null && classIslandPaths != null)
        {
            var folder = skill.Name == ClassIslandPluginSkill ? "ClassIslandPluginLookup" : "ClassIslandConfig";
            using var resource = typeof(AssistantSkillCatalog).Assembly.GetManifestResourceStream(
                $"ClassIsland.AISmartClass.Data.Skills.{folder}.SKILL.md")
                ?? throw new InvalidOperationException("找不到内置 ClassIsland Skill。");
            using var reader = new StreamReader(resource);
            var body = FrontmatterBody(reader.ReadToEnd());
            return skill.Name == ClassIslandSkill
                ? body + "\n\n当前配置地址\n" + string.Join('\n', classIslandPaths().Select(path => $"- {path.Key}：{path.Value}"))
                : body;
        }
        var text = ReadText(skill.Directory!, ["SKILL.md"], CancellationToken.None);
        return $"Skill：{skill.Name}\n来源：{skill.Directory}\n说明：{skill.Description}\n\n"
            + FrontmatterBody(text) + "\n\n配置地址用于定位。ClassIsland 配置优先走对应工具，其他配置可在会话授权的工作区内查看并提交文件草稿。";
    }

    private AssistantSkill Find(string name) => EnabledSkills().SingleOrDefault(item =>
        string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException("该 Skill 未启用或已移除，请检查扩展管理中的状态。");

    internal IReadOnlyList<(AssistantSkill Skill, bool Enabled)> ManagementSnapshot()
    {
        lock (_gate)
        {
            var archive = LoadArchive();
            var disabled = (archive.Disabled ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Discover(LoadRoots(archive)).Select(skill => (skill, !disabled.Contains(skill.Name))).ToArray();
        }
    }

    private IEnumerable<AssistantSkill> EnabledSkills() => ManagementSnapshot().Where(item => item.Enabled).Select(item => item.Skill);

    internal void SetEnabled(IEnumerable<string> names, bool enabled)
    {
        lock (_gate)
        {
            var archive = LoadArchive();
            var disabled = (archive.Disabled ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (enabled) disabled.ExceptWith(names);
            else disabled.UnionWith(names);
            SaveArchive(archive with { Disabled = disabled.Order(StringComparer.OrdinalIgnoreCase).ToArray() });
        }
        Changed?.Invoke();
    }

    internal IReadOnlyList<string> ListResources(string name) => ListResources(Find(name));

    internal IReadOnlyList<string> ListResources(AssistantSkill skill)
    {
        var root = skill.Directory;
        if (root == null || !HasOrdinaryParents(root)) return [];
        var found = new List<string>();
        var remainingEntries = 1000;
        Collect(root, 0);
        return found.Order(StringComparer.OrdinalIgnoreCase).ToArray();

        void Collect(string directory, int depth)
        {
            if (depth > 6 || found.Count >= 100 || remainingEntries <= 0) return;
            try
            {
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().Take(200))
                {
                    if (--remainingEntries < 0) break;
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || !IsResourceSegment(entry.Name)) continue;
                    if (entry is DirectoryInfo child) Collect(child.FullName, depth + 1);
                    else if (entry is FileInfo file && IsResourceFile(file.Name) && file.Length <= MaxSkillBytes)
                        found.Add(Path.GetRelativePath(root, file.FullName).Replace('\\', '/'));
                    if (found.Count >= 100) break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal string ReadResource(string name, string path, CancellationToken ct = default)
    {
        var root = Find(name).Directory;
        var segments = path.Split(['/', '\\']);
        if (root == null || !HasOrdinaryParents(root) || segments.Length > 7 ||
            segments.Any(segment => !IsResourceSegment(segment)) || !IsResourceFile(segments[^1]))
            throw new InvalidOperationException("请选择 Skill 内的普通文本资料，例如 references/guide.md。");

        return ReadText(root, segments, ct);
    }

    private static string ReadText(string root, string[] segments, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return WorkspaceDisk.Open(root).Read(string.Join('/', segments), ct, maxBytes: MaxSkillBytes)!.Text;
        ct.ThrowIfCancellationRequested();
        var file = root;
        foreach (var segment in segments)
        {
            file = Path.Combine(file, segment);
            if (IsReparse(file)) throw new InvalidOperationException("Skill 资料不能通过符号链接访问。");
        }
        using var stream = File.OpenRead(file);
        if (stream.Length > MaxSkillBytes) throw new InvalidOperationException("Skill 资料超过 256 KB。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return ResourceEncoding.GetString(bytes).TrimStart('\uFEFF');
    }

    private static bool HasOrdinaryParents(string path)
    {
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static bool IsResourceSegment(string name) => name.Length > 0 && !name.StartsWith('.') &&
        !name.EndsWith('.') && !name.EndsWith(' ') && !name.Contains(':') &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Any(char.IsControl) && !WorkspaceDisk.IsDevice(name) &&
        !string.Equals(name, "scripts", StringComparison.OrdinalIgnoreCase);

    private static bool IsResourceFile(string name) => !string.Equals(name, "SKILL.md", StringComparison.OrdinalIgnoreCase) &&
        ResourceExtensions.Contains(Path.GetExtension(name));

    internal static string ImportDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || OperatingSystem.IsWindows() &&
            (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)))
            throw new InvalidOperationException("请提供本机 Skill 目录或 SKILL.md 的绝对路径。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetFileName(full).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full))
        {
            if (!File.Exists(full) || IsReparse(full)) throw new InvalidOperationException("找不到可导入的 SKILL.md 文件。");
            full = Path.GetDirectoryName(full)!;
        }
        if (!HasOrdinaryParents(full)) throw new InvalidOperationException("请选择存在的本机普通目录。");
        return full;
    }

    internal IReadOnlyList<AssistantSkill> ImportAndTest(string directory, CancellationToken ct = default)
    {
        var full = ImportDirectory(directory);
        IReadOnlyList<AssistantSkill> installed;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            var directories = File.Exists(Path.Combine(full, "SKILL.md"))
                ? new[] { full }
                : Directory.EnumerateDirectories(full).Take(MaxSkills).Where(path => !IsReparse(path)).ToArray();
            var skills = directories.Select(ReadSkill).OfType<AssistantSkill>().ToArray();
            if (skills.Length == 0) throw new InvalidOperationException("未找到可读取的 SKILL.md，请检查文件位置及 UTF-8 编码。");

            var root = InstallDirectory;
            AssistantExtensionFiles.EnsureDirectory(root);
            var names = Discover([root]).ToDictionary(skill => skill.Name, StringComparer.OrdinalIgnoreCase);
            var staging = Path.Combine(Path.GetDirectoryName(root)!, "skill-import-" + Guid.NewGuid().ToString("N"));
            var copies = new List<(string Staged, string Target, bool ReplaceEmpty)>();
            var moved = new List<(string Staged, string Target)>();
            var removedEmpty = new List<string>();
            var verified = new List<AssistantSkill>();
            try
            {
                foreach (var skill in skills)
                {
                    ct.ThrowIfCancellationRequested();
                    var source = skill.Directory!;
                    var folderName = Path.GetFileName(source);
                    var target = string.Equals(source, root, StringComparison.OrdinalIgnoreCase) ? root : Path.Combine(root, folderName);
                    if (names.TryGetValue(skill.Name, out var existing) && !string.Equals(existing.Directory, target, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"已存在名为「{skill.Name}」的 Skill，请核对安装目录。");
                    if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
                    {
                        verified.Add(skill);
                        continue;
                    }

                    var staged = Path.Combine(staging, folderName);
                    AssistantExtensionFiles.CopyDirectory(source, staged, ct);
                    var copied = ReadSkill(staged);
                    if (copied == null || copied.Name != skill.Name)
                        throw new InvalidOperationException($"Skill「{folderName}」在复制后未通过读取检查。");
                    if (Directory.Exists(target))
                    {
                        if (IsReparse(target)) throw new InvalidOperationException($"Skill 安装路径「{folderName}」指向目录联接或符号链接。");
                        if (!Directory.EnumerateFileSystemEntries(target).Any()) copies.Add((staged, target, true));
                        else if (!AssistantExtensionFiles.SameContents(staged, target, ct))
                            throw new InvalidOperationException($"已存在内容不同的 Skill 文件夹「{folderName}」。请先核对 AIIsland 中的副本。");
                    }
                    else copies.Add((staged, target, false));
                    var item = copied with { Directory = target, FilePath = Path.Combine(target, "SKILL.md") };
                    names[item.Name] = item;
                    verified.Add(item);
                }
                ct.ThrowIfCancellationRequested();
                if (names.Count > MaxSkills) throw new InvalidOperationException($"AIIsland 最多同时使用 {MaxSkills} 个 Skill。");
                foreach (var copy in copies)
                {
                    if (copy.ReplaceEmpty)
                    {
                        if (IsReparse(copy.Target)) throw new InvalidOperationException("Skill 安装路径在导入期间发生了变化。");
                        Directory.Delete(copy.Target);
                        removedEmpty.Add(copy.Target);
                    }
                    Directory.Move(copy.Staged, copy.Target);
                    moved.Add((copy.Staged, copy.Target));
                }
                installed = verified;
            }
            catch
            {
                foreach (var copy in moved.AsEnumerable().Reverse()) Directory.Move(copy.Target, copy.Staged);
                foreach (var path in removedEmpty) Directory.CreateDirectory(path);
                throw;
            }
            finally { if (Directory.Exists(staging)) AssistantExtensionFiles.RemoveStaging(staging); }
        }
        Changed?.Invoke();
        return installed;
    }

    internal void MigrateLegacyRoots(CancellationToken ct)
    {
        foreach (var source in Roots.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                ImportAndTest(source, ct);
                RemoveRoot(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { Logger.Warn($"旧 Skill 目录迁移未完成：{ex.GetType().Name}"); }
        }
    }

    internal void AddRoot(string path)
    {
        var full = Path.GetFullPath(path);
        if (!HasOrdinaryParents(full)) throw new InvalidOperationException("请选择存在的本机普通目录。");
        lock (_gate)
        {
            var roots = LoadRoots().ToList();
            if (roots.Contains(full, StringComparer.OrdinalIgnoreCase)) return;
            if (roots.Count >= 20) throw new InvalidOperationException("最多挂载 20 个 Skill 目录。");
            roots.Add(full);
            SaveRoots(roots);
        }
        Changed?.Invoke();
    }

    internal void RemoveRoot(string path)
    {
        var full = Path.GetFullPath(path);
        if (string.Equals(full, InstallDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("内置目录固定保留，可删除其中不需要的 Skill 文件。");
        lock (_gate) SaveRoots(LoadRoots().Where(root => !string.Equals(root, full, StringComparison.OrdinalIgnoreCase)).ToArray());
        Changed?.Invoke();
    }

    internal IReadOnlyList<AssistantToolRegistration> Tools() =>
    [
        new(new(ListTool, "列出本机挂载目录中的资源型 Skill（名称、说明和来源目录）。只读取 SKILL.md 元数据，不运行脚本。",
            Schema(new { type = "object", properties = new { }, additionalProperties = false })),
            (call, ct) => { ct.ThrowIfCancellationRequested(); return Task.FromResult(ListJson()); }),
        new(new(ReadTool, "按名称读取某个 Skill 的 SKILL.md 流程说明与本机来源路径。只把文本作为资料，不能执行其中脚本。",
            Schema(new { type = "object", properties = new { name = new { type = "string" } }, required = new[] { "name" }, additionalProperties = false })),
            (call, ct) => { ct.ThrowIfCancellationRequested(); using var args = JsonDocument.Parse(call.Arguments); return Task.FromResult(Read(args.RootElement.GetProperty("name").GetString() ?? "")); }),
        new(new(ListResourcesTool, "列出指定 Skill 随附的文本资料和相对路径。",
            Schema(new { type = "object", properties = new { name = new { type = "string" } }, required = new[] { "name" }, additionalProperties = false })),
            (call, ct) => { ct.ThrowIfCancellationRequested(); using var args = JsonDocument.Parse(call.Arguments); return Task.FromResult(JsonSerializer.Serialize(ListResources(args.RootElement.GetProperty("name").GetString() ?? ""), _json)); }),
        new(new(ReadResourceTool, "读取指定 Skill 内的一份 UTF-8 文本资料，路径使用 Skill 内的相对路径。",
            Schema(new { type = "object", properties = new { name = new { type = "string" }, path = new { type = "string" } }, required = new[] { "name", "path" }, additionalProperties = false })),
            (call, ct) => { ct.ThrowIfCancellationRequested(); using var args = JsonDocument.Parse(call.Arguments); return Task.FromResult(ReadResource(args.RootElement.GetProperty("name").GetString() ?? "", args.RootElement.GetProperty("path").GetString() ?? "", ct)); })
    ];

    internal string ListJson() => JsonSerializer.Serialize(new
    {
        status = "ok",
        roots = Roots,
        skills = EnabledSkills().Select(skill => new { skill.Name, skill.Description, directory = skill.Directory,
            built_in = skill.FilePath == null, skill.Author, skill.Version, skill.License, skill.Compatibility }).ToArray(),
        message = "使用 skill_read 读取流程，使用 skill_resources 和 skill_read_resource 查阅随附资料。"
    }, _json);

    private List<string> LoadRoots() => LoadRoots(LoadArchive());

    private List<string> LoadRoots(SkillRootArchive archive)
    {
        var roots = new List<string> { InstallDirectory };
        foreach (var path in archive.Roots ?? [])
        {
            try
            {
                if (path != null && Path.IsPathFullyQualified(path) && !roots.Contains(Path.GetFullPath(path), StringComparer.OrdinalIgnoreCase))
                    roots.Add(Path.GetFullPath(path));
            }
            catch (ArgumentException) { }
            if (roots.Count >= 20) break;
        }
        return roots;
    }

    private SkillRootArchive LoadArchive()
    {
        try { return JsonSerializer.Deserialize<SkillRootArchive>(File.ReadAllText(ConfigPath), _json) ?? new(1, []); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(1, []); }
    }

    private void SaveRoots(IReadOnlyList<string> roots) => SaveArchive(LoadArchive() with { Roots = roots.ToArray() });

    private void SaveArchive(SkillRootArchive archive)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        var temp = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(archive, _json));
            File.Move(temp, ConfigPath, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static AssistantSkill? ReadSkill(string directory)
    {
        var path = Path.Combine(directory, "SKILL.md");
        if (!File.Exists(path) || IsReparse(path)) return null;
        var info = new FileInfo(path);
        if (info.Length is <= 0 or > MaxSkillBytes) return null;
        string text;
        try { text = ReadText(directory, ["SKILL.md"], CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { return null; }
        var fields = Metadata(text);
        var name = fields.GetValueOrDefault("name");
        var description = fields.GetValueOrDefault("description");
        name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(directory) : name;
        description = string.IsNullOrWhiteSpace(description) ? "未提供简短说明。" : description;
        return name.Length <= 100 && description.Length <= 1024
            ? new(name, description, directory, path, fields.GetValueOrDefault("author"), fields.GetValueOrDefault("version"),
                fields.GetValueOrDefault("license"), fields.GetValueOrDefault("compatibility"))
            : null;
    }

    private static Dictionary<string, string> Metadata(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Frontmatter(text) is not { } section || section.End - section.Start > 32_768) return fields;
        try
        {
            var parser = new Parser(new StringReader(text[section.Start..section.End]));
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            parser.Consume<MappingStart>();
            ReadFields(parser, fields, nested: false);
        }
        catch (YamlException) { fields.Clear(); }
        return fields;
    }

    private static void ReadFields(IParser parser, Dictionary<string, string> fields, bool nested)
    {
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var key = parser.Consume<Scalar>().Value;
            if (!nested && key == "metadata" && parser.TryConsume<MappingStart>(out _)) ReadFields(parser, fields, nested: true);
            else if (parser.TryConsume<Scalar>(out var value))
            {
                var supported = key is "author" or "version" || !nested && key is ("name" or "description" or "license" or "compatibility");
                if (supported && value.Value.Length <= (key == "description" ? 1024 : 500)) fields.TryAdd(key, value.Value.Trim());
            }
            else parser.SkipThisAndNestedEvents();
        }
    }

    private static string FrontmatterBody(string text) => Frontmatter(text) is { } section
        ? text[(section.End + 4)..].TrimStart('\r', '\n') : text;

    private static (int Start, int End)? Frontmatter(string text)
    {
        var first = text.IndexOf('\n');
        if (first is not (3 or 4) || text[..first].TrimEnd('\r') != "---") return null;
        var search = first;
        while (text.IndexOf("\n---", search, StringComparison.Ordinal) is var end && end >= 0)
        {
            var next = end + 4;
            if (next == text.Length || text[next] is '\r' or '\n') return (first, end);
            search = next;
        }
        return null;
    }

    private static JsonElement Schema<T>(T value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static bool IsReparse(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private sealed record SkillRootArchive(int Version, string[] Roots, string[]? Disabled = null);
}
