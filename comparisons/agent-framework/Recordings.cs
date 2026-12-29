// The vendor-shaped bodies of IronHive's ProviderBehaviourTableTests: both sides are served the same bytes. Added here: the *.done
// events OpenAI sends after the deltas (Microsoft.Extensions.AI reads a refusal from them) and SignedText.
internal static class Recordings
{
    public const string Schema = """{"type":"object","properties":{"city":{"type":"string"}},"required":["city"]}""";
    public const string Signature = "U0lHTkFUVVJF";

    public static Vendor[] All => [OpenAI, Anthropic, Google, Compatible];

    // ---- the vendors and their bodies ----

    public sealed record Recording(string Json, string Sse);

    public sealed record Vendor(string Name, string Model)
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

    public static readonly Vendor OpenAI = new("OpenAI (Responses)", "gpt-5.6")
    {
        SchemaFields = ["json_schema"],
        JsonModeFields = ["json_object"],
        StopFields = ["stop"],
        Text = Responses(OutputText("Hello world"),
            Part("output_text", "text"), Delta("response.output_text.delta", "Hello "), Delta("response.output_text.delta", "world"), Done("response.output_text.done", "text", "Hello world")),
        Tool = Responses(OutputCall("{\\\"city\\\":\\\"Seoul\\\"}"),
            ("response.output_item.added", $$"""{"type":"response.output_item.added","sequence_number":1,"output_index":0,"item":{{OutputCall("")}}}"""),
            CallDelta("{\\\"city\\\":"), CallDelta("\\\"Seoul\\\"}"), ("response.function_call_arguments.done", """{"type":"response.function_call_arguments.done","sequence_number":3,"item_id":"fc_1","output_index":0,"name":"get_weather","arguments":"{\"city\":\"Seoul\"}"}""")),
        Refused = Responses(
            """{"type":"message","id":"m1","status":"completed","role":"assistant","content":[{"type":"refusal","refusal":"I can't help with that."}]}""",
            Part("refusal", "refusal"), Delta("response.refusal.delta", "I can't "), Delta("response.refusal.delta", "help with that."), Done("response.refusal.done", "refusal", "I can't help with that.")),
        Reasoned = Responses(
            $$"""{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"Because."}],"encrypted_content":"{{Signature}}"}""",
            ("response.output_item.added", """{"type":"response.output_item.added","sequence_number":1,"output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[]}}"""),
            ("response.reasoning_summary_text.delta", """{"type":"response.reasoning_summary_text.delta","sequence_number":2,"item_id":"rs_1","output_index":0,"summary_index":0,"delta":"Because."}"""),
            ("response.reasoning_summary_text.done", """{"type":"response.reasoning_summary_text.done","sequence_number":3,"item_id":"rs_1","output_index":0,"summary_index":0,"text":"Because."}""")),
        CutSse = StubHttpHandler.Sse(Part("output_text", "text"), Delta("response.output_text.delta", "Hel")),
    };

    public static readonly Vendor Anthropic = new("Anthropic", "claude-sonnet-4-5")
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

    public static readonly Vendor Google = new("Google AI", "gemini-2.5-flash")
    {
        SchemaFields = ["responseJsonSchema", "responseSchema"],
        JsonModeFields = ["responseMimeType"],
        StopFields = ["stopSequences"],
        Text = Gemini("""{"text":"Hello world"}""", """{"text":"Hello "}""", """{"text":"world"}"""),
        Tool = Gemini(GeminiCall, GeminiCall),
        Refused = new(GeminiRefused, StubHttpHandler.SseData(GeminiRefused)),
        Reasoned = Gemini($$"""{"text":"Because.","thought":true,"thoughtSignature":"{{Signature}}"}""",
            $$"""{"text":"Because.","thought":true,"thoughtSignature":"{{Signature}}"}"""),
        CutSse = StubHttpHandler.SseData(GeminiJson("""{"text":"Hel"}""", null)),
    };

    public static readonly Vendor Compatible = new("OpenAI Compatible (Chat Completions)", "some-model")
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

    private static (string, string) Done(string type, string field, string text) => (type,
        $$"""{"type":"{{type}}","sequence_number":3,"item_id":"m1","output_index":0,"content_index":0,"{{field}}":"{{text}}"}""");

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

    /// <summary>Gemini signs the last part of an answer that calls no tool.</summary>
    public static readonly Recording SignedText = Gemini($$"""{"text":"Hello world","thoughtSignature":"{{Signature}}"}""",
        """{"text":"Hello "}""", $$"""{"text":"world","thoughtSignature":"{{Signature}}"}""");

    // Chat Completions
    private const string ChatUsage = """{"prompt_tokens":50,"completion_tokens":5,"total_tokens":55,"prompt_tokens_details":{"cached_tokens":10,"cache_write_tokens":20},"completion_tokens_details":{"reasoning_tokens":3}}""";

    private static string ChatChunk(string delta, string? finishReason)
        => $$"""{"id":"c1","object":"chat.completion.chunk","created":1757635200,"model":"some-model","choices":[{"index":0,"delta":{{delta}},"finish_reason":{{(finishReason is null ? "null" : $"\"{finishReason}\"")}}}]}""";

    private static Recording Chat(string message, string finishReason, params string[] deltas) => new(
        $$"""{"id":"c1","object":"chat.completion","created":1757635200,"model":"some-model","choices":[{"index":0,"message":{{message}},"finish_reason":"{{finishReason}}"}],"usage":{{ChatUsage}}}""",
        StubHttpHandler.SseData([.. deltas.Select(d => ChatChunk(d, null)), ChatChunk("{}", finishReason),
            $$"""{"id":"c1","object":"chat.completion.chunk","created":1757635200,"model":"some-model","choices":[],"usage":{{ChatUsage}}}""", "[DONE]"]));
}
