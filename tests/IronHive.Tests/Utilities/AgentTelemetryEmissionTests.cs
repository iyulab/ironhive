using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using IronHive.Abstractions.Agent;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;
using IronHive.Core.Agent.Orchestration;
using IronHive.Core.Utilities;

namespace IronHive.Tests.Utilities;

/// <summary>What an orchestrated agent run really emits: captured from the source and the meter, not read from constants.</summary>
public sealed class AgentTelemetryEmissionTests : IDisposable
{
    private readonly string _agent = "agent-" + Guid.NewGuid().ToString("N"); // other tests emit on the same static source
    private readonly ConcurrentQueue<(string Instrument, double Value, Dictionary<string, object?> Tags)> _measured = new();
    private readonly ConcurrentQueue<Activity> _spans = new();
    private readonly MeterListener _meter = new();
    private readonly ActivityListener _tracer;

    public AgentTelemetryEmissionTests()
    {
        _meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == HiveTelemetry.SourceName)
                listener.EnableMeasurementEvents(instrument);
        };
        _meter.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            var read = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
            if (Equals(read.GetValueOrDefault("gen_ai.agent.name"), _agent))
                _measured.Enqueue((instrument.Name, value, read));
        });
        _meter.Start();
        _tracer = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HiveTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem("gen_ai.agent.name"), _agent))
                    _spans.Enqueue(activity);
            },
        };
        ActivitySource.AddActivityListener(_tracer);
    }

    public void Dispose()
    {
        _meter.Dispose();
        _tracer.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_is_one_span_and_one_duration(bool stream)
    {
        await RunAsync(new StubAgent(_agent, failure: null), stream);

        var span = _spans.Should().ContainSingle().Subject;
        span.DisplayName.Should().Be($"invoke_agent {_agent}");
        span.GetTagItem("gen_ai.request.model").Should().Be("asked-for");
        span.GetTagItem("gen_ai.response.model").Should().Be("answered");
        span.GetTagItem("gen_ai.usage.input_tokens").Should().Be(10);

        var (instrument, value, tags) = _measured.Should().ContainSingle().Subject;
        instrument.Should().Be("gen_ai.invoke_agent.duration");
        value.Should().BeGreaterThan(0.01);
        tags.Keys.Should().BeEquivalentTo("gen_ai.operation.name", "gen_ai.agent.name", "gen_ai.request.model");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_run_names_the_error(bool stream)
    {
        await RunAsync(new StubAgent(_agent, new InvalidOperationException("no")), stream);

        _measured.Should().ContainSingle().Which.Tags["error.type"].Should().Be(typeof(InvalidOperationException).FullName);
        _spans.Should().ContainSingle().Which.GetTagItem("error.type").Should().Be(typeof(InvalidOperationException).FullName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_over_its_time_limit_is_a_timeout(bool stream)
    {
        await RunAsync(new StubAgent(_agent, failure: null) { Work = TimeSpan.FromMinutes(1) }, stream, TimeSpan.FromMilliseconds(100));

        _measured.Should().ContainSingle().Which.Tags["error.type"].Should().Be("timeout");
        _spans.Should().ContainSingle().Which.GetTagItem("error.type").Should().Be("timeout");
    }

    private static async Task RunAsync(IAgent agent, bool stream, TimeSpan? limit = null)
    {
        var orchestrator = new SequentialOrchestrator(new() { AgentTimeout = limit ?? TimeSpan.FromMinutes(1) });
        orchestrator.AddAgent(agent);
        var ct = TestContext.Current.CancellationToken;
        if (!stream)
        {
            await orchestrator.ExecuteAsync([Message.User("go")], ct);
            return;
        }

        try
        {
            await foreach (var _ in orchestrator.ExecuteStreamingAsync([Message.User("go")], ct)) { }
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
        {
            // How a streamed failure reaches the caller is not what is asked here.
        }
    }

    private sealed class StubAgent(string name, Exception? failure) : IAgent
    {
        public TimeSpan Work { get; init; } = TimeSpan.FromMilliseconds(40);
        public string Provider { get; set; } = "stub";
        public string Model { get; set; } = "asked-for";
        public string Name { get; set; } = name;
        public string Description { get; set; } = "stub";
        public string? Instructions { get; set; }
        public IToolCollection? Tools { get; set; }
        public int? MaxTokens { get; set; }

        public async Task<MessageResponse> InvokeAsync(
            IEnumerable<Message> messages, AgentInvokeOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Work, cancellationToken);
            return failure is not null ? throw failure : new MessageResponse
            {
                Model = "answered",
                DoneReason = MessageDoneReason.EndTurn,
                Message = Message.Assistant("done"),
                TokenUsage = new MessageTokenUsage { InputTokens = 10, OutputTokens = 1 },
            };
        }

        public async IAsyncEnumerable<StreamingMessageResponse> InvokeStreamingAsync(
            IEnumerable<Message> messages, AgentInvokeOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new StreamingContentDeltaResponse { Index = 0, Delta = new TextDeltaContent { Value = "do" } };
            await Task.Delay(Work, cancellationToken);
            if (failure is not null)
                throw failure;
            yield return new StreamingMessageDoneResponse
            {
                Model = "answered",
                DoneReason = MessageDoneReason.EndTurn,
                TokenUsage = new MessageTokenUsage { InputTokens = 10, OutputTokens = 1 },
            };
        }
    }
}
