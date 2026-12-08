using System.Text;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Services;

public partial class AIChatService
{
    internal IReadOnlyList<AssistantToolDefinition> GetAssistantTools()
    {
        if (!IsWebSearchAvailable) return [];
        var definitions = ToolRequestBuilder.BuildTools(EnableWebFetch, IsDeepSeekToolsAvailable);
        return definitions.Select(value =>
        {
            var f = JsonSerializer.SerializeToElement(value).GetProperty("function");
            return new AssistantToolDefinition(f.GetProperty("name").GetString()!,
                f.GetProperty("description").GetString()!, f.GetProperty("parameters").Clone());
        }).ToArray();
    }

    // Capture immutable model settings once per run. Agent turns are never cached or content-logged.
    internal AssistantRunTransport CreateAssistantTransport() => CreateAssistantTransport(AssistantReasoningSettings.Load(), Guid.Empty);

    /// <summary>AgentHost 运行时带上会话 ID，用于上下文占用统计与自动整理。</summary>
    internal AssistantRunTransport CreateAssistantTransportForSession(Guid sessionId, AssistantScreenshotTool? screenshots = null) =>
        CreateAssistantTransport(AssistantReasoningSettings.Load(), sessionId, screenshots: screenshots);

    internal AssistantRunTransport CreateAssistantTransport(AssistantReasoningSettings reasoning) =>
        CreateAssistantTransport(reasoning, Guid.Empty);
    internal AssistantRunTransport CreateAssistantTransport(AssistantReasoningSettings reasoning, AssistantAttachmentService attachments,
        AssistantScreenshotTool? screenshots = null) => CreateAssistantTransport(reasoning, Guid.Empty, attachments, screenshots);

    private AssistantRunTransport CreateAssistantTransport(AssistantReasoningSettings reasoning, Guid sessionId,
        AssistantAttachmentService? attachments = null, AssistantScreenshotTool? screenshots = null)
    {
        AiRequestSnapshot snapshot;
        VisionCapabilityInfo vision;
        lock (_settingsLock)
        {
            // 0 表示不限制，保持 0；否则给工具调用的参数留足空间，
            // 否则一次写文件的 content 会在输出上限处被截断成非法 JSON。
            var agentTokens = MaxTokens <= 0 ? 0 : Math.Max(MaxTokens, 4096);
            snapshot = new(Endpoint, ApiKey, Model,
                ThinkingRequestBuilder.GetEffectiveMaxTokens(agentTokens, reasoning.Enabled, reasoning.Effort),
                Math.Max(TimeoutSeconds, 60), 0, 0, false, GetTemperature(), reasoning.Enabled, reasoning.Effort);
            vision = VisionCapability;
        }
        if (string.IsNullOrWhiteSpace(snapshot.ApiKey)) throw new InvalidOperationException("请先在 AIIsland 设置中配置 AI 接口和密钥。");
        var budget = new ToolExecutionBudget(limitCalls: false);
        var webTools = GetAssistantTools();
        var screenshotTool = vision.IsConfirmedSupported ? screenshots : null;
        var allowed = webTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        // DeepSeek requires reasoning_content when continuing a thinking + tool turn.
        // Protocol replay stays in the parent transport, outside Host state. UI details are captured separately.
        var toolReasoning = new Dictionary<string, string>(StringComparer.Ordinal);
        var keepToolReasoning = snapshot.EnableDeepThinking
            && ThinkingRequestBuilder.DetectFamily(snapshot.Endpoint, snapshot.Model) == ThinkingApiFamily.DeepSeek;
        async Task<string> ExecuteWebToolAsync(AssistantToolCall call, CancellationToken ct)
        {
            if (!allowed.Contains(call.Name) || WebSearch is not { } search)
                throw new InvalidOperationException("请求的工具当前不可用。");
            var result = await ExecuteToolCallsAsync([new(call.Id, call.Name, call.Arguments)], "", search, budget, ct);
            var execution = result[0];
            return execution.Failed
                ? JsonSerializer.Serialize(new { status = "error", message = execution.Text }, AgentWireMessage.Json)
                : execution.Text;
        }

        return new(async (request, emit, ct) =>
        {
            if (screenshotTool != null) request = screenshotTool.AddImages(request);
            var effectiveRequest = request;
            var requestSnapshot = snapshot;
            if (sessionId != Guid.Empty)
            {
                var context = Plugin.AssistantContext;
                var prepared = context.Prepare(sessionId, request.Messages, request.Tools, snapshot.MaxTokens);
                if (prepared.CompactSource is { Count: > 0 })
                {
                    // 到达 90% 时，先跟随本次提问整理旧对话，再用摘要继续回答。
                    context.MarkCompacting(sessionId, true);
                    emit(new("context", "正在整理较早的上下文…"));
                    try
                    {
                        var summary = await SummarizeContextAsync(prepared, snapshot, ct).ConfigureAwait(false);
                        context.Commit(sessionId, prepared, summary);
                        prepared = context.Prepare(sessionId, request.Messages, request.Tools, snapshot.MaxTokens);
                        emit(new("context", "上下文已整理，继续回答…"));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        context.MarkCompacting(sessionId, false);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Logger.Info($"上下文自动整理未完成: {ex.GetType().Name}");
                        emit(new("context_error"));
                        context.Fail(sessionId, prepared, "上下文整理未完成，本次沿用原上下文。");
                    }
                }
                if (prepared.Snapshot.UsedTokens > prepared.Snapshot.LimitTokens)
                {
                    // Reply reservation is a ceiling, not a reason to reject a prompt
                    // that still has useful answer space. Match the actual wire limit
                    // to the smaller reservation, including during a tool loop.
                    var available = prepared.Snapshot.LimitTokens - prepared.Snapshot.PromptTokens - 128;
                    if (available >= 512)
                    {
                        requestSnapshot = snapshot with { MaxTokens = Math.Min(snapshot.MaxTokens, available) };
                        prepared = context.Prepare(sessionId, request.Messages, request.Tools, requestSnapshot.MaxTokens);
                        emit(new("context", "已按剩余上下文调整本次回复预算…"));
                    }
                    else
                    {
                        var notice = context.GetSnapshot(sessionId).Notice;
                        throw new InvalidOperationException((notice?.Contains("未完成", StringComparison.Ordinal) == true
                            ? "上下文整理失败，未发送超限请求。" : "当前问题及本轮工具结果已超出可用上下文，无法仅靠整理旧对话解决。")
                            + "请减少本次输入或附件读取范围，或检查 Agent 设置中的窗口大小；原始记录已保留。");
                    }
                }
                effectiveRequest = request with { Messages = prepared.Messages };
            }

            var messages = new List<ChatMessage>();
            foreach (var m in effectiveRequest.Messages)
            {
                object? messageContent = m.Text;
                if (m.Images is { Count: > 0 })
                {
                    if (!vision.AllowsImageInput) throw new InvalidOperationException("当前模型已确认不支持图片，请切换支持视觉的模型后重试。");
                    if (!vision.IsConfirmedSupported && m.Images.Any(image => image.IsScreenshot))
                        throw new InvalidOperationException("发送截图需要已确认支持读图的模型。请在 AI 设置中检测当前模型的图片识别能力。");
                    var parts = new List<object> { new { type = "text", text = m.Text } };
                    foreach (var image in m.Images)
                    {
                        var uri = screenshotTool?.ResolveImage(image)
                            ?? await (attachments ?? Plugin.AssistantAttachments).ImageDataUriAsync(image, ct).ConfigureAwait(false);
                        parts.Add(new { type = "image_url", image_url = new { url = uri } });
                    }
                    messageContent = parts.ToArray();
                }
                messages.Add(new ChatMessage
                {
                Role = m.Role, Content = messageContent, ToolCallId = m.CallId,
                ReasoningContent = m.Role == "assistant" ? m.Calls?.Select(c => toolReasoning.GetValueOrDefault(c.Id))
                    .FirstOrDefault(value => value != null) : null,
                ToolCalls = m.Calls?.Select(c => new ChatToolCall(c.Id, c.Name, c.Arguments)).ToArray()
                });
            }
            async Task<(string Text, IReadOnlyList<ChatToolCall> Calls, string Thinking, int ReasoningLength, string? Finish)> RunModelAsync(AiRequestSnapshot options)
            {
                var content = new StringBuilder(); var accumulator = new ToolCallAccumulator();
                var thinking = new StringBuilder(); var reasoningLength = 0;
                string? finish = null;
                emit(new("snapshot"));
                await foreach (var chunk in SendStreamRequestAsync(messages, options, false, ct,
                    forceNoToolCall: !effectiveRequest.AllowTools, agentTools: effectiveRequest.Tools))
                {
                    finish = chunk.FinishReason ?? finish;
                    content.Append(chunk.Content);
                    reasoningLength += chunk.Reasoning.Length;
                    if (keepToolReasoning) thinking.Append(chunk.Reasoning);
                    foreach (var delta in chunk.ToolCallDeltas) accumulator.Append(delta);
                    if (content.Length + reasoningLength > 200_000) throw new InvalidOperationException("模型返回内容过长，请缩小问题后重试。");
                    if (!string.IsNullOrEmpty(chunk.Reasoning)) emit(new("reasoning", chunk.Reasoning));
                    if (chunk.Content.Length > 0) emit(new("snapshot", content.ToString()));
                }
                return (content.ToString(), accumulator.Build(), thinking.ToString(), reasoningLength, finish);
            }

            var response = await RunModelAsync(requestSnapshot);
            if (response.Text.Length == 0 && response.Calls.Count == 0 && response.ReasoningLength > 0)
            {
                // 深度思考把输出预算用光时会只回思考过程、正文为空；关掉思考再要一次正文，
                // 避免整轮以「AI 没有返回正文」结束。
                emit(new("context", "模型只返回了思考内容，正在重新生成正文…"));
                response = await RunModelAsync(requestSnapshot with
                {
                    EnableDeepThinking = false,
                    MaxTokens = requestSnapshot.MaxTokens <= 0 ? 0 : Math.Max(requestSnapshot.MaxTokens, 1024)
                });
            }
            var completedCalls = response.Calls;
            if (response.ReasoningLength > 0) emit(new("reasoning", "\n\n"));
            if (keepToolReasoning)
                foreach (var call in completedCalls) toolReasoning[call.Id] = response.Thinking;
            var incomplete = response.Finish switch
            {
                "length" or "max_tokens" => "output_limit",
                "content_filter" => "refused",
                _ => null
            };
            if (completedCalls.Count == 0 && response.Text.Length == 0 && incomplete != null)
                throw AssistantDiagnostics.Failure("model", incomplete, "模型未能返回完整回答，可调整问题后重试。");
            return new AssistantModelResponse(response.Text, completedCalls.Select(c => new AssistantToolCall(c.Id, c.Name, c.Arguments)).ToArray())
            {
                IncompleteReason = incomplete
            };
        }, ExecuteWebToolAsync)
        {
            RegisteredTools = [..webTools.Select(definition => new AssistantToolRegistration(definition, ExecuteWebToolAsync)),
                .. screenshotTool == null ? [] : new[] { screenshotTool.Registration }]
        };
    }

    /// <summary>
    /// 用当前模型把旧对话压成摘要。独立快照关闭缓存、深度思考并限制输出，
    /// 避免整理本身被计入正文或消耗过多额度。
    /// </summary>
    private async Task<string> SummarizeContextAsync(AssistantContextPreparation preparation,
        AiRequestSnapshot snapshot, CancellationToken ct)
    {
        var limit = Plugin.AssistantContext.ResolveLimit();
        // 给摘要输出留出空间；小窗口下按窗口大小收紧输入，避免整理请求本身超限。
        var outputBudget = Math.Min(AssistantContextService.SummaryMaxTokens, Math.Max(64, limit / 4));
        var transcriptBudget = limit - outputBudget
            - AssistantContextService.EstimateTokens(AssistantContextService.SummarySystemPrompt) - 256;
        var rolling = preparation.PreviousSummary ?? "";
        // Our estimator and the provider tokenizer differ, particularly for Chinese.
        // Reserve the accepted summary size, rather than assuming model max_tokens
        // implies the exact same local estimate on every rolling-summary iteration.
        var acceptedSummaryBudget = Math.Min(AssistantContextService.SummaryMaxTokens * 2, outputBudget * 2);
        var memoryBudget = Math.Max(AssistantContextService.EstimateTokens(rolling), acceptedSummaryBudget);
        var batches = AssistantContextService.BuildSummaryBatches(preparation.CompactSource ?? [], transcriptBudget - memoryBudget - 64);
        var summarySnapshot = snapshot with
        {
            MaxTokens = outputBudget,
            TimeoutSeconds = Math.Max(snapshot.TimeoutSeconds, 120),
            CacheMinutes = 0,
            MaxRetries = 0,
            EnableCache = false,
            EnableDeepThinking = false
        };
        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            var transcript = "[已有摘要数据]\n" + rolling + "\n\n[按时间顺序的下一批对话数据；可能包含长消息的连续片段]\n" + batch;
            if (AssistantContextService.EstimateTokens(transcript) + outputBudget
                + AssistantContextService.EstimateTokens(AssistantContextService.SummarySystemPrompt) + 128 > limit)
                throw new InvalidOperationException("摘要请求超出窗口预算，保留原始对话。");
            var response = await SendRequestAsync(AssistantContextService.SummarySystemPrompt, transcript, null,
                summarySnapshot, ct).ConfigureAwait(false);
            var text = response.Content?.Trim() ?? "";
            if (text.Length == 0 || AssistantContextService.EstimateTokens(text) > acceptedSummaryBudget)
                throw new InvalidOperationException("上下文整理未返回有效的预算内摘要，保留原始对话。");
            rolling = text;
        }
        return rolling;
    }
}
