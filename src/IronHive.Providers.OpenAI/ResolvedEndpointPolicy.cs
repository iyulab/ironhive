using System.ClientModel.Primitives;
using IronHive.Abstractions.Http;

namespace IronHive.Providers.OpenAI;

/// <summary>
/// Sends each request to the address the config answers now, with the key read together with it
/// (<see cref="OpenAIConfig.ResolveEndpoint"/>): the vendor client was built with one endpoint, and the request it assembled
/// is moved from that endpoint to the current one. Runs after the SDK's credential policy, so the key it writes is the one
/// that goes out, in whatever placement the config names. A retry passes through again and reads the pair again.
/// </summary>
internal sealed class ResolvedEndpointPolicy(OpenAIConfig config, Uri builtEndpoint, CredentialPlacement placement) : PipelinePolicy
{
    private readonly string _built = builtEndpoint.AbsoluteUri;

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Apply(message);
        ProcessNext(message, pipeline, currentIndex);
    }

    public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Apply(message);
        return ProcessNextAsync(message, pipeline, currentIndex);
    }

    private void Apply(PipelineMessage message)
    {
        var request = message.Request;

        // Every pass starts from the URI the SDK built, not from the one an earlier try was moved to: a retry passes through
        // here again, and the address may have moved (or moved back) during the backoff.
        if (!message.TryGetProperty(typeof(ResolvedEndpointPolicy), out var stored) || stored is not string built)
        {
            built = request.Uri?.AbsoluteUri
                ?? throw new InvalidOperationException("The OpenAI client assembled a request without a URI.");
            message.SetProperty(typeof(ResolvedEndpointPolicy), built);
        }

        // A request that cannot be moved to the current address must not carry the current key to the old one.
        if (!built.StartsWith(_built, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"The request to '{built}' is not under the provider's endpoint '{_built}', so it cannot follow the configured " +
                "base URL resolver; it is not sent.");

        var (address, key) = config.ResolveEndpoint();
        request.Uri = new Uri(new Uri(address.EnsureSuffix('/')).AbsoluteUri + built[_built.Length..]);

        var headers = request.Headers;
        headers.Remove(CredentialPlacement.AuthorizationHeader);
        headers.Remove(placement.Header);
        if (!string.IsNullOrWhiteSpace(key))
            headers.Set(placement.Header, placement.FormatValue(key));
    }
}
