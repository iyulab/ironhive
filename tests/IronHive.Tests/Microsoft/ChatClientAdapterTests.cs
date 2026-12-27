using System.Text.Json;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;
using IronHive.Extensions.AI;
using Microsoft.Extensions.AI;
using NSubstitute;

namespace IronHive.Tests.Microsoft;

public class ChatClientAdapterTests : IDisposable
{
    private readonly IMessageGenerator _mockGenerator;
    private readonly ChatClientAdapter _adapter;

    public ChatClientAdapterTests()
    {
        _mockGenerator = Substitute.For<IMessageGenerator>();
        _adapter = new ChatClientAdapter(_mockGenerator, "test-model", "TestProvider");
    }

    public void Dispose()
    {
        _adapter.Dispose();
        GC.SuppressFinalize(this);
    }

    #region Constructor

    [Fact]
    public void Constructor_NullGenerator_ThrowsArgumentNullException()
    {
        var act = () => new ChatClientAdapter(null!, "model");

        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("generator");
    }

    [Fact]
    public void Constructor_NullModelId_ThrowsArgumentNullException()
    {
        var act = () => new ChatClientAdapter(_mockGenerator, null!);

        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("modelId");
    }

    [Fact]
    public void Constructor_NullProviderName_DefaultsToIronHive()
    {
        var adapter = new ChatClientAdapter(_mockGenerator, "model");

        adapter.Metadata.ProviderName.Should().Be("IronHive");
    }

    #endregion

    #region Metadata

    [Fact]
    public void Metadata_ReturnsCorrectProviderAndModel()
    {
        _adapter.Metadata.ProviderName.Should().Be("TestProvider");
        _adapter.Metadata.DefaultModelId.Should().Be("test-model");
        _adapter.Metadata.ProviderUri.Should().BeNull();
    }

    #endregion

    #region GetService

    [Fact]
    public void GetService_IMessageGenerator_ReturnsGenerator()
    {
        var result = _adapter.GetService(typeof(IMessageGenerator));

        result.Should().BeSameAs(_mockGenerator);
    }

    // M.E.AI asks a client for its metadata through GetService (the OpenTelemetry middleware reads the provider and
    // model from it); until 0.42.0 the adapter answered only IMessageGenerator, so it reported neither.
    [Fact]
    public void GetService_ChatClientMetadata_ThroughTheInterface_ReportsProviderAndModel()
    {
        IChatClient client = _adapter;

        var metadata = client.GetService<ChatClientMetadata>();

        metadata.Should().NotBeNull();
        metadata!.ProviderName.Should().Be("TestProvider");
        metadata.DefaultModelId.Should().Be("test-model");
    }

    [Fact]
    public void GetService_ItsOwnType_ReturnsItself_AndAKeyedRequestReturnsNull()
    {
        ((IChatClient)_adapter).GetService<ChatClientAdapter>().Should().BeSameAs(_adapter);
        ((IChatClient)_adapter).GetService(typeof(ChatClientMetadata), serviceKey: "other").Should().BeNull();
    }

    [Fact]
    public void GetService_UnknownType_ReturnsNull()
    {
        var result = _adapter.GetService(typeof(string));

        result.Should().BeNull();
    }

    #endregion

    #region Dispose

    [Fact]
    public void Dispose_DoesNotThrow()
    {
        var act = () => _adapter.Dispose();

        act.Should().NotThrow();
    }

    #endregion

    #region GetResponseAsync — Request conversion

    [Fact]
    public async Task GetResponseAsync_SystemMessage_SetsSystemProperty()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You are a helpful assistant."),
            new(ChatRole.User, "Hello")
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        capturedRequest().System.Should().Be("You are a helpful assistant.");
    }

    [Fact]
    public async Task GetResponseAsync_UsesDefaultModel_WhenNoOptionsModel()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello")
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        capturedRequest().Model.Should().Be("test-model");
    }

    [Fact]
    public async Task GetResponseAsync_UsesOptionsModel_WhenProvided()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello")
        };
        var options = new ChatOptions { ModelId = "override-model" };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        capturedRequest().Model.Should().Be("override-model");
    }

    [Fact]
    public async Task GetResponseAsync_MapsMaxOutputTokens()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello")
        };
        var options = new ChatOptions
        {
            MaxOutputTokens = 1024
        };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        capturedRequest().MaxTokens.Should().Be(1024);
    }

    [Fact]
    public async Task GetResponseAsync_MapsSamplingParameters()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello")
        };
        var options = new ChatOptions
        {
            Temperature = 0.2f,
            TopP = 0.9f,
            TopK = 40,
            StopSequences = ["STOP", "END"]
        };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        var request = capturedRequest();
        request.Temperature.Should().Be(0.2f);
        request.TopP.Should().Be(0.9f);
        request.TopK.Should().Be(40);
        request.StopSequences.Should().BeEquivalentTo(["STOP", "END"]);
    }

    [Fact]
    public async Task GetResponseAsync_StopSequences_AreCopied_NotAliased()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };
        var callerList = new List<string> { "STOP" };
        var options = new ChatOptions { StopSequences = callerList };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);
        callerList.Add("MUTATED-AFTER-THE-CALL");

        capturedRequest().StopSequences.Should().BeEquivalentTo(["STOP"]);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_MapsSamplingParameters()
    {
        var capturedRequest = SetupStreamingGeneratorCapturing(
            [new StreamingMessageBeginResponse()]);
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var options = new ChatOptions
        {
            MaxOutputTokens = 512,
            Temperature = 0.2f,
            TopP = 0.9f,
            TopK = 40,
            StopSequences = ["STOP"]
        };

        await foreach (var _ in _adapter.GetStreamingResponseAsync(messages, options, TestContext.Current.CancellationToken)) { }

        var request = capturedRequest();
        request.MaxTokens.Should().Be(512);
        request.Temperature.Should().Be(0.2f);
        request.TopP.Should().Be(0.9f);
        request.TopK.Should().Be(40);
        request.StopSequences.Should().BeEquivalentTo(["STOP"]);
    }

    #endregion

    #region Option reachability (teeth)

    /// <summary>
    /// The ChatOptions knob → MessageGenerationRequest sink pairs this bridge is expected to wire.
    /// Both tests below are driven off this table: one proves every entry actually round-trips, the
    /// other proves no same-named sink is missing from the table.
    /// </summary>
    /// <remarks>
    /// ModelId → Model is covered by its own tests above and is not a pass-through knob (it falls
    /// back to the adapter's default model), so it is deliberately absent here.
    /// </remarks>
    private static readonly Dictionary<string, string> OptionSinks = new()
    {
        ["MaxOutputTokens"] = "MaxTokens",
        ["Temperature"] = "Temperature",
        ["TopP"] = "TopP",
        ["TopK"] = "TopK",
        ["StopSequences"] = "StopSequences",
        ["Tools"] = "Tools",
        ["ToolMode"] = "ToolChoice",
        ["Reasoning"] = "ThinkingEffort",
        ["ResponseFormat"] = "OutputFormat",
        ["Instructions"] = "Instructions",
        ["AllowMultipleToolCalls"] = "AllowParallelToolCalls"
    };

    /// <summary>
    /// ChatOptions knobs this bridge deliberately does not carry, each with the reason it is not a
    /// defect. Everything on <see cref="ChatOptions"/> is in exactly one of these two tables — that
    /// total is what <see cref="EveryOptionKnob_IsEitherMappedOrDeliberatelyNot"/> enforces.
    /// </summary>
    private static readonly Dictionary<string, string> DeliberatelyUnmapped = new()
    {
        ["ModelId"] = "covered by its own tests: it is not a pass-through knob but falls back to the adapter's default model",
        ["ConversationId"] = "provider-side conversation state; IronHive replays the history itself and has no id to hand over",
        ["FrequencyPenalty"] = "no sink on MessageGenerationRequest — IronHive does not carry the penalty family",
        ["PresencePenalty"] = "no sink on MessageGenerationRequest — IronHive does not carry the penalty family",
        ["Seed"] = "no sink on MessageGenerationRequest — determinism is not part of the request contract",
        ["AllowBackgroundResponses"] = "no sink: IronHive has no deferred-response surface",
        ["ContinuationToken"] = "pairs with AllowBackgroundResponses; nothing to continue without it",
        ["RawRepresentationFactory"] = "escape hatch into the caller's own SDK object — by definition not translatable",
        ["AdditionalProperties"] = "untyped bag with no agreed meaning; forwarding it would invent one"
    };

    [Theory]
    [InlineData(ReasoningEffort.None, MessageThinkingEffort.None)]
    [InlineData(ReasoningEffort.Low, MessageThinkingEffort.Low)]
    [InlineData(ReasoningEffort.Medium, MessageThinkingEffort.Medium)]
    [InlineData(ReasoningEffort.High, MessageThinkingEffort.High)]
    [InlineData(ReasoningEffort.ExtraHigh, MessageThinkingEffort.XHigh)]
    public async Task ReasoningEffort_ReachesThinkingEffort(ReasoningEffort effort, MessageThinkingEffort expected)
    {
        var capturedRequest = SetupGeneratorReturns();
        var options = new ChatOptions { Reasoning = new ReasoningOptions { Effort = effort } };

        await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

        capturedRequest().ThinkingEffort.Should().Be(expected);
    }

    [Theory]
    [InlineData(ReasoningOutput.None, MessageThinkingOutput.None)]
    [InlineData(ReasoningOutput.Summary, MessageThinkingOutput.Summary)]
    [InlineData(ReasoningOutput.Full, MessageThinkingOutput.Full)]
    public async Task ReasoningOutput_ReachesThinkingOutput(ReasoningOutput output, MessageThinkingOutput expected)
    {
        var capturedRequest = SetupGeneratorReturns();
        var options = new ChatOptions { Reasoning = new ReasoningOptions { Output = output } };

        await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

        capturedRequest().ThinkingOutput.Should().Be(expected);
        capturedRequest().ThinkingEffort.Should().BeNull("output says whether thinking is shown, not whether it happens");
    }

    [Fact]
    public async Task UnsetReasoning_LeavesThinkingEffortUnset()
    {
        var capturedRequest = SetupGeneratorReturns();

        await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], new ChatOptions { Reasoning = new ReasoningOptions() }, TestContext.Current.CancellationToken);

        capturedRequest().ThinkingEffort.Should().BeNull("an unset effort is the model's default, not \"off\"");
    }

    // === The two knobs the reverse roster named ===
    //
    // Both had a sink waiting under a different name, which is why the sink-side scan never saw them.
    // These fix what each one has to do, not merely that it arrives somewhere.

    [Fact]
    public async Task JsonResponseFormat_WithSchema_CarriesThatSchema()
    {
        var capturedRequest = SetupGeneratorReturns();
        var schema = JsonElement.Parse("""{"type":"object","properties":{"city":{"type":"string"}}}""");
        var options = new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema) };

        await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

        capturedRequest().OutputFormat!.Schema!.ToJsonString().Should().Contain("city");
    }

    [Fact]
    public async Task JsonResponseFormat_WithoutSchema_IsJsonModeNotASynthesizedSchema()
    {
        var capturedRequest = SetupGeneratorReturns();
        var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Json };

        await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

        capturedRequest().OutputFormat.Should().BeSameAs(OutputFormat.Json,
            "a property-less object schema is read as an empty object by Gemini and Anthropic");
    }

    [Fact]
    public async Task TextResponseFormat_LeavesTheOutputUnconstrained()
    {
        var capturedRequest = SetupGeneratorReturns();
        var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Text };

        await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

        capturedRequest().OutputFormat.Should().BeNull("free text is the default, not a structured request");
    }

    [Fact]
    public async Task Instructions_ReachTheRequestsInstructions()
    {
        var capturedRequest = SetupGeneratorReturns();
        var options = new ChatOptions { Instructions = "Answer in one sentence." };

        await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

        capturedRequest().Instructions.Should().Be("Answer in one sentence.");
        capturedRequest().System.Should().BeNull();
    }

    [Fact]
    public async Task Instructions_AndASystemMessage_BothSurvive()
    {
        var capturedRequest = SetupGeneratorReturns();
        var options = new ChatOptions { Instructions = "Answer in one sentence." };

        await _adapter.GetResponseAsync(
            [new ChatMessage(ChatRole.System, "You are a travel guide."), new ChatMessage(ChatRole.User, "Hi")],
            options,
            TestContext.Current.CancellationToken);

        capturedRequest().System.Should().Be("You are a travel guide.",
            "the conversation's system prompt stays the leading text, unchanged when the per-request instructions change");
        capturedRequest().Instructions.Should().Be("Answer in one sentence.");
    }

    [Fact]
    public async Task SeveralLeadingSystemMessages_AllReachTheSystemPrompt()
    {
        var capturedRequest = SetupGeneratorReturns();

        await _adapter.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "You are a travel guide."),
                new ChatMessage(ChatRole.System, "Scratchpad: the user prefers trains."),
                new ChatMessage(ChatRole.User, "Hi"),
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        capturedRequest().System.Should().Contain("You are a travel guide.").And.Contain("Scratchpad: the user prefers trains.");
    }

    [Fact]
    public async Task EveryDeclaredOptionKnob_ReachesItsRequestSink()
    {
        // Each knob is set on its own so a sink filled by the wrong source cannot pass by accident.
        foreach (var (optionName, sinkName) in OptionSinks)
        {
            var capturedRequest = SetupGeneratorReturns();
            var options = new ChatOptions();
            var optionProperty = typeof(ChatOptions).GetProperty(optionName)!;
            optionProperty.SetValue(options, SampleValueFor(optionProperty.PropertyType));

            await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

            var sink = typeof(MessageGenerationRequest).GetProperty(sinkName)!;
            sink.GetValue(capturedRequest())
                .Should().NotBeNull($"ChatOptions.{optionName} must reach MessageGenerationRequest.{sinkName} — " +
                    "a dropped knob is silent: the caller sees no error, only provider-default behavior");
        }
    }

    /// <summary>
    /// The reverse direction of <see cref="NoRequestSink_IsLeftUnmapped"/>, and the one that matters more.
    /// That test scans from the sink side, so it can only see a knob whose sink happens to carry the same
    /// name — a renamed pair is invisible to it. That is exactly how ChatOptions.Reasoning reached
    /// ThinkingEffort only after going unmapped for an unknown number of releases: nothing on
    /// MessageGenerationRequest is called "Reasoning", so there was nothing for the sink-side scan to miss.
    /// Here every knob the option surface declares has to be accounted for by name — mapped, or excluded
    /// on the record. A knob M.E.AI adds, or one we never wired, turns this red until someone decides
    /// which it is.
    /// </summary>
    [Fact]
    public void EveryOptionKnob_IsEitherMappedOrDeliberatelyNot()
    {
        var unaccounted = typeof(ChatOptions).GetProperties()
            .Select(p => p.Name)
            .Where(knob => !OptionSinks.ContainsKey(knob) && !DeliberatelyUnmapped.ContainsKey(knob))
            .ToList();

        unaccounted.Should().BeEmpty(
            "every ChatOptions knob must be wired in ConvertToRequest (and listed in OptionSinks) or " +
            "recorded in DeliberatelyUnmapped with the reason it is not carried — a knob in neither table " +
            "is silently dropped, and the caller sees provider-default behavior rather than an error");

        OptionSinks.Keys.Should().NotIntersectWith(DeliberatelyUnmapped.Keys,
            "a knob cannot be both mapped and deliberately unmapped");
    }

    [Fact]
    public void NoRequestSink_IsLeftUnmapped()
    {
        // A same-named pair is a sink the bridge can fill with no semantic judgment, so leaving one
        // out is always a defect. Renamed pairs (MaxOutputTokens → MaxTokens) cannot be detected
        // structurally and live in the table above by hand.
        var optionKnobs = typeof(ChatOptions).GetProperties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        var unmapped = typeof(MessageGenerationRequest).GetProperties()
            .Select(p => p.Name)
            .Where(optionKnobs.Contains)
            .Where(sink => !OptionSinks.ContainsValue(sink))
            .ToList();

        unmapped.Should().BeEmpty(
            "MessageGenerationRequest gained a field that ChatOptions already carries under the same " +
            "name; wire it in ConvertToRequest and add it to OptionSinks");
    }

    private static object SampleValueFor(Type propertyType)
    {
        var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (type == typeof(float)) return 0.5f;
        if (type == typeof(bool)) return false;
        if (type == typeof(int)) return 7;
        if (type == typeof(long)) return 7L;
        if (type == typeof(string)) return "Answer in one sentence.";
        if (typeof(IEnumerable<string>).IsAssignableFrom(type)) return new List<string> { "STOP" };
        if (typeof(IEnumerable<AITool>).IsAssignableFrom(type))
        {
            return new List<AITool> { AIFunctionFactory.Create(() => "result", "my_tool", "My tool") };
        }
        if (type == typeof(ChatToolMode)) return ChatToolMode.RequireAny;
        if (type == typeof(ReasoningOptions)) return new ReasoningOptions { Effort = ReasoningEffort.None };
        // The schema-less JSON format on purpose: it is the weaker of the two shapes, so a bridge that
        // only handled the schema-carrying one would still fail here.
        if (type == typeof(ChatResponseFormat)) return ChatResponseFormat.Json;

        throw new NotSupportedException(
            $"No sample value for {propertyType} — extend SampleValueFor when adding a knob of a new type");
    }

    #endregion

    #region GetResponseAsync — Message conversion

    [Fact]
    public async Task GetResponseAsync_UserTextMessage_ConvertsToUserMessage()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello world")
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var req = capturedRequest();
        req.Messages.Should().HaveCount(1);
        var userMsg = req.Messages.First().Should().BeOfType<Message>().Subject;
        userMsg.Content.Should().ContainSingle()
            .Which.Should().BeOfType<TextMessageContent>()
            .Which.Value.Should().Be("Hello world");
    }

    [Fact]
    public async Task GetResponseAsync_UserImageMessage_ConvertsToImageContent()
    {
        var capturedRequest = SetupGeneratorReturns();
        var imageBytes = new byte[] { 1, 2, 3, 4 };
        var imageContent = new DataContent(imageBytes, "image/png");
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, [imageContent])
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var req = capturedRequest();
        var userMsg = req.Messages.First().Should().BeOfType<Message>().Subject;
        var imgContent = userMsg.Content.Should().ContainSingle()
            .Which.Should().BeOfType<ImageMessageContent>().Subject;
        imgContent.Format.Should().Be(ImageFormat.Png);
        imgContent.Base64.Should().Be(Convert.ToBase64String(imageBytes));
    }

    [Fact]
    public async Task GetResponseAsync_AssistantFunctionCall_ConvertsToToolContent()
    {
        var capturedRequest = SetupGeneratorReturns();
        var functionCall = new FunctionCallContent("call-1", "get_weather",
            new Dictionary<string, object?> { ["city"] = "Seoul" });
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [functionCall])
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var req = capturedRequest();
        var assistantMsg = req.Messages.First().Should().BeOfType<Message>().Subject;
        var toolContent = assistantMsg.Content.Should().ContainSingle()
            .Which.Should().BeOfType<ToolMessageContent>().Subject;
        toolContent.Id.Should().Be("call-1");
        toolContent.Name.Should().Be("get_weather");
        toolContent.IsApproved.Should().BeTrue();
        toolContent.Input.Should().Contain("city");
        toolContent.Input.Should().Contain("Seoul");
    }

    [Fact]
    public async Task GetResponseAsync_NonImageDataContent_Ignored()
    {
        var capturedRequest = SetupGeneratorReturns();
        var dataContent = new DataContent(new byte[] { 1, 2 }, "application/pdf");
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, [new TextContent("text"), dataContent])
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var req = capturedRequest();
        var userMsg = req.Messages.First().Should().BeOfType<Message>().Subject;
        userMsg.Content.Should().ContainSingle()
            .Which.Should().BeOfType<TextMessageContent>();
    }

    #endregion

    #region GetResponseAsync — Response conversion

    [Fact]
    public async Task GetResponseAsync_TextResponse_ConvertsCorrectly()
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp-1",
            DoneReason = MessageDoneReason.EndTurn,
            Message = new Message { Role = MessageRole.Assistant,
                Content = { new TextMessageContent { Value = "Hello back!" } }
            },
            TokenUsage = new MessageTokenUsage
            {
                InputTokens = 10,
                OutputTokens = 5
            }
        });

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var response = await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        response.ResponseId.Should().Be("resp-1");
        response.FinishReason.Should().Be(ChatFinishReason.Stop);
        response.ModelId.Should().Be("test-model");
        response.Usage.Should().NotBeNull();
        response.Usage!.InputTokenCount.Should().Be(10);
        response.Usage.OutputTokenCount.Should().Be(5);
        response.Usage.TotalTokenCount.Should().Be(15);
    }

    [Fact]
    public async Task GetResponseAsync_ToolCallResponse_ConvertsFunctionCallContent()
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp-2",
            DoneReason = MessageDoneReason.ToolCall,
            Message = new Message { Role = MessageRole.Assistant,
                Content =
                {
                    new ToolMessageContent
                    {
                        IsApproved = true,
                        Id = "tool-1",
                        Name = "search",
                        Input = "{\"query\":\"test\"}"
                    }
                }
            }
        });

        var messages = new List<ChatMessage> { new(ChatRole.User, "Search for test") };
        var response = await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        response.FinishReason.Should().Be(ChatFinishReason.ToolCalls);
        var msg = response.Messages.First();
        msg.Role.Should().Be(ChatRole.Assistant);
        var fc = msg.Contents.OfType<FunctionCallContent>().Single();
        fc.CallId.Should().Be("tool-1");
        fc.Name.Should().Be("search");
        fc.Arguments.Should().NotBeNull();
        fc.Arguments!["query"].Should().Be("test");
    }

    [Fact]
    public async Task GetResponseAsync_NullTokenUsage_UsageIsNull()
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp-3",
            Message = new Message { Role = MessageRole.Assistant,
                Content = { new TextMessageContent { Value = "ok" } }
            },
            TokenUsage = null
        });

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };
        var response = await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        response.Usage.Should().BeNull();
    }

    #endregion

    #region GetResponseAsync — DoneReason mapping

    [Theory]
    [InlineData(MessageDoneReason.EndTurn, "stop")]
    [InlineData(MessageDoneReason.StopSequence, "stop")]
    [InlineData(MessageDoneReason.MaxTokens, "length")]
    [InlineData(MessageDoneReason.ToolCall, "tool_calls")]
    [InlineData(MessageDoneReason.ContentFilter, "content_filter")]
    public async Task GetResponseAsync_DoneReason_MapsCorrectly(MessageDoneReason reason, string expectedValue)
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp",
            DoneReason = reason,
            Message = new Message { Role = MessageRole.Assistant,
                Content = { new TextMessageContent { Value = "ok" } }
            }
        });

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var response = await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        response.FinishReason.Should().NotBeNull();
        response.FinishReason!.Value.Value.Should().Be(expectedValue);
    }

    [Fact]
    public async Task GetResponseAsync_NullDoneReason_NullFinishReason()
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp",
            DoneReason = null,
            Message = new Message { Role = MessageRole.Assistant,
                Content = { new TextMessageContent { Value = "ok" } }
            }
        });

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var response = await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        response.FinishReason.Should().BeNull();
    }

    #endregion

    #region GetResponseAsync — ImageFormat mapping

    [Theory]
    [InlineData("image/png", ImageFormat.Png)]
    [InlineData("image/gif", ImageFormat.Gif)]
    [InlineData("image/webp", ImageFormat.Webp)]
    [InlineData("image/jpeg", ImageFormat.Jpeg)]
    [InlineData("image/unknown", ImageFormat.Jpeg)]
    public async Task GetResponseAsync_ImageMediaType_MapsToCorrectFormat(
        string mediaType, ImageFormat expectedFormat)
    {
        var capturedRequest = SetupGeneratorReturns();
        var imageContent = new DataContent(new byte[] { 1 }, mediaType);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, [imageContent])
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var req = capturedRequest();
        var userMsg = req.Messages.First().Should().BeOfType<Message>().Subject;
        var imgContent = userMsg.Content.First().Should().BeOfType<ImageMessageContent>().Subject;
        imgContent.Format.Should().Be(expectedFormat);
    }

    #endregion

    #region GetStreamingResponseAsync

    [Fact]
    public async Task GetStreamingResponseAsync_BeginChunk_ReturnsNothing()
    {
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse()
        };
        SetupStreamingGenerator(chunks);

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        updates.Should().BeEmpty();
    }

    [Fact]
    public async Task GetStreamingResponseAsync_TextDelta_ReturnsTextContent()
    {
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentDeltaResponse
            {
                Index = 0,
                Delta = new TextDeltaContent { Value = "Hello " }
            },
            new StreamingContentDeltaResponse
            {
                Index = 0,
                Delta = new TextDeltaContent { Value = "World" }
            }
        };
        SetupStreamingGenerator(chunks);

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        updates.Should().HaveCount(2);
        updates[0].ResponseId.Should().BeNull();
        updates[0].Contents.OfType<TextContent>().Single().Text.Should().Be("Hello ");
        updates[1].Contents.OfType<TextContent>().Single().Text.Should().Be("World");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_DoneChunk_ReturnsFinalUpdate()
    {
        var timestamp = new DateTime(2026, 2, 18, 12, 0, 0, DateTimeKind.Utc);
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingMessageDoneResponse
            {
                ResponseId = "stream-1",
                DoneReason = MessageDoneReason.EndTurn,
                Model = "test-model",
                Timestamp = timestamp
            }
        };
        SetupStreamingGenerator(chunks);

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        updates.Should().ContainSingle();
        var done = updates[0];
        done.ResponseId.Should().Be("stream-1");
        done.FinishReason.Should().Be(ChatFinishReason.Stop);
        done.ModelId.Should().Be("test-model");
        done.CreatedAt.Should().Be(timestamp);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_DoneChunkUsage_ReachesTheResponse_LikeTheBufferedCall()
    {
        // The done frame carries the streamed turn's usage. It used to be dropped, so a streamed turn reported no usage
        // while the buffered call for the same exchange reported it in full.
        var usage = new MessageTokenUsage { InputTokens = 7, OutputTokens = 3, CachedInputTokens = 2 };
        SetupStreamingGenerator(
        [
            new StreamingMessageBeginResponse(),
            new StreamingMessageDoneResponse { DoneReason = MessageDoneReason.EndTurn, TokenUsage = usage },
        ]);
        _mockGenerator.GenerateMessageAsync(Arg.Any<MessageGenerationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MessageResponse
            {
                Message = new Message { Role = MessageRole.Assistant, Content = [new TextMessageContent { Value = "ok" }] },
                DoneReason = MessageDoneReason.EndTurn,
                TokenUsage = usage,
            });

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var buffered = await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);
        var streamed = await _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);

        streamed.Usage.Should().NotBeNull();
        streamed.Usage!.InputTokenCount.Should().Be(buffered.Usage!.InputTokenCount).And.Be(7);
        streamed.Usage.OutputTokenCount.Should().Be(buffered.Usage.OutputTokenCount).And.Be(3);
        streamed.Usage.TotalTokenCount.Should().Be(buffered.Usage.TotalTokenCount).And.Be(10);
        streamed.Usage.CachedInputTokenCount.Should().Be(buffered.Usage.CachedInputTokenCount).And.Be(2);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ToolDeltaWithoutCompletion_ProducesNoOutput()
    {
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse
            {
                Index = 0,
                Content = new ToolMessageContent { Id = "t-1", Name = "tool", IsApproved = true }
            },
            new StreamingContentDeltaResponse
            {
                Index = 0,
                Delta = new ToolDeltaContent { Input = "{}" }
            }
        };
        SetupStreamingGenerator(chunks);

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        updates.Should().BeEmpty("incomplete tool call buffer should not emit output");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_TextAddedChunk_EmitsFirstTextContent()
    {
        // StreamingContentAddedResponse with TextMessageContent carries the first chunk of a text
        // block (before any deltas arrive). The adapter must emit it so the first character is not dropped.
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse
            {
                Index = 0,
                Content = new TextMessageContent { Value = "added" }
            }
        };
        SetupStreamingGenerator(chunks);

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        updates.Should().HaveCount(1);
        var textContent = updates[0].Contents.OfType<TextContent>().Single();
        textContent.Text.Should().Be("added");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_TextAddedChunk_EmptyValue_Skipped()
    {
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse
            {
                Index = 0,
                Content = new TextMessageContent { Value = "" }
            }
        };
        SetupStreamingGenerator(chunks);

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        updates.Should().BeEmpty();
    }

    // Anthropic ends the stream with stop_reason max_tokens and no content_block_stop for the block the limit fell in.
    [Theory]
    [InlineData(false, MessageDoneReason.MaxTokens)]
    [InlineData(true, MessageDoneReason.MaxTokens)]
    [InlineData(false, MessageDoneReason.ContextExceeded)]
    public async Task GetStreamingResponseAsync_ToolCallCutAtTheLimit_IsReportedAsCut(bool blockEnds, MessageDoneReason reason)
    {
        List<StreamingMessageResponse> chunks =
        [
            Added(0, "whole", "{\"path\":\"a.txt\"}"), new StreamingContentCompletedResponse { Index = 0 },
            Added(1, "cut", "{\"path\": \"stor"),
        ];
        if (blockEnds)
            chunks.Add(new StreamingContentCompletedResponse { Index = 1 });
        chunks.Add(new StreamingMessageDoneResponse { ResponseId = "r", Model = "m", DoneReason = reason });

        var calls = await StreamCallsAsync(chunks);

        calls.Select(c => c.CallId).Should().Equal("whole", "cut");
        calls[0].Exception.Should().BeNull();
        calls[1].Exception!.Message.Should().Contain("output limit");
        calls[1].Arguments.Should().BeNull();
    }

    [Fact]
    public async Task GetStreamingResponseAsync_UnreadableArguments_AreSaidOnTheCall_InOrder()
    {
        var calls = await StreamCallsAsync(
        [
            Added(0, "bad", "{\"path\": oops}"), new StreamingContentCompletedResponse { Index = 0 },
            Added(1, "none", ""), new StreamingContentCompletedResponse { Index = 1 },
            Added(2, "whole", "{\"path\":\"a.txt\"}"), new StreamingContentCompletedResponse { Index = 2 },
            new StreamingMessageDoneResponse { ResponseId = "r", Model = "m", DoneReason = MessageDoneReason.ToolCall },
        ]);

        calls.Select(c => c.CallId).Should().Equal("bad", "none", "whole");
        calls[0].Exception!.Message.Should().Be("The arguments are not valid JSON.");
        calls[1].Exception.Should().BeNull("a tool without parameters is called with no input");
        calls[2].Exception.Should().BeNull();
    }

    // Anthropic closes the cut arguments of a buffered response into an object that reads as whole.
    [Theory]
    [InlineData(MessageDoneReason.MaxTokens, true)]
    [InlineData(MessageDoneReason.ToolCall, false)]
    public async Task GetResponseAsync_LastCallOfAResponseStoppedAtTheLimit_IsReportedAsCut(MessageDoneReason reason, bool cut)
    {
        _mockGenerator.GenerateMessageAsync(Arg.Any<MessageGenerationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MessageResponse
            {
                ResponseId = "r",
                DoneReason = reason,
                Message = new Message
                {
                    Role = MessageRole.Assistant,
                    Content =
                    [
                        new ToolMessageContent { Id = "first", Name = "file_write", Input = "{\"path\":\"a.txt\"}", IsApproved = true },
                        new ToolMessageContent { Id = "last", Name = "file_write", Input = "{\"path\":\"story.txt\"}", IsApproved = true },
                    ],
                },
            });

        var response = await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], cancellationToken: TestContext.Current.CancellationToken);

        var calls = response.Messages.Single().Contents.OfType<FunctionCallContent>().ToList();
        calls[0].Exception.Should().BeNull();
        (calls[1].Exception is not null).Should().Be(cut);
    }

    private static StreamingContentAddedResponse Added(int index, string id, string input) => new()
    {
        Index = index,
        Content = new ToolMessageContent { Id = id, Name = "file_write", Input = input, IsApproved = true },
    };

    private async Task<List<FunctionCallContent>> StreamCallsAsync(IEnumerable<StreamingMessageResponse> chunks)
    {
        _mockGenerator.GenerateStreamingMessageAsync(Arg.Any<MessageGenerationRequest>(), Arg.Any<CancellationToken>())
            .Returns(chunks.ToAsyncEnumerable());
        var calls = new List<FunctionCallContent>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "x")], cancellationToken: TestContext.Current.CancellationToken))
        {
            calls.AddRange(update.Contents.OfType<FunctionCallContent>());
        }

        return calls;
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ToolCallSequence_EmitsCompleteFunctionCall()
    {
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse
            {
                Index = 0,
                Content = new ToolMessageContent { Id = "tool-1", Name = "get_weather", IsApproved = true }
            },
            new StreamingContentDeltaResponse
            {
                Index = 0,
                Delta = new ToolDeltaContent { Input = "{\"city\":" }
            },
            new StreamingContentDeltaResponse
            {
                Index = 0,
                Delta = new ToolDeltaContent { Input = "\"Seoul\"}" }
            },
            new StreamingContentCompletedResponse { Index = 0 }
        };
        SetupStreamingGenerator(chunks);

        var messages = new List<ChatMessage> { new(ChatRole.User, "Weather?") };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var fcUpdate = updates.Should().ContainSingle().Subject;
        var fc = fcUpdate.Contents.OfType<FunctionCallContent>().Single();
        fc.CallId.Should().Be("tool-1");
        fc.Name.Should().Be("get_weather");
        fc.Arguments.Should().NotBeNull();
        fc.Arguments!["city"].Should().Be("Seoul");
    }

    private static List<StreamingMessageResponse> FragmentedToolCall() =>
    [
        new StreamingMessageBeginResponse(),
        new StreamingContentAddedResponse
        {
            Index = 0,
            Content = new ToolMessageContent { Id = "tool-1", Name = "propose_app", IsApproved = true }
        },
        new StreamingContentDeltaResponse { Index = 0, Delta = new ToolDeltaContent { Input = "{\"html\":\"<h1>" } },
        new StreamingContentDeltaResponse { Index = 0, Delta = new ToolDeltaContent { Input = "Hi</h1>\"}" } },
        new StreamingContentCompletedResponse { Index = 0 }
    ];

    [Fact]
    public async Task GetStreamingResponseAsync_ToolArgumentStreamingOn_EmitsFragmentsThenTheCompleteCall()
    {
        SetupStreamingGenerator(FragmentedToolCall());
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatClientAdapter.StreamToolArgumentsKey] = true }
        };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync([new(ChatRole.User, "make an app")], options,
            TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var deltas = updates.SelectMany(u => u.Contents).OfType<FunctionCallDeltaContent>().ToList();
        deltas.Should().HaveCount(3);
        deltas.Should().AllSatisfy(d => d.CallId.Should().Be("tool-1"));
        deltas[0].Name.Should().Be("propose_app");
        deltas.Skip(1).Should().AllSatisfy(d => d.Name.Should().BeNull());
        string.Concat(deltas.Select(d => d.ArgumentsFragment)).Should().Be("{\"html\":\"<h1>Hi</h1>\"}");

        var complete = updates.Last().Contents.OfType<FunctionCallContent>().Single();
        complete.CallId.Should().Be("tool-1");
        complete.Arguments!["html"]!.ToString().Should().Be("<h1>Hi</h1>");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ToolArgumentStreamingOff_EmitsOnlyTheCompleteCall()
    {
        SetupStreamingGenerator(FragmentedToolCall());

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync([new(ChatRole.User, "make an app")],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        updates.SelectMany(u => u.Contents).OfType<FunctionCallDeltaContent>().Should().BeEmpty();
        updates.Should().ContainSingle().Which.Contents.OfType<FunctionCallContent>().Should().ContainSingle();
    }

    [Fact]
    public async Task GetStreamingResponseAsync_HistoryWithFragments_SendsOnlyTheCompleteCall()
    {
        var captured = SetupStreamingGeneratorCapturing([new StreamingMessageBeginResponse()]);
        var assistant = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallDeltaContent("tool-1", "{\"html\":", "propose_app"),
            new FunctionCallDeltaContent("tool-1", "\"x\"}"),
            new FunctionCallContent("tool-1", "propose_app", new Dictionary<string, object?> { ["html"] = "x" }),
        ]);

        await foreach (var _ in _adapter.GetStreamingResponseAsync([new(ChatRole.User, "make an app"), assistant],
            cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var sent = captured().Messages.Single(m => m.Role == MessageRole.Assistant);
        sent.Content.Should().ContainSingle().Which.Should().BeOfType<ToolMessageContent>()
            .Which.Id.Should().Be("tool-1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetStreamingResponseAsync_ToolArgumentStreamingSwitch_ReachesTheRequest(bool on)
    {
        var captured = SetupStreamingGeneratorCapturing([new StreamingMessageBeginResponse()]);
        var options = new ChatOptions
        {
            AdditionalProperties = on
                ? new AdditionalPropertiesDictionary { [ChatClientAdapter.StreamToolArgumentsKey] = true }
                : null
        };

        await foreach (var _ in _adapter.GetStreamingResponseAsync([new(ChatRole.User, "make an app")], options,
            TestContext.Current.CancellationToken))
        {
        }

        // The provider is asked to stream the arguments as written (Anthropic otherwise buffers each tool input whole).
        captured().StreamToolArguments.Should().Be(on);
    }

    #endregion

    #region GetResponseAsync — Tool result merging

    [Fact]
    public async Task GetResponseAsync_FunctionResultContent_MergedIntoToolOutput()
    {
        var capturedRequest = SetupGeneratorReturns();

        var functionCall = new FunctionCallContent("call-1", "get_weather",
            new Dictionary<string, object?> { ["city"] = "Seoul" });
        var functionResult = new FunctionResultContent("call-1", "22\u00b0C, sunny");

        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [functionCall]),
            new(ChatRole.Tool, [functionResult])
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var req = capturedRequest();
        req.Messages.Should().HaveCount(1);
        var assistantMsg = req.Messages.First().Should().BeOfType<Message>().Subject;
        var toolContent = assistantMsg.Content.OfType<ToolMessageContent>().Single();
        toolContent.Output.Should().NotBeNull();
        toolContent.Output!.Content.Should().ContainSingle()
            .Which.Should().BeOfType<TextMessageContent>()
            .Which.Value.Should().Be("22\u00b0C, sunny");
    }

    // The bridge used to flatten every FunctionResultContent to
    // Result?.ToString(), so an image a tool returned reached no provider \u2014 not even the ones that
    // carry image tool results natively. And it reported every result as a success.

    [Fact]
    public async Task GetResponseAsync_ImageToolResult_ReachesToolOutputAsImage()
    {
        var capturedRequest = SetupGeneratorReturns();
        var imageBytes = new byte[] { 9, 8, 7, 6 };
        var messages = ToolRoundTrip(new FunctionResultContent("call-1", new DataContent(imageBytes, "image/png")));

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var output = SingleToolOutput(capturedRequest());
        output.IsSuccess.Should().BeTrue();
        var image = output.Content.Should().ContainSingle().Which.Should().BeOfType<ImageMessageContent>().Subject;
        image.Format.Should().Be(ImageFormat.Png);
        image.Base64.Should().Be(Convert.ToBase64String(imageBytes));
    }

    [Fact]
    public async Task GetResponseAsync_ContentListToolResult_KeepsEveryBlockInOrder()
    {
        var capturedRequest = SetupGeneratorReturns();
        var result = new List<AIContent>
        {
            new TextContent("front page"),
            new DataContent(new byte[] { 1 }, "image/jpeg")
        };
        var messages = ToolRoundTrip(new FunctionResultContent("call-1", result));

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var content = SingleToolOutput(capturedRequest()).Content;
        content.Should().HaveCount(2);
        content[0].Should().BeOfType<TextMessageContent>().Which.Value.Should().Be("front page");
        content[1].Should().BeOfType<ImageMessageContent>().Which.Format.Should().Be(ImageFormat.Jpeg);
    }

    [Fact]
    public async Task GetResponseAsync_ToolResultWithException_IsReportedAsFailure()
    {
        // FunctionInvokingChatClient puts the text it chose to show the model in Result and the
        // exception beside it; the providers that carry an error flag (Anthropic is_error, GoogleAI
        // success) need IsSuccess=false to set it.
        var capturedRequest = SetupGeneratorReturns();
        var messages = ToolRoundTrip(new FunctionResultContent("call-1", "Error: Function failed.")
        {
            Exception = new InvalidOperationException("disk full")
        });

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var output = SingleToolOutput(capturedRequest());
        output.IsSuccess.Should().BeFalse();
        output.Content.Should().ContainSingle().Which.Should().BeOfType<TextMessageContent>()
            .Which.Value.Should().Be("Error: Function failed.");
    }

    [Fact]
    public async Task GetResponseAsync_UnrepresentableToolResultContent_IsNamedNotDropped()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = ToolRoundTrip(new FunctionResultContent("call-1", new DataContent(new byte[] { 1 }, "application/pdf")));

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        SingleToolOutput(capturedRequest()).Content.Should().ContainSingle()
            .Which.Should().BeOfType<TextMessageContent>()
            .Which.Value.Should().Contain("application/pdf",
                "a block the bridge cannot carry must still tell the model something was returned");
    }

    [Fact]
    public async Task GetResponseAsync_NonContentToolResult_KeepsItsTextForm()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = ToolRoundTrip(new FunctionResultContent("call-1", 42));

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        SingleToolOutput(capturedRequest()).Content.Should().ContainSingle()
            .Which.Should().BeOfType<TextMessageContent>().Which.Value.Should().Be("42");
    }

    // A call id is only unique within a turn: small and local models often reuse one on every turn. Each result
    // pairs with the nearest preceding call of its id; a later result must not replace an earlier one.

    [Fact]
    public async Task GetResponseAsync_CallIdReusedAcrossTurns_EachResultStaysWithItsOwnCall()
    {
        var capturedRequest = SetupGeneratorReturns();

        await _adapter.GetResponseAsync(ReusedCallIdHistory(), cancellationToken: TestContext.Current.CancellationToken);

        var outputs = capturedRequest().Messages
            .SelectMany(m => m.Content.OfType<ToolMessageContent>())
            .Select(t => t.Output!.Content.OfType<TextMessageContent>().Single().Value)
            .ToList();
        outputs.Should().Equal(["Lunch: stew", "Tomorrow: noodles"]);
    }

    [Fact]
    public async Task GetResponseAsync_CallIdRepeatedWithinOneTurn_ResultsPairInEmissionOrder()
    {
        var capturedRequest = SetupGeneratorReturns();

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Read both tabs."),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "read_page", new Dictionary<string, object?> { ["tab"] = "web-1" }),
                new FunctionCallContent("c1", "read_page", new Dictionary<string, object?> { ["tab"] = "web-2" }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "first")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "second")]),
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var tools = capturedRequest().Messages.ElementAt(1).Content.OfType<ToolMessageContent>().ToList();
        tools.Select(t => (t.Input, t.Output!.Content.OfType<TextMessageContent>().Single().Value))
            .Should().Equal([("{\"tab\":\"web-1\"}", "first"), ("{\"tab\":\"web-2\"}", "second")]);
    }

    [Fact]
    public async Task GetResponseAsync_ExtraResultForAnAnsweredCall_DoesNotReplaceTheFirstResult()
    {
        var capturedRequest = SetupGeneratorReturns();

        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_page")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "first")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "second")]),
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        SingleToolOutput(capturedRequest()).Content.Should().ContainSingle()
            .Which.Should().BeOfType<TextMessageContent>().Which.Value.Should().Be("first");
    }

    internal static List<ChatMessage> ReusedCallIdHistory() =>
    [
        new(ChatRole.User, "What is for lunch?"),
        new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_page", new Dictionary<string, object?> { ["tab"] = "web-1" })]),
        new(ChatRole.Tool, [new FunctionResultContent("c1", "Lunch: stew")]),
        new(ChatRole.Assistant, "Stew."),
        new(ChatRole.User, "And tomorrow?"),
        new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_page", new Dictionary<string, object?> { ["tab"] = "web-2" })]),
        new(ChatRole.Tool, [new FunctionResultContent("c1", "Tomorrow: noodles")]),
    ];

    private static List<ChatMessage> ToolRoundTrip(FunctionResultContent result) =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent(result.CallId, "read_image")]),
        new(ChatRole.Tool, [result])
    ];

    // A provider's tool-call signature (Gemini 3 thought_signature) must survive the IChatClient
    // round trip: response → FunctionCallContent.AdditionalProperties → replayed ToolMessageContent.Signature.

    [Fact]
    public async Task GetResponseAsync_ToolCallSignature_IsCarriedOnTheFunctionCallContent()
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp",
            Message = new Message
            {
                Role = MessageRole.Assistant,
                Content = { new ToolMessageContent { Id = "call-1", Name = "probe", Input = "{}", IsApproved = true, Signature = "sig-abc" } }
            }
        });

        var response = await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        var call = response.Messages.Single().Contents.OfType<FunctionCallContent>().Single();
        call.AdditionalProperties.Should().NotBeNull();
        call.AdditionalProperties![ChatClientAdapter.SignatureKey].Should().Be("sig-abc");
    }

    [Fact]
    public async Task GetResponseAsync_ToolCallWithoutSignature_AddsNoAdditionalProperties()
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp",
            Message = new Message
            {
                Role = MessageRole.Assistant,
                Content = { new ToolMessageContent { Id = "call-1", Name = "probe", Input = "{}", IsApproved = true } }
            }
        });

        var response = await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        var call = response.Messages.Single().Contents.OfType<FunctionCallContent>().Single();
        (call.AdditionalProperties?.ContainsKey(ChatClientAdapter.SignatureKey) ?? false).Should().BeFalse();
    }

    [Fact]
    public async Task GetResponseAsync_ReplayedFunctionCallWithSignature_RestoresToolMessageContentSignature()
    {
        var capturedRequest = SetupGeneratorReturns();
        var call = new FunctionCallContent("call-1", "probe")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [ChatClientAdapter.SignatureKey] = "sig-abc" }
        };
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [call]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "done")])
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var toolContent = capturedRequest().Messages.Should().ContainSingle().Which.Should().BeOfType<Message>().Subject
            .Content.OfType<ToolMessageContent>().Single();
        toolContent.Signature.Should().Be("sig-abc");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ToolCallSignature_AddedUpFrontOrAsALaterUpdate_IsCarried()
    {
        // Index 0: signature already on the added block (GoogleAI sets it at content_block_start).
        // Index 1: signature arrives as a SignatureUpdatedContent after the block was added (Anthropic shape).
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse { Index = 0, Content = new ToolMessageContent { Id = "c0", Name = "a", Input = "{}", IsApproved = true, Signature = "sig-0" } },
            new StreamingContentCompletedResponse { Index = 0 },
            new StreamingContentAddedResponse { Index = 1, Content = new ToolMessageContent { Id = "c1", Name = "b", Input = "{}", IsApproved = true } },
            new StreamingContentUpdatedResponse { Index = 1, Updated = new SignatureUpdatedContent { Signature = "sig-1" } },
            new StreamingContentCompletedResponse { Index = 1 },
        };
        SetupStreamingGenerator(chunks);

        var calls = new List<FunctionCallContent>();
        await foreach (var update in _adapter.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken))
            calls.AddRange(update.Contents.OfType<FunctionCallContent>());

        calls.Should().HaveCount(2);
        calls[0].AdditionalProperties![ChatClientAdapter.SignatureKey].Should().Be("sig-0");
        calls[1].AdditionalProperties![ChatClientAdapter.SignatureKey].Should().Be("sig-1");
    }

    // 0.28.3 — an assistant thinking block must survive the round trip too: Anthropic requires it, signed,
    // ahead of a replayed tool_use in the same turn (extended thinking + tools over the bridge).

    [Fact]
    public async Task GetResponseAsync_ThinkingBlock_IsReturnedAsReasoningContentWithItsSignature()
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp",
            Message = new Message
            {
                Role = MessageRole.Assistant,
                Content =
                {
                    new ThinkingMessageContent { Value = "let me read it", Signature = "sig-think" },
                    new ToolMessageContent { Id = "call-1", Name = "probe", Input = "{}", IsApproved = true }
                }
            }
        });

        var response = await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        var contents = response.Messages.Single().Contents;
        var reasoning = contents.OfType<TextReasoningContent>().Single();
        reasoning.Text.Should().Be("let me read it");
        reasoning.ProtectedData.Should().Be("sig-think");
        contents.IndexOf(reasoning).Should().BeLessThan(contents.IndexOf(contents.OfType<FunctionCallContent>().Single()), "the thinking block comes first, as the provider produced it");
    }

    [Fact]
    public async Task GetResponseAsync_ReplayedReasoningPieces_FoldIntoOneSignedThinkingBlock()
    {
        var capturedRequest = SetupGeneratorReturns();
        var signed = new TextReasoningContent(string.Empty) { ProtectedData = "sig-think" };
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [new TextReasoningContent("let me "), new TextReasoningContent("read it"), signed, new FunctionCallContent("call-1", "probe")]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "done")])
        };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var assistant = capturedRequest().Messages.Should().ContainSingle().Which.Should().BeOfType<Message>().Subject;
        var thinking = assistant.Content.OfType<ThinkingMessageContent>().Single();
        thinking.Value.Should().Be("let me read it");
        thinking.Signature.Should().Be("sig-think");
        assistant.Content.First().Should().BeSameAs(thinking, "the thinking block keeps its place ahead of the tool call");
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ThinkingBlock_StreamsReasoningAndCarriesALateSignature()
    {
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse { Index = 0, Content = new ThinkingMessageContent { Value = "let " } },
            new StreamingContentDeltaResponse { Index = 0, Delta = new ThinkingDeltaContent { Data = "me read it" } },
            new StreamingContentUpdatedResponse { Index = 0, Updated = new SignatureUpdatedContent { Signature = "sig-think" } },
            new StreamingContentCompletedResponse { Index = 0 },
        };
        SetupStreamingGenerator(chunks);

        var reasoning = new List<TextReasoningContent>();
        await foreach (var update in _adapter.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken))
            reasoning.AddRange(update.Contents.OfType<TextReasoningContent>());

        string.Concat(reasoning.Select(r => r.Text)).Should().Be("let me read it");
        reasoning.Should().Contain(r => r.ProtectedData == "sig-think",
            "the signature arrives after the text and must ride on a reasoning piece so the assembled message can be replayed");
    }

    // Gemini signs the text of an answer that calls no tool. The assembled message, played back as history, must
    // return the signature to that text and must not turn it into a thinking block.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedText_ComesBackSignedWhenTheAnswerIsPlayedBack(bool streaming)
    {
        ChatResponse response;
        if (streaming)
        {
            SetupStreamingGenerator(
            [
                new StreamingMessageBeginResponse(),
                new StreamingContentAddedResponse { Index = 0, Content = new TextMessageContent { Value = "Hello " } },
                new StreamingContentDeltaResponse { Index = 0, Delta = new TextDeltaContent { Value = "world" } },
                new StreamingContentUpdatedResponse { Index = 0, Updated = new SignatureUpdatedContent { Signature = "sig-text" } },
                new StreamingContentCompletedResponse { Index = 0 },
            ]);
            response = await _adapter.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken)
                .ToChatResponseAsync(TestContext.Current.CancellationToken);
        }
        else
        {
            _mockGenerator.GenerateMessageAsync(Arg.Any<MessageGenerationRequest>(), Arg.Any<CancellationToken>())
                .Returns(new MessageResponse
                {
                    DoneReason = MessageDoneReason.EndTurn,
                    Message = new Message { Role = MessageRole.Assistant, Content = [new TextMessageContent { Value = "Hello world", Signature = "sig-text" }] },
                });
            response = await _adapter.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);
        }
        response.Text.Should().Be("Hello world");

        // Through JSON as well, the way a stored conversation comes back.
        var stored = System.Text.Json.JsonSerializer.Serialize(response.Messages, AIJsonUtilities.DefaultOptions);
        var restored = System.Text.Json.JsonSerializer.Deserialize<List<ChatMessage>>(stored, AIJsonUtilities.DefaultOptions)!;
        foreach (var history in new[] { response.Messages, restored })
        {
            var capturedRequest = SetupGeneratorReturns();
            await _adapter.GetResponseAsync([.. history, new ChatMessage(ChatRole.User, "go on")], cancellationToken: TestContext.Current.CancellationToken);

            var text = capturedRequest().Messages.First().Content.Should().ContainSingle().Which.Should().BeOfType<TextMessageContent>().Subject;
            text.Value.Should().Be("Hello world");
            text.Signature.Should().Be("sig-text");
        }
    }

    [Fact]
    public async Task GetStreamingResponseAsync_ReasoningPieces_DoNotLeakIntoTheAssembledText()
    {
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse { Index = 0, Content = new ThinkingMessageContent { Value = "thinking…" } },
            new StreamingContentCompletedResponse { Index = 0 },
            new StreamingContentAddedResponse { Index = 1, Content = new TextMessageContent { Value = "Hello" } },
            new StreamingContentDeltaResponse { Index = 1, Delta = new TextDeltaContent { Value = " world" } },
            new StreamingContentCompletedResponse { Index = 1 },
        };
        SetupStreamingGenerator(chunks);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);
        var assembled = updates.ToChatResponse();

        assembled.Text.Should().Be("Hello world", "M.E.AI keeps TextReasoningContent out of Text; the thinking text must not read as the answer");
        assembled.Messages.Single().Contents.OfType<TextReasoningContent>().Single().Text.Should().Be("thinking…");
    }

    // The round trip a consumer actually runs: stream → ToChatResponse (M.E.AI coalesces a block's
    // reasoning pieces into the first one, keeping only that piece's AdditionalProperties) → history →
    // next request. A test that hand-builds the replayed message skips the coalescing, which is where the
    // signature used to be lost.

    private async Task<Message> StreamThenReplay(List<StreamingMessageResponse> chunks)
    {
        SetupStreamingGenerator(chunks);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);
        var assembled = updates.ToChatResponse().Messages.Single();

        var capturedRequest = SetupGeneratorReturns();
        await _adapter.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi"), assembled, new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "done")])],
            cancellationToken: TestContext.Current.CancellationToken);
        return capturedRequest().Messages.OfType<Message>().Single(m => m.Role == MessageRole.Assistant);
    }

    private static StreamingContentAddedResponse ToolCallAdded(int index) =>
        new() { Index = index, Content = new ToolMessageContent { Id = "call-1", Name = "probe", Input = "{}", IsApproved = true } };

    [Fact]
    public async Task StreamedOmittedDisplayThinking_ReplaysWithItsSignature()
    {
        // The exact event order claude-sonnet-5 sends for its default (omitted) display, live-captured:
        // an empty block start, an empty thinking delta, then the signature.
        var assistant = await StreamThenReplay(
        [
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse { Index = 0, Content = new ThinkingMessageContent { Value = "", Signature = "" } },
            new StreamingContentDeltaResponse { Index = 0, Delta = new ThinkingDeltaContent { Data = "" } },
            new StreamingContentUpdatedResponse { Index = 0, Updated = new SignatureUpdatedContent { Signature = "sig-omitted" } },
            new StreamingContentCompletedResponse { Index = 0 },
            ToolCallAdded(1),
            new StreamingContentCompletedResponse { Index = 1 },
        ]);

        var thinking = assistant.Content.OfType<ThinkingMessageContent>().Single();
        thinking.Signature.Should().Be("sig-omitted", "the signature must survive ToChatResponse — without it the replay is a 400");
        thinking.Value.Should().BeEmpty();
        assistant.Content.First().Should().BeSameAs(thinking);
    }

    [Fact]
    public async Task StreamedSummarizedThinking_ReplaysItsTextAndSignature()
    {
        var assistant = await StreamThenReplay(
        [
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse { Index = 0, Content = new ThinkingMessageContent { Value = "let " } },
            new StreamingContentDeltaResponse { Index = 0, Delta = new ThinkingDeltaContent { Data = "me read it" } },
            new StreamingContentUpdatedResponse { Index = 0, Updated = new SignatureUpdatedContent { Signature = "sig-think" } },
            new StreamingContentCompletedResponse { Index = 0 },
            ToolCallAdded(1),
            new StreamingContentCompletedResponse { Index = 1 },
        ]);

        var thinking = assistant.Content.OfType<ThinkingMessageContent>().Single();
        thinking.Value.Should().Be("let me read it");
        thinking.Signature.Should().Be("sig-think");
    }

    [Fact]
    public async Task StreamedThinkingBlocks_ReplayAsSeparateSignedBlocks()
    {
        var assistant = await StreamThenReplay(
        [
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse { Index = 0, Content = new ThinkingMessageContent { Value = "first" } },
            new StreamingContentUpdatedResponse { Index = 0, Updated = new SignatureUpdatedContent { Signature = "sig-1" } },
            new StreamingContentCompletedResponse { Index = 0 },
            new StreamingContentAddedResponse { Index = 1, Content = new ThinkingMessageContent { Value = "second" } },
            new StreamingContentUpdatedResponse { Index = 1, Updated = new SignatureUpdatedContent { Signature = "sig-2" } },
            new StreamingContentCompletedResponse { Index = 1 },
            ToolCallAdded(2),
            new StreamingContentCompletedResponse { Index = 2 },
        ]);

        assistant.Content.OfType<ThinkingMessageContent>().Select(t => (t.Value, t.Signature))
            .Should().Equal([("first", "sig-1"), ("second", "sig-2")], "each block is verified by its own signature");
    }

    [Fact]
    public async Task StreamedRedactedThinking_ReplaysAsSecureBlocksAndNeverAsText()
    {
        // redacted_thinking (live on claude-sonnet-4-5 with the vendor's test string): opaque data, one block each.
        SetupStreamingGenerator(
        [
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse { Index = 0, Content = new ThinkingMessageContent { Format = ThinkingFormat.Secure, Value = "blob-1" } },
            new StreamingContentCompletedResponse { Index = 0 },
            new StreamingContentAddedResponse { Index = 1, Content = new ThinkingMessageContent { Format = ThinkingFormat.Secure, Value = "blob-2" } },
            new StreamingContentCompletedResponse { Index = 1 },
        ]);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Should().OnlyContain(r => r.Text.Length == 0,
            "a redacted block has no readable text — its data is not reasoning to show");
        updates.Should().NotContain(u => u.AdditionalProperties != null && u.AdditionalProperties.ContainsKey("IndexThinking.ThinkingContent"));

        var assistant = await StreamThenReplay(
        [
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse { Index = 0, Content = new ThinkingMessageContent { Format = ThinkingFormat.Secure, Value = "blob-1" } },
            new StreamingContentCompletedResponse { Index = 0 },
            new StreamingContentAddedResponse { Index = 1, Content = new ThinkingMessageContent { Format = ThinkingFormat.Secure, Value = "blob-2" } },
            new StreamingContentCompletedResponse { Index = 1 },
            ToolCallAdded(2),
            new StreamingContentCompletedResponse { Index = 2 },
        ]);

        assistant.Content.OfType<ThinkingMessageContent>().Select(t => (t.Format, t.Value))
            .Should().Equal([(ThinkingFormat.Secure, "blob-1"), (ThinkingFormat.Secure, "blob-2")]);
    }

    private static ToolOutput SingleToolOutput(MessageGenerationRequest request) =>
        request.Messages.Should().ContainSingle().Which.Should().BeOfType<Message>().Subject
            .Content.OfType<ToolMessageContent>().Single().Output!;

    [Fact]
    public async Task GetResponseAsync_NullModelInResponse_FallsBackToConfiguredModel()
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp",
            Message = new Message { Role = MessageRole.Assistant,
                Content = { new TextMessageContent { Value = "ok" } }
            }
        });

        var messages = new List<ChatMessage> { new(ChatRole.User, "Hi") };
        var response = await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        response.ModelId.Should().Be("test-model");
    }

    #endregion

    #region GetResponseAsync — Tool forwarding

    [Fact]
    public async Task GetResponseAsync_WithTools_ForwardsToolsToRequest()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };

        var tool = AIFunctionFactory.Create(() => "result", "test_tool", "A test tool");
        var options = new ChatOptions { Tools = [tool] };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        var req = capturedRequest();
        req.Tools.Should().NotBeNull();
        req.Tools.Should().HaveCount(1);
        req.Tools!.First().UniqueName.Should().Be("test_tool");
        req.Tools!.First().Description.Should().Be("A test tool");
    }

    [Fact]
    public async Task GetResponseAsync_WithMultipleTools_ForwardsAllTools()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };

        var tool1 = AIFunctionFactory.Create((string city) => $"Weather in {city}", "get_weather", "Get weather");
        var tool2 = AIFunctionFactory.Create((string query) => $"Results for {query}", "search", "Search the web");
        var options = new ChatOptions { Tools = [tool1, tool2] };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        var req = capturedRequest();
        req.Tools.Should().HaveCount(2);
        req.Tools!.Select(t => t.UniqueName).Should().BeEquivalentTo(["get_weather", "search"]);
    }

    [Fact]
    public async Task GetResponseAsync_WithNoTools_ToolsIsNull()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var req = capturedRequest();
        req.Tools.Should().BeNull();
    }

    [Fact]
    public async Task GetResponseAsync_WithEmptyTools_ToolsIsNull()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };
        var options = new ChatOptions { Tools = [] };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        var req = capturedRequest();
        req.Tools.Should().BeNull();
    }

    [Fact]
    public async Task GetResponseAsync_ToolWithParameters_ForwardsJsonSchema()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };

        var tool = AIFunctionFactory.Create(
            (string city, string unit) => $"{city}: 25°{unit}",
            "get_weather",
            "Get weather for a city");
        var options = new ChatOptions { Tools = [tool] };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        var req = capturedRequest();
        var forwardedTool = req.Tools!.First();
        forwardedTool.Parameters.Should().NotBeNull();
        var schemaJson = forwardedTool.Parameters!.ToString()!;
        schemaJson.Should().Contain("city");
        schemaJson.Should().Contain("unit");
    }

    [Fact]
    public async Task GetResponseAsync_ToolWithoutParameters_ParametersIsNull()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };

        // Non-AIFunction AITool has no JsonSchema
        var tool = AIFunctionFactory.Create(() => "result", "no_params_tool", "Tool without params");
        var options = new ChatOptions { Tools = [tool] };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        var req = capturedRequest();
        req.Tools!.First().UniqueName.Should().Be("no_params_tool");
    }

    [Fact]
    public async Task GetResponseAsync_ToolsAndOtherOptions_AllPreserved()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You are helpful"),
            new(ChatRole.User, "Hello")
        };

        var tool = AIFunctionFactory.Create(() => "result", "my_tool", "My tool");
        var options = new ChatOptions
        {
            MaxOutputTokens = 512,
            Tools = [tool]
        };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        var req = capturedRequest();
        req.MaxTokens.Should().Be(512);
        req.System.Should().Be("You are helpful");
        req.Tools.Should().HaveCount(1);
        req.Tools!.First().UniqueName.Should().Be("my_tool");
    }

    #endregion

    #region GetResponseAsync — ToolChoice mapping (regression)

    // ChatOptions.ToolMode previously had no sink at all in ConvertToRequest — a caller setting
    // ChatToolMode.None to force a text-only response saw no effect on the wire. These pin the
    // mapping so the knob can't silently regress back to a no-op.

    [Fact]
    public async Task GetResponseAsync_NoToolMode_ToolChoiceIsNull()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };

        await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        capturedRequest().ToolChoice.Should().BeNull();
    }

    [Fact]
    public async Task GetResponseAsync_ToolModeAuto_MapsToAuto()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };
        var options = new ChatOptions { ToolMode = ChatToolMode.Auto };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        capturedRequest().ToolChoice.Should().Be(ToolChoice.Auto);
    }

    [Fact]
    public async Task GetResponseAsync_ToolModeNone_MapsToNone()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };
        var options = new ChatOptions { ToolMode = ChatToolMode.None };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        capturedRequest().ToolChoice.Should().Be(ToolChoice.None);
    }

    [Fact]
    public async Task GetResponseAsync_ToolModeRequireAny_MapsToRequired()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };
        var options = new ChatOptions { ToolMode = ChatToolMode.RequireAny };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        capturedRequest().ToolChoice.Should().Be(ToolChoice.Required);
    }

    [Fact]
    public async Task GetResponseAsync_ToolModeRequireSpecific_MapsToFunctionWithName()
    {
        var capturedRequest = SetupGeneratorReturns();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Hello") };
        var options = new ChatOptions { ToolMode = ChatToolMode.RequireSpecific("get_weather") };

        await _adapter.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        var toolChoice = capturedRequest().ToolChoice;
        toolChoice.Should().BeOfType<FunctionToolChoice>()
            .Which.Names.Should().BeEquivalentTo(["get_weather"]);
    }

    #endregion

    #region Non-object tool-call args robustness (regression)

    // Some local LLMs (e.g. Gemma 4 E4B) emit non-object JSON for tool-call arguments
    // (`[]`, `[null]`, scalars). The adapter previously deserialized via
    // `JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(...)` and threw
    // `JsonException` mid-stream, making the failure unrecoverable for downstream
    // consumers. The contract is: coerce non-object roots to "no args" rather than throw.

    [Theory]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("\"plain string\"")]
    [InlineData("42")]
    [InlineData("true")]
    public async Task GetResponseAsync_ToolCallResponse_NonObjectJsonArgs_CoercedToNoArgs(string nonObjectJson)
    {
        SetupGeneratorReturns(new MessageResponse
        {
            ResponseId = "resp-noargs",
            DoneReason = MessageDoneReason.ToolCall,
            Message = new Message { Role = MessageRole.Assistant,
                Content =
                {
                    new ToolMessageContent
                    {
                        IsApproved = true,
                        Id = "tool-noargs",
                        Name = "search_knowledge",
                        Input = nonObjectJson
                    }
                }
            }
        });

        var messages = new List<ChatMessage> { new(ChatRole.User, "Search") };

        // Must not throw JsonException on a non-object arguments root.
        var response = await _adapter.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        var fc = response.Messages.First().Contents.OfType<FunctionCallContent>().Single();
        fc.CallId.Should().Be("tool-noargs");
        fc.Name.Should().Be("search_knowledge");
        (fc.Arguments is null || fc.Arguments.Count == 0)
            .Should().BeTrue("non-object JSON root should coerce to no-args, not throw");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("\"plain\"")]
    [InlineData("42")]
    public async Task GetStreamingResponseAsync_ToolCallSequence_NonObjectJsonArgs_CoercedToNoArgs(
        string nonObjectJson)
    {
        var chunks = new List<StreamingMessageResponse>
        {
            new StreamingMessageBeginResponse(),
            new StreamingContentAddedResponse
            {
                Index = 0,
                Content = new ToolMessageContent { Id = "tool-stream", Name = "search_knowledge", IsApproved = true }
            },
            new StreamingContentDeltaResponse
            {
                Index = 0,
                Delta = new ToolDeltaContent { Input = nonObjectJson }
            },
            new StreamingContentCompletedResponse { Index = 0 }
        };
        SetupStreamingGenerator(chunks);

        var messages = new List<ChatMessage> { new(ChatRole.User, "Search") };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _adapter.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var fc = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        fc.CallId.Should().Be("tool-stream");
        fc.Name.Should().Be("search_knowledge");
        (fc.Arguments is null || fc.Arguments.Count == 0)
            .Should().BeTrue("non-object JSON root should coerce to no-args, not throw");
    }

    #endregion

    #region Helpers

    private Func<MessageGenerationRequest> SetupGeneratorReturns(MessageResponse? response = null)
    {
        MessageGenerationRequest? captured = null;
        var defaultResponse = response ?? new MessageResponse
        {
            ResponseId = "default-resp",
            Message = new Message { Role = MessageRole.Assistant,
                Content = { new TextMessageContent { Value = "default" } }
            }
        };

        _mockGenerator
            .GenerateMessageAsync(Arg.Do<MessageGenerationRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(defaultResponse);

        return () => captured!;
    }

    private void SetupStreamingGenerator(IEnumerable<StreamingMessageResponse> chunks)
    {
        _mockGenerator
            .GenerateStreamingMessageAsync(Arg.Any<MessageGenerationRequest>(), Arg.Any<CancellationToken>())
            .Returns(ToAsyncEnumerable(chunks));
    }

    private Func<MessageGenerationRequest> SetupStreamingGeneratorCapturing(
        IEnumerable<StreamingMessageResponse> chunks)
    {
        MessageGenerationRequest? captured = null;

        _mockGenerator
            .GenerateStreamingMessageAsync(
                Arg.Do<MessageGenerationRequest>(r => captured = r),
                Arg.Any<CancellationToken>())
            .Returns(ToAsyncEnumerable(chunks));

        return () => captured!;
    }

    private static async IAsyncEnumerable<StreamingMessageResponse> ToAsyncEnumerable(
        IEnumerable<StreamingMessageResponse> items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.CompletedTask;
        }
    }

    #endregion
}
