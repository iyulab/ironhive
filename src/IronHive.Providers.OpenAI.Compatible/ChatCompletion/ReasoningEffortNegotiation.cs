using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;

namespace IronHive.Providers.OpenAI.Compatible.ChatCompletion;

/// <summary>
/// What a Chat Completions server says about <c>reasoning_effort</c> when it answers 400, and the one retry that follows. Three
/// refusals are wire-shape negotiation with one server, the same for every caller of the adapter:
/// <list type="number">
/// <item>The server takes no <c>reasoning_effort</c> at all («Unsupported parameter») - the request goes again without it, also
/// when the caller set <see cref="ChatReasoningEffort.None"/> precisely to turn reasoning off.</item>
/// <item>The model reasons by default and refuses a <b>tool-carrying</b> call on this surface unless reasoning is off («function
/// tools with reasoning effort are not supported ... set reasoning effort to none») - a call with tools goes again with
/// <c>reasoning_effort: none</c>; a call without tools keeps the caller's reasoning.</item>
/// <item>The server refuses the <b>value</b> and lists the ones it takes («Unsupported value ... Supported values are: 'low',
/// 'medium', 'high'») - the call goes again with the listed value nearest to the one asked for (a tie goes to the lower one), so
/// «none» on a model that takes no «none» becomes the least effort it does take, not the model's default. A refusal that lists
/// nothing readable is not answered: with no value to move to, the 400 surfaces.</item>
/// </list>
/// What the server asked for is remembered for this endpoint (one generator) and model, so only the first call pays the retry.
/// <para>
/// A 400 that names nothing (a gateway that does not pass the vendor's message on: «The upstream rejected the request») is
/// answered once per call by moving the value to its neighbour among <c>low</c>, <c>medium</c> and <c>high</c> - the values every
/// server that takes <c>reasoning_effort</c> takes - nearest first, the lower one on a tie (<c>minimal</c> and <c>medium</c> go to
/// <c>low</c>, <c>low</c> to <c>medium</c>, <c>high</c> to <c>medium</c>, <c>xhigh</c> to <c>high</c>). It comes after the sampling
/// values and before the response format: moving the effort keeps more of the caller's request than leaving the format out.
/// A request that asks for <c>none</c> is not moved (it would turn reasoning on), and the value is never moved to <c>none</c>;
/// nor is a value that is no longer the caller's (one learned for the model, or picked from a list the server named).
/// Only when the moved request is answered - and no later change was needed - is the move remembered for that model and value.
/// </para>
/// </summary>
internal sealed class ReasoningEffortNegotiation
{
    // A refusal of the parameter itself. A refused value ("Unsupported value: ... Supported values are ...") is not one:
    // dropping the field would run the model at its default effort, not the one the caller asked for - it is moved instead.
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

    // How a server introduces the values it takes. The list that follows is read as quoted words, up to the end of the sentence.
    private static readonly string[] ValueListMarkers =
    [
        "supported values are",
        "supported values:",
        "supported values include",
        "valid values are",
        "allowed values are",
        "must be one of",
        "expected one of",
    ];

    private const int ValueListWindow = 160;

    private static readonly Regex QuotedWord = new("['\"`]([a-z]+)['\"`]", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private readonly ConcurrentDictionary<string, Lessons> _lessons = new(StringComparer.Ordinal);

    // model + asked value -> the value the server takes instead.
    private readonly ConcurrentDictionary<string, ChatReasoningEffort> _values = new(StringComparer.Ordinal);

    // Where a 400 that names nothing moves a value: the nearest of these, the lower one on a tie.
    private static readonly ChatReasoningEffort[] CoreValues = [ChatReasoningEffort.Low, ChatReasoningEffort.Medium, ChatReasoningEffort.High];

    /// <summary>What one call moved for a 400 that named nothing - kept only when the call is answered.</summary>
    public sealed class Call
    {
        /// <summary>
        /// Starts a call for <paramref name="request"/> as the caller built it - before <see cref="Apply"/> puts in what is
        /// known for the model.
        /// </summary>
        public Call(ChatCompletionRequest request) => CallerValue = request.ReasoningEffort;

        // The caller's value. Only it is moved for a 400 that names nothing: a value that came from what was learned, or from a
        // list the server named in this call, is already one the server takes, and moving it would only meet a refusal.
        internal ChatReasoningEffort? CallerValue { get; }

        internal string? Key { get; set; }

        internal ChatReasoningEffort Asked { get; set; }

        internal ChatReasoningEffort Moved { get; set; }

        // A later change was needed after the move: the move was not the cure and is no lesson.
        internal bool Forgotten { get; set; }

        /// <summary>
        /// The request still failed with a 400 that names nothing after the effort was moved, and another part of it was left
        /// out next: the move stays in this call (and its warning), but it is not remembered.
        /// </summary>
        internal void ForgetUnnamedLesson()
        {
            if (Key is not null)
            {
                Forgotten = true;
            }
        }
    }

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
        if (_lessons.TryGetValue(Key(request), out var lessons))
        {
            if (lessons.HasFlag(Lessons.DropEffort))
            {
                request.ReasoningEffort = null;
            }
            else if (lessons.HasFlag(Lessons.EffortNoneForTools) && HasTools(request))
            {
                request.ReasoningEffort = ChatReasoningEffort.None;
            }
        }

        if (request.ReasoningEffort is { } asked && _values.TryGetValue(ValueKey(request, asked), out var instead))
        {
            request.ReasoningEffort = instead;
        }
    }

    /// <summary>
    /// When <paramref name="failure"/> is one of the three refusals for this <paramref name="request"/>: changes the request to the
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
            return TryAdaptValue(request, text, warnings);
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

    /// <summary>
    /// When <paramref name="failure"/> is a 400 that names nothing and the request asks for an effort above <c>none</c>: moves the
    /// effort to its neighbour (see the class remarks), once per call, and notes it in <paramref name="call"/>; the sampling
    /// values left out for the same 400 were not the cure, so their lesson is forgotten. False for anything else.
    /// </summary>
    public static bool TryAdaptUnnamed(
        ChatCompletionRequest request, Exception failure, Call call, SamplingParameterNegotiation.Call sampling)
    {
        if (call.Key is not null
            || request.ReasoningEffort is not { } asked
            || asked == ChatReasoningEffort.None
            || asked != call.CallerValue
            || failure is not ProviderHttpException { StatusCode: HttpStatusCode.BadRequest } refusal
            || !BadRequestText.NamesNothing(refusal, BadRequestText.Read(refusal)))
        {
            return false;
        }

        var moved = CoreValues.Where(value => value != asked)
            .OrderBy(value => Math.Abs((int)value - (int)asked)).ThenBy(value => (int)value).First();
        call.Key = ValueKey(request, asked);
        call.Asked = asked;
        call.Moved = moved;
        sampling.ForgetUnnamedLesson();
        request.ReasoningEffort = moved;
        return true;
    }

    /// <summary>
    /// The call was answered: a move made for a 400 that named nothing is remembered when it was the last change, and the call
    /// says so in <paramref name="warnings"/> - every call that carried such a move, the first one that taught it included.
    /// </summary>
    public void Answered(Call call, List<MessageWarning> warnings)
    {
        if (call.Key is not { } key)
        {
            return;
        }

        if (call.Forgotten)
        {
            warnings.Add(MessageWarning.ReasoningEffortAdapted(
                $"The server refused this call without saying why; it was sent again with reasoning_effort {Wire(call.Moved)} instead of {Wire(call.Asked)}, among other changes. The move is not remembered: the next call asks for {Wire(call.Asked)} again."));
            return;
        }

        if (_values.TryAdd(key, call.Moved))
        {
            warnings.Add(MessageWarning.ReasoningEffortAdapted(
                $"The server refused reasoning_effort {Wire(call.Asked)} for this model without saying why; this call was sent again with {Wire(call.Moved)} and was answered, and so will calls to this model that ask for {Wire(call.Asked)}."));
        }
    }

    // The value refusal: the server names the values it takes. Moves the request to the nearest of them; false when the request
    // already asks for a listed value (it would fail the same way again) or when no list can be read.
    private bool TryAdaptValue(ChatCompletionRequest request, string text, List<MessageWarning>? warnings)
    {
        if (request.ReasoningEffort is not { } asked || !text.Contains("reasoning_effort", StringComparison.Ordinal))
        {
            return false;
        }

        var supported = ReadSupportedValues(text);
        if (supported.Count == 0 || supported.Contains(asked))
        {
            return false;
        }

        var nearest = supported.OrderBy(value => Math.Abs((int)value - (int)asked)).ThenBy(value => (int)value).First();
        request.ReasoningEffort = nearest;
        if (_values.TryAdd(ValueKey(request, asked), nearest))
        {
            warnings?.Add(MessageWarning.ReasoningEffortAdapted(
                $"The server does not take reasoning_effort {Wire(asked)} for this model; this call was sent again with {Wire(nearest)}, the nearest value it takes, and so will calls to this model that ask for {Wire(asked)}."));
        }

        return true;
    }

    private static HashSet<ChatReasoningEffort> ReadSupportedValues(string text)
    {
        var values = new HashSet<ChatReasoningEffort>();
        var plain = text.Replace("\\", string.Empty, StringComparison.Ordinal); // the body is JSON: a quote inside its message is escaped
        foreach (var marker in ValueListMarkers)
        {
            var at = plain.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            var tail = plain[(at + marker.Length)..];
            var end = tail.IndexOf('.', StringComparison.Ordinal);
            tail = tail[..Math.Min(end < 0 ? tail.Length : end, ValueListWindow)];
            foreach (Match word in QuotedWord.Matches(tail))
            {
                if (Enum.TryParse<ChatReasoningEffort>(word.Groups[1].Value, ignoreCase: true, out var value))
                {
                    values.Add(value);
                }
            }

            break;
        }

        return values;
    }

    private static string Wire(ChatReasoningEffort value) => value.ToString().ToLowerInvariant();

    // The tool refusal names tools, reasoning, and the way out (none).
    private static bool AsksForNoneWithTools(string text) =>
        text.Contains("tool", StringComparison.Ordinal)
        && text.Contains("reasoning", StringComparison.Ordinal)
        && text.Contains("none", StringComparison.Ordinal);

    private static bool HasTools(ChatCompletionRequest request) => request.Tools?.Any() == true;

    private static string Key(ChatCompletionRequest request) => request.Model ?? string.Empty;

    private static string ValueKey(ChatCompletionRequest request, ChatReasoningEffort asked) => $"{Key(request)}\n{asked}";
}
