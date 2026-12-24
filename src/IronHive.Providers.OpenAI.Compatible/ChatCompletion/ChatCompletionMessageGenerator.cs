using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;
using IronHiveMessage = IronHive.Abstractions.Messages.Message;
using IronHiveMessageRole = IronHive.Abstractions.Messages.MessageRole;
using ChatMessage = IronHive.Providers.OpenAI.Compatible.ChatCompletion.ChatMessage;

namespace IronHive.Providers.OpenAI.Compatible.ChatCompletion;

/// <summary>
/// Message generator targeting the OpenAI <b>Chat Completions</b> API (<c>POST /v1/chat/completions</c>) — the
/// de-facto standard OpenAI-compatible / self-hosted servers (Ollama, LM Studio, vLLM, llama.cpp server, GPUStack)
/// implement. Used exclusively by this package, via <see cref="OpenAICompatibleMessageGenerator"/> (which
/// serves both <see cref="OpenAICompatibleConfig"/> and <see cref="GpuStack.GpuStackConfig"/>); first-party
/// OpenAI always uses the Responses API (<see cref="IronHive.Providers.OpenAI.OpenAIMessageGenerator"/>) instead.
/// <para>
/// Talks raw HTTP/JSON (<see cref="ChatCompletionHttpClient"/>) rather than the OpenAI SDK. Compatible servers
/// commonly emit a <c>reasoning_content</c> (or <c>reasoning</c>) field on reasoning-capable models that the
/// SDK's typed models have no slot for and no raw-JSON escape hatch to recover during streaming — see
/// <see cref="ChatCompletionHttpClient"/> for details. Owning the JSON directly also lets vendor sampling
/// extensions (e.g. vLLM's <c>thinking_token_budget</c>) ride along in the request body.
/// </para>
/// </summary>
public class ChatCompletionMessageGenerator : IMessageGenerator
{
    // What a non-text tool-result block becomes on the plain-string tool message (unless an image is carried).
    private const string UnsupportedToolResultContent = "[unsupported content omitted — not supported in this provider's tool-result format]";

    private readonly ChatCompletionHttpClient _client;
    private readonly ReasoningEffortNegotiation _reasoningEffort = new();
    private readonly SamplingParameterNegotiation _samplingParameters = new();
    private readonly ResponseFormatNegotiation _responseFormat = new();

    public ChatCompletionMessageGenerator(string apiKey)
        : this(new OpenAIConfig { ApiKey = apiKey })
    { }

    public ChatCompletionMessageGenerator(OpenAIConfig config)
    {
        _client = new ChatCompletionHttpClient(config);
    }

    /// <summary>
    /// Which output-length parameter goes on the wire. Defaults to <c>max_completion_tokens</c>,
    /// which is what this generator has always sent — existing callers see no change.
    /// </summary>
    /// <remarks>
    /// A server that does not recognise the name it receives ignores it silently, so the limit is
    /// dropped without an error and the caller only sees an unexpectedly long response. See
    /// <see cref="Compatible.TokenLimitParameter"/> for why there is no name that works everywhere.
    /// </remarks>
    public TokenLimitParameter TokenLimitParameter { get; set; } = TokenLimitParameter.MaxCompletionTokens;

    /// <inheritdoc cref="OpenAICompatibleConfig.CarryImageToolResultsAsUserMessage"/>
    public bool CarryImageToolResultsAsUserMessage { get; set; }

    /// <inheritdoc cref="OpenAICompatibleConfig.InstructionsPlacement"/>
    public InstructionsPlacement InstructionsPlacement { get; set; }

    /// <inheritdoc cref="OpenAICompatibleConfig.StripNullFromSchemaTypeLists"/>
    internal bool StripNullFromSchemaTypeLists { get; set; }

    /// <inheritdoc />
    public void Dispose()
    {
        _client.Dispose();
        GC.SuppressFinalize(this);
    }

    // How many times one call is sent again in a changed shape. A server names one thing per 400, and one call can need its
    // reasoning effort moved and more than one sampling parameter left out - or, for a 400 that names nothing, the sampling
    // values left out, the effort moved and the format left out.
    private const int MaxAdaptations = 3;

    /// <summary>
    /// Posts the request; when the server refuses the shape of <c>reasoning_effort</c> (<see cref="ReasoningEffortNegotiation"/>)
    /// a sampling parameter (<see cref="SamplingParameterNegotiation"/>) or the response format (<see cref="ResponseFormatNegotiation"/>)
    /// posts it again in the shape it asked for - at most
    /// <see cref="MaxAdaptations"/> times, each one a change to the request. What is already known about the model is applied first.
    /// </summary>
    private async Task<ChatCompletionResponse> PostNegotiatedAsync(
        ChatCompletionRequest request,
        IDictionary<string, string>? headers,
        List<MessageWarning> warnings,
        CancellationToken cancellationToken)
    {
        // In this order: what is known about a sampling parameter depends on whether the request reasons.
        var effort = new ReasoningEffortNegotiation.Call(request);
        _reasoningEffort.Apply(request);
        var sampling = _samplingParameters.Begin(request);
        var format = _responseFormat.Begin(request);
        for (var adaptations = 0; ; adaptations++)
        {
            try
            {
                var response = await _client.PostAsync(request, headers, cancellationToken);
                Answered(request, sampling, format, effort, warnings);
                return response;
            }
            catch (ProviderHttpException ex) when (
                adaptations < MaxAdaptations && !cancellationToken.IsCancellationRequested && TryAdapt(request, ex, warnings, sampling, format, effort))
            {
                // The request changed: it goes again.
            }
        }
    }

    /// <summary>
    /// The streaming counterpart: a refusal arrives as the response starts, before any chunk, so the same retries apply
    /// to the first read - never once a chunk has been handed on.
    /// </summary>
    private async IAsyncEnumerable<StreamingChatCompletionResponse> PostStreamingNegotiatedAsync(
        ChatCompletionRequest request,
        IDictionary<string, string>? headers,
        List<MessageWarning> warnings,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // In this order: what is known about a sampling parameter depends on whether the request reasons.
        var effort = new ReasoningEffortNegotiation.Call(request);
        _reasoningEffort.Apply(request);
        var sampling = _samplingParameters.Begin(request);
        var format = _responseFormat.Begin(request);
        var chunks = _client.PostStreamingAsync(request, headers, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            bool more;
            for (var adaptations = 0; ; adaptations++)
            {
                try
                {
                    more = await chunks.MoveNextAsync();
                    break;
                }
                catch (ProviderHttpException ex) when (
                    adaptations < MaxAdaptations && !cancellationToken.IsCancellationRequested && TryAdapt(request, ex, warnings, sampling, format, effort))
                {
                    await chunks.DisposeAsync();
                    chunks = _client.PostStreamingAsync(request, headers, cancellationToken).GetAsyncEnumerator(cancellationToken);
                }
            }

            Answered(request, sampling, format, effort, warnings);
            while (more)
            {
                yield return chunks.Current;
                more = await chunks.MoveNextAsync();
            }
        }
        finally
        {
            await chunks.DisposeAsync();
        }
    }

    // One 400 is answered by one negotiation: each returns true only when it changed the request. When the reasoning
    // negotiation moved the effort, what is known about sampling for the new shape is applied before the request goes again.
    // A 400 that names nothing is answered by the sampling negotiation first (when the request carries sampling values), then
    // by moving the reasoning effort, then by the response format one.
    private bool TryAdapt(
        ChatCompletionRequest request,
        ProviderHttpException refusal,
        List<MessageWarning> warnings,
        SamplingParameterNegotiation.Call sampling,
        ResponseFormatNegotiation.Call format,
        ReasoningEffortNegotiation.Call effort)
    {
        if (_reasoningEffort.TryAdapt(request, refusal, warnings))
        {
            _samplingParameters.Reapply(request, sampling);
            _responseFormat.Reapply(request, format);
            return true;
        }

        if (SamplingParameterNegotiation.TryAdapt(request, refusal, sampling))
        {
            return true;
        }

        if (ReasoningEffortNegotiation.TryAdaptUnnamed(request, refusal, effort, sampling))
        {
            // The effort moved: what is known about sampling and the format for the new shape is applied before it goes again.
            _samplingParameters.Reapply(request, sampling);
            _responseFormat.Reapply(request, format);
            return true;
        }

        return ResponseFormatNegotiation.TryAdapt(request, refusal, format, sampling, effort);
    }

    private void Answered(
        ChatCompletionRequest request,
        SamplingParameterNegotiation.Call sampling,
        ResponseFormatNegotiation.Call format,
        ReasoningEffortNegotiation.Call effort,
        List<MessageWarning> warnings)
    {
        _samplingParameters.Answered(request.Model, sampling, warnings);
        _reasoningEffort.Answered(effort, warnings);
        _responseFormat.Answered(request.Model, format, warnings);
    }

    /// <inheritdoc />
    public async Task<MessageResponse> GenerateMessageAsync(
        MessageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<MessageWarning>();
        var req = BuildRequest(request, TokenLimitParameter, CarryImageToolResultsAsUserMessage, InstructionsPlacement, StripNullFromSchemaTypeLists, warnings);
        var res = await PostNegotiatedAsync(req, request.Headers, warnings, cancellationToken);
        var choice = res.Choices?.FirstOrDefault();
        var content = new List<MessageContent>();

        var reasoning = ExtractReasoning(res.ExtraBody, "message");
        if (!string.IsNullOrWhiteSpace(reasoning))
            content.Add(new ThinkingMessageContent { Value = reasoning });

        var text = choice?.Message?.Content;
        if (!string.IsNullOrWhiteSpace(text))
            content.Add(new TextMessageContent { Value = text });

        // A model that declines says so in `refusal`, with no content and the finish reason of an ordinary answer.
        var refusal = choice?.Message?.Refusal;
        if (!string.IsNullOrWhiteSpace(refusal))
            content.Add(new TextMessageContent { Value = refusal });

        foreach (var tool in choice?.Message?.ToolCalls ?? [])
        {
            var name = tool.Function?.Name ?? string.Empty;
            content.Add(new ToolMessageContent
            {
                Id = tool.Id ?? $"tool_{Guid.NewGuid().ToShort()}",
                Name = name,
                Input = tool.Function?.Arguments ?? string.Empty,
                IsApproved = request.Tools?.TryGet(name, out var t) != true || t?.RequiresApproval == false
            });
        }

        var reason = MapFinishReason(choice?.FinishReason, !string.IsNullOrWhiteSpace(refusal));
        if (content.OfType<ToolMessageContent>().Any())
            reason = MessageDoneReason.ToolCall;

        return new MessageResponse
        {
            ResponseId = res.Id,
            DoneReason = reason,
            Warnings = warnings.Count > 0 ? warnings : null,
            Message = new IronHiveMessage
            {
                Role = IronHiveMessageRole.Assistant,
                Content = content,
            },
            TokenUsage = new MessageTokenUsage
            {
                InputTokens = res.Usage?.PromptTokens ?? 0,
                OutputTokens = res.Usage?.CompletionTokens ?? 0,
                CachedInputTokens = res.Usage?.PromptTokensDetails?.CachedTokens,
                CacheWriteInputTokens = res.Usage?.PromptTokensDetails?.CacheWriteTokens,
                ReasoningTokens = res.Usage?.CompletionTokensDetails?.ReasoningTokens,
            },
            ExtraBody = TopLevelExtras(res.ExtraBody, null),
            LogProbabilities = request.LogProbabilities is null ? null : ToLogProbabilities(choice?.Logprobs) ?? [],
            Model = res.Model,
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<StreamingMessageResponse> GenerateStreamingMessageAsync(
        MessageGenerationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var warnings = new List<MessageWarning>();
        var req = BuildRequest(request, TokenLimitParameter, CarryImageToolResultsAsUserMessage, InstructionsPlacement, StripNullFromSchemaTypeLists, warnings);

        var reason = MessageDoneReason.EndTurn;
        var usage = new MessageTokenUsage();
        var begun = false;
        // Every chunk repeats the completion id and model; the done frame carried neither, while
        // the buffered call carried the id — so MessageService's "<provider>_<id>" was empty on the
        // streaming path only (ChatCompletionEquivalenceTests).
        string? id = null;
        string? model = null;
        JsonObject? extraBody = null;
        // Collected only when asked for, so a response without them stays null rather than an empty list.
        var logProbabilities = request.LogProbabilities is null ? null : new List<TokenLogProbability>();

        // Chat Completions streams text as raw deltas and tool calls keyed by index; there are no explicit
        // block start/stop events. We synthesize the IronHive content-block protocol: assign each block a
        // sequential content index (Added before its Deltas). Thinking and text share a single "primary" slot
        // — closed as soon as the other starts, since a reasoning model finishes its reasoning phase before
        // the answer phase begins and the two never interleave mid-stream. Tool calls get independent,
        // never-mid-stream-closed indices (via toolIndexMap) so parallel tool calls streamed out of order stay
        // correctly separated. Anything still open when the stream ends is closed in the final flush.
        var primaryIndex = -1;
        var primaryKind = PrimaryContentKind.None;
        var toolIndexMap = new Dictionary<int, int>();
        var openIndexes = new List<int>();
        var completedIndexes = new HashSet<int>();
        var nextIndex = 0;

        var refused = false;
        var finished = false;
        var ended = false;
        await foreach (var chunk in PostStreamingNegotiatedAsync(req, request.Headers, warnings, cancellationToken))
        {
            if (!begun)
            {
                begun = true;
                yield return new StreamingMessageBeginResponse();
            }

            if (ReferenceEquals(chunk, StreamingChatCompletionResponse.EndOfStream))
            {
                ended = true;
                continue;
            }

            id ??= chunk.Id;
            model ??= chunk.Model;

            // reasoning_content (or reasoning) delta, surfaced via ExtraBody since no typed model exposes it.
            var reasoningDelta = ExtractReasoning(chunk.ExtraBody, "delta");
            if (!string.IsNullOrEmpty(reasoningDelta))
            {
                if (primaryKind != PrimaryContentKind.Thinking)
                {
                    if (primaryKind != PrimaryContentKind.None)
                    {
                        completedIndexes.Add(primaryIndex);
                        yield return new StreamingContentCompletedResponse { Index = primaryIndex };
                    }

                    primaryIndex = nextIndex++;
                    primaryKind = PrimaryContentKind.Thinking;
                    openIndexes.Add(primaryIndex);
                    yield return new StreamingContentAddedResponse
                    {
                        Index = primaryIndex,
                        Content = new ThinkingMessageContent { Value = string.Empty }
                    };
                }

                yield return new StreamingContentDeltaResponse
                {
                    Index = primaryIndex,
                    Delta = new ThinkingDeltaContent { Data = reasoningDelta }
                };
            }

            var choice = chunk.Choices?.FirstOrDefault();
            var delta = choice?.Delta;

            // A refusal streams in its own field; to the reader it is the text of the reply.
            if (!string.IsNullOrEmpty(delta?.Refusal))
            {
                refused = true;
                if (reason != MessageDoneReason.ToolCall)
                    reason = MessageDoneReason.ContentFilter;
            }
            var textDelta = delta?.Content + delta?.Refusal;

            if (!string.IsNullOrEmpty(textDelta))
            {
                if (primaryKind != PrimaryContentKind.Text)
                {
                    if (primaryKind != PrimaryContentKind.None)
                    {
                        completedIndexes.Add(primaryIndex);
                        yield return new StreamingContentCompletedResponse { Index = primaryIndex };
                    }

                    primaryIndex = nextIndex++;
                    primaryKind = PrimaryContentKind.Text;
                    openIndexes.Add(primaryIndex);
                    yield return new StreamingContentAddedResponse
                    {
                        Index = primaryIndex,
                        Content = new TextMessageContent { Value = string.Empty }
                    };
                }

                // Each chunk's logprobs are the tokens of its content delta.
                var tokens = logProbabilities is null ? null : ToLogProbabilities(choice?.Logprobs);
                if (tokens is not null)
                    logProbabilities!.AddRange(tokens);

                yield return new StreamingContentDeltaResponse
                {
                    Index = primaryIndex,
                    Delta = new TextDeltaContent { Value = textDelta },
                    LogProbabilities = tokens
                };
            }

            if (delta?.ToolCalls is { } toolCalls && toolCalls.Count > 0 && primaryKind != PrimaryContentKind.None)
            {
                completedIndexes.Add(primaryIndex);
                yield return new StreamingContentCompletedResponse { Index = primaryIndex };
                primaryKind = PrimaryContentKind.None;
            }

            foreach (var tcu in delta?.ToolCalls ?? [])
            {
                var toolCallIndex = tcu.Index ?? 0;
                if (!toolIndexMap.TryGetValue(toolCallIndex, out var ci))
                {
                    ci = nextIndex++;
                    toolIndexMap[toolCallIndex] = ci;
                    openIndexes.Add(ci);
                    reason = MessageDoneReason.ToolCall;

                    var name = tcu.Function?.Name ?? string.Empty;
                    yield return new StreamingContentAddedResponse
                    {
                        Index = ci,
                        Content = new ToolMessageContent
                        {
                            Id = tcu.Id ?? $"tool_{Guid.NewGuid().ToShort()}",
                            Name = name,
                            IsApproved = request.Tools?.TryGet(name, out var t) != true || t?.RequiresApproval == false
                        }
                    };
                }

                var argsChunk = tcu.Function?.Arguments;
                if (!string.IsNullOrEmpty(argsChunk))
                {
                    yield return new StreamingContentDeltaResponse
                    {
                        Index = ci,
                        Delta = new ToolDeltaContent { Input = argsChunk }
                    };
                }
            }

            if (choice?.FinishReason != null)
            {
                finished = true;
                if (reason != MessageDoneReason.ToolCall)
                    reason = MapFinishReason(choice.FinishReason, refused);
            }

            if (chunk.Usage != null)
            {
                usage.InputTokens = chunk.Usage.PromptTokens;
                usage.OutputTokens = chunk.Usage.CompletionTokens;
                usage.CachedInputTokens = chunk.Usage.PromptTokensDetails?.CachedTokens;
                usage.CacheWriteInputTokens = chunk.Usage.PromptTokensDetails?.CacheWriteTokens;
                usage.ReasoningTokens = chunk.Usage.CompletionTokensDetails?.ReasoningTokens;
            }

            // Servers report whole-response fields on a chunk of their own (llama.cpp: `timings` on the last one).
            extraBody = TopLevelExtras(chunk.ExtraBody, extraBody);
        }

        // A server ends a choice with a finish_reason and the stream with `data: [DONE]`. A stream that closed with
        // neither was cut off — the connection dropped, or a proxy ended it — and what arrived is not the whole answer.
        // [DONE] alone (some gateways and test servers omit finish_reason) is complete: the done reason is then
        // ToolCall when calls arrived, else EndTurn.
        if (!finished && !ended)
            throw new ProviderResponseException("The chat completion stream ended without a finish_reason; the response is incomplete.");

        foreach (var idx in openIndexes)
        {
            if (completedIndexes.Add(idx))
                yield return new StreamingContentCompletedResponse { Index = idx };
        }

        yield return new StreamingMessageDoneResponse
        {
            ResponseId = id,
            DoneReason = reason,
            Warnings = warnings.Count > 0 ? warnings : null,
            Model = model,
            TokenUsage = usage,
            ExtraBody = extraBody,
            LogProbabilities = logProbabilities,
        };
    }

    /// <summary>
    /// The choice's content-token log probabilities in IronHive's shape, or null when it carried none. A <c>null</c>
    /// logprob is a zero probability (JSON cannot write −∞), so it reads as <see cref="double.NegativeInfinity"/>.
    /// </summary>
    internal static List<TokenLogProbability>? ToLogProbabilities(ChatLogprobs? logprobs)
        => logprobs?.Content?.Select(t => new TokenLogProbability(
                t.Token ?? string.Empty,
                t.Logprob ?? double.NegativeInfinity,
                (t.TopLogprobs ?? []).Select(a => new TokenAlternative(a.Token ?? string.Empty, a.Logprob ?? double.NegativeInfinity)).ToList()))
            .ToList();

    /// <summary>
    /// The top-level unmapped fields of a response (or chunk) merged into <paramref name="into"/>, the later value
    /// winning. Left out: <c>choices</c>, whose unmapped fields are per-choice (e.g. <c>reasoning_content</c>, already
    /// turned into content) and, when streaming, per-token; and the envelope fields <c>object</c> and <c>created</c>,
    /// which every Chat Completions response carries and which say nothing about this one.
    /// </summary>
    internal static JsonObject? TopLevelExtras(JsonObject? extras, JsonObject? into)
    {
        if (extras is null)
            return into;

        foreach (var (key, value) in extras)
        {
            if (key is "choices" or "object" or "created")
                continue;
            into ??= new JsonObject();
            into[key] = value?.DeepClone();
        }

        return into;
    }

    private enum PrimaryContentKind { None, Thinking, Text }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">
    /// Always thrown. Chat Completions exposes no token-count endpoint, and compatible servers serve arbitrary
    /// model families (Llama, Qwen, DeepSeek, ...) with unrelated tokenizers — there is no single correct
    /// answer to give here. Override this method with a server-specific implementation if you need one (e.g.
    /// llama.cpp/vLLM's <c>/tokenize</c> endpoint).
    /// </exception>
    public virtual Task<int> CountTokensAsync(
        MessageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException(
            $"{nameof(ChatCompletionMessageGenerator)} does not support token counting: Chat Completions has " +
            "no token-count endpoint, and compatible servers serve arbitrary model families with unrelated " +
            "tokenizers, so no single implementation here would be accurate. Override CountTokensAsync with " +
            "a server-specific implementation (e.g. llama.cpp/vLLM's /tokenize endpoint) if you need one.");
    }

    /// <summary>
    /// A copy of <paramref name="schema"/> with <c>"null"</c> removed from every <c>type</c> list, at every depth (properties,
    /// array items, combinators); a list left with one type becomes that type. The caller's schema is not changed; a
    /// schema that is not JSON (<see cref="JsonNode"/> or <see cref="JsonElement"/>) is returned as it is.
    /// </summary>
    internal static object StripNullFromTypeLists(object schema)
    {
        JsonNode? copy = schema switch
        {
            JsonNode node => node.DeepClone(),
            JsonElement element => JsonNode.Parse(element.GetRawText()),
            _ => null,
        };
        if (copy is null)
            return schema;
        Strip(copy);
        return copy;

        static void Strip(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["type"] is JsonArray types)
                    {
                        var kept = types.Where(t => t?.GetValueKind() != JsonValueKind.String || t.GetValue<string>() != "null")
                            .Select(t => t?.DeepClone()).ToList();
                        if (kept.Count == 1)
                            obj["type"] = kept[0];
                        else if (kept.Count > 1 && kept.Count < types.Count)
                            obj["type"] = new JsonArray([.. kept]);
                    }
                    foreach (var (_, child) in obj.ToList())
                        Strip(child);
                    break;
                case JsonArray array:
                    foreach (var child in array)
                        Strip(child);
                    break;
            }
        }
    }

    internal static ChatCompletionRequest BuildRequest(
        MessageGenerationRequest request,
        TokenLimitParameter tokenLimitParameter = TokenLimitParameter.MaxCompletionTokens,
        bool carryImageToolResults = false,
        InstructionsPlacement instructionsPlacement = InstructionsPlacement.SystemAppend,
        bool stripNullFromSchemaTypeLists = false,
        List<MessageWarning>? warnings = null)
    {
        // The budget fits inside MaxTokens, which reasoning and answer share: a budget the cap cannot hold leaves no answer.
        // When no budget fits, reasoning is turned off for this request — a short answer instead of none.
        int? budget = request.ThinkingEffort is { } effort ? ThinkingBudget.FitWithin(EffortBudget(effort), request.MaxTokens) : null;
        var enabledReasoning = budget > 0;
        if (request.ThinkingEffort is not null and not MessageThinkingEffort.None && !enabledReasoning)
        {
            // Reasoning was asked for and the cap leaves it no room: the request goes out with reasoning off, not as asked.
            warnings?.Add(MessageWarning.ThinkingNotApplied(1, request.MaxTokens));
        }

        // Only the selected spelling is populated; the other stays null and the serializer omits it,
        // so a server never receives a name the caller did not ask for.
        var sendsNewName = tokenLimitParameter is TokenLimitParameter.MaxCompletionTokens or TokenLimitParameter.Both;
        var sendsOldName = tokenLimitParameter is TokenLimitParameter.MaxTokens or TokenLimitParameter.Both;

        // A turn that may not call tools ("answer now", the last round of an agent loop) carries no definitions, and an
        // earlier tool call reaches it as a plain record. Shown a call in the template's own call syntax - or a declared
        // catalog - a model can still decide to call; with tool_choice:"none" the server's call parser is off, so that
        // call arrives as answer text. On small local models served by llama-server, leaving out only the definitions
        // lowered how often that happened but did not stop it; turning the history's calls into a record is what did,
        // almost always. With no tool call left in the history nothing needs the definitions, so a server that validates
        // the history against them (an Anthropic-backed gateway refuses assistant tool calls without them) has nothing
        // to refuse.
        var answerOnly = request.ToolChoice is NoneToolChoice;
        var built = new ChatCompletionRequest
        {
            Model = request.Model,
            Messages = BuildMessages(request, carryImageToolResults, instructionsPlacement, toolHistoryAsRecord: answerOnly),
            Logprobs = request.LogProbabilities is null ? null : true,
            TopLogprobs = request.LogProbabilities is { TopAlternatives: > 0 } lp ? lp.TopAlternatives : null,
            MaxCompletionTokens = sendsNewName ? request.MaxTokens : null,
            MaxTokens = sendsOldName ? request.MaxTokens : null,
            Temperature = request.Temperature,
            TopP = request.TopP,
            TopK = request.TopK,
            Stop = request.StopSequences,
            ResponseFormat = BuildResponseFormat(request),
            Tools = answerOnly
                ? null
                : (request.ToolChoice is FunctionToolChoice { Names.Count: > 1 } multi
                    ? request.Tools?.FilterBy(multi.Names)
                    : request.Tools)?.Select(t => new ChatTool
                {
                    Function = new ChatTool.FunctionSchema
                    {
                        Name = t.UniqueName,
                        Description = t.Description,
                        Parameters = t.Parameters is null
                            ? new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject()
                            }
                            : stripNullFromSchemaTypeLists ? StripNullFromTypeLists(t.Parameters) : t.Parameters
                    }
                }),
            ToolChoice = BuildToolChoice(request.ToolChoice),
            ParallelToolCalls = request.Tools is { Count: > 0 } && request.ToolChoice is not NoneToolChoice
                ? request.AllowParallelToolCalls
                : null,
            ReasoningEffort = request.ThinkingEffort switch
            {
                null => null,
                _ when !enabledReasoning => ChatReasoningEffort.None,
                MessageThinkingEffort.None => ChatReasoningEffort.None,
                MessageThinkingEffort.Minimal => ChatReasoningEffort.Minimal,
                MessageThinkingEffort.Low => ChatReasoningEffort.Low,
                MessageThinkingEffort.Medium => ChatReasoningEffort.Medium,
                MessageThinkingEffort.High => ChatReasoningEffort.High,
                MessageThinkingEffort.XHigh => ChatReasoningEffort.Xhigh,
                _ => null
            },
            // Vendor extensions for hybrid-reasoning open-weight models served over Chat Completions.
            // https://docs.vllm.ai/en/latest/features/reasoning_outputs/
            //
            // Sent only when the caller said something about reasoning. A request that leaves
            // ThinkingEffort unset is not a request to disable reasoning — but this block spelled it as
            // one (budget 0, enable_thinking false), so a server whose model reasons by default was told
            // to stop by every caller who had never heard of the setting. "Said nothing" and "said no"
            // are different instructions, and only the second belongs on the wire.
            //
            // The budget goes out under each name a common server reads: vLLM's thinking_token_budget, llama.cpp's
            // reasoning_budget_tokens and its alias thinking_budget_tokens. A server ignores the names it does not know;
            // under one name only, llama.cpp (incl. GPUStack) never applied it and a thinking model spent the whole
            // output cap on reasoning.
            ExtraBody = budget is not { } sent ? null : new JsonObject
            {
                ["thinking_token_budget"] = sent,
                ["reasoning_budget_tokens"] = sent,
                ["thinking_budget_tokens"] = sent,
                ["chat_template_kwargs"] = new JsonObject
                {
                    ["thinking"] = enabledReasoning,        // DeepSeek, IBM Granite
                    ["enable_thinking"] = enabledReasoning,  // Qwen
                }
            }
        };

        // The caller's fields go over this library's: they are the more specific instruction. The payload's own
        // ExtraBody is deep-merged into the serialized body, so a caller field can also replace a typed one.
        if (request.ExtraBody is { Count: > 0 } callerExtras)
        {
            built.ExtraBody ??= new JsonObject();
            JsonObjectMerge.DeepMerge(built.ExtraBody, callerExtras);
        }

        return built;
    }

    /// <summary>
    /// Builds the OpenAI-compatible <c>tool_choice</c> wire value: omitted (null, server default
    /// "auto") for <see cref="AutoToolChoice"/> or an unset choice, a bare string for
    /// <c>none</c>/<c>required</c>, or <c>{"type":"function","function":{"name":...}}</c> to force
    /// one named function. A <see cref="FunctionToolChoice"/> naming more than one function has no
    /// native wire representation here — it degrades to <c>"required"</c> combined with the outgoing
    /// <c>tools</c> array already filtered down to just those names (see <see cref="BuildRequest"/>),
    /// the closest available approximation of "force one of this set".
    /// </summary>
    internal static JsonNode? BuildToolChoice(ToolChoice? toolChoice) => toolChoice switch
    {
        null or AutoToolChoice => null,
        NoneToolChoice => JsonValue.Create("none"),
        RequiredToolChoice => JsonValue.Create("required"),
        FunctionToolChoice { Names.Count: 1 } f => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = f.Names.First() }
        },
        FunctionToolChoice => JsonValue.Create("required"),
        _ => null
    };

    /// <summary>
    /// The reasoning-token budget for an effort level (0 = no reasoning), before it is fitted inside
    /// <see cref="MessageGenerationRequest.MaxTokens"/> (<see cref="ThinkingBudget.FitWithin"/>).
    /// </summary>
    internal static int EffortBudget(MessageThinkingEffort effort) => effort switch
    {
        MessageThinkingEffort.None => 0,
        MessageThinkingEffort.Minimal => 256,
        MessageThinkingEffort.Low => 512,
        MessageThinkingEffort.Medium => 1024,
        MessageThinkingEffort.High => 2048,
        MessageThinkingEffort.XHigh => 4096,
        _ => 0
    };

    private static ChatResponseFormat? BuildResponseFormat(MessageGenerationRequest request)
    {
        if (request.OutputFormat is not { } outputFormat)
            return null;

        if (outputFormat.Schema is not { } schema)
            return ChatResponseFormat.JsonObject();

        return ChatResponseFormat.ForJsonSchema(new ChatResponseFormat.JsonSchemaFormat
        {
            Name = "output",
            Schema = schema,
            Strict = false,
        });
    }

    internal static List<ChatMessage> BuildMessages(
        MessageGenerationRequest request,
        bool carryImageToolResults = false,
        InstructionsPlacement instructionsPlacement = InstructionsPlacement.SystemAppend,
        bool toolHistoryAsRecord = false)
    {
        var messages = new List<ChatMessage>();

        // The prompt leads; per-request instructions follow it — in the same system message, as a second one (which
        // templates that render the tools inside the first system turn place after the tools), or at the head of the
        // last user turn, after the prompt, the tools and the earlier turns in every template.
        var system = string.IsNullOrWhiteSpace(request.System) ? null : request.System;
        var instructions = string.IsNullOrWhiteSpace(request.Instructions) ? null : request.Instructions;
        var lastUser = instructions is not null && instructionsPlacement == InstructionsPlacement.LeadingUserTurn
            ? request.Messages.LastOrDefault(m => m.Role == IronHiveMessageRole.User)
            : null;
        if (lastUser is not null)
        {
            if (system is not null)
                messages.Add(new SystemChatMessage { Content = system });
        }
        else if (system is not null && instructions is not null && instructionsPlacement == InstructionsPlacement.SeparateSystemMessage)
        {
            messages.Add(new SystemChatMessage { Content = system });
            messages.Add(new SystemChatMessage { Content = instructions });
        }
        else if (system is not null || instructions is not null)
        {
            messages.Add(new SystemChatMessage
            {
                Content = system is not null && instructions is not null
                    ? $"{system}{Environment.NewLine}{Environment.NewLine}{instructions}"
                    : system ?? instructions!,
            });
        }

        foreach (var msg in request.Messages)
        {
            if (msg is { Role: IronHiveMessageRole.User } user)
            {
                var parts = new List<ChatMessageContent>();
                foreach (var item in user.Content)
                {
                    if (item is TextMessageContent text)
                    {
                        parts.Add(new TextChatMessageContent { Text = text.Value ?? string.Empty });
                    }
                    else if (item is ImageMessageContent image)
                    {
                        parts.Add(new ImageChatMessageContent
                        {
                            ImageUrl = new ImageChatMessageContent.ImageSource
                            {
                                Url = EnsureBase64Url(image),
                                Detail = "auto"
                            }
                        });
                    }
                    else if (item is AudioMessageContent audio)
                    {
                        parts.Add(new AudioChatMessageContent
                        {
                            InputAudio = new AudioChatMessageContent.AudioSource
                            {
                                Data = audio.Base64,
                                Format = audio.Format switch
                                {
                                    AudioFormat.Wav => "wav",
                                    AudioFormat.Mp3 => "mp3",
                                    _ => throw new NotSupportedException($"not supported audio format {audio.Format}")
                                }
                            }
                        });
                    }
                    else
                    {
                        throw new NotSupportedException($"The OpenAI-compatible provider does not support user message content of type {item.GetType().Name}.");
                    }
                }
                if (ReferenceEquals(msg, lastUser))
                    LeadWith(parts, instructions!);
                messages.Add(new UserChatMessage { Content = parts });
            }
            else if (msg is { Role: IronHiveMessageRole.Assistant } assistant)
            {
                foreach (var group in assistant.GroupContentByToolBoundary())
                {
                    string? text = null;
                    List<ChatToolCall>? toolCalls = null;
                    var toolOutputs = new List<(string Id, string Name, string Arguments, string Output)>();
                    var carriedImages = new List<(string Id, string Name, ImageMessageContent Image)>();

                    foreach (var content in group)
                    {
                        if (content is ThinkingMessageContent)
                        {
                            // Chat Completions has no reasoning-input block; prior thinking is not replayed.
                        }
                        else if (content is TextMessageContent textContent)
                        {
                            text = (text ?? string.Empty) + textContent.Value;
                        }
                        else if (content is ToolMessageContent tool)
                        {
                            var id = tool.Id ?? string.Empty;
                            toolCalls ??= [];
                            toolCalls.Add(new ChatToolCall
                            {
                                Id = id,
                                Function = new ChatToolCall.FunctionCall
                                {
                                    Name = tool.Name,
                                    Arguments = tool.Input ?? "{}"
                                }
                            });
                            // Chat Completions의 tool 역할 content는 wire상 plain string입니다(user와 달리
                            // content-part 배열 없음) — 텍스트는 그대로 이어붙이고, 비텍스트 콘텐츠는
                            // 설명 텍스트로 대체합니다.
                            var toolOutputText = tool.Output?.ToText(c => c is ImageMessageContent image && carryImageToolResults
                                ? CarryImage(carriedImages, id, tool.Name, image)
                                : UnsupportedToolResultContent) ?? string.Empty;
                            toolOutputs.Add((id, tool.Name, tool.Input ?? "{}", toolOutputText));
                        }
                        else
                        {
                            throw new NotSupportedException($"The OpenAI-compatible provider does not support assistant message content of type {content.GetType().Name}.");
                        }
                    }

                    if (toolCalls != null && toolHistoryAsRecord)
                    {
                        // The calls become part of the record of their results: no call syntax, nothing to imitate.
                        if (text != null)
                            messages.Add(new AssistantChatMessage { Content = text });
                        // One user message holds the round's results and their images; it joins the user message before
                        // it, so the roles still alternate (a template that checks that refuses user, user).
                        var previous = messages.Count > 0 ? messages[^1] as UserChatMessage : null;
                        var parts = previous?.Content.ToList() ?? [];
                        foreach (var (_, name, arguments, output) in toolOutputs)
                        {
                            parts.Add(new TextChatMessageContent
                            {
                                Text = (parts.Count > 0 ? "\n\n" : string.Empty) + $"[Result of the tool {name} run with {arguments}]\n{output}",
                            });
                        }
                        if (carriedImages.Count > 0)
                            parts.AddRange(CarriedImagesMessage(carriedImages).Content);
                        if (previous is not null)
                            messages[^1] = new UserChatMessage { Content = parts };
                        else
                            messages.Add(new UserChatMessage { Content = parts });
                    }
                    else if (toolCalls != null)
                    {
                        messages.Add(new AssistantChatMessage { Content = text, ToolCalls = toolCalls });
                        foreach (var (id, _, _, output) in toolOutputs)
                            messages.Add(new ToolChatMessage { ToolCallId = id, Content = output });

                        // After the round's last tool message: a message between two of them would break the
                        // tool_calls -> tool sequence the servers validate.
                        if (carriedImages.Count > 0)
                            messages.Add(CarriedImagesMessage(carriedImages));
                    }
                    else if (text != null)
                    {
                        messages.Add(new AssistantChatMessage { Content = text });
                    }
                }
            }
            else
            {
                throw new NotSupportedException($"The OpenAI-compatible provider does not support a message of type {msg.GetType().Name} (role {msg.Role}).");
            }
        }

        return MergeAdjacentTextTurns(messages);
    }

    /// <summary>
    /// Joins neighbouring text-only messages of one role (user with user, assistant with assistant) into one message, a
    /// blank line between. A turn that failed before any reply leaves the person's message without an answer, so the
    /// next request would carry <c>user, user</c> — a server whose chat template checks that roles alternate refuses it
    /// while rendering, and every later turn of that conversation fails the same way. A message that carries a tool call,
    /// a tool result or a non-text part (an image, audio) is never merged: the sequences the servers validate stay as built.
    /// </summary>
    internal static List<ChatMessage> MergeAdjacentTextTurns(List<ChatMessage> messages)
    {
        var merged = new List<ChatMessage>(messages.Count);
        foreach (var message in messages)
        {
            var previous = merged.Count > 0 ? merged[^1] : null;
            if (previous is UserChatMessage earlierUser && message is UserChatMessage user
                && earlierUser.Content.Count > 0 && user.Content.Count > 0
                && IsTextOnly(earlierUser) && IsTextOnly(user))
            {
                var parts = earlierUser.Content.ToList();
                var first = true;
                foreach (var part in user.Content.Cast<TextChatMessageContent>())
                {
                    parts.Add(new TextChatMessageContent { Text = first ? "\n\n" + part.Text : part.Text });
                    first = false;
                }
                merged[^1] = new UserChatMessage { Content = parts };
            }
            else if (previous is AssistantChatMessage earlierAssistant && message is AssistantChatMessage assistant
                && IsTextOnly(earlierAssistant) && IsTextOnly(assistant))
            {
                merged[^1] = new AssistantChatMessage { Content = earlierAssistant.Content + "\n\n" + assistant.Content };
            }
            else
            {
                merged.Add(message);
            }
        }
        return merged;
    }

    private static bool IsTextOnly(UserChatMessage message) =>
        message.Content.All(part => part is TextChatMessageContent);

    private static bool IsTextOnly(AssistantChatMessage message) =>
        message.Content is not null && message.ToolCalls is not { Count: > 0 };

    /// <summary>
    /// The done reason for a finish reason. A refusal ends with <c>stop</c>, like an answer; <paramref name="refused"/>
    /// tells the two apart.
    /// </summary>
    internal static MessageDoneReason MapFinishReason(ChatFinishReason? reason, bool refused = false) => reason switch
    {
        ChatFinishReason.ToolCalls => MessageDoneReason.ToolCall,
        ChatFinishReason.Stop or null when refused => MessageDoneReason.ContentFilter,
        ChatFinishReason.Stop => MessageDoneReason.EndTurn,
        ChatFinishReason.Length => MessageDoneReason.MaxTokens,
        ChatFinishReason.ContentFilter => MessageDoneReason.ContentFilter,
        _ => MessageDoneReason.Unknown,
    };

    /// <summary>Reads the vendor <c>reasoning_content</c> (or <c>reasoning</c>) field OpenAI's own schema has
    /// no slot for, from the given choice container ("message" for non-streaming, "delta" while streaming).</summary>
    private static string? ExtractReasoning(JsonObject? extraBody, string container)
    {
        var node = extraBody?["choices"]?[0]?[container];
        return node?["reasoning_content"]?.GetValue<string>() ?? node?["reasoning"]?.GetValue<string>();
    }

    private static string CarryImage(List<(string Id, string Name, ImageMessageContent Image)> carried, string id, string name, ImageMessageContent image)
    {
        carried.Add((id, name, image));
        return $"[image {MediaType(image)} — attached in the next message]";
    }

    /// <summary>
    /// The user message that carries a round's tool images: each call's images introduced by the call that returned
    /// them, so the model can tell which result an image belongs to.
    /// </summary>
    private static UserChatMessage CarriedImagesMessage(List<(string Id, string Name, ImageMessageContent Image)> carried)
    {
        var parts = new List<ChatMessageContent>();
        foreach (var call in carried.GroupBy(c => (c.Id, c.Name)))
        {
            parts.Add(new TextChatMessageContent { Text = $"Image returned by tool call {call.Key.Id} ({call.Key.Name}):" });
            foreach (var (_, _, image) in call)
            {
                parts.Add(new ImageChatMessageContent
                {
                    ImageUrl = new ImageChatMessageContent.ImageSource { Url = EnsureBase64Url(image), Detail = "auto" }
                });
            }
        }

        return new UserChatMessage { Content = parts };
    }

    private static string MediaType(ImageMessageContent image) => image.Format switch
    {
        ImageFormat.Png => "image/png",
        ImageFormat.Jpeg => "image/jpeg",
        ImageFormat.Gif => "image/gif",
        ImageFormat.Webp => "image/webp",
        _ => "image",
    };

    // The instructions open the turn: merged into its first text part (a blank line apart), or as a part of their own when
    // the turn starts with an image or audio.
    private static void LeadWith(List<ChatMessageContent> parts, string instructions)
    {
        if (parts.Count > 0 && parts[0] is TextChatMessageContent first)
            parts[0] = new TextChatMessageContent { Text = $"{instructions}{Environment.NewLine}{Environment.NewLine}{first.Text}" };
        else
            parts.Insert(0, new TextChatMessageContent { Text = instructions });
    }

    private static string EnsureBase64Url(ImageMessageContent image)
    {
        if (image.Base64.StartsWith("data:", StringComparison.Ordinal))
            return image.Base64;

        var format = image.Format switch
        {
            ImageFormat.Png => "image/png",
            ImageFormat.Jpeg => "image/jpeg",
            ImageFormat.Gif => "image/gif",
            ImageFormat.Webp => "image/webp",
            _ => throw new NotSupportedException($"Unsupported image format: {image.Format}")
        };
        return $"data:{format};base64,{image.Base64}";
    }
}
