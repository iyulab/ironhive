using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;

namespace IronHive.Extensions.AI;

/// <summary>
/// IronHive IMessageGenerator를 Microsoft.Extensions.AI IChatClient로 래핑하는 어댑터입니다.
/// </summary>
public class ChatClientAdapter : IChatClient
{
    private readonly IMessageGenerator _generator;
    private readonly string _modelId;
    private readonly string _providerName;

    /// <summary>
    /// <c>ChatResponse.AdditionalProperties</c> / <c>ChatResponseUpdate.AdditionalProperties</c> 키 — 요청과 다르게 처리한 것
    /// (예: 요청한 사고를 적용하지 못함)을 알리는 <see cref="IReadOnlyList{T}"/> of <see cref="MessageWarning"/>. 알릴 것이
    /// 없으면 키가 없습니다. 스트리밍에서는 마지막 업데이트에 실립니다.
    /// </summary>
    public const string WarningsKey = "IronHive.Warnings";

    /// <summary>
    /// <c>FunctionCallContent.AdditionalProperties</c> 키 — provider가 멀티턴 연속성을 위해 tool call에
    /// 붙인 서명(<c>MessageContent.Signature</c>, 예: Gemini 3의 <c>thought_signature</c>)을 IChatClient
    /// 왕복 사이에 나릅니다. 이 어댑터가 만든 <see cref="FunctionCallContent"/>를 그대로 히스토리에 넣어 다시
    /// 보내면 provider는 같은 서명을 돌려받습니다 — 값은 불투명하며 소비자가 해석할 것이 없습니다.
    /// 도구 호출이 없는 답은 글에 서명이 붙습니다(Gemini). 그 서명은 글 뒤의 빈 <see cref="TextReasoningContent"/>
    /// (<c>ProtectedData</c>)로 나가고, 이 키가 있으면 추론이 아니라 바로 앞 글의 서명입니다.
    /// </summary>
    public const string SignatureKey = "IronHive.Signature";

    /// <summary>
    /// <see cref="AIContent.AdditionalProperties"/> 키(<see cref="TextReasoningContent"/>) — 값이 <c>true</c>면 그 추론 조각은 provider가 내용을
    /// 가린 추론 블록(Anthropic <c>redacted_thinking</c>)이고, 불투명한 원문은 <see cref="TextReasoningContent.ProtectedData"/>에
    /// 있습니다. 일반 추론 블록의 서명도 같은 <c>ProtectedData</c>에 실리므로(M.E.AI 표준 슬롯 — 스트리밍 조각을 합쳐도
    /// 보존됩니다), 되돌려 받을 때 둘을 가르는 것이 이 표식입니다.
    /// </summary>
    public const string RedactedReasoningKey = "IronHive.RedactedReasoning";

    /// <summary>
    /// <see cref="ChatOptions.AdditionalProperties"/> 키 — 값이 <c>true</c>면 스트리밍 응답이 도구 호출 인자를 쓰이는 동안
    /// 조각(<see cref="FunctionCallDeltaContent"/>)으로도 냅니다. 완전한 <see cref="FunctionCallContent"/>는 그대로 뒤따릅니다.
    /// 기본은 꺼짐 — 일반 <c>IChatClient</c> 미들웨어(응답 캐시·직렬화)는 이 콘텐츠 형식을 모릅니다.
    /// </summary>
    public const string StreamToolArgumentsKey = "IronHive.StreamToolArguments";

    /// <summary>
    /// <see cref="ChatOptions.AdditionalProperties"/> key — extra HTTP headers for this call
    /// (<see cref="MessageGenerationRequest.Headers"/>): an <c>IDictionary&lt;string, string&gt;</c> or
    /// <c>IReadOnlyDictionary&lt;string, string&gt;</c> of name → value, sent on top of the provider configuration's
    /// headers. For what a gateway reads per call (an attribution tag, a session or trace id) when one client serves
    /// many callers. Any other value type is refused with <see cref="ArgumentException"/> rather than dropped.
    /// </summary>
    public const string RequestHeadersKey = "IronHive.RequestHeaders";

    /// <summary>
    /// <see cref="UsageDetails.AdditionalCounts"/> key — of the input tokens, how many the call wrote to the provider's
    /// prompt cache (<see cref="MessageTokenUsage.CacheWriteInputTokens"/>). <see cref="UsageDetails"/> has no slot of its
    /// own for it. Absent when the provider did not report it.
    /// </summary>
    public const string CacheWriteInputTokenCountKey = "IronHive.CacheWriteInputTokenCount";

    /// <summary>
    /// ChatClientAdapter의 새 인스턴스를 생성합니다.
    /// </summary>
    /// <param name="generator">IronHive 메시지 생성기</param>
    /// <param name="modelId">사용할 모델 ID</param>
    /// <param name="providerName">Provider 이름 (선택)</param>
    public ChatClientAdapter(IMessageGenerator generator, string modelId, string? providerName = null)
    {
        _generator = generator ?? throw new ArgumentNullException(nameof(generator));
        _modelId = modelId ?? throw new ArgumentNullException(nameof(modelId));
        _providerName = providerName ?? "IronHive";
    }

    /// <summary>
    /// The provider name and default model this client reports — also what <see cref="GetService"/> answers for
    /// <see cref="ChatClientMetadata"/>, which is where M.E.AI middleware (e.g. OpenTelemetry) looks for it.
    /// </summary>
    public ChatClientMetadata Metadata => new(
        providerName: _providerName,
        providerUri: null,
        defaultModelId: _modelId);

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messageList = messages.ToList();
        var request = ConvertToRequest(messageList, options);
        var response = await _generator.GenerateMessageAsync(request, cancellationToken)
            .ConfigureAwait(false);

        return ConvertToResponse(response);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messageList = messages.ToList();
        var request = ConvertToRequest(messageList, options);

        // Buffer tool calls: index -> (callId, name, argumentsJson)
        var toolCallBuffers = new Dictionary<int, (string CallId, string Name, StringBuilder Arguments, string? Signature)>();
        // Content indexes that are thinking blocks: a signature update on one of them (Anthropic delivers
        // the thinking signature at the end of the block) is emitted as an empty TextReasoningContent whose
        // ProtectedData carries the signature, so the assembled message can be replayed with it (see
        // ConvertToRequest). ProtectedData, not AdditionalProperties: ToChatResponse coalesces a block's
        // reasoning pieces into the first one and keeps only that piece's AdditionalProperties, while it
        // keeps ProtectedData and splits blocks at it.
        var thinkingIndexes = new HashSet<int>();
        var streamToolArguments = options?.AdditionalProperties is { } extra
            && extra.TryGetValue(StreamToolArgumentsKey, out var flag) && flag is true;

        // A finished call whose input cannot be read, held for one frame: only the done frame says whether the response
        // reached its limit inside it. Whatever comes next lets it go first, so calls keep their order.
        FunctionCallContent? unreadable = null;

        await foreach (var chunk in _generator.GenerateStreamingMessageAsync(request, cancellationToken)
            .ConfigureAwait(false))
        {
            var cut = chunk is StreamingMessageDoneResponse { DoneReason: { } reason } && StoppedAtLimit(reason);
            if (unreadable is not null)
            {
                if (cut)
                    unreadable.Exception = CutCallException();
                yield return new ChatResponseUpdate { ResponseId = null, Contents = [unreadable] };
                unreadable = null;
            }

            // Anthropic sends no end for the block the limit fell in: the call is still open when the response is done.
            // Dropping it would end the turn as if the model had called nothing.
            if (chunk is StreamingMessageDoneResponse)
            {
                foreach (var open in toolCallBuffers.OrderBy(b => b.Key).Select(b => b.Value))
                {
                    var call = ToFunctionCall(open.CallId, open.Name, open.Arguments.ToString(), open.Signature);
                    if (cut)
                        call.Exception = CutCallException();
                    yield return new ChatResponseUpdate { ResponseId = null, Contents = [call] };
                }

                toolCallBuffers.Clear();
            }

            switch (chunk)
            {
                case StreamingContentAddedResponse added when added.Content is ToolMessageContent tool:
                    var initialArguments = new StringBuilder();
                    if (!string.IsNullOrEmpty(tool.Input))
                        initialArguments.Append(tool.Input);
                    var callId = tool.Id ?? Guid.NewGuid().ToString();
                    toolCallBuffers[added.Index] = (
                        callId,
                        tool.Name ?? string.Empty,
                        initialArguments,
                        tool.Signature);
                    if (streamToolArguments)
                    {
                        // The call is announced as it starts — its name, and whatever input the first frame carried.
                        yield return new ChatResponseUpdate
                        {
                            ResponseId = null,
                            Contents = [new FunctionCallDeltaContent(callId, tool.Input ?? string.Empty, tool.Name ?? string.Empty)]
                        };
                    }
                    break;

                // A provider may attach the tool call's signature after the block was added (Anthropic
                // delivers signatures as an update); keep it with the buffered call so the completed
                // FunctionCallContent carries it.
                case StreamingContentUpdatedResponse updated
                    when updated.Updated is SignatureUpdatedContent signatureUpdated
                         && toolCallBuffers.TryGetValue(updated.Index, out var signedBuffer):
                    toolCallBuffers[updated.Index] = signedBuffer with { Signature = signatureUpdated.Signature };
                    break;

                // The first text/thinking chunk arrives in StreamingContentAddedResponse.Content.Value,
                // not as a delta — emit it so the first character is not silently dropped.
                case StreamingContentAddedResponse added when added.Content is TextMessageContent textAdded:
                    if (!string.IsNullOrEmpty(textAdded.Value))
                    {
                        yield return new ChatResponseUpdate
                        {
                            ResponseId = null,
                            Contents = [new TextContent(textAdded.Value)]
                        };
                    }
                    if (!string.IsNullOrEmpty(textAdded.Signature))
                        yield return new ChatResponseUpdate { ResponseId = null, Contents = [TextSignature(textAdded.Signature)] };
                    break;

                // Gemini signs the text of an answer that calls no tool, on the last part.
                case StreamingContentUpdatedResponse updated
                    when updated.Updated is SignatureUpdatedContent textSignature
                         && !thinkingIndexes.Contains(updated.Index):
                    if (!string.IsNullOrEmpty(textSignature.Signature))
                        yield return new ChatResponseUpdate { ResponseId = null, Contents = [TextSignature(textSignature.Signature)] };
                    break;

                case StreamingContentAddedResponse added when added.Content is ThinkingMessageContent thinkingAdded:
                    thinkingIndexes.Add(added.Index);
                    if (ToReasoningContent(thinkingAdded) is { } addedReasoning)
                    {
                        var isRedacted = thinkingAdded.Format == ThinkingFormat.Secure;
                        yield return new ChatResponseUpdate
                        {
                            ResponseId = null,
                            // The reasoning text as content, so a consumer that plays the assembled message
                            // back returns the thinking block; the AdditionalProperties key stays for the
                            // consumers that read thinking from there (IndexThinking.ThinkingChatClient). A
                            // redacted block has no readable text, so it offers that key nothing.
                            Contents = [addedReasoning],
                            AdditionalProperties = isRedacted || string.IsNullOrEmpty(thinkingAdded.Value) ? null : new AdditionalPropertiesDictionary
                            {
                                ["IndexThinking.ThinkingContent"] = thinkingAdded.Value
                            }
                        };
                    }
                    break;

                case StreamingContentUpdatedResponse updated
                    when updated.Updated is SignatureUpdatedContent thinkingSignature
                         && thinkingIndexes.Contains(updated.Index):
                    if (!string.IsNullOrEmpty(thinkingSignature.Signature))
                    {
                        yield return new ChatResponseUpdate
                        {
                            ResponseId = null,
                            Contents = [new TextReasoningContent(string.Empty) { ProtectedData = thinkingSignature.Signature }]
                        };
                    }
                    break;

                case StreamingContentDeltaResponse delta when delta.Delta is ToolDeltaContent toolDelta:
                    if (toolCallBuffers.TryGetValue(delta.Index, out var buffer))
                    {
                        buffer.Arguments.Append(toolDelta.Input);
                        if (streamToolArguments && !string.IsNullOrEmpty(toolDelta.Input))
                        {
                            yield return new ChatResponseUpdate
                            {
                                ResponseId = null,
                                Contents = [new FunctionCallDeltaContent(buffer.CallId, toolDelta.Input)]
                            };
                        }
                    }
                    break;

                case StreamingContentCompletedResponse completed:
                    if (toolCallBuffers.TryGetValue(completed.Index, out var completedTool))
                    {
                        toolCallBuffers.Remove(completed.Index);
                        var call = ToFunctionCall(
                            completedTool.CallId, completedTool.Name, completedTool.Arguments.ToString(), completedTool.Signature);
                        if (call.Arguments is null)
                            unreadable = call;
                        else
                            yield return new ChatResponseUpdate { ResponseId = null, Contents = [call] };
                    }
                    break;

                default:
                    var update = ConvertToStreamingUpdate(chunk);
                    if (update is not null)
                    {
                        yield return update;
                    }
                    break;
            }
        }

        if (unreadable is not null)
            yield return new ChatResponseUpdate { ResponseId = null, Contents = [unreadable] };
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
            return null;

        if (serviceType == typeof(ChatClientMetadata))
            return Metadata;
        if (serviceType == typeof(IMessageGenerator))
            return _generator;
        if (serviceType.IsInstanceOfType(this))
            return this;

        return null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    private MessageGenerationRequest ConvertToRequest(IList<ChatMessage> chatMessages, ChatOptions? options)
    {
        var request = new MessageGenerationRequest
        {
            Model = options?.ModelId ?? _modelId,
            Messages = []
        };

        // Tool results are merged into the assistant message that made the call, pairing each result with
        // its call in conversation order. A call id is only unique within a turn: small and local models often
        // reuse one (c1) on every turn, so a lookup keyed by id alone would attach the last result to every
        // call of that id and silently replace the earlier ones.
        var pendingCalls = new PendingToolCalls();

        // Every System-role message is part of the system prompt, in conversation order. A caller that builds its context
        // from several of them (the prompt, then project instructions, a scratchpad, a compaction summary) loses the
        // earlier ones if the last one replaces the rest — the prompt itself first of all.
        var systemParts = new List<string>();
        foreach (var msg in chatMessages)
        {
            if (msg.Role == ChatRole.System)
            {
                if (!string.IsNullOrWhiteSpace(msg.Text))
                    systemParts.Add(msg.Text);
                continue;
            }

            var converted = ConvertMessage(msg, pendingCalls, request.Messages.Count);
            if (converted is not null)
            {
                request.Messages.Add(converted);
            }

            foreach (var content in msg.Contents)
            {
                if (content is FunctionResultContent result && result.CallId is not null)
                {
                    pendingCalls.Answer(result.CallId, ToToolOutput(result));
                }
            }
        }

        if (systemParts.Count > 0)
            request.System = string.Join(Environment.NewLine + Environment.NewLine, systemParts);

        if (options is not null)
        {
            // Every sampling knob the request type carries is forwarded. A knob dropped here is
            // silent — the caller sees no error, only provider-default sampling — so the omission
            // surfaces as "the model ignores my temperature" rather than as a failure. Providers
            // that cannot accept one of these drop it at their own adapter (Anthropic rejects
            // temperature/top_p/top_k on newer models), which is where that judgment belongs.
            request.MaxTokens = options.MaxOutputTokens;
            request.Temperature = options.Temperature;
            request.TopP = options.TopP;
            request.TopK = options.TopK;
            request.StopSequences = options.StopSequences?.ToList();
            // Reasoning.Effort is a request, not a hint: None asks the provider to turn thinking off, which
            // on a model that thinks by default is the difference between an answer and an output budget
            // spent on thoughts. Unset stays null so the provider sends nothing (the model's default).
            request.ThinkingEffort = options.Reasoning?.Effort switch
            {
                ReasoningEffort.None => MessageThinkingEffort.None,
                ReasoningEffort.Low => MessageThinkingEffort.Low,
                ReasoningEffort.Medium => MessageThinkingEffort.Medium,
                ReasoningEffort.High => MessageThinkingEffort.High,
                ReasoningEffort.ExtraHigh => MessageThinkingEffort.XHigh,
                _ => null
            };
            // Reasoning.Output says whether the thinking is shown, not whether it happens.
            request.ThinkingOutput = options.Reasoning?.Output switch
            {
                ReasoningOutput.None => MessageThinkingOutput.None,
                ReasoningOutput.Summary => MessageThinkingOutput.Summary,
                ReasoningOutput.Full => MessageThinkingOutput.Full,
                _ => null
            };

            if (options.Tools is { Count: > 0 })
            {
                var adapted = options.Tools.Select(t => (ITool)new AIToolAdapter(t));
                request.Tools = new ReadOnlyToolCollection(adapted);
            }

            request.ToolChoice = ToToolChoice(options.ToolMode);
            request.AllowParallelToolCalls = options.AllowMultipleToolCalls;
            // A caller that watches argument fragments also needs the provider to send them as written.
            request.StreamToolArguments = options.AdditionalProperties is { } extra
                && extra.TryGetValue(StreamToolArgumentsKey, out var streamArguments) && streamArguments is true;
            request.Headers = ReadRequestHeaders(options.AdditionalProperties);

            // Options-level Instructions are the per-request channel; the System-role messages are the conversation's
            // system prompt. They stay apart so each provider can put the per-request part after the stable prompt and
            // tools — joined into one string ahead of the prompt, any change to them re-read everything after it.
            if (!string.IsNullOrWhiteSpace(options.Instructions))
                request.Instructions = options.Instructions;

            // ResponseFormat is a request for structured output, not a hint: dropping it hands free text
            // to a caller who asked for JSON and is about to parse it. A JSON format that names no schema is
            // JSON mode, not a schema: synthesizing a property-less {"type":"object"} made Gemini and Anthropic,
            // which enforce the schema, answer exactly {}.
            request.OutputFormat = options.ResponseFormat switch
            {
                ChatResponseFormatJson { Schema: { } schema } => OutputFormat.For(schema),
                ChatResponseFormatJson => OutputFormat.Json,
                _ => null
            };
        }

        return request;
    }

    /// <summary>
    /// M.E.AI의 <see cref="ChatToolMode"/>를 IronHive의 <see cref="ToolChoice"/>로 변환합니다.
    /// null(미설정)은 null로 유지합니다 — 모델이 자유롭게 결정하는 기본 동작을 그대로 보존합니다.
    /// </summary>
    internal static ToolChoice? ToToolChoice(ChatToolMode? toolMode) => toolMode switch
    {
        null => null,
        NoneChatToolMode => ToolChoice.None,
        RequiredChatToolMode { RequiredFunctionName: { } name } => ToolChoice.Function(name),
        RequiredChatToolMode => ToolChoice.Required,
        _ => ToolChoice.Auto
    };

    private static Message? ConvertMessage(ChatMessage message, PendingToolCalls pendingCalls, int messageIndex)
    {
        if (message.Role == ChatRole.User)
        {
            var Message = new Message { Role = MessageRole.User };

            foreach (var content in message.Contents)
            {
                if (content is TextContent textContent)
                {
                    Message.Content.Add(new TextMessageContent
                    {
                        Value = textContent.Text ?? string.Empty
                    });
                }
                else if (content is DataContent dataContent
                    && dataContent.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true)
                {
                    Message.Content.Add(new ImageMessageContent
                    {
                        Format = GetImageFormat(dataContent.MediaType),
                        Base64 = Convert.ToBase64String(dataContent.Data.ToArray())
                    });
                }
                else if (content is DataContent audioContent
                    && audioContent.MediaType?.StartsWith("audio/", StringComparison.Ordinal) == true)
                {
                    Message.Content.Add(new AudioMessageContent
                    {
                        Format = GetAudioFormat(audioContent.MediaType),
                        Base64 = Convert.ToBase64String(audioContent.Data.ToArray())
                    });
                }
            }

            if (Message.Content.Count == 0 && !string.IsNullOrEmpty(message.Text))
            {
                Message.Content.Add(new TextMessageContent
                {
                    Value = message.Text
                });
            }

            return Message.Content.Count > 0 ? Message : null;
        }
        else if (message.Role == ChatRole.Assistant)
        {
            var Message = new Message { Role = MessageRole.Assistant };
            ThinkingMessageContent? thinking = null;

            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent textContent:
                        Message.Content.Add(new TextMessageContent
                        {
                            Value = textContent.Text ?? string.Empty
                        });
                        break;

                    // The signature of the text before it (see TextSignature), not a thinking block. Without that text there is
                    // nothing left to sign.
                    case TextReasoningContent signed when signed.AdditionalProperties?.ContainsKey(SignatureKey) == true:
                        if (Message.Content.OfType<TextMessageContent>().LastOrDefault() is { } signedText)
                            signedText.Signature = signed.ProtectedData;
                        break;

                    // Reasoning pieces (this adapter emits one per streamed delta, plus an empty one whose
                    // ProtectedData is the signature) are folded back into the thinking block the provider
                    // produced, in the position of the first piece. The signature closes a block: a piece
                    // after it starts the next one (a turn can carry several). A redacted block is opaque
                    // data, never text, and stands on its own.
                    case TextReasoningContent reasoning:
                        if (reasoning.AdditionalProperties?.TryGetValue(RedactedReasoningKey, out var redacted) == true
                            && redacted is true)
                        {
                            if (!string.IsNullOrEmpty(reasoning.ProtectedData))
                            {
                                Message.Content.Add(new ThinkingMessageContent
                                {
                                    Format = ThinkingFormat.Secure,
                                    Value = reasoning.ProtectedData
                                });
                            }
                            thinking = null;
                            break;
                        }

                        if (thinking is null || !string.IsNullOrEmpty(thinking.Signature))
                        {
                            thinking = new ThinkingMessageContent { Format = ThinkingFormat.Detailed };
                            Message.Content.Add(thinking);
                        }
                        thinking.Value += reasoning.Text ?? string.Empty;
                        if (!string.IsNullOrEmpty(reasoning.ProtectedData))
                        {
                            thinking.Signature = reasoning.ProtectedData;
                        }
                        break;

                    case FunctionCallContent functionCall:
                        var callId = functionCall.CallId ?? Guid.NewGuid().ToString();
                        var toolMsg = new ToolMessageContent
                        {
                            Id = callId,
                            Name = functionCall.Name,
                            Input = functionCall.Arguments is not null
                                ? JsonSerializer.Serialize(functionCall.Arguments)
                                : "{}",
                            IsApproved = true,
                            // Replay the provider's signature (Gemini 3 thought_signature and the like): the
                            // provider refuses a played-back functionCall that lost it.
                            Signature = functionCall.AdditionalProperties?.TryGetValue(SignatureKey, out var signature) == true
                                ? signature as string
                                : null
                        };

                        pendingCalls.Add(callId, toolMsg, messageIndex);
                        Message.Content.Add(toolMsg);
                        break;
                }
            }

            if (Message.Content.Count == 0 && !string.IsNullOrEmpty(message.Text))
            {
                Message.Content.Add(new TextMessageContent
                {
                    Value = message.Text
                });
            }

            return Message;
        }

        // Skip ChatRole.Tool messages — results are merged into assistant messages above
        return null;
    }

    private ChatResponse ConvertToResponse(MessageResponse response)
    {
        var contents = new List<AIContent>();

        foreach (var content in response.Message?.Content ?? [])
        {
            if (content is TextMessageContent textContent)
            {
                contents.Add(new TextContent(textContent.Value));
                if (!string.IsNullOrEmpty(textContent.Signature))
                    contents.Add(TextSignature(textContent.Signature));
            }
            else if (content is ToolMessageContent toolContent)
            {
                var call = ToFunctionCall(toolContent.Id, toolContent.Name, toolContent.Input, toolContent.Signature);

                // The limit falls in the last block. Its input can still read as an object: Anthropic closes what it had of
                // the arguments and leaves out the rest.
                if (ReferenceEquals(toolContent, response.Message!.Content.Last())
                    && response.DoneReason is { } reason && StoppedAtLimit(reason))
                {
                    call.Exception = CutCallException();
                }

                contents.Add(call);
            }
            else if (content is ThinkingMessageContent thinkingContent)
            {
                // Kept as content so the consumer can replay it: Anthropic requires the assistant's thinking
                // block (with its signature) ahead of a replayed tool_use in the same turn.
                if (ToReasoningContent(thinkingContent) is { } reasoning)
                {
                    contents.Add(reasoning);
                }
            }
        }

        var chatMessage = new ChatMessage(ChatRole.Assistant, contents);

        return new ChatResponse(chatMessage)
        {
            ResponseId = response.ResponseId,
            CreatedAt = response.Timestamp,
            FinishReason = ConvertDoneReason(response.DoneReason),
            ModelId = response.Model ?? _modelId,
            Usage = response.TokenUsage != null ? ToUsageDetails(response.TokenUsage) : null,
            AdditionalProperties = ToAdditionalProperties(response.ExtraBody, response.Warnings),
        };
    }

    // The provider's unmapped response fields, one entry per top-level field (JsonElement values), the way
    // Microsoft.Extensions.AI carries provider-specific response data.
    private static IDictionary<string, string>? ReadRequestHeaders(AdditionalPropertiesDictionary? properties)
    {
        if (properties is null || !properties.TryGetValue(RequestHeadersKey, out var value) || value is null)
            return null;

        return value switch
        {
            IDictionary<string, string> headers => headers,
            IReadOnlyDictionary<string, string> headers => headers.ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase),
            _ => throw new ArgumentException(
                $"ChatOptions.AdditionalProperties[\"{RequestHeadersKey}\"] must be an IDictionary<string, string> or " +
                $"IReadOnlyDictionary<string, string> of header name to value, not {value.GetType().Name}."),
        };
    }

    private static AdditionalPropertiesDictionary? ToAdditionalProperties(JsonObject? extraBody, IReadOnlyList<MessageWarning>? warnings = null)
    {
        AdditionalPropertiesDictionary? props = null;
        if (extraBody is { Count: > 0 })
        {
            props = new AdditionalPropertiesDictionary();
            foreach (var (key, value) in extraBody)
                props[key] = value is null ? null : JsonSerializer.SerializeToElement(value);
        }

        if (warnings is { Count: > 0 })
        {
            props ??= new AdditionalPropertiesDictionary();
            props[WarningsKey] = warnings;
        }

        return props;
    }

    private static ChatResponseUpdate? ConvertToStreamingUpdate(StreamingMessageResponse chunk)
    {
        switch (chunk)
        {
            case StreamingMessageBeginResponse:
                return null;

            case StreamingContentDeltaResponse delta:
                var contents = new List<AIContent>();
                AdditionalPropertiesDictionary? updateProps = null;
                if (delta.Delta is TextDeltaContent textDelta)
                {
                    contents.Add(new TextContent(textDelta.Value));
                }
                else if (delta.Delta is ThinkingDeltaContent thinkingDelta)
                {
                    // An empty delta carries nothing (Anthropic sends one ahead of the signature when the
                    // thinking display is omitted — the Claude 5 default).
                    if (string.IsNullOrEmpty(thinkingDelta.Data))
                        return null;
                    // Reasoning text as content (replayable) and via AdditionalProperties (the key
                    // IndexThinking.Client.ThinkingChatClient.ThinkingContentKey reads) - both.
                    contents.Add(new TextReasoningContent(thinkingDelta.Data));
                    updateProps = new AdditionalPropertiesDictionary
                    {
                        ["IndexThinking.ThinkingContent"] = thinkingDelta.Data
                    };
                }
                return new ChatResponseUpdate
                {
                    ResponseId = null,
                    Contents = contents,
                    AdditionalProperties = updateProps
                };

            case StreamingMessageDoneResponse done:
                return new ChatResponseUpdate
                {
                    ResponseId = done.ResponseId,
                    CreatedAt = done.Timestamp,
                    FinishReason = ConvertDoneReason(done.DoneReason),
                    ModelId = done.Model,
                    AdditionalProperties = ToAdditionalProperties(done.ExtraBody, done.Warnings),
                    // The done frame is where a streamed turn reports its usage. Without carrying it as UsageContent the
                    // streamed half reported none at all, while the buffered half of the same turn reported it in full.
                    Contents = done.TokenUsage is { } usage
                        ? [new UsageContent(ToUsageDetails(usage))]
                        : []
                };

            default:
                return null;
        }
    }

    // The finish reason of a response that stopped before the turn was finished (Anthropic pause_turn): send the response
    // back to continue it.
    private static readonly ChatFinishReason PausedFinishReason = new("pause_turn");

    private static ChatFinishReason? ConvertDoneReason(MessageDoneReason? reason)
    {
        return reason switch
        {
            MessageDoneReason.EndTurn => ChatFinishReason.Stop,
            MessageDoneReason.StopSequence => ChatFinishReason.Stop,
            MessageDoneReason.MaxTokens => ChatFinishReason.Length,
            MessageDoneReason.ToolCall => ChatFinishReason.ToolCalls,
            MessageDoneReason.ContentFilter => ChatFinishReason.ContentFilter,
            // M.E.AI's Length covers the output limit and the context window alike; the two are told apart by
            // MessageDoneReason for a caller that holds the IronHive response.
            MessageDoneReason.ContextExceeded => ChatFinishReason.Length,
            // A turn that is not finished is not a Stop: the value of its own tells a caller it must be resumed.
            MessageDoneReason.Paused => PausedFinishReason,
            _ => null
        };
    }

    /// <summary>
    /// Translates a M.E.AI tool result into IronHive's structured tool output. Content the tool
    /// returned as <see cref="AIContent"/> keeps its structure — text as text, images as images — so
    /// a provider that carries image tool results natively receives the image; any other value keeps
    /// its text form, as before. An exception recorded on the result marks the output a failure,
    /// which is what lets providers with an error flag set it. The text shown for a failure is the
    /// <see cref="FunctionResultContent.Result"/> the invoker chose, not the exception's message:
    /// whether error details reach the model is the invoker's setting, not this bridge's.
    /// </summary>
    internal static ToolOutput ToToolOutput(FunctionResultContent result)
    {
        if (result.Exception is not null)
        {
            return ToolOutput.Failure(result.Result?.ToString() ?? string.Empty);
        }

        return result.Result switch
        {
            AIContent single => ToolOutput.Success(ToToolResultContent([single])),
            IEnumerable<AIContent> many => ToolOutput.Success(ToToolResultContent(many)),
            var other => ToolOutput.Success(other?.ToString() ?? string.Empty)
        };
    }

    private static List<MessageContent> ToToolResultContent(IEnumerable<AIContent> contents)
    {
        var converted = new List<MessageContent>();
        foreach (var content in contents)
        {
            switch (content)
            {
                case TextContent text:
                    converted.Add(new TextMessageContent { Value = text.Text ?? string.Empty });
                    break;

                case DataContent data when data.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true:
                    converted.Add(new ImageMessageContent
                    {
                        Format = GetImageFormat(data.MediaType),
                        Base64 = Convert.ToBase64String(data.Data.ToArray())
                    });
                    break;

                default:
                    // A block this bridge cannot carry is named rather than dropped: a tool that
                    // returned something and a tool that returned nothing must not look the same
                    // to the model.
                    var kind = content is DataContent other ? other.MediaType : content.GetType().Name;
                    converted.Add(new TextMessageContent { Value = $"[tool returned {kind} content, which cannot be forwarded]" });
                    break;
            }
        }

        return converted;
    }

    private static ImageFormat GetImageFormat(string? mediaType)
    {
        return mediaType?.ToLowerInvariant() switch
        {
            "image/png" => ImageFormat.Png,
            "image/gif" => ImageFormat.Gif,
            "image/webp" => ImageFormat.Webp,
            _ => ImageFormat.Jpeg
        };
    }

    private static AudioFormat GetAudioFormat(string? mediaType)
    {
        return mediaType?.ToLowerInvariant() switch
        {
            "audio/wav" or "audio/x-wav" => AudioFormat.Wav,
            "audio/flac" or "audio/x-flac" => AudioFormat.Flac,
            "audio/aac" => AudioFormat.Aac,
            "audio/ogg" => AudioFormat.Ogg,
            "audio/aiff" or "audio/x-aiff" => AudioFormat.Aiff,
            _ => AudioFormat.Mp3
        };
    }

    // Some local LLMs (e.g. Gemma 4 E4B) emit non-object JSON for tool-call arguments
    // (`[]`, `[null]`, scalars). Treat any non-object root as "no args" rather than
    // throwing JsonException mid-stream.
    /// <summary>
    /// provider 서명을 <see cref="SignatureKey"/>로 <c>FunctionCallContent.AdditionalProperties</c>에
    /// 실어, 소비자가 이 콘텐츠를 히스토리에 그대로 되돌려 보내면 요청 측(<see cref="ConvertToRequest"/>)이
    /// <c>ToolMessageContent.Signature</c>로 복원합니다. 서명이 없으면 아무것도 붙이지 않습니다.
    /// </summary>
    /// <summary>
    /// 추론 블록 하나를 <see cref="TextReasoningContent"/>로 옮깁니다 — 서명은 <c>ProtectedData</c>에, 가려진 블록
    /// (<see cref="ThinkingFormat.Secure"/>)은 불투명 원문을 <c>ProtectedData</c>에 두고 <see cref="RedactedReasoningKey"/>로
    /// 표시합니다. 되돌려 보낼 것이 없는 블록(텍스트·서명·원문이 모두 비었음)은 <c>null</c>입니다.
    /// </summary>
    private static TextReasoningContent? ToReasoningContent(ThinkingMessageContent thinking)
    {
        if (thinking.Format == ThinkingFormat.Secure)
        {
            return string.IsNullOrEmpty(thinking.Value)
                ? null
                : new TextReasoningContent(string.Empty)
                {
                    ProtectedData = thinking.Value,
                    AdditionalProperties = new AdditionalPropertiesDictionary { [RedactedReasoningKey] = true }
                };
        }

        if (string.IsNullOrEmpty(thinking.Value) && string.IsNullOrEmpty(thinking.Signature))
            return null;

        return new TextReasoningContent(thinking.Value ?? string.Empty)
        {
            ProtectedData = string.IsNullOrEmpty(thinking.Signature) ? null : thinking.Signature
        };
    }

    private static T WithSignature<T>(T content, string? signature) where T : AIContent
    {
        if (string.IsNullOrEmpty(signature))
            return content;

        (content.AdditionalProperties ??= new AdditionalPropertiesDictionary())[SignatureKey] = signature;
        return content;
    }

    /// <summary>
    /// The signature of the text before it. A content of its own: <c>ToChatResponse</c> joins the text pieces of a stream and
    /// drops what is attached to them. <see cref="SignatureKey"/> tells it from the signature of a thinking block.
    /// </summary>
    private static TextReasoningContent TextSignature(string signature)
        => WithSignature(new TextReasoningContent(string.Empty) { ProtectedData = signature }, signature);

    private static Dictionary<string, object?>? ParseToolArguments(string? json, out JsonException? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
            return null;

        JsonElement root;
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (JsonException ex)
        {
            // One text for every such call: a caller that stops a model repeating its mistake compares the message.
            error = new JsonException("The arguments are not valid JSON.", ex);
            return null;
        }

        if (root.ValueKind == JsonValueKind.Null)
            return null;

        if (root.ValueKind != JsonValueKind.Object)
        {
            error = new JsonException("The arguments are not a JSON object.");
            return null;
        }

        var arguments = new Dictionary<string, object?>();
        foreach (var prop in root.EnumerateObject())
        {
            arguments[prop.Name] = ConvertJsonElement(prop.Value);
        }
        return arguments;
    }

    // Input that cannot be read is said on the call (FunctionCallContent.Exception, as M.E.AI's own clients do), not passed on
    // as a call without arguments.
    private static FunctionCallContent ToFunctionCall(string callId, string name, string? input, string? signature)
    {
        var arguments = ParseToolArguments(input, out var error);
        return WithSignature(new FunctionCallContent(callId, name, arguments) { Exception = error }, signature);
    }

    private static bool StoppedAtLimit(MessageDoneReason reason)
        => reason is MessageDoneReason.MaxTokens or MessageDoneReason.ContextExceeded;

    private static JsonException CutCallException() => new(
        "The response reached its output limit before this call was complete, so its arguments are cut off. "
        + "Send less in one call (write a long text in parts), or raise the limit.");

    private static object? ConvertJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => element
    };

    /// <summary>
    /// Tool calls still waiting for their result, in conversation order. A result is paired with the nearest
    /// preceding call of its id: the latest assistant message that holds an unanswered call of that id, and
    /// within that message the earliest such call, so same-id calls of one turn are answered in emission order.
    /// A result with no unanswered preceding call is not attached; it never replaces an earlier result.
    /// </summary>
    private sealed class PendingToolCalls
    {
        private readonly Dictionary<string, List<(ToolMessageContent Call, int MessageIndex)>> _byId = [];

        public void Add(string callId, ToolMessageContent call, int messageIndex)
        {
            if (!_byId.TryGetValue(callId, out var calls))
            {
                calls = [];
                _byId[callId] = calls;
            }
            calls.Add((call, messageIndex));
        }

        public void Answer(string callId, ToolOutput output)
        {
            if (!_byId.TryGetValue(callId, out var calls) || calls.Count == 0)
                return;

            var latestMessage = calls[^1].MessageIndex;
            var index = calls.FindIndex(c => c.MessageIndex == latestMessage);
            calls[index].Call.Output = output;
            calls.RemoveAt(index);
        }
    }

    // One reading of IronHive's usage for the buffered response and the streamed usage content alike.
    private static UsageDetails ToUsageDetails(MessageTokenUsage usage) => new()
    {
        InputTokenCount = usage.InputTokens,
        OutputTokenCount = usage.OutputTokens,
        TotalTokenCount = usage.TotalTokens,
        CachedInputTokenCount = usage.CachedInputTokens,
        ReasoningTokenCount = usage.ReasoningTokens,
        AdditionalCounts = usage.CacheWriteInputTokens is { } written
            ? new AdditionalPropertiesDictionary<long> { [CacheWriteInputTokenCountKey] = written }
            : null,
    };
}
