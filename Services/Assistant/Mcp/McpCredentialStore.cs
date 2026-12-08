using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal interface IMcpCredentialStore
{
    string? Read(McpServerSettings settings);
    void Save(McpServerSettings settings, string token);
    void Remove(McpServerSettings settings);
}

internal sealed class McpCredentialStore(Func<string?> configurationDirectory) : IMcpCredentialStore
{
    private const uint Generic = 1;
    private const uint LocalMachine = 2;
    private const int NotFound = 1168;

    internal static bool IsValidToken(string token) => token.Length is > 0 and <= 2560 && token.All(c => c is > ' ' and <= '~');

    public string? Read(McpServerSettings settings)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!CredRead(Target(settings), Generic, 0, out var pointer))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return null;
            throw new McpDependencyException("无法读取 Windows 凭据管理器，请在扩展管理中检查 Token。");
        }
        try
        {
            var entry = Marshal.PtrToStructure<Credential>(pointer);
            return Marshal.PtrToStringUTF8(entry.Blob, checked((int)entry.BlobSize));
        }
        finally { CredFree(pointer); }
    }

    public void Save(McpServerSettings settings, string token)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("当前系统无法保存 MCP Token。");
        if (!IsValidToken(token)) throw new InvalidOperationException("Token 无效，请粘贴不带 Bearer 前缀的完整 Token。");
        var blob = Marshal.StringToCoTaskMemUTF8(token);
        try
        {
            var credential = new Credential { Type = Generic, TargetName = Target(settings), Persist = LocalMachine,
                Blob = blob, BlobSize = (uint)token.Length, UserName = "AIIsland" };
            if (!CredWrite(ref credential, 0)) throw new InvalidOperationException("Windows 凭据管理器未能保存 MCP Token。");
        }
        finally { Marshal.ZeroFreeCoTaskMemUTF8(blob); }
    }

    public void Remove(McpServerSettings settings)
    {
        if (OperatingSystem.IsWindows() && !CredDelete(Target(settings), Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
            throw new InvalidOperationException("无法从 Windows 凭据管理器移除 MCP Token。");
    }

    private string Target(McpServerSettings settings)
    {
        var identity = $"{configurationDirectory()?.ToUpperInvariant()}\n{settings.Id:N}\n{settings.Address}";
        return "AIIsland:MCP:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        internal uint Flags, Type;
        internal string TargetName;
        internal IntPtr Comment;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        internal uint BlobSize;
        internal IntPtr Blob;
        internal uint Persist, AttributeCount;
        internal IntPtr Attributes, TargetAlias;
        internal string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);
}
