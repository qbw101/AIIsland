using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed class WorkspaceDisk
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly FileIdentity _identity;

    private WorkspaceDisk(string root, FileIdentity identity) => (Root, _identity) = (root, identity);

    internal string Root { get; }

    /// <summary>目录身份（卷序列号 + 文件索引），用于重启后确认仍是同一个目录。</summary>
    internal string IdentityText => $"{_identity.Volume}:{_identity.Index}";

    internal static bool TryParseIdentity(string? text, out FileIdentity identity)
    {
        identity = default;
        var parts = (text ?? "").Split(':');
        return parts.Length == 2 && uint.TryParse(parts[0], out var volume) && ulong.TryParse(parts[1], out var index)
               && (identity = new FileIdentity(volume, index)) != default;
    }

    internal static WorkspaceDisk Open(string path, bool allowDriveRoot = false)
    {
        if (!OperatingSystem.IsWindows()) throw new WorkspaceException("工作区目前仅支持 Windows。");
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new WorkspaceException("请选择本机磁盘上的目录。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || (!allowDriveRoot && root.Length <= drive.Name.Length))
            throw new WorkspaceException("请选择本机磁盘上的具体目录。");
        using var handles = PinDirectories(root);
        return new(root, GetInfo(handles.Leaf).Identity);
    }

    internal static string Normalize(string path, bool allowRoot = false)
    {
        if (allowRoot && path is "" or ".") return "";
        if (path.Length is 0 or > 1024 || Path.IsPathRooted(path)) throw InvalidPath();
        var segments = path.Split(['/', '\\']);
        foreach (var part in segments)
        {
            if (part.Length == 0 || part[^1] is ' ' or '.' || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || part.Contains(':') || part.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                || IsDevice(part) || IsProtected(part)) throw InvalidPath();
        }
        return string.Join('/', segments);
    }

    private static WorkspaceException InvalidPath() => new("请使用工作区内的相对路径。此路径含受保护目录或 Windows 不安全的名称。");

    internal static bool IsProtected(string name) => name.Equals(".git", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".dsh", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".agents", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".codex", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".aws", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(".aiisland-", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDevice(string part)
    {
        var stem = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3]));
    }

    internal FileSnapshot? Read(string path, CancellationToken ct, bool allowMissing = false, int? maxBytes = null)
    {
        using var parents = Pin(Normalize(path));
        var full = ToAbsolute(path);
        using var handle = OpenFile(full, allowMissing);
        return handle == null ? null : Read(handle, ct, maxBytes);
    }

    internal void ValidateFile(string path)
    {
        using var parents = Pin(path);
        using var file = OpenFile(ToAbsolute(path), allowMissing: false);
    }

    internal void ValidateNewFile(string path)
    {
        using var parents = Pin(path);
        using var file = OpenFile(ToAbsolute(path), allowMissing: true);
        if (file != null) throw new WorkspaceException("目标文件已经存在，请选择新的文件名。");
    }

    internal (byte[] Data, FileVersion Version, string Digest) ReadBinary(string path, CancellationToken ct)
    {
        path = Normalize(path);
        using var parents = Pin(path);
        using var handle = OpenFile(ToAbsolute(path), allowMissing: false)!;
        return ReadBytes(handle, ct);
    }

    internal void CopyTo(string path, Stream destination, CancellationToken ct)
    {
        path = Normalize(path);
        using var parents = Pin(path);
        using var handle = OpenFile(ToAbsolute(path), allowMissing: false)!;
        var version = GetInfo(handle).Version;
        using var input = new FileStream(handle, FileAccess.Read);
        var buffer = new byte[81920];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            destination.Write(buffer, 0, count);
        }
        if (GetInfo(handle).Version != version) throw Conflict();
    }

    internal string ToAbsolute(string path) => Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));

    internal DirectoryPins Pin(string path, bool isDirectory = false)
    {
        var relative = Normalize(path, allowRoot: isDirectory);
        var directory = isDirectory ? ToAbsolute(relative) : Path.GetDirectoryName(ToAbsolute(relative))!;
        return PinDirectories(directory, Root, _identity);
    }

    internal void Save(string path, FileSnapshot? expected, string text, CancellationToken ct, bool bom = false)
        => SaveBytes(path, expected?.Version, expected?.Digest, Encode(text, expected?.Bom ?? bom), ct);

    internal void SaveBinary(string path, FileSnapshot? expected, byte[] data, CancellationToken ct)
        => SaveBytes(path, expected?.Version, expected?.Digest, data, ct);

    private void SaveBytes(string path, FileVersion? expectedVersion, string? expectedDigest, byte[] data, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new WorkspaceException("工作区目前仅支持 Windows。");
        using var parents = Pin(path);
        var target = ToAbsolute(Normalize(path));
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".aiisland-{Guid.NewGuid():N}.tmp");
        ct.ThrowIfCancellationRequested();
        // Stage in the same directory so publication is a rename, never a partial target write.
        using var staged = CreateFile(temporary, 0x80000000 | 0x40000000 | 0x00010000 | 0x00040000 | 0x00080000, 0, IntPtr.Zero, 1,
            0x00200000 | 0x00000080, IntPtr.Zero);
        if (staged.IsInvalid) throw Error(Marshal.GetLastWin32Error());
        try
        {
            RandomAccess.Write(staged, data, 0);
            RandomAccess.FlushToDisk(staged);
            var readback = ReadBytes(staged, ct);
            if (!data.AsSpan().SequenceEqual(readback.Data)) throw new WorkspaceException("写入校验失败，草稿尚未发布。");
            using var old = OpenFile(target, allowMissing: true);
            if (old == null)
            {
                if (expectedVersion != null) throw Conflict();
            }
            else
            {
                if (GetInfo(old).Version != expectedVersion) throw Conflict();
                var verified = ReadBytes(old, ct);
                if (verified.Version != expectedVersion || verified.Digest != expectedDigest) throw Conflict();
                CopyAccessControl(old, staged);
            }
            ct.ThrowIfCancellationRequested();
            Rename(staged, target, expectedVersion != null);
        }
        catch
        {
            // Delete only the staging file we opened, even if the path changes.
            var delete = 1;
            SetFileInformationByHandle(staged, 4, ref delete, sizeof(int));
            throw;
        }
    }

    internal static WorkspaceConflictException Conflict() => new();

    private static byte[] Encode(string text, bool bom)
    {
        try
        {
            if (ContainsBinaryControls(text))
                throw new WorkspaceException("工作区只接受 UTF-8 文本，不能写入二进制内容。");
            var data = Utf8.GetBytes(text);
            return bom ? [0xef, 0xbb, 0xbf, .. data] : data;
        }
        catch (EncoderFallbackException) { throw new WorkspaceException("文本含无效字符，无法保存为 UTF-8。"); }
    }

    internal static void ValidateText(string text, bool bom) => Encode(text, bom);

    private static (byte[] Data, FileVersion Version, string Digest) ReadBytes(SafeFileHandle handle, CancellationToken ct, int? maxBytes = null)
    {
        var before = GetInfo(handle);
        // Read a stable snapshot from the pinned handle.
        if (before.Length > maxBytes) throw new WorkspaceException("文件超过当前工具可以读取的大小。");
        if (before.Length > int.MaxValue - 4) throw new WorkspaceException("文件超过 2 GB，无法一次读入内存。");
        var data = new byte[(int)before.Length];
        var offset = 0;
        while (offset < data.Length)
        {
            ct.ThrowIfCancellationRequested();
            var count = RandomAccess.Read(handle, data.AsSpan(offset), offset);
            if (count == 0) throw Conflict();
            offset += count;
        }
        if (GetInfo(handle).Version != before.Version) throw Conflict();
        return (data, before.Version, Convert.ToHexString(SHA256.HashData(data)));
    }

    private static FileSnapshot Read(SafeFileHandle handle, CancellationToken ct, int? maxBytes)
    {
        var (data, version, digest) = ReadBytes(handle, ct, maxBytes);
        var bom = data.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf });
        try
        {
            var text = Utf8.GetString(data, bom ? 3 : 0, data.Length - (bom ? 3 : 0));
            if (ContainsBinaryControls(text))
                throw new WorkspaceException("此文件含二进制内容，无法作为工作区文本读取。");
            return new(text, bom, version, digest);
        }
        catch (DecoderFallbackException) { throw new WorkspaceException("此文件不是 UTF-8 文本。"); }
    }

    private static bool ContainsBinaryControls(string text)
        => text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'));

    private static SafeFileHandle? OpenFile(string path, bool allowMissing)
    {
        // Share delete so atomic replacement can proceed, but refuse other open writers.
        var handle = CreateFile(path, 0x80000000, 1 | 4, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (allowMissing && error == 2) return null;
            throw Error(error);
        }
        try
        {
            var info = GetInfo(handle);
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0
                || info.LinkCount != 1) throw new WorkspaceException("仅支持普通文件。符号链接、重解析点和硬链接不在工作区文件权限内。");
            EnsurePhysicalPath(handle, path);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static DirectoryPins PinDirectories(string directory, string? root = null, FileIdentity identity = default)
    {
        var drive = Path.GetPathRoot(directory)!;
        var handles = new DirectoryPins();
        try
        {
            var parent = drive;
            var segments = Path.GetRelativePath(drive, directory).Split(Path.DirectorySeparatorChar);
            if (string.Equals(drive, root, StringComparison.OrdinalIgnoreCase) && segments[0] != ".")
                segments = [".", .. segments];
            foreach (var segment in segments)
            {
                if (segment != ".") parent = Path.Combine(parent, segment);
                var handle = CreateFile(parent, 0x80, 1 | 2, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw Error(error);
                }
                handles.Add(handle);
                var info = GetInfo(handle);
                if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new WorkspaceException("工作区路径不能经过符号链接、联接点或其他重解析点。");
                EnsurePhysicalPath(handle, parent);
                if (string.Equals(root, parent, StringComparison.OrdinalIgnoreCase) && info.Identity != identity)
                    throw new WorkspaceException("工作区目录已被替换，请重新选择。");
            }
            return handles;
        }
        catch { handles.Dispose(); throw; }
    }

    private static NativeInfo GetInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw Error(Marshal.GetLastWin32Error());
        return info;
    }

    private static void EnsurePhysicalPath(SafeFileHandle handle, string expected)
    {
        var actual = new StringBuilder(Math.Max(260, expected.Length + 5));
        var length = GetFinalPathNameByHandle(handle, actual, (uint)actual.Capacity, 0);
        if (length == 0) throw Error(Marshal.GetLastWin32Error());
        if (length >= actual.Capacity || !string.Equals(actual.ToString(), @"\\?\" + expected, StringComparison.OrdinalIgnoreCase)
            || IsProtected(Path.GetFileName(expected)))
            throw new WorkspaceException("路径指向别名、受保护位置或工作区外的目标。");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CopyAccessControl(SafeFileHandle source, SafeFileHandle destination)
    {
        const uint ownerGroupAndAccessList = 1 | 2 | 4;
        const uint fileObject = 1;
        var error = GetSecurityInfo(source, fileObject, ownerGroupAndAccessList, out var owner, out var group,
            out var dacl, IntPtr.Zero, out var security);
        if (error != 0) throw Error(error);
        try
        {
            var original = ReadSecurityDescriptor(security);
            var isProtected = original.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected);
            var inheritance = isProtected ? 0x80000000u : 0x20000000u;
            error = SetSecurityInfo(destination, fileObject, ownerGroupAndAccessList | inheritance, owner, group, dacl, IntPtr.Zero);
            if (error != 0) throw Error(error);
            error = GetSecurityInfo(destination, fileObject, ownerGroupAndAccessList, out _, out _, out _, IntPtr.Zero,
                out var copied);
            if (error != 0) throw Error(error);
            try
            {
                var actual = ReadSecurityDescriptor(copied);
                if (actual.Owner != original.Owner || actual.Group != original.Group ||
                    actual.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) != isProtected ||
                    !AclBytes(original.DiscretionaryAcl).AsSpan().SequenceEqual(AclBytes(actual.DiscretionaryAcl)))
                    throw new WorkspaceException("无法保留原文件的访问权限，已停止替换。");
            }
            finally { LocalFree(copied); }
        }
        finally { LocalFree(security); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static RawSecurityDescriptor ReadSecurityDescriptor(IntPtr pointer)
    {
        var data = new byte[GetSecurityDescriptorLength(pointer)];
        Marshal.Copy(pointer, data, 0, data.Length);
        return new RawSecurityDescriptor(data, 0);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static byte[] AclBytes(RawAcl? acl)
    {
        if (acl == null) return [];
        var data = new byte[acl.BinaryLength];
        acl.GetBinaryForm(data, 0);
        return data;
    }

    private static void Rename(SafeFileHandle file, string path, bool replace)
    {
        // FILE_RENAME_INFO has pointer-aligned fields, followed by the UTF-16 destination.
        var name = Encoding.Unicode.GetBytes(path + '\0');
        var lengthOffset = IntPtr.Size * 2;
        var buffer = Marshal.AllocHGlobal(lengthOffset + sizeof(int) + name.Length);
        try
        {
            Marshal.WriteInt32(buffer, replace ? 1 : 0);
            Marshal.WriteIntPtr(buffer, IntPtr.Size, IntPtr.Zero);
            Marshal.WriteInt32(buffer, lengthOffset, name.Length - sizeof(char));
            Marshal.Copy(name, 0, buffer + lengthOffset + sizeof(int), name.Length);
            if (replace) Marshal.WriteInt32(buffer, 3); // REPLACE_IF_EXISTS | POSIX_SEMANTICS permits open readers of the old file.
            if (!SetFileInformationByHandle(file, replace ? 22 : 3, buffer, lengthOffset + sizeof(int) + name.Length))
            {
                var error = Marshal.GetLastWin32Error();
                throw error is 80 or 183 ? Conflict() : Error(error);
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static WorkspaceException Error(int error) => new(error switch
    {
        2 or 3 => "文件或父目录不存在。",
        5 => "系统拒绝访问此文件或目录。",
        32 or 33 => "文件或目录正在使用，请关闭占用它的程序后重试。",
        _ => $"无法访问工作区文件（Windows 错误 {error}）。"
    }, new Win32Exception(error));

    internal sealed class DirectoryPins : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];
        internal SafeFileHandle Leaf => _handles[^1];
        internal void Add(SafeFileHandle handle) => _handles.Add(handle);
        public void Dispose()
        {
            for (var i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
        }
    }

    internal readonly record struct FileIdentity(uint Volume, ulong Index);
    internal readonly record struct FileVersion(FileIdentity Identity, long Created, long Written, long Length);
    internal sealed record FileSnapshot(string Text, bool Bom, FileVersion Version, string Digest);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInfo
    {
        internal FileAttributes Attributes;
        private uint _createdLow, _createdHigh, _accessedLow, _accessedHigh, _writtenLow, _writtenHigh, _volume;
        private uint _sizeHigh, _sizeLow;
        internal uint LinkCount;
        private uint _indexHigh, _indexLow;
        internal long Length => ((long)_sizeHigh << 32) | _sizeLow;
        internal FileIdentity Identity => new(_volume, ((ulong)_indexHigh << 32) | _indexLow);
        internal FileVersion Version => new(Identity, ((long)_createdHigh << 32) | _createdLow, ((long)_writtenHigh << 32) | _writtenLow, Length);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out NativeInfo info);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("advapi32.dll")]
    private static extern int GetSecurityInfo(SafeFileHandle file, uint objectType, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")]
    private static extern int SetSecurityInfo(SafeFileHandle file, uint objectType, uint information,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
    [DllImport("advapi32.dll")]
    private static extern int GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, IntPtr value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int value, int size);
}

internal class WorkspaceException(string message, Exception? inner = null) : IOException(message, inner);
internal sealed class WorkspaceConflictException() : WorkspaceException("目标文件已存在或在预览后有变化。请先读取当前文件。");
