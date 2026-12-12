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
/// A Chat Completions server may answer 400 to a response format (JSON mode) the model does not take - by name, or, behind a
/// gateway that does not pass the vendor's message on, with a 400 that names nothing. The adapter sends the request again
/// without the format, remembers the refusal for that endpoint, model and kind of format once a request without it was
/// answered, and says in the response that the format was not applied. A 400 that names nothing is first answered by leaving
/// the sampling values out; when that does not cure it, only the format's refusal is remembered.
/// </summary>
public class ResponseFormatNegotiationTests
{
    private const string Model = "no-json-mode";
    private const string Ok = """{"id":"c1","object":"chat.completion","created":1,"model":"no-json-mode","choices":[{"index":0,"message":{"role":"assistant","content":"{}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}""";

    private const string OkStream =
        "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"no-json-mode\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"{}\"},\"finish_reason\":null}]}\n\n"
        + "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"no-json-mode\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":1,\"total_tokens\":4}}\n\n"
        + "data: [DONE]\n\n";

    private const string Masked = """{"error":{"message":"The upstream rejected the request (HTTP 400).","type":"invalid_request_error","param":null,"code":"upstream_rejected_request"}}""";
    private const string NamedRefusal = """{"error":{"message":"Unsupported parameter: 'response_format' is not supported with this model.","type":"invalid_request_error","param":"response_format","code":"unsupported_parameter"}}""";

    private const string Schema = """{"type":"object","properties":{"verdict":{"type":"string"}},"required":["verdict"]}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- a 400 that names nothing ----

    [Fact]
    public async Task A_masked_refusal_of_json_mode_is_answered_without_the_format_reported_and_remembered()
    {
        var server = new Server(body => body["response_format"] is not null ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);

        var first = await generator.GenerateMessageAsync(Request(OutputFormat.Json), Ct);
        var second = await generator.GenerateMessageAsync(Request(OutputFormat.Json), Ct);

        server.Bodies.Should().HaveCount(3, "only the first call pays the extra round trip");
        server.Bodies[0]["response_format"]!["type"]!.GetValue<string>().Should().Be("json_object", "the first try is the caller's request");
        server.Bodies[1].ContainsKey("response_format").Should().BeFalse();
        server.Bodies[2].ContainsKey("response_format").Should().BeFalse("the lesson holds for the next call to the model");
        foreach (var response in new[] { first, second })
        {
            var warning = response.Warnings.Should().ContainSingle().Which;
            warning.Code.Should().Be(MessageWarningCodes.ResponseFormatNotApplied);
            warning.Message.Should().Contain(Model).And.Contain("json_object");
        }
    }

    [Fact]
    public async Task A_model_that_refuses_only_the_format_keeps_its_temperature_on_the_next_call()
    {
        // The masked 400 outlives the request without sampling values: temperature was not the cause and is not remembered.
        var server = new Server(body => body["response_format"] is not null ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);

        var first = await generator.GenerateMessageAsync(Request(OutputFormat.Json, temperature: 0f), Ct);
        server.Bodies.Should().HaveCount(3);
        server.Bodies[1]["temperature"].Should().BeNull("a 400 that names nothing is answered by the sampling values first");
        server.Bodies[1]["response_format"].Should().NotBeNull();
        server.Bodies[2]["temperature"].Should().BeNull();
        server.Bodies[2].ContainsKey("response_format").Should().BeFalse();
        first.Warnings.Should().HaveCount(2, "the call reports everything it left out");
        first.Warnings!.Select(w => w.Code).Should().BeEquivalentTo(
            [MessageWarningCodes.SamplingParametersNotApplied, MessageWarningCodes.ResponseFormatNotApplied]);

        server.Bodies.Clear();
        var second = await generator.GenerateMessageAsync(Request(OutputFormat.Json, temperature: 0f), Ct);

        server.Bodies.Should().ContainSingle();
        server.Bodies[0]["temperature"]!.GetValue<float>().Should().Be(0f, "only the format's refusal was learned");
        server.Bodies[0].ContainsKey("response_format").Should().BeFalse();
        second.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.ResponseFormatNotApplied);
    }

    [Fact]
    public async Task A_model_that_refuses_both_is_answered_on_every_call_and_learns_both_in_two_calls()
    {
        var server = new Server(body => body["response_format"] is not null || body["temperature"] is not null ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);

        await generator.GenerateMessageAsync(Request(OutputFormat.Json, temperature: 0f), Ct);
        server.Bodies.Should().HaveCount(3);

        server.Bodies.Clear();
        await generator.GenerateMessageAsync(Request(OutputFormat.Json, temperature: 0f), Ct);
        server.Bodies.Should().HaveCount(2, "the format is known; temperature is found out again");
        server.Bodies[0].ContainsKey("response_format").Should().BeFalse();

        server.Bodies.Clear();
        var third = await generator.GenerateMessageAsync(Request(OutputFormat.Json, temperature: 0f), Ct);
        server.Bodies.Should().ContainSingle();
        third.Warnings.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_masked_400_that_the_resend_does_not_cure_teaches_nothing()
    {
        var server = new Server(_ => Refuse(Masked));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(OutputFormat.Json), Ct);
        await act.Should().ThrowAsync<ProviderHttpException>();
        await act.Should().ThrowAsync<ProviderHttpException>();

        server.Bodies.Should().HaveCount(4, "each call tries once more, and nothing was learned to skip the first try");
        server.Bodies[2]["response_format"].Should().NotBeNull("a resend that failed as well is no lesson");
    }

    [Theory]
    [InlineData("""{"error":{"message":"'max_tokens' is too large for this model.","type":"invalid_request_error"}}""")]
    [InlineData("""{"error":{"message":"Invalid schema for response_format 'output': 'verdict' is not valid.","type":"invalid_request_error","param":"response_format"}}""")]
    [InlineData("""{"error":{"message":"Invalid request.","type":"invalid_request_error","param":"messages"}}""")]
    public async Task A_400_that_names_something_else_is_not_sent_again(string body)
    {
        var server = new Server(_ => Refuse(body));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(OutputFormat.For(Schema)), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    // ---- a refusal by name ----

    [Fact]
    public async Task A_named_refusal_of_the_format_is_answered_without_it_and_a_temperature_the_server_takes_is_kept()
    {
        var server = new Server(body => body["response_format"] is not null ? Refuse(NamedRefusal) : Respond(Ok));
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(OutputFormat.For(Schema), temperature: 0.2f), Ct);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1].ContainsKey("response_format").Should().BeFalse();
        server.Bodies[1]["temperature"]!.GetValue<float>().Should().Be(0.2f, "a refusal that names the format is about the format");
        var warning = response.Warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.ResponseFormatNotApplied);
        warning.Message.Should().Contain("json_schema");
    }

    // ---- the key ----

    [Fact]
    public async Task What_was_learned_for_json_mode_does_not_change_a_call_with_a_schema()
    {
        var server = new Server(body => body["response_format"]?["type"]?.GetValue<string>() == "json_object" ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);
        await generator.GenerateMessageAsync(Request(OutputFormat.Json), Ct);
        server.Bodies.Clear();

        var response = await generator.GenerateMessageAsync(Request(OutputFormat.For(Schema)), Ct);

        server.Bodies.Should().ContainSingle();
        server.Bodies[0]["response_format"]!["type"]!.GetValue<string>().Should().Be("json_schema");
        response.Warnings.Should().BeNull();
    }

    [Fact]
    public async Task A_call_without_a_format_is_never_reported_after_a_refusal_was_learned()
    {
        var server = new Server(body => body["response_format"] is not null ? Refuse(Masked) : Respond(Ok));
        using var generator = Generator(server);
        await generator.GenerateMessageAsync(Request(OutputFormat.Json), Ct);

        var response = await generator.GenerateMessageAsync(Request(null), Ct);

        response.Warnings.Should().BeNull();
    }

    // ---- streaming ----

    [Fact]
    public async Task Streaming_a_masked_refusal_before_the_first_chunk_is_retried_without_the_format_and_the_done_frame_reports_it()
    {
        var server = new Server(body => body["response_format"] is not null ? Refuse(Masked) : Respond(Ok, OkStream));
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(OutputFormat.Json), Ct))
            frames.Add(frame);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1].ContainsKey("response_format").Should().BeFalse();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.ResponseFormatNotApplied);
    }

    // ---- helpers ----

    private static (HttpStatusCode, string, string) Refuse(string body) => (HttpStatusCode.BadRequest, body, "application/json");

    private static (HttpStatusCode, string, string) Respond(string json, string? sse = null) =>
        sse is null ? (HttpStatusCode.OK, json, "application/json") : (HttpStatusCode.OK, sse, "text/event-stream");

    private static ChatCompletionMessageGenerator Generator(Server server) => new(new OpenAIConfig
    {
        ApiKey = "test-key",
        BaseUrl = "https://format.invalid/v1",
        HttpClient = new HttpClient(server) { Timeout = Timeout.InfiniteTimeSpan },
    });

    private static MessageGenerationRequest Request(OutputFormat? format, float? temperature = null) => new()
    {
        Model = Model,
        Messages = [IronHive.Abstractions.Messages.Message.User("hi")],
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
