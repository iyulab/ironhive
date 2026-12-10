using System.Text.Json.Nodes;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Providers.GoogleAI;
using IronHive.Tests.Conventions.Providers;

namespace IronHive.Tests.Providers;

/// <summary>
/// A Gemini model that takes no sampling parameters (<see cref="GoogleAIModelCapabilities.SupportsSamplingParameters"/> false)
/// is sent none. When the caller set one, the response says that it was not applied - the value is no longer dropped without a
/// word - and a call that set none carries no warning.
/// </summary>
public class GoogleAISamplingParametersTests
{
    private const string Refusing = "gemini-3.8-flash";
    private const string Accepting = "gemini-3-pro";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static GoogleAIMessageGenerator Generator(GoogleAIConfig? config = null)
        => new(config ?? new GoogleAIConfig { ApiKey = "test-key" });

    private static MessageGenerationRequest Request(string model, float? temperature = null, float? topP = null, int? topK = null) => new()
    {
        Model = model,
        Temperature = temperature,
        TopP = topP,
        TopK = topK,
        Messages = [Message.User("Hi")],
    };

    [Theory]
    [InlineData(Refusing)]
    [InlineData("gemini-4-hydrogen")]
    public void On_a_model_that_takes_none_they_are_left_out_and_one_warning_names_them(string model)
    {
        var warnings = new List<MessageWarning>();

        var (_, config) = Generator().ToGoogleAIParams(Request(model, temperature: 0f, topP: 0.9f, topK: 40), warnings);

        config.Temperature.Should().BeNull();
        config.TopP.Should().BeNull();
        config.TopK.Should().BeNull();
        var warning = warnings.Should().ContainSingle().Which;
        warning.Code.Should().Be(MessageWarningCodes.SamplingParametersNotApplied);
        warning.Message.Should().Contain(model).And.Contain("temperature, top_p, top_k");
    }

    [Fact]
    public void The_warning_names_only_what_the_caller_set()
    {
        var warnings = new List<MessageWarning>();

        Generator().ToGoogleAIParams(Request(Refusing, topK: 40), warnings);

        var message = warnings.Should().ContainSingle().Which.Message;
        message.Should().Contain("top_k").And.NotContain("temperature").And.NotContain("top_p");
    }

    [Fact]
    public void On_a_model_that_takes_them_the_callers_values_are_sent_and_nothing_is_reported()
    {
        var warnings = new List<MessageWarning>();

        var (_, config) = Generator().ToGoogleAIParams(Request(Accepting, temperature: 0f, topP: 0.9f, topK: 40), warnings);

        config.Temperature.Should().Be(0f);
        config.TopP.Should().Be(0.9f);
        config.TopK.Should().Be(40);
        warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Refusing)]
    [InlineData(Accepting)]
    public void A_request_that_sets_no_sampling_value_reports_nothing(string model)
    {
        var warnings = new List<MessageWarning>();

        Generator().ToGoogleAIParams(Request(model), warnings);

        warnings.Should().BeEmpty("nothing was set, so nothing was lost");
    }

    [Fact]
    public void A_consumer_row_that_turns_the_fact_on_sends_the_values_and_reports_nothing()
    {
        var config = new GoogleAIConfig
        {
            ApiKey = "test-key",
            ModelCapabilities = new Dictionary<string, GoogleAIModelCapabilities>
            {
                [Refusing] = GoogleAIModelCapabilities.Resolve(Refusing) with { SupportsSamplingParameters = true },
            },
        };
        var warnings = new List<MessageWarning>();

        var (_, generated) = Generator(config).ToGoogleAIParams(Request(Refusing, temperature: 0.2f), warnings);

        generated.Temperature.Should().Be(0.2f);
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_model_that_takes_none_is_sent_none_and_both_paths_report_it()
    {
        var handler = new StubHttpHandler(Chunk, StubHttpHandler.SseData(Chunk));
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var generator = Generator(new GoogleAIConfig { ApiKey = "test-key", HttpClientFactory = () => httpClient });
        var request = Request(Refusing, temperature: 0f);

        var buffered = await generator.GenerateMessageAsync(request, Ct);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(request, Ct))
            frames.Add(frame);

        handler.Requests.Select(r => r.Streaming).Should().Equal([false, true], "the buffered call must be served JSON and the streaming call SSE");
        foreach (var (_, sent) in handler.Requests)
            (JsonNode.Parse(sent)!["generationConfig"]?["temperature"]).Should().BeNull();

        buffered.Warnings.Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings
            .Should().ContainSingle(w => w.Code == MessageWarningCodes.SamplingParametersNotApplied);
    }

    [Fact]
    public async Task A_call_that_sets_no_sampling_value_reports_nothing_on_either_path()
    {
        var handler = new StubHttpHandler(Chunk, StubHttpHandler.SseData(Chunk));
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var generator = Generator(new GoogleAIConfig { ApiKey = "test-key", HttpClientFactory = () => httpClient });
        var request = Request(Refusing);

        var buffered = await generator.GenerateMessageAsync(request, Ct);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(request, Ct))
            frames.Add(frame);

        buffered.Warnings.Should().BeNull();
        frames.OfType<StreamingMessageDoneResponse>().Single().Warnings.Should().BeNull();
    }

    // A recorded generateContent body; the stream is the same body as one data frame.
    private const string Chunk = """{"candidates":[{"content":{"parts":[{"text":"Hello"}],"role":"model"},"finishReason":"STOP","index":0}],"usageMetadata":{"promptTokenCount":11,"candidatesTokenCount":7,"totalTokenCount":18},"modelVersion":"gemini-3.8-flash","responseId":"resp_1"}""";
}
