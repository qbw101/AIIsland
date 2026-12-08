#pragma warning disable MAAI001 // Pinned Harness 1.28.0; compaction disabled to keep session recovery deterministic.
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

// stdout is exclusively the private JSONL protocol. No listener, credentials or user-selected executable.
Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = new UTF8Encoding(false);
var output = Console.Out;
Console.SetOut(TextWriter.Null);
var wire = new HostWire(Console.In, output);
try
{
    var packet = await wire.ReadAsync();
    if (packet.Type != "run") throw new InvalidDataException();
    var request = packet.Read<AssistantAgentRequest>();
    if (packet.SessionId != request.SessionId || packet.RunId != request.RunId) throw new InvalidDataException();
    wire.Session = request.SessionId; wire.Run = request.RunId;
    await wire.SendAsync("hello", AgentWireMessage.Version);
    using var client = new BridgeChatClient(wire);
    var historyProvider = new InMemoryChatHistoryProvider();
    var agent = new HarnessAgent(client, new HarnessAgentOptions
    {
        ChatHistoryProvider = historyProvider,
        DisableCompaction = true, DisableFileMemory = true, DisableWebSearch = true,
        DisableTodoProvider = true, DisableAgentModeProvider = true,
        DisableAgentSkillsProvider = true, DisableOpenTelemetry = true,
        // The SDK requires a positive iteration count and defaults to 40.
        MaximumIterationsPerRequest = int.MaxValue,
        ChatOptions = new ChatOptions
        {
            Instructions = request.Instructions,
            Tools = request.Tools.Select(t => (AITool)new BridgeFunction(t, wire)).ToList()
        }
    });
    AgentSession session;
    var replay = string.IsNullOrEmpty(request.BackendState);
    if (!replay)
    {
        try
        {
            session = await agent.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(request.BackendState!));
            // Deserialization can silently accept missing provider state. Validate against
            // committed portable turns, without depending on private JSON field names.
            var restored = historyProvider.GetMessages(session);
            var position = 0;
            foreach (var expected in request.History ?? [])
            {
                if (expected.Role is not ("user" or "assistant")) continue;
                while (position < restored.Count && (restored[position].Role.Value != expected.Role
                    || restored[position].Text != expected.Text || !(expected.Images ?? []).All(image =>
                        restored[position].Contents.OfType<UriContent>().Any(c => c.Uri == image.Uri)))) position++;
                if (position == restored.Count) throw new InvalidDataException("Incomplete session history.");
                position++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await wire.SendAsync("diagnostic", "history_restore_failed");
            session = await agent.CreateSessionAsync(); replay = true;
        }
    }
    else session = await agent.CreateSessionAsync();
    var input = new List<ChatMessage>();
    if (replay && request.History != null)
        input.AddRange(request.History.Where(m => m.Role is "user" or "assistant")
            .Select(ToChatMessage));
    input.Add(ToChatMessage(AssistantAttachment.UserMessage(request.Prompt, request.Attachments)));
    var text = new StringBuilder();
    await foreach (var update in agent.RunStreamingAsync(input, session)) text.Append(update.Text);
    if (!client.HasFinalResponse)
    {
        await wire.SendAsync("empty_response", $"text={text.Length};{client.LastShape}");
        return;
    }
    var state = await agent.SerializeSessionAsync(session);
    await wire.SendAsync("result", new AssistantAgentResult(text.ToString(), state.GetRawText()));
}
catch (Exception ex)
{
    try { await Console.Error.WriteLineAsync(ex.ToString()); } catch { /* stderr 仅用于诊断 */ }
    var detail = string.IsNullOrWhiteSpace(ex.Message)
        ? ex.GetType().Name
        : ex.Message.Length <= 200 ? ex.Message : ex.Message[..200] + "…";
    try { await wire.SendAsync("error", detail); } catch { /* 连接已断开时不再上报 */ }
    Environment.ExitCode = 1;
}

static ChatMessage ToChatMessage(AssistantModelMessage message)
{
    var content = new List<AIContent> { new TextContent(message.Text) };
    foreach (var image in message.Images ?? []) content.Add(new UriContent(image.Uri, image.MediaType));
    return new ChatMessage(message.Role == "user" ? ChatRole.User : ChatRole.Assistant, content);
}

sealed class HostWire(TextReader input, TextWriter output)
{
    private readonly SemaphoreSlim _exchange = new(1, 1);
    public Guid Session, Run;
    public async Task<AgentWireMessage> ReadAsync(CancellationToken ct = default)
    {
        var line = await input.ReadLineAsync(ct) ?? throw new EndOfStreamException();
        if (line.Length > AgentWireMessage.MaxLineLength) throw new InvalidDataException();
        return JsonSerializer.Deserialize<AgentWireMessage>(line, AgentWireMessage.Json) ?? throw new InvalidDataException();
    }
    public async Task SendAsync<T>(string type, T value, Guid call = default)
    {
        var line = JsonSerializer.Serialize(AgentWireMessage.Create(type, Session, Run, value, call), AgentWireMessage.Json);
        if (line.Length > AgentWireMessage.MaxLineLength) throw new InvalidOperationException("本轮请求或工具结果过大，请分段读取文件后重试。");
        await output.WriteLineAsync(line); await output.FlushAsync();
    }
    public async Task<T> CallAsync<T>(string type, object value, CancellationToken ct)
    {
        // A model can request several tools together. Keep each request and its reply paired on the pipe.
        await _exchange.WaitAsync(ct);
        try
        {
            var id = Guid.NewGuid();
            await SendAsync(type, value, id);
            var reply = await ReadAsync(ct);
            if (reply.SessionId != Session || reply.RunId != Run || reply.CallId != id || reply.Type != type + "_result")
                throw new InvalidDataException();
            return reply.Read<T>();
        }
        finally { _exchange.Release(); }
    }
}

sealed class BridgeFunction(AssistantToolDefinition definition, HostWire wire) : AIFunction
{
    public override string Name => definition.Name;
    public override string Description => definition.Description;
    public override JsonElement JsonSchema => definition.Parameters;
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        => await wire.CallAsync<string>("tool", new AssistantToolCall(Guid.NewGuid().ToString("N"), Name,
            JsonSerializer.Serialize(arguments)), cancellationToken);
}

sealed class BridgeChatClient(HostWire wire) : IChatClient
{
    // 单条工具结果进入模型请求前的上限：整份大文件仍可读取，但一次请求不能把窗口撑爆。
    private const int ToolResultLimit = 24_000;

    private static string TrimToolResult(string text)
        => text.Length <= ToolResultLimit ? text
            : text[..ToolResultLimit] + "\n…（工具结果过长，已截断；需要后面的内容请用 start_line/line_count 继续读取）";

    /// <summary>
    /// 输出达到上限时，工具参数会在中途被截断，直接反序列化会让整轮任务失败。
    /// 带标记交给父进程，由它回一条「请分段写入」的提示给模型。
    /// </summary>
    private static Dictionary<string, object?> ParseArguments(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(json) ?? new();
        }
        catch (JsonException)
        {
            return new() { [AssistantToolArguments.InvalidMarker] = "工具参数不是完整的 JSON" };
        }
    }

    public bool HasFinalResponse { get; private set; }
    /// <summary>最近一次模型响应的形状，用于诊断“空回答”。</summary>
    public string LastShape { get; private set; } = "";
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = new List<AssistantModelMessage>();
        if (!string.IsNullOrWhiteSpace(options?.Instructions)) list.Add(new("system", options.Instructions));
        foreach (var message in messages)
        {
            var calls = message.Contents.OfType<FunctionCallContent>().Select(c =>
                new AssistantToolCall(c.CallId, c.Name, JsonSerializer.Serialize(c.Arguments ?? new Dictionary<string, object?>()))).ToArray();
            var results = message.Contents.OfType<FunctionResultContent>().ToArray();
            if (results.Length > 0)
                list.AddRange(results.Select(r => new AssistantModelMessage("tool", TrimToolResult(r.Result?.ToString() ?? ""), CallId: r.CallId)));
            else
            {
                var images = message.Contents.OfType<UriContent>().Select(c =>
                {
                    var parts = c.Uri.AbsolutePath.Trim('/').Split('/');
                    if (c.Uri.Scheme != "aiisland-attachment" || parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var id)) throw new InvalidDataException();
                    return new AssistantImageReference(id, c.MediaType, parts[1])
                    {
                        IsScreenshot = c.Uri.Query == "?screenshot=1"
                    };
                }).ToArray();
                list.Add(new(message.Role.Value, message.Text, calls.Length == 0 ? null : calls, Images: images.Length > 0 ? images : null));
            }
        }
        var tools = options?.Tools?.OfType<AIFunction>().Select(f => new AssistantToolDefinition(f.Name, f.Description, f.JsonSchema)).ToArray() ?? [];
        var result = await wire.CallAsync<AssistantModelResponse>("model", new AssistantModelRequest(list, tools,
            options?.ToolMode != ChatToolMode.None), cancellationToken);
        HasFinalResponse = result.Calls.Count == 0 && !string.IsNullOrWhiteSpace(result.Text);
        LastShape = $"calls={result.Calls.Count};text={result.Text.Length};finish={(result.Calls.Count > 0 ? "tool_calls" : "stop")}";
        var content = new List<AIContent>();
        if (result.Text.Length > 0) content.Add(new TextContent(result.Text));
        foreach (var call in result.Calls)
            content.Add(new FunctionCallContent(call.Id, call.Name, ParseArguments(call.Arguments)));
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, content))
        {
            ResponseId = Guid.NewGuid().ToString("N"),
            FinishReason = result.Calls.Count > 0 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
        };
    }
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }
    public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }
}
