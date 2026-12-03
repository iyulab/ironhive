using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Extensions.AI;
using IronHive.Providers.Declarations;
using Microsoft.Extensions.AI;

namespace IronHive.Tests.Providers;

/// <summary>
/// A declared provider whose key is asked for on every request - for a credential that expires and is refreshed by something
/// else. The source is the whole credential decision: no answer means no request, never an older key and never none.
/// Observed on an in-process stub server, on every wire.
/// </summary>
public sealed class DeclaredProviderKeySourceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpListener _listener = new();
    private readonly List<Dictionary<string, string>> _requests = [];
    private readonly string _origin;

    public DeclaredProviderKeySourceTests()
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

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in ctx.Request.Headers.AllKeys)
                if (name is not null)
                    headers[name] = ctx.Request.Headers[name] ?? string.Empty;
            headers["client-port"] = ctx.Request.RemoteEndPoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            lock (_requests)
                _requests.Add(headers);

            // 422, not 400: the managed HttpListener (every OS but Windows) closes the connection after a 400, and one
            // test here counts connections. No SDK retries a 422.
            ctx.Response.StatusCode = 422;
            ctx.Response.ContentType = "application/json";
            var body = "{\"error\":{\"message\":\"stub\",\"type\":\"invalid_request_error\"}}"u8.ToArray();
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        }
    }

    private int RequestCount
    {
        get { lock (_requests) return _requests.Count; }
    }

    private Task<Dictionary<string, string>> SentAsync(IChatClient client) =>
        SentAsync(() => client.GetResponseAsync("hi", cancellationToken: Ct));

    private async Task<Dictionary<string, string>> SentAsync(Func<Task> send)
    {
        var before = RequestCount;
        try { await send(); }
        catch { /* the stub answers 422; only the request matters here */ }

        for (var i = 0; i < 100; i++)
        {
            lock (_requests)
            {
                if (_requests.Count > before)
                    return _requests[before];
            }
            await Task.Delay(20, Ct);
        }

        throw new InvalidOperationException("the client made no request");
    }

    private ProviderDeclaration Declare(WireFormat wire, string? key = null, string? keyHeader = null) => new()
    {
        Id = "stub",
        Wire = wire,
        BaseUrl = _origin,
        ApiKey = key,
        KeyHeader = keyHeader,
    };

    public static TheoryData<WireFormat, string, string> WiresAndTheirKeyHeader => new()
    {
        { WireFormat.OpenAIChatCompletions, "Authorization", "Bearer " },
        { WireFormat.OpenAIResponses, "Authorization", "Bearer " },
        { WireFormat.Anthropic, "Authorization", "Bearer " },
        { WireFormat.GoogleAI, "x-goog-api-key", "" },
    };

    [Theory]
    [MemberData(nameof(WiresAndTheirKeyHeader))]
    public async Task Every_request_carries_the_key_the_source_answers_then(WireFormat wire, string header, string prefix)
    {
        var key = "key-1";
        using var client = ProviderClientFactory.Create(Declare(wire), "m", () => key);

        (await SentAsync(client))[header].Should().Be(prefix + "key-1");
        key = "key-2";
        (await SentAsync(client))[header].Should().Be(prefix + "key-2", "a rotated key takes effect on the next request");
    }

    [Theory]
    [MemberData(nameof(WiresAndTheirKeyHeader))]
    public async Task A_source_with_no_answer_fails_the_request_and_sends_nothing(WireFormat wire, string header, string prefix)
    {
        string? key = "key-1";
        using var client = ProviderClientFactory.Create(Declare(wire), "m", () => key);
        (await SentAsync(client))[header].Should().Be(prefix + "key-1");

        foreach (var nothing in new[] { null, "", "  " })
        {
            key = nothing;
            var before = RequestCount;

            var act = () => client.GetResponseAsync("hi", cancellationToken: Ct);

            var failure = (await act.Should().ThrowAsync<Exception>()).Which;
            failure.ToString().Should().Contain("Provider 'stub': the key source returned no value");
            await Task.Delay(100, Ct);
            RequestCount.Should().Be(before, "no request goes out without the key - not the older one, not an empty one");
        }

        key = "key-3";
        (await SentAsync(client))[header].Should().Be(prefix + "key-3", "the source answering again is enough");
    }

    [Theory]
    [MemberData(nameof(WiresAndTheirKeyHeader))]
    public async Task A_streaming_request_fails_the_same_way(WireFormat wire, string header, string prefix)
    {
        string? key = "key-1";
        using var client = ProviderClientFactory.Create(Declare(wire), "m", () => key);
        (await SentAsync(client))[header].Should().Be(prefix + "key-1");
        key = null;
        var before = RequestCount;

        var act = async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync("hi", cancellationToken: Ct))
            {
            }
        };

        var failure = (await act.Should().ThrowAsync<Exception>()).Which;
        failure.ToString().Should().Contain("Provider 'stub': the key source returned no value");
        RequestCount.Should().Be(before);
    }

    [Theory]
    [MemberData(nameof(WiresAndTheirKeyHeader))]
    public void A_client_is_not_created_while_the_source_has_no_answer(WireFormat wire, string header, string prefix)
    {
        _ = (header, prefix);

        var act = () => ProviderClientFactory.Create(Declare(wire), "m", () => null);

        act.Should().Throw<InvalidOperationException>().WithMessage("Provider 'stub': the key source returned no value*");
    }

    [Theory]
    [InlineData(WireFormat.OpenAIChatCompletions)]
    [InlineData(WireFormat.OpenAIResponses)]
    public async Task A_gateway_header_carries_the_rotating_key_and_nothing_else_does(WireFormat wire)
    {
        var key = "key-1";
        using var client = ProviderClientFactory.Create(Declare(wire, keyHeader: "X-Gateway-Key"), "m", () => key);

        (await SentAsync(client))["X-Gateway-Key"].Should().Be("key-1");
        key = "key-2";
        var second = await SentAsync(client);
        second["X-Gateway-Key"].Should().Be("key-2");
        second.Should().NotContainKey("Authorization");
    }

    // On these two the gateway header is written once into the client's fixed headers: it could only ever hold the first key.
    [Theory]
    [InlineData(WireFormat.Anthropic)]
    [InlineData(WireFormat.GoogleAI)]
    public void A_gateway_header_that_cannot_rotate_is_refused(WireFormat wire)
    {
        var act = () => ProviderClientFactory.Create(Declare(wire, keyHeader: "X-Gateway-Key"), "m", () => "key-1");

        act.Should().Throw<ArgumentException>().WithMessage("*X-Gateway-Key*key source*");
    }

    [Fact]
    public void A_declared_key_and_a_key_source_together_are_refused()
    {
        var act = () => ProviderClientFactory.Create(Declare(WireFormat.OpenAIChatCompletions, key: "static"), "m", () => "key-1");

        act.Should().Throw<ArgumentException>().WithMessage("*ApiKey*key source*");
    }

    // A key that expires every hour must not cost a new HTTP client (and a new connection) each time.
    [Theory]
    [MemberData(nameof(WiresAndTheirKeyHeader))]
    public async Task A_rotated_key_goes_out_on_the_same_client(WireFormat wire, string header, string prefix)
    {
        var key = "key-1";
        using var client = ProviderClientFactory.Create(Declare(wire), "m", () => key);

        var first = await SentAsync(client);
        key = "key-2";
        var second = await SentAsync(client);

        second[header].Should().Be(prefix + "key-2");
        second["client-port"].Should().Be(first["client-port"], "the connection is the client's, not the key's");
    }

    // A request with headers of its own goes through a per-request copy of the Anthropic client: the copy asks the source too.
    [Fact]
    public async Task A_request_with_its_own_headers_asks_the_source_as_well()
    {
        string? key = "key-1";
        using var generator = ProviderClientFactory.CreateGenerator(Declare(WireFormat.Anthropic), "m", () => key);
        var request = new MessageGenerationRequest
        {
            Model = "m",
            Messages = [Message.User("hi")],
            Headers = new Dictionary<string, string> { ["x-trace"] = "t1" },
        };
        Func<Task> send = () => generator.GenerateMessageAsync(request, Ct);

        var first = await SentAsync(send);
        first["x-trace"].Should().Be("t1");
        first["Authorization"].Should().Be("Bearer key-1");
        key = "key-2";
        (await SentAsync(send))["Authorization"].Should().Be("Bearer key-2");

        key = null;
        var before = RequestCount;
        (await send.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("Provider 'stub': the key source returned no value");
        await Task.Delay(100, Ct);
        RequestCount.Should().Be(before);
    }

    [Fact]
    public async Task The_generator_surface_takes_the_same_source()
    {
        var calls = 0;
        using var generator = ProviderClientFactory.CreateGenerator(Declare(WireFormat.OpenAIChatCompletions), "m", () => $"key-{++calls}");
        using var client = generator.AsChatClient("m", "stub");

        var first = (await SentAsync(client))["Authorization"];
        var second = (await SentAsync(client))["Authorization"];

        second.Should().NotBe(first);
    }
}
