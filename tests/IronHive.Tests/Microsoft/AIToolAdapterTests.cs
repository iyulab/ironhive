using AwesomeAssertions;
using IronHive.Abstractions.Messages.Content;
using IronHive.Abstractions.Tools;
using IronHive.Extensions.AI;
using Microsoft.Extensions.AI;

namespace IronHive.Tests.Microsoft;

public class AIToolAdapterTests
{
    private static string Text(ToolOutput output) =>
        output.Content.OfType<TextMessageContent>().Single().Value;

    [Fact]
    public void Constructor_NullAiTool_ThrowsArgumentNullException()
    {
        var act = () => new AIToolAdapter(null!);

        act.Should().Throw<ArgumentNullException>()
            .And.ParamName.Should().Be("aiTool");
    }

    [Fact]
    public void Properties_ProjectFromWrappedAIFunction()
    {
        var function = AIFunctionFactory.Create(
            (string name) => $"hello {name}",
            name: "greet",
            description: "Greets a name");
        var tool = new AIToolAdapter(function);

        tool.UniqueName.Should().Be("greet");
        tool.Description.Should().Be("Greets a name");
        tool.Parameters.Should().NotBeNull();
        tool.RequiresApproval.Should().BeFalse();
    }

    [Fact]
    public void RequiresApproval_FunctionMarkedApprovalRequired_KeepsTheMark()
    {
        var marked = new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() => "gone", name: "delete_all"));

        new AIToolAdapter(marked).RequiresApproval.Should().BeTrue();
        new AIToolAdapter(new RenamedFunction(marked)).RequiresApproval.Should()
            .BeTrue("a wrapper around the marked function does not lift the mark");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequiresApproval_StatedByTheCaller_WinsOverTheMark(bool requiresApproval)
    {
        var plain = AIFunctionFactory.Create(() => "ok", name: "plain");

        new AIToolAdapter(plain, requiresApproval).RequiresApproval.Should().Be(requiresApproval);
        new AIToolAdapter(new ApprovalRequiredAIFunction(plain), requiresApproval).RequiresApproval.Should().Be(requiresApproval);
    }

    private sealed class RenamedFunction(AIFunction inner) : DelegatingAIFunction(inner)
    {
        public override string Name => "renamed";
    }

    [Fact]
    public async Task InvokeAsync_ExecutableAIFunction_ReturnsSuccessWithResult()
    {
        var function = AIFunctionFactory.Create(
            (string name) => $"hello {name}",
            name: "greet");
        var tool = new AIToolAdapter(function);

        var output = await tool.InvokeAsync(new ToolInput(new Dictionary<string, object?>
        {
            ["name"] = "world"
        }), TestContext.Current.CancellationToken);

        output.IsSuccess.Should().BeTrue();
        Text(output).Should().Contain("hello world");
    }

    [Fact]
    public async Task InvokeAsync_FunctionThrows_ReturnsFailureWithMessage()
    {
        var function = AIFunctionFactory.Create(
            () => { throw new InvalidOperationException("boom"); },
            name: "explode");
        var tool = new AIToolAdapter(function);

        var output = await tool.InvokeAsync(new ToolInput(), TestContext.Current.CancellationToken);

        output.IsSuccess.Should().BeFalse();
        Text(output).Should().Be("boom");
    }

    [Fact]
    public async Task InvokeAsync_DeclarationOnlyAITool_ReturnsFailure()
    {
        var function = AIFunctionFactory.Create((string name) => $"hello {name}", name: "greet");
        var declarationOnly = function.AsDeclarationOnly();
        var tool = new AIToolAdapter(declarationOnly);

        var output = await tool.InvokeAsync(new ToolInput(), TestContext.Current.CancellationToken);

        output.IsSuccess.Should().BeFalse();
        Text(output).Should().Contain("greet");
    }
}
