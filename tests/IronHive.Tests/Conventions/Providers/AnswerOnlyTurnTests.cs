using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;
using IronHive.Core.Tools;
using IronHive.Providers.OpenAI;
using IronHive.Providers.OpenAI.Compatible.ChatCompletion;

namespace IronHive.Tests.Conventions.Providers;

/// <summary>
/// A request that may not call tools (<see cref="ToolChoice.None"/>: an agent loop's «answer now» round) carries no tool
/// definitions, and the earlier tool calls of its history reach the model as a record - no call syntax, no tool role. Shown
/// its calls in the template's own syntax, or a declared catalog, a local model can decide to call again; the server's call
/// parser is off under "none", so the call would arrive as answer text.
/// </summary>
public class AnswerOnlyTurnTests
{
    private const string Notice = "[Tool result budget exhausted. Do not call more tools; answer with the results you already have.]";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ToolMessageContent Call(string id, string name, string input, ToolOutput output) =>
        new() { Id = id, Name = name, Input = input, Output = output, IsApproved = true };

    private static MessageGenerationRequest Request(ToolChoice? choice, params Message[] messages) => new()
    {
        Model = "local-model",
        Messages = messages,
        Tools = new ToolCollection([new Stub("func_query_sales"), new Stub("func_query_inventory")]),
        ToolChoice = choice,
    };

    private static Message[] TwoRounds() =>
    [
        Message.User("Compare sales and check inventory."),
        Message.Assistant(Call("call_0", "func_query_sales", """{"days":30}""", ToolOutput.Success("total=1200 units"))),
        Message.Assistant(
            new TextMessageContent { Value = "Now the inventory." },
            Call("call_1", "func_query_inventory", """{"sku":"A-1"}""",
                ToolOutput.Success([new TextMessageContent { Value = "error: timed out" }, new TextMessageContent { Value = Notice }]))),
    ];

    private static readonly System.Text.Json.JsonSerializerOptions PayloadOptions =
        new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static JsonObject Body(MessageGenerationRequest request, bool carryImages = false) =>
        JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(
            ChatCompletionMessageGenerator.BuildRequest(request, carryImageToolResults: carryImages), PayloadOptions))!.AsObject();

    private static string Text(JsonNode? message) => message!["content"] switch
    {
        JsonValue v => v.GetValue<string>(),
        JsonArray parts => string.Concat(parts.Where(p => p!["type"]!.GetValue<string>() == "text").Select(p => p!["text"]!.GetValue<string>())),
        _ => string.Empty,
    };

    [Fact]
    public void The_answer_now_round_sends_the_earlier_calls_as_a_record_with_no_definitions_and_alternating_roles()
    {
        var body = Body(Request(ToolChoice.None, TwoRounds()));

        body.ContainsKey("tools").Should().BeFalse();
        body["tool_choice"]!.GetValue<string>().Should().Be("none");
        var messages = body["messages"]!.AsArray();
        messages.Select(m => m!["role"]!.GetValue<string>()).Should().Equal("user", "assistant", "user");
        messages.Should().OnlyContain(m => m!["tool_calls"] == null);

        var first = Text(messages[0]);
        first.Should().StartWith("Compare sales and check inventory.");
        first.Should().Contain("[Result of the tool func_query_sales run with {\"days\":30}]\ntotal=1200 units");
        Text(messages[1]).Should().Be("Now the inventory.");
        Text(messages[2]).Should().Contain("[Result of the tool func_query_inventory run with {\"sku\":\"A-1\"}]\nerror: timed out")
            .And.Contain(Notice, "the reason tools were withdrawn stays with the result it was attached to");
    }

    [Fact]
    public void Every_other_tool_choice_keeps_the_calls_the_tool_messages_and_the_definitions()
    {
        foreach (var choice in new ToolChoice?[] { null, ToolChoice.Auto, ToolChoice.Required })
        {
            var body = Body(Request(choice, TwoRounds()));

            body["tools"]!.AsArray().Should().HaveCount(2);
            var messages = body["messages"]!.AsArray();
            messages.Select(m => m!["role"]!.GetValue<string>()).Should().Equal("user", "assistant", "tool", "assistant", "tool");
            messages[1]!["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>().Should().Be("func_query_sales");
        }
    }

    [Fact]
    public void A_carried_image_stays_in_the_records_user_message_and_without_carrying_it_is_named_not_sent()
    {
        var chart = Call("call_0", "func_chart", "{}", ToolOutput.Success(
            [new TextMessageContent { Value = "here" }, new ImageMessageContent { Format = ImageFormat.Png, Base64 = "AAAA" }]));
        var request = Request(ToolChoice.None, Message.User("chart?"), Message.Assistant(chart));

        var carried = Body(request, carryImages: true)["messages"]!.AsArray();
        carried.Should().ContainSingle("one user message: the question, the record and its image");
        var parts = carried[0]!["content"]!.AsArray();
        parts.Should().Contain(p => p!["type"]!.GetValue<string>() == "image_url");
        Text(carried[0]).Should().Contain("[Result of the tool func_chart run with {}]\nhere");

        var named = Body(request)["messages"]!.AsArray();
        named.Should().ContainSingle();
        named[0]!["content"]!.AsArray().Should().OnlyContain(p => p!["type"]!.GetValue<string>() == "text");
        Text(named[0]).Should().Contain("unsupported content omitted");
    }

    [Fact]
    public void An_answer_now_round_with_no_call_in_its_history_is_sent_as_before()
    {
        var body = Body(Request(ToolChoice.None, Message.User("hi")));

        body.ContainsKey("tools").Should().BeFalse();
        body["tool_choice"]!.GetValue<string>().Should().Be("none");
        Text(body["messages"]![0]).Should().Be("hi");
    }

    [Fact]
    public async Task A_streamed_answer_now_round_goes_out_as_a_record()
    {
        var handler = new Capture();
        using var generator = new ChatCompletionMessageGenerator(new OpenAIConfig
        {
            ApiKey = "k",
            BaseUrl = "https://answer-only.invalid/v1",
            HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
        });

        await foreach (var _ in generator.GenerateStreamingMessageAsync(Request(ToolChoice.None, TwoRounds()), Ct))
        {
        }

        var body = handler.Body!;
        body.ContainsKey("tools").Should().BeFalse();
        body["messages"]!.AsArray().Should().OnlyContain(m => m!["role"]!.GetValue<string>() != "tool" && m["tool_calls"] == null);
        Text(body["messages"]![0]).Should().Contain("[Result of the tool func_query_sales");
    }

    private sealed class Capture : HttpMessageHandler
    {
        public JsonObject? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            const string stream =
                "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"local-model\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n"
                + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class Stub(string name) : ITool
    {
        public string UniqueName => name;
        public string? Description => "stub";
        public object? Parameters => null;
        public bool RequiresApproval => false;
        public Task<ToolOutput> InvokeAsync(ToolInput input, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
