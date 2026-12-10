using System.Collections.Concurrent;
using System.Net;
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
/// Other models take <c>temperature</c> or <c>top_p</c> but not the two together («`temperature` and `top_p` cannot both be
/// specified for this model. Please use only one.»): there <c>temperature</c> stays and <c>top_p</c> is left out.
/// Whether a model refuses is a fact of the endpoint and the model together (a gateway in front of the same model may drop the
/// value itself and answer 200), so there is no table of model ids here: the refusal is read from the 400, the request goes
/// again without the named parameter, and that is remembered for this endpoint (one generator) and model, so only the first
/// call pays the extra round trip. A refused <b>value</b> is answered by leaving the parameter out as well - unlike
/// <c>reasoning_effort</c>, leaving it out lands on the one value such a model takes (its default).
/// <para>
/// A 400 that names the parameter without refusing it for the model (a value out of range, a malformed value) is not answered:
/// it surfaces as it is.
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
    private enum Refused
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

    /// <summary>
    /// Leaves out of <paramref name="request"/> what this model is already known to refuse. Each parameter the caller had set
    /// and that was left out is added to <paramref name="leftOut"/>.
    /// </summary>
    public void Apply(ChatCompletionRequest request, ICollection<string> leftOut)
    {
        if (_refused.TryGetValue(Key(request), out var refused))
        {
            Drop(request, refused, leftOut);
        }
    }

    /// <summary>
    /// When <paramref name="failure"/> is a 400 that refuses, for this model, a sampling parameter <paramref name="request"/>
    /// carries: leaves that parameter out, remembers it, and adds its name to <paramref name="leftOut"/>. False for anything
    /// else - the caller rethrows - including a refusal of a parameter the request does not carry (it would fail the same
    /// way again).
    /// </summary>
    public bool TryAdapt(ChatCompletionRequest request, Exception failure, ICollection<string> leftOut)
    {
        if (failure is not ProviderHttpException { StatusCode: HttpStatusCode.BadRequest } refusal)
        {
            return false;
        }

        // The body is JSON: a quote inside its message is escaped.
        var text = $"{refusal.Message} {refusal.ResponseBody}".ToLowerInvariant().Replace("\\", string.Empty, StringComparison.Ordinal);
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
            return false;
        }

        _refused.AddOrUpdate(Key(request), named, (_, current) => current | named);
        Drop(request, named, leftOut);
        return true;
    }

    /// <summary>
    /// Adds the one warning of a call to <paramref name="warnings"/> when any caller-set parameter was left out of it - on the
    /// call that learned the refusal and on every later call the lesson changed.
    /// </summary>
    public static void Report(string? model, ICollection<string> leftOut, List<MessageWarning> warnings)
    {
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

    private static void Drop(ChatCompletionRequest request, Refused refused, ICollection<string> leftOut)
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

    private static void Add(ICollection<string> leftOut, string name)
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

    private static string Key(ChatCompletionRequest request) => request.Model ?? string.Empty;
}
