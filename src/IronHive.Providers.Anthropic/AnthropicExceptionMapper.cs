using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anthropic.Exceptions;
using Anthropic.Models;
using IronHive.Abstractions.Exceptions;

namespace IronHive.Providers.Anthropic;

/// <summary>
/// Normalizes Anthropic SDK errors — an HTTP error, or an <c>event: error</c> inside a stream that had already started —
/// to IronHive domain exceptions. Currently covers
/// context-window overflow (invalid_request_error with message "prompt is too long:
/// X tokens > Y maximum") -> <see cref="ContextOverflowException"/>, a billing refusal -> <see cref="BillingException"/>,
/// a rate limit -> <see cref="RateLimitException"/>, any other error inside a stream (<c>overloaded_error</c>,
/// <c>api_error</c>) -> <see cref="ProviderResponseException"/>, any other HTTP error (an invalid key, an unknown model, a
/// server error) -> <see cref="ProviderHttpException"/>, and a request that
/// was cut short by the SDK's own network timeout -> <see cref="TimeoutException"/>, and a response the connection ended
/// early -> the runtime's own <see cref="HttpIOException"/>. Each exception's message is the
/// error body's <c>error.message</c> (the body itself only when it has none) and the body is its <c>ResponseBody</c>.
/// </summary>
internal static partial class AnthropicExceptionMapper
{
    /// <summary>
    /// Returns the normalized exception when <paramref name="exception"/> matches a known
    /// error shape; otherwise null (leaving the original exception to propagate). Gates
    /// structurally on the SDK's <c>ErrorType</c> (<see cref="AnthropicApiException"/> over HTTP,
    /// <see cref="AnthropicSseException"/> inside a stream) — not a base-type catch-all — and reads the
    /// message from the error body (<c>ResponseBody</c>, or the event data the SSE exception carries),
    /// not <c>.Message</c>, a sentence the SDK composes from the status, the request id and the path.
    /// </summary>
    public static Exception? Map(Exception exception, CancellationToken cancellationToken = default)
    {
        if (IsTimeout(exception, cancellationToken, out var timeout))
            return timeout;

        // A connection that ended inside a response body. The SDK (13.16+) wraps the runtime's exception twice; every other
        // provider surfaces it as it is, and a caller's retry rule reads that type. The middle HttpRequestException is the
        // SDK's and names no error; one that failed before the response started names its own (ResponseEnded,
        // ConnectionError, ...) and keeps the SDK's exception, as before.
        if (exception is AnthropicIOException
            {
                InnerException: HttpRequestException { HttpRequestError: HttpRequestError.Unknown, InnerException: HttpIOException cut }
            })
        {
            return cut;
        }

        if (IsContextOverflow(exception, out var overflow))
            return overflow;

        if (IsBilling(exception, out var billing))
            return billing;

        if (IsRateLimit(exception, out var rateLimit))
            return rateLimit;

        // An error event after the stream started that none of the above recognised (overloaded_error, api_error, …):
        // it ended the response all the same.
        if (exception is AnthropicSseException sse)
            return StreamError(sse);

        // Any other HTTP error: the status and the provider's sentence, not the sentence the SDK composes around it.
        if (exception is AnthropicApiException apiEx && ReadError(apiEx) is var (_, body, message, _))
        {
            return new ProviderHttpException(message, apiEx.StatusCode, apiEx)
            {
                ErrorCode = ErrorTypeText(body),
                ResponseBody = body,
            };
        }

        return null;
    }

    /// <summary>
    /// Whether the API refused a thinking block because something before it changed since the model produced it. The error has
    /// no code of its own; the vendor documents this sentence as the part of the message to recognise it by.
    /// </summary>
    public static bool IsThinkingBoundToOtherContent(AnthropicApiException exception)
        => exception.StatusCode == System.Net.HttpStatusCode.BadRequest
           && ReadError(exception) is var (_, _, message, _)
           && message.Contains("block is bound to a different conversation", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the API refused a thinking block as not its own: the signature (or redacted data) does not verify at all.</summary>
    public static bool IsThinkingSignatureInvalid(AnthropicApiException exception)
        => exception.StatusCode == System.Net.HttpStatusCode.BadRequest
           && ReadError(exception) is var (_, _, message, _)
           && message.Contains("Invalid `", StringComparison.OrdinalIgnoreCase)
           && message.Contains("thinking` block", StringComparison.OrdinalIgnoreCase)
           && !IsThinkingBoundToOtherContent(exception);

    /// <summary>Whether the endpoint does not take <c>thinking.block_binding</c> or the beta it needs.</summary>
    public static bool IsBlockBindingRefused(AnthropicApiException exception)
        => exception.StatusCode == System.Net.HttpStatusCode.BadRequest
           && ReadError(exception) is var (_, _, message, _)
           && (message.Contains("block_binding", StringComparison.OrdinalIgnoreCase)
               || message.Contains("anthropic-beta", StringComparison.OrdinalIgnoreCase)
               || message.Contains("beta flag", StringComparison.OrdinalIgnoreCase));

    /// <summary>The block an error names (<c>messages.3.content.0: ...</c>), or null when it names none.</summary>
    public static (int Message, int Block)? RefusedBlock(AnthropicApiException exception)
        => ReadError(exception) is var (_, _, message, _) && BlockPath().Match(message) is { Success: true } path
            ? (int.Parse(path.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(path.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;

    [GeneratedRegex(@"^messages\.(\d{1,6})\.content\.(\d{1,6})\b", RegexOptions.CultureInvariant)]
    private static partial Regex BlockPath();

    /// <summary>
    /// The error body, type and sentence of an Anthropic error, wherever it arrived: an HTTP error
    /// (<see cref="AnthropicApiException"/>, body in <c>ResponseBody</c>) or an <c>event: error</c> inside a stream that had
    /// already started (<see cref="AnthropicSseException"/>, body in <c>Body</c> and no status). The sentence is the
    /// body's <c>error.message</c>, or the body when it has none (a gateway that answers in plain text). Null for anything else.
    /// </summary>
    private static (ErrorType? Type, string Body, string Message, System.Net.HttpStatusCode? Status)? ReadError(Exception exception)
    {
        var (type, body, status) = exception switch
        {
            // ApiEnum.Value() is (ErrorType)(-1) for a name the SDK does not know, which matches none of the cases below.
            AnthropicApiException apiEx => (apiEx.Type?.Value(), apiEx.ResponseBody ?? apiEx.Message, (System.Net.HttpStatusCode?)apiEx.StatusCode),
            AnthropicSseException sse => (sse.Type?.Value(), SseBody(sse), null),
            _ => (null, (string?)null, null),
        };
        if (body is null)
            return null;
        return (type, body, ErrorField(body, "message") is { Length: > 0 } sentence ? sentence : body, status);
    }

    // The event's data as the vendor sent it. The exception's own message is a sentence the SDK composes, not the body.
    private static string SseBody(AnthropicSseException sse)
        => sse.Body.ValueKind == JsonValueKind.Undefined ? sse.Message : sse.Body.GetRawText();

    private static ProviderResponseException StreamError(AnthropicSseException sse)
    {
        var body = SseBody(sse);
        var message = ErrorField(body, "message");
        var type = ErrorField(body, "type");
        return new ProviderResponseException(message is { Length: > 0 } ? message : body, sse)
        {
            ErrorCode = type,
            EquivalentStatusCode = StatusOfErrorType(type),
            ResponseBody = body,
        };
    }

    // The status Anthropic's error reference gives each error type (platform.claude.com/docs/en/api/errors).
    private static System.Net.HttpStatusCode? StatusOfErrorType(string? type) => type switch
    {
        "invalid_request_error" => System.Net.HttpStatusCode.BadRequest,
        "authentication_error" => System.Net.HttpStatusCode.Unauthorized,
        "billing_error" => System.Net.HttpStatusCode.PaymentRequired,
        "permission_error" => System.Net.HttpStatusCode.Forbidden,
        "not_found_error" => System.Net.HttpStatusCode.NotFound,
        "conflict_error" => System.Net.HttpStatusCode.Conflict,
        "request_too_large" => System.Net.HttpStatusCode.RequestEntityTooLarge,
        "rate_limit_error" => System.Net.HttpStatusCode.TooManyRequests,
        "api_error" => System.Net.HttpStatusCode.InternalServerError,
        "timeout_error" => System.Net.HttpStatusCode.GatewayTimeout,
        "overloaded_error" => (System.Net.HttpStatusCode)529,
        _ => null,
    };

    // The vendor's error.type as written (billing_error, rate_limit_error, or a gateway's own code), from the error body.
    private static string? ErrorTypeText(string body) => ErrorField(body, "type");

    private static string? ErrorField(string body, string name)
    {
        try
        {
            return JsonNode.Parse(body)?["error"]?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The account cannot pay: <c>billing_error</c>, HTTP 402 whatever the body says (a gateway in front of the API may not
    /// send Anthropic's error shape), or the «credit balance is too low» refusal the API has sent as an
    /// <c>invalid_request_error</c> (HTTP 400) — the same condition under its older shape.
    /// </summary>
    private static bool IsBilling(Exception exception, out BillingException? result)
    {
        result = null;
        if (ReadError(exception) is not var (type, body, message, status))
            return false;

        var isBilling = type == ErrorType.BillingError
            || status == System.Net.HttpStatusCode.PaymentRequired
            || (type == ErrorType.InvalidRequestError
                && message.Contains("credit balance is too low", StringComparison.OrdinalIgnoreCase));
        if (!isBilling)
            return false;

        result = new BillingException(message, exception) { StatusCode = status, ErrorCode = ErrorTypeText(body), ResponseBody = body };
        return true;
    }

    /// <summary>
    /// The SDK's internal network timeout cancels the request via its own, unrelated
    /// <see cref="CancellationTokenSource"/>, which surfaces to the caller as a bare
    /// <see cref="OperationCanceledException"/> — indistinguishable from the caller's own
    /// <paramref name="cancellationToken"/> being canceled unless checked here. Only when
    /// that token was NOT the source is this really a timeout.
    /// </summary>
    private static bool IsTimeout(Exception exception, CancellationToken cancellationToken, out TimeoutException? result)
    {
        result = null;
        if (exception is not OperationCanceledException || cancellationToken.IsCancellationRequested)
            return false;

        result = new TimeoutException("The Anthropic request timed out.", exception);
        return true;
    }

    [GeneratedRegex(@"prompt is too long:\s*(\d+) tokens? > (\d+) maximum", RegexOptions.IgnoreCase)]
    private static partial Regex PromptTooLongPattern();

    private static bool IsContextOverflow(Exception exception, out ContextOverflowException? result)
    {
        result = null;
        if (ReadError(exception) is not (ErrorType.InvalidRequestError, var body, var message, _))
            return false;

        if (!message.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase))
            return false;

        int? contextWindow = null;
        int? requestTokens = null;
        if (PromptTooLongPattern().Match(message) is { Success: true } match)
        {
            if (int.TryParse(match.Groups[1].Value, out var requested))
                requestTokens = requested;
            if (int.TryParse(match.Groups[2].Value, out var window))
                contextWindow = window;
        }

        result = new ContextOverflowException(message, exception)
        {
            ContextWindow = contextWindow,
            RequestTokens = requestTokens,
            ErrorCode = ErrorTypeText(body),
            ResponseBody = body,
        };
        return true;
    }

    private static bool IsRateLimit(Exception exception, out RateLimitException? result)
    {
        result = null;
        if (ReadError(exception) is not (ErrorType.RateLimitError, var body, var message, _))
            return false;

        // The SDK exposes no response headers, so anthropic-ratelimit-*/retry-after
        // (see https://platform.claude.com/docs/en/api/rate-limits) aren't reachable here;
        // RetryAfter is left null.
        // TODO(upstream: anthropics/anthropic-sdk-csharp — AnthropicApiException carries no response headers, 12.53.0):
        // read retry-after here once the exception exposes them.
        result = new RateLimitException(message, exception) { ErrorCode = ErrorTypeText(body), ResponseBody = body };
        return true;
    }
}
