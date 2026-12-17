using System.Runtime.CompilerServices;
using AwesomeAssertions;
using IronHive.Abstractions.Agent.Orchestration;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;
using IronHive.Core.Agent;
using IronHive.Core.Agent.Orchestration;
using IronHive.Core.Services;

namespace IronHive.Tests.Agent.Orchestration;

/// <summary>
/// What one agent of an orchestration says is the next agent's input, not a text it goes on writing: the next model
/// call reads it as a user message, each step keeps its own answer, and the final output is the last agent's alone.
/// The agents run on the real <see cref="MessageService"/> - a stubbed agent never showed the defect, because it is
/// MessageService that resumes a trailing assistant message.
/// </summary>
public class StepOutputHandoverTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Sequential_EachStepKeepsItsOwnAnswer(bool streaming, bool accumulate)
    {
        var model = new Model();
        var orchestrator = new SequentialOrchestrator(new SequentialOrchestratorOptions { AccumulateHistory = accumulate });
        orchestrator.AddAgent(model.Agent("a"));
        orchestrator.AddAgent(model.Agent("b"));
        orchestrator.AddAgent(model.Agent("c"));

        var result = await Run(orchestrator, streaming);

        Answers(result).Should().Equal("a1", "b2", "c3");
        Text(result.FinalOutput!).Should().Be("c3");
        model.Seen.Should().Equal(accumulate
            ? ["User:hi", "User:hi|User:a1", "User:hi|User:a1|User:b2"]
            : ["User:hi", "User:a1", "User:b2"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sequential_ResumedFromACheckpoint_ReadsTheSameInput(bool accumulate)
    {
        var dir = Directory.CreateTempSubdirectory("ironhive-handover-");
        try
        {
            var model = new Model();
            var allow = false;
            SequentialOrchestrator Create()
            {
                var orchestrator = new SequentialOrchestrator(new SequentialOrchestratorOptions
                {
                    AccumulateHistory = accumulate,
                    CheckpointStore = new FileCheckpointStore(dir.FullName),
                    OrchestrationId = "run",
                    ApprovalHandler = (name, _) => Task.FromResult(name != "c" || allow),
                });
                orchestrator.AddAgent(model.Agent("a"));
                orchestrator.AddAgent(model.Agent("b"));
                orchestrator.AddAgent(model.Agent("c"));
                return orchestrator;
            }

            (await Run(Create(), streaming: false)).IsSuccess.Should().BeFalse("c is not approved yet");
            allow = true;
            var result = await Run(Create(), streaming: false);

            Answers(result).Should().Equal("a1", "b2", "c3");
            model.Seen.Last().Should().Be(accumulate ? "User:hi|User:a1|User:b2" : "User:b2");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Graph_FanIn_ReadsEverySourceAsInput(bool streaming)
    {
        var model = new Model();
        var builder = new GraphOrchestratorBuilder()
            .AddNode("a", model.Agent("a")).AddNode("b", model.Agent("b")).AddNode("c", model.Agent("c"))
            .AddEdge("a", "b").AddEdge("a", "c").AddEdge("b", "c")
            .SetStartNode("a").SetOutputNode("c");

        var result = await Run(builder.Build(), streaming);

        Answers(result).Should().Equal("a1", "b2", "c3");
        Text(result.FinalOutput!).Should().Be("c3");
        model.Seen.Should().Equal("User:hi", "User:a1", "User:a1|User:b2");
    }

    [Fact]
    public async Task GroupChat_AnAgentReadsItsOwnEarlierTurnAsItsOwn()
    {
        var model = new Model();
        var orchestrator = new GroupChatOrchestratorBuilder()
            .AddAgent(model.Agent("a")).AddAgent(model.Agent("b"))
            .WithRoundRobin().TerminateAfterRounds(3).Build();

        var result = await Run(orchestrator, streaming: false);

        Answers(result).Should().Equal("a1", "b2", "a3");
        Text(result.FinalOutput!).Should().Be("a3");
        model.Seen.Should().Equal("User:hi", "User:hi|User:a1", "User:hi|Assistant:a1|User:b2");
    }

    [Fact]
    public async Task Handoff_WithoutContext_TheTargetDoesNotContinueTheHandoffText()
    {
        const string Handoff = """{"handoff_to": "b"}""";
        var model = new Model(call => call == 1 ? Handoff : null);
        var orchestrator = new HandoffOrchestratorBuilder()
            .AddAgent(model.Agent("a"), new HandoffTarget { AgentName = "b" })
            .AddAgent(model.Agent("b"))
            .SetInitialAgent("a").Build();

        var result = await Run(orchestrator, streaming: false);

        Answers(result).Should().Equal(Handoff, "b2");
        model.Seen.Last().Should().Be("User:hi|User:" + Handoff);
    }

    [Fact]
    public async Task ACallersOwnTrailingAssistantMessage_IsStillResumed()
    {
        var model = new Model();
        var orchestrator = new SequentialOrchestrator();
        orchestrator.AddAgent(model.Agent("a"));

        await orchestrator.ExecuteAsync([Message.User("hi"), Message.Assistant("so far")], TestContext.Current.CancellationToken);

        model.Seen.Should().Equal("User:hi|Assistant:so far");
    }

    [Fact]
    public void OnlyWhatTheAgentSaid_IsHandedOver()
    {
        var output = Message.Assistant(
            new ThinkingMessageContent { Value = "hm" },
            new ToolMessageContent { Id = "1", Name = "t", IsApproved = true },
            new TextMessageContent { Value = "said" });
        var step = new AgentStepResult { AgentName = "a", IsSuccess = true, Response = new MessageResponse { Message = output } };

        var input = StepOutputs.AsInputFor("b", [output], [step]);

        input.Single().Role.Should().Be(MessageRole.User);
        input.Single().Content.Should().ContainSingle().Which.Should().BeOfType<TextMessageContent>();
        output.Content.Should().HaveCount(3, "the step's own response is not changed");
    }

    private static async Task<OrchestrationResult> Run(IAgentOrchestrator orchestrator, bool streaming)
    {
        if (!streaming)
            return await orchestrator.ExecuteAsync([Message.User("hi")], TestContext.Current.CancellationToken);

        OrchestrationResult? result = null;
        await foreach (var evt in orchestrator.ExecuteStreamingAsync([Message.User("hi")], TestContext.Current.CancellationToken))
            result = evt.Result ?? result;
        return result!;
    }

    private static IEnumerable<string> Answers(OrchestrationResult result) => result.Steps.Select(s => Text(s.Response!.Message!));

    private static string Text(Message message) => string.Concat(message.Content.OfType<TextMessageContent>().Select(c => c.Value));

    // Answers "<agent><call number>" and records what each call was sent (handoff instructions left out).
    private sealed class Model(Func<int, string?>? script = null)
    {
        private int _calls;

        public List<string> Seen { get; } = [];

        public BasicAgent Agent(string name) => new(new MessageService(
            new Dictionary<string, IMessageGenerator> { ["p"] = new Generator(this, name) }))
        { Name = name, Provider = "p", Model = "m" };

        private string Answer(string name, MessageGenerationRequest request)
        {
            Seen.Add(string.Join("|", request.Messages
                .Where(m => !Text(m).Contains("[HANDOFF INSTRUCTIONS", StringComparison.Ordinal))
                .Select(m => $"{m.Role}:{Text(m)}")));
            var call = ++_calls;
            return script?.Invoke(call) ?? $"{name}{call}";
        }

        private sealed class Generator(Model model, string name) : IMessageGenerator
        {
            public Task<int> CountTokensAsync(MessageGenerationRequest request, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public void Dispose() { }

            public Task<MessageResponse> GenerateMessageAsync(MessageGenerationRequest request, CancellationToken cancellationToken = default)
                => Task.FromResult(new MessageResponse
                {
                    DoneReason = MessageDoneReason.EndTurn,
                    Message = Message.Assistant(model.Answer(name, request)),
                });

            public async IAsyncEnumerable<StreamingMessageResponse> GenerateStreamingMessageAsync(
                MessageGenerationRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                var answer = model.Answer(name, request);
                yield return new StreamingMessageBeginResponse();
                yield return new StreamingContentAddedResponse { Index = 0, Content = new TextMessageContent { Value = answer } };
                yield return new StreamingContentCompletedResponse { Index = 0 };
                yield return new StreamingMessageDoneResponse { DoneReason = MessageDoneReason.EndTurn };
                await Task.CompletedTask;
            }
        }
    }
}
