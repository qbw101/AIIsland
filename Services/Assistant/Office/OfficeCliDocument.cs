using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal static partial class OfficeCliDocument
{
    private const string Index = @"\[[1-9][0-9]*\]";
    private const string Paragraph = @"p\[(?:[1-9][0-9]*|@paraId=[0-9a-fA-F]+)\]";
    private const string Shape = @"shape\[(?:[1-9][0-9]*|@id=[0-9]+)\]";
    private static readonly Regex WordText = new(@"^/body/(?:tbl" + Index + "/tr" + Index + "/tc" + Index + "/)*" + Paragraph + "(?:/r" + Index + @")?\z");
    private static readonly Regex SlideText = new(@"^/slide" + Index + "/" + Shape + "(?:/paragraph" + Index + "(?:/run" + Index + @")?)?\z");
    private static readonly Regex SheetCell = new(@"^/[^\\/:*?\[\]\p{C}]{1,31}/[A-Za-z]{1,3}[1-9][0-9]{0,6}\z");

    internal static async Task<string> ReadAsync(string stagedPath, string? elementPath, CancellationToken ct)
    {
        var element = string.IsNullOrEmpty(elementPath) ? "/" : elementPath;
        CheckElement(element);
        var executable = await OfficeCliRuntime.ResolveAsync(ct).ConfigureAwait(false);
        var node = await GetAsync(executable, stagedPath, element, ct).ConfigureAwait(false);
        var output = new StringBuilder();
        AppendNode(node, output);
        if (node.TryGetProperty("children", out var children))
            foreach (var child in children.EnumerateArray()) AppendNode(child, output);
        return output.ToString().TrimEnd('\r', '\n');
    }

    private static void CheckElement(string element)
    {
        if (element.Length > 512 || !element.StartsWith('/') || element.Contains("//", StringComparison.Ordinal)
            || element.IndexOfAny(['\\', '*', '?', ':', '|']) >= 0 || element.Any(char.IsControl)
            || element.Split('/').Any(part => part is "." or ".."))
            throw new WorkspaceException("请使用读取结果中的单个 Office 元素路径。");
    }

    private static void AppendNode(JsonElement node, StringBuilder output)
    {
        output.Append(node.GetProperty("path").GetString()).Append(" · ").Append(node.GetProperty("type").GetString());
        if (node.TryGetProperty("text", out var text) || node.TryGetProperty("preview", out text))
            output.Append("  ").Append(text.GetString());
        if (node.TryGetProperty("format", out var format) && format.TryGetProperty("formula", out var formula))
            output.Append(" [公式 ").Append(formula.ToString()).Append(']');
        output.AppendLine();
    }

    internal static async Task<string> SetAsync(string stagedPath, string elementPath, string value, CancellationToken ct)
    {
        CheckElement(elementPath);
        var extension = Path.GetExtension(stagedPath).ToLowerInvariant();
        var supported = extension switch
        {
            ".docx" => WordText.IsMatch(elementPath),
            ".xlsx" => SheetCell.IsMatch(elementPath),
            ".pptx" => SlideText.IsMatch(elementPath),
            _ => false
        };
        if (!supported) throw new WorkspaceException("请选择 Word 段落或文字、Excel 单元格、PowerPoint 文本框或段落。");
        if (value.Contains('\0')) throw new WorkspaceException("文字或单元格值含无效的空字符。");
        if (extension == ".xlsx" && value.StartsWith('='))
            throw new WorkspaceException("当前工具支持修改单元格值，尚不支持写入公式。");
        var executable = await OfficeCliRuntime.ResolveAsync(ct).ConfigureAwait(false);
        var property = extension == ".xlsx" ? "value=" : "text=";
        // OfficeCLI's command-line parser resolves C-style escapes even in a single argument.
        var literal = value.Replace("\\", "\\\\", StringComparison.Ordinal);
        await RunAsync(executable, stagedPath, ["set", stagedPath, elementPath, "--prop", property + literal, "--json"], ct).ConfigureAwait(false);
        var node = await GetAsync(executable, stagedPath, elementPath, ct).ConfigureAwait(false);
        var stored = node.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "";
        if (value.Length == 0 && extension == ".xlsx" && stored == "(empty)") stored = "";
        if (stored.ReplaceLineEndings("\n") != value.ReplaceLineEndings("\n"))
            throw new WorkspaceException("修改副本中的内容与请求不一致，请读取更具体的元素后重试。");
        return stored;
    }

    private static async Task<JsonElement> GetAsync(string executable, string path, string element, CancellationToken ct)
    {
        var result = await RunAsync(executable, path, ["get", path, element, "--depth", "1", "--json"], ct).ConfigureAwait(false);
        var rows = result.GetProperty("data").GetProperty("results");
        if (rows.GetArrayLength() != 1)
            throw new WorkspaceException("该路径没有唯一对应的 Office 元素，请重新读取其上一级。");
        return rows[0];
    }

    private static async Task<JsonElement> RunAsync(string executable, string stagedPath, string[] arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(stagedPath)!,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["OFFICECLI_NO_AUTO_RESIDENT"] = "1";
        start.Environment["OFFICECLI_SKIP_UPDATE"] = "1";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        ct.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new WorkspaceException(ex.NativeErrorCode == 206 ? "Office 修改超过系统命令行长度，请拆分为较短的元素。"
                : "无法启动 OfficeCLI：" + ex.Message, ex);
        }
        using var cancel = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        try
        {
            var stdout = ReadOutputAsync(process.StandardOutput, timeout.Token);
            var stderr = ReadOutputAsync(process.StandardError, timeout.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new WorkspaceException("OfficeCLI 无法处理该元素或文件。" + ShortDiagnostic(await stderr, await stdout));
            using var document = JsonDocument.Parse(await stdout);
            var result = document.RootElement;
            if (!result.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
                throw new WorkspaceException("OfficeCLI 未完成操作。" + ShortDiagnostic(await stderr, await stdout));
            return result.Clone();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WorkspaceException("OfficeCLI 处理超时，请缩小读取或修改的范围。");
        }
        catch (JsonException ex) { throw new WorkspaceException("OfficeCLI 返回的结果不完整，请缩小元素范围。", ex); }
        finally
        {
            if (timeout.IsCancellationRequested) await process.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    private static async Task<string> ReadOutputAsync(StreamReader reader, CancellationToken ct)
    {
        const int limit = 4 * 1024 * 1024;
        var output = new StringBuilder();
        var buffer = new char[8192];
        bool tooLarge = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > limit) tooLarge = true;
            if (!tooLarge) output.Append(buffer, 0, count);
        }
        return tooLarge ? throw new WorkspaceException("Office 元素过大，请直接指定段落、单元格或幻灯片元素。") : output.ToString();
    }

    private static string ShortDiagnostic(string stderr, string stdout)
    {
        var text = (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim();
        return text.Length == 0 ? "" : "\n" + text[..Math.Min(text.Length, 400)];
    }
}
