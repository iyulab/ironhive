using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace IronHive.Providers.OpenAI.Compatible.ChatCompletion;

/// <summary>
/// Base class for Chat Completions request/response payloads that support an <see cref="ExtraBody"/> escape
/// hatch. Requires <see cref="ExtraBodyJsonConverterFactory"/> to be registered on the
/// <c>JsonSerializerOptions</c> used to (de)serialize the payload.
/// </summary>
internal abstract class ChatCompletionPayloadBase
{
    /// <summary>
    /// On write, deep-merged into the root JSON (vendor extensions such as vLLM's <c>thinking_token_budget</c>).
    /// On read, collects properties the typed model does not recognize (e.g. <c>reasoning_content</c> emitted
    /// by Ollama/vLLM-style reasoning models), preserving their original nested position (e.g.
    /// <c>choices[0].message.reasoning_content</c>).
    /// </summary>
    [JsonIgnore]
    public JsonObject? ExtraBody { get; set; }
}

/// <summary>
/// Serializes lowercase via the snake_case <c>JsonStringEnumConverter</c> registered on the client's
/// JSON options (e.g. <see cref="Xhigh"/> → <c>"xhigh"</c>).
/// </summary>
internal enum ChatReasoningEffort
{
    None,
    Minimal,
    Low,
    Medium,
    High,
    Xhigh
}

internal enum ChatFinishReason
{
    Stop,
    Length,
    ContentFilter,
    ToolCalls
}

internal class ChatTokenUsage
{
    [JsonPropertyName("completion_tokens")]
    public int CompletionTokens { get; set; }

    [JsonPropertyName("prompt_tokens")]
    public int PromptTokens { get; set; }

    [JsonPropertyName("total_tokens")]
    public int TotalTokens { get; set; }

    [JsonPropertyName("prompt_tokens_details")]
    public ChatPromptTokensDetails? PromptTokensDetails { get; set; }

    [JsonPropertyName("completion_tokens_details")]
    public ChatCompletionTokensDetails? CompletionTokensDetails { get; set; }
}

internal class ChatPromptTokensDetails
{
    /// <summary>Of <c>prompt_tokens</c>, how many were read from the server's prompt cache.</summary>
    [JsonPropertyName("cached_tokens")]
    public int? CachedTokens { get; set; }

    /// <summary>Of <c>prompt_tokens</c>, how many this request wrote to the server's prompt cache.</summary>
    [JsonPropertyName("cache_write_tokens")]
    public int? CacheWriteTokens { get; set; }
}

internal class ChatCompletionTokensDetails
{
    /// <summary>Of <c>completion_tokens</c>, how many the model spent reasoning.</summary>
    [JsonPropertyName("reasoning_tokens")]
    public int? ReasoningTokens { get; set; }
}

/// <summary>
/// Only the <c>json_schema</c> variant is modeled — the only one this provider ever requests. <c>strict</c>
/// is always sent as <c>false</c>: OpenAI's strict-mode constraints (all properties required,
/// <c>additionalProperties: false</c>) are not honored consistently across compatible servers.
/// </summary>
internal class ChatResponseFormat
{
    private ChatResponseFormat(string type, JsonSchemaFormat? jsonSchema)
    {
        Type = type;
        JsonSchema = jsonSchema;
    }

    /// <summary>스키마 없는 JSON 모드(<c>{"type":"json_object"}</c>).</summary>
    public static ChatResponseFormat JsonObject() => new("json_object", null);

    /// <summary>스키마로 구속하는 구조화 출력(<c>{"type":"json_schema", ...}</c>).</summary>
    public static ChatResponseFormat ForJsonSchema(JsonSchemaFormat jsonSchema) => new("json_schema", jsonSchema);

    [JsonPropertyName("type")]
    public string Type { get; }

    [JsonPropertyName("json_schema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonSchemaFormat? JsonSchema { get; }

    /// <summary>The <c>json_schema</c> part of a response format: the schema's name and the JSON Schema the reply has to follow.</summary>
    public class JsonSchemaFormat
    {
        [JsonPropertyName("name")]
        public required string Name { get; set; }

        [JsonPropertyName("schema")]
        public object? Schema { get; set; }

        [JsonPropertyName("strict")]
        public bool? Strict { get; set; }
    }
}

/// <summary>Only the <c>function</c> tool type is modeled — the only one this provider ever declares.</summary>
internal class ChatTool
{
    [JsonPropertyName("type")]
    public string Type { get; } = "function";

    [JsonPropertyName("function")]
    public required FunctionSchema Function { get; set; }

    /// <summary>A tool the model may call: its name, a description and the JSON Schema of its parameters.</summary>
    public class FunctionSchema
    {
        [JsonPropertyName("name")]
        public required string Name { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("parameters")]
        public object? Parameters { get; set; }

        /// <summary>Always false — strict function-parameter enforcement is not honored consistently
        /// across compatible servers.</summary>
        [JsonPropertyName("strict")]
        public bool Strict { get; } = false;
    }
}

/// <summary>
/// A tool call, used both when parsing a non-streaming response message and when replaying assistant tool-call
/// history in a request. Only <c>function</c> calls are modeled. <see cref="Type"/> must serialize on the
/// request side too — compatible servers reject assistant tool-call history that omits it.
/// </summary>
internal class ChatToolCall
{
    [JsonPropertyName("type")]
    public string Type { get; } = "function";

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("function")]
    public FunctionCall? Function { get; set; }

    /// <summary>A tool call the model made: the tool's name and its arguments as a JSON string.</summary>
    public class FunctionCall
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; set; }
    }
}

/// <summary>An incremental tool-call fragment on a streaming delta, keyed by <see cref="Index"/> since a
/// single chunk's arguments arrive split across many chunks.</summary>
internal class ChatToolCallDelta
{
    [JsonPropertyName("index")]
    public int? Index { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("function")]
    public FunctionCallDelta? Function { get; set; }

    /// <summary>A fragment of a tool call on a streaming delta: the name arrives once, the arguments in pieces.</summary>
    public class FunctionCallDelta
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; set; }
    }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextChatMessageContent), "text")]
[JsonDerivedType(typeof(ImageChatMessageContent), "image_url")]
[JsonDerivedType(typeof(AudioChatMessageContent), "input_audio")]
internal abstract class ChatMessageContent
{ }

internal class TextChatMessageContent : ChatMessageContent
{
    [JsonPropertyName("text")]
    public required string Text { get; set; }
}

internal class ImageChatMessageContent : ChatMessageContent
{
    [JsonPropertyName("image_url")]
    public required ImageSource ImageUrl { get; set; }

    /// <summary>Where an image content part reads its image from: a URL or a base64 data URL, and an optional detail level.</summary>
    public class ImageSource
    {
        /// <summary>Either a URL of the image or the base64-encoded data URL.</summary>
        [JsonPropertyName("url")]
        public required string Url { get; set; }

        [JsonPropertyName("detail")]
        public string? Detail { get; set; }
    }
}

internal class AudioChatMessageContent : ChatMessageContent
{
    [JsonPropertyName("input_audio")]
    public required AudioSource InputAudio { get; set; }

    /// <summary>The audio of an input-audio content part: base64 data and its format.</summary>
    public class AudioSource
    {
        /// <summary>Base64-encoded audio data.</summary>
        [JsonPropertyName("data")]
        public required string Data { get; set; }

        /// <summary>Either <c>"wav"</c> or <c>"mp3"</c> — the only formats the Chat Completions
        /// <c>input_audio</c> content part accepts.</summary>
        [JsonPropertyName("format")]
        public required string Format { get; set; }
    }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "role")]
[JsonDerivedType(typeof(SystemChatMessage), "system")]
[JsonDerivedType(typeof(UserChatMessage), "user")]
[JsonDerivedType(typeof(AssistantChatMessage), "assistant")]
[JsonDerivedType(typeof(ToolChatMessage), "tool")]
internal abstract class ChatMessage
{ }

internal class SystemChatMessage : ChatMessage
{
    [JsonPropertyName("content")]
    public required string Content { get; set; }
}

internal class UserChatMessage : ChatMessage
{
    [JsonPropertyName("content")]
    [JsonConverter(typeof(ChatMessageContentJsonConverter))]
    public ICollection<ChatMessageContent> Content { get; set; } = new List<ChatMessageContent>();
}

internal class AssistantChatMessage : ChatMessage
{
    /// <summary>Required alongside <see cref="ToolCalls"/> by some compatible servers even when empty.</summary>
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("tool_calls")]
    public ICollection<ChatToolCall>? ToolCalls { get; set; }
}

/// <summary>The result message of a tool call.</summary>
internal class ToolChatMessage : ChatMessage
{
    [JsonPropertyName("tool_call_id")]
    public required string ToolCallId { get; set; }

    [JsonPropertyName("content")]
    public required string Content { get; set; }
}

internal class ChatChoiceMessage
{
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    /// <summary>What the model said instead of an answer when it declined; <c>content</c> is null then.</summary>
    [JsonPropertyName("refusal")]
    public string? Refusal { get; set; }

    [JsonPropertyName("tool_calls")]
    public ICollection<ChatToolCall>? ToolCalls { get; set; }
}

internal class ChatChoiceMessageDelta
{
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    /// <summary>The streamed part of <see cref="ChatChoiceMessage.Refusal"/>.</summary>
    [JsonPropertyName("refusal")]
    public string? Refusal { get; set; }

    [JsonPropertyName("tool_calls")]
    public ICollection<ChatToolCallDelta>? ToolCalls { get; set; }
}

internal class ChatChoice
{
    [JsonPropertyName("finish_reason")]
    public ChatFinishReason? FinishReason { get; set; }

    [JsonPropertyName("message")]
    public ChatChoiceMessage? Message { get; set; }

    [JsonPropertyName("logprobs")]
    public ChatLogprobs? Logprobs { get; set; }
}

internal class ChatChoiceDelta
{
    [JsonPropertyName("delta")]
    public ChatChoiceMessageDelta? Delta { get; set; }

    [JsonPropertyName("finish_reason")]
    public ChatFinishReason? FinishReason { get; set; }

    [JsonPropertyName("logprobs")]
    public ChatLogprobs? Logprobs { get; set; }
}

/// <summary><c>choices[].logprobs</c>: one entry per content token (per chunk when streaming).</summary>
internal class ChatLogprobs
{
    [JsonPropertyName("content")]
    public List<ChatTokenLogprob>? Content { get; set; }
}

internal class ChatTokenLogprob
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }

    /// <summary>Null when the probability is zero: JSON has no −∞, and llama.cpp server writes it as <c>null</c>.</summary>
    [JsonPropertyName("logprob")]
    public double? Logprob { get; set; }

    [JsonPropertyName("top_logprobs")]
    public List<ChatTopLogprob>? TopLogprobs { get; set; }
}

internal class ChatTopLogprob
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }

    /// <summary>Null when the probability is zero: JSON has no −∞, and llama.cpp server writes it as <c>null</c>.</summary>
    [JsonPropertyName("logprob")]
    public double? Logprob { get; set; }
}

internal class ChatCompletionRequest : ChatCompletionPayloadBase
{
    [JsonPropertyName("model")]
    public required string Model { get; set; }

    [JsonPropertyName("messages")]
    public required IEnumerable<ChatMessage> Messages { get; set; }

    [JsonPropertyName("max_completion_tokens")]
    public int? MaxCompletionTokens { get; set; }

    /// <summary>
    /// The pre-rename spelling of the output limit. Only populated when the caller selects it via
    /// <see cref="TokenLimitParameter"/>; null is omitted from the payload, so a server never sees a
    /// name it was not asked to receive.
    /// </summary>
    [JsonPropertyName("max_tokens")]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("temperature")]
    public float? Temperature { get; set; }

    [JsonPropertyName("top_p")]
    public float? TopP { get; set; }

    /// <summary>Not part of the OpenAI Chat Completions schema; llama.cpp/vLLM-style servers accept it.
    /// Servers that do not recognize it ignore it.</summary>
    [JsonPropertyName("top_k")]
    public int? TopK { get; set; }

    [JsonPropertyName("logprobs")]
    public bool? Logprobs { get; set; }

    [JsonPropertyName("top_logprobs")]
    public int? TopLogprobs { get; set; }

    [JsonPropertyName("stop")]
    public ICollection<string>? Stop { get; set; }

    [JsonPropertyName("response_format")]
    public ChatResponseFormat? ResponseFormat { get; set; }

    [JsonPropertyName("tools")]
    public IEnumerable<ChatTool>? Tools { get; set; }

    /// <summary>OpenAI-compatible tool_choice — a bare string ("none"/"auto"/"required") or
    /// {"type":"function","function":{"name":...}}, or omitted entirely for the server's own
    /// default. Built from <see cref="IronHive.Abstractions.Messages.ToolChoice"/> by
    /// <see cref="ChatCompletionMessageGenerator.BuildToolChoice"/>.</summary>
    [JsonPropertyName("tool_choice")]
    public JsonNode? ToolChoice { get; set; }

    /// <summary>Whether the model may call several tools in one turn; omitted (the server's default) unless the
    /// request sets it and sends tools — some servers reject the field on a request without tools.</summary>
    [JsonPropertyName("parallel_tool_calls")]
    public bool? ParallelToolCalls { get; set; }

    /// <summary>o-series/gpt-5-style reasoning effort. Most compatible servers ignore an unrecognized value
    /// silently; the vendor-specific overrides in <see cref="ChatCompletionPayloadBase.ExtraBody"/> carry the
    /// actual signal for reasoning-capable open-weight models.</summary>
    [JsonPropertyName("reasoning_effort")]
    public ChatReasoningEffort? ReasoningEffort { get; set; }

    [JsonPropertyName("stream")]
    public bool? Stream { get; set; }

    [JsonPropertyName("stream_options")]
    public ChatCompletionStreamOptions? StreamOptions { get; set; }
}

internal class ChatCompletionStreamOptions
{
    [JsonPropertyName("include_usage")]
    public bool? IncludeUsage { get; set; }
}

internal class ChatCompletionResponse : ChatCompletionPayloadBase
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("choices")]
    public IEnumerable<ChatChoice>? Choices { get; set; }

    [JsonPropertyName("usage")]
    public ChatTokenUsage? Usage { get; set; }
}

internal class StreamingChatCompletionResponse : ChatCompletionPayloadBase
{
    /// <summary>Stands for the <c>data: [DONE]</c> line, the last item a stream yields when the server sent it.</summary>
    internal static readonly StreamingChatCompletionResponse EndOfStream = new();

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("choices")]
    public IEnumerable<ChatChoiceDelta>? Choices { get; set; }

    [JsonPropertyName("usage")]
    public ChatTokenUsage? Usage { get; set; }
}
