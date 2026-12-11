using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;

namespace IronHive.Providers.OpenAI.Compatible.ChatCompletion;

/// <summary>
/// What a Chat Completions server says about a sampling parameter (<c>temperature</c>, <c>top_p</c>, <c>top_k</c>) when it
/// answers 400, and the retry that follows. Some models take only their default sampling and refuse the parameter, or any
/// value of it other than the default:
/// <list type="bullet">
/// <item>«`temperature` is deprecated for this model.»</item>
/// <item>«Unsupported value: 'temperature' does not support 0 with this model. Only the default (1) is supported.»</item>
/// <item>«Unsupported parameter: 'top_p' is not supported with this model.»</item>
/// </list>
/// (The two «Unsupported …» texts are what Chat Completions answered for gpt-6.1-sol and gpt-6-astra; gpt-4o-mini took both
/// values there. The model-by-model table of the Responses API lives with the OpenAI provider, not here.)
/// Other models take <c>temperature</c> or <c>top_p</c> but not the two together («`temperature` and `top_p` cannot both be
/// specified for this model. Please use only one.»): there <c>temperature</c> stays and <c>top_p</c> is left out.
/// Whether a model refuses is a fact of the endpoint and the model together (a gateway in front of the same model may drop the
/// value itself and answer 200), so there is no table of model ids here: the refusal is read from the 400, the request goes
/// again without the named parameter, and - once that request was answered - it is remembered for this endpoint (one
/// generator), model and whether the request reasons, so only the first call pays the extra round trip. Reasoning is part of
/// the key because some models give the same refusal only while reasoning is on and take the value once it is off. A refused <b>value</b> is answered by leaving the parameter out as well - unlike
/// <c>reasoning_effort</c>, leaving it out lands on the one value such a model takes (its default).
/// <para>
/// A 400 that names nothing at all (no parameter, no quoted name - a gateway that does not pass the vendor's message on answers
/// «The upstream rejected the request») while the request carries sampling values is answered once: the request goes again
/// without all of them. Only when that request is answered is the refusal remembered and reported, so a 400 that had another
/// cause teaches nothing and surfaces from the second request.
/// </para>
/// <para>
/// A 400 that names the parameter without refusing it for the model (a value out of range, a malformed value) is not answered:
/// it surfaces as it is. The refusal is read from the error message of a JSON body, not from the whole body - a server that
/// echoes the request back must not teach a lesson with the caller's own prompt text; only a body that is not JSON is read whole.
/// </para>
/// </summary>
internal sealed class SamplingParameterNegotiation
{
    public const string Temperature = "temperature";
    public const string TopP = "top_p";
    public const string TopK = "top_k";

    // The order the parameters are named in a warning.
    private static readonly string[] Names = [Temperature, TopP, TopK];

    private static readonly Dictionary<string, Regex> Refusals = Names.ToDictionary(name => name, BuildRefusal, StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, Refused> _refused = new(StringComparer.Ordinal);

    [Flags]
    internal enum Refused
    {
        None = 0,
        Temperature = 1,
        TopP = 2,
        TopK = 4,

        // top_p only when temperature is sent as well.
        TopPNextToTemperature = 8,
    }

    // What leftOut holds for a top_p that was left out only because temperature is sent - Report reads it for the wording.
    private const string TopPNextToTemperatureMark = "top_p+temperature";

    /// <summary>What one call left out and what it learned on the way - the lessons are kept only when the call is answered.</summary>
    public sealed class Call
    {
        internal List<string> LeftOut { get; } = [];

        internal List<(string Key, Refused Refused)> Learned { get; } = [];

        // A 400 that named nothing was answered by leaving every sampling value out - once per call.
        internal bool ResentWithoutSampling { get; set; }
    }

    /// <summary>
    /// Leaves out of <paramref name="request"/> what this model is already known to refuse in the request's reasoning state.
    /// Call it after the reasoning negotiation has shaped the request.
    /// </summary>
    public Call Begin(ChatCompletionRequest request)
    {
        var call = new Call();
        ApplyKnown(request, call);
        return call;
    }

    /// <summary>
    /// When <paramref name="failure"/> is a 400 that refuses, for this model, a sampling parameter <paramref name="request"/>
    /// carries: leaves that parameter out and notes it in <paramref name="call"/>. False for anything else - the caller
    /// rethrows - including a refusal of a parameter the request does not carry (it would fail the same way again).
    /// Nothing is remembered yet: <see cref="Answered"/> does that.
    /// </summary>
    public static bool TryAdapt(ChatCompletionRequest request, Exception failure, Call call)
    {
        if (failure is not ProviderHttpException { StatusCode: HttpStatusCode.BadRequest } refusal)
        {
            return false;
        }

        var text = RefusalText(refusal);
        var named = Refused.None;
        foreach (var name in Names)
        {
            if (Carries(request, name) && Refusals[name].IsMatch(text))
            {
                named |= Flag(name);
            }
        }

        if (request.Temperature is not null && request.TopP is not null && OnlyOneOfTheTwo.IsMatch(text))
        {
            named |= Refused.TopPNextToTemperature;
        }

        if (named == Refused.None)
        {
            // Nothing named: every sampling value the request carries is left out, once. What the server refused is not
            // known, so the lesson covers all of them - and is kept only if the request is then answered.
            named = CarriedFlags(request);
            if (named == Refused.None || call.ResentWithoutSampling || !NamesNothing(refusal, text))
            {
                return false;
            }

            call.ResentWithoutSampling = true;
        }

        // The key is the request that was refused: the reasoning negotiation may move the effort before the next send.
        call.Learned.Add((Key(request), named));
        Drop(request, named, call.LeftOut);
        return true;
    }

    /// <summary>
    /// The request another negotiation just changed goes again: what is known for its new shape is left out before it does.
    /// </summary>
    public void Reapply(ChatCompletionRequest request, Call call) => ApplyKnown(request, call);

    /// <summary>
    /// The call was answered: what it learned is remembered - a retry that failed as well leaves no lesson - and the one
    /// warning of the call is added to <paramref name="warnings"/> when a caller-set parameter was left out of it.
    /// </summary>
    public void Answered(string? model, Call call, List<MessageWarning> warnings)
    {
        foreach (var (key, refused) in call.Learned)
        {
            _refused.AddOrUpdate(key, refused, (_, current) => current | refused);
        }

        var leftOut = call.LeftOut;
        if (leftOut.Count == 0)
        {
            return;
        }

        string[] names = [.. Names.Where(name => leftOut.Contains(name) || (name == TopP && leftOut.Contains(TopPNextToTemperatureMark)))];
        // The condition is named only when it is the whole story: top_p alone, left out because temperature was sent.
        var onlyThePair = names.Length == 1 && !leftOut.Contains(TopP) && leftOut.Contains(TopPNextToTemperatureMark);
        warnings.Add(MessageWarning.SamplingParametersNotApplied(
            model ?? string.Empty, names, onlyThePair ? MessageWarning.TogetherWithTemperature : null));
    }

    private void ApplyKnown(ChatCompletionRequest request, Call call)
    {
        if (_refused.TryGetValue(Key(request), out var refused))
        {
            Drop(request, refused, call.LeftOut);
        }
    }

    // What the server said: the error message of a JSON body (ProviderHttpException.Message is that message, or a status line
    // when the body has none), and the whole body only when it is not JSON. Lower-cased; a quote is no longer escaped.
    private static string RefusalText(ProviderHttpException refusal)
    {
        var text = refusal.Message;
        if (refusal.ResponseBody is { Length: > 0 } body && !IsJson(body))
        {
            text = $"{text} {body}";
        }

        return text.ToLowerInvariant().Replace("\\", string.Empty, StringComparison.Ordinal);
    }

    // The 400 says nothing about what it refused: no quoted name in its text, no sampling parameter named in it, and no
    // «param» in its JSON body. A text that names something («The model `x` does not exist», «'max_tokens' is too large»)
    // is about that, not about sampling.
    private static bool NamesNothing(ProviderHttpException refusal, string text)
    {
        if (QuotedName.IsMatch(text) || Names.Any(name => MentionsName(text, name)))
        {
            return false;
        }

        return refusal.ResponseBody is not { Length: > 0 } body || !IsJson(body) || !HasParam(JsonNode.Parse(body));
    }

    private static bool MentionsName(string text, string name) =>
        Regex.IsMatch(text, $"(?<![a-z0-9_.]){Regex.Escape(name)}(?![a-z0-9_])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool HasParam(JsonNode? node) => node is JsonObject json
        && ((json["param"] is JsonValue param && param.GetValueKind() == JsonValueKind.String && param.GetValue<string>().Length > 0)
            || HasParam(json["error"]));

    // A name in backticks or quotes: `x`, 'x', "x".
    private static readonly Regex QuotedName = new(
        @"[`'""][a-z0-9_.:/\-]+[`'""]", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static Refused CarriedFlags(ChatCompletionRequest request) =>
        (request.Temperature is not null ? Refused.Temperature : Refused.None)
        | (request.TopP is not null ? Refused.TopP : Refused.None)
        | (request.TopK is not null ? Refused.TopK : Refused.None);

    private static bool IsJson(string body)
    {
        try
        {
            return JsonNode.Parse(body) is JsonObject or JsonArray;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Drop(ChatCompletionRequest request, Refused refused, List<string> leftOut)
    {
        if (refused.HasFlag(Refused.Temperature) && request.Temperature is not null)
        {
            request.Temperature = null;
            Add(leftOut, Temperature);
        }

        if (refused.HasFlag(Refused.TopP) && request.TopP is not null)
        {
            request.TopP = null;
            Add(leftOut, TopP);
        }

        if (refused.HasFlag(Refused.TopK) && request.TopK is not null)
        {
            request.TopK = null;
            Add(leftOut, TopK);
        }

        // After temperature above: a model that refuses temperature outright is sent top_p alone.
        if (refused.HasFlag(Refused.TopPNextToTemperature) && request.Temperature is not null && request.TopP is not null)
        {
            request.TopP = null;
            Add(leftOut, TopPNextToTemperatureMark);
        }
    }

    private static void Add(List<string> leftOut, string name)
    {
        if (!leftOut.Contains(name))
        {
            leftOut.Add(name);
        }
    }

    private static bool Carries(ChatCompletionRequest request, string name) => name switch
    {
        Temperature => request.Temperature is not null,
        TopP => request.TopP is not null,
        _ => request.TopK is not null,
    };

    private static Refused Flag(string name) => name switch
    {
        Temperature => Refused.Temperature,
        TopP => Refused.TopP,
        _ => Refused.TopK,
    };

    // A refusal says the model does not take the parameter (or any value but the default): the name, bare or quoted with
    // backticks or quotes, directly followed by «is deprecated» / «is not supported» / «does not support», or directly
    // preceded by «unsupported parameter» and its kin. Wording about the value alone («must be between 0 and 2», «invalid
    // value») is not a refusal.
    private static Regex BuildRefusal(string name)
    {
        const string quote = "['\"`]?";
        var bare = $"(?<![a-z0-9_.]){quote}{Regex.Escape(name)}{quote}(?![a-z0-9_])";
        var pattern =
            $@"{bare}\s+(?:is\s+deprecated|is\s+not\s+supported|is\s+unsupported|isn't\s+supported|does\s+not\s+support)"
            + $@"|(?:unsupported|unknown|unrecognized|unexpected)\s+(?:parameter|field|request\s+argument)s?(?:\s+supplied)?\s*:?\s*{bare}";
        return new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    // «`temperature` and `top_p` cannot both be specified for this model. Please use only one.» - in either order.
    private static readonly Regex OnlyOneOfTheTwo = new(
        @"['""`]?(?:temperature|top_p)['""`]?\s+and\s+['""`]?(?:temperature|top_p)['""`]?\s+(?:cannot|can't|can\s+not|may\s+not|must\s+not)\s+both\s+be\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // Model and whether the request reasons (an effort above none is sent).
    private static string Key(ChatCompletionRequest request) =>
        $"{request.Model}\n{(request.ReasoningEffort is not null and not ChatReasoningEffort.None ? "reasons" : "plain")}";
}
