using System.Net;
using System.Text;

// Serves one written answer under the real vendor SDK: a JSON body for the call at once, an SSE body for the streamed one.
// Which one is decided as the vendors do: OpenAI, Anthropic and Chat Completions send "stream": true, Google changes the URL.
internal sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly string _json;
    private readonly string _sse;

    public StubHttpHandler(string bufferedJson, string streamingSse)
    {
        _json = bufferedJson;
        _sse = streamingSse;
    }

    /// <summary>The status every response carries — set it to serve a vendor error body (the SDK's error path).</summary>
    public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

    public List<(bool Streaming, string Body)> Requests { get; } = [];

    /// <summary>The request headers of each request, in order — what actually went over the wire (name → joined values).</summary>
    public List<Dictionary<string, string>> Headers { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers)
            headers[h.Key] = string.Join(",", h.Value);
        Headers.Add(headers);

        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var streaming = request.RequestUri?.AbsoluteUri.Contains("stream", StringComparison.OrdinalIgnoreCase) == true
            || body.Replace(" ", string.Empty).Contains("\"stream\":true", StringComparison.Ordinal);
        Requests.Add((streaming, body));

        return streaming
            ? new HttpResponseMessage(Status)
            {
                Content = new StringContent(_sse, Encoding.UTF8, "text/event-stream"),
            }
            : new HttpResponseMessage(Status)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json"),
            };
    }

    /// <summary>Joins SSE frames that carry only a data line — Google's <c>streamGenerateContent?alt=sse</c> emits no event names.</summary>
    public static string SseData(params string[] frames)
    {
        var sb = new StringBuilder();
        foreach (var data in frames)
        {
            sb.Append("data: ").Append(data).Append("\n\n");
        }
        return sb.ToString();
    }

    /// <summary>Joins SSE events written as (event, data) pairs into one body, the way a vendor emits them.</summary>
    public static string Sse(params (string Event, string Data)[] events)
    {
        var sb = new StringBuilder();
        foreach (var (evt, data) in events)
        {
            sb.Append("event: ").Append(evt).Append('\n');
            sb.Append("data: ").Append(data).Append("\n\n");
        }
        return sb.ToString();
    }
}
