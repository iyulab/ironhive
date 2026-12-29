#if AGENT_FRAMEWORK
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
#if TOGETHER
using IronHive.Extensions.AI;
#else
using System.ClientModel;
using System.ClientModel.Primitives;
using Anthropic;
using Google.GenAI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;
#endif

/// <summary>An Agent Framework agent over the client its documentation names for each vendor (or, TOGETHER, over IronHive's IChatClient).</summary>
internal static class AgentFrameworkArm
{
    public static AIAgent Create(Recordings.Vendor v, HttpMessageHandler h)
    {
#if TOGETHER
        return LayerWatch.Between(IronHiveArm.Create(v, h).AsChatClient(v.Model)).AsAIAgent();
#else
        var http = new HttpClient(h);
        if (v == Recordings.OpenAI)
            return new OpenAIClient(new ApiKeyCredential("k"), new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) })
                .GetResponsesClient().AsAIAgent(model: v.Model, clientFactory: LayerWatch.Between);
        if (v == Recordings.Anthropic)
#if LATEST
            // Microsoft.Agents.AI.Anthropic 1.29.0 is built against Anthropic 12 and the 13.x SDK refuses it: the SDK's own IChatClient instead.
            return LayerWatch.Between(new AnthropicClient(new Anthropic.Core.ClientOptions { ApiKey = "k", HttpClient = http }).AsIChatClient(v.Model)).AsAIAgent();
#else
            return new AnthropicClient(new Anthropic.Core.ClientOptions { ApiKey = "k", HttpClient = http }).AsAIAgent(model: v.Model, clientFactory: LayerWatch.Between);
#endif
        if (v == Recordings.Google)
            return LayerWatch.Between(new Client(apiKey: "k", clientOptions: new Google.GenAI.Types.ClientOptions { HttpClientFactory = () => http })
                .AsIChatClient(v.Model)).AsAIAgent();
        return new OpenAIClient(new ApiKeyCredential("k"), new OpenAIClientOptions { Endpoint = new Uri("https://compatible.invalid/v1"), Transport = new HttpClientPipelineTransport(http) })
            .GetChatClient(v.Model).AsAIAgent(clientFactory: LayerWatch.Between);
#endif
    }

    // Declared, not invocable: the agent returns the call instead of running it.
    private static readonly AITool Weather = AIFunctionFactory.CreateDeclaration("get_weather", "Weather of a city", JsonElement.Parse(Recordings.Schema));

    public static readonly (string, Func<Recordings.Vendor, Task<string>>)[] Rows =
    [
        (Row.Stream, async v =>
        {
            var r = await RunAsync(v, v.Text);
            Evidence.Add($"whole {r.Whole.FinishReason} {r.Whole.Usage?.TotalTokenCount}; stream {r.Streamed.FinishReason} {r.Streamed.Usage?.TotalTokenCount}");
            return r.Whole.Text == "Hello world" && r.Streamed.Text == "Hello world" && r.Whole.FinishReason == r.Streamed.FinishReason
                && r.Whole.Usage?.TotalTokenCount == r.Streamed.Usage?.TotalTokenCount ? "예" : "아니오";
        }),
        (Row.ToolArguments, async v =>
        {
            var r = await RunAsync(v, v.Tool, new() { Tools = [Weather] });
            bool Whole(AgentResponse a) => a.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single() is { Name: "get_weather" } c && $"{c.Arguments!["city"]}" == "Seoul";
            Evidence.Add(string.Join(" | ", r.Updates.Select(u => string.Join(",", u.Contents.Select(c => c.GetType().Name)))));
            return Whole(r.Whole) && Whole(r.Streamed)
                ? r.Updates.Count(u => u.Contents.Any(c => c.GetType().Name.Contains("Delta"))) > 1 ? "온전함 · 스트림은 조각으로" : "온전함 · 스트림은 한 번에" : "깨짐";
        }),
        (Row.Schema, v => WireAsync(v, new() { ResponseFormat = Microsoft.Extensions.AI.ChatResponseFormat.ForJsonSchema(JsonElement.Parse(Recordings.Schema), "city") }, v.SchemaFields)),
        (Row.JsonMode, v => WireAsync(v, new() { ResponseFormat = Microsoft.Extensions.AI.ChatResponseFormat.Json }, v.JsonModeFields)),
        (Row.Stop, async v =>
        {
            var r = await RunAsync(v, v.Text, new() { StopSequences = ["world"] });
            return Row.Field(r.Bodies, v.StopFields) is { } f ? $"`{f}`"
                : r.Whole.Text == "Hello " && r.Streamed.Text == "Hello " ? "보내지 않음 — 클라이언트가 자른다" : "보내지 않음 · 응답에 알림 없음";
        }),
        (Row.Refusal, async v =>
        {
            var r = await RunAsync(v, v.Refused);
            string Cell(AgentResponse a)
            {
                var error = a.Messages.SelectMany(m => m.Contents).OfType<ErrorContent>().FirstOrDefault();
                return $"`{a.FinishReason?.Value ?? "종료 사유 없음"}`" + (a.Text.Length > 0 ? " · 문구는 답의 글로"
                    : error is not null ? $" · 문구는 `ErrorContent`({error.ErrorCode ?? "코드 없음"})로"
                    : v.Refused.Json.Contains("can't") ? " · 문구 없음" : " · 문구 없음(공급자가 안 줌)");
            }
            Evidence.Add("stream updates: " + string.Join(" | ", r.Updates.Select(u => $"{u.FinishReason?.Value}:{string.Join(",", u.Contents.Select(c => c.GetType().Name))}")));
            Evidence.Add("error: " + string.Join(",", r.Whole.Messages.SelectMany(m => m.Contents).OfType<ErrorContent>().Select(e => e.Message)));
            Evidence.Add($"whole: {Cell(r.Whole)}; stream: {Cell(r.Streamed)}; contents: {string.Join(",", r.Whole.Messages.SelectMany(m => m.Contents).Select(c => c.GetType().Name))}");
            return Cell(r.Whole) == Cell(r.Streamed) ? Cell(r.Whole) : $"한 번에: {Cell(r.Whole)} / 스트림: {Cell(r.Streamed)}";
        }),
        (Row.Usage, async v =>
        {
            var r = await RunAsync(v, v.Text);
            static string Cell(UsageDetails? u)
            {
                var extra = (u?.AdditionalCounts ?? []).Where(c => c.Value > 0).Select(c => $"`{c.Key}`");
                // Every typed counter the package has, so one it gains later is not missed.
                var typed = typeof(UsageDetails).GetProperties().Where(p => p.PropertyType == typeof(long?) && u is not null && p.GetValue(u) is > 0L)
                    .Select(p => p.Name).Except(["InputTokenCount", "OutputTokenCount", "TotalTokenCount"])
                    .Select(n => n switch { "CachedInputTokenCount" => "캐시 읽기", "ReasoningTokenCount" => "추론", _ => $"`{n}`" });
                return string.Join(" · ", typed.Concat(extra));
            }
            Evidence.Add($"stream: {Cell(r.Streamed.Usage)}");
            return Cell(r.Whole.Usage) == Cell(r.Streamed.Usage) ? Cell(r.Whole.Usage) : $"한 번에: {Cell(r.Whole.Usage)} / 스트림: {Cell(r.Streamed.Usage)}";
        }),
        (Row.Reasoning, async v =>
        {
            var r = await RunAsync(v, v.Reasoned);
            static string Cell(AgentResponse a)
            {
                var t = a.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().ToList();
                return t.Count == 0 ? "없음" : string.Concat(t.Select(x => x.Text)) != "Because." ? "글이 다름"
                    : t.Any(x => !string.IsNullOrEmpty(x.ProtectedData)) ? "글 + 서명" : "글";
            }
            return Cell(r.Whole) == Cell(r.Streamed) ? Cell(r.Whole) : $"한 번에: {Cell(r.Whole)} / 스트림: {Cell(r.Streamed)}";
        }),
        (Row.Replay, async v =>
        {
            // The framework's own way (a session keeps the conversation), then the same history handed over by hand.
            var bodies = new List<string>();
            foreach (var bySession in new[] { true, false })
            {
                var handler = new Turns(v.Reasoned, v.Text);
                var agent = Create(v, handler);
                if (bySession)
                {
                    var session = await agent.CreateSessionAsync();
                    LayerWatch.Check(await agent.RunAsync("Hi", session, Options(v)));
                    await agent.RunAsync("Go on", session, Options(v));
                }
                else
                {
                    var first = await agent.RunAsync("Hi", null, Options(v));
                    await agent.RunAsync([new(ChatRole.User, "Hi"), .. first.Messages, new(ChatRole.User, "Go on")], null, Options(v));
                }
                bodies.Add(handler.Bodies[1]);
                Evidence.Add(handler.Bodies[1]);
            }
            var cells = bodies.Select(Row.Replayed).ToList();
            return cells[0] == cells[1] ? cells[0] : $"세션: {cells[0]} / 이력을 직접: {cells[1]}";
        }),
        (Row.ToolSignature, async v =>
        {
            if (!v.Tool.Json.Contains(Recordings.Signature)) return "공급자가 붙이지 않음";
            var handler = new Turns(v.Tool, v.Text);
            var agent = Create(v, handler);
            var session = await agent.CreateSessionAsync();
            var first = await agent.RunAsync("Hi", session, Options(v, new() { Tools = [Weather] }));
            var call = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
            await agent.RunAsync(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "Sunny")]), session, Options(v, new() { Tools = [Weather] }));
            Evidence.Add(handler.Bodies[1]);
            return handler.Bodies[1].Contains(Recordings.Signature) ? "되돌려 보냄" : "버림";
        }),
        (Row.TextSignature, async v =>
        {
            if (v != Recordings.Google) return "공급자가 붙이지 않음";
            var handler = new Turns(Recordings.SignedText, v.Text);
            var agent = Create(v, handler);
            var session = await agent.CreateSessionAsync();
            await agent.RunAsync("Hi", session, Options(v));
            await agent.RunAsync("Go on", session, Options(v));
            Evidence.Add(handler.Bodies[1]);
            return handler.Bodies[1].Contains(Recordings.Signature) ? "되돌려 보냄" : "버림";
        }),
        (Row.Cut, async v =>
        {
            var agent = Create(v, new StubHttpHandler("{}", v.CutSse));
            var updates = new List<AgentResponseUpdate>();
            try
            {
                await foreach (var u in agent.RunStreamingAsync("Hi", null, Options(v))) updates.Add(u);
                var whole = updates.ToAgentResponse();
                LayerWatch.Check(whole);
                Evidence.Add($"«{whole.Text}» finish={whole.FinishReason?.Value ?? "null"} usage={whole.Usage?.TotalTokenCount}");
                return $"예외 없이 끝남 (`FinishReason` {(whole.FinishReason is { } f ? $"`{f.Value}`" : "없음")})";
            }
            catch (Exception e) { Evidence.Add(e.ToString()); return $"`{e.GetType().Name}`"; }
        }),
    ];

    private static async Task<string> WireAsync(Recordings.Vendor v, ChatOptions options, string[] fields)
    {
        var r = await RunAsync(v, v.Text, options);
        Evidence.Add(r.Bodies[0]);
        return Row.Field(r.Bodies, fields) is { } f ? $"`{f}`"
            : r.Bodies.All(b => b.Contains("single JSON object")) ? "시스템 지시문" : "보내지 않음 · 응답에 알림 없음";
    }

    private static ChatClientAgentRunOptions Options(Recordings.Vendor v, ChatOptions? options = null)
    {
        options ??= new();
        options.MaxOutputTokens = 4096;
        return new(options);
    }

    private static async Task<(AgentResponse Whole, AgentResponse Streamed, List<AgentResponseUpdate> Updates, List<string> Bodies)> RunAsync(
        Recordings.Vendor v, Recordings.Recording rec, ChatOptions? options = null)
    {
        var handler = new StubHttpHandler(rec.Json, rec.Sse);
        var agent = Create(v, handler);
        var whole = await agent.RunAsync("Hi", null, Options(v, options?.Clone()));
        LayerWatch.Check(whole, options);
        var updates = new List<AgentResponseUpdate>();
        await foreach (var u in agent.RunStreamingAsync("Hi", null, Options(v, options?.Clone()))) updates.Add(u);
        LayerWatch.Check(updates.ToAgentResponse(), options);
        if (handler.Requests.Count != 2) throw new InvalidOperationException($"expected 2 requests, saw {handler.Requests.Count}");
        return (whole, updates.ToAgentResponse(), updates, handler.Requests.Select(r => r.Body).ToList());
    }

    /// <summary>One buffered recording per turn.</summary>
    private sealed class Turns(params Recordings.Recording[] turns) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(turns[Bodies.Count - 1].Json, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
#endif
