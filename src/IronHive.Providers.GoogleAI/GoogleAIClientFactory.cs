using IronHive.Abstractions.Http;
using Google.GenAI;
using Google.GenAI.Types;

namespace IronHive.Providers.GoogleAI;

internal static class GoogleAIClientFactory
{
    internal const string UnresolvedKeyPlaceholder = "unresolved";

    internal static Client Create(GoogleAIConfig config)
    {
        return new Client(
            vertexAI: false,
            // No key must not leave the SDK an empty slot: it would fill it from GOOGLE_API_KEY / GEMINI_API_KEY and send that
            // to whatever address this client was pointed at. The placeholder stops the search; the handler
            // (ResolveHttpClientFactory) replaces the header the SDK writes with the resolver's answer, or with none.
            apiKey: config.ResolveApiKey() is { } resolved && !string.IsNullOrWhiteSpace(resolved)
                ? resolved
                : UnresolvedKeyPlaceholder,
            httpOptions: KeepDeveloperApiVersion(
                ResolveHttpOptions(config.HttpOptions, config.Timeout, config.Headers, nameof(GoogleAIConfig), nameof(GoogleAIConfig.ApiKey)),
                System.Environment.GetEnvironmentVariable(ApiVersionEnvironmentVariable)),
            clientOptions: new ClientOptions
            {
                HttpClientFactory = ResolveHttpClientFactory(config)
            });
    }

    /// <summary>The vendor SDK's own switch for the API version (Google.GenAI 2.0.0).</summary>
    internal const string ApiVersionEnvironmentVariable = "GOOGLE_GENAI_API_VERSION";

    /// <summary>
    /// Google.GenAI 2.0.0 changed the Gemini Developer API default from <c>v1beta</c> to <c>v1</c>, where the
    /// <c>*-latest</c> model aliases do not exist. This provider keeps sending what it always sent: <c>v1beta</c>, unless the
    /// configuration's <see cref="HttpOptions.ApiVersion"/> or the environment (<see cref="ApiVersionEnvironmentVariable"/>, which the
    /// SDK reads only while the options leave the version unset) names one. Vertex AI is unaffected by the change and not touched.
    /// </summary>
    internal static HttpOptions KeepDeveloperApiVersion(HttpOptions options, string? environmentApiVersion)
        => options.ApiVersion is { Length: > 0 } || !string.IsNullOrWhiteSpace(environmentApiVersion)
            ? options
            : options with { ApiVersion = "v1beta" };

    internal static Client Create(VertexAIConfig config)
    {
        return new Client(
            vertexAI: true,
            credential: config.Credential,
            project: config.Project,
            location: config.Location,
            httpOptions: ResolveHttpOptions(config.HttpOptions, config.Timeout, config.Headers, nameof(VertexAIConfig), nameof(VertexAIConfig.Credential)),
            clientOptions: new ClientOptions
            {
                HttpClientFactory = ResolveHttpClientFactory(config.HttpClientFactory, config.ConnectTimeout)
            });
    }

    /// <summary>The Gemini API client factory: <see cref="ResolveHttpClientFactory(Func{HttpClient}?, TimeSpan)"/>, or a client whose
    /// transport writes <see cref="GoogleAIConfig.ApiKeyResolver"/>'s key on every request, or no key when the config has none.</summary>
    internal static Func<HttpClient> ResolveHttpClientFactory(GoogleAIConfig config)
    {
        if (config.ApiKeyResolver == null && (config.Validate() || config.HttpClientFactory != null))
            return ResolveHttpClientFactory(config.HttpClientFactory, config.ConnectTimeout);
        if (config.HttpClientFactory != null)
            throw ResolvedCredentialHandler.ConflictsWithCustomHttpClient(nameof(GoogleAIConfig), nameof(GoogleAIConfig.HttpClientFactory));

        return () => new HttpClient(new ResolvedCredentialHandler(
            "x-goog-api-key", config.ApiKeyResolver ?? (static () => null), config.ApiKey, format: null,
            ProviderConnect.CreateHandler(config.ConnectTimeout)))
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// Resolves the <see cref="HttpClient"/> factory the vendor client uses. When the consumer supplies
    /// one, it is used as-is — connect timeout and request timeout become that factory's responsibility.
    /// Otherwise this builds a client whose connect budget is bounded by <paramref name="connectTimeout"/>
    /// and whose <see cref="HttpClient.Timeout"/> is disabled, so the vendor's own bare-<see cref="HttpClient"/>
    /// default (100 seconds, capping time-to-first-byte) is never inherited silently.
    /// </summary>
    internal static Func<HttpClient> ResolveHttpClientFactory(Func<HttpClient>? factory, TimeSpan connectTimeout)
    {
        if (factory != null)
            return factory;

        return () => new HttpClient(ProviderConnect.CreateHandler(connectTimeout))
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// Folds the configuration's timeout into the vendor <see cref="HttpOptions"/>, which is where the
    /// SDK reads it from. <paramref name="timeout"/> at its default
    /// (<see cref="System.Threading.Timeout.InfiniteTimeSpan"/>) is treated as "not set" rather than a
    /// concrete value to send — the client built by <see cref="ResolveHttpClientFactory(Func{HttpClient}?, TimeSpan)"/> already has
    /// an unbounded <see cref="HttpClient.Timeout"/>, so leaving it alone means "no request ceiling",
    /// not an accidental inheritance of the vendor's bare-<see cref="HttpClient"/> 100-second default.
    /// And a configuration that sets the timeout twice, in different units, is rejected rather than
    /// resolved by precedence: a setting that loses silently is the same class of defect as one that
    /// never reaches the client.
    /// </summary>
    internal static HttpOptions ResolveHttpOptions(HttpOptions? options, TimeSpan timeout, string configName)
        => ResolveHttpOptions(options, timeout, headers: null, configName, credentialSlot: "ApiKey");

    /// <summary>
    /// The overload the factories use: folds the timeout (above) and the configured
    /// <see cref="GoogleAIConfig.Headers"/> into the vendor options. The vendor's own
    /// <see cref="HttpOptions.Headers"/> and the uniform slot are merged under
    /// <see cref="ProviderRequestHeaders"/>' rules — same name, different values is refused here, at
    /// construction, and the credential header is not accepted from either.
    /// </summary>
    internal static HttpOptions ResolveHttpOptions(HttpOptions? options, TimeSpan timeout, IDictionary<string, string>? headers, string configName, string credentialSlot)
    {
        var resolved = ResolveBaseUrl(ResolveTimeout(options, timeout, configName));
        var merged = ProviderRequestHeaders.Resolve(
            configName, credentialSlot, ["x-goog-api-key", "Authorization"],
            resolved.Headers is null ? null : new Dictionary<string, string>(resolved.Headers), headers);
        return merged is null
            ? resolved
            : resolved with { Headers = new Dictionary<string, string>(merged) };
    }

    /// <summary>
    /// The SDK joins the base URL and the API version with a slash of its own, so a base URL written with a trailing slash
    /// (<c>https://gateway.example/</c>, the usual way to write a root) reached <c>https://gateway.example//v1beta</c>,
    /// which most servers and gateways do not route. Trailing slashes are dropped; the URL is otherwise left as written.
    /// </summary>
    private static HttpOptions ResolveBaseUrl(HttpOptions options)
        => options.BaseUrl is { Length: > 0 } baseUrl && baseUrl.EndsWith('/')
            ? options with { BaseUrl = baseUrl.TrimEnd('/') }
            : options;

    private static HttpOptions ResolveTimeout(HttpOptions? options, TimeSpan timeout, string configName)
    {
        var isSet = timeout != System.Threading.Timeout.InfiniteTimeSpan;

        if (isSet && options?.Timeout != null)
        {
            throw new InvalidOperationException(
                $"{configName}.Timeout and {configName}.HttpOptions.Timeout are both set. " +
                $"Set only one - use {configName}.Timeout unless the vendor options are needed for something else.");
        }

        if (isSet && timeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{configName}.Timeout must be greater than zero.");
        }

        if (!isSet)
            return options ?? new HttpOptions();

        var milliseconds = (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue);
        return options is null
            ? new HttpOptions { Timeout = milliseconds }
            : options with { Timeout = milliseconds };
    }
}
