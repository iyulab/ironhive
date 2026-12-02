using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Tools;
using IronHive.Core.Tools;
using IronHive.Providers.OpenAI;
using IronHive.Providers.OpenAI.Compatible.ChatCompletion;
using NSubstitute;

namespace IronHive.Tests.Conventions.Providers;

/// <summary>
/// A Chat Completions server may answer 400 to the shape of <c>reasoning_effort</c>: it takes no such parameter at all, or its
/// model reasons by default and refuses a tool-carrying call unless reasoning is off. The adapter sends the request once more in
/// the shape the server asked for and remembers it for that endpoint and model - a caller no longer wraps the client for it.
/// </summary>
public class ReasoningEffortNegotiationTests
{
    private const string Model = "reasoner";
    private const string Ok = """{"id":"c1","object":"chat.completion","created":1,"model":"reasoner","choices":[{"index":0,"message":{"role":"assistant","content":"done"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}""";

    private const string OkStream =
        "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"reasoner\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"done\"},\"finish_reason\":null}]}\n\n"
        + "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"reasoner\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":1,\"total_tokens\":4}}\n\n"
        + "data: [DONE]\n\n";

    private const string UnsupportedParameter = """{"error":{"message":"Unsupported parameter: 'reasoning_effort'","type":"invalid_request_error","param":"reasoning_effort","code":"unsupported_parameter"}}""";

    private const string ToolsNeedReasoningOff = """{"error":{"message":"Function tools with reasoning effort are not supported for this model in /v1/chat/completions. Please use /v1/responses instead, or set reasoning effort to none.","type":"invalid_request_error","param":null,"code":null}}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- the server takes no reasoning_effort ----

    [Fact]
    public async Task A_server_that_takes_no_reasoning_effort_is_sent_the_request_again_without_it()
    {
        var server = new Server(body => body["reasoning_effort"] is not null ? Refuse(UnsupportedParameter) : Respond(Ok));
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.None), Ct);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[0]["reasoning_effort"]!.GetValue<string>().Should().Be("none", "the first try is the caller's request");
        server.Bodies[1]["reasoning_effort"].Should().BeNull();
        response.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.ReasoningEffortAdapted);
    }

    [Fact]
    public async Task What_the_server_refused_is_remembered_so_the_next_call_is_one_request_with_no_warning()
    {
        var server = new Server(body => body["reasoning_effort"] is not null ? Refuse(UnsupportedParameter) : Respond(Ok));
        using var generator = Generator(server);
        await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.None), Ct);
        server.Bodies.Clear();

        var second = await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.High), Ct);

        server.Bodies.Should().ContainSingle().Which["reasoning_effort"].Should().BeNull();
        second.Warnings.Should().BeNull("the lesson was reported by the call that learned it");
    }

    [Fact]
    public async Task Streaming_a_refusal_before_the_first_chunk_is_retried_without_the_parameter()
    {
        var server = new Server(body => body["reasoning_effort"] is not null ? Refuse(UnsupportedParameter) : Respond(Ok, OkStream));
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(effort: MessageThinkingEffort.None), Ct))
            frames.Add(frame);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1]["reasoning_effort"].Should().BeNull();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.ReasoningEffortAdapted);
    }

    // ---- a reasoning model refuses tools unless reasoning is off ----

    [Fact]
    public async Task A_call_with_tools_that_the_server_refuses_is_sent_again_with_reasoning_effort_none()
    {
        var server = ToolsRefusingServer();
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(withTools: true), Ct);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[0]["reasoning_effort"].Should().BeNull("the caller sent no reasoning field");
        server.Bodies[1]["reasoning_effort"]!.GetValue<string>().Should().Be("none");
        response.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.ReasoningEffortAdapted);
    }

    [Fact]
    public async Task After_that_calls_with_tools_go_out_with_none_and_calls_without_tools_keep_the_callers_reasoning()
    {
        var server = ToolsRefusingServer();
        using var generator = Generator(server);
        await generator.GenerateMessageAsync(Request(withTools: true), Ct);
        server.Bodies.Clear();

        await generator.GenerateMessageAsync(Request(withTools: true), Ct);
        await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.High), Ct);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[0]["reasoning_effort"]!.GetValue<string>().Should().Be("none", "a tool call no longer pays the refusal");
        server.Bodies[1]["reasoning_effort"]!.GetValue<string>().Should().Be("high", "a call without tools keeps the caller's reasoning");
    }

    [Fact]
    public async Task Streaming_a_tool_call_refused_before_the_first_chunk_is_retried_with_none()
    {
        var server = new Server(body => HasTools(body) && body["reasoning_effort"]?.GetValue<string>() != "none" ? Refuse(ToolsNeedReasoningOff) : Respond(Ok, OkStream));
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(withTools: true), Ct))
            frames.Add(frame);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1]["reasoning_effort"]!.GetValue<string>().Should().Be("none");
        frames.OfType<StreamingMessageDoneResponse>().Should().ContainSingle();
    }

    // ---- the server refuses the value and lists the ones it takes ----

    private const string NoneNotSupported = """{"error":{"message":"Unsupported value: 'reasoning_effort' does not support 'none' with this model. Supported values are: 'low', 'medium', and 'high'.","type":"invalid_request_error","param":"reasoning_effort","code":"unsupported_value"}}""";

    // A server that takes only the listed values and refuses any other, naming them as the server of the report does.
    private static Server TakingOnly(string listed, params string[] taken) =>
        new(body => body["reasoning_effort"] is { } value && !taken.Contains(value.GetValue<string>()) ? Refuse(listed) : Respond(Ok));

    private static string ValueRefusal(string takes) =>
        "{\"error\":{\"message\":\"Unsupported value: 'reasoning_effort' is not supported for this model. Supported values are: " + takes + ".\",\"type\":\"invalid_request_error\",\"param\":\"reasoning_effort\",\"code\":\"unsupported_value\"}}";

    [Fact]
    public async Task A_refused_none_is_sent_again_with_the_lowest_value_the_server_takes()
    {
        var server = TakingOnly(NoneNotSupported, "low", "medium", "high");
        using var generator = Generator(server);

        var response = await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.None), Ct);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[0]["reasoning_effort"]!.GetValue<string>().Should().Be("none", "the first try is the caller's request");
        server.Bodies[1]["reasoning_effort"]!.GetValue<string>().Should().Be("low");
        response.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.ReasoningEffortAdapted);
    }

    [Fact]
    public async Task The_value_the_server_took_instead_is_remembered_and_other_values_are_left_alone()
    {
        var server = TakingOnly(NoneNotSupported, "low", "medium", "high");
        using var generator = Generator(server);
        await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.None), Ct);
        server.Bodies.Clear();

        var again = await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.None), Ct);
        var other = await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.High), Ct);

        server.Bodies.Select(b => b["reasoning_effort"]?.GetValue<string>()).Should().Equal(
            ["low", "high"],
            "a call that asks for none no longer pays the refusal, and a value the server takes is the caller's");
        again.Warnings.Should().BeNull("the lesson was reported by the call that learned it");
        other.Warnings.Should().BeNull();
    }

    [Theory]
    [InlineData(MessageThinkingEffort.Minimal, "low")] // below the list: the lowest
    [InlineData(MessageThinkingEffort.XHigh, "high")] // above the list: the highest
    public async Task A_value_outside_the_list_is_moved_to_the_end_of_the_list_it_is_nearest_to(MessageThinkingEffort asked, string expected)
    {
        var server = TakingOnly(ValueRefusal("'low', 'medium', 'high'"), "low", "medium", "high");
        using var generator = Generator(server);

        await generator.GenerateMessageAsync(Request(effort: asked), Ct);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1]["reasoning_effort"]!.GetValue<string>().Should().Be(expected);
    }

    [Fact]
    public async Task A_value_between_two_listed_ones_goes_to_the_lower_when_both_are_as_near()
    {
        var server = TakingOnly(ValueRefusal("'low', 'high'"), "low", "high");
        using var generator = Generator(server);

        await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.Medium), Ct);

        server.Bodies[1]["reasoning_effort"]!.GetValue<string>().Should().Be("low");
    }

    [Fact]
    public async Task A_list_in_double_quotes_inside_the_JSON_body_is_read()
    {
        var server = TakingOnly(ValueRefusal("\\\"medium\\\", \\\"high\\\""), "medium", "high");
        using var generator = Generator(server);

        await generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.None), Ct);

        server.Bodies[1]["reasoning_effort"]!.GetValue<string>().Should().Be("medium");
    }

    [Fact]
    public async Task Streaming_a_refused_value_before_the_first_chunk_is_retried_with_the_nearest_listed_one()
    {
        var server = new Server(body => body["reasoning_effort"]?.GetValue<string>() == "none" ? Refuse(NoneNotSupported) : Respond(Ok, OkStream));
        using var generator = Generator(server);

        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(Request(effort: MessageThinkingEffort.None), Ct))
            frames.Add(frame);

        server.Bodies.Should().HaveCount(2);
        server.Bodies[1]["reasoning_effort"]!.GetValue<string>().Should().Be("low");
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.ReasoningEffortAdapted);
    }

    [Fact]
    public async Task A_list_that_names_no_effort_level_is_not_answered()
    {
        var server = new Server(_ => Refuse(ValueRefusal("'auto', 'default'")));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.None), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refusal_of_a_value_that_is_in_its_own_list_is_not_retried()
    {
        // The request already asks for a listed value: a second try would fail the same way.
        var server = new Server(_ => Refuse(ValueRefusal("'low', 'medium'")));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.Low), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task Only_one_more_try_is_made_when_the_server_still_refuses_the_nearest_value()
    {
        var server = new Server(_ => Refuse(NoneNotSupported));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.None), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().HaveCount(2);
    }

    // ---- what is not negotiated ----

    [Fact]
    public async Task A_400_that_is_about_something_else_is_not_retried()
    {
        var server = new Server(_ => Refuse("""{"error":{"message":"Invalid value for 'temperature'","type":"invalid_request_error"}}"""));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.Low), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refused_value_with_no_readable_list_is_not_answered_by_dropping_the_parameter()
    {
        // A refused value is not a refused parameter: running the model at its default effort instead would not be the effort the
        // caller asked for. With no list of the values the server takes, there is nothing to move to, so the 400 surfaces.
        var server = new Server(_ => Refuse("""{"error":{"message":"Unsupported value: 'xhigh' is not supported for reasoning_effort with this model.","type":"invalid_request_error","param":"reasoning_effort","code":"unsupported_value"}}"""));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.XHigh), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().ContainSingle();
    }

    [Fact]
    public async Task Only_one_more_try_is_made_when_the_server_still_refuses()
    {
        var server = new Server(_ => Refuse(UnsupportedParameter));
        using var generator = Generator(server);

        var act = () => generator.GenerateMessageAsync(Request(effort: MessageThinkingEffort.Low), Ct);

        await act.Should().ThrowAsync<ProviderHttpException>();
        server.Bodies.Should().HaveCount(2);
    }

    // ---- helpers ----

    private static Server ToolsRefusingServer() =>
        new(body => HasTools(body) && body["reasoning_effort"]?.GetValue<string>() != "none" ? Refuse(ToolsNeedReasoningOff) : Respond(Ok));

    private static bool HasTools(JsonObject body) => body["tools"] is JsonArray { Count: > 0 };

    private static (HttpStatusCode, string, string) Refuse(string body) => (HttpStatusCode.BadRequest, body, "application/json");

    private static (HttpStatusCode, string, string) Respond(string json, string? sse = null) =>
        sse is null ? (HttpStatusCode.OK, json, "application/json") : (HttpStatusCode.OK, sse, "text/event-stream");

    private static ChatCompletionMessageGenerator Generator(Server server) => new(new OpenAIConfig
    {
        ApiKey = "test-key",
        BaseUrl = "https://reasoner.invalid/v1",
        HttpClient = new HttpClient(server) { Timeout = Timeout.InfiniteTimeSpan },
    });

    private static MessageGenerationRequest Request(MessageThinkingEffort? effort = null, bool withTools = false)
    {
        var request = new MessageGenerationRequest { Model = Model, Messages = [IronHive.Abstractions.Messages.Message.User("hi")], ThinkingEffort = effort };
        if (withTools)
        {
            var tool = Substitute.For<ITool>();
            tool.UniqueName.Returns("read_file");
            tool.Description.Returns("d");
            tool.Parameters.Returns(null);
            tool.RequiresApproval.Returns(false);
            request.Tools = new ToolCollection([tool]);
        }

        return request;
    }

    /// <summary>A server that answers each request body with a scripted status and body, and keeps the bodies it was sent.</summary>
    private sealed class Server(Func<JsonObject, (HttpStatusCode Status, string Body, string ContentType)> answer) : HttpMessageHandler
    {
        public List<JsonObject> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var text = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
            var body = JsonNode.Parse(text)!.AsObject();
            Bodies.Add(body);
            var (status, content, contentType) = answer(body);
            return new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, contentType) };
        }
    }
}
