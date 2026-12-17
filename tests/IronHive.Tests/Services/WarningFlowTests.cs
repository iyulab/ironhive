using System.Runtime.CompilerServices;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;
using IronHive.Core.Agent;
using IronHive.Core.Agent.Orchestration;
using IronHive.Core.Services;
using IronHive.Core.Tools;
using IronHive.Abstractions.Agent.Orchestration;

namespace IronHive.Tests.Services;

/// <summary>
/// A generator's <see cref="MessageResponse.Warnings"/> reach the caller through <see cref="MessageService"/>, an agent
/// and an orchestrator - a caller who checks them for a setting that was left out must see them on every path.
/// </summary>
public class WarningFlowTests
{
    private static readonly MessageWarning Sampling = MessageWarning.SamplingParametersNotApplied("m", ["temperature"]);
    private static readonly MessageWarning Effort = MessageWarning.ReasoningEffortAdapted("sent as low");

    [Fact]
    public async Task Buffered_KeepsTheWarningsOfEveryTurnOfTheToolLoop()
    {
        var response = await Service().GenerateMessageAsync(Request(), TestContext.Current.CancellationToken);

        response.Message!.Content.OfType<ToolMessageContent>().Should().ContainSingle("the run must take two turns");
        response.Warnings.Should().Equal(Effort, Sampling);
    }

    [Fact]
    public async Task Streaming_KeepsTheWarningsOfEveryTurnOfTheToolLoop()
    {
        StreamingMessageDoneResponse? done = null;
        await foreach (var frame in Service().GenerateStreamingMessageAsync(Request(), TestContext.Current.CancellationToken))
            done = frame as StreamingMessageDoneResponse ?? done;

        done!.Warnings.Should().Equal(Effort, Sampling);
    }

    [Fact]
    public async Task WithoutWarnings_StaysNull()
    {
        var service = new MessageService(new Dictionary<string, IMessageGenerator> { ["p"] = new Generator([null, null]) });

        var response = await service.GenerateMessageAsync(Request(), TestContext.Current.CancellationToken);

        response.Warnings.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Orchestrated_StepAndWrappedAgentKeepThem(bool streaming)
    {
        var orchestrator = new SequentialOrchestrator(new SequentialOrchestratorOptions
        {
            ResultDistiller = new TruncatingResultDistiller(),
            ResultDistillationOptions = new ResultDistillationOptions { MinInputCharsForDistillation = 0 },
        });
        orchestrator.AddAgent(new BasicAgent(Service()) { Name = "a", Provider = "p", Model = "m", Tools = Tools() });

        if (streaming)
        {
            OrchestrationResult? result = null;
            await foreach (var evt in orchestrator.ExecuteStreamingAsync([Message.User("hi")], TestContext.Current.CancellationToken))
                result = evt.Result ?? result;
            result!.Steps.Single().Response!.Warnings.Should().Equal(Effort, Sampling);
        }
        else
        {
            var response = await orchestrator.AsAgent("team", "a team").InvokeAsync([Message.User("hi")], null, TestContext.Current.CancellationToken);
            response.Warnings.Should().Equal(Effort, Sampling);
        }
    }

    // Turn 1 asks for a tool and warns twice, turn 2 answers and repeats one of the warnings.
    private static MessageService Service()
        => new(new Dictionary<string, IMessageGenerator> { ["p"] = new Generator([[Effort, Sampling], [Sampling]]) });

    private static MessageRequest Request()
        => new() { Provider = "p", Model = "m", Messages = [Message.User("hi")], Tools = Tools() };

    private static ToolCollection Tools() => [new EchoTool()];

    private sealed class EchoTool : ITool
    {
        public string UniqueName => "echo";
        public string? Description => null;
        public object? Parameters => null;
        public bool RequiresApproval { get; set; }
        public Task<ToolOutput> InvokeAsync(ToolInput input, CancellationToken cancellationToken = default)
            => Task.FromResult(ToolOutput.Success("ok"));
    }

    private sealed class Generator(IReadOnlyList<MessageWarning>?[] warnings) : IMessageGenerator
    {
        private int _turn;

        public Task<int> CountTokensAsync(MessageGenerationRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public void Dispose() { }

        public Task<MessageResponse> GenerateMessageAsync(MessageGenerationRequest request, CancellationToken cancellationToken = default)
        {
            var turn = _turn++;
            return Task.FromResult(new MessageResponse
            {
                DoneReason = turn == 0 ? MessageDoneReason.ToolCall : MessageDoneReason.EndTurn,
                Message = Message.Assistant(Content(turn)),
                Warnings = warnings[turn],
            });
        }

        public async IAsyncEnumerable<StreamingMessageResponse> GenerateStreamingMessageAsync(
            MessageGenerationRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var turn = _turn++;
            yield return new StreamingMessageBeginResponse();
            yield return new StreamingContentAddedResponse { Index = 0, Content = Content(turn) };
            yield return new StreamingContentCompletedResponse { Index = 0 };
            yield return new StreamingMessageDoneResponse
            {
                DoneReason = turn == 0 ? MessageDoneReason.ToolCall : MessageDoneReason.EndTurn,
                Warnings = warnings[turn],
            };
            await Task.CompletedTask;
        }

        private static MessageContent Content(int turn) => turn == 0
            ? new ToolMessageContent { Id = "1", Name = "echo", Input = "{}", IsApproved = true }
            : new TextMessageContent { Value = "answer" };
    }
}
