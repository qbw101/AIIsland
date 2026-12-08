namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

internal sealed record AssistantToolRegistration(AssistantToolDefinition Definition, AssistantToolExecutor Execute);

/// <summary>The model catalog and the executable allowlist come from the same per-run registrations.</summary>
internal sealed class AssistantToolRegistry
{
    private readonly Dictionary<string, AssistantToolRegistration> _tools = new(StringComparer.Ordinal);

    public IReadOnlyList<AssistantToolDefinition> Definitions => _tools.Values.Select(tool => tool.Definition).ToArray();

    public void Register(IEnumerable<AssistantToolRegistration> tools)
    {
        foreach (var tool in tools)
            if (!_tools.TryAdd(tool.Definition.Name, tool))
                throw new InvalidOperationException($"助手工具重复注册：{tool.Definition.Name}");
    }

    public bool Contains(string name) => _tools.ContainsKey(name);

    public Task<string> ExecuteAsync(AssistantToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_tools.TryGetValue(call.Name, out var tool))
            throw new InvalidOperationException("请求的工具当前不可用。");
        return tool.Execute(call, ct);
    }
}
