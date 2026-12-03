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
    private readonly List<Dictionary<string, string?>> _requests = [];
    private readonly string _origin;

    public ApiKeyResolverWireTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _origin = $"http://localhost:{port}";
        _listener.Prefixes.Add(_origin + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }

            lock (_requests)
            {
                _requests.Add(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = ctx.Request.Headers["Authorization"],
                    ["x-api-key"] = ctx.Request.Headers["x-api-key"],
                    ["x-goog-api-key"] = ctx.Request.Headers["x-goog-api-key"],
                    ["query"] = ctx.Request.Url!.Query,
                    ["path"] = ctx.Request.Url!.AbsolutePath,
                });
            }

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            var body = "{\"object\":\"list\",\"data\":[],\"models\":[]}"u8.ToArray();
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        }
    }

    private async Task<string?> SentAsync(Func<Task> call, string header)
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
                    return _requests[before][header];
            }
            await Task.Delay(20);
        }

        throw new InvalidOperationException("the client made no request");
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch (ObjectDisposedException) { }
        _listener.Close();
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

    // Settings that move a provider from one server to another change the address and the key together. A converted config
    // holds the address it was converted with, so it holds that key too: the new server's key must not reach the old one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConvertedConfig_WithAMovingAddress_NeverSendsTheNewKeyToTheOldAddress(bool gpuStack)
    {
        var (address, key) = (_origin + "/a", "key-a");
        var converted = gpuStack
            ? new GpuStackConfig { BaseUrlResolver = () => address, ApiKeyResolver = () => key }.ToOpenAI()
            : new OpenAICompatibleConfig { BaseUrlResolver = () => address, ApiKeyResolver = () => key }.ToOpenAI();
        var finder = new OpenAIModelFinder(converted);
        (address, key) = (_origin + "/b", "key-b");

        Func<Task> list = () => finder.ListModelsAsync();

        (await SentAsync(list, "path")).Should().StartWith("/a/");
        (await SentAsync(list, "Authorization")).Should().Be("Bearer key-a");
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
    public async Task AChatStreamStartedBeforeAMove_KeepsThatAddressAndThatKey()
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

        (await SentAsync(read, "Authorization")).Should().Be("Bearer key-a");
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
