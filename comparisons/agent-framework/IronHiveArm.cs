#if IRONHIVE
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Providers.Anthropic;
using IronHive.Providers.GoogleAI;
using IronHive.Providers.OpenAI;
using IronHive.Providers.OpenAI.Compatible.ChatCompletion;

/// <summary>The provider layer called directly, as IronHive's own behaviour table does.</summary>
internal static class IronHiveArm
{
    public static IMessageGenerator Create(Recordings.Vendor v, HttpMessageHandler h)
    {
        var http = new HttpClient(h);
        if (v == Recordings.OpenAI) return new OpenAIMessageGenerator(new OpenAIConfig { ApiKey = "k", HttpClient = http });
        if (v == Recordings.Anthropic) return new AnthropicMessageGenerator(new AnthropicConfig { ApiKey = "k", HttpClient = http });
        if (v == Recordings.Google) return new GoogleAIMessageGenerator(new GoogleAIConfig { ApiKey = "k", HttpClientFactory = () => http });
        return new ChatCompletionMessageGenerator(new OpenAIConfig { ApiKey = "k", BaseUrl = "https://compatible.invalid/v1", HttpClient = http });
    }

    public static readonly (string, Func<Recordings.Vendor, Task<string>>)[] Rows =
    [
        (Row.Stream, async v =>
        {
            var r = await RunAsync(v, v.Text);
            var done = r.Frames.OfType<StreamingMessageDoneResponse>().Single();
            return Text(r.Frames) == "Hello world" && Text(r.Whole) == "Hello world" && done.DoneReason == r.Whole.DoneReason
                && done.TokenUsage!.TotalTokens == r.Whole.TokenUsage!.TotalTokens ? "예" : "아니오";
        }),
        (Row.ToolArguments, async v =>
        {
            var r = await RunAsync(v, v.Tool);
            var call = r.Whole.Message!.Content.OfType<ToolMessageContent>().Single();
            var pieces = r.Frames.OfType<StreamingContentDeltaResponse>().Count(f => f.Delta is ToolDeltaContent);
            return call.Name == "get_weather" && call.Input!.ToString()!.Contains("Seoul") ? (pieces > 1 ? "온전함 · 스트림은 조각으로" : "온전함 · 스트림은 한 번에") : "깨짐";
        }),
        (Row.Schema, v => WireAsync(v, r => r.OutputFormat = OutputFormat.For(Recordings.Schema), v.SchemaFields)),
        (Row.JsonMode, v => WireAsync(v, r => r.OutputFormat = OutputFormat.Json, v.JsonModeFields)),
        (Row.Stop, async v =>
        {
            var r = await RunAsync(v, v.Text, q => q.StopSequences = ["world"]);
            return Row.Field(r.Bodies, v.StopFields) is { } f ? $"`{f}`"
                : Text(r.Whole) == "Hello " && Text(r.Frames) == "Hello " ? "보내지 않음 — 클라이언트가 자른다" : "보내지 않음";
        }),
        (Row.Refusal, async v =>
        {
            var r = await RunAsync(v, v.Refused);
            var done = r.Frames.OfType<StreamingMessageDoneResponse>().Single();
            Evidence.Add($"stream: {done.DoneReason} «{Text(r.Frames)}»");
            return $"`{r.Whole.DoneReason}`" + (Text(r.Whole).Length > 0 ? " · 문구는 답의 글로" : r.Whole.DoneReason == MessageDoneReason.ContentFilter ? " · 문구 없음(공급자가 안 줌)" : " · 문구 버림");
        }),
        (Row.Usage, async v =>
        {
            var u = (await RunAsync(v, v.Text)).Whole.TokenUsage!;
            return string.Join(" · ", new[]
            {
                u.CachedInputTokens is > 0 ? "캐시 읽기" : null, u.CacheWriteInputTokens is > 0 ? "캐시 쓰기" : null,
                u.CacheWritesByTtl is { Count: > 0 } ? "쓰기의 TTL" : null, u.ReasoningTokens is > 0 ? "추론" : null,
            }.Where(s => s is not null));
        }),
        (Row.Reasoning, async v =>
        {
            var t = (await RunAsync(v, v.Reasoned)).Whole.Message!.Content.OfType<ThinkingMessageContent>().SingleOrDefault();
            return t is null ? "없음" : string.IsNullOrEmpty(t.Signature) ? "글" : "글 + 서명";
        }),
        (Row.Replay, async v =>
        {
            var first = await RunAsync(v, v.Reasoned);
            var next = await RunAsync(v, v.Text, q => q.Messages = [Message.User("Hi"), first.Whole.Message!, Message.User("Go on")]);
            Evidence.Add(next.Bodies[0]);
            return Row.Replayed(next.Bodies[0]);
        }),
        (Row.ToolSignature, async v =>
        {
            var first = await RunAsync(v, v.Tool);
            if (!v.Tool.Json.Contains(Recordings.Signature)) return "공급자가 붙이지 않음";
            var next = await RunAsync(v, v.Text, q => q.Messages = [Message.User("Hi"), first.Whole.Message!]);
            return next.Bodies.All(b => b.Contains(Recordings.Signature)) ? "되돌려 보냄" : "버림";
        }),
        (Row.TextSignature, async v =>
        {
            if (v != Recordings.Google) return "공급자가 붙이지 않음";
            var first = await RunAsync(v, Recordings.SignedText);
            var next = await RunAsync(v, v.Text, q => q.Messages = [Message.User("Hi"), first.Whole.Message!, Message.User("Go on")]);
            Evidence.Add(next.Bodies[0]);
            return next.Bodies.All(b => b.Contains(Recordings.Signature)) ? "되돌려 보냄" : "버림";
        }),
        (Row.Cut, async v =>
        {
            using var g = Create(v, new StubHttpHandler("{}", v.CutSse));
            try
            {
                await foreach (var _ in g.GenerateStreamingMessageAsync(Request(v))) { }
                return "정상 완료로 끝남";
            }
            catch (Exception e) { return $"`{e.GetType().Name}`"; }
        }),
    ];

    private static async Task<string> WireAsync(Recordings.Vendor v, Action<MessageGenerationRequest> set, string[] fields)
    {
        var r = await RunAsync(v, v.Text, set);
        return Row.Field(r.Bodies, fields) is { } f ? $"`{f}`"
            : r.Bodies.All(b => b.Contains("single JSON object")) ? "시스템 지시문" : "보내지 않음";
    }

    private static MessageGenerationRequest Request(Recordings.Vendor v) => new() { Model = v.Model, MaxTokens = 4096, Messages = [Message.User("Hi")] };

    private static async Task<(MessageResponse Whole, List<StreamingMessageResponse> Frames, List<string> Bodies)> RunAsync(
        Recordings.Vendor v, Recordings.Recording rec, Action<MessageGenerationRequest>? set = null)
    {
        var handler = new StubHttpHandler(rec.Json, rec.Sse);
        using var g = Create(v, handler);
        var request = Request(v);
        set?.Invoke(request);
        var whole = await g.GenerateMessageAsync(request);
        var frames = new List<StreamingMessageResponse>();
        await foreach (var f in g.GenerateStreamingMessageAsync(request)) frames.Add(f);
        return (whole, frames, handler.Requests.Select(r => r.Body).ToList());
    }

    private static string Text(MessageResponse r) => string.Concat((r.Message?.Content ?? []).OfType<TextMessageContent>().Select(c => c.Value));

    private static string Text(IEnumerable<StreamingMessageResponse> frames) => string.Concat(frames.Select(f => f switch
    {
        StreamingContentAddedResponse { Content: TextMessageContent a } => a.Value,
        StreamingContentDeltaResponse { Delta: TextDeltaContent d } => d.Value,
        _ => "",
    }));
}
#endif
