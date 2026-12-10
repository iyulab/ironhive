using System.Text.Json.Nodes;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Providers.OpenAI;
using IronHive.Tests.Conventions.Providers;

namespace IronHive.Tests.Providers;

/// <summary>
/// The reasoning generations run only at their default sampling: any other <c>temperature</c> is a 400 («Unsupported value:
/// 'temperature' does not support 0 with this model. Only the default (1) is supported.») and so is <c>top_p</c>
/// («Unsupported parameter: 'top_p' is not supported with this model.»), while the gpt-4 family applies both. The Responses
/// generator sends the caller's values to a model that accepts them and leaves them out for every other model - and then says
/// so in the response, instead of failing the call.
/// </summary>
public class OpenAISamplingParametersTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MessageGenerationRequest Request(string model, float? temperature = null, float? topP = null, int? topK = null) => new()
    {
        Model = model,
        Temperature = temperature,
        TopP = topP,
        TopK = topK,
        Messages = [Message.User("Hi")],
    };

    // ---- the table ----

    [Theory]
    [InlineData("gpt-4o-mini")] // measured
    [InlineData("gpt-4o")]
    [InlineData("gpt-4.1-mini")]
    [InlineData("gpt-3.5-turbo")]
    [InlineData("chatgpt-4o-latest")]
    public void A_model_without_reasoning_accepts_sampling_parameters(string model)
        => OpenAIModelCapabilities.Resolve(model).SupportsSamplingParameters.Should().BeTrue();

    [Theory]
    [InlineData("gpt-6.1-sol")] // measured
    [InlineData("gpt-6-astra")] // measured
    [InlineData("gpt-6.2-sol")]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-5")]
    [InlineData("gpt-5-mini")]
    [InlineData("gpt-5.1")]
    [InlineData("gpt-5.5")]
    [InlineData("gpt-5.6-luna")]
    [InlineData("o3")]
    [InlineData("o4-mini")]
    [InlineData("gpt-7")]
    public void A_reasoning_model_and_one_the_table_does_not_know_do_not(string model)
        => OpenAIModelCapabilities.Resolve(model).SupportsSamplingParameters.Should().BeFalse();

    [Fact]
    public void The_rows_added_for_the_fact_keep_the_reasoning_set_those_ids_had()
    {
        OpenAIModelCapabilities.Resolve("gpt-3.5-turbo").ReasoningEfforts.Should().Equal(OpenAIModelCapabilities.Default.ReasoningEfforts!);
        OpenAIModelCapabilities.Resolve("chatgpt-4o-latest").ReasoningEfforts.Should().Equal(OpenAIModelCapabilities.Default.ReasoningEfforts!);
        OpenAIModelCapabilities.Resolve("gpt-4o").ReasoningEfforts.Should().BeNull();
    }

    // ---- the request ----

    [Fact]
    public void On_a_model_that_accepts_them_the_callers_values_are_sent_and_nothing_is_reported()
    {
        var request = Request("gpt-4o-mini", temperature: 0f, topP: 0.9f);

        var options = OpenAIMessageGenerator.BuildOptions(request, null);

        options.Temperature.Should().Be(0f);
        options.TopP.Should().Be(0.9f);
        OpenAIMessageGenerator.SamplingWarnings(request, null).Should().BeNull();
    }

    [Theory]
    [InlineData("gpt-6.1-sol")]
    [InlineData("gpt-6-astra")]
    [InlineData("gpt-7")]
    public void On_a_model_that_refuses_them_they_are_left_out_and_one_warning_names_them(string model)
    {
        var request = Request(model, temperature: 0f, topP: 0.9f);

        var options = OpenAIMessageGenerator.BuildOptions(request, null);

        options.Temperature.Should().BeNull();
        options.TopP.Should().BeNull();
        var warning = OpenAIMessageGenerator.SamplingWarnings(request, null).Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain(model).And.Contain("temperature, top_p");
    }

    [Fact]
    public void The_warning_names_only_what_the_caller_set()
    {
        var message = OpenAIMessageGenerator.SamplingWarnings(Request("gpt-6.1-sol", topP: 0.9f), null)
            .Should().ContainSingle().Which.Message;

        message.Should().Contain("top_p").And.NotContain("temperature");
    }

    [Theory]
    [InlineData("gpt-4o-mini")]
    [InlineData("gpt-6.1-sol")]
    public void A_request_that_sets_no_sampling_value_reports_nothing(string model)
        => OpenAIMessageGenerator.SamplingWarnings(Request(model), null).Should().BeNull("nothing was set, so nothing was lost");

    [Fact]
    public void A_top_k_alone_is_not_reported_since_this_api_never_carried_it()
        => OpenAIMessageGenerator.SamplingWarnings(Request("gpt-6.1-sol", topK: 40), null).Should().BeNull();

    [Fact]
    public void A_consumer_row_turns_the_fact_on_for_a_model_the_table_says_refuses()
    {
        var overrides = new Dictionary<string, OpenAIModelCapabilities>
        {
            ["gpt-6.1-sol"] = OpenAIModelCapabilities.Resolve("gpt-6.1-sol") with { SupportsSamplingParameters = true },
        };
        var request = Request("gpt-6.1-sol", temperature: 0.2f);

        OpenAIMessageGenerator.BuildOptions(request, overrides).Temperature.Should().Be(0.2f);
        OpenAIMessageGenerator.SamplingWarnings(request, overrides).Should().BeNull();
    }

    [Fact]
    public void A_consumer_row_turns_the_fact_off_for_a_model_the_table_says_accepts()
    {
        var overrides = new Dictionary<string, OpenAIModelCapabilities>
        {
            ["gpt-4o"] = OpenAIModelCapabilities.Resolve("gpt-4o") with { SupportsSamplingParameters = false },
        };
        var request = Request("gpt-4o-mini", temperature: 0.2f);

        OpenAIMessageGenerator.BuildOptions(request, overrides).Temperature.Should().BeNull();
        OpenAIMessageGenerator.SamplingWarnings(request, overrides)
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    // ---- the wire and the response, buffered and streaming ----

    [Fact]
    public async Task A_model_that_refuses_them_is_sent_none_and_both_paths_report_it()
    {
        const string model = "gpt-6.1-sol";
        var handler = new StubHttpHandler(ResponseJson(model, "completed"), ResponseSse(model));
        using var generator = Generator(handler);
        var request = Request(model, temperature: 0f, topP: 0.9f);

        var buffered = await generator.GenerateMessageAsync(request, Ct);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(request, Ct))
            frames.Add(frame);

        handler.Requests.Select(r => r.Streaming).Should().Equal([false, true], "the buffered call must be served JSON and the streaming call SSE");
        foreach (var (_, sent) in handler.Requests)
        {
            var body = JsonNode.Parse(sent)!.AsObject();
            body.ContainsKey("temperature").Should().BeFalse();
            body.ContainsKey("top_p").Should().BeFalse();
        }

        buffered.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public async Task The_values_reach_the_wire_on_both_paths_for_a_model_that_accepts_them()
    {
        const string model = "gpt-4o-mini";
        var handler = new StubHttpHandler(ResponseJson(model, "completed"), ResponseSse(model));
        using var generator = Generator(handler);
        var request = Request(model, temperature: 0f, topP: 0.9f);

        var buffered = await generator.GenerateMessageAsync(request, Ct);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(request, Ct))
            frames.Add(frame);

        handler.Requests.Should().HaveCount(2);
        foreach (var (_, sent) in handler.Requests)
        {
            var body = JsonNode.Parse(sent)!.AsObject();
            body["temperature"]!.GetValue<float>().Should().Be(0f);
            body["top_p"]!.GetValue<float>().Should().Be(0.9f);
        }

        buffered.Warnings.Should().BeNull();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings.Should().BeNull();
    }

    // ---- helpers and recorded vendor bodies ----

    private static OpenAIMessageGenerator Generator(StubHttpHandler handler) => new(new OpenAIConfig
    {
        ApiKey = "test-key",
        HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
    });

    private const string Output = """[{"type":"message","id":"msg_1","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Hello","annotations":[]}]}]""";

    private const string Usage = """{"input_tokens":11,"input_tokens_details":{"cached_tokens":0},"output_tokens":3,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":14}""";

    private static string ResponseJson(string model, string status)
    {
        var completed = status == "completed";
        return $$$"""
        {"id":"resp_1","object":"response","created_at":1757635200,"status":"{{{status}}}","error":null,"incomplete_details":null,"instructions":null,"max_output_tokens":null,"model":"{{{model}}}","output":{{{(completed ? Output : "[]")}}},"parallel_tool_calls":true,"previous_response_id":null,"reasoning":{"effort":null,"summary":null},"store":true,"temperature":1.0,"text":{"format":{"type":"text"}},"tool_choice":"auto","tools":[],"top_p":1.0,"truncation":"disabled","usage":{{{(completed ? Usage : "null")}}},"user":null,"metadata":{}}
        """;
    }

    private static string ResponseSse(string model) => StubHttpHandler.Sse(
        ("response.created", Event("response.created", 0, $"\"response\":{ResponseJson(model, "in_progress")}")),
        ("response.output_item.added", Event("response.output_item.added", 1, "\"output_index\":0,\"item\":{\"type\":\"message\",\"id\":\"msg_1\",\"status\":\"in_progress\",\"role\":\"assistant\",\"content\":[]}")),
        ("response.content_part.added", Event("response.content_part.added", 2, "\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"part\":{\"type\":\"output_text\",\"text\":\"\",\"annotations\":[]}")),
        ("response.output_text.delta", Event("response.output_text.delta", 3, "\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":\"Hello\"")),
        ("response.output_text.done", Event("response.output_text.done", 4, "\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"text\":\"Hello\"")),
        ("response.content_part.done", Event("response.content_part.done", 5, "\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"part\":{\"type\":\"output_text\",\"text\":\"Hello\",\"annotations\":[]}")),
        ("response.output_item.done", Event("response.output_item.done", 6, "\"output_index\":0,\"item\":{\"type\":\"message\",\"id\":\"msg_1\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Hello\",\"annotations\":[]}]}")),
        ("response.completed", Event("response.completed", 7, $"\"response\":{ResponseJson(model, "completed")}")));

    private static string Event(string type, int sequence, string payload)
        => $$$"""{"type":"{{{type}}}","sequence_number":{{{sequence}}},{{{payload}}}}""";
}
