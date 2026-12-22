using AwesomeAssertions;
using Google.GenAI.Types;
using IronHive.Abstractions.Messages;
using IronHive.Providers.GoogleAI;

namespace IronHive.Tests.Providers;

/// <summary>
/// The Gemini generator translates the requested intent into what the target model accepts on the
/// wire, and GoogleAIModelCapabilities is the model-generation policy behind that translation. These
/// facts pin the translation without a network: a minimal thinking level on a model that rejects it
/// (Gemini 3.8 Flash, per the vendor model page) leaves as low; sampling parameters that model must
/// not receive are not forwarded; a Gemini 2.5 model is controlled by thinkingBudget rather than
/// thinkingLevel; and a consumer override wins over the built-in table.
/// </summary>
public class GoogleAIModelCapabilitiesTests
{
    private static GoogleAIMessageGenerator Generator(GoogleAIConfig? config = null)
        => new(config ?? new GoogleAIConfig { ApiKey = "test-key" });

    private static MessageGenerationRequest Request(string model, MessageThinkingEffort? effort = null, float? temperature = null)
        => new()
        {
            Model = model,
            ThinkingEffort = effort,
            Temperature = temperature,
            TopP = temperature is null ? null : 0.9f,
            TopK = temperature is null ? null : 40,
            Messages = [Message.User("Hi")],
        };

    [Fact]
    public void Resolve_LongestPrefixWins_AndUnknownModelIsDefault()
    {
        GoogleAIModelCapabilities.Resolve("gemini-3.8-flash-preview").SupportsMinimalThinking.Should().BeFalse();
        GoogleAIModelCapabilities.Resolve("gemini-2.5-flash").ThinkingControl.Should().Be(GoogleAIThinkingControl.Budget);
        GoogleAIModelCapabilities.Resolve("gemini-2.0-flash").ThinkingControl.Should().Be(GoogleAIThinkingControl.None);
        GoogleAIModelCapabilities.Resolve("gemini-2.5-pro").SupportsZeroThinkingBudget.Should().BeFalse("the longer prefix wins over gemini-2.5");
        GoogleAIModelCapabilities.Resolve("gemini-9-flash").Should().BeSameAs(GoogleAIModelCapabilities.Default);
    }

    // Effort None is "turn thinking off", not "send nothing": on a model that thinks by default the thought
    // tokens are billed against maxOutputTokens and a short answer comes back empty (finishReason MAX_TOKENS).
    [Theory]
    [InlineData("gemini-2.5-flash")]
    [InlineData("gemini-3.6-flash")]
    [InlineData("gemini-3.7-flash")]
    [InlineData("gemini-3.8-flash")]
    public void NoThinking_OnAModelThatCanTurnItOff_IsAZeroBudget(string model)
    {
        var (_, config) = Generator().ToGoogleAIParams(Request(model, MessageThinkingEffort.None));

        config.ThinkingConfig!.ThinkingBudget.Should().Be(0);
        config.ThinkingConfig.ThinkingLevel.Should().BeNull();
        config.ThinkingConfig.IncludeThoughts.Should().NotBe(true);
    }

    [Theory]
    [InlineData("gemini-3.5-flash-lite", true)]
    [InlineData("gemini-3.1-pro-preview", false)]
    [InlineData("gemini-9-flash", true)]
    public void NoThinking_OnAModelThatRejectsAZeroBudget_IsTheLowestLevelItTakes(string model, bool minimal)
    {
        var (_, config) = Generator().ToGoogleAIParams(Request(model, MessageThinkingEffort.None));

        config.ThinkingConfig!.ThinkingLevel.Should().Be(minimal ? ThinkingLevel.Minimal : ThinkingLevel.Low);
        config.ThinkingConfig.ThinkingBudget.Should().BeNull("budget 0 is a 400 on this model");
    }

    [Fact]
    public void NoThinking_OnGemini25Pro_IsTheMinimumBudget()
    {
        var (_, config) = Generator().ToGoogleAIParams(Request("gemini-2.5-pro", MessageThinkingEffort.None));

        config.ThinkingConfig!.ThinkingBudget.Should().Be(128);
    }

    [Fact]
    public void NoThinking_OnGemini20_SendsNoThinkingConfig()
    {
        var (_, config) = Generator().ToGoogleAIParams(Request("gemini-2.0-flash", MessageThinkingEffort.None));

        config.ThinkingConfig.Should().BeNull();
    }

    [Theory]
    [InlineData(MessageThinkingOutput.None, false)]
    [InlineData(MessageThinkingOutput.Summary, true)]
    [InlineData(MessageThinkingOutput.Full, true)]
    public void ThinkingOutput_SetsIncludeThoughts(MessageThinkingOutput output, bool include)
    {
        var request = Request("gemini-3.6-flash", MessageThinkingEffort.Low);
        request.ThinkingOutput = output;

        var (_, config) = Generator().ToGoogleAIParams(request);

        config.ThinkingConfig!.IncludeThoughts.Should().Be(include);
        config.ThinkingConfig.ThinkingLevel.Should().Be(ThinkingLevel.Low, "output does not change the effort");
    }

    [Fact]
    public void ThinkingOutput_WithoutEffort_AsksForThoughtsOnlyOnAThinkingModel()
    {
        var thinking = Request("gemini-2.5-flash");
        thinking.ThinkingOutput = MessageThinkingOutput.Summary;
        var legacy = Request("gemini-2.0-flash");
        legacy.ThinkingOutput = MessageThinkingOutput.Summary;

        var (_, config) = Generator().ToGoogleAIParams(thinking);
        var (_, legacyConfig) = Generator().ToGoogleAIParams(legacy);

        config.ThinkingConfig!.IncludeThoughts.Should().BeTrue();
        config.ThinkingConfig.ThinkingBudget.Should().BeNull("the model's own budget stays");
        legacyConfig.ThinkingConfig.Should().BeNull("Gemini 2.0 has no thinking parameter");
    }

    [Fact]
    public void ThinkingOutput_OnThinkingOff_LeavesTheOffRequestAlone()
    {
        var request = Request("gemini-2.5-flash", MessageThinkingEffort.None);
        request.ThinkingOutput = MessageThinkingOutput.Summary;

        var (_, config) = Generator().ToGoogleAIParams(request);

        config.ThinkingConfig!.ThinkingBudget.Should().Be(0);
        config.ThinkingConfig.IncludeThoughts.Should().NotBe(true);
    }

    [Fact]
    public void UnsetThinking_SendsNoThinkingConfig()
    {
        var (_, config) = Generator().ToGoogleAIParams(Request("gemini-2.5-flash"));

        config.ThinkingConfig.Should().BeNull("unset means the model's own default");
    }

    [Fact]
    public void MinimalThinking_OnGemini38Flash_LeavesAsLow()
    {
        var (_, config) = Generator().ToGoogleAIParams(Request("gemini-3.8-flash", MessageThinkingEffort.Minimal));

        config.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.Low, "minimal returns an error on this model");
        config.ThinkingConfig.ThinkingBudget.Should().BeNull();
    }

    // Vendor thinking guide (2026-11-19): minimal is «Not supported on Gemini 4 models or gemini-3.8-flash»; Hydrogen «rejects minimal with
    // an error» and says to remove temperature / topP / topK. Before the rows existed these ids took the default (minimal accepted).
    [Theory]
    [InlineData("gemini-4-argon")]
    [InlineData("gemini-4-carbon")]
    [InlineData("gemini-4-hydrogen")]
    public void Minimal_And_NoThinking_OnGemini4_LeaveAsLow(string model)
    {
        var (_, minimal) = Generator().ToGoogleAIParams(Request(model, MessageThinkingEffort.Minimal));
        var (_, off) = Generator().ToGoogleAIParams(Request(model, MessageThinkingEffort.None));

        minimal.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.Low);
        off.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.Low);
        off.ThinkingConfig.ThinkingBudget.Should().BeNull("the Gemini 4 thinking guide lists levels only");
    }

    // Live 2026-11-20 (Google.GenAI 2.2.0): xhigh answers 200 on Hydrogen and Neon and 400 «Thinking level XHIGH is not supported for this model»
    // on Argon, Carbon and gemini-3.7-flash. Both directions are pinned - a mapping that sent xhigh everywhere would break three models.
    [Theory]
    [InlineData("gemini-4-hydrogen")]
    [InlineData("gemini-4-neon")]
    [InlineData("gemini-helium")]
    [InlineData("gemini-4-helium")]
    public void XHigh_OnTheModelsThatAcceptIt_GoesOutAsXhigh(string model)
    {
        var (_, config) = Generator().ToGoogleAIParams(Request(model, MessageThinkingEffort.XHigh));

        config.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.Xhigh);
    }

    [Theory]
    [InlineData("gemini-4-argon")]
    [InlineData("gemini-4-carbon")]
    [InlineData("gemini-3.7-flash")]
    [InlineData("gemini-3-pro")]
    public void XHigh_OnTheLevelModelsThatRejectIt_GoesOutAsHigh(string model)
    {
        var (_, config) = Generator().ToGoogleAIParams(Request(model, MessageThinkingEffort.XHigh));

        config.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.High);
    }

    // Live 2026-12-22: Helium is the one Gemini 4 model that takes minimal. gemini-4-helium must not fall to the gemini-4 row, which lowers it.
    [Theory]
    [InlineData("gemini-helium")]
    [InlineData("gemini-4-helium")]
    public void Minimal_And_NoThinking_OnHelium_LeaveAsMinimal(string model)
    {
        var (_, minimal) = Generator().ToGoogleAIParams(Request(model, MessageThinkingEffort.Minimal));
        var (_, off) = Generator().ToGoogleAIParams(Request(model, MessageThinkingEffort.None));

        minimal.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.Minimal);
        off.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.Minimal);
        off.ThinkingConfig.ThinkingBudget.Should().BeNull();
    }

    [Fact]
    public void XHighSupport_IsOptInPerModel()
    {
        GoogleAIModelCapabilities.Default.SupportsXHighThinking.Should().BeFalse("an unknown model gets the level every Level model has");
        GoogleAIModelCapabilities.Resolve("gemini-4-hydrogen").SupportsXHighThinking.Should().BeTrue();
        GoogleAIModelCapabilities.Resolve("gemini-4-neon-preview").SupportsXHighThinking.Should().BeTrue("the longer id prefix wins over gemini-4");
        GoogleAIModelCapabilities.Resolve("gemini-4-argon").SupportsXHighThinking.Should().BeFalse();
    }

    [Fact]
    public void SamplingParameters_OnGemini4_AreDroppedOnHydrogenOnly()
    {
        var (_, hydrogen) = Generator().ToGoogleAIParams(Request("gemini-4-hydrogen", temperature: 0.2f));
        var (_, argon) = Generator().ToGoogleAIParams(Request("gemini-4-argon", temperature: 0.2f));

        hydrogen.Temperature.Should().BeNull();
        hydrogen.TopP.Should().BeNull();
        hydrogen.TopK.Should().BeNull();
        argon.Temperature.Should().Be(0.2f, "the vendor names the sampling restriction for Hydrogen only");
    }

    [Fact]
    public void MinimalThinking_OnGemini36Flash_StaysMinimal()
    {
        var (_, config) = Generator().ToGoogleAIParams(Request("gemini-3.6-flash", MessageThinkingEffort.Minimal));

        config.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.Minimal);
    }

    [Fact]
    public void SamplingParameters_OnGemini38Flash_AreNotForwarded()
    {
        var (_, flash38) = Generator().ToGoogleAIParams(Request("gemini-3.8-flash", temperature: 0.2f));
        var (_, pro3) = Generator().ToGoogleAIParams(Request("gemini-3-pro", temperature: 0.2f));

        flash38.Temperature.Should().BeNull();
        flash38.TopP.Should().BeNull();
        flash38.TopK.Should().BeNull();
        pro3.Temperature.Should().Be(0.2f);
        pro3.TopP.Should().Be(0.9f);
        pro3.TopK.Should().Be(40);
    }

    [Fact]
    public void Thinking_OnGemini25_IsABudgetNotALevel()
    {
        var (_, config) = Generator().ToGoogleAIParams(Request("gemini-2.5-flash", MessageThinkingEffort.Low));

        config.ThinkingConfig!.ThinkingLevel.Should().BeNull();
        config.ThinkingConfig.ThinkingBudget.Should().Be(4_000);
    }

    /// <summary>
    /// Gemini 2.5 counts thoughts against maxOutputTokens, so a budget the cap cannot hold returns no text. The budget is
    /// fitted inside MaxTokens; when not even the smallest 2.5 budget fits, thinking is turned off where the model allows it.
    /// </summary>
    [Theory]
    [InlineData("gemini-2.5-flash", 4_000, 3_000)]   // Low 4,000 under a 4,000 cap: a quarter left for the answer
    [InlineData("gemini-2.5-flash", 256, 0)]         // no room: off
    [InlineData("gemini-2.5-pro", 256, 128)]         // no room, and Pro cannot turn thinking off: its minimum
    [InlineData("gemini-2.5-flash", 60_000, 4_000)]  // room for both: the effort's budget
    public void Thinking_OnGemini25_FitsTheBudgetInsideMaxTokens(string model, int maxTokens, int expectedBudget)
    {
        var request = Request(model, MessageThinkingEffort.Low);
        request.MaxTokens = maxTokens;

        var (_, config) = Generator().ToGoogleAIParams(request);

        config.ThinkingConfig!.ThinkingBudget.Should().Be(expectedBudget);
        config.MaxOutputTokens.Should().Be(maxTokens);
    }

    [Fact]
    public void Thinking_OnGemini20_SendsNoThinkingConfig()
    {
        var (_, config) = Generator().ToGoogleAIParams(Request("gemini-2.0-flash", MessageThinkingEffort.Low));

        config.ThinkingConfig.Should().BeNull();
    }

    [Fact]
    public void Override_WinsOverBuiltIn()
    {
        var config = new GoogleAIConfig
        {
            ApiKey = "test-key",
            ModelCapabilities = new Dictionary<string, GoogleAIModelCapabilities>
            {
                ["gemini-3.8-flash"] = new() { SupportsMinimalThinking = true, SupportsSamplingParameters = true },
            },
        };

        var (_, generated) = Generator(config).ToGoogleAIParams(Request("gemini-3.8-flash", MessageThinkingEffort.Minimal, temperature: 0.2f));

        generated.ThinkingConfig!.ThinkingLevel.Should().Be(ThinkingLevel.Minimal);
        generated.Temperature.Should().Be(0.2f);
    }
}
