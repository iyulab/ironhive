using System.ClientModel.Primitives;
using AwesomeAssertions;
using IronHive.Abstractions.Messages;
using IronHive.Providers.OpenAI;
using OpenAI.Responses;

namespace IronHive.Tests.Providers;

/// <summary>
/// The Responses generator translates the requested reasoning effort into a value the target model accepts.
/// The accepted sets are the vendor's own validation messages (2026-09-17): gpt-4 models take no
/// reasoning.effort at all, gpt-5 takes minimal..high, gpt-5.1 none..high, gpt-5.4/5.5 none..xhigh,
/// gpt-5.6 adds max, the o-series takes low..high. Sending anything outside the set is a 400.
/// </summary>
public class OpenAIModelCapabilitiesTests
{
    private static string? WireEffort(string model, MessageThinkingEffort? effort,
        IReadOnlyDictionary<string, OpenAIModelCapabilities>? overrides = null)
    {
        var options = OpenAIMessageGenerator.BuildOptions(
            new MessageGenerationRequest { Model = model, ThinkingEffort = effort, Messages = [Message.User("Hi")] },
            overrides);
        if (options.ReasoningOptions is null)
            return null;
        using var doc = System.Text.Json.JsonDocument.Parse(ModelReaderWriter.Write(options).ToString());
        return doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString();
    }

    [Theory]
    // None is "off": none where the model has it, otherwise its lowest value.
    [InlineData("gpt-5.5", MessageThinkingEffort.None, "none")]
    [InlineData("gpt-5.1-2025-11-13", MessageThinkingEffort.None, "none")]
    [InlineData("gpt-5-mini", MessageThinkingEffort.None, "minimal")]
    [InlineData("o4-mini", MessageThinkingEffort.None, "low")]
    // Minimal is rejected from gpt-5.1 on — the nearest thinking value is low.
    [InlineData("gpt-5.1", MessageThinkingEffort.Minimal, "low")]
    [InlineData("gpt-5.4-mini", MessageThinkingEffort.Minimal, "low")]
    [InlineData("gpt-5-nano", MessageThinkingEffort.Minimal, "minimal")]
    // XHigh is rejected by gpt-5, gpt-5.1 and the o-series — high is the ceiling there.
    [InlineData("gpt-5", MessageThinkingEffort.XHigh, "high")]
    [InlineData("gpt-5.1", MessageThinkingEffort.XHigh, "high")]
    [InlineData("o3", MessageThinkingEffort.XHigh, "high")]
    [InlineData("gpt-5.5", MessageThinkingEffort.XHigh, "xhigh")]
    [InlineData("gpt-5.6-luna", MessageThinkingEffort.XHigh, "xhigh")]
    // gpt-6 generation (vendor model pages, 2026-11-19): Astra, Sol 6.1 and the 6.2 models have no `none` (the 6.2 page: "The API
    // rejects requests that set reasoning effort to `none`"), so None goes out as their lowest value; Sol, Luna and Terra 6.1 keep none.
    [InlineData("gpt-6.2-sol", MessageThinkingEffort.None, "low")]
    [InlineData("gpt-6.2-astra", MessageThinkingEffort.None, "low")]
    [InlineData("gpt-6.1-sol", MessageThinkingEffort.None, "low")]
    [InlineData("gpt-6-astra", MessageThinkingEffort.None, "low")]
    [InlineData("gpt-6-sol", MessageThinkingEffort.None, "none")]
    [InlineData("gpt-6-luna", MessageThinkingEffort.None, "none")]
    [InlineData("gpt-6.1-terra", MessageThinkingEffort.None, "none")]
    [InlineData("gpt-6.2-sol", MessageThinkingEffort.XHigh, "xhigh")]
    [InlineData("gpt-6.2-astra", MessageThinkingEffort.Minimal, "low")]
    [InlineData("gpt-6.3-astra", MessageThinkingEffort.None, "low")]
    [InlineData("gpt-6.3-astra-healthcare", MessageThinkingEffort.Minimal, "low")]
    [InlineData("gpt-6.3-astra", MessageThinkingEffort.XHigh, "xhigh")]
    // A model newer than the table is assumed to be the latest generation.
    [InlineData("gpt-7", MessageThinkingEffort.Medium, "medium")]
    public void Effort_IsAValueTheModelAccepts(string model, MessageThinkingEffort effort, string expected)
    {
        WireEffort(model, effort).Should().Be(expected);
    }

    [Theory]
    [InlineData("gpt-4.1-mini", MessageThinkingEffort.High)]
    [InlineData("gpt-4o", MessageThinkingEffort.None)]
    public void Effort_OnAModelWithoutReasoning_IsNotSent(string model, MessageThinkingEffort effort)
    {
        WireEffort(model, effort).Should().BeNull("'reasoning.effort' is not supported with this model");
    }

    [Fact]
    public void UnsetEffort_IsNotSent()
    {
        WireEffort("gpt-5.5", null).Should().BeNull("unset means the model's own default");
    }

    [Fact]
    public void NoneEffort_DoesNotAskForEncryptedReasoning()
    {
        var options = OpenAIMessageGenerator.BuildOptions(
            new MessageGenerationRequest { Model = "gpt-5.5", ThinkingEffort = MessageThinkingEffort.None, Messages = [Message.User("Hi")] },
            null);

        options.IncludedProperties.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData(MessageThinkingOutput.Summary, "auto")]
    [InlineData(MessageThinkingOutput.Full, "detailed")]
    [InlineData(MessageThinkingOutput.None, null)]
    public void ThinkingOutput_SetsTheSummaryRequest(MessageThinkingOutput? output, string? summary)
    {
        var options = OpenAIMessageGenerator.BuildOptions(
            new MessageGenerationRequest { Model = "gpt-5.5", ThinkingEffort = MessageThinkingEffort.Medium, ThinkingOutput = output, Messages = [Message.User("Hi")] },
            null);

        using var doc = System.Text.Json.JsonDocument.Parse(ModelReaderWriter.Write(options).ToString());
        var reasoning = doc.RootElement.GetProperty("reasoning");
        if (summary is null)
            reasoning.TryGetProperty("summary", out _).Should().BeFalse();
        else
            reasoning.GetProperty("summary").GetString().Should().Be(summary);
        options.IncludedProperties.Should().ContainSingle("encrypted reasoning is kept for multi-turn continuity regardless");
    }

    [Fact]
    public void Override_WinsOverBuiltIn()
    {
        var overrides = new Dictionary<string, OpenAIModelCapabilities>
        {
            ["gpt-4.1"] = new() { ReasoningEfforts = ["low", "high"] },
        };

        WireEffort("gpt-4.1-mini", MessageThinkingEffort.Medium, overrides).Should().Be("high", "ties go to the higher value");
    }

    // ---- fine-tuned models ----

    [Theory]
    [InlineData("ft:gpt-4o-mini-2024-07-18:acme::abc", "gpt-4o-mini-2024-07-18")]
    [InlineData("ft:gpt-4.1-mini:acme:run-7:xyz", "gpt-4.1-mini")]
    [InlineData("ft:gpt-5.4-pro", "gpt-5.4-pro")]
    [InlineData("ft:o3:acme::abc", "o3")]
    public void A_fine_tuned_id_takes_the_row_of_its_base_model(string fineTuned, string baseModel)
        => OpenAIModelCapabilities.Resolve(fineTuned).Should().BeSameAs(OpenAIModelCapabilities.Resolve(baseModel));

    [Fact]
    public void A_fine_tune_of_a_model_without_reasoning_is_sent_no_effort()
        => WireEffort("ft:gpt-4o-mini-2024-07-18:acme::abc", MessageThinkingEffort.High).Should().BeNull();

    [Theory]
    [InlineData("gpt-4o:custom")]
    [InlineData("acme:gpt-4o")]
    [InlineData("ft:")]
    public void An_id_with_a_colon_that_is_not_a_fine_tune_is_resolved_as_it_is(string model)
    {
        var expected = model.StartsWith("gpt-4", StringComparison.Ordinal)
            ? OpenAIModelCapabilities.Resolve("gpt-4o")
            : OpenAIModelCapabilities.Default;

        OpenAIModelCapabilities.Resolve(model).Should().BeSameAs(expected);
    }

    [Fact]
    public void A_consumer_row_for_the_fine_tuned_id_itself_or_for_its_base_wins()
    {
        var exact = new OpenAIModelCapabilities { ReasoningEfforts = ["low"] };
        var onBase = new OpenAIModelCapabilities { ReasoningEfforts = ["high"] };

        OpenAIModelCapabilities.Resolve("ft:gpt-4o-mini:acme::abc",
            new Dictionary<string, OpenAIModelCapabilities> { ["ft:gpt-4o-mini:acme"] = exact, ["gpt-4o-mini"] = onBase }).Should().BeSameAs(exact);
        OpenAIModelCapabilities.Resolve("ft:gpt-4o-mini:acme::abc",
            new Dictionary<string, OpenAIModelCapabilities> { ["gpt-4o-mini"] = onBase }).Should().BeSameAs(onBase);
    }
}
