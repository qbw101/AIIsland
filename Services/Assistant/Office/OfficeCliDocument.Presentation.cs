using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record OfficePresentationSlide(string Title, IReadOnlyList<string> Bullets);

internal static partial class OfficeCliDocument
{
    internal static async Task CreatePresentationAsync(string stagedPath, string title,
        IReadOnlyList<OfficePresentationSlide> slides, CancellationToken ct)
    {
        var executable = await OfficeCliRuntime.ResolveAsync(ct).ConfigureAwait(false);
        await RunAsync(executable, stagedPath, ["create", stagedPath, "--locale", "zh-CN", "--json"], ct).ConfigureAwait(false);
        var commands = new List<object> { new { command = "set", path = "/", props = new { title } } };
        for (var i = 0; i < slides.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slide = slides[i];
            var first = i == 0;
            var cover = first && slide.Bullets.Count == 0;
            var parent = $"/slide[{i + 1}]";
            commands.Add(new { command = "add", parent = "/", type = "slide", props = new { background = first ? "19354A" : "F8FAFC" } });
            commands.Add(new { command = "add", parent, type = "shape", props = new
            {
                name = "标题", text = slide.Title, x = "52pt", y = cover ? "180pt" : "32pt",
                width = "856pt", height = cover ? "160pt" : "110pt", size = cover ? "52pt" : "38pt",
                bold = "true", color = first ? "FFFFFF" : "19354A", autofit = "shrink"
            } });
            if (slide.Bullets.Count == 0) continue;
            var body = string.Join("\n", slide.Bullets.Select(item => "•  " + item));
            commands.Add(new { command = "add", parent, type = "shape", props = new
            {
                name = "正文", text = body, x = "52pt", y = "156pt", width = "856pt", height = "346pt",
                size = "26pt", color = first ? "F0F5F8" : "294557", autofit = "shrink"
            } });
        }

        // Pass slide text as JSON data. It stays out of the command line, including Windows' argument length limit.
        var input = Path.Combine(Path.GetDirectoryName(stagedPath)!, "slides.json");
        await using (var stream = File.Create(input))
            await JsonSerializer.SerializeAsync(stream, commands, cancellationToken: ct).ConfigureAwait(false);
        var updated = await RunAsync(executable, stagedPath,
            ["batch", stagedPath, "--input", input, "--stop-on-error", "--json"], ct).ConfigureAwait(false);
        var summary = updated.GetProperty("data").GetProperty("summary");
        if (summary.GetProperty("succeeded").GetInt32() != commands.Count)
            throw new WorkspaceException("OfficeCLI 未能生成所有幻灯片，请重试。");
        var deck = await GetAsync(executable, stagedPath, "/", ct).ConfigureAwait(false);
        if (deck.GetProperty("childCount").GetInt32() != slides.Count)
            throw new WorkspaceException("生成的幻灯片页数与请求不一致。");
    }
}
