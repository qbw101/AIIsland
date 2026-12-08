using System.Security.Cryptography;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal static class AssistantExtensionFiles
{
    internal static bool IsWithin(string root, string path)
    {
        // Relative paths also handle the case where both paths refer to the same folder.
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static void EnsureDirectory(string path)
    {
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
            if ((File.Exists(directory.FullName) || directory.Exists) && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("AIIsland 扩展目录不能使用符号链接或目录联接。");
        Directory.CreateDirectory(path);
    }

    internal static void CopyDirectory(string source, string target, CancellationToken ct)
    {
        if (IsWithin(source, target)) throw new InvalidOperationException("请选择独立的扩展文件夹，避免把 AIIsland 的配置目录一并导入。");
        var disk = OperatingSystem.IsWindows() ? WorkspaceDisk.Open(source) : null;
        Copy(source, target);

        void Copy(string current, string destination)
        {
            ct.ThrowIfCancellationRequested();
            using var pin = disk?.Pin(Path.GetRelativePath(source, current), isDirectory: true);
            Directory.CreateDirectory(destination);
            foreach (var entry in Entries(current))
            {
                ct.ThrowIfCancellationRequested();
                var output = Path.Combine(destination, entry.Name);
                if (entry is DirectoryInfo) Copy(entry.FullName, output);
                else
                {
                    using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
                    if (disk != null) disk.CopyTo(Path.GetRelativePath(source, entry.FullName), file, ct);
                    else
                    {
                        using var input = File.OpenRead(entry.FullName);
                        input.CopyTo(file);
                    }
                }
            }
        }
    }

    internal static bool SameContents(string left, string right, CancellationToken ct)
    {
        return Compare(left, right);

        bool Compare(string first, string second)
        {
            ct.ThrowIfCancellationRequested();
            var expected = Entries(first).ToArray();
            var actual = Entries(second).ToDictionary(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
            if (expected.Length != actual.Count) return false;
            foreach (var entry in expected)
            {
                if (!actual.TryGetValue(entry.Name, out var match)) return false;
                if (entry is DirectoryInfo && match is DirectoryInfo)
                {
                    if (!Compare(entry.FullName, match.FullName)) return false;
                }
                else if (entry is FileInfo file && match is FileInfo other && file.Length == other.Length)
                {
                    using var a = File.OpenRead(file.FullName);
                    using var b = File.OpenRead(other.FullName);
                    if (!SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b))) return false;
                }
                else return false;
            }
            return true;
        }
    }

    internal static void RemoveStaging(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Logger.Warn($"扩展导入临时目录清理未完成：{ex.GetType().Name}"); }
    }

    private static IEnumerable<FileSystemInfo> Entries(string path)
    {
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if (WorkspaceDisk.IsProtected(entry.Name)) continue;
            if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidOperationException($"扩展包含符号链接或特殊文件「{entry.Name}」。请选择普通文件组成的目录。");
            yield return entry;
        }
    }
}
