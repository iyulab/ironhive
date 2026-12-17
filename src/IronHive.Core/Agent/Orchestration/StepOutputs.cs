using IronHive.Abstractions.Agent.Orchestration;
using IronHive.Abstractions.Messages;
using IronHive.Abstractions.Messages.Content;

namespace IronHive.Core.Agent.Orchestration;

/// <summary>Turns the outputs of earlier steps into what the next agent reads.</summary>
internal static class StepOutputs
{
    /// <summary>
    /// The input of one agent: another agent's output in it becomes a user message holding what that agent said (text,
    /// images, audio - not its thinking or its tool calls). The agent's own earlier output stays an assistant message,
    /// unless it is the last one.
    /// </summary>
    /// <remarks>
    /// A conversation that ends with an assistant message asks the model to go on writing that message, and
    /// <see cref="MessageContext"/> adds the new answer to the same object (that is how a call waiting for approval
    /// resumes). So the next agent continued the previous agent's text, its response held both answers, and the previous
    /// step's response changed after the fact. The messages are copied here, so a step's response is never shared.
    /// <para>
    /// The orchestrator's history itself keeps the outputs as assistant messages: context scopes, speaker selectors and
    /// checkpoints read it. Which message is whose is found by position - the outputs are the last assistant messages of
    /// the history, in step order - so it also holds for a history read back from a checkpoint.
    /// </para>
    /// </remarks>
    /// <param name="agentName">The agent that is about to run.</param>
    /// <param name="messages">Its input, after the context scope.</param>
    /// <param name="earlierSteps">The steps whose outputs are in <paramref name="messages"/>, in the same order.</param>
    public static List<Message> AsInputFor(
        string agentName, List<Message> messages, IReadOnlyList<AgentStepResult>? earlierSteps)
    {
        var authors = new Stack<string>((earlierSteps ?? [])
            .Where(s => s is { IsSuccess: true, Response.Message: not null })
            .Select(s => s.AgentName));
        if (authors.Count == 0)
            return messages;

        var input = new List<Message>(messages);
        for (var i = input.Count - 1; i >= 0 && authors.Count > 0; i--)
        {
            if (input[i].Role != MessageRole.Assistant)
                continue;

            var isOwn = authors.Pop() == agentName;
            if (!isOwn || i == input.Count - 1)
                input[i] = AsUserMessage(input[i]);
        }

        return input;
    }

    private static Message AsUserMessage(Message output)
    {
        var said = output.Content
            .Where(c => c is not (ThinkingMessageContent or ToolMessageContent)
                && c is not TextMessageContent { Value: null or "" })
            .ToList();

        // Nothing a user message can carry (a step that ended on a tool call): left as it is, but not shared.
        return said.Count > 0
            ? new Message { Role = MessageRole.User, Content = said }
            : new Message { Role = output.Role, Content = [.. output.Content] };
    }
}
