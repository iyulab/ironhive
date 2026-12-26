using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Providers.Anthropic;
using IronHive.Providers.GoogleAI;
using IronHive.Providers.OpenAI;
using IronHive.Providers.OpenAI.Compatible.ChatCompletion;

namespace IronHive.Tests.Conventions.Providers;

/// <summary>
/// The provider × behaviour table of <c>docs/PROVIDERS.md</c>, derived rather than written: every cell is what the
/// generator did when it was served a vendor-shaped body, buffered and streamed. A cell that changes fails here until
/// the table says so.
/// </summary>
public class ProviderBehaviourTableTests
{
    private const string Begin = "<!-- behaviour-table:begin -->";
    private const string End = "<!-- behaviour-table:end -->";
    private const string Schema = """{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""";
    private const string Signature = "U0lHTkFUVVJF";

    [Fact]
    public async Task TheDocumentedTable_IsWhatTheGeneratorsDo()
    {
        var table = await BuildAsync();

        var doc = (await File.ReadAllTextAsync(DocPath(), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
        var start = doc.IndexOf(Begin, StringComparison.Ordinal);
        var end = doc.IndexOf(End, StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, "docs/PROVIDERS.md holds the table between the two markers");
        doc[(start + Begin.Length)..end].Trim().Should().Be(table, "docs/PROVIDERS.md must show this table:\n" + table);
    }

    private static async Task<string> BuildAsync()
    {
        Vendor[] vendors = [OpenAI, Anthropic, Google, Compatible];
        var rows = new List<(string Name, Func<Vendor, Task<string>> Probe)>
        {
            ("스트림 = 한 번에 받은 답 (텍스트 · 종료 사유 · 사용량)", StreamAgrees),
            ("스트림의 도구 인자", ToolArguments),
            ("`OutputFormat` 스키마를 싣는 자리", v => WireField(v, r => r.OutputFormat = OutputFormat.For(Schema), v.SchemaFields)),
            ("`OutputFormat.Json` 을 싣는 자리", v => WireField(v, r => r.OutputFormat = OutputFormat.Json, v.JsonModeFields)),
            ("`StopSequences` 를 싣는 자리", v => WireField(v, r => r.StopSequences = ["STOP-HERE"], v.StopFields)),
            ("모델의 거절", Refusal),
            ("사용량 세부", UsageDetail),
            ("추론을 `ThinkingMessageContent` 로", ReasoningKept),
            ("추론을 다음 요청에 되돌려 보냄", ReasoningReplayed),
            ("도구 호출에 붙은 추론 서명", ToolSignature),
            ("답의 글에 붙은 추론 서명", TextSignature),
            ("끝나지 않고 닫힌 스트림", CutStream),
        };

        var sb = new StringBuilder();
        sb.Append("| 동작 | ").AppendJoin(" | ", vendors.Select(v => v.Name)).Append(" |\n|---|").Insert(sb.Length, "---|", vendors.Length);
        foreach (var (name, probe) in rows)
        {
            sb.Append("\n| ").Append(name);
            foreach (var vendor in vendors)
                sb.Append(" | ").Append(await probe(vendor));
            sb.Append(" |");
        }
        return sb.ToString();
    }

    // ---- the probes: each returns the cell ----

    private static async Task<string> StreamAgrees(Vendor v)
    {
        var (buffered, frames, _) = await RunAsync(v, v.Text);
        var done = frames.OfType<StreamingMessageDoneResponse>().Single();
        TextOf(buffered).Should().Be("Hello world", "the fixture must carry text");
        return TextOf(frames) == TextOf(buffered) && done.DoneReason == buffered.DoneReason
            && done.TokenUsage!.TotalTokens == buffered.TokenUsage!.TotalTokens ? "예" : "아니오";
    }

    private static async Task<string> ToolArguments(Vendor v)
    {
        var (buffered, frames, _) = await RunAsync(v, v.Tool);
        buffered.DoneReason.Should().Be(MessageDoneReason.ToolCall);
        buffered.Message!.Content.OfType<ToolMessageContent>().Single().Name.Should().Be("get_weather");
        frames.OfType<StreamingMessageDoneResponse>().Single().DoneReason.Should().Be(MessageDoneReason.ToolCall);
        var pieces = frames.OfType<StreamingContentDeltaResponse>().Count(f => f.Delta is ToolDeltaContent);
        return pieces > 1 ? "조각으로" : "한 번에";
    }

    private static async Task<string> WireField(Vendor v, Action<MessageGenerationRequest> set, string[] candidates)
    {
        var (_, _, bodies) = await RunAsync(v, v.Text, set);
        var found = candidates.Where(c => bodies.All(b => b.Contains($"\"{c}\"", StringComparison.Ordinal))).ToList();
        if (found.Count > 0)
            return $"`{found[0]}`";
        return bodies.All(b => b.Contains("single JSON object", StringComparison.Ordinal)) ? "시스템 지시문"
            : "보내지 않음 — 클라이언트가 자른다";
    }

    private static async Task<string> Refusal(Vendor v)
    {
        var (buffered, frames, _) = await RunAsync(v, v.Refused);
        var done = frames.OfType<StreamingMessageDoneResponse>().Single();
        done.DoneReason.Should().Be(buffered.DoneReason, "both halves end a refusal alike");
        TextOf(frames).Should().Be(TextOf(buffered), "both halves carry the same words");
        return $"`{buffered.DoneReason}`" + (TextOf(buffered).Length > 0 ? " + 거절 문구" : string.Empty);
    }

    private static async Task<string> UsageDetail(Vendor v)
    {
        var (buffered, frames, _) = await RunAsync(v, v.Text);
        frames.OfType<StreamingMessageDoneResponse>().Single().TokenUsage.Should().BeEquivalentTo(buffered.TokenUsage);
        var u = buffered.TokenUsage!;
        return string.Join(" · ", new[]
        {
            u.CachedInputTokens is > 0 ? "캐시 읽기" : null,
            u.CacheWriteInputTokens is > 0 ? "캐시 쓰기" : null,
            u.CacheWritesByTtl is { Count: > 0 } ? "쓰기의 TTL" : null,
            u.ReasoningTokens is > 0 ? "추론" : null,
        }.Where(s => s is not null));
    }

    private static async Task<string> ReasoningKept(Vendor v)
    {
        var (buffered, frames, _) = await RunAsync(v, v.Reasoned);
        var thinking = buffered.Message!.Content.OfType<ThinkingMessageContent>().Single();
        thinking.Value.Should().Be("Because.");
        string.Concat(frames.Select(f => f switch
        {
            StreamingContentAddedResponse { Content: ThinkingMessageContent t } => t.Value,
            StreamingContentDeltaResponse { Delta: ThinkingDeltaContent d } => d.Data,
            _ => string.Empty,
        })).Should().Be("Because.", "the stream carries the same reasoning");
        return thinking.Signature is { Length: > 0 } ? "글 + 서명" : "글";
    }

    private static async Task<string> ReasoningReplayed(Vendor v)
    {
        // The answer the provider gave goes back as history, the way a conversation continues.
        var (buffered, _, _) = await RunAsync(v, v.Reasoned);
        var (_, _, bodies) = await RunAsync(v, v.Text, r => r.Messages = [Message.User("Hi"), buffered.Message!, Message.User("Go on")]);
        return bodies.All(b => b.Contains(Signature, StringComparison.Ordinal)) ? "서명과 함께"
            : bodies.All(b => b.Contains("Because.", StringComparison.Ordinal)) ? "글만" : "아니오";
    }

    private static async Task<string> ToolSignature(Vendor v)
    {
        var (buffered, frames, _) = await RunAsync(v, v.Tool);
        var signature = buffered.Message!.Content.OfType<ToolMessageContent>().Single().Signature;
        frames.OfType<StreamingContentAddedResponse>().Select(f => f.Content).OfType<ToolMessageContent>().Single()
            .Signature.Should().Be(signature, "both halves carry the same signature");
        if (string.IsNullOrEmpty(signature))
            return "붙이지 않음";
        var (_, _, bodies) = await RunAsync(v, v.Text, r => r.Messages = [Message.User("Hi"), buffered.Message!]);
        return bodies.All(b => b.Contains(signature, StringComparison.Ordinal)) ? "보관하고 되돌려 보냄" : "버림";
    }

    private static async Task<string> TextSignature(Vendor v)
    {
        var (buffered, frames, _) = await RunAsync(v, v.Text);
        var signature = buffered.Message!.Content.OfType<TextMessageContent>().Single().Signature;
        frames.OfType<StreamingContentUpdatedResponse>().Select(f => f.Updated).OfType<SignatureUpdatedContent>().SingleOrDefault()?
            .Signature.Should().Be(signature, "both halves carry the same signature");
        if (string.IsNullOrEmpty(signature))
            return "붙이지 않음";
        frames.OfType<StreamingContentUpdatedResponse>().Should().ContainSingle("the stream carries it too");
        var (_, _, bodies) = await RunAsync(v, v.Text, r => r.Messages = [Message.User("Hi"), buffered.Message!, Message.User("Go on")]);
        return bodies.All(b => b.Contains(signature, StringComparison.Ordinal)) ? "보관하고 되돌려 보냄" : "버림";
    }

    private static async Task<string> CutStream(Vendor v)
    {
        using var generator = v.Create(new StubHttpHandler("{}", v.CutSse));
        var act = async () =>
        {
            await foreach (var _ in generator.GenerateStreamingMessageAsync(Request(v), TestContext.Current.CancellationToken)) { }
        };
        await act.Should().ThrowAsync<ProviderResponseException>();
        return "`ProviderResponseException`";
    }

    // ---- running both halves ----

    private static MessageGenerationRequest Request(Vendor v) => new() { Model = v.Model, MaxTokens = 4096, Messages = [Message.User("Hi")] };

    private static async Task<(MessageResponse Buffered, List<StreamingMessageResponse> Frames, List<string> Bodies)> RunAsync(
        Vendor v, Recording recording, Action<MessageGenerationRequest>? set = null)
    {
        var handler = new StubHttpHandler(recording.Json, recording.Sse);
        using var generator = v.Create(handler);
        var request = Request(v);
        set?.Invoke(request);

        var buffered = await generator.GenerateMessageAsync(request, TestContext.Current.CancellationToken);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var frame in generator.GenerateStreamingMessageAsync(request, TestContext.Current.CancellationToken))
            frames.Add(frame);

        handler.Requests.Select(r => r.Streaming).Should().Equal([false, true]);
        return (buffered, frames, handler.Requests.Select(r => r.Body).ToList());
    }

    private static string TextOf(MessageResponse response)
        => string.Concat((response.Message?.Content ?? []).OfType<TextMessageContent>().Select(c => c.Value));

    private static string TextOf(IEnumerable<StreamingMessageResponse> frames) => string.Concat(frames.Select(f => f switch
    {
        StreamingContentAddedResponse { Content: TextMessageContent added } => added.Value,
        StreamingContentDeltaResponse { Delta: TextDeltaContent delta } => delta.Value,
        _ => string.Empty,
    }));

    private static string DocPath([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "..", "docs", "PROVIDERS.md"));

    private static HttpClient Client(HttpMessageHandler handler) => new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    // ---- the vendors and their bodies ----

    private sealed record Recording(string Json, string Sse);

    private sealed record Vendor(string Name, string Model, Func<HttpMessageHandler, IMessageGenerator> Create)
    {
        public required string[] SchemaFields { get; init; }
        public required string[] JsonModeFields { get; init; }
        public required string[] StopFields { get; init; }
        public required Recording Text { get; init; }
        public required Recording Tool { get; init; }
        public required Recording Refused { get; init; }
        public required Recording Reasoned { get; init; }
        public required string CutSse { get; init; }
    }

    private static readonly Vendor OpenAI = new("OpenAI (Responses)", "gpt-5.6",
        h => new OpenAIMessageGenerator(new OpenAIConfig { ApiKey = "k", HttpClient = Client(h) }))
    {
        SchemaFields = ["json_schema"],
        JsonModeFields = ["json_object"],
        StopFields = ["stop"],
        Text = Responses(OutputText("Hello world"),
            Part("output_text", "text"), Delta("response.output_text.delta", "Hello "), Delta("response.output_text.delta", "world")),
        Tool = Responses(OutputCall("{\\\"city\\\":\\\"Seoul\\\"}"),
            ("response.output_item.added", $$"""{"type":"response.output_item.added","sequence_number":1,"output_index":0,"item":{{OutputCall("")}}}"""),
            CallDelta("{\\\"city\\\":"), CallDelta("\\\"Seoul\\\"}")),
        Refused = Responses(
            """{"type":"message","id":"m1","status":"completed","role":"assistant","content":[{"type":"refusal","refusal":"I can't help with that."}]}""",
            Part("refusal", "refusal"), Delta("response.refusal.delta", "I can't "), Delta("response.refusal.delta", "help with that.")),
        Reasoned = Responses(
            $$"""{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"Because."}],"encrypted_content":"{{Signature}}"}""",
            ("response.output_item.added", """{"type":"response.output_item.added","sequence_number":1,"output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[]}}"""),
            ("response.reasoning_summary_text.delta", """{"type":"response.reasoning_summary_text.delta","sequence_number":2,"item_id":"rs_1","output_index":0,"summary_index":0,"delta":"Because."}""")),
        CutSse = StubHttpHandler.Sse(Part("output_text", "text"), Delta("response.output_text.delta", "Hel")),
    };

    private static readonly Vendor Anthropic = new("Anthropic", "claude-sonnet-4-5",
        h => new AnthropicMessageGenerator(new AnthropicConfig { ApiKey = "k", HttpClient = Client(h) }))
    {
        SchemaFields = ["output_config", "output_format"],
        JsonModeFields = ["output_config", "output_format"],
        StopFields = ["stop_sequences"],
        Text = Messages("""{"type":"text","text":"Hello world"}""", "end_turn", """{"type":"text","text":""}""",
            """{"type":"text_delta","text":"Hello "}""", """{"type":"text_delta","text":"world"}"""),
        Tool = Messages("""{"type":"tool_use","id":"t1","name":"get_weather","input":{"city":"Seoul"}}""", "tool_use",
            """{"type":"tool_use","id":"t1","name":"get_weather","input":{}}""",
            """{"type":"input_json_delta","partial_json":"{\"city\":"}""", """{"type":"input_json_delta","partial_json":"\"Seoul\"}"}"""),
        Refused = Messages("""{"type":"text","text":"I can't help with that."}""", "refusal", """{"type":"text","text":""}""",
            """{"type":"text_delta","text":"I can't help with that."}"""),
        Reasoned = Messages($$"""{"type":"thinking","thinking":"Because.","signature":"{{Signature}}"}""", "end_turn",
            """{"type":"thinking","thinking":"","signature":""}""",
            """{"type":"thinking_delta","thinking":"Because."}""", $$"""{"type":"signature_delta","signature":"{{Signature}}"}"""),
        CutSse = StubHttpHandler.Sse(
            ("message_start", $$"""{"type":"message_start","message":{{MessageJson("", "null")}}}"""),
            ("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
            ("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hel"}}""")),
    };

    private static readonly Vendor Google = new("Google AI", "gemini-2.5-flash",
        h => new GoogleAIMessageGenerator(new GoogleAIConfig { ApiKey = "k", HttpClientFactory = () => Client(h) }))
    {
        SchemaFields = ["responseJsonSchema", "responseSchema"],
        JsonModeFields = ["responseMimeType"],
        StopFields = ["stopSequences"],
        // Gemini signs the last part of an answer without a tool call; streamed, that part carries no text.
        Text = Gemini($$"""{"text":"Hello world","thoughtSignature":"{{Signature}}"}""",
            """{"text":"Hello "}""", """{"text":"world"}""", $$"""{"text":"","thoughtSignature":"{{Signature}}"}"""),
        Tool = Gemini(GeminiCall, GeminiCall),
        Refused = new(GeminiRefused, StubHttpHandler.SseData(GeminiRefused)),
        Reasoned = Gemini($$"""{"text":"Because.","thought":true,"thoughtSignature":"{{Signature}}"}""",
            $$"""{"text":"Because.","thought":true,"thoughtSignature":"{{Signature}}"}"""),
        CutSse = StubHttpHandler.SseData(GeminiJson("""{"text":"Hel"}""", null)),
    };

    private static readonly Vendor Compatible = new("OpenAI Compatible (Chat Completions)", "some-model",
        h => new ChatCompletionMessageGenerator(new OpenAIConfig { ApiKey = "k", BaseUrl = "https://compatible.invalid/v1", HttpClient = Client(h) }))
    {
        SchemaFields = ["response_format"],
        JsonModeFields = ["response_format"],
        StopFields = ["stop"],
        Text = Chat("""{"role":"assistant","content":"Hello world"}""", "stop", """{"content":"Hello "}""", """{"content":"world"}"""),
        Tool = Chat("""{"role":"assistant","content":null,"tool_calls":[{"id":"c1","type":"function","function":{"name":"get_weather","arguments":"{\"city\":\"Seoul\"}"}}]}""", "tool_calls",
            """{"tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"get_weather","arguments":"{\"city\":"}}]}""",
            """{"tool_calls":[{"index":0,"function":{"arguments":"\"Seoul\"}"}}]}"""),
        Refused = Chat("""{"role":"assistant","content":null,"refusal":"I can't help with that."}""", "stop",
            """{"role":"assistant","content":"","refusal":null}""", """{"refusal":"I can't "}""", """{"refusal":"help with that."}"""),
        Reasoned = Chat("""{"role":"assistant","content":"So.","reasoning_content":"Because."}""", "stop",
            """{"reasoning_content":"Because."}""", """{"content":"So."}"""),
        CutSse = StubHttpHandler.SseData(ChatChunk("""{"content":"Hel"}""", null)),
    };

    // OpenAI Responses
    private static string OutputText(string text)
        => $$"""{"type":"message","id":"m1","status":"completed","role":"assistant","content":[{"type":"output_text","text":"{{text}}","annotations":[]}]}""";

    private static string OutputCall(string arguments)
        => $$"""{"type":"function_call","id":"fc_1","call_id":"c1","name":"get_weather","arguments":"{{arguments}}","status":"completed"}""";

    private static (string, string) Part(string type, string field) => ("response.content_part.added",
        $$"""{"type":"response.content_part.added","sequence_number":1,"item_id":"m1","output_index":0,"content_index":0,"part":{"type":"{{type}}","{{field}}":""} }""");

    private static (string, string) Delta(string type, string text) => (type,
        $$"""{"type":"{{type}}","sequence_number":2,"item_id":"m1","output_index":0,"content_index":0,"delta":"{{text}}"}""");

    private static (string, string) CallDelta(string arguments) => ("response.function_call_arguments.delta",
        $$"""{"type":"response.function_call_arguments.delta","sequence_number":2,"item_id":"fc_1","output_index":0,"delta":"{{arguments}}"}""");

    private static Recording Responses(string item, params (string, string)[] events)
    {
        var json = $$$"""
            {"id":"resp_1","object":"response","created_at":1757635200,"status":"completed","error":null,"incomplete_details":null,"instructions":null,"max_output_tokens":null,"model":"gpt-5.6","output":[{{{item}}}],"parallel_tool_calls":true,"previous_response_id":null,"reasoning":{"effort":null,"summary":null},"store":false,"temperature":1.0,"text":{"format":{"type":"text"}},"tool_choice":"auto","tools":[],"top_p":1.0,"truncation":"disabled","usage":{"input_tokens":50,"input_tokens_details":{"cached_tokens":10,"cache_write_tokens":20},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":3},"total_tokens":55},"user":null,"metadata":{}}
            """;
        return new(json, StubHttpHandler.Sse([.. events,
            ("response.output_item.done", $$"""{"type":"response.output_item.done","sequence_number":8,"output_index":0,"item":{{item}}}"""),
            ("response.completed", $$"""{"type":"response.completed","sequence_number":9,"response":{{json}}}""")]));
    }

    // Anthropic Messages
    private const string AnthropicUsage = """{"input_tokens":10,"output_tokens":5,"cache_read_input_tokens":10,"cache_creation_input_tokens":30,"cache_creation":{"ephemeral_5m_input_tokens":10,"ephemeral_1h_input_tokens":20},"output_tokens_details":{"thinking_tokens":3}}""";

    private static string MessageJson(string content, string stopReason)
        => $$"""{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-4-5","content":[{{content}}],"stop_reason":{{stopReason}},"stop_sequence":null,"usage":{{AnthropicUsage}}}""";

    private static Recording Messages(string block, string stopReason, string opening, params string[] deltas)
        => new(MessageJson(block, $"\"{stopReason}\""), StubHttpHandler.Sse([
            ("message_start", $$"""{"type":"message_start","message":{{MessageJson("", "null")}}}"""),
            ("content_block_start", $$"""{"type":"content_block_start","index":0,"content_block":{{opening}}}"""),
            .. deltas.Select(d => ("content_block_delta", $$"""{"type":"content_block_delta","index":0,"delta":{{d}}}""")),
            ("content_block_stop", """{"type":"content_block_stop","index":0}"""),
            ("message_delta", $$"""{"type":"message_delta","delta":{"stop_reason":"{{stopReason}}","stop_sequence":null},"usage":{{AnthropicUsage}}}"""),
            ("message_stop", """{"type":"message_stop"}""")]));

    // Gemini
    private const string GeminiCall = $$"""{"functionCall":{"id":"f1","name":"get_weather","args":{"city":"Seoul"} },"thoughtSignature":"{{Signature}}"}""";

    private const string GeminiRefused = """{"promptFeedback":{"blockReason":"SAFETY"},"usageMetadata":{"promptTokenCount":5,"totalTokenCount":5},"modelVersion":"gemini-2.5-flash","responseId":"r1"}""";

    private static string GeminiJson(string part, string? finishReason)
        => $$"""{"candidates":[{"content":{"parts":[{{part}}],"role":"model"},"index":0{{(finishReason is null ? "" : $",\"finishReason\":\"{finishReason}\"")}}}],"usageMetadata":{"promptTokenCount":50,"cachedContentTokenCount":10,"candidatesTokenCount":2,"thoughtsTokenCount":3,"totalTokenCount":55},"modelVersion":"gemini-2.5-flash","responseId":"r1"}""";

    private static Recording Gemini(string part, params string[] streamed)
        => new(GeminiJson(part, "STOP"), StubHttpHandler.SseData(
            [.. streamed.Select((p, i) => GeminiJson(p, i == streamed.Length - 1 ? "STOP" : null))]));

    // Chat Completions
    private const string ChatUsage = """{"prompt_tokens":50,"completion_tokens":5,"total_tokens":55,"prompt_tokens_details":{"cached_tokens":10,"cache_write_tokens":20},"completion_tokens_details":{"reasoning_tokens":3}}""";

    private static string ChatChunk(string delta, string? finishReason)
        => $$"""{"id":"c1","object":"chat.completion.chunk","created":1757635200,"model":"some-model","choices":[{"index":0,"delta":{{delta}},"finish_reason":{{(finishReason is null ? "null" : $"\"{finishReason}\"")}}}]}""";

    private static Recording Chat(string message, string finishReason, params string[] deltas) => new(
        $$"""{"id":"c1","object":"chat.completion","created":1757635200,"model":"some-model","choices":[{"index":0,"message":{{message}},"finish_reason":"{{finishReason}}"}],"usage":{{ChatUsage}}}""",
        StubHttpHandler.SseData([.. deltas.Select(d => ChatChunk(d, null)), ChatChunk("{}", finishReason),
            $$"""{"id":"c1","object":"chat.completion.chunk","created":1757635200,"model":"some-model","choices":[],"usage":{{ChatUsage}}}""", "[DONE]"]));
}
