using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;
using IronHive.Core.Tools;
using IronHive.Providers.Anthropic;

namespace IronHive.Tests.Providers;

/// <summary>
/// The whole of a conversation's thinking goes back in every request: a block taken out of an earlier message rewrites the history
/// (the prompt cache misses from there on) and takes the model's reasoning away. Claude 5.1 and later sign a block together with
/// what came before it and some answer 400 once that changed - which a tool loop does by itself - so the generator then asks the
/// API to drop such blocks, and says so. A block another provider signed is refused whatever is asked. The stub answers as the API
/// was measured to.
/// </summary>
public sealed class AnthropicThinkingBindingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_signed_block_goes_back_where_it_was_in_every_message()
    {
        using var api = new Api();
        using var generator = api.Generator();
        var request = Conversation(
            Message.User("one"),
            Assistant(Thought("s1"), Call("t1"), Thought("s2"), Thought("s3"), Text("so"), Call("t2"), Text("first answer")),
            Message.User("two"),
            Assistant(Text("let me see"), Redacted("r1"), Call("t3")),
            Assistant(Thought("s4"), Call("t4")));

        var response = await generator.GenerateMessageAsync(request, Ct);

        response.Warnings.Should().BeNull();
        api.AssistantBlocks(0).Should().Equal(
            "s1", "tool_use", "s2", "s3", "text", "tool_use", "text",
            "text", "r1", "tool_use",
            "s4", "tool_use");
    }

    [Fact]
    public async Task A_further_round_only_adds_to_the_history()
    {
        using var api = new Api();
        using var generator = api.Generator();
        Message[] first = [Message.User("go"), Assistant(Thought("s1"), Call("t1"))];

        await generator.GenerateMessageAsync(Conversation(first), Ct);
        await generator.GenerateMessageAsync(Conversation([.. first, Assistant(Thought("s2"), Call("t2"))]), Ct);

        var before = api.Bodies[0]["messages"]!.AsArray().Select(m => m!.ToJsonString()).ToList();
        api.Bodies[1]["messages"]!.AsArray().Select(m => m!.ToJsonString()).Take(before.Count).Should().Equal(before);
    }

    [Theory]
    [InlineData("claude-sonnet-5-5")]
    [InlineData("claude-haiku-4-5")]
    public async Task A_request_that_asks_for_no_thinking_keeps_the_history_too(string model)
    {
        using var api = new Api();
        using var generator = api.Generator();
        var request = ToolRound(model: model);
        request.ThinkingEffort = MessageThinkingEffort.None;

        await generator.GenerateMessageAsync(request, Ct);

        api.AssistantBlocks(0).Should().Equal("sig", "tool_use");
    }

    [Fact]
    public async Task A_round_whose_thinking_is_refused_asks_the_api_to_drop_it_and_says_so()
    {
        using var api = new Api { BoundTo = _ => false };
        using var generator = api.Generator();

        var response = await generator.GenerateMessageAsync(ToolRound(), Ct);

        response.Message!.Content.OfType<TextMessageContent>().Single().Value.Should().Be("done");
        response.Warnings.Should().ContainSingle().Which.Code.Should().Be(MessageWarningCodes.ThinkingHistoryDropped);
        api.AsksToDrop.Should().Equal(false, true);
        // The history itself is the same: what was cached stays cached, and blocks that still fit are kept.
        api.Bodies[1]["messages"]!.ToJsonString().Should().Be(api.Bodies[0]["messages"]!.ToJsonString());
    }

    [Theory]
    [InlineData(MessageThinkingEffort.High, "summarized")]
    [InlineData(null, null)]
    public async Task Asking_to_drop_keeps_the_rest_of_the_thinking_setting(MessageThinkingEffort? effort, string? display)
    {
        using var api = new Api { BoundTo = _ => false };
        using var generator = api.Generator();
        var request = ToolRound();
        request.ThinkingEffort = effort;
        request.ThinkingOutput = effort is null ? null : MessageThinkingOutput.Summary;

        await generator.GenerateMessageAsync(request, Ct);

        var thinking = api.Bodies[1]["thinking"]!;
        ((string?)thinking["type"]).Should().Be("adaptive");
        ((string?)thinking["display"]).Should().Be(display);
    }

    [Fact]
    public async Task A_stream_is_opened_again_and_its_done_frame_says_so()
    {
        using var api = new Api { BoundTo = _ => false };
        using var generator = api.Generator();

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(ToolRound(), Ct))
            frames.Add(frame);

        frames.OfType<StreamingMessageBeginResponse>().Should().ContainSingle();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings.Should().ContainSingle()
            .Which.Code.Should().Be(MessageWarningCodes.ThinkingHistoryDropped);
        api.AsksToDrop.Should().Equal(false, true);
    }

    [Fact]
    public async Task Counting_tokens_counts_the_request_that_will_be_sent()
    {
        using var api = new Api { BoundTo = _ => false };
        using var generator = api.Generator();

        (await generator.CountTokensAsync(ToolRound(), Ct)).Should().Be(7);

        api.AsksToDrop.Should().Equal(false, true);
    }

    [Fact]
    public async Task Later_rounds_of_that_conversation_ask_from_the_start_and_say_so_each_time()
    {
        using var api = new Api { BoundTo = _ => false };
        using var generator = api.Generator();
        await generator.GenerateMessageAsync(ToolRound(), Ct);

        var next = await generator.GenerateMessageAsync(ToolRound(), Ct);
        await generator.GenerateMessageAsync(ToolRound(signature: "another"), Ct);

        next.Warnings.Should().ContainSingle().Which.Code.Should().Be(MessageWarningCodes.ThinkingHistoryDropped);
        // refused, asked | known | another conversation is tried as it is
        api.AsksToDrop.Should().Equal(false, true, true, false, true);
    }

    [Fact]
    public async Task A_refusal_behind_another_prompt_does_not_cost_the_conversation_its_thinking()
    {
        using var api = new Api { BoundTo = body => (string?)body["system"] == "as it was" };
        using var generator = api.Generator();
        await generator.CountTokensAsync(ToolRound(), Ct); // refused: a side request with a prompt of its own
        var own = ToolRound();
        own.System = "as it was";

        var response = await generator.GenerateMessageAsync(own, Ct);

        response.Warnings.Should().BeNull();
        api.AsksToDrop.Should().Equal(false, true, false);
    }

    [Fact]
    public async Task An_endpoint_without_the_setting_gets_the_request_without_the_thinking()
    {
        using var api = new Api { BoundTo = _ => false, TakesBinding = false };
        using var generator = api.Generator();

        var response = await generator.GenerateMessageAsync(ToolRound(), Ct);
        await generator.GenerateMessageAsync(ToolRound(), Ct);

        response.Warnings.Should().ContainSingle().Which.Code.Should().Be(MessageWarningCodes.ThinkingHistoryDropped);
        api.AsksToDrop.Should().Equal(false, true, false, false);
        api.AssistantBlocks(2).Should().Equal("tool_use");
        api.AssistantBlocks(3).Should().Equal("tool_use");
    }

    [Fact]
    public async Task Thinking_that_is_turned_off_cannot_carry_the_setting_so_the_refused_thinking_is_left_out()
    {
        using var api = new Api { BoundTo = _ => false };
        using var generator = api.Generator();
        var request = ToolRound(model: "claude-sonnet-5-5"); // off is `between_tools`, a 400 next to block_binding
        request.ThinkingEffort = MessageThinkingEffort.None;

        await generator.GenerateMessageAsync(request, Ct);

        api.AsksToDrop.Should().Equal(false, false);
        api.AssistantBlocks(1).Should().Equal("tool_use");
    }

    [Fact]
    public async Task Thinking_another_provider_signed_is_left_out_and_the_models_own_is_kept()
    {
        using var api = new Api { Foreign = ["o1", "o2"] };
        using var generator = api.Generator();
        Message[] history =
        [
            Message.User("one"), Assistant(Thought("own-before"), Text("a")),
            Message.User("two"), Assistant(Thought("o1"), Text("b")),
            Message.User("three"), Assistant(Thought("o2"), Text("c")),
            Message.User("four"), Assistant(Thought("own"), Call("t1")),
        ];

        var response = await generator.GenerateMessageAsync(Conversation(history), Ct);
        var next = await generator.GenerateMessageAsync(Conversation([.. history, Assistant(Thought("own-2"), Call("t2"))]), Ct);

        response.Warnings.Should().ContainSingle().Which.Code.Should().Be(MessageWarningCodes.ThinkingHistoryDropped);
        next.Warnings.Should().BeNull("it was said once; nothing more was lost");
        api.Bodies.Should().HaveCount(3, "one refusal is enough to know the earlier turns were the other provider's");
        api.AssistantBlocks(1).Should().Equal("own-before", "text", "text", "text", "own", "tool_use");
        api.AssistantBlocks(2).Should().Equal("own-before", "text", "text", "text", "own", "tool_use", "own-2", "tool_use");
    }

    [Fact]
    public async Task More_refused_blocks_than_are_remembered_still_end_in_an_answer()
    {
        using var api = new Api { Foreign = ["o0"] };
        using var generator = api.Generator();
        var history = Enumerable.Range(0, 3000)
            .SelectMany(i => new[] { Message.User("q"), Assistant(Thought(i == 0 ? "o0" : $"own{i}"), Text("a")) })
            .Append(Message.User("last"));

        await generator.GenerateMessageAsync(Conversation([.. history]), Ct);

        api.Bodies.Should().HaveCount(2);
    }

    [Fact]
    public async Task Instructions_that_change_with_each_request_are_refused_once()
    {
        using var api = new Api { BoundTo = _ => false };
        using var generator = api.Generator();
        for (var i = 0; i < 3; i++)
        {
            var request = ToolRound();
            request.Instructions = $"it is {i} o'clock";
            await generator.GenerateMessageAsync(request, Ct);
        }

        api.AsksToDrop.Should().Equal(false, true, true, true);
    }

    [Fact]
    public async Task A_turn_begun_by_another_provider_goes_on_without_its_thinking()
    {
        using var api = new Api { Foreign = ["o1", "o2"], BoundTo = _ => false };
        using var generator = api.Generator();

        var response = await generator.GenerateMessageAsync(
            Conversation(Message.User("go"), Assistant(Thought("o1"), Call("t1")), Assistant(Redacted("o2"), Call("t2"))), Ct);

        response.Message!.Content.OfType<TextMessageContent>().Single().Value.Should().Be("done");
        api.AssistantBlocks(1).Should().Equal("tool_use", "tool_use");
    }

    [Fact]
    public async Task Other_adjustments_are_reported_once()
    {
        using var api = new Api { BoundTo = _ => false };
        using var generator = api.Generator();
        var request = ToolRound();
        request.Temperature = 0.2f;

        var response = await generator.GenerateMessageAsync(request, Ct);

        response.Warnings!.Select(w => w.Code).Should().Equal(
            MessageWarningCodes.SamplingParametersNotApplied, MessageWarningCodes.ThinkingHistoryDropped);
    }

    [Fact]
    public async Task Another_refusal_is_the_callers()
    {
        using var api = new Api { Refusal = "max_tokens: must be at least 1" };
        using var generator = api.Generator();

        var act = () => generator.GenerateMessageAsync(ToolRound(), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        api.Bodies.Should().ContainSingle();
    }

    [Theory]
    [InlineData("claude-haiku-4-5", MessageThinkingEffort.Low, "auto")]
    [InlineData("claude-haiku-4-5", null, "any")]
    [InlineData("claude-sonnet-4-6", MessageThinkingEffort.Low, "any")]
    [InlineData("claude-haiku-5-5", MessageThinkingEffort.Low, "any")]
    public void Budget_thinking_and_a_required_tool_call_go_out_as_auto_with_an_instruction(
        string model, MessageThinkingEffort? effort, string expected)
    {
        using var generator = new AnthropicMessageGenerator("k");
        var request = ToolRound(model: model);
        request.ThinkingEffort = effort;
        request.ToolChoice = new RequiredToolChoice();
        request.Tools = new ToolCollection([new FunctionTool(() => "x") { Name = "read", Description = "reads", Parameters = null, RequiresApproval = false }]);

        var sent = generator.ToMessageCreateParams(request);

        var choice = sent.RawBodyData.TryGetValue("tool_choice", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Object
            ? value.GetProperty("type").GetString()
            : "auto";
        choice.Should().Be(expected);
        sent.RawBodyData["system"].GetRawText().Contains("tool", StringComparison.Ordinal).Should().Be(expected == "auto");
    }

    // The second round of a tool turn: the assistant thought, called a tool and has its result.
    private static MessageGenerationRequest ToolRound(string signature = "sig", string model = "claude-sonnet-5-6") => new()
    {
        Model = model,
        MaxTokens = 32_000,
        System = "changed",
        Messages =
        [
            Message.User("hi"),
            new Message
            {
                Role = MessageRole.Assistant,
                Content =
                [
                    new ThinkingMessageContent { Format = ThinkingFormat.Detailed, Signature = signature, Value = "hm" },
                    new ToolMessageContent { Id = "t1", Name = "read", Input = "{}", IsApproved = true, Output = ToolOutput.Success("ok") },
                ],
            },
        ],
    };

    private static MessageGenerationRequest Conversation(params Message[] messages)
    {
        var request = ToolRound();
        request.Messages = [.. messages];
        return request;
    }

    private static Message Assistant(params MessageContent[] content) => Message.Assistant(content);

    private static ThinkingMessageContent Thought(string signature) => new() { Format = ThinkingFormat.Detailed, Signature = signature, Value = "hm" };

    private static ThinkingMessageContent Redacted(string data) => new() { Format = ThinkingFormat.Secure, Value = data };

    private static TextMessageContent Text(string value) => new() { Value = value };

    private static ToolMessageContent Call(string id) => new() { Id = id, Name = "read", Input = "{}", IsApproved = true, Output = ToolOutput.Success("ok") };

    private sealed class Api : HttpMessageHandler
    {
        private const string Usage = "\"usage\":{\"input_tokens\":1,\"output_tokens\":1}";
        private const string Start = "\"id\":\"m\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-sonnet-5-6\"";

        public List<JsonNode> Bodies { get; } = [];

        /// <summary>Whether the thinking of a request still follows the content it was signed with.</summary>
        public Func<JsonNode, bool> BoundTo { get; init; } = _ => true;

        /// <summary>Whether the endpoint takes <c>thinking.block_binding</c>.</summary>
        public bool TakesBinding { get; init; } = true;

        /// <summary>Signatures (or redacted data) that are not the API's own.</summary>
        public string[] Foreign { get; init; } = [];

        /// <summary>An error for every request.</summary>
        public string? Refusal { get; init; }

        /// <summary>Per request: whether it asks to drop the blocks that no longer fit.</summary>
        public IEnumerable<bool> AsksToDrop => Bodies.Select(Drops);

        public AnthropicMessageGenerator Generator()
            => new(new AnthropicConfig { ApiKey = "k", MaxRetries = 0, HttpClient = new HttpClient(this, disposeHandler: false) });

        /// <summary>The assistant blocks of a request in order: a thinking block by its signature or data, others by type.</summary>
        public IEnumerable<string> AssistantBlocks(int request) => Bodies[request]["messages"]!.AsArray()
            .Where(m => (string?)m!["role"] == "assistant")
            .SelectMany(m => m!["content"]!.AsArray())
            .Select(b => IdOf(b!) ?? (string)b!["type"]!);

        private static string? IdOf(JsonNode block) => (string?)block["type"] switch
        {
            "thinking" => (string?)block["signature"],
            "redacted_thinking" => (string?)block["data"],
            _ => null,
        };

        private static bool Drops(JsonNode body)
            => (string?)body["thinking"]?["block_binding"]?["prefix_mismatch_behavior"] == "drop_block";

        private string? Check(HttpRequestMessage request, JsonNode body)
        {
            if (Refusal is not null)
                return Refusal;

            var beta = request.Headers.TryGetValues("anthropic-beta", out var values)
                && values.Any(v => v.Contains("thinking-binding-controls-2026-08-01", StringComparison.Ordinal));
            if (Drops(body) && !(TakesBinding && beta && (string?)body["thinking"]!["type"] == "adaptive"))
                return "thinking.adaptive.block_binding: Extra inputs are not permitted";

            var messages = body["messages"]!.AsArray();
            for (var m = 0; m < messages.Count; m++)
            {
                var content = messages[m]!["content"] as JsonArray ?? [];
                for (var b = 0; b < content.Count; b++)
                {
                    if (IdOf(content[b]!) is not { } id)
                        continue;
                    var what = (string?)content[b]!["type"] == "thinking" ? "Invalid `signature` in `thinking` block" : "Invalid `data` in `redacted_thinking` block";
                    if (Foreign.Contains(id))
                        return $"messages.{m}.content.{b}: {what}";
                    if (!Drops(body) && !BoundTo(body))
                    {
                        return $"messages.{m}.content.{b}: {what}. The block is bound to a different conversation. Remove the block, or set " +
                            "`thinking.block_binding.prefix_mismatch_behavior` to \"drop_block\". That setting requires the " +
                            "`thinking-binding-controls-2026-08-01` value in the `anthropic-beta` header.";
                    }
                }
            }
            return null;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            Bodies.Add(body);

            if (Check(request, body) is { } refusal)
            {
                var error = new JsonObject
                {
                    ["type"] = "error",
                    ["error"] = new JsonObject { ["type"] = "invalid_request_error", ["message"] = refusal },
                };
                return Reply(HttpStatusCode.BadRequest, error.ToJsonString(), "application/json");
            }

            if (request.RequestUri!.AbsolutePath.EndsWith("count_tokens", StringComparison.Ordinal))
                return Reply(HttpStatusCode.OK, "{\"input_tokens\":7}", "application/json");

            if ((bool?)body["stream"] is true)
            {
                return Reply(HttpStatusCode.OK,
                    "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{" + Start + ",\"content\":[],\"stop_reason\":null,\"stop_sequence\":null," + Usage + "}}\n\n" +
                    "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null},\"usage\":{\"output_tokens\":1}}\n\n" +
                    "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n",
                    "text/event-stream");
            }

            return Reply(HttpStatusCode.OK,
                "{" + Start + ",\"content\":[{\"type\":\"text\",\"text\":\"done\"}],\"stop_reason\":\"end_turn\",\"stop_sequence\":null," + Usage + "}", "application/json");
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body, string type)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, type) };
    }
}
