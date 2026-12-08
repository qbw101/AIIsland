using System.IO;
using System.Runtime.InteropServices;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal static class OfficeCliRuntime
{
    internal const string Version = "1.0.163";
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    // Digests and byte lengths from the assets of the tagged GitHub release.
    private static readonly Dictionary<string, (long Size, string Hash)> Assets = new(StringComparer.Ordinal)
    {
        ["officecli-win-x64.exe"] = (33583016, "8c351bff88728b538f2754bbfd3a09ea2cf6199c78a9e4feeca717d0135a9f56"),
        ["officecli-win-arm64.exe"] = (34021300, "0ef9eff51e2df2ee7cdbfa35e3b5660914412bd288960ce0323c43720856f7f9"),
        ["officecli-linux-x64"] = (35549841, "ba4d75d293aefee222659793074d569a3f94a34a28e2894bfe6d018015cffa95"),
        ["officecli-linux-arm64"] = (34939443, "94dd4e1e5db095d2eec691a74c6fd508bf4b651432aade07d41a217cf997ff83"),
        ["officecli-linux-alpine-x64"] = (35567163, "e1b658d5593f01965ed0c4defe5e70fedab4d021beb034fb30ecfb298288f121"),
        ["officecli-linux-alpine-arm64"] = (34979979, "3b3b3178d85dd9573a5dc331204514eeb43286f3d4e300431a8ddb62341fb092"),
        ["officecli-mac-x64"] = (34938656, "d9737acd91771bcdbc33850423a7edc4a805cc8dd4053a910cd88401baba630c"),
        ["officecli-mac-arm64"] = (33961904, "12bbe7c322a4114533bcc115e8ff6255917a35de0432c85111be534c82a9cbe1")
    };

    internal static async Task<string> ResolveAsync(CancellationToken ct)
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException("OfficeCLI 支持 x64 和 ARM64 系统。")
        };
        var platform = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "mac"
            : OperatingSystem.IsLinux() ? (RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal)
                || File.Exists("/etc/alpine-release") ? "linux-alpine" : "linux")
            : throw new PlatformNotSupportedException("OfficeCLI 支持 Windows、macOS 和 Linux。");
        var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        var name = $"officecli-{platform}-{arch}{suffix}";
        var (size, hash) = Assets[name];
        var folder = Plugin.ConfigFolderPath ?? throw new InvalidOperationException("AIIsland 配置目录尚未就绪。");
        var directory = Path.Combine(folder, "OfficeCLI", Version);
        var target = Path.Combine(directory, name);
        await InstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await WhisperSpeechAssets.MatchesAsync(target, size, hash, ct).ConfigureAwait(false))
            {
                foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                {
                    var candidateDir = entry.Trim().Trim('"');
                    if (!Path.IsPathFullyQualified(candidateDir)) continue;
                    var executable = Path.Combine(candidateDir, "officecli" + suffix);
                    if (await WhisperSpeechAssets.MatchesAsync(executable, size, hash, ct).ConfigureAwait(false)
                        && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(executable) &
                            (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                        return executable;
                }

                var url = $"https://github.com/iOfficeAI/OfficeCLI/releases/download/v{Version}/{name}";
                var asset = new SpeechAsset(name, url, size, hash, SpeechMirrors.GitHub(url));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                try
                {
                    await new WhisperSpeechAssets(() => directory).EnsureDownloadAsync(asset, target,
                        "OfficeCLI", _ => { }, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidOperationException("OfficeCLI 首次下载超时，请检查网络后重试。");
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"未能取得通过校验的 OfficeCLI {Version}。请检查网络后重试，或将对应平台的官方版本装入 PATH。", ex);
                }
            }

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(target, File.GetUnixFileMode(target) | UnixFileMode.UserExecute);
            return target;
        }
        finally { InstallGate.Release(); }
    }
}
