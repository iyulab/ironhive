using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Providers.Anthropic;

namespace IronHive.Tests.Providers;

/// <summary>
/// A response stream whose connection ends early, read off a socket through the vendor SDK. Every provider reports it as the
/// runtime does (<see cref="HttpIOException"/>), so a caller's retry rule reads one type whichever vendor answered.
/// </summary>
public sealed class AnthropicStreamCutTests
{
    private const string MessageStart =
        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-opus-5-5\",\"content\":[],\"stop_reason\":null,\"stop_sequence\":null,\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n";

    [Fact]
    public async Task A_stream_cut_after_its_first_event_surfaces_as_HttpIOException()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var serving = ServeAsync(listener, MessageStart, ct);

        var act = () => StreamAsync(origin, ct);

        var thrown = await act.Should().ThrowAsync<Exception>();
        await serving;
        thrown.Which.Should().BeOfType<HttpIOException>()
            .Which.HttpRequestError.Should().Be(HttpRequestError.ResponseEnded);
    }

    [Fact]
    public void The_client_leaves_silence_to_the_configured_idle_timeout()
    {
        // The SDK's own budget (5 minutes when unset) would end a stream that AnthropicConfig.StreamIdleTimeout says has none.
        using var client = AnthropicClientFactory.Create(new AnthropicConfig { ApiKey = "k" });

        client.StreamIdleTimeout.Should().Be(Timeout.InfiniteTimeSpan);
    }

    private static async Task StreamAsync(string origin, CancellationToken ct)
    {
        using var generator = new AnthropicMessageGenerator(new AnthropicConfig { BaseUrl = origin, ApiKey = "k", MaxRetries = 0 });
        var request = new MessageGenerationRequest { Model = "claude-opus-5-5", Messages = [Message.User("hi")] };
        await foreach (var _ in generator.GenerateStreamingMessageAsync(request, ct)) { }
    }

    // Answers one request with a chunked event stream whose terminating chunk never comes.
    private static async Task ServeAsync(TcpListener listener, string events, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var buffer = new byte[8192];
        var head = new StringBuilder();
        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            head.Append(Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer, ct)));
        var text = head.ToString();
        var bodyStart = text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
        var length = int.Parse(
            text.Split("\r\n").First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1],
            System.Globalization.CultureInfo.InvariantCulture);
        // Read the whole request: closing over unread bytes would reset the connection instead of ending it.
        for (var read = text.Length - bodyStart; read < length;)
            read += await stream.ReadAsync(buffer, ct);
        var response = $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n{events.Length:x}\r\n{events}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
        await stream.FlushAsync(ct);
        client.Client.Shutdown(SocketShutdown.Send);
        _ = await stream.ReadAsync(buffer, ct); // the client closing its side
    }
}
