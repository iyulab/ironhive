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
/// Behind a gateway that does not pass the vendor's message on, a refused <c>reasoning_effort</c> value comes back as a 400 that
/// names nothing. The adapter moves the value to its neighbour among low, medium and high (after leaving the sampling values out,
/// before leaving the format out), remembers the move for that model and value once the moved request was answered as the last
/// change, and says so in the response.
/// </summary>
public class ReasoningEffortUnnamedRefusalTests
{
    private const string Model = "picky-reasoner";
    private const string Ok = """{"id":"c1","object":"chat.completion","created":1,"model":"picky-reasoner","choices":[{"index":0,"message":{"role":"assistant","content":"{}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}""";

    private const string OkStream =
        "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"picky-reasoner\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"{}\"},\"finish_reason\":null}]}\n\n"
        + "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"picky-reasoner\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":1,\"total_tokens\":4}}\n\n"
        + "data: [DONE]\n\n";

    // The body a gateway that keeps the vendor's message out answers with.
    private const string Masked = """{"code":"upstream_rejected_request","message":"The upstream rejected the request (HTTP 400)."}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The measured model: takes low, high and none; refuses medium and minimal.
    private static Server MeasuredServer(Func<JsonObject, bool>? alsoRefuse = null) => new(body =>
        Effort(body) is "medium" or "minimal" || alsoRefuse?.Invoke(body) == true ? Refuse(Masked) : Respond(Ok, body["stream"]?.GetValue<bool>() == true ? OkStream : null));

    [Fact]
    public async Task A_masked_refusal_of_medium_is_answered_with_low_reported_and_remembered()
    {
        var server = MeasuredServer();
        using var generator = Generator(server);

        var first = await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium), Ct);

        server.Bodies.Select(Effort).Should().Equal("medium", "low");
        var warning = first.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.ReasoningEffortAdapted);
        warning.Message.Should().Contain("medium").And.Contain("low");

        server.Bodies.Clear();
        await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium), Ct);
        server.Bodies.Select(Effort).Should().Equal(["low"], "only the first call pays the extra round trip");
    }

    [Theory]
    [InlineData(MessageThinkingEffort.Minimal, "minimal", "low")]
    [InlineData(MessageThinkingEffort.Low, "low", "medium")]
    [InlineData(MessageThinkingEffort.Medium, "medium", "low")]
    [InlineData(MessageThinkingEffort.High, "high", "medium")]
    [InlineData(MessageThinkingEffort.XHigh, "xhigh", "high")]
    public async Task The_value_moves_to_its_nearest_core_neighbour_never_to_none(MessageThinkingEffort asked, string sent, string moved)
    {
        var server = new Server(body => Effort(body) == sent ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);

        await generator.GenerateMessageAsync(Request(asked), Ct);

        server.Bodies.Select(Effort).Should().Equal(sent, moved);
    }

    [Fact]
    public async Task A_request_that_turns_reasoning_off_is_not_moved()
    {
        var server = new Server(_ => Refuse(Masked));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(MessageThinkingEffort.None), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle("moving none would turn reasoning on");
    }

    [Fact]
    public async Task Sampling_values_go_first_and_their_lesson_is_forgotten_when_the_move_cures_it()
    {
        var server = MeasuredServer();
        using var generator = Generator(server);

        var first = await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium, temperature: 0.3f), Ct);

        server.Bodies.Should().HaveCount(3);
        server.Bodies[1]["temperature"].Should().BeNull("a 400 that names nothing is answered by the sampling values first");
        Effort(server.Bodies[1]).Should().Be("medium");
        Effort(server.Bodies[2]).Should().Be("low");
        first.Warnings!.Select(w => w.Code).Should().BeEquivalentTo(
            [MessageWarningCodes.SamplingParametersNotApplied, MessageWarningCodes.ReasoningEffortAdapted]);

        server.Bodies.Clear();
        await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium, temperature: 0.3f), Ct);
        server.Bodies.Should().ContainSingle();
        server.Bodies[0]["temperature"]!.GetValue<float>().Should().Be(0.3f, "only the effort move was learned");
        Effort(server.Bodies[0]).Should().Be("low");
    }

    [Fact]
    public async Task When_the_format_had_to_go_as_well_only_the_format_is_remembered()
    {
        // The model refuses the format whatever the effort: the move was not the cure.
        var server = new Server(body => body["response_format"] is not null ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);

        var first = await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium, format: OutputFormat.Json), Ct);

        server.Bodies.Select(Effort).Should().Equal("medium", "low", "low");
        server.Bodies[1]["response_format"].Should().NotBeNull("the effort moves before the format is left out");
        server.Bodies[2].ContainsKey("response_format").Should().BeFalse();
        first.Warnings!.Select(w => w.Code).Should().BeEquivalentTo(
            [MessageWarningCodes.ReasoningEffortAdapted, MessageWarningCodes.ResponseFormatNotApplied]);
        first.Warnings!.Single(w => w.Code == MessageWarningCodes.ReasoningEffortAdapted).Message.Should().Contain("not remembered");

        server.Bodies.Clear();
        var second = await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium, format: OutputFormat.Json), Ct);
        server.Bodies.Should().ContainSingle();
        Effort(server.Bodies[0]).Should().Be("medium", "the move was forgotten");
        server.Bodies[0].ContainsKey("response_format").Should().BeFalse("the format's refusal was learned");
        second.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.ResponseFormatNotApplied);
    }

    [Fact]
    public async Task A_learned_value_is_not_moved_again_by_a_later_masked_400()
    {
        // The model refuses medium and minimal, and any response format, each with a 400 that names nothing.
        var server = MeasuredServer(alsoRefuse: body => body["response_format"] is not null);
        using var generator = Generator(server);
        await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium), Ct);
        server.Bodies.Clear();

        var response = await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium, format: OutputFormat.Json), Ct);

        server.Bodies.Select(Effort).Should().Equal(["low", "low"], "low was learned for medium; moving it back to medium would only be refused again");
        server.Bodies[1].ContainsKey("response_format").Should().BeFalse();
        response.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.ResponseFormatNotApplied);
    }

    [Fact]
    public async Task A_value_picked_from_a_named_list_is_not_moved_by_a_masked_400()
    {
        const string listed = """{"error":{"message":"Unsupported value: 'reasoning_effort' does not support 'medium' with this model. Supported values are: 'low' and 'high'.","type":"invalid_request_error","param":"reasoning_effort"}}""";
        var server = new Server(body => Effort(body) == "medium" ? Refuse(listed) : body["response_format"] is not null ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);

        await generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium, format: OutputFormat.Json), Ct);

        server.Bodies.Select(Effort).Should().Equal("medium", "low", "low");
        server.Bodies[2].ContainsKey("response_format").Should().BeFalse();
    }

    [Fact]
    public async Task A_masked_400_that_nothing_cures_teaches_nothing()
    {
        var server = new Server(_ => Refuse(Masked));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium), Ct);
        await act.Should().ThrowAsync<ProviderHttpException>();
        await act.Should().ThrowAsync<ProviderHttpException>();

        server.Bodies.Select(Effort).Should().Equal("medium", "low", "medium", "low");
    }

    [Theory]
    [InlineData("""{"error":{"message":"reasoning_effort is invalid for this model.","type":"invalid_request_error"}}""")]
    [InlineData("""{"error":{"message":"Invalid request.","type":"invalid_request_error","param":"reasoning_effort"}}""")]
    [InlineData("""{"error":{"message":"The model `picky-reasoner` does not exist.","type":"invalid_request_error"}}""")]
    public async Task A_400_that_names_something_is_not_answered_by_a_move(string body)
    {
        var server = new Server(_ => Refuse(body));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(MessageThinkingEffort.Medium), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task Streaming_a_masked_refusal_before_the_first_chunk_is_moved_and_the_done_frame_reports_it()
    {
        var server = MeasuredServer();
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(MessageThinkingEffort.Minimal), Ct))
            frames.Add(frame);

        server.Bodies.Select(Effort).Should().Equal("minimal", "low");
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.ReasoningEffortAdapted);
    }

    // ---- helpers ----

    private static string? Effort(JsonObject body) => body["reasoning_effort"]?.GetValue<string>();

    private static (HttpStatusCode, string, string) Refuse(string body) => (HttpStatusCode.BadRequest, body, "application/json");

    private static (HttpStatusCode, string, string) Respond(string json, string? sse = null) =>
        sse is null ? (HttpStatusCode.OK, json, "application/json") : (HttpStatusCode.OK, sse, "text/event-stream");

    private static ChatCompletionMessageGenerator Generator(Server server) => new(new OpenAIConfig
    {
        ApiKey = "test-key",
        BaseUrl = "https://masked.invalid/v1",
        HttpClient = new HttpClient(server) { Timeout = Timeout.InfiniteTimeSpan },
    });

    private static MessageGenerationRequest Request(MessageThinkingEffort effort, float? temperature = null, OutputFormat? format = null) => new()
    {
        Model = Model,
        Messages = [IronHive.Abstractions.Messages.Message.User("hi")],
        ThinkingEffort = effort,
        Temperature = temperature,
        OutputFormat = format,
    };

    /// <summary>A server that answers each request body with a scripted status and body, and keeps the bodies it was sent.</summary>
    private sealed class Server(Func<JsonObject, (HttpStatusCode Status, string Body, string ContentType)> answer) : HttpMessageHandler
    {
        public List<JsonObject> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
            var body = JsonNode.Parse(text)!.AsObject();
            Bodies.Add(body);
            var (status, content, contentType) = answer(body);
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, contentType) };
        }
    }
}
