using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

internal static class AgentHostRuntime
{
    private const int RequiredMajor = 8;
    private static string ExecutableName => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    internal static string? Locate() => SelectHost(HostCandidates());

    internal static string? LocateBundled(string directory) => OperatingSystem.IsWindows()
        ? SelectBundledHost(directory, RuntimeInformation.OSArchitecture, RuntimeInformation.ProcessArchitecture)
        : null;

    internal static string? SelectBundledHost(string directory, Architecture osArchitecture, Architecture processArchitecture)
    {
        foreach (var architecture in new[] { osArchitecture, processArchitecture }.Distinct())
        {
            var runtime = architecture switch
            {
                Architecture.X64 => "win-x64",
                Architecture.Arm64 => "win-arm64",
                Architecture.X86 => "win-x86",
                _ => null
            };
            if (runtime == null) continue;
            var path = Path.Combine(directory, runtime, "AIIsland.AgentHost.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    internal static string? SelectHost(IEnumerable<string?> candidates)
    {
        string? existing = null;
        string? newer = null;
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var candidate in candidates.Distinct(comparison))
        {
            if (candidate == null || !Path.IsPathFullyQualified(candidate)
                || !comparison.Equals(Path.GetFileName(candidate), ExecutableName) || !File.Exists(candidate)) continue;
            existing ??= candidate;
            var major = RuntimeMajor(candidate);
            if (major == RequiredMajor) return candidate;
            if (major > RequiredMajor) newer ??= candidate;
        }
        // Launch the existing host even if its framework layout cannot be inspected, so it can report the precise error.
        return newer ?? existing;
    }

    private static int RuntimeMajor(string executable)
    {
        try
        {
            var hostPath = File.ResolveLinkTarget(executable, returnFinalTarget: true)?.FullName ?? executable;
            var shared = Path.Combine(Path.GetDirectoryName(hostPath)!, "shared", "Microsoft.NETCore.App");
            if (!Directory.Exists(shared)) return 0;
            var major = Directory.EnumerateDirectories(shared)
                .Select(path => Version.TryParse(Path.GetFileName(path), out var version) && version.Major >= RequiredMajor
                    && File.Exists(Path.Combine(path, "System.Private.CoreLib.dll")) ? version.Major : int.MaxValue)
                .DefaultIfEmpty(int.MaxValue).Min();
            return major == int.MaxValue ? 0 : major;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static IEnumerable<string?> HostCandidates()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        var inheritedHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        yield return inheritedHost;
        if (string.Equals(Path.GetFileName(Environment.ProcessPath), ExecutableName, StringComparison.OrdinalIgnoreCase))
            yield return Environment.ProcessPath;
        yield return InDirectory(Environment.GetEnvironmentVariable($"DOTNET_ROOT_{architecture.ToString().ToUpperInvariant()}"));
        if (OperatingSystem.IsWindows() && architecture == Architecture.X86)
            yield return InDirectory(Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)"));
        yield return InDirectory(Environment.GetEnvironmentVariable("DOTNET_ROOT"));

        if (OperatingSystem.IsWindows())
        {
            foreach (var arch in new[] { architecture, RuntimeInformation.OSArchitecture, Architecture.X64, Architecture.X86 }.Distinct())
            {
                yield return InDirectory(WindowsInstallLocation(arch, RegistryView.Registry32));
                if (Environment.Is64BitOperatingSystem) yield return InDirectory(WindowsInstallLocation(arch, RegistryView.Registry64));
            }
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var nativeProgramFiles = Environment.GetEnvironmentVariable("ProgramW6432") ?? programFiles;
            yield return InDirectory(Append(programFiles, "dotnet"));
            yield return InDirectory(Append(nativeProgramFiles, "dotnet"));
            if (RuntimeInformation.OSArchitecture == Architecture.Arm64)
                yield return InDirectory(Append(nativeProgramFiles, "dotnet", "x64"));
            yield return InDirectory(Append(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"));
            yield return InDirectory(Append(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet"));
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            yield return InDirectory(directory.Trim().Trim('"'));
        yield return InDirectory(Append(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"));
    }

    private static string? InDirectory(string? directory) => Append(directory, ExecutableName);

    private static string? Append(string? directory, params string[] parts) =>
        string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ? null : Path.Combine([directory, .. parts]);

    [SupportedOSPlatform("windows")]
    private static string? WindowsInstallLocation(Architecture architecture, RegistryView view)
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var version = machine.OpenSubKey($@"SOFTWARE\dotnet\Setup\InstalledVersions\{architecture.ToString().ToLowerInvariant()}");
            return version?.GetValue("InstallLocation") as string;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return null; }
    }
}
