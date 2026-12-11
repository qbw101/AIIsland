using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

internal static class AgentHostRuntimeInstaller
{
    internal sealed record Progress(string Message, bool IsBusy = true, long? BytesReceived = null, long? TotalBytes = null);

    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly SemaphoreSlim InstallGate = new(1);
    private static Progress? _current;
    internal static Progress? Current => Volatile.Read(ref _current);

    internal static async Task<AgentHostRuntime.Installation> EnsureAvailableAsync(CancellationToken ct, Action<string>? report)
    {
        ct.ThrowIfCancellationRequested();
        if (AgentHostRuntime.Locate() is { } available) return available;
        if (AgentHostRuntime.AutoInstallRid is not { } rid || AgentHostRuntime.ManagedRoot is not { } root)
            throw AssistantDiagnostics.Failure("startup", "dotnet_not_found",
                "找不到 AgentHost 所需的 .NET 运行时。请打开 Agent 欢迎向导的「运行时安装」查看安装方法。");

        await InstallGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (AgentHostRuntime.Locate() is { } installed) return installed;
            Publish(new("正在读取微软的 .NET 下载信息…"));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            installed = await InstallAsync(Client, root, rid, Publish, timeout.Token).ConfigureAwait(false);
            Volatile.Write(ref _current, null);
            return installed;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            Volatile.Write(ref _current, new("已取消下载安装，可以重试。", IsBusy: false));
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var message = ex switch
            {
                HttpRequestException or OperationCanceledException => ".NET 运行时下载失败，请检查网络后重试，也可以打开微软下载页手动安装。",
                UnauthorizedAccessException => "无法写入 AIIsland 的运行时目录，请检查当前用户的目录权限后重试。",
                InvalidDataException or JsonException => ".NET 运行时下载内容未通过验证，请重试。",
                _ => ".NET 运行时安装失败，请检查磁盘空间后重试。"
            };
            Volatile.Write(ref _current, new(message, IsBusy: false));
            Logger.Info($"AgentHost 运行时安装失败: {ex.GetType().Name}");
            throw AssistantDiagnostics.Failure("startup", "dotnet_install_failed", message, ex);
        }
        finally { InstallGate.Release(); }

        void Publish(Progress progress)
        {
            var previous = Current;
            Volatile.Write(ref _current, progress);
            if (progress.Message != previous?.Message) report?.Invoke(progress.Message);
        }
    }

    internal static async Task<AgentHostRuntime.Installation> InstallAsync(HttpClient client, string root, string rid,
        Action<Progress>? report, CancellationToken ct)
    {
        var release = await AgentHostRuntimeDownload.ResolveAsync(client, rid, ct).ConfigureAwait(false);
        var version = release.Version;
        var windows = rid.StartsWith("win-", StringComparison.Ordinal);

        var id = Guid.NewGuid().ToString("N");
        var staging = Directory.CreateDirectory(Path.Combine(root, $".install-{id}"));
        try
        {
            var archivePath = Path.Combine(staging.FullName, windows ? "runtime.zip" : "runtime.tar.gz");
            await AgentHostRuntimeDownload.DownloadAsync(client, release, rid, archivePath, report, ct).ConfigureAwait(false);

            report?.Invoke(new($"正在为当前用户安装 .NET {version}…"));
            var extracted = Path.Combine(staging.FullName, "runtime");
            if (windows)
                await Task.Run(() => ZipFile.ExtractToDirectory(archivePath, extracted), ct).ConfigureAwait(false);
            else
            {
                Directory.CreateDirectory(extracted);
                await using var archive = File.OpenRead(archivePath);
                await using var gzip = new GZipStream(archive, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(gzip, extracted, overwriteFiles: false, cancellationToken: ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (AgentHostRuntime.ReadDesktopRuntimeVersion(extracted, windows) != version)
                throw new InvalidDataException("The archive does not contain the expected .NET runtime.");
            if (AgentHostRuntime.LocateManaged(root, rid) is { Version: { } installedVersion } installed && installedVersion >= version)
                return installed;

            // Only completed directories are considered by the runtime locator.
            var destination = Path.Combine(root, $"runtime-{version}-{id}");
            Directory.Move(extracted, destination);
            return new(Path.Combine(destination, AgentHostRuntime.ExecutableForRid(rid)), version, IsManaged: true);
        }
        finally
        {
            try { staging.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Logger.Info($"AgentHost 无法清理运行时安装临时目录: {ex.GetType().Name}"); }
        }
    }
}
