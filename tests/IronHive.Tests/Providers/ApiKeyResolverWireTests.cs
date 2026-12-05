using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using IronHive.Abstractions.Http;
using IronHive.Abstractions.Messages;
using IronHive.Providers.Anthropic;
using IronHive.Providers.GoogleAI;
using IronHive.Providers.OpenAI;
using IronHive.Providers.OpenAI.Compatible;
using IronHive.Providers.OpenAI.Compatible.GpuStack;

namespace IronHive.Tests.Providers;

/// <summary>
/// <c>ApiKeyResolver</c> on the first-party provider configs, observed on the wire: every request carries the key
/// the resolver returns at that moment, in the provider's own credential header, so a key rotated or revoked in a
/// secret store takes effect on the next call. The static <c>ApiKey</c> is only the fallback for a blank answer.
/// </summary>
public sealed class ApiKeyResolverWireTests : IDisposable
{
    private readonly HttpListener _listener = new();
    // A second server on its own port, for a move to another host:port (not only another path on the same one).
    private readonly HttpListener _otherListener = new();
    private readonly List<Dictionary<string, string?>> _requests = [];
    private readonly string _origin;
    private readonly string _otherOrigin;
    // Called with each request's recorded values before it is answered; returns the status code (200 when unset).
    private Func<Dictionary<string, string?>, int>? _status;

    public ApiKeyResolverWireTests()
    {
        _origin = Start(_listener);
        _otherOrigin = Start(_otherListener);
    }

    private string Start(HttpListener listener)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var origin = $"http://localhost:{port}";
        listener.Prefixes.Add(origin + "/");
        listener.Start();
        _ = Task.Run(() => ServeAsync(listener, origin));
        return origin;
    }

    private async Task ServeAsync(HttpListener listener, string origin)
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); }
            catch { return; }

            var recorded = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Authorization"] = ctx.Request.Headers["Authorization"],
                ["x-api-key"] = ctx.Request.Headers["x-api-key"],
                ["x-goog-api-key"] = ctx.Request.Headers["x-goog-api-key"],
                ["query"] = ctx.Request.Url!.Query,
                ["path"] = ctx.Request.Url!.AbsolutePath,
                ["origin"] = origin,
            };
            lock (_requests)
                _requests.Add(recorded);

            var status = _status?.Invoke(recorded) ?? 200;
            if (status != 200)
            {
                ctx.Response.StatusCode = status;
                ctx.Response.Close();
                continue;
            }

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            var body = "{\"object\":\"list\",\"data\":[],\"models\":[]}"u8.ToArray();
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        }
    }

    private async Task<string?> SentAsync(Func<Task> call, string header) => (await SentRequestsAsync(call))[0][header];

    // Every request one call made (a retried call makes several), in order.
    private async Task<List<Dictionary<string, string?>>> SentRequestsAsync(Func<Task> call)
    {
        int before;
        lock (_requests) before = _requests.Count;
        try { await call(); }
        catch { /* the stub body is not a real model list; only the headers matter here */ }

        for (var i = 0; i < 100; i++)
        {
            lock (_requests)
            {
                if (_requests.Count > before)
                    return _requests.GetRange(before, _requests.Count - before);
            }
            await Task.Delay(20);
        }

        throw new InvalidOperationException("the client made no request");
    }

    public void Dispose()
    {
        foreach (var listener in new[] { _listener, _otherListener })
        {
            try { listener.Stop(); } catch (ObjectDisposedException) { }
            listener.Close();
        }
    }

    [Fact]
    public async Task OpenAI_SendsTheResolvedKey_OnEveryRequest()
    {
        var key = "key-1";
        var finder = new OpenAIModelFinder(new OpenAIConfig { BaseUrl = _origin, ApiKey = "static-key", ApiKeyResolver = () => key });

        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer key-1");
        key = "key-2";
        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer key-2", "a rotated key takes effect on the next call");
        key = "";
        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer static-key", "a blank answer falls back to ApiKey");
    }

    [Fact]
    public async Task OpenAI_WithoutAResolver_SendsTheStaticKey()
    {
        // Positive control: the wire capture sees the credential header at all.
        var finder = new OpenAIModelFinder(new OpenAIConfig { BaseUrl = _origin, ApiKey = "static-key" });

        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer static-key");
    }

    // The embedding, rerank, image, audio and model-listing clients of a compatible provider are built from the converted
    // config: a conversion that keeps only the first answer sends it for as long as the process lives.
    [Fact]
    public async Task AConvertedCompatibleConfig_StillAsksTheResolver()
    {
        var key = "key-1";
        var finder = new OpenAIModelFinder(new OpenAICompatibleConfig { BaseUrl = _origin, ApiKeyResolver = () => key }.ToOpenAI());

        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer key-1");
        key = "key-2";
        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer key-2");
    }

    [Fact]
    public async Task AConvertedGpuStackConfig_StillAsksTheResolver()
    {
        var key = "key-1";
        var finder = new OpenAIModelFinder(new GpuStackConfig { BaseUrl = _origin, ApiKeyResolver = () => key }.ToOpenAI());

        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer key-1");
        key = "key-2";
        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer key-2");
    }

    // Settings that move a provider from one server to another change the address and the key together. Every client a
    // registration builds from the converted config - not only chat - follows both on its next request, and never sends one
    // server's key to the other.
    [Theory]
    [InlineData(false, "models")]
    [InlineData(false, "embedding")]
    [InlineData(false, "rerank")]
    [InlineData(false, "image")]
    [InlineData(false, "audio")]
    [InlineData(true, "models")]
    [InlineData(true, "embedding")]
    [InlineData(true, "image")]
    [InlineData(true, "audio")]
    public async Task AConvertedConfig_WithAMovingAddress_FollowsTheAddressAndItsKey(bool gpuStack, string client)
    {
        var (address, key) = (_origin + "/a", "key-a");
        var converted = gpuStack
            ? new GpuStackConfig { BaseUrlResolver = () => address, ApiKeyResolver = () => key }.ToOpenAI()
            : new OpenAICompatibleConfig { BaseUrlResolver = () => address, ApiKeyResolver = () => key }.ToOpenAI();
        var call = Call(converted, client);

        (await SentAsync(call, "path")).Should().StartWith("/a/");
        (await SentAsync(call, "Authorization")).Should().Be("Bearer key-a");

        (address, key) = (_origin + "/b", "key-b");

        (await SentAsync(call, "path")).Should().StartWith("/b/", "the next request goes to the server the settings answer now");
        (await SentAsync(call, "Authorization")).Should().Be("Bearer key-b", "with that server's key");
    }

    // Each client is built once, as a registration builds it, and then called again after the move.
    private static Func<Task> Call(OpenAIConfig config, string client)
    {
        var ct = TestContext.Current.CancellationToken;
        switch (client)
        {
            case "models":
                var finder = new OpenAICompatibleModelFinder(config);
                return () => finder.ListModelsAsync(ct);
            case "embedding":
                var embedder = new IronHive.Providers.OpenAI.Compatible.Embedding.OpenAICompatibleEmbeddingGenerator(config);
                return () => embedder.EmbedAsync("m", "text", ct);
            case "rerank":
                var reranker = new IronHive.Providers.OpenAI.Compatible.Reranking.CohereDocumentReranker(config);
                return () => reranker.RerankAsync("m", "q", ["d"], cancellationToken: ct);
            case "image":
                var images = new OpenAIImageGenerator(config);
                return () => images.GenerateImageAsync(new IronHive.Abstractions.Images.ImageGenerationRequest { Model = "m", Prompt = "p" }, ct);
            case "audio":
                var audio = new OpenAIAudioProcessor(config);
                return () => audio.GenerateSpeechAsync(new IronHive.Abstractions.Audio.TextToSpeechRequest { Model = "m", Text = "t", Voice = "v" }, ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(client));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConvertedConfig_WithAnAddressResolver_StillRotatesTheKeyWhileTheAddressStays(bool gpuStack)
    {
        string? key = "key-1";
        var address = _origin + "/a";
        var converted = gpuStack
            ? new GpuStackConfig { ApiKey = "static-key", BaseUrlResolver = () => address, ApiKeyResolver = () => key }.ToOpenAI()
            : new OpenAICompatibleConfig { ApiKey = "static-key", BaseUrlResolver = () => address, ApiKeyResolver = () => key }.ToOpenAI();
        var finder = new OpenAIModelFinder(converted);
        Func<Task> list = () => finder.ListModelsAsync();

        (await SentAsync(list, "Authorization")).Should().Be("Bearer key-1");
        key = "key-2";
        (await SentAsync(list, "Authorization")).Should().Be("Bearer key-2");
        key = null;
        (await SentAsync(list, "Authorization")).Should().Be("Bearer static-key", "a withdrawn key is not sent again");
    }

    [Fact]
    public async Task AGpuStackReranker_FollowsAMoveToAnotherServer()
    {
        var (address, key) = (_origin, "key-a");
        var reranker = new IronHive.Providers.OpenAI.Compatible.Reranking.CohereDocumentReranker(
            new GpuStackConfig { BaseUrlResolver = () => address, ApiKeyResolver = () => key }.ToRerankConfig());
        Func<Task> call = () => reranker.RerankAsync("m", "q", ["d"], cancellationToken: TestContext.Current.CancellationToken);
        (await SentRequestsAsync(call))[0]["origin"].Should().Be(_origin);

        (address, key) = (_otherOrigin, "key-b");
        var sent = (await SentRequestsAsync(call))[0];

        sent["origin"].Should().Be(_otherOrigin);
        sent["path"].Should().StartWith("/v1/");
        sent["Authorization"].Should().Be("Bearer key-b");
    }

    // A retry passes through the client's pipeline again. Converted at A, the settings answer B before the first try (so that
    // try is moved), and during the backoff they move on to C - or back to A. The retry goes to the server they answer then,
    // with that server's key: never one server's key to another.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetryAfterAMoveDuringTheBackoff_SendsThePairTheSettingsAnswerThen(bool moveBack)
    {
        var a = _origin + "/a";
        var b = _otherOrigin;
        var c = _origin + "/c";
        var (address, key) = (a, "key-a");
        var finder = new OpenAICompatibleModelFinder(
            new OpenAICompatibleConfig { BaseUrlResolver = () => address, ApiKeyResolver = () => key }.ToOpenAI());
        (address, key) = (b, "key-b");
        var failed = 0;
        _status = request =>
        {
            if (Interlocked.Exchange(ref failed, 1) == 1)
                return 200;
            (address, key) = moveBack ? (a, "key-a") : (c, "key-c");
            return 503;
        };

        var sent = await SentRequestsAsync(() => finder.ListModelsAsync(TestContext.Current.CancellationToken));

        sent.Should().HaveCountGreaterThanOrEqualTo(2, "the 503 is retried");
        foreach (var request in sent)
        {
            var server = request["origin"] == _otherOrigin ? "b" : request["path"]!.Split('/')[1];
            request["Authorization"].Should().Be($"Bearer key-{server}", "each server receives only its own key");
        }

        sent[0]["origin"].Should().Be(_otherOrigin, "the first try was moved to B");
        sent[1]["path"].Should().StartWith(moveBack ? "/a/" : "/c/", "the retry follows the settings");
        sent[1]["origin"].Should().Be(_origin);
    }

    // The address and the key are one read: a move that lands between reading the address and reading the key is seen,
    // and the request goes to the new server with the new key - not to the old address with the new key.
    [Fact]
    public async Task AMoveBetweenTheAddressAndTheKeyRead_IsReadAgainAsAPair()
    {
        var moved = false;
        var keyReads = 0;
        var embedder = new IronHive.Providers.OpenAI.Compatible.Embedding.OpenAICompatibleEmbeddingGenerator(
            new OpenAICompatibleConfig
            {
                BaseUrlResolver = () => moved ? _otherOrigin : _origin,
                ApiKeyResolver = () =>
                {
                    if (Interlocked.Increment(ref keyReads) == 1)
                        moved = true;
                    return moved ? "key-other" : "key-first";
                },
            }.ToOpenAI());

        var sent = (await SentRequestsAsync(() => embedder.EmbedAsync("m", "text", TestContext.Current.CancellationToken)))[0];

        sent["origin"].Should().Be(_otherOrigin);
        sent["Authorization"].Should().Be("Bearer key-other");
    }

    [Fact]
    public async Task AMovingAddress_WithAnotherKeyPlacement_SendsTheKeyThereAndNoBearer()
    {
        var (address, key) = (_origin, "key-a");
        var finder = new OpenAICompatibleModelFinder(new OpenAICompatibleConfig
        {
            BaseUrlResolver = () => address,
            ApiKeyResolver = () => key,
            ApiKeyPlacement = CredentialPlacement.InHeader("x-api-key"),
        }.ToOpenAI());
        (address, key) = (_otherOrigin, "key-b");

        var sent = (await SentRequestsAsync(() => finder.ListModelsAsync(TestContext.Current.CancellationToken)))[0];

        sent["origin"].Should().Be(_otherOrigin);
        sent["x-api-key"].Should().Be("key-b");
        sent["Authorization"].Should().BeNull("the SDK's own credential must not go out beside it");
    }

    [Fact]
    public async Task AMovingAddress_WithNoKeyAtAll_SendsNoCredential()
    {
        var finder = new OpenAICompatibleModelFinder(new OpenAICompatibleConfig
        {
            BaseUrlResolver = () => _origin,
            ApiKeyResolver = () => null,
        }.ToOpenAI());

        var sent = (await SentRequestsAsync(() => finder.ListModelsAsync(TestContext.Current.CancellationToken)))[0];

        sent["Authorization"].Should().BeNull("neither a withdrawn key nor the SDK's placeholder is sent");
    }

    // A stream sends its request when it is first read, not when it is created: the address and the key are read then,
    // as a pair - a stream created before a move and read after it goes to the new server with the new server's key.
    [Fact]
    public async Task AChatStreamReadAfterAMove_SendsTheNewAddressWithItsKey()
    {
        var (address, key) = (_origin + "/a", "key-a");
        using var generator = new OpenAICompatibleMessageGenerator(
            new OpenAICompatibleConfig { BaseUrlResolver = () => address, ApiKeyResolver = () => key });
        var stream = generator.GenerateStreamingMessageAsync(Request(), TestContext.Current.CancellationToken);
        (address, key) = (_origin + "/b", "key-b");
        Func<Task> read = async () =>
        {
            await foreach (var _ in stream)
            {
            }
        };

        (await SentAsync(read, "path")).Should().StartWith("/b/");
        (await SentAsync(read, "Authorization")).Should().Be("Bearer key-b", "never the new key to the old server, nor the old key to the new");
    }

    [Fact]
    public async Task AChatGeneratorWithAMovingAddress_FollowsBothOnTheNextRequest()
    {
        var (address, key) = (_origin + "/a", "key-a");
        using var generator = new OpenAICompatibleMessageGenerator(
            new OpenAICompatibleConfig { BaseUrlResolver = () => address, ApiKeyResolver = () => key });
        Func<Task> send = () => generator.GenerateMessageAsync(Request(), TestContext.Current.CancellationToken);
        (await SentAsync(send, "Authorization")).Should().Be("Bearer key-a");

        key = "key-a2";
        (await SentAsync(send, "Authorization")).Should().Be("Bearer key-a2", "the key alone rotates too");

        (address, key) = (_origin + "/b", "key-b");
        (await SentAsync(send, "path")).Should().StartWith("/b/");
        (await SentAsync(send, "Authorization")).Should().Be("Bearer key-b");
    }

    // A key withdrawn from its store (signed out, revoked) must stop going out: the fallback is the configured ApiKey, never
    // an answer the resolver gave earlier.
    [Theory]
    [InlineData("converted compatible", null)]
    [InlineData("converted compatible", "static-key")]
    [InlineData("converted GPUStack", null)]
    [InlineData("converted GPUStack", "static-key")]
    [InlineData("GPUStack chat", null)]
    [InlineData("GPUStack chat", "static-key")]
    public async Task AWithdrawnKey_IsNotSentAgain(string path, string? staticKey)
    {
        string? key = "key-1";
        var compatible = new OpenAICompatibleConfig { BaseUrl = _origin, ApiKey = staticKey, ApiKeyResolver = () => key };
        var gpuStack = new GpuStackConfig { BaseUrl = _origin, ApiKey = staticKey!, ApiKeyResolver = () => key };
        using var generator = path == "GPUStack chat" ? new OpenAICompatibleMessageGenerator(gpuStack.ToOpenAICompatible()) : null;
        var finder = path switch
        {
            "converted compatible" => new OpenAIModelFinder(compatible.ToOpenAI()),
            "converted GPUStack" => new OpenAIModelFinder(gpuStack.ToOpenAI()),
            _ => null,
        };
        Func<Task> send = generator is null ? () => finder!.ListModelsAsync() : () => generator.GenerateMessageAsync(Request(), TestContext.Current.CancellationToken);
        (await SentAsync(send, "Authorization")).Should().Be("Bearer key-1");

        key = null;

        (await SentAsync(send, "Authorization")).Should().Be(staticKey is null ? null : "Bearer " + staticKey);
    }

    private static MessageGenerationRequest Request() => new()
    {
        Model = "m",
        Messages = [Message.User("hi")],
    };

    [Fact]
    public async Task Anthropic_SendsTheResolvedKey_OnEveryRequest()
    {
        var key = "key-1";
        var finder = new AnthropicModelFinder(new AnthropicConfig { BaseUrl = _origin, ApiKey = "static-key", ApiKeyResolver = () => key });

        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer key-1");
        key = "key-2";
        (await SentAsync(() => finder.ListModelsAsync(), "Authorization")).Should().Be("Bearer key-2");
    }

    [Fact]
    public async Task GoogleAI_SendsTheResolvedKey_OnEveryRequest()
    {
        var key = "key-1";
        var finder = new GoogleAIModelFinder(new GoogleAIConfig
        {
            ApiKey = "static-key",
            ApiKeyResolver = () => key,
            HttpOptions = new Google.GenAI.Types.HttpOptions { BaseUrl = _origin },
        });

        (await SentAsync(() => finder.ListModelsAsync(), "x-goog-api-key")).Should().Be("key-1");
        key = "key-2";
        (await SentAsync(() => finder.ListModelsAsync(), "x-goog-api-key")).Should().Be("key-2");
        (await SentAsync(() => finder.ListModelsAsync(), "query")).Should().NotContain("key=",
            "a key in the query string would carry the construction-time key past the resolver");
    }

    [Fact]
    public void AResolver_WithAConsumerSuppliedHttpClient_IsRefused_NotIgnored()
    {
        using var http = new HttpClient();

        var openAi = () => OpenAIClientFactory.BuildOptions(new OpenAIConfig { ApiKeyResolver = () => "k", HttpClient = http });
        var anthropic = () => AnthropicClientFactory.Create(new AnthropicConfig { ApiKeyResolver = () => "k", HttpClient = http });
        var google = () => GoogleAIClientFactory.ResolveHttpClientFactory(new GoogleAIConfig { ApiKeyResolver = () => "k", HttpClientFactory = () => http });

        openAi.Should().Throw<InvalidOperationException>().WithMessage("*OpenAIConfig.ApiKeyResolver*HttpClient*");
        anthropic.Should().Throw<InvalidOperationException>().WithMessage("*AnthropicConfig.ApiKeyResolver*HttpClient*");
        google.Should().Throw<InvalidOperationException>().WithMessage("*GoogleAIConfig.ApiKeyResolver*HttpClientFactory*");
    }

    [Fact]
    public void Validate_CountsAResolver_AsACredential()
    {
        new OpenAIConfig { ApiKeyResolver = () => "k" }.Validate().Should().BeTrue();
        new AnthropicConfig { ApiKeyResolver = () => "k" }.Validate().Should().BeTrue();
        new GoogleAIConfig { ApiKeyResolver = () => "k" }.Validate().Should().BeTrue();
        new OpenAIConfig().Validate().Should().BeFalse();
    }
}
