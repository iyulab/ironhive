using IronHive.Abstractions.Messages;
using IronHive.Providers.OpenAI.Compatible.ChatCompletion;

namespace IronHive.Providers.OpenAI.Compatible;

/// <summary>
/// Message generator for a generic OpenAI-compatible endpoint. Delegates to
/// <see cref="ChatCompletionMessageGenerator"/> (Chat Completions surface) over the resolved <c>/v1</c> base URL.
/// <see cref="OpenAICompatibleConfig.ApiKeyResolver"/> is asked on every request by the client itself. With
/// <see cref="OpenAICompatibleConfig.BaseUrlResolver"/> set, the endpoint is re-resolved per request and the inner
/// generator is swapped when it changes; a request still on its way to the old endpoint keeps that endpoint's key.
/// <para>
/// Also serves GPUStack: <see cref="GpuStack.GpuStackConfig.ToOpenAICompatible"/> converts a
/// <see cref="GpuStack.GpuStackConfig"/> into an <see cref="OpenAICompatibleConfig"/> targeting
/// its <see cref="GpuStack.GpuStackConfig.Path"/>, so this one class covers both rather than a GPUStack-specific duplicate.
/// </para>
/// </summary>
public class OpenAICompatibleMessageGenerator : IMessageGenerator
{
    private readonly OpenAICompatibleConfig _config;

    private string _lastBaseUrl;
    private ChatCompletionMessageGenerator _inner;
    private readonly Lock _lock = new();

    public OpenAICompatibleMessageGenerator(OpenAICompatibleConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        // The address first: if it moves while the generator is built, the next request sees a change and builds again.
        _lastBaseUrl = config.ResolveBaseUrl();
        _inner = CreateInner(config);
    }

    /// <summary>
    /// The output-length parameter the inner generator will actually send. Exposed so the hand-off
    /// from configuration is observable: a setting that never reaches the wire is the same silent
    /// no-op it was introduced to fix.
    /// </summary>
    public TokenLimitParameter EffectiveTokenLimitParameter => GetOrUpdateInner().TokenLimitParameter;

    // The one place the inner generator is built, at construction and whenever the base URL resolver yields a new endpoint:
    // a setting copied in only one of two places is lost on the first rebuild. A rotating key needs no rebuild.
    private static ChatCompletionMessageGenerator CreateInner(OpenAICompatibleConfig config) =>
        new(config.ToOpenAI())
        {
            TokenLimitParameter = config.TokenLimitParameter,
            CarryImageToolResultsAsUserMessage = config.CarryImageToolResultsAsUserMessage,
            InstructionsPlacement = config.InstructionsPlacement,
            StripNullFromSchemaTypeLists = config.StripNullFromSchemaTypeLists,
        };

    private ChatCompletionMessageGenerator GetOrUpdateInner()
    {
        if (_config.BaseUrlResolver == null)
            return _inner;

        var current = _config.ResolveBaseUrl();
        if (current == _lastBaseUrl)
            return _inner;

        lock (_lock)
        {
            current = _config.ResolveBaseUrl();
            if (current == _lastBaseUrl)
                return _inner;

            _inner = CreateInner(_config);
            _lastBaseUrl = current;
        }

        return _inner;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _inner.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc/>
    public Task<MessageResponse> GenerateMessageAsync(
        MessageGenerationRequest request,
        CancellationToken cancellationToken = default)
        => GetOrUpdateInner().GenerateMessageAsync(request, cancellationToken);

    /// <inheritdoc/>
    public IAsyncEnumerable<StreamingMessageResponse> GenerateStreamingMessageAsync(
        MessageGenerationRequest request,
        CancellationToken cancellationToken = default)
        => GetOrUpdateInner().GenerateStreamingMessageAsync(request, cancellationToken);

    /// <inheritdoc/>
    public Task<int> CountTokensAsync(
        MessageGenerationRequest request,
        CancellationToken cancellationToken = default)
        => GetOrUpdateInner().CountTokensAsync(request, cancellationToken);
}
