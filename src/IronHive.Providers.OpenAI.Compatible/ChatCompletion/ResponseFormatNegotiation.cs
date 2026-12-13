using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using IronHive.Abstractions.Exceptions;
using IronHive.Abstractions.Messages;

namespace IronHive.Providers.OpenAI.Compatible.ChatCompletion;

/// <summary>
/// What a Chat Completions server says about <c>response_format</c> (JSON mode, or a JSON schema) when it answers 400, and
/// the retry that follows. Some models do not take a response format at all, and a gateway in front of such a model may pass
/// the refusal on as a 400 that names nothing («The upstream rejected the request (HTTP 400).»); the model answers the same
/// prompt without the format.
/// <list type="bullet">
/// <item>A 400 that refuses the field for the model («'response_format' is not supported with this model», «Unsupported
/// parameter: 'response_format'») is answered by leaving the format out.</item>
/// <item>A 400 that names nothing is answered once per call by leaving the format out - after the sampling values, which
/// <see cref="SamplingParameterNegotiation"/> leaves out first, and after the reasoning effort, which
/// <see cref="ReasoningEffortNegotiation"/> moves next. When the call is then answered, only the format is remembered: the 400
/// outlived those changes, so their lessons are forgotten (<see cref="SamplingParameterNegotiation.Call.ForgetUnnamedLesson"/>,
/// <see cref="ReasoningEffortNegotiation.Call.ForgetUnnamedLesson"/>) and the next call finds out on its own.</item>
/// </list>
/// A refusal is remembered for this endpoint (one generator), model, whether the request reasons and the format's kind
/// (<c>json_object</c>, <c>json_schema</c> - a server may take one and not the other), and only once a request without the
/// format was answered. A 400 about the format's value (a schema the server cannot read) is not answered: it surfaces.
/// A refused <c>json_schema</c> is not sent again as <c>json_object</c>: the format is only left out.
/// </summary>
internal sealed class ResponseFormatNegotiation
{
    public const string ResponseFormat = "response_format";

    private static readonly Regex Refusal = SamplingParameterNegotiation.BuildRefusal(ResponseFormat);

    private readonly ConcurrentDictionary<string, bool> _refused = new(StringComparer.Ordinal);

    /// <summary>What one call left out and what it learned on the way - the lesson is kept only when the call is answered.</summary>
    public sealed class Call
    {
        internal string? LeftOut { get; set; }

        internal string? Learned { get; set; }

        // A 400 that named nothing was answered by leaving the format out - once per call.
        internal bool ResentWithoutFormat { get; set; }
    }

    /// <summary>Leaves the format out of <paramref name="request"/> when this model is already known to refuse it.</summary>
    public Call Begin(ChatCompletionRequest request)
    {
        var call = new Call();
        ApplyKnown(request, call);
        return call;
    }

    /// <summary>The request another negotiation just changed goes again: what is known for its new shape is applied.</summary>
    public void Reapply(ChatCompletionRequest request, Call call) => ApplyKnown(request, call);

    /// <summary>
    /// When <paramref name="failure"/> is a 400 that refuses the response format for this model - or names nothing, and the
    /// sampling values are already out of the request - leaves the format out and notes it in <paramref name="call"/>.
    /// False for anything else: the caller rethrows. Nothing is remembered yet: <see cref="Answered"/> does that.
    /// </summary>
    public static bool TryAdapt(
        ChatCompletionRequest request,
        Exception failure,
        Call call,
        SamplingParameterNegotiation.Call sampling,
        ReasoningEffortNegotiation.Call effort)
    {
        if (request.ResponseFormat is null
            || failure is not ProviderHttpException { StatusCode: HttpStatusCode.BadRequest } refusal)
        {
            return false;
        }

        var text = BadRequestText.Read(refusal);
        if (!Refusal.IsMatch(text))
        {
            if (call.ResentWithoutFormat || !BadRequestText.NamesNothing(refusal, text))
            {
                return false;
            }

            // The sampling values were left out and the effort moved for the same unnamed 400 and it came back: they were not the cause.
            call.ResentWithoutFormat = true;
            sampling.ForgetUnnamedLesson();
            effort.ForgetUnnamedLesson();
        }

        call.Learned = Key(request);
        Drop(request, call);
        return true;
    }

    /// <summary>
    /// The call was answered: what it learned is remembered, and when the caller's format was left out of it, the call's
    /// warning is added to <paramref name="warnings"/>.
    /// </summary>
    public void Answered(string? model, Call call, List<MessageWarning> warnings)
    {
        if (call.Learned is { } key)
        {
            _refused[key] = true;
        }

        if (call.LeftOut is { } kind)
        {
            warnings.Add(MessageWarning.ResponseFormatNotApplied(model ?? string.Empty, kind));
        }
    }

    private void ApplyKnown(ChatCompletionRequest request, Call call)
    {
        if (request.ResponseFormat is not null && _refused.ContainsKey(Key(request)))
        {
            Drop(request, call);
        }
    }

    private static void Drop(ChatCompletionRequest request, Call call)
    {
        call.LeftOut = request.ResponseFormat!.Type;
        request.ResponseFormat = null;
    }

    // Model, whether the request reasons (an effort above none is sent), and the kind of format.
    private static string Key(ChatCompletionRequest request) =>
        $"{request.Model}\n{(request.ReasoningEffort is not null and not ChatReasoningEffort.None ? "reasons" : "plain")}\n{request.ResponseFormat?.Type}";
}
