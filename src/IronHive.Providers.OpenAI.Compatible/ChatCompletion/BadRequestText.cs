using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IronHive.Abstractions.Exceptions;

namespace IronHive.Providers.OpenAI.Compatible.ChatCompletion;

/// <summary>
/// How the negotiations read a 400 from a Chat Completions server: what it says, and whether it names anything at all.
/// One reading for all of them, so that «names nothing» means the same for each.
/// </summary>
internal static class BadRequestText
{
    /// <summary>The request fields a negotiation may leave out - a 400 naming one of them is about that field.</summary>
    private static readonly string[] NegotiatedFields =
    [
        SamplingParameterNegotiation.Temperature,
        SamplingParameterNegotiation.TopP,
        SamplingParameterNegotiation.TopK,
        ResponseFormatNegotiation.ResponseFormat,
        "reasoning_effort",
    ];

    /// <summary>
    /// What the server said: the error message of a JSON body (<see cref="ProviderHttpException"/>'s message is that message,
    /// or a status line when the body has none), and the whole body only when it is not JSON - a server that echoes the request
    /// back must not be read with the caller's own prompt text. Lower-cased; a quote is no longer escaped.
    /// </summary>
    public static string Read(ProviderHttpException refusal)
    {
        var text = refusal.Message;
        if (refusal.ResponseBody is { Length: > 0 } body && !IsJson(body))
        {
            text = $"{text} {body}";
        }

        return text.ToLowerInvariant().Replace("\\", string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// The 400 says nothing about what it refused: no quoted name in <paramref name="text"/> (from <see cref="Read"/>), no
    /// negotiated field named in it, and no <c>param</c> in its JSON body. A text that names something («The model `x` does
    /// not exist», «'max_tokens' is too large») is about that.
    /// </summary>
    public static bool NamesNothing(ProviderHttpException refusal, string text)
    {
        if (QuotedName.IsMatch(text) || NegotiatedFields.Any(name => MentionsName(text, name)))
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
}
