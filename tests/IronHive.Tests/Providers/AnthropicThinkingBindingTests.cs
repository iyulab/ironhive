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
/// Claude 5.1 and later sign a thinking block together with what came before it, and answer 400 when it comes back after the
/// system prompt, the tools or an earlier message changed. A tool loop changes them by itself (a tool call required in the first
/// round only, a tool set that grows or is withdrawn), so the generator sends the round again without the refused thinking and
/// says so. The stub refuses exactly as the API does: any request that carries the block.
/// </summary>
public sealed class AnthropicThinkingBindingTests
{
    private const string Refusal =
        "messages.1.content.0: Invalid `signature` in `thinking` block. The block is bound to a different conversation. Remove the block, " +
        "or set `thinking.block_binding.prefix_mismatch_behavior` to \"drop_block\".";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_round_whose_thinking_is_refused_is_sent_again_without_it_and_says_so()
    {
        using var api = new Api(Refusal);
        using var generator = api.Generator();

        var response = await generator.GenerateMessageAsync(ToolRound(), Ct);

        response.Message!.Content.OfType<TextMessageContent>().Single().Value.Should().Be("done");
        response.Warnings.Should().ContainSingle().Which.Code.Should().Be(MessageWarningCodes.ThinkingHistoryDropped);
        api.SentThinking.Should().Equal(true, false);
        // Nothing but the thinking is missing: the tool call and its result are still there.
        api.Bodies[1]["messages"]![1]!["content"]!.AsArray().Select(b => (string?)b!["type"]).Should().Equal("tool_use");
        api.Bodies[1]["messages"]!.AsArray().Should().HaveCount(3);
    }

    [Fact]
    public async Task A_stream_is_opened_again_and_its_done_frame_says_so()
    {
        using var api = new Api(Refusal);
        using var generator = api.Generator();

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(ToolRound(), Ct))
            frames.Add(frame);

        frames.OfType<StreamingMessageBeginResponse>().Should().ContainSingle();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings.Should().ContainSingle()
            .Which.Code.Should().Be(MessageWarningCodes.ThinkingHistoryDropped);
        api.SentThinking.Should().Equal(true, false);
    }

    [Fact]
    public async Task Counting_tokens_counts_the_request_that_will_be_sent()
    {
        using var api = new Api(Refusal);
        using var generator = api.Generator();

        (await generator.CountTokensAsync(ToolRound(), Ct)).Should().Be(7);

        api.SentThinking.Should().Equal(true, false);
    }

    [Fact]
    public async Task Later_rounds_of_that_turn_leave_the_thinking_out_from_the_start_and_say_so_each_time()
    {
        using var api = new Api(Refusal);
        using var generator = api.Generator();
        await generator.GenerateMessageAsync(ToolRound(), Ct);

        var next = await generator.GenerateMessageAsync(ToolRound(), Ct);
        await generator.GenerateMessageAsync(ToolRound(signature: "another"), Ct);

        next.Warnings.Should().ContainSingle().Which.Code.Should().Be(MessageWarningCodes.ThinkingHistoryDropped);
        // refused, resent | known | another turn's thinking is tried
        api.SentThinking.Should().Equal(true, false, false, true, false);
    }

    [Fact]
    public async Task A_refusal_behind_another_prompt_does_not_cost_the_turn_its_thinking()
    {
        using var api = new Api(Refusal, refusedSystem: "changed");
        using var generator = api.Generator();
        await generator.CountTokensAsync(ToolRound(), Ct); // refused: a side request with a prompt of its own
        var own = ToolRound();
        own.System = "as it was";

        var response = await generator.GenerateMessageAsync(own, Ct);

        response.Warnings.Should().BeNull();
        api.SentThinking.Should().Equal(true, false, true);
    }

    [Fact]
    public async Task Redacted_thinking_is_left_out_the_same_way()
    {
        using var api = new Api(Refusal);
        using var generator = api.Generator();
        var request = ToolRound();
        ((ThinkingMessageContent)request.Messages.Last().Content.First()).Format = ThinkingFormat.Secure;

        await generator.GenerateMessageAsync(request, Ct);

        api.SentThinking.Should().Equal(true, false);
    }

    [Fact]
    public async Task Other_adjustments_are_reported_once()
    {
        using var api = new Api(Refusal);
        using var generator = api.Generator();
        var request = ToolRound();
        request.Temperature = 0.2f;

        var response = await generator.GenerateMessageAsync(request, Ct);

        response.Warnings!.Select(w => w.Code).Should().Equal(
            MessageWarningCodes.SamplingParametersNotApplied, MessageWarningCodes.ThinkingHistoryDropped);
    }

    [Fact]
    public async Task Thinking_the_api_accepts_is_sent_once_and_nothing_is_reported()
    {
        using var api = new Api(refusal: null);
        using var generator = api.Generator();

        var response = await generator.GenerateMessageAsync(ToolRound(), Ct);

        response.Warnings.Should().BeNull();
        api.SentThinking.Should().Equal(true);
    }

    [Fact]
    public async Task Another_refusal_is_the_callers()
    {
        using var api = new Api("messages.1.content.0: Invalid `signature` in `thinking` block");
        using var generator = api.Generator();

        var act = () => generator.GenerateMessageAsync(ToolRound(), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        api.SentThinking.Should().Equal(true);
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

    private sealed class Api(string? refusal, string? refusedSystem = null) : HttpMessageHandler
    {
        private const string Usage = "\"usage\":{\"input_tokens\":1,\"output_tokens\":1}";
        private const string Start = "\"id\":\"m\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-sonnet-5-6\"";

        public List<JsonNode> Bodies { get; } = [];

        /// <summary>Per request: whether it carried a thinking block.</summary>
        public IEnumerable<bool> SentThinking => Bodies.Select(Thinks);

        public AnthropicMessageGenerator Generator()
            => new(new AnthropicConfig { ApiKey = "k", MaxRetries = 0, HttpClient = new HttpClient(this, disposeHandler: false) });

        private static bool Thinks(JsonNode body) => body["messages"]!.AsArray()
            .SelectMany(m => m!["content"] as JsonArray ?? [])
            .Any(b => (string?)b!["type"] is "thinking" or "redacted_thinking");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            Bodies.Add(body);

            if (refusal is not null && Thinks(body) && (refusedSystem is null || (string?)body["system"] == refusedSystem))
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
