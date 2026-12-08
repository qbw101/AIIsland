using System.Diagnostics;
using System.Text;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record AssistantCommandResult(string Status, int ExitCode, string Output, long DurationMs, bool Truncated);

/// <summary>
/// 在指定目录里执行一条已经过用户确认的命令行。命令交给 cmd.exe 解释，
/// 因此支持内置命令、管道和重定向；取消或超时会结束整个进程树。
/// </summary>
internal static class AssistantCommandRunner
{
    private const int HeadLimit = 20_000;
    private const int TailLimit = 20_000;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    internal static Task<AssistantCommandResult> RunAsync(string command, string workingDirectory,
        CancellationToken ct)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // cmd /s strips the outer quotes. ArgumentList would escape the inner quotes
            // using argv rules, which cmd does not use for the command after /c.
            Arguments = "/d /s /c \"" + command + "\""
        };

        return RunProcessAsync(info, "无法启动命令解释器，请确认系统 cmd.exe 可用。", ct);
    }

    internal static Task<AssistantCommandResult> VerifyProjectAsync(string operation, string target, string workingDirectory,
        CancellationToken ct)
    {
        var info = new ProcessStartInfo("dotnet.exe")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add(operation);
        info.ArgumentList.Add(target);
        info.ArgumentList.Add("--no-restore");
        return RunProcessAsync(info, "无法启动 dotnet，请确认已安装 .NET SDK。", ct);
    }

    private static async Task<AssistantCommandResult> RunProcessAsync(ProcessStartInfo info, string startError,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = info };
        var clock = Stopwatch.StartNew();
        try { process.Start(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { throw new WorkspaceException(startError); }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            var partial = await CollectAsync(stdout, stderr).ConfigureAwait(false);
            clock.Stop();
            var status = ct.IsCancellationRequested ? "cancelled" : "timeout";
            var note = status == "cancelled" ? "命令已取消，进程树已结束。" : "命令超过 5 分钟，已结束进程树。";
            var text = Combine(note, partial.Output);
            return new(status, -1, Trim(text, out var cut), clock.ElapsedMilliseconds, cut);
        }

        var collected = await CollectAsync(stdout, stderr).ConfigureAwait(false);
        clock.Stop();
        var exitCode = process.ExitCode;
        return new(exitCode == 0 ? "ok" : "failed", exitCode, collected.Output, clock.ElapsedMilliseconds,
            collected.Truncated);
    }

    private static async Task<(string Output, bool Truncated)> CollectAsync(Task<string> stdout, Task<string> stderr)
    {
        var output = Combine(await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        return (Trim(output, out var truncated), truncated);
    }

    private static string Combine(string first, string second)
        => first.Length == 0 ? second
            : second.Length == 0 ? first
            : first + (first.EndsWith('\n') ? "" : "\n") + second;

    /// <summary>保留头和尾，中间超出部分折叠；日志型输出通常两头最有价值。</summary>
    private static string Trim(string text, out bool truncated)
    {
        truncated = text.Length > HeadLimit + TailLimit;
        if (!truncated) return text;
        var omitted = text.Length - HeadLimit - TailLimit;
        return text[..HeadLimit] + $"\n…（输出中间省略 {omitted} 个字符）…\n" + text[^TailLimit..];
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
