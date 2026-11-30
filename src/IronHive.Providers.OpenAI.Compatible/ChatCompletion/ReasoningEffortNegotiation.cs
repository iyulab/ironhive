using System.Collections.Concurrent;
using System.Net;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;

namespace IronHive.Providers.OpenAI.Compatible.ChatCompletion;

/// <summary>
/// What a Chat Completions server says about <c>reasoning_effort</c> when it answers 400, and the one retry that follows. Two
/// refusals are wire-shape negotiation with one server, the same for every caller of the adapter:
/// <list type="number">
/// <item>The server takes no <c>reasoning_effort</c> at all («Unsupported parameter») - the request goes again without it, also
/// when the caller set <see cref="ChatReasoningEffort.None"/> precisely to turn reasoning off.</item>
/// <item>The model reasons by default and refuses a <b>tool-carrying</b> call on this surface unless reasoning is off («function
/// tools with reasoning effort are not supported ... set reasoning effort to none») - a call with tools goes again with
/// <c>reasoning_effort: none</c>; a call without tools keeps the caller's reasoning.</item>
/// </list>
/// What the server asked for is remembered for this endpoint (one generator) and model, so only the first call pays the retry.
/// </summary>
internal sealed class ReasoningEffortNegotiation
{
    // A refusal of the parameter itself. A refused value ("Unsupported value: ... Supported values are ...") is not one:
    // dropping the field would run the model at its default effort, not the one the caller asked for.
    private static readonly string[] ParameterRefusals =
    [
        "unsupported parameter",
        "unknown parameter",
        "unrecognized parameter",
        "unrecognized request argument",
        "unexpected parameter",
        "unknown field",
        "unrecognized field",
        "extra inputs are not permitted",
    ];

    private readonly ConcurrentDictionary<string, Lessons> _lessons = new(StringComparer.Ordinal);

    [Flags]
    private enum Lessons
    {
        None = 0,
        DropEffort = 1,
        EffortNoneForTools = 2,
    }

    /// <summary>Puts what is already known about this model into <paramref name="request"/> before it is sent.</summary>
    public void Apply(ChatCompletionRequest request)
    {
        if (!_lessons.TryGetValue(Key(request), out var lessons))
        {
            return;
        }

        if (lessons.HasFlag(Lessons.DropEffort))
        {
            request.ReasoningEffort = null;
        }
        else if (lessons.HasFlag(Lessons.EffortNoneForTools) && HasTools(request))
        {
            request.ReasoningEffort = ChatReasoningEffort.None;
        }
    }

    /// <summary>
    /// When <paramref name="failure"/> is one of the two refusals for this <paramref name="request"/>: changes the request to the
    /// shape the server asked for, remembers it, and says so in <paramref name="warnings"/> the first time. False for anything
    /// else - the caller rethrows - and for a refusal the request already meets (it would fail the same way again).
    /// </summary>
    public bool TryAdapt(ChatCompletionRequest request, Exception failure, List<MessageWarning>? warnings)
    {
        if (failure is not ProviderHttpException { StatusCode: HttpStatusCode.BadRequest } refusal)
        {
            return false;
        }

        var text = $"{refusal.Message} {refusal.ResponseBody}".ToLowerInvariant();
        Lessons learned;
        string adaptation;
        if (HasTools(request) && request.ReasoningEffort is not ChatReasoningEffort.None && AsksForNoneWithTools(text))
        {
            learned = Lessons.EffortNoneForTools;
            request.ReasoningEffort = ChatReasoningEffort.None;
            adaptation = "The server refused a call with tools while reasoning is on; this call was sent again with reasoning_effort none, and so will calls with tools to this model.";
        }
        else if (request.ReasoningEffort is not null && text.Contains("reasoning_effort", StringComparison.Ordinal) && ParameterRefusals.Any(text.Contains))
        {
            learned = Lessons.DropEffort;
            request.ReasoningEffort = null;
            adaptation = "The server does not accept reasoning_effort; this call was sent again without it, and so will calls to this model.";
        }
        else
        {
            return false;
        }

        var key = Key(request);
        var firstTime = !_lessons.TryGetValue(key, out var known) || (known & learned) == 0;
        _lessons.AddOrUpdate(key, learned, (_, current) => current | learned);
        if (firstTime)
        {
            warnings?.Add(MessageWarning.ReasoningEffortAdapted(adaptation));
        }

        return true;
    }

    // The tool refusal names tools, reasoning, and the way out (none).
    private static bool AsksForNoneWithTools(string text) =>
        text.Contains("tool", StringComparison.Ordinal)
        && text.Contains("reasoning", StringComparison.Ordinal)
        && text.Contains("none", StringComparison.Ordinal);

    private static bool HasTools(ChatCompletionRequest request) => request.Tools?.Any() == true;

    private static string Key(ChatCompletionRequest request) => request.Model ?? string.Empty;
}
