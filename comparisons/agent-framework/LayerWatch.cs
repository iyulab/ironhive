#if AGENT_FRAMEWORK
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

/// <summary>
/// Sits between an agent and the IChatClient below it, and says which of the two a cell comes from: when the agent hands on
/// exactly what the client gave it, and the client was given the options that were asked for, the cell is the client's.
/// </summary>
internal sealed class LayerWatch(IChatClient inner) : DelegatingChatClient(inner)
{
    private static readonly HashSet<string> Seen = [];
    private static readonly List<(string Client, IList<string> Asked)> Calls = [];

    public static IChatClient Between(IChatClient client) => new LayerWatch(client);

    /// <summary>The package a row's cell comes from, over every call the row made.</summary>
    public static string Take()
    {
        var layers = string.Join(" · ", Seen.Order(StringComparer.Ordinal));
        Seen.Clear();
        Calls.Clear();
        return layers;
    }

    public static void Check(AgentResponse agent, ChatOptions? asked = null)
    {
        var (client, given) = Calls[^1];
        var name = InnerName;
        if (client != Describe(agent.Messages, agent.FinishReason, agent.Usage)) name = "Microsoft.Agents.AI";
        if (asked?.StopSequences is not null && !given.Contains("stop")) name = "Microsoft.Agents.AI";
        if (asked?.ResponseFormat is not null && !given.Contains("format")) name = "Microsoft.Agents.AI";
        Seen.Add($"`{name}`");
    }

    private static string InnerName { get; set; } = "";

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var r = await base.GetResponseAsync(messages, options, cancellationToken);
        Record(r, options);
        return r;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            updates.Add(u);
            yield return u;
        }
        Record(updates.ToChatResponse(), options);
    }

    private void Record(ChatResponse r, ChatOptions? options)
    {
        InnerName = InnerClient.GetType().Assembly.GetName().Name!;
        var given = new List<string>();
        if (options?.StopSequences is { Count: > 0 }) given.Add("stop");
        if (options?.ResponseFormat is not null) given.Add("format");
        Calls.Add((Describe(r.Messages, r.FinishReason, r.Usage), given));
        if (r.AdditionalProperties is { Count: > 0 } extra) Evidence.Add("AdditionalProperties: " + string.Join(", ", extra.Keys));
    }

    private static string Describe(IEnumerable<ChatMessage> messages, ChatFinishReason? finish, UsageDetails? usage)
        => $"{finish?.Value}|{usage?.InputTokenCount},{usage?.OutputTokenCount},{usage?.CachedInputTokenCount},{usage?.ReasoningTokenCount},{string.Join(",", usage?.AdditionalCounts?.Keys ?? [])}|"
            + string.Join("|", messages.SelectMany(m => m.Contents).Select(c => c switch
            {
                TextReasoningContent t => $"reasoning:{t.Text}:{t.ProtectedData}",
                TextContent t => $"text:{t.Text}",
                ErrorContent e => $"error:{e.ErrorCode}:{e.Message}",
                FunctionCallContent f => $"call:{f.Name}:{System.Text.Json.JsonSerializer.Serialize(f.Arguments)}",
                _ => c.GetType().Name,
            }));
}
#endif
