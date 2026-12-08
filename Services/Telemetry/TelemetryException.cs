namespace ClassIsland.AISmartClass.Services.Telemetry;

internal sealed record TelemetryException(Exception Cause, string? StackTrace, string? OriginFrame,
    string? PluginFrame, bool IsCancellation)
{
    internal string Attribution => Attribute(OriginFrame, PluginFrame);

    internal bool IncludeInGlobalCrashReport => !IsCancellation && (Attribution != "external" ||
        Cause is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException);

    internal static string Attribute(string? origin, string? plugin) => IsPluginFrame(origin) ? "aiisland"
        : plugin != null ? "aiisland-involved"
        : origin != null ? "external" : "unknown";

    internal static TelemetryException Capture(Exception exception)
    {
        var chain = new List<Exception>();
        var pending = new Stack<Exception>();
        var truncated = false;
        pending.Push(exception);
        while (pending.TryPop(out var current) && chain.Count < 16)
        {
            chain.Add(current);
            if (current is AggregateException aggregate)
            {
                truncated |= aggregate.InnerExceptions.Count > 16;
                for (var i = Math.Min(aggregate.InnerExceptions.Count, 16) - 1; i >= 0; i--)
                    pending.Push(aggregate.InnerExceptions[i]);
            }
            else if (current.InnerException is { } inner)
                pending.Push(inner);
        }

        var causes = chain.Where(item => item.InnerException == null).ToArray();
        var cancellation = !truncated && pending.Count == 0 && causes.Length > 0 &&
            causes.All(item => item is OperationCanceledException);
        var primary = causes.FirstOrDefault(item => item is not OperationCanceledException &&
                          FindOrigin(item.StackTrace).Plugin != null)
                      ?? causes.FirstOrDefault(item => item is not OperationCanceledException)
                      ?? causes.FirstOrDefault() ?? chain[^1];
        var traces = new[] { primary }.Concat(chain.Where(item => !ReferenceEquals(item, primary)))
            .Where(item => !string.IsNullOrWhiteSpace(item.StackTrace)).ToArray();
        var origins = traces.Select(item => FindOrigin(item.StackTrace)).ToArray();
        var trace = string.Join("\n--- 上层或并列异常 ---\n", traces.Select(item => item.StackTrace).Distinct());
        return new TelemetryException(primary, trace.Length == 0 ? null : trace,
            origins.Select(item => item.Origin).FirstOrDefault(frame => frame != null),
            origins.Select(item => item.Plugin).FirstOrDefault(frame => frame != null), cancellation);
    }

    internal static (string? Origin, string? Plugin) FindOrigin(string? stack)
    {
        if (string.IsNullOrWhiteSpace(stack)) return (null, null);
        string? origin = null;
        string? plugin = null;
        using var reader = new StringReader(stack);
        while (reader.ReadLine() is { } line)
        {
            var frame = line.AsSpan().TrimStart();
            if (frame.StartsWith("at ", StringComparison.Ordinal)) frame = frame[3..];
            else if (frame.StartsWith("在 ", StringComparison.Ordinal)) frame = frame[2..];
            else continue;
            var arguments = frame.IndexOf('(');
            if (arguments <= 0) continue;
            var method = frame[..arguments].Trim().ToString();
            if (IsPluginFrame(method)) plugin ??= method;
            if (!IsInfrastructureFrame(method)) origin ??= method;
            if (origin != null && plugin != null) break;
        }
        return (origin, plugin);
    }

    internal static bool IsPluginFrame(string? frame) =>
        frame?.StartsWith("ClassIsland.AISmartClass.", StringComparison.Ordinal) == true ||
        frame?.StartsWith("AIIsland.AgentHost.", StringComparison.Ordinal) == true;

    private static bool IsInfrastructureFrame(string frame) =>
        frame.StartsWith("System.", StringComparison.Ordinal) ||
        frame.StartsWith("Microsoft.Win32.", StringComparison.Ordinal) ||
        frame.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) ||
        frame.StartsWith("Avalonia.", StringComparison.Ordinal) ||
        frame.StartsWith("MonoMod.", StringComparison.Ordinal) ||
        frame.StartsWith("Serilog.", StringComparison.Ordinal) ||
        frame.StartsWith("NLog.", StringComparison.Ordinal);
}
