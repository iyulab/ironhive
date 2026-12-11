using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;
using IronHive.Providers.OpenAI;
using IronHive.Providers.OpenAI.Compatible.ChatCompletion;

namespace IronHive.Tests.Conventions.Providers;

/// <summary>
/// A Chat Completions server may answer 400 to a sampling parameter the model does not take: the parameter is deprecated for
/// the model, or the model takes only its default value. The adapter sends the request again without the parameter, remembers
/// it for that endpoint and model, and says in the response that the caller's value was not applied - on every call it leaves
/// a caller-set value out of, not only the one that learned it.
/// </summary>
public class SamplingParameterNegotiationTests
{
    private const string Model = "default-sampling-only";
    private const string Ok = """{"id":"c1","object":"chat.completion","created":1,"model":"default-sampling-only","choices":[{"index":0,"message":{"role":"assistant","content":"done"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}""";

    private const string OkStream =
        "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"default-sampling-only\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"done\"},\"finish_reason\":null}]}\n\n"
        + "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"default-sampling-only\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":1,\"total_tokens\":4}}\n\n"
        + "data: [DONE]\n\n";

    private const string TemperatureDeprecated = """{"type":"error","error":{"type":"invalid_request_error","message":"`temperature` is deprecated for this model."}}""";
    private const string TopPDeprecated = """{"type":"error","error":{"type":"invalid_request_error","message":"`top_p` is deprecated for this model."}}""";
    private const string TemperatureDefaultOnly = """{"error":{"message":"Unsupported value: 'temperature' does not support 0 with this model. Only the default (1) is supported.","type":"invalid_request_error","param":"temperature","code":"unsupported_value"}}""";
    private const string TopPUnsupported = """{"error":{"message":"Unsupported parameter: 'top_p' is not supported with this model.","type":"invalid_request_error","param":"top_p","code":"unsupported_parameter"}}""";
    private const string UnsupportedEffort = """{"error":{"message":"Unsupported parameter: 'reasoning_effort'","type":"invalid_request_error","param":"reasoning_effort","code":"unsupported_parameter"}}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- the three refusals ----

    [Theory]
    [InlineData(TemperatureDeprecated)]
    [InlineData(TemperatureDefaultOnly)]
    public async Task A_refused_temperature_is_left_out_of_one_more_request_and_reported(string refusal)
    {
        var server = new Server(body => body["temperature"] is not null ? Refuse(refusal) : Respond(Ok));
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(temperature: 0f), Ct);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[0]["temperature"]!.GetValue<float>().Should().Be(0f, "the first try is the caller's request");
        server.Bodies[1]["temperature"].Should().BeNull();
        var warning = response.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain(Model).And.Contain("temperature").And.NotContain("top_p");
    }

    [Fact]
    public async Task A_refused_top_p_is_left_out_and_a_temperature_the_server_takes_is_kept()
    {
        var server = new Server(body => body["top_p"] is not null ? Refuse(TopPUnsupported) : Respond(Ok));
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(temperature: 1f, topP: 0.9f), Ct);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1]["top_p"].Should().BeNull();
        server.Bodies[1]["temperature"]!.GetValue<float>().Should().Be(1f, "only the named parameter is left out");
        var warning = response.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain("top_p").And.NotContain("temperature");
    }

    // ---- what was learned ----

    [Fact]
    public async Task The_next_call_to_the_model_leaves_the_parameter_out_from_the_start_and_still_reports_it()
    {
        var server = new Server(body => body["temperature"] is not null ? Refuse(TemperatureDeprecated) : Respond(Ok));
        using var generator = Generator(server);
        await generator.GenerateMessageAsync(Request(temperature: 0f), Ct);
        server.Bodies.Clear();

        var second = await generator.GenerateMessageAsync(Request(temperature: 0.7f), Ct);

        server.Bodies.Should().ContainSingle("the refusal is not paid for again").Which["temperature"].Should().BeNull();
        second.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied,
            "this caller's value was not applied either");
    }

    [Fact]
    public async Task What_one_model_refused_does_not_change_a_call_to_another_model()
    {
        var server = new Server(body =>
            body["model"]!.GetValue<string>() == Model && body["temperature"] is not null ? Refuse(TemperatureDeprecated) : Respond(Ok));
        using var generator = Generator(server);
        await generator.GenerateMessageAsync(Request(temperature: 0f), Ct);
        server.Bodies.Clear();

        var other = await generator.GenerateMessageAsync(Request(temperature: 0f, model: "takes-sampling"), Ct);

        server.Bodies.Should().ContainSingle().Which["temperature"]!.GetValue<float>().Should().Be(0f);
        other.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task A_call_that_sets_no_sampling_value_is_never_reported_even_after_a_refusal_was_learned()
    {
        var server = new Server(body => body["temperature"] is not null ? Refuse(TemperatureDeprecated) : Respond(Ok));
        using var generator = Generator(server);

        var before = await generator.GenerateMessageAsync(Request(), Ct);
        await generator.GenerateMessageAsync(Request(temperature: 0f), Ct);
        var after = await generator.GenerateMessageAsync(Request(), Ct);

        before.Warnings.Should().BeNull("nothing was set, so nothing was lost");
        after.Warnings.Should().BeNull("nothing was set, so nothing was lost");
    }

    // ---- more than one refusal in a call ----

    [Fact]
    public async Task Temperature_then_top_p_refused_in_one_call_is_two_more_requests_and_one_warning_naming_both()
    {
        // A server names one parameter per 400.
        var server = new Server(body =>
            body["temperature"] is not null ? Refuse(TemperatureDeprecated)
            : body["top_p"] is not null ? Refuse(TopPDeprecated)
            : Respond(Ok));
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(temperature: 0f, topP: 0.9f), Ct);

        server.Bodies.Should().HaveCount(3);
        server.Bodies[1]["temperature"].Should().BeNull();
        server.Bodies[1]["top_p"].Should().NotBeNull("the server had not refused it yet");
        server.Bodies[2]["top_p"].Should().BeNull();
        var warning = response.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain("temperature, top_p");
    }

    [Fact]
    public async Task A_refused_reasoning_effort_and_a_refused_temperature_are_both_answered_in_one_call()
    {
        var server = new Server(body =>
            body["reasoning_effort"] is not null ? Refuse(UnsupportedEffort)
            : body["temperature"] is not null ? Refuse(TemperatureDefaultOnly)
            : Respond(Ok));
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(temperature: 0f, effort: MessageThinkingEffort.None), Ct);

        server.Bodies.Should().HaveCount(3);
        server.Bodies[2]["reasoning_effort"].Should().BeNull();
        server.Bodies[2]["temperature"].Should().BeNull();
        response.Warnings!.Select(w => w.Code).Should().Equal(
            MessageWarningCodes.ReasoningEffortAdapted, MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public async Task A_server_that_keeps_refusing_is_not_asked_more_than_three_more_times()
    {
        // Four different things to change: the fourth refusal surfaces.
        var server = new Server(body =>
            body["reasoning_effort"] is not null ? Refuse(UnsupportedEffort)
            : body["temperature"] is not null ? Refuse(TemperatureDeprecated)
            : body["top_p"] is not null ? Refuse(TopPDeprecated)
            : Refuse("""{"error":{"message":"Unsupported parameter: 'top_k' is not supported with this model."}}"""));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f, topP: 0.9f, topK: 40, effort: MessageThinkingEffort.None), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().HaveCount(4);
    }

    // ---- streaming ----

    [Fact]
    public async Task Streaming_a_refusal_before_the_first_chunk_is_retried_without_the_parameter_and_the_done_frame_reports_it()
    {
        var server = new Server(body => body["temperature"] is not null ? Refuse(TemperatureDeprecated) : Respond(Ok, OkStream));
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(temperature: 0f), Ct))
            frames.Add(frame);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1]["temperature"].Should().BeNull();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public async Task Streaming_after_the_refusal_was_learned_is_one_request_and_the_done_frame_still_reports_it()
    {
        var server = new Server(body => body["temperature"] is not null ? Refuse(TemperatureDeprecated) : Respond(Ok, OkStream));
        using var generator = Generator(server);
        await foreach (var _ in generator.GenerateStreamingMessageAsync(Request(temperature: 0f), Ct)) { }
        server.Bodies.Clear();

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(temperature: 0f), Ct))
            frames.Add(frame);

        server.Bodies.Should().ContainSingle().Which["temperature"].Should().BeNull();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public async Task Streaming_a_call_that_sets_no_sampling_value_reports_nothing()
    {
        var server = new Server(_ => Respond(Ok, OkStream));
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(), Ct))
            frames.Add(frame);

        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings.Should().BeNull();
    }

    // ---- what is not negotiated ----

    [Theory]
    [InlineData("""{"error":{"message":"Invalid value for 'temperature': must be between 0 and 2.","type":"invalid_request_error","param":"temperature"}}""")]
    [InlineData("""{"error":{"message":"The model `default-sampling-only` does not exist.","type":"invalid_request_error"}}""")]
    [InlineData("""{"error":{"message":"Unsupported parameter: 'max_temperature' is not supported with this model."}}""")]
    public async Task A_400_that_does_not_refuse_the_parameter_for_the_model_surfaces_unchanged(string body)
    {
        var server = new Server(_ => Refuse(body));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f, topP: 0.9f), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task A_400_with_an_empty_body_is_sent_once_more_without_sampling_values_and_then_surfaces()
    {
        // An empty body names nothing, so it may be a masked refusal of the sampling value: one more try without it.
        var server = new Server(_ => Refuse(string.Empty));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f), Ct);

        (await act.Should().ThrowAsync<ProviderHttpException>()).Which.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        server.Bodies.Should().HaveCount(2);
        server.Bodies[1]["temperature"].Should().BeNull();
    }

    // ---- a 400 that names nothing (a gateway that does not pass the vendor's message on) ----

    private const string Masked = """{"error":{"message":"The upstream rejected the request (HTTP 400).","type":"invalid_request_error","param":null,"code":"upstream_rejected_request"}}""";

    [Fact]
    public async Task A_masked_refusal_is_answered_by_one_request_without_the_sampling_values_and_remembered()
    {
        var server = new Server(body => body["temperature"] is not null || body["top_p"] is not null ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);

        var first = await generator.GenerateMessageAsync(Request(temperature: 0f, topP: 0.9f), Ct);
        var second = await generator.GenerateMessageAsync(Request(temperature: 0.3f), Ct);

        server.Bodies.Should().HaveCount(3, "only the first call pays the extra round trip");
        server.Bodies[0]["temperature"]!.GetValue<float>().Should().Be(0f, "the first try is the caller's request");
        server.Bodies[1]["temperature"].Should().BeNull();
        server.Bodies[1]["top_p"].Should().BeNull();
        server.Bodies[2]["temperature"].Should().BeNull("the lesson holds for the next call to the model");
        var warning = first.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain("temperature, top_p");
        second.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public async Task A_masked_400_that_the_resend_does_not_cure_teaches_nothing()
    {
        var server = new Server(_ => Refuse(Masked));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f), Ct);
        await act.Should().ThrowAsync<ProviderHttpException>();
        await act.Should().ThrowAsync<ProviderHttpException>();

        server.Bodies.Should().HaveCount(4, "each call tries once more, and nothing was learned to skip the first try");
        server.Bodies[2]["temperature"]!.GetValue<float>().Should().Be(0f, "a resend that failed as well is no lesson");
    }

    [Fact]
    public async Task A_masked_400_to_a_request_without_sampling_values_is_not_sent_again()
    {
        var server = new Server(_ => Refuse(Masked));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Theory]
    [InlineData("""{"error":{"message":"Invalid request.","type":"invalid_request_error","param":"messages"}}""")]
    [InlineData("""{"error":{"message":"'max_tokens' is too large for this model.","type":"invalid_request_error"}}""")]
    public async Task A_400_that_names_something_else_is_not_sent_again(string body)
    {
        var server = new Server(_ => Refuse(body));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task Streaming_a_masked_refusal_before_the_first_chunk_is_retried_without_the_sampling_values()
    {
        var server = new Server(body => body["temperature"] is not null ? Refuse(Masked) : Respond(Ok, OkStream));
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(temperature: 0f), Ct))
            frames.Add(frame);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1]["temperature"].Should().BeNull();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public async Task A_refusal_of_a_parameter_the_request_does_not_carry_is_not_retried()
    {
        var server = new Server(_ => Refuse(TopPUnsupported));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refusal_that_is_not_a_400_is_not_retried()
    {
        var server = new Server(_ => (HttpStatusCode.UnprocessableEntity, TemperatureDeprecated, "application/json"));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f), Ct);

        await act.Should().ThrowAsync<Exception>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task A_call_cancelled_while_the_refusal_arrives_is_not_sent_again()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var server = new Server(_ =>
        {
            cancel.Cancel();
            return Refuse(TemperatureDeprecated);
        });
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f), cancel.Token);

        // The refusal itself surfaces: a second send would have ended in an OperationCanceledException instead.
        await act.Should().ThrowExactlyAsync<ProviderHttpException>();
        server.Sends.Should().Be(1);
    }

    [Fact]
    public async Task A_stream_cancelled_while_the_refusal_arrives_is_not_opened_again()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var server = new Server(_ =>
        {
            cancel.Cancel();
            return Refuse(TemperatureDeprecated);
        });
        using var generator = Generator(server);

        var act = async () =>
        {
            await foreach (var _ in generator.GenerateStreamingMessageAsync(Request(temperature: 0f), cancel.Token)) { }
        };

        await act.Should().ThrowExactlyAsync<ProviderHttpException>();
        server.Sends.Should().Be(1);
    }

    [Fact]
    public async Task A_stream_that_has_yielded_a_chunk_is_not_retried()
    {
        // The refusal text arrives as an error inside the stream, after a chunk was handed on.
        const string chunkThenError =
            "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"default-sampling-only\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"do\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"error\":{\"message\":\"`temperature` is deprecated for this model.\",\"type\":\"invalid_request_error\"}}\n\n";
        var server = new Server(_ => Respond(Ok, chunkThenError));
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        var act = async () =>
        {
            await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(temperature: 0f), Ct))
                frames.Add(frame);
        };

        await act.Should().ThrowAsync<Exception>();
        frames.Should().NotBeEmpty("the fixture must hand a chunk on before the error");
        server.Sends.Should().Be(1);
    }

    [Fact]
    public async Task A_refusal_text_that_only_appears_in_an_echo_of_the_request_is_not_negotiated()
    {
        const string echo = """{"error":{"message":"Invalid request.","type":"invalid_request_error"},"request":{"messages":[{"role":"user","content":"`temperature` is deprecated for this model."}]}}""";
        var server = new Server(_ => Refuse(echo));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f), Ct);
        await act.Should().ThrowExactlyAsync<ProviderHttpException>();
        // «Invalid request.» names nothing, so the call tried once more without the value; the echo taught no named refusal.
        server.Sends.Should().Be(2);

        await act.Should().ThrowExactlyAsync<ProviderHttpException>();
        server.Bodies[2]["temperature"]!.GetValue<float>().Should().Be(0f, "nothing was learned from the echo");
    }

    [Fact]
    public async Task A_refusal_in_a_body_that_is_not_json_is_still_read()
    {
        var server = new Server(body => body["temperature"] is not null
            ? (HttpStatusCode.BadRequest, "`temperature` is deprecated for this model.", "text/plain")
            : Respond(Ok));
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(temperature: 0f), Ct);

        server.Sends.Should().Be(2);
        response.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    // ---- what a lesson is tied to ----

    [Fact]
    public async Task What_a_model_refused_while_reasoning_is_not_left_out_of_a_call_that_does_not_reason()
    {
        const string notWithReasoning = """{"error":{"message":"Unsupported parameter: 'temperature' is not supported with this model.","type":"invalid_request_error","param":"temperature","code":"unsupported_parameter"}}""";
        static bool Reasons(JsonObject body) => body["reasoning_effort"] is { } effort && effort.GetValue<string>() != "none";
        var server = new Server(body => Reasons(body) && body["temperature"] is not null ? Refuse(notWithReasoning) : Respond(Ok));
        using var generator = Generator(server);

        var reasoning = await generator.GenerateMessageAsync(Request(temperature: 0f, effort: MessageThinkingEffort.High), Ct);
        var plain = await generator.GenerateMessageAsync(Request(temperature: 0f, effort: MessageThinkingEffort.None), Ct);
        var unset = await generator.GenerateMessageAsync(Request(temperature: 0f), Ct);
        var reasoningAgain = await generator.GenerateMessageAsync(Request(temperature: 0f, effort: MessageThinkingEffort.High), Ct);

        server.Bodies.Should().HaveCount(5, "only the first reasoning call pays the extra round trip");
        Reasons(server.Bodies[0]).Should().BeTrue("the fixture must send an effort above none");
        server.Bodies[1]["temperature"].Should().BeNull();
        server.Bodies[2]["temperature"]!.GetValue<float>().Should().Be(0f, "the model takes the value once reasoning is off");
        server.Bodies[3]["temperature"]!.GetValue<float>().Should().Be(0f);
        server.Bodies[4]["temperature"].Should().BeNull("the lesson holds for a call that reasons");

        reasoning.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
        plain.Warnings.Should().BeNull();
        unset.Warnings.Should().BeNull();
        reasoningAgain.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public async Task A_retry_that_fails_as_well_teaches_nothing()
    {
        var down = true;
        var server = new Server(body =>
            body["temperature"] is not null && down ? Refuse(TemperatureDeprecated)
            : down ? (HttpStatusCode.InternalServerError, """{"error":{"message":"The server had an error."}}""", "application/json")
            : Respond(Ok));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(temperature: 0f), Ct);
        await act.Should().ThrowAsync<Exception>();
        server.Bodies.Should().HaveCount(2, "the fixture must refuse, then fail the retry");

        down = false;
        var response = await generator.GenerateMessageAsync(Request(temperature: 0f), Ct);

        server.Bodies[2]["temperature"]!.GetValue<float>().Should().Be(0f, "nothing was learned from a call that was never answered");
        response.Warnings.Should().BeNull();
    }

    // ---- helpers ----

    private static (HttpStatusCode, string, string) Refuse(string body) => (HttpStatusCode.BadRequest, body, "application/json");

    private static (HttpStatusCode, string, string) Respond(string json, string? sse = null) =>
        sse is null ? (HttpStatusCode.OK, json, "application/json") : (HttpStatusCode.OK, sse, "text/event-stream");

    private static ChatCompletionMessageGenerator Generator(Server server) => new(new OpenAIConfig
    {
        ApiKey = "test-key",
        BaseUrl = "https://sampling.invalid/v1",
        HttpClient = new HttpClient(server) { Timeout = Timeout.InfiniteTimeSpan },
    });

    private static MessageGenerationRequest Request(
        float? temperature = null, float? topP = null, int? topK = null, MessageThinkingEffort? effort = null, string model = Model) => new()
    {
        Model = model,
        Messages = [IronHive.Abstractions.Messages.Message.User("hi")],
        Temperature = temperature,
        TopP = topP,
        TopK = topK,
        ThinkingEffort = effort,
    };

    // ---- temperature or top_p, not both ----

    private const string OnlyOne = """{"type":"error","error":{"type":"invalid_request_error","message":"`temperature` and `top_p` cannot both be specified for this model. Please use only one."}}""";

    [Fact]
    public async Task A_model_that_takes_only_one_of_temperature_and_top_p_keeps_temperature_and_remembers()
    {
        var server = new Server(body => body["temperature"] is not null && body["top_p"] is not null ? Refuse(OnlyOne) : Respond(Ok));
        using var generator = Generator(server);

        var first = await generator.GenerateMessageAsync(Request(temperature: 0f, topP: 0.9f), Ct);
        var second = await generator.GenerateMessageAsync(Request(temperature: 0f, topP: 0.9f), Ct);
        var topPAlone = await generator.GenerateMessageAsync(Request(topP: 0.9f), Ct);

        server.Bodies.Should().HaveCount(4, "only the first call pays the extra round trip");
        server.Bodies[1]["temperature"]!.GetValue<float>().Should().Be(0f);
        server.Bodies[1]["top_p"].Should().BeNull();
        server.Bodies[2]["temperature"]!.GetValue<float>().Should().Be(0f);
        server.Bodies[2]["top_p"].Should().BeNull();
        server.Bodies[3]["top_p"]!.GetValue<float>().Should().Be(0.9f, "top_p alone is not what the model refused");

        foreach (var response in new[] { first, second })
        {
            var warning = response.Warnings.Should().ContainSingle().Which;
            warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
            warning.Message.Should().Contain("does not accept top_p together with temperature");
        }
        topPAlone.Warnings.Should().BeNull();
    }

    /// <summary>
    /// A server that answers each request body with a scripted status and body, and keeps the bodies it was sent. It counts
    /// every send it is handed, also one whose token is already cancelled.
    /// </summary>
    private sealed class Server(Func<JsonObject, (HttpStatusCode Status, string Body, string ContentType)> answer) : HttpMessageHandler
    {
        public List<JsonObject> Bodies { get; } = [];

        public int Sends { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            cancellationToken.ThrowIfCancellationRequested();
            var text = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
            var body = JsonNode.Parse(text)!.AsObject();
            Bodies.Add(body);
            var (status, content, contentType) = answer(body);
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, contentType) };
        }
    }
}
