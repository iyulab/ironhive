using System.Text.Json.Nodes;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Providers.Anthropic;
using IronHive.Tests.Conventions.Providers;

namespace IronHive.Tests.Providers;

/// <summary>
/// Anthropic deprecated <c>temperature</c> / <c>top_p</c> / <c>top_k</c>: models released after Claude Opus 4.6 answer any value
/// with a 400 («`temperature` is deprecated for this model.»), while the older ones still apply them. The generator forwards the
/// caller's values to a model that accepts them (temperature or top_p, not both; none next to thinking) and leaves them out for every other model - and then says so in the response,
/// instead of failing the call or dropping the value without a word.
/// </summary>
public class AnthropicSamplingParametersTests
{
    private static readonly string[] SamplingNames = ["temperature", "top_p", "top_k"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AnthropicMessageGenerator Generator(AnthropicConfig? config = null)
        => new(config ?? new AnthropicConfig { ApiKey = "test-key" });

    // An endpoint that still takes sampling values for these models (the built-in table sends none - see its comment): the
    // consumer says so per model, and the rules below (one of temperature / top_p, none next to thinking) then apply.
    private static Dictionary<string, AnthropicModelCapabilities> Taking(params string[] models)
        => models.ToDictionary(model => model, model => AnthropicModelCapabilities.Resolve(model) with { SupportsSamplingParameters = true });

    private static AnthropicMessageGenerator TakingGenerator()
        => Generator(new AnthropicConfig { ApiKey = "test-key", ModelCapabilities = Taking("claude-sonnet-4-6", "claude-haiku-4-5", "claude-opus-4-5") });

    private static MessageGenerationRequest Request(
        string model, float? temperature = null, float? topP = null, int? topK = null,
        MessageThinkingEffort? effort = null, int maxTokens = 64) => new()
    {
        Model = model,
        MaxTokens = maxTokens,
        ThinkingEffort = effort,
        Temperature = temperature,
        TopP = topP,
        TopK = topK,
        Messages = [IronHive.Abstractions.Messages.Message.User("Hi")],
    };

    // ---- the table ----

    [Fact]
    public void No_built_in_row_sends_sampling_values()
    {
        // The API version this provider speaks has no sampling fields: «temperature: Extra inputs are not permitted» on
        // every model, also the Claude 4.x ones that take the values under the 2023-06-01 version.
        AnthropicModelCapabilities.BuiltIn.Where(row => row.Value.SupportsSamplingParameters).Select(row => row.Key).Should().BeEmpty();
        AnthropicModelCapabilities.Default.SupportsSamplingParameters.Should().BeFalse();
    }

    [Theory]
    [InlineData("claude-sonnet-4-6")]
    [InlineData("claude-opus-4-6")]
    [InlineData("claude-opus-4-5-20251101")]
    [InlineData("claude-haiku-4-5-20251001")]
    [InlineData("claude-sonnet-4-5-20250929")]
    [InlineData("claude-opus-4-1")]
    [InlineData("claude-fable-5")]
    [InlineData("claude-fable-5-1")]
    [InlineData("claude-fable-5-2")]
    [InlineData("claude-mythos-5-2")]
    [InlineData("claude-opus-5")]
    [InlineData("claude-opus-5-5")]
    [InlineData("claude-sonnet-5")]
    [InlineData("claude-sonnet-5-5")]
    [InlineData("claude-sonnet-5-5-20261101")]
    [InlineData("claude-opus-5-6")]
    [InlineData("claude-sonnet-5-6")]
    [InlineData("claude-haiku-5-5")]
    [InlineData("claude-opus-4-8")]
    [InlineData("claude-opus-4-7")]
    [InlineData("claude-some-later-model")]
    public void No_model_is_sent_sampling_values_unless_a_consumer_row_says_so(string model)
        => AnthropicModelCapabilities.Resolve(model).SupportsSamplingParameters.Should().BeFalse();

    [Fact]
    public void The_fact_does_not_move_the_other_facts_of_a_row()
    {
        // The 4.6 rows derive from the row Sonnet 5 and Opus 4.7 / 4.8 use: each side keeps its own value.
        var opus46 = AnthropicModelCapabilities.Resolve("claude-opus-4-6");
        var opus47 = AnthropicModelCapabilities.Resolve("claude-opus-4-7");

        opus46.ThinkingOffStyle.Should().Be(AnthropicThinkingOffStyle.Disabled);
        opus46.SupportsXHighEffort.Should().BeFalse();
        opus47.ThinkingOffStyle.Should().Be(AnthropicThinkingOffStyle.Disabled);
        opus47.SupportsXHighEffort.Should().BeTrue();
        AnthropicModelCapabilities.Resolve("claude-sonnet-4-5").ThinkingStyle.Should().Be(AnthropicThinkingStyle.Budget);
    }

    // ---- the request ----

    [Theory]
    [InlineData("claude-sonnet-4-6")]
    [InlineData("claude-haiku-4-5-20251001")]
    public void On_a_model_that_accepts_them_the_callers_values_are_sent_and_nothing_is_reported(string model)
    {
        var warnings = new List<MessageWarning>();

        var req = TakingGenerator().ToMessageCreateParams(Request(model, temperature: 0f, topK: 40), warnings);

        req.RawBodyData["temperature"].GetSingle().Should().Be(0f);
        req.RawBodyData["top_k"].GetInt32().Should().Be(40);
        req.RawBodyData.ContainsKey("top_p").Should().BeFalse();
        warnings.Should().BeEmpty();
        // The rest of the request is what it was.
        req.MaxTokens.Should().Be(64);
        req.Messages.Should().ContainSingle();
        req.RawBodyData["model"].GetString().Should().Be(model);
    }

    [Theory]
    [InlineData("claude-sonnet-4-6")]
    [InlineData("claude-opus-4-5")]
    public void A_top_p_alone_or_next_to_a_top_k_is_sent(string model)
    {
        var warnings = new List<MessageWarning>();

        var req = TakingGenerator().ToMessageCreateParams(Request(model, topP: 0.9f, topK: 40), warnings);

        req.RawBodyData["top_p"].GetSingle().Should().Be(0.9f);
        req.RawBodyData["top_k"].GetInt32().Should().Be(40);
        warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("claude-sonnet-4-6")]
    [InlineData("claude-haiku-4-5")]
    public void When_both_temperature_and_top_p_are_set_temperature_goes_and_top_p_stays_out_with_a_warning(string model)
    {
        // «`temperature` and `top_p` cannot both be specified for this model. Please use only one.»
        var warnings = new List<MessageWarning>();

        var req = TakingGenerator().ToMessageCreateParams(Request(model, temperature: 0f, topP: 0.9f, topK: 40), warnings);

        req.RawBodyData["temperature"].GetSingle().Should().Be(0f);
        req.RawBodyData["top_k"].GetInt32().Should().Be(40);
        req.RawBodyData.ContainsKey("top_p").Should().BeFalse();
        var warning = warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain("does not accept top_p together with temperature").And.Contain("only one of the two");
    }

    [Fact]
    public void Only_the_values_the_caller_set_are_sent()
    {
        var req = TakingGenerator().ToMessageCreateParams(Request("claude-sonnet-4-6", temperature: 0.7f));

        req.RawBodyData["temperature"].GetSingle().Should().Be(0.7f);
        req.RawBodyData.ContainsKey("top_p").Should().BeFalse();
        req.RawBodyData.ContainsKey("top_k").Should().BeFalse();
    }

    [Theory]
    [InlineData("claude-sonnet-5-5")]
    [InlineData("claude-opus-4-8")]
    [InlineData("claude-some-later-model")]
    public void On_a_model_that_refuses_them_they_are_left_out_and_one_warning_names_them(string model)
    {
        var warnings = new List<MessageWarning>();

        var req = Generator().ToMessageCreateParams(Request(model, temperature: 0f, topP: 0.9f, topK: 40), warnings);

        req.RawBodyData.Keys.Should().NotContain(SamplingNames);
        var warning = warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain(model).And.Contain("temperature, top_p, top_k");
    }

    [Fact]
    public void The_warning_names_only_what_the_caller_set()
    {
        var warnings = new List<MessageWarning>();

        Generator().ToMessageCreateParams(Request("claude-sonnet-5-5", temperature: 0f), warnings);

        var message = warnings.Should().ContainSingle().Which.Message;
        message.Should().Contain("temperature").And.NotContain("top_p").And.NotContain("top_k");
    }

    [Theory]
    [InlineData("claude-sonnet-4-6")]
    [InlineData("claude-sonnet-5-5")]
    public void A_request_that_sets_no_sampling_value_reports_nothing(string model)
    {
        var warnings = new List<MessageWarning>();

        var req = Generator().ToMessageCreateParams(Request(model), warnings);

        warnings.Should().BeEmpty("nothing was set, so nothing was lost");
        req.RawBodyData.ContainsKey("temperature").Should().BeFalse();
    }

    [Fact]
    public void A_consumer_row_turns_the_fact_on()
    {
        var config = new AnthropicConfig
        {
            ApiKey = "test-key",
            ModelCapabilities = new Dictionary<string, AnthropicModelCapabilities>
            {
                ["claude-sonnet-5-5"] = AnthropicModelCapabilities.Resolve("claude-sonnet-5-5") with { SupportsSamplingParameters = true },
            },
        };
        var warnings = new List<MessageWarning>();

        var req = Generator(config).ToMessageCreateParams(Request("claude-sonnet-5-5", temperature: 0.2f), warnings);

        req.RawBodyData["temperature"].GetSingle().Should().Be(0.2f);
        warnings.Should().BeEmpty();
    }

    [Fact]
    public void A_consumer_row_that_does_not_set_the_fact_sends_none()
    {
        var config = new AnthropicConfig
        {
            ApiKey = "test-key",
            ModelCapabilities = new Dictionary<string, AnthropicModelCapabilities>
            {
                ["claude-sonnet-4-6"] = new() { SupportsXHighEffort = false },
            },
        };
        var warnings = new List<MessageWarning>();

        var req = Generator(config).ToMessageCreateParams(Request("claude-sonnet-4-6", temperature: 0.2f), warnings);

        req.RawBodyData.ContainsKey("temperature").Should().BeFalse();
        warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Theory]
    [InlineData("claude-sonnet-4-6")]
    [InlineData("claude-haiku-4-5-20251001")]
    public void Out_of_the_box_a_claude_4_model_is_sent_no_sampling_value_and_the_response_says_so(string model)
    {
        var warnings = new List<MessageWarning>();

        var req = Generator().ToMessageCreateParams(Request(model, temperature: 0f, topK: 40), warnings);

        req.RawBodyData.Keys.Should().NotContain(SamplingNames);
        warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied)
            .Which.Message.Should().NotContain("thinking");
    }

    // ---- a request that thinks ----

    [Theory]
    [InlineData("claude-haiku-4-5")]
    [InlineData("claude-sonnet-4-6")]
    public void A_request_that_thinks_carries_no_sampling_value_and_the_warning_says_why(string model)
    {
        var warnings = new List<MessageWarning>();

        var req = TakingGenerator().ToMessageCreateParams(
            Request(model, temperature: 0f, topK: 40, effort: MessageThinkingEffort.High, maxTokens: 64_000), warnings);

        req.Thinking.Should().NotBeNull("the fixture must be a request that thinks");
        req.RawBodyData.Keys.Should().NotContain(SamplingNames);
        var warning = warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain("temperature, top_k").And.Contain("while thinking is on");
    }

    [Fact]
    public void A_request_whose_thinking_is_turned_off_carries_them()
    {
        var warnings = new List<MessageWarning>();

        var req = TakingGenerator().ToMessageCreateParams(
            Request("claude-sonnet-4-6", temperature: 0.2f, effort: MessageThinkingEffort.None), warnings);

        req.RawBodyData["temperature"].GetSingle().Should().Be(0.2f);
        warnings.Should().BeEmpty();
    }

    [Fact]
    public void A_request_whose_thinking_budget_did_not_fit_carries_them()
    {
        var warnings = new List<MessageWarning>();

        // 64 output tokens leave no room for the smallest thinking budget: thinking stays off, so the value is sent.
        var req = TakingGenerator().ToMessageCreateParams(
            Request("claude-haiku-4-5", temperature: 0.2f, effort: MessageThinkingEffort.High), warnings);

        req.Thinking.Should().BeNull("the fixture must be a request whose thinking was not applied");
        req.RawBodyData["temperature"].GetSingle().Should().Be(0.2f);
        warnings.Should().NotContain(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public void On_a_model_that_refuses_them_the_warning_does_not_blame_thinking()
    {
        var warnings = new List<MessageWarning>();

        Generator().ToMessageCreateParams(
            Request("claude-sonnet-5-5", temperature: 0f, effort: MessageThinkingEffort.High, maxTokens: 64_000), warnings);

        warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied)
            .Which.Message.Should().NotContain("thinking");
    }

    // ---- the wire and the response, buffered and streaming ----

    [Fact]
    public async Task The_values_reach_the_wire_on_both_paths_for_a_model_that_accepts_them()
    {
        const string model = "claude-sonnet-4-6";
        var handler = new StubHttpHandler(MessageJson(model), MessageSse(model));
        using var generator = Generator(new AnthropicConfig
        {
            ApiKey = "test-key",
            ModelCapabilities = Taking(model),
            HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
        });
        var request = Request(model, temperature: 0f, topK: 40);

        var buffered = await generator.GenerateMessageAsync(request, Ct);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(request, Ct))
            frames.Add(frame);

        handler.Requests.Select(r => r.Streaming).Should().Equal([false, true], "the buffered call must be served JSON and the streaming call SSE");
        foreach (var (_, sent) in handler.Requests)
        {
            var body = JsonNode.Parse(sent)!.AsObject();
            body["temperature"]!.GetValue<float>().Should().Be(0f);
            body["top_k"]!.GetValue<int>().Should().Be(40);
            body.ContainsKey("top_p").Should().BeFalse();
        }

        buffered.Warnings.Should().BeNull();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings.Should().BeNull();
    }

    [Fact]
    public async Task Adding_the_values_neither_drops_nor_repeats_anything_else_in_the_body()
    {
        const string model = "claude-sonnet-4-6";
        var handler = new StubHttpHandler(MessageJson(model), MessageSse(model));
        using var generator = Generator(new AnthropicConfig
        {
            ApiKey = "test-key",
            ModelCapabilities = Taking(model),
            HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
        });
        MessageGenerationRequest Full(float? temperature, int? topK) => new()
        {
            Model = model,
            MaxTokens = 64,
            System = "Be terse.",
            StopSequences = ["END"],
            Temperature = temperature,
            TopK = topK,
            Messages = [IronHive.Abstractions.Messages.Message.User("Hi")],
        };

        // Without and with the values, buffered then streaming.
        foreach (var request in new[] { Full(null, null), Full(0.3f, 40) })
        {
            await generator.GenerateMessageAsync(request, Ct);
            await foreach (var _ in generator.GenerateStreamingMessageAsync(request, Ct)) { }
        }

        handler.Requests.Should().HaveCount(4);
        for (var path = 0; path < 2; path++)
        {
            var raw = handler.Requests[path + 2].Body;
            var plain = JsonNode.Parse(handler.Requests[path].Body)!.AsObject();
            var with = JsonNode.Parse(raw)!.AsObject();

            with["temperature"]!.GetValue<float>().Should().Be(0.3f);
            with["top_k"]!.GetValue<int>().Should().Be(40);
            raw.Split("\"temperature\"").Should().HaveCount(2, "the key is written once");
            raw.Split("\"max_tokens\"").Should().HaveCount(2, "no other key is written twice");

            with.Remove("temperature");
            with.Remove("top_k");
            JsonNode.DeepEquals(with, plain).Should().BeTrue("everything else in the body is what it is without the values");
            plain.Select(p => p.Key).Should().Contain(["model", "max_tokens", "messages", "system", "stop_sequences"]);
        }
    }

    [Fact]
    public async Task A_top_p_left_out_next_to_temperature_is_reported_on_both_paths()
    {
        const string model = "claude-sonnet-4-6";
        var handler = new StubHttpHandler(MessageJson(model), MessageSse(model));
        using var generator = Generator(new AnthropicConfig
        {
            ApiKey = "test-key",
            ModelCapabilities = Taking(model),
            HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
        });
        var request = Request(model, temperature: 0f, topP: 0.9f);

        var buffered = await generator.GenerateMessageAsync(request, Ct);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(request, Ct))
            frames.Add(frame);

        foreach (var (_, sent) in handler.Requests)
        {
            var body = JsonNode.Parse(sent)!.AsObject();
            body["temperature"]!.GetValue<float>().Should().Be(0f);
            body.ContainsKey("top_p").Should().BeFalse();
        }

        buffered.Warnings.Should().ContainSingle().Which.Message.Should().Contain("top_p together with temperature");
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle().Which.Message.Should().Contain("top_p together with temperature");
    }

    [Fact]
    public async Task A_model_that_refuses_them_is_sent_none_and_both_paths_report_it()
    {
        const string model = "claude-sonnet-5-5";
        var handler = new StubHttpHandler(MessageJson(model), MessageSse(model));
        using var generator = Generator(new AnthropicConfig
        {
            ApiKey = "test-key",
            HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
        });
        var request = Request(model, temperature: 0f);

        var buffered = await generator.GenerateMessageAsync(request, Ct);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(request, Ct))
            frames.Add(frame);

        handler.Requests.Should().HaveCount(2);
        foreach (var (_, sent) in handler.Requests)
            JsonNode.Parse(sent)!.AsObject().ContainsKey("temperature").Should().BeFalse();

        buffered.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public void Counting_tokens_carries_no_sampling_value()
    {
        var count = Generator().ToMessageCountTokensParams(Request("claude-sonnet-4-6", temperature: 0f, topP: 0.9f, topK: 40));

        count.RawBodyData.Keys.Should().NotContain(SamplingNames);
    }

    // ---- recorded vendor bodies ----

    private static string MessageJson(string model, string content = """[{"type":"text","text":"Hello"}]""", string stopReason = "\"end_turn\"")
        => $$$"""
        {"id":"msg_1","type":"message","role":"assistant","model":"{{{model}}}","content":{{{content}}},"stop_reason":{{{stopReason}}},"stop_sequence":null,"usage":{"input_tokens":11,"output_tokens":3,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}
        """;

    private static string MessageSse(string model) => StubHttpHandler.Sse(
        ("message_start", $$$"""{"type":"message_start","message":{{{MessageJson(model, "[]", "null")}}}}"""),
        ("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
        ("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello"}}"""),
        ("content_block_stop", """{"type":"content_block_stop","index":0}"""),
        ("message_delta", """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":3}}"""),
        ("message_stop", """{"type":"message_stop"}"""));
}
