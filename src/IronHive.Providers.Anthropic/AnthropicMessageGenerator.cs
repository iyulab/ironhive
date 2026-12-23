using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using IronHiveMessage = IronHive.Abstractions.Messages.Message;
using IronHiveMessageRole = IronHive.Abstractions.Messages.MessageRole;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Extensions;
using IronHive.Abstractions.Http;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;
using MessageContent = IronHive.Abstractions.Messages.MessageContent;
using TextMessageContent = IronHive.Abstractions.Messages.Content.TextMessageContent;
using ImageMessageContent = IronHive.Abstractions.Messages.Content.ImageMessageContent;
using ThinkingMessageContent = IronHive.Abstractions.Messages.Content.ThinkingMessageContent;

namespace IronHive.Providers.Anthropic;

/// <inheritdoc />
public class AnthropicMessageGenerator : IMessageGenerator
{
    // Extended thinking's minimum budget_tokens (vendor docs, "budget_tokens ... minimum is 1,024").
    private const int AnthropicMinThinkingBudget = 1_024;

    // The beta that `thinking.block_binding` needs; without the header the field is a 400.
    private const string ThinkingBindingBeta = "thinking-binding-controls-2026-08-01";

    private readonly IAnthropicClient _client;
    private readonly IReadOnlyDictionary<string, AnthropicModelCapabilities>? _capabilityOverrides;
    private readonly TimeSpan _streamIdleTimeout = System.Threading.Timeout.InfiniteTimeSpan;
    private readonly AnthropicPromptCaching _promptCaching = AnthropicPromptCaching.FiveMinutes;
    private readonly RefusedThinking _refusedThinking = new();

    public AnthropicMessageGenerator(string apiKey)
        : this(new AnthropicConfig { ApiKey = apiKey })
    { }

    public AnthropicMessageGenerator(AnthropicConfig config)
    {
        ProviderStreams.ThrowIfInvalid(config.StreamIdleTimeout, $"{nameof(AnthropicConfig)}.{nameof(AnthropicConfig.StreamIdleTimeout)}");
        _streamIdleTimeout = config.StreamIdleTimeout;
        if (!Enum.IsDefined(config.PromptCaching))
            throw new ArgumentOutOfRangeException(nameof(config), config.PromptCaching, $"{nameof(AnthropicConfig)}.{nameof(AnthropicConfig.PromptCaching)} is not a defined value.");
        _promptCaching = config.PromptCaching;
        _client = AnthropicClientFactory.Create(config);
        _capabilityOverrides = config.ModelCapabilities is { Count: > 0 } overrides
            ? new Dictionary<string, AnthropicModelCapabilities>(overrides, StringComparer.Ordinal)
            : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    // The vendor's stop reason as the standard done reason, one value per case a caller acts on differently: pause_turn is
    // a turn that is not finished (the response must be sent back to continue), refusal is a policy refusal, and
    // model_context_window_exceeded needs a trimmed context where max_tokens needs a larger limit. A value this library
    // does not know yet is null, never one of the above.
    internal static MessageDoneReason? ToDoneReason(StopReason? reason) => reason switch
    {
        StopReason.ToolUse => MessageDoneReason.ToolCall,
        StopReason.EndTurn => MessageDoneReason.EndTurn,
        StopReason.PauseTurn => MessageDoneReason.Paused,
        StopReason.MaxTokens => MessageDoneReason.MaxTokens,
        StopReason.ModelContextWindowExceeded => MessageDoneReason.ContextExceeded,
        StopReason.StopSequence => MessageDoneReason.StopSequence,
        StopReason.Refusal => MessageDoneReason.ContentFilter,
        _ => null
    };

    // Request features this provider does not carry. The official SDK builds its request body, which this library does
    // not extend, and this provider does not return token log probabilities; dropping either silently would answer a
    // request other than the one asked for.
    private static void RejectUnsupported(MessageGenerationRequest request)
    {
        if (request.ExtraBody is { Count: > 0 })
            throw new NotSupportedException(
                "MessageGenerationRequest.ExtraBody is not supported by the Anthropic provider; the OpenAI-compatible provider honours it.");

        // Answering without them would hand the caller a response it cannot tell from one that has none.
        if (request.LogProbabilities is not null)
            throw new NotSupportedException(
                "MessageGenerationRequest.LogProbabilities is not supported by the Anthropic provider; the OpenAI-compatible provider returns them.");
    }

    /// <inheritdoc />
    public async Task<MessageResponse> GenerateMessageAsync(
        MessageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        RejectUnsupported(request);
        var warnings = new List<MessageWarning>();
        var client = ClientFor(request);
        var res = await SendAsync(
                request, warnings, (replay, notes) => client.Messages.Create(ToMessageCreateParams(request, notes, replay), cancellationToken))
            .MapException(ex => AnthropicExceptionMapper.Map(ex, cancellationToken));

        var content = new List<MessageContent>();
        foreach (var block in res.Content)
        {
            // 추론 생성
            if (block.TryPickThinking(out var thinking))
            {
                content.Add(new ThinkingMessageContent
                {
                    Format = ThinkingFormat.Detailed,
                    Signature = thinking.Signature,
                    Value = thinking.Thinking,
                });
            }
            // 보안 추론 생성
            else if (block.TryPickRedactedThinking(out var redacted))
            {
                content.Add(new ThinkingMessageContent
                {
                    Format = ThinkingFormat.Secure,
                    Signature = Guid.NewGuid().ToShort(), // 보안 추론은 ID가 없으므로 임의로 생성
                    Value = redacted.Data,
                });
            }
            // 텍스트 생성
            else if (block.TryPickText(out var text))
            {
                content.Add(new TextMessageContent
                {
                    Value = text.Text
                });
            }
            // 툴 사용
            else if (block.TryPickToolUse(out var tool))
            {
                content.Add(new ToolMessageContent
                {
                    IsApproved = request.Tools?.TryGet(tool.Name, out var t) != true || t?.RequiresApproval == false,
                    Id = tool.ID ?? $"tool_{Guid.NewGuid().ToShort()}",
                    Name = tool.Name ?? string.Empty,
                    Input = JsonSerializer.Serialize(tool.Input)
                });
            }
        }

        return new MessageResponse
        {
            ResponseId = res.ID,
            DoneReason = ToDoneReason(res.StopReason?.Value()),
            Warnings = warnings.Count > 0 ? warnings : null,
            Message = new IronHiveMessage 
            { 
                Role = IronHiveMessageRole.Assistant,
                Content = content,
            },
            TokenUsage = new MessageTokenUsage
            {
                // Anthropic's input_tokens excludes the prompt-cache reads and writes; IronHive's InputTokens is the
                // whole input, with the reads also reported as CachedInputTokens.
                InputTokens = (int)(res.Usage.InputTokens + (res.Usage.CacheReadInputTokens ?? 0) + (res.Usage.CacheCreationInputTokens ?? 0)),
                OutputTokens = (int)res.Usage.OutputTokens,
                ReasoningTokens = ThinkingTokensOf(res.Usage.OutputTokensDetails),
                CachedInputTokens = res.Usage.CacheReadInputTokens is { } read ? (int)read : null,
                CacheWriteInputTokens = res.Usage.CacheCreationInputTokens is { } written ? (int)written : null,
                CacheWritesByTtl = CacheWritesOf(res.Usage.CacheCreation),
            },
            // Same envelope on both paths — the streaming done frame carries the model from
            // message_start (AnthropicMessagesEquivalenceTests compares them).
            Model = res.Model.Raw(),
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<StreamingMessageResponse> GenerateStreamingMessageAsync(
        MessageGenerationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RejectUnsupported(request);
        var warnings = new List<MessageWarning>();
        var client = ClientFor(request);

        string? id = null;
        string? model = null;
        int index = 0;
        var usage = new MessageTokenUsage();
        var finished = false;

        await foreach (var evt in ProviderStreams.WithIdleTimeout(
                ct => OpenStreamAsync(client, request, warnings, ct), _streamIdleTimeout, cancellationToken)
            .MapException(ex => AnthropicExceptionMapper.Map(ex, cancellationToken), cancellationToken))
        {
            // 1. 메시지 시작 이벤트
            if (evt.TryPickStart(out var mse))
            {
                id = mse.Message.ID;
                model = mse.Message.Model.Raw();
                var startUsage = mse.Message.Usage;
                usage.InputTokens = (int)(startUsage.InputTokens + (startUsage.CacheReadInputTokens ?? 0) + (startUsage.CacheCreationInputTokens ?? 0));
                usage.CachedInputTokens = startUsage.CacheReadInputTokens is { } read ? (int)read : null;
                usage.CacheWriteInputTokens = startUsage.CacheCreationInputTokens is { } written ? (int)written : null;
                usage.CacheWritesByTtl = CacheWritesOf(startUsage.CacheCreation);
                yield return new StreamingMessageBeginResponse();
            }
            // 2. 컨텐츠 생성 시작 이벤트
            else if (evt.TryPickContentBlockStart(out var cse))
            {
                // 추론 생성
                if (cse.ContentBlock.TryPickThinking(out var thinking))
                {
                    yield return new StreamingContentAddedResponse
                    {
                        Index = index,
                        Content = new ThinkingMessageContent
                        {
                            Signature = thinking.Signature,
                            Format = ThinkingFormat.Detailed,
                            Value = thinking.Thinking
                        }
                    };
                }
                // 보안 추론 생성
                else if (cse.ContentBlock.TryPickRedactedThinking(out var redacted))
                {
                    yield return new StreamingContentAddedResponse
                    {
                        Index = index,
                        Content = new ThinkingMessageContent
                        {
                            Format = ThinkingFormat.Secure,
                            Value = redacted.Data
                        }
                    };
                }
                // 텍스트 생성
                else if (cse.ContentBlock.TryPickText(out var text))
                {
                    yield return new StreamingContentAddedResponse
                    {
                        Index = index,
                        Content = new TextMessageContent
                        {
                            Value = text.Text,
                        }
                    };
                }
                // 툴 사용
                else if (cse.ContentBlock.TryPickToolUse(out var tool))
                {
                    yield return new StreamingContentAddedResponse
                    {
                        Index = index,
                        Content = new ToolMessageContent
                        {
                            IsApproved = request.Tools?.TryGet(tool.Name!, out var t) != true || t?.RequiresApproval == false,
                            Id = tool.ID ?? $"tool_{Guid.NewGuid().ToShort()}",
                            Name = tool.Name ?? string.Empty,
                        }
                    };
                }
            }
            // 3. 컨텐츠 델타 이벤트
            else if (evt.TryPickContentBlockDelta(out var cde))
            {
                // 추론 생성
                if (cde.Delta.TryPickThinking(out var thinkingDelta))
                {
                    yield return new StreamingContentDeltaResponse
                    {
                        Index = index,
                        Delta = new ThinkingDeltaContent
                        {
                            Data = thinkingDelta.Thinking,
                        },
                    };
                }
                // 추론 서명 전달
                else if (cde.Delta.TryPickSignature(out var signature))
                {
                    yield return new StreamingContentUpdatedResponse
                    {
                        Index = index,
                        Updated = new SignatureUpdatedContent
                        {
                            Signature = signature.Signature,
                        }
                    };
                }
                // 텍스트 생성
                else if (cde.Delta.TryPickText(out var textDelta))
                {
                    yield return new StreamingContentDeltaResponse
                    {
                        Index = index,
                        Delta = new TextDeltaContent
                        {
                            Value = textDelta.Text,
                        }
                    };
                }
                // 툴 사용
                else if (cde.Delta.TryPickInputJson(out var toolDelta))
                {
                    yield return new StreamingContentDeltaResponse
                    {
                        Index = index,
                        Delta = new ToolDeltaContent
                        {
                            Input = toolDelta.PartialJson
                        }
                    };
                }
            }
            // 4. 컨텐츠 생성 종료 이벤트
            else if (evt.TryPickContentBlockStop(out _))
            {
                yield return new StreamingContentCompletedResponse
                {
                    Index = index
                };
                index++;
            }
            // 5. 메시지 메타 데이터 이벤트
            else if (evt.TryPickDelta(out var mde))
            {
                finished = true;
                usage.OutputTokens = (int)(mde.Usage?.OutputTokens ?? usage.OutputTokens);
                usage.ReasoningTokens = ThinkingTokensOf(mde.Usage?.OutputTokensDetails) ?? usage.ReasoningTokens;

                yield return new StreamingMessageDoneResponse
                {
                    ResponseId = id,
                    Model = model,
                    DoneReason = ToDoneReason(mde.Delta.StopReason?.Value()),
                    Warnings = warnings.Count > 0 ? warnings : null,
                    TokenUsage = usage
                };
            }
        }

        // message_delta carries the stop reason of every response that finished. A stream that closed before it was cut
        // off — the connection dropped — and what arrived is not the whole answer.
        if (!finished)
            throw new ProviderResponseException("The Anthropic message stream ended without a stop reason; the response is incomplete.");
    }

    /// <inheritdoc />
    public async Task<int> CountTokensAsync(
        MessageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var client = ClientFor(request);
        var result = await SendAsync(
            request, warnings: null, (replay, _) => client.Messages.CountTokens(ToMessageCountTokensParams(request, replay), cancellationToken));
        return (int)result.InputTokens;
    }

    /// <summary>
    /// Sends a request with every thinking block of its conversation, and again with less when the API refuses one. The history
    /// stays append-only that way (what was cached keeps being read) and the model keeps its reasoning; what a model does not
    /// use, the API leaves out by itself. Two refusals are answered here:
    /// <list type="bullet">
    /// <item>The block is bound to other content. Claude 5.1 and later record in a block's signature what came before it (system
    /// prompt, tools, earlier messages) and some of them refuse it once any of that changed - which a tool loop does by itself: a
    /// tool set that grows, earlier results shortened, a call required in the first round only. The API is then asked to drop the
    /// blocks this applies to and to keep the others, from the start for the rest of that conversation, and the answer says so
    /// (<see cref="MessageWarning.ThinkingHistoryDropped"/>).</item>
    /// <item>The signature is not Anthropic's: the conversation was begun with another provider, whose reasoning carries a value of
    /// its own in the same place. Those blocks are left out and remembered.</item>
    /// </list>
    /// </summary>
    private async Task<T> SendAsync<T>(
        MessageGenerationRequest request, List<MessageWarning>? warnings, Func<ThinkingReplay, List<MessageWarning>?, Task<T>> send)
    {
        var conversation = ReplayedConversation(request);
        if (conversation is null)
            return await send(new ThinkingReplay(), warnings);

        // What this call has learned is kept here as well: the shared memory forgets, and other requests write to it, while every
        // refusal has to leave less to send for this to end.
        var mode = _refusedThinking.ModeOf(conversation);
        var foreign = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var replay = new ThinkingReplay { Mode = mode, LeftOut = id => foreign.Contains(id) || _refusedThinking.IsForeign(id) };
            try
            {
                var response = await send(replay, warnings);
                if (foreign.Count > 0 || replay.Mode != ThinkingReplayMode.Whole)
                    warnings?.Add(MessageWarning.ThinkingHistoryDropped(request.Model));
                return response;
            }
            catch (AnthropicApiException ex) when (AnthropicExceptionMapper.IsThinkingBoundToOtherContent(ex) && replay.Mode != ThinkingReplayMode.None)
            {
                mode = replay.Mode == ThinkingReplayMode.Whole ? ThinkingReplayMode.DropMismatched : ThinkingReplayMode.None;
                _refusedThinking.SetMode(conversation, mode);
            }
            catch (AnthropicApiException ex) when (replay.Mode == ThinkingReplayMode.DropMismatched && AnthropicExceptionMapper.IsBlockBindingRefused(ex))
            {
                // An endpoint that does not take the setting (a gateway, a platform without that beta).
                mode = ThinkingReplayMode.None;
                _refusedThinking.SetMode(conversation, mode);
            }
            catch (AnthropicApiException ex) when (replay.Sent.Count > 0 && AnthropicExceptionMapper.IsThinkingSignatureInvalid(ex))
            {
                foreign.UnionWith(replay.RefusedAt(AnthropicExceptionMapper.RefusedBlock(ex)));
                _refusedThinking.AddForeign(foreign);
            }

            warnings?.Clear(); // the next translation reports the same adjustments again
        }
    }

    // The same for a stream: the refusal is the HTTP answer, so it arrives before the first event and nothing has been
    // handed out yet.
    private async IAsyncEnumerable<RawMessageStreamEvent> OpenStreamAsync(
        IAnthropicClient client,
        MessageGenerationRequest request,
        List<MessageWarning> warnings,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (events, any) = await SendAsync(request, warnings, async (replay, notes) =>
        {
            var opened = client.Messages.CreateStreaming(ToMessageCreateParams(request, notes, replay), cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            try
            {
                return (opened, await opened.MoveNextAsync());
            }
            catch
            {
                await opened.DisposeAsync();
                throw;
            }
        });

        await using (events)
        {
            for (; any; any = await events.MoveNextAsync())
                yield return events.Current;
        }
    }

    /// <summary>
    /// What identifies a conversation whose thinking <see cref="ToMessageCreateParams"/> sends back - its first signed block -
    /// together with the prompt and tools in front of it, or null when it holds none. The prefix belongs to it: a side request about
    /// the same conversation (a token count, a summary) with another prompt is refused where the conversation's own is not. The
    /// per-request instructions do not: they change from one request to the next, and each change would be refused anew.
    /// </summary>
    private static string? ReplayedConversation(MessageGenerationRequest request)
    {
        var block = request.Messages
            .Where(m => m.Role == IronHiveMessageRole.Assistant)
            .SelectMany(m => m.Content)
            .OfType<ThinkingMessageContent>()
            .Select(ThinkingReplay.IdOf)
            .FirstOrDefault(id => id is not null);
        if (block is null)
            return null;

        var choice = request.ToolChoice is FunctionToolChoice named ? string.Join(',', named.Names) : request.ToolChoice?.GetType().Name;
        var tools = request.Tools?.Select(t => t.UniqueName + "\u0001" + t.Description) ?? [];
        return string.Join('\0', [block, request.Model, request.System, choice, .. tools]);
    }

    /// <summary>
    /// The count-tokens request for what <see cref="ToMessageCreateParams"/> would send — same model, messages,
    /// system prompt, tools, thinking and output config.
    /// </summary>
    internal MessageCountTokensParams ToMessageCountTokensParams(MessageGenerationRequest request, ThinkingReplay? replay = null)
    {
        var createParams = ToMessageCreateParams(request, replay: replay);
        var count = new MessageCountTokensParams
        {
            Model = createParams.Model,
            Messages = createParams.Messages,
            // The system prompt the create call actually sends — it can carry instructions the translation adds
            // (JSON mode, forced-tool-choice emulation), and those tokens are part of what the request costs.
            System = createParams.System is { } system
                ? system.Match(text => new MessageCountTokensParamsSystem(text), blocks => new MessageCountTokensParamsSystem(blocks))
                : new MessageCountTokensParamsSystem(string.Empty),
            Tools = createParams.Tools?.Select(t =>
            {
                t.TryPickTool(out var tool);
                return (MessageCountTokensTool)tool!;
            }).ToList(),
            Thinking = createParams.Thinking,
            OutputConfig = createParams.OutputConfig,
        };
        return createParams.RawHeaderData.ContainsKey("anthropic-beta")
            ? MessageCountTokensParams.FromRawUnchecked(WithBindingBeta(count.RawHeaderData), count.RawQueryData, count.RawBodyData)
            : count;
    }

    /// <summary>
    /// IronHive의 MessageGenerationRequest를 Anthropic SDK의 MessageCreateParams로 변환합니다.
    /// </summary>
    // Internal so that the request translation can be asserted without a network: the model-generation
    // policy (AnthropicModelCapabilities) decides what reaches the wire, and that is what the facts check.
    internal MessageCreateParams ToMessageCreateParams(
        MessageGenerationRequest request, List<MessageWarning>? warnings = null, ThinkingReplay? replay = null)
    {
        var capabilities = AnthropicModelCapabilities.Resolve(request.Model, _capabilityOverrides);

        replay ??= new ThinkingReplay();
        // block_binding goes with thinking that is on; without it the only way past the refusal is to leave the thinking out.
        var dropMismatched = replay.Mode == ThinkingReplayMode.DropMismatched && TakesBlockBinding(request, capabilities);
        var replaysThinking = replay.Mode == ThinkingReplayMode.Whole || dropMismatched;
        var openTurn = request.Messages.Select((m, i) => m.Role == IronHiveMessageRole.User ? i + 1 : 0).DefaultIfEmpty(0).Max();
        var position = -1;

        var messages = new List<MessageParam>();
        foreach (var message in request.Messages)
        {
            position++;
            // 사용자 메시지
            if (message is { Role: IronHiveMessageRole.User } user)
            {
                var blocks = new List<ContentBlockParam>();
                foreach (var item in user.Content)
                {
                    // 텍스트 메시지
                    if (item is TextMessageContent text)
                    {
                        blocks.Add(new TextBlockParam
                        {
                            Text = text.Value ?? string.Empty
                        });
                    }
                    // 이미지 메시지
                    else if (item is ImageMessageContent image)
                    {
                        blocks.Add(new ImageBlockParam
                        {
                            Source = new Base64ImageSource
                            {
                                MediaType = ToMediaType(image.Format),
                                Data = image.Base64 ?? string.Empty
                            }
                        });
                    }
                    else
                    {
                        throw new NotSupportedException($"Anthropic does not support user message content of type {item.GetType().Name}.");
                    }
                }

                messages.Add(new UserMessageParam(blocks));
            }
            // AI 메시지
            else if (message is { Role: IronHiveMessageRole.Assistant } assistant)
            {
                var groups = assistant.GroupContentByToolBoundary();
                foreach (var group in groups)
                {
                    var assistantBlocks = new List<ContentBlockParam>();
                    var userBlocks = new List<ContentBlockParam>();

                    foreach (var content in group)
                    {
                        // 추론 메시지
                        // Every signed block goes back where it was, in every message: dropping one from an earlier message
                        // rewrites the history (the cache misses from there on) and takes the model's reasoning away.
                        // The API verifies a block by its signature and refuses the whole request without one, while it
                        // accepts a turn without the block; such a block is not Anthropic's own and is left out.
                        if (content is ThinkingMessageContent thought)
                        {
                            if (!replaysThinking || ThinkingReplay.IdOf(thought) is not { } id || replay.LeftOut(id))
                                continue;

                            replay.Sent.Add(new(messages.Count, assistantBlocks.Count, id, InOpenTurn: position >= openTurn));
                            assistantBlocks.Add(thought.Format == ThinkingFormat.Secure
                                ? new RedactedThinkingBlockParam { Data = id }
                                : new ThinkingBlockParam { Signature = id, Thinking = thought.Value ?? string.Empty });
                        }
                        // 텍스트 메시지
                        else if (content is TextMessageContent text)
                        {
                            assistantBlocks.Add(new TextBlockParam
                            {
                                Text = text.Value ?? string.Empty
                            });
                        }
                        // 도구 메시지
                        else if (content is ToolMessageContent tool)
                        {
                            assistantBlocks.Add(new ToolUseBlockParam
                            {
                                ID = tool.Id,
                                Name = tool.Name,
                                Input = ReplayedToolInput(tool.Input)
                            });
                            // 텍스트/이미지는 각각 TextBlockParam/ImageBlockParam으로 그대로 매핑하고,
                            // Anthropic이 블록으로 지원하지 않는 콘텐츠(오디오 등)는 설명 텍스트로 대체합니다.
                            ToolResultBlockParamContent resultContent = string.Empty;
                            if (tool.Output is { Content.Count: > 0 } toolOutput)
                            {
                                var resultBlocks = new List<Block>();
                                foreach (var c in toolOutput.Content)
                                {
                                    if (c is TextMessageContent resultText)
                                    {
                                        resultBlocks.Add(new TextBlockParam { Text = resultText.Value ?? string.Empty });
                                    }
                                    else if (c is ImageMessageContent resultImage)
                                    {
                                        resultBlocks.Add(new ImageBlockParam
                                        {
                                            Source = new Base64ImageSource
                                            {
                                                MediaType = ToMediaType(resultImage.Format),
                                                Data = resultImage.Base64 ?? string.Empty
                                            }
                                        });
                                    }
                                    else
                                    {
                                        resultBlocks.Add(new TextBlockParam { Text = "[unsupported content omitted — not supported in Anthropic tool_result blocks]" });
                                    }
                                }
                                resultContent = resultBlocks;
                            }

                            userBlocks.Add(new ToolResultBlockParam
                            {
                                ToolUseID = tool.Id,
                                IsError = tool.Output != null && !tool.Output.IsSuccess,
                                Content = resultContent,
                            });
                        }
                        else
                        {
                            throw new NotSupportedException($"Anthropic does not support assistant message content of type {content.GetType().Name}.");
                        }
                    }

                    messages.Add(new AssistantMessageParam(assistantBlocks));
                    if (userBlocks.Count > 0)
                    {
                        messages.Add(new UserMessageParam(userBlocks));
                    }
                }
            }
            else
            {
                throw new NotSupportedException($"Anthropic does not support a message of type {message.GetType().Name} (role {message.Role}).");
            }
        }

        // 도구 변환
        // 다중 함수명 강제(FunctionToolChoice.Names.Count > 1)는 Anthropic wire에 표현할 수 없어
        // ToolChoiceAny로 근사하는 대신, 도구 목록 자체를 해당 이름들로 필터링합니다.
        var toolSource = request.ToolChoice is FunctionToolChoice { Names.Count: > 1 } multiChoice
            ? request.Tools?.FilterBy(multiChoice.Names)
            : request.Tools;
        var tools = toolSource?.Select(t =>
        {
            var tool = new Tool
            {
                Name = t.UniqueName,
                Description = t.Description,
                // Every ITool.Parameters shape must reach the wire — a JsonObject (FunctionTool), a
                // JsonElement (AIFunction / MCP tool schemas), a JsonNode, a JSON string or a POCO.
                // Gating on JsonObject alone sent every bridge and MCP tool with an empty schema.
                InputSchema = InputSchema.FromRawUnchecked(AnthropicHelper.ToInputSchema(t.Parameters))
            };
            // Without it the API buffers and validates the whole input before streaming any of it, so a long argument
            // arrives in one piece at the end of the call. Set only when asked: the SDK writes a null value as a key.
            ToolUnion toolUnion = request.StreamToolArguments ? tool with { EagerInputStreaming = true } : tool;
            return toolUnion;
        })?.ToList();

        // 출력 구성 지원
        // 스키마 없는 JSON 모드는 Messages API 에 네이티브 대응이 없습니다 — 구조화 출력은 모든 object 에
        // additionalProperties:false 를 강제하므로 속성 없는 object 스키마는 「빈 객체」가 되어 {} 만 옵니다.
        // 그래서 스키마가 없으면 output_config.format 을 보내지 않고 시스템 지시로 요구합니다(아래).
        JsonOutputFormat? format = null;
        if (request.OutputFormat is { Schema: { } outputSchema })
        {
            var schemaDict = AnthropicHelper.ToAnthropicCompatibleSchema(outputSchema)
                .Deserialize<IReadOnlyDictionary<string, JsonElement>>()!;
            // format 은 {"type":"json_schema","schema":{...}} 봉투입니다 — 스키마 사전을 FromRawUnchecked 로 봉투 자리에 넣으면
            // 스키마의 "type":"object" 가 format.type 이 되어 API 가 400 으로 거절합니다(모든 구조화 출력 요청).
            format = new JsonOutputFormat { Schema = schemaDict };
        }

        // 추론 구성 지원
        ThinkingConfigParam? thinking = null;
        Effort? effort = null;
        if (request.ThinkingEffort is MessageThinkingEffort.None && capabilities.ThinkingStyle == AnthropicThinkingStyle.Adaptive)
        {
            // None 은 「보내지 않음」이 아니라 「꺼 달라」입니다 — Claude Sonnet 5 · Opus 5 · Fable 은 thinking 을
            // 생략해도 adaptive 로 생각합니다. 끌 수 있는 모델에는 그 모델이 받는 끄기(disabled, Sonnet 5.5 는 between_tools)를,
            // 끌 수 없는 모델(Fable: disabled 는 400)과 vendor 가 끄기 대신 낮은 effort 를 권하는 모델(Opus 5)에는 가장 낮은
            // effort 를 보냅니다. between_tools 는 「생각 전 사고」만 끄고(도구 호출 사이의 생각은 남음) high 이하의 effort 만 받으며
            // (xhigh/max 는 400, 2026-11-19 실측), display · budget_tokens · block_binding 과는 함께 갈 수 없습니다. 끄기 요청이므로
            // 다른 끄지 못하는 모델과 같게 가장 낮은 effort 를 함께 보냅니다(effort 를 생략하면 vendor 기본 high 가 됩니다).
            // Budget 세대는 생략이 곧 off 라 아무것도 보내지 않습니다.
            switch (capabilities.ThinkingOffStyle)
            {
                case AnthropicThinkingOffStyle.Disabled:
                    thinking = new ThinkingConfigDisabled();
                    break;
                case AnthropicThinkingOffStyle.BetweenTools:
                    thinking = new ThinkingConfigBetweenTools();
                    effort = Effort.Low;
                    break;
                default:
                    effort = Effort.Low;
                    break;
            }
        }
        else if (request.ThinkingEffort is not null and not MessageThinkingEffort.None)
        {
            if (capabilities.ThinkingStyle == AnthropicThinkingStyle.Budget)
            {
                // 구버전 모델들은 ThinkingConfigEnabled 방식으로 추론을 설정합니다.
                // 토큰은 OpenAI o-series, Gemini thinking_budget 커뮤니티 기준을 참고.
                long? budget = request.ThinkingEffort switch
                {
                    MessageThinkingEffort.Minimal => 1_024,
                    MessageThinkingEffort.Low => 4_000,
                    MessageThinkingEffort.Medium => 10_000,
                    MessageThinkingEffort.High => 20_000,
                    MessageThinkingEffort.XHigh => 32_000,
                    _ => null
                };

                // budget_tokens 는 max_tokens 안에서 답과 나눠 씁니다(같거나 크면 400 «max_tokens must be greater than
                // thinking.budget_tokens», 조금만 작아도 답이 잘립니다). 모든 provider 와 같은 규칙(ThinkingBudget.FitWithin)으로
                // 답의 자리를 먼저 남기고, 남는 예산이 vendor 최소(1,024)에도 못 미치면 thinking 을 켜지 않습니다.
                if (budget is { } effortBudget && request.MaxTokens is not null)
                {
                    var fitted = ThinkingBudget.FitWithin((int)effortBudget, request.MaxTokens);
                    budget = fitted >= AnthropicMinThinkingBudget ? fitted : null;
                    if (budget is null)
                    {
                        warnings?.Add(MessageWarning.ThinkingNotApplied(AnthropicMinThinkingBudget, request.MaxTokens));
                    }
                }

                if (budget is { } b)
                {
                    thinking = new ThinkingConfigEnabled(b);
                }
            }
            else
            {
                // 최신 모델들은 Adaptive 추론 전략을 사용합니다.
                // https://platform.claude.com/docs/en/build-with-claude/adaptive-thinking
                // display 는 보여 줄지만 정합니다(생각 자체와 과금은 같다). Claude 5 · Opus 4.7+ 의 기본은 omitted(빈
                // thinking 텍스트), 4.6 은 summarized 라 요청이 없으면 모델 기본을 그대로 둡니다. Full 은 원문 사고를 주지 않는
                // vendor 의 가장 자세한 형태인 summarized 입니다. Budget 세대에는 이 파라미터가 없습니다.
                thinking = request.ThinkingOutput switch
                {
                    MessageThinkingOutput.None => new ThinkingConfigAdaptive { Display = Display.Omitted },
                    MessageThinkingOutput.Summary or MessageThinkingOutput.Full => new ThinkingConfigAdaptive { Display = Display.Summarized },
                    _ => new ThinkingConfigAdaptive(),
                };
                // adaptive 의 깊이는 output_config.effort 가 정합니다(생략 = high). 요청의 단계를 옮기지 않으면
                // Minimal 과 XHigh 가 같은 요청이 됩니다. Minimal 은 vendor 최저 low 로, xhigh 를 받지 않는 세대는 high 로.
                effort = request.ThinkingEffort switch
                {
                    MessageThinkingEffort.Minimal or MessageThinkingEffort.Low => Effort.Low,
                    MessageThinkingEffort.Medium => Effort.Medium,
                    MessageThinkingEffort.High => Effort.High,
                    MessageThinkingEffort.XHigh => capabilities.SupportsXHighEffort ? Effort.Xhigh : Effort.High,
                    _ => null
                };
            }
        }

        OutputConfig? outputConfig = format is null && effort is null
            ? null
            : new OutputConfig { Format = format, Effort = effort };

        // 도구 호출 강제(tool_choice any/tool)를 받지 않는 모델(Claude 5.1 계열)에서는 vendor 처방대로
        // auto 로 강등하고 시스템 프롬프트 끝에 명시 지시를 덧붙입니다. 400 을 그대로 흘리지도, 아무 말 없이
        // auto 로 바꾸지도 않습니다 — 강등은 wire 의 지시문으로 보입니다.
        var system = request.System ?? string.Empty;
        var toolChoice = request.ToolChoice;
        // budget_tokens thinking and a forced call do not go together either, on the models that take each alone (400 «Thinking may
        // not be enabled when tool_choice forces tool use.», claude-haiku-4-5); adaptive thinking takes both.
        var takesForcedToolChoice = capabilities.SupportsForcedToolChoice && thinking?.TryPickEnabled(out _) is not true;
        if (!takesForcedToolChoice && toolChoice is RequiredToolChoice or FunctionToolChoice)
        {
            system = AnthropicHelper.AppendForcedToolChoiceInstruction(system, toolChoice);
            toolChoice = new AutoToolChoice();
        }
        if (request.OutputFormat is { Schema: null })
            system = AnthropicHelper.AppendJsonModeInstruction(system);

        // Per-request instructions go in a second system block: Anthropic's cache prefix runs tools → system → messages,
        // so a block after the prompt keeps the tools and the prompt cacheable when only the instructions change.
        var instructions = string.IsNullOrWhiteSpace(request.Instructions) ? null : request.Instructions;
        MessageCreateParamsSystem systemParam = (system.Length, instructions) switch
        {
            (_, null) => new MessageCreateParamsSystem(system),
            (0, _) => new MessageCreateParamsSystem(instructions),
            _ => new MessageCreateParamsSystem(
                (IReadOnlyList<TextBlockParam>)[new TextBlockParam { Text = system }, new TextBlockParam { Text = instructions }]),
        };

        var built = new MessageCreateParams
        {
            Model = request.Model,
            System = systemParam,
            Messages = messages,
            // 필수요청사항으로 64K로 기본값을 설정합니다.
            MaxTokens = request.MaxTokens ?? 64000,
            // Temperature/TopP/TopK are added below (WithSamplingParameters), only for a model that accepts them.
            StopSequences = request.StopSequences?.ToList(),
            Tools = tools?.Count > 0 ? tools : null,
            // 다중 함수명(FunctionToolChoice.Names.Count > 1)은 Anthropic wire에 "이 N개 중 하나 강제"에
            // 해당하는 값이 없어 ToolChoiceAny로 근사합니다 — 대신 위에서 도구 목록 자체를 필터링합니다.
            // disable_parallel_tool_use rides on the tool choice; with no explicit choice it needs an auto choice to
            // carry it. Unset (or tools not sent) leaves the choice as before.
            ToolChoice = (tools?.Count > 0 ? request.AllowParallelToolCalls is false : false, toolChoice) switch
            {
                (_, NoneToolChoice) => new ToolChoiceNone(),
                (true, null or AutoToolChoice) => new ToolChoiceAuto { DisableParallelToolUse = true },
                (false, null or AutoToolChoice) => null,
                (var single, RequiredToolChoice or FunctionToolChoice { Names.Count: not 1 }) => single
                    ? new ToolChoiceAny { DisableParallelToolUse = true }
                    : new ToolChoiceAny(),
                (var single, FunctionToolChoice f) => single
                    ? new ToolChoiceTool(f.Names.First()) { DisableParallelToolUse = true }
                    : new ToolChoiceTool(f.Names.First()),
                _ => null
            },
            Thinking = thinking,
            OutputConfig = outputConfig,
            // Automatic caching: one top-level breakpoint the API places on the last cacheable block.
            CacheControl = _promptCaching switch
            {
                AnthropicPromptCaching.FiveMinutes => new CacheControlEphemeral(),
                AnthropicPromptCaching.OneHour => new CacheControlEphemeral { Ttl = Ttl.Ttl1h },
                _ => null,
            },
        };

        built = WithSamplingParameters(built, request, capabilities, warnings);
        return dropMismatched && replay.Sent.Count > 0 ? WithMismatchedThinkingDropped(built) : built;
    }

    // Only models that think adaptively bind their thinking, and the setting is a 400 next to `disabled` and `between_tools`.
    private static bool TakesBlockBinding(MessageGenerationRequest request, AnthropicModelCapabilities capabilities)
        => capabilities.ThinkingStyle == AnthropicThinkingStyle.Adaptive
           && !(request.ThinkingEffort is MessageThinkingEffort.None
                && capabilities.ThinkingOffStyle is AnthropicThinkingOffStyle.Disabled or AnthropicThinkingOffStyle.BetweenTools);

    /// <summary>
    /// Asks the API to drop the thinking blocks whose earlier content changed instead of refusing the request. The setting is
    /// in beta and the SDK's typed (non-beta) request has no member for it: it is added to the raw body.
    /// </summary>
    private static MessageCreateParams WithMismatchedThinkingDropped(MessageCreateParams built)
    {
        var body = new Dictionary<string, JsonElement>(built.RawBodyData, StringComparer.Ordinal);
        // Left out, thinking is adaptive on every model that binds its blocks; naming it changes nothing.
        var thinking = body.TryGetValue("thinking", out var sent) && sent.ValueKind == JsonValueKind.Object
            ? JsonObject.Create(sent)!
            : new JsonObject { ["type"] = "adaptive" };
        thinking["block_binding"] = new JsonObject { ["prefix_mismatch_behavior"] = "drop_block" };
        body["thinking"] = JsonSerializer.SerializeToElement(thinking);

        return MessageCreateParams.FromRawUnchecked(
            rawHeaderData: WithBindingBeta(built.RawHeaderData),
            rawQueryData: built.RawQueryData,
            rawBodyData: body);
    }

    private static Dictionary<string, JsonElement> WithBindingBeta(IReadOnlyDictionary<string, JsonElement> headers)
        => new(headers, StringComparer.OrdinalIgnoreCase) { ["anthropic-beta"] = JsonSerializer.SerializeToElement(ThinkingBindingBeta) };

    /// <summary>
    /// The caller's <c>temperature</c> / <c>top_p</c> / <c>top_k</c> where a consumer row says the endpoint takes them
    /// (<see cref="AnthropicModelCapabilities.SupportsSamplingParameters"/>; no built-in row does - the API version this SDK
    /// speaks has no such fields and answers 400). Everywhere else they are left out and, when the caller set one, the
    /// response says so. The SDK's typed request has no members for them: they are added to its raw body.
    /// </summary>
    private static MessageCreateParams WithSamplingParameters(
        MessageCreateParams built,
        MessageGenerationRequest request,
        AnthropicModelCapabilities capabilities,
        List<MessageWarning>? warnings)
    {
        if (request.Temperature is null && request.TopP is null && request.TopK is null)
            return built;

        // A request that thinks takes no sampling value either, on any model (measured under anthropic-version 2023-06-01 on
        // claude-haiku-4-5, claude-opus-4-5, claude-sonnet-4-6 and claude-opus-4-6, with `enabled` and with `adaptive` thinking): temperature 0 is a 400
        // («may only be set to 1 when thinking is enabled»), top_p 0.9 is a 400 («must be >= 0.95 or unset») and top_k is a 400
        // («must be unset»). The values stay out of such a request rather than turn a call that used to succeed into a 400.
        // A request whose thinking is off (None, or a budget that did not fit) carries them.
        var thinks = request.ThinkingEffort is not null and not MessageThinkingEffort.None && built.Thinking is not null;
        if (!capabilities.SupportsSamplingParameters || thinks)
        {
            var leftOut = new List<string>(3);
            if (request.Temperature is not null) leftOut.Add("temperature");
            if (request.TopP is not null) leftOut.Add("top_p");
            if (request.TopK is not null) leftOut.Add("top_k");
            warnings?.Add(MessageWarning.SamplingParametersNotApplied(
                request.Model, leftOut, capabilities.SupportsSamplingParameters ? MessageWarning.WhileThinking : null));
            return built;
        }

        var body = new Dictionary<string, JsonElement>(built.RawBodyData, StringComparer.Ordinal);
        if (request.Temperature is { } temperature)
            body["temperature"] = JsonSerializer.SerializeToElement(temperature);
        if (request.TopK is { } topK)
            body["top_k"] = JsonSerializer.SerializeToElement(topK);

        // These models take temperature or top_p, not both (measured on the same four: «`temperature` and `top_p` cannot both
        // be specified for this model. Please use only one.»); each alone, and either next to top_k, is a 200. When the caller
        // set both, temperature goes and top_p stays out, and the response says so.
        if (request.TopP is { } topP)
        {
            if (request.Temperature is null)
                body["top_p"] = JsonSerializer.SerializeToElement(topP);
            else
                warnings?.Add(MessageWarning.SamplingParametersNotApplied(
                    request.Model, ["top_p"], MessageWarning.TogetherWithTemperature));
        }

        return MessageCreateParams.FromRawUnchecked(
            rawHeaderData: built.RawHeaderData,
            rawQueryData: built.RawQueryData,
            rawBodyData: body);
    }

    /// <summary>
    /// The client for one request: the shared one, or — when the request carries its own headers
    /// (<see cref="MessageGenerationRequest.Headers"/>) — a copy whose <c>ExtraHeaders</c> are the configured ones with
    /// the request's on top, so a request value replaces a configured one of the same name. The SDK's per-request header
    /// data would be sent beside a configured header of the same name rather than instead of it; the copy shares the
    /// shared client's HTTP client. A request header that names the credential is refused.
    /// </summary>
    private IAnthropicClient ClientFor(MessageGenerationRequest request)
    {
        var headers = ProviderRequestHeaders.ResolveRequest(
            nameof(AnthropicConfig), nameof(AnthropicConfig.ApiKey), ["Authorization", "x-api-key"], request.Headers);
        if (headers is null)
            return _client;

        return _client.WithOptions(options =>
        {
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in options.ExtraHeaders ?? new Dictionary<string, string>())
                merged[name] = value;
            foreach (var (name, value) in headers)
                merged[name] = value;
            options.ExtraHeaders = merged;
            return options;
        });
    }

    private static string ToMediaType(ImageFormat format) => format switch
    {
        ImageFormat.Png => "image/png",
        ImageFormat.Jpeg => "image/jpeg",
        ImageFormat.Gif => "image/gif",
        ImageFormat.Webp => "image/webp",
        _ => throw new NotSupportedException($"not supported image format {format}")
    };

    /// <summary>
    /// The cache writes by TTL Anthropic reports (<c>cache_creation</c>: 5 minutes and 1 hour, priced differently), or null
    /// when it reported no breakdown. A TTL with no tokens is left out.
    /// </summary>
    /// <summary>
    /// The thinking share of <c>output_tokens</c> (<c>output_tokens_details.thinking_tokens</c>) — part of the output count,
    /// not added to it; null when the response does not report it.
    /// </summary>
    /// <summary>
    /// A replayed call's arguments as the object <c>tool_use.input</c> must be. Arguments the model wrote that are not
    /// one JSON object (cut off at the token limit, an array, a bare value) were never run - the tool loop gave the call
    /// a failure result - so they replay as an empty object instead of failing the whole next request.
    /// </summary>
    private static Dictionary<string, JsonElement> ReplayedToolInput(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return [];
        try
        {
            using var document = JsonDocument.Parse(input);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static int? ThinkingTokensOf(OutputTokensDetails? details)
        => details?.ThinkingTokens is { } thinking ? (int)thinking : null;

    internal static IReadOnlyList<CacheWriteTokens>? CacheWritesOf(CacheCreation? creation)
    {
        if (creation is null)
            return null;

        var writes = new List<CacheWriteTokens>(2);
        if (creation.Ephemeral5mInputTokens > 0)
            writes.Add(new CacheWriteTokens(TimeSpan.FromMinutes(5), (int)creation.Ephemeral5mInputTokens));
        if (creation.Ephemeral1hInputTokens > 0)
            writes.Add(new CacheWriteTokens(TimeSpan.FromHours(1), (int)creation.Ephemeral1hInputTokens));
        return writes;
    }

}

/// <summary>Lists of Anthropic model ids the provider treats specially when it builds a request.</summary>
public static class AnthropicHelper
{
    /// <summary>
    /// budget 방식 thinking 을 쓰는 Claude 4.x 모델 id — <see cref="AnthropicModelCapabilities.BuiltIn"/>의 재료입니다.
    /// 세대 판정은 이 목록이 아니라 <see cref="AnthropicModelCapabilities.Resolve"/>를 통해 합니다.
    /// </summary>
    public static readonly string[] LegacyModels =
    [
        "claude-haiku-4-5",
        "claude-haiku-4-5-20251001",
        "claude-sonnet-4",
        "claude-sonnet-4-20250514",
        "claude-sonnet-4-5",
        "claude-sonnet-4-5-20250929",
        "claude-opus-4",
        "claude-opus-4-20250514",
        "claude-opus-4-1",
        "claude-opus-4-1-20250805",
        "claude-opus-4-5",
        "claude-opus-4-5-20251101",
    ];

    /// <summary>
    /// 스키마 없는 JSON 모드(<see cref="IronHive.Abstractions.Messages.OutputFormat.Json"/>)를 시스템 프롬프트 끝의
    /// 명시 지시로 요구합니다 — Messages API 에는 스키마 없는 JSON 모드가 없습니다. 원문은 변경하지 않고 빈 줄로 잇습니다.
    /// </summary>
    public static string AppendJsonModeInstruction(string system)
    {
        const string instruction = "Respond with a single JSON object only: no text before or after it, and no code fence.";
        return string.IsNullOrWhiteSpace(system) ? instruction : $"{system.TrimEnd()}\n\n{instruction}";
    }

    /// <summary>
    /// 도구 호출 강제를 받지 않는 모델을 위해 시스템 프롬프트 끝에 명시 지시를 덧붙입니다
    /// (vendor 마이그레이션 가이드: <c>tool_choice: auto</c> + 명시 지시). 원문은 변경하지 않고 빈 줄로 잇습니다.
    /// </summary>
    public static string AppendForcedToolChoiceInstruction(string system, IronHive.Abstractions.Messages.ToolChoice? toolChoice)
    {
        var instruction = toolChoice switch
        {
            FunctionToolChoice { Names.Count: 1 } single =>
                $"You must respond by calling the tool named `{single.Names.First()}`. Do not answer in plain text.",
            FunctionToolChoice multiple =>
                $"You must respond by calling one of these tools: {string.Join(", ", multiple.Names.Select(n => $"`{n}`"))}. Do not answer in plain text.",
            _ => "You must respond by calling one of the provided tools. Do not answer in plain text.",
        };
        return string.IsNullOrWhiteSpace(system) ? instruction : $"{system.TrimEnd()}\n\n{instruction}";
    }

    /// <summary>
    /// Anthropic 구조화 출력이 지원하지 않는 스키마 구성을 Anthropic 호환 형태로 변환합니다.
    /// Anthropic은 nullable 유니온 타입(`type: [X, "null"]`)을 지원하지 않아 단일 타입으로 평탄화하고,
    /// 모든 object 스키마에 `additionalProperties: false`를 강제합니다. 원본은 변경하지 않습니다.
    /// </summary>
    public static JsonNode ToAnthropicCompatibleSchema(JsonNode schema)
    {
        var clone = schema.DeepClone();
        FlattenNullableAndRestrictProperties(clone);
        return clone;
    }

    /// <summary>
    /// <see cref="ITool.Parameters"/>를 Anthropic <c>input_schema</c> 사전으로 정규화합니다.
    /// 파라미터는 도구 출처에 따라 <see cref="JsonObject"/>(FunctionTool), <see cref="JsonElement"/>
    /// (AIFunction·MCP 도구의 <c>JsonSchema</c>), 다른 <see cref="JsonNode"/>, JSON 문자열, POCO 중
    /// 무엇이든 될 수 있고, 어느 형태든 같은 스키마로 나가야 합니다. Messages API는
    /// <c>input_schema.type == "object"</c>를 요구하므로 <c>type</c>이 없으면 채우고, 파라미터가 없는
    /// 도구는 <c>{"type":"object","properties":{}}</c>로 보냅니다.
    /// </summary>
    internal static Dictionary<string, JsonElement> ToInputSchema(object? parameters)
    {
        var node = parameters switch
        {
            null => null,
            JsonObject obj => obj,
            JsonNode other => other as JsonObject,
            JsonElement { ValueKind: JsonValueKind.Object } element => JsonObject.Create(element),
            JsonElement => null,
            string json => TryParseObject(json),
            _ => JsonSerializer.SerializeToNode(parameters) as JsonObject,
        };

        var dictionary = node?.Deserialize<Dictionary<string, JsonElement>>() ?? new Dictionary<string, JsonElement>();
        if (!dictionary.ContainsKey("type"))
            dictionary["type"] = JsonSerializer.SerializeToElement("object");
        if (!dictionary.ContainsKey("properties"))
            dictionary["properties"] = JsonSerializer.SerializeToElement(new JsonObject());
        return dictionary;

        static JsonObject? TryParseObject(string json)
        {
            try { return JsonNode.Parse(json) as JsonObject; }
            catch (JsonException) { return null; }
        }
    }

    // ToAnthropicCompatibleSchema가 최초 1회 호출하고, 아래에서 각 object/array 자식으로
    // 재귀 호출됩니다(중첩 object의 properties, array의 items 등). 이 재귀 특성 때문에
    // 하나의 지역 함수로 접었을 때 진입점(1회성 clone)과 순회 로직(재귀)이 뒤섞여 읽기 어려워
    // 별도 private 메서드로 분리했습니다.
    private static void FlattenNullableAndRestrictProperties(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["properties"] is JsonObject properties)
                {
                    var required = new HashSet<string>();
                    if (obj["required"] is JsonArray requiredArray)
                    {
                        foreach (var item in requiredArray)
                        {
                            if (item?.GetValue<string>() is { } name)
                                required.Add(name);
                        }
                    }

                    var newRequired = new JsonArray();
                    foreach (var (key, value) in properties.ToList())
                    {
                        var isNullable = false;
                        if (value is JsonObject propertySchema && propertySchema["type"] is JsonArray typeArray)
                        {
                            string? keepType = null;
                            foreach (var typeEntry in typeArray)
                            {
                                var typeName = typeEntry?.GetValue<string>();
                                if (typeName == "null")
                                    isNullable = true;
                                else if (typeName != null && keepType is null)
                                    keepType = typeName;
                            }
                            if (keepType != null)
                                propertySchema["type"] = keepType;
                        }

                        if (!isNullable || required.Contains(key))
                            newRequired.Add(JsonValue.Create(key));
                    }

                    if (newRequired.Count > 0)
                        obj["required"] = newRequired;
                    else
                        obj.Remove("required");

                    obj["additionalProperties"] = false;
                }

                foreach (var (_, value) in obj.ToList())
                    FlattenNullableAndRestrictProperties(value);
                break;

            case JsonArray arr:
                foreach (var item in arr.ToList())
                    FlattenNullableAndRestrictProperties(item);
                break;
        }
    }
}
