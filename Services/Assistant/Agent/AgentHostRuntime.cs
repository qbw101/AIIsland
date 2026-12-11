using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

internal static class AgentHostRuntime
{
    internal const int RequiredMajor = 8;
    internal const string UosRuntimeDirectoryName = "aiisland-runtime-8";
    private static string ExecutableName => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    internal sealed record Installation(string Executable, Version? Version, bool IsManaged = false);

    internal static string? AutoInstallRid => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
        Architecture.Arm64 when OperatingSystem.IsWindows() => "win-arm64",
        Architecture.X86 when OperatingSystem.IsWindows() => "win-x86",
        Architecture.X64 when OperatingSystem.IsMacOS() => "osx-x64",
        Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
        _ => null
    };

    internal static string? ManagedRoot => AutoInstallRid is { } rid
        ? Append(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "AIIsland", "AgentHost", "runtimes", rid)
        : null;

    internal static Installation? Locate()
        => SelectHost(HostCandidates(), allowUnverified: ManagedRoot == null)
           ?? (AutoInstallRid is { } rid && ManagedRoot is { } root ? LocateManaged(root, rid) : null);

    internal static Installation? LocateManaged(string root, string rid)
    {
        try
        {
            if (!Directory.Exists(root)) return null;
            return Directory.EnumerateDirectories(root, "runtime-*").Select(directory =>
            {
                var executable = Path.Combine(directory, ExecutableForRid(rid));
                var version = ReadDesktopRuntimeVersion(directory, rid.StartsWith("win-", StringComparison.Ordinal));
                return version == null ? null : new Installation(executable, version, IsManaged: true);
            }).OfType<Installation>().OrderByDescending(runtime => runtime.Version).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string ExecutableForRid(string rid) => rid.StartsWith("win-", StringComparison.Ordinal) ? "dotnet.exe" : "dotnet";

    internal static Version? ReadDesktopRuntimeVersion(string directory, bool windows)
    {
        if (!File.Exists(Path.Combine(directory, windows ? "dotnet.exe" : "dotnet"))) return null;
        var fxr = Path.Combine(directory, "host", "fxr");
        var hostLibrary = windows ? "hostfxr.dll" : "libhostfxr.dylib";
        if (!Directory.Exists(fxr)
            || !Directory.EnumerateDirectories(fxr).Any(path => File.Exists(Path.Combine(path, hostLibrary))))
            return null;
        return ReadFrameworkVersion(directory, windows ? "coreclr.dll" : "libcoreclr.dylib");
    }

    internal static Installation? SelectHost(IEnumerable<string?> candidates, bool allowUnverified = false)
    {
        Installation? unverified = null;
        Installation? newer = null;
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var candidate in candidates.Distinct(comparison))
        {
            if (candidate == null || !Path.IsPathFullyQualified(candidate)
                || !comparison.Equals(Path.GetFileName(candidate), ExecutableName) || !File.Exists(candidate)) continue;
            var runtime = new Installation(candidate, RuntimeVersion(candidate));
            if (runtime.Version?.Major == RequiredMajor) return runtime;
            if (runtime.Version != null) newer ??= runtime;
            else if (allowUnverified) unverified ??= runtime;
        }
        return newer ?? unverified;
    }

    private static Version? RuntimeVersion(string executable)
    {
        try
        {
            var hostPath = File.ResolveLinkTarget(executable, returnFinalTarget: true)?.FullName ?? executable;
            var directory = Path.GetDirectoryName(hostPath)!;
            return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? ReadDesktopRuntimeVersion(directory, OperatingSystem.IsWindows())
                : ReadFrameworkVersion(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Version? ReadFrameworkVersion(string directory, string? coreLibrary = null)
    {
        var shared = Path.Combine(directory, "shared", "Microsoft.NETCore.App");
        if (!Directory.Exists(shared)) return null;
        return Directory.EnumerateDirectories(shared)
            .Select(path => Version.TryParse(Path.GetFileName(path), out var version) && version.Major >= RequiredMajor
                && File.Exists(Path.Combine(path, "System.Private.CoreLib.dll"))
                && (coreLibrary == null || File.Exists(Path.Combine(path, coreLibrary))) ? version : null)
            .OfType<Version>().OrderBy(version => version.Major).ThenByDescending(version => version).FirstOrDefault();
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
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/usr/local/share/dotnet/dotnet";
            if (RuntimeInformation.OSArchitecture == Architecture.Arm64)
                yield return "/usr/local/share/dotnet/x64/dotnet";
            yield return "/opt/homebrew/bin/dotnet";
        }
        else if (OperatingSystem.IsLinux())
        {
            yield return "/usr/share/dotnet/dotnet";
            yield return "/usr/lib/dotnet/dotnet";
            yield return "/usr/lib64/dotnet/dotnet";
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            yield return InDirectory(directory.Trim().Trim('"'));
        yield return InDirectory(Append(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"));
        if (OperatingSystem.IsLinux())
            yield return InDirectory(Append(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", UosRuntimeDirectoryName));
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
