namespace IronHive.Providers.GoogleAI;

/// <summary>
/// Gemini 모델이 thinking 을 제어받는 형태입니다.
/// </summary>
public enum GoogleAIThinkingControl
{
    /// <summary>
    /// thinking 파라미터를 보내지 않습니다 — thinking 을 지원하지 않는 세대(Gemini 2.0 이하).
    /// </summary>
    None,

    /// <summary>
    /// <c>thinkingConfig.thinkingBudget</c>(토큰 예산) — Gemini 2.5 계열.
    /// https://ai.google.dev/gemini-api/docs/thinking
    /// </summary>
    Budget,

    /// <summary>
    /// <c>thinkingConfig.thinkingLevel</c>(<c>minimal</c>/<c>low</c>/<c>medium</c>/<c>high</c>) — Gemini 3 계열.
    /// </summary>
    Level,
}

/// <summary>
/// 특정 Gemini 모델(세대)이 wire 에서 받아들이는 것 — 「요청된 의도」를 「그 모델이 받는 wire」로 번역할 때
/// 생성기가 참조하는 정책입니다.
/// </summary>
/// <remarks>
/// <para>
/// 모델 세대 규칙은 vendor 지식이므로 이 provider 안에 둡니다(<c>IronHive.Abstractions</c>는 provider 중립).
/// 내장 표는 <see cref="Resolve"/>가 모델 id 의 <b>가장 긴 접두 일치</b>로 찾고, 소비자는
/// <see cref="GoogleAIConfig.ModelCapabilities"/> / <see cref="VertexAIConfig.ModelCapabilities"/>로 모델(또는
/// 접두)별 항목을 덮어써 새 모델을 코드 수정 없이 선언할 수 있습니다 — 소비자 항목이 내장 표보다 우선합니다.
/// </para>
/// <para>
/// 근거(2026-09 vendor 문서): Gemini 3.8 Flash — <c>minimal</c> thinking level 은 오류를 반환하고,
/// <c>temperature</c>/<c>topP</c>/<c>topK</c>는 설정하지 않도록 안내. Gemini 2.5 는 <c>thinkingLevel</c>이 아니라
/// <c>thinkingBudget</c>으로 제어합니다. thinking 끄기(<see cref="SupportsZeroThinkingBudget"/>)와 <c>minimal</c> 거부 행은
/// 2026-09-17 실키 실측입니다(내장 표 주석 참조).
/// </para>
/// </remarks>
public sealed record GoogleAIModelCapabilities
{
    /// <summary>
    /// thinking 제어 형태. 기본값 <see cref="GoogleAIThinkingControl.Level"/>(Gemini 3 계열).
    /// </summary>
    public GoogleAIThinkingControl ThinkingControl { get; init; } = GoogleAIThinkingControl.Level;

    /// <summary>
    /// <c>thinkingLevel: minimal</c>을 받는지 여부(<see cref="ThinkingControl"/>이 <see cref="GoogleAIThinkingControl.Level"/>일
    /// 때만 의미). <c>false</c>이면 지원되는 최저 단계 <c>low</c>로 강등합니다. 기본값 <c>true</c>.
    /// </summary>
    public bool SupportsMinimalThinking { get; init; } = true;

    /// <summary>
    /// <c>thinkingLevel: xhigh</c>를 받는지 여부(<see cref="ThinkingControl"/>이 <see cref="GoogleAIThinkingControl.Level"/>일
    /// 때만 의미). <c>true</c>이면 <see cref="IronHive.Abstractions.Messages.MessageThinkingEffort.XHigh"/> 요청이
    /// <c>xhigh</c>로 나가고, <c>false</c>이면 모델이 받는 최고 단계 <c>high</c>로 갑니다(다른 Level 모델은 <c>xhigh</c>에
    /// 400 «Thinking level XHIGH is not supported for this model»). 기본값 <c>false</c>. 2026-11-20 실키 실측: Gemini 4
    /// Hydrogen · Neon 만 받고 Argon · Carbon · 3.7 Flash 는 거부합니다. Gemini Helium 도 받습니다(2026-12-22 실측).
    /// </summary>
    public bool SupportsXHighThinking { get; init; }

    /// <summary>
    /// <c>thinkingConfig.thinkingBudget: 0</c>이 이 모델에서 thinking 을 끄는지 여부 — 요청의
    /// <see cref="IronHive.Abstractions.Messages.MessageThinkingEffort.None"/>을 번역할 때 참조합니다.
    /// <c>true</c>이면 제어 형태와 무관하게 예산 0 을 보냅니다(Gemini 3 flash 도 호환 파라미터로 받음).
    /// <c>false</c>이면 끌 수 없는 모델로 보고 가장 낮은 단계를 보냅니다 — <see cref="GoogleAIThinkingControl.Level"/>은
    /// <c>minimal</c>(받지 않으면 <c>low</c>), <see cref="GoogleAIThinkingControl.Budget"/>은 문서상 최소 예산 128.
    /// 기본값 <c>false</c> — 모르는 모델에 예산 0 을 보내면 호출이 400 으로 거부됩니다(Gemini 3.1 Pro: «only works in
    /// thinking mode», Gemini 3.5 Flash-Lite: «invalid argument»).
    /// </summary>
    public bool SupportsZeroThinkingBudget { get; init; }

    /// <summary>
    /// <c>temperature</c>/<c>topP</c>/<c>topK</c>를 받는지 여부. <c>false</c>이면 요청의 값을 전달하지 않습니다
    /// (vendor 가 설정하지 말라고 안내한 모델에서 무음 무시 대신 요청 실패로 바뀌는 것을 막기 위함) — 호출자가 값을 넣었으면 응답에
    /// <see cref="IronHive.Abstractions.Messages.MessageWarningCodes.SamplingParametersNotApplied"/> 경고가 실립니다. 기본값 <c>true</c>.
    /// </summary>
    public bool SupportsSamplingParameters { get; init; } = true;

    /// <summary>
    /// <c>functionResponse.parts</c>에 <c>inlineData</c>(이미지·오디오 도구 결과)를 받는지 여부. <c>false</c>이면
    /// 비텍스트 도구 결과 블록을 무엇이 빠졌는지 이름 붙인 텍스트 자리표시자로 바꿔 <c>result</c>에 싣습니다 —
    /// Gemini 2.5 는 <c>400 Multimodal function responses are not supported for this model</c>로 호출 자체를
    /// 거부하고, Gemini 3 계열은 받습니다. 기본값 <c>true</c>.
    /// </summary>
    public bool SupportsMultimodalFunctionResponse { get; init; } = true;

    /// <summary>
    /// 내장 표에 없는 모델의 정책 — 최신 세대와 같다고 가정합니다.
    /// </summary>
    public static GoogleAIModelCapabilities Default { get; } = new();

    /// <summary>
    /// 내장 표. 키는 모델 id 또는 그 접두.
    /// </summary>
    public static IReadOnlyDictionary<string, GoogleAIModelCapabilities> BuiltIn { get; } = BuildBuiltIn();

    /// <summary>
    /// 모델 id 에 적용할 정책을 찾습니다. 소비자 항목(<paramref name="overrides"/>) → 내장 표 순으로, 각각
    /// 정확 일치 → 가장 긴 접두 일치로 찾고, 어디에도 없으면 <see cref="Default"/>.
    /// </summary>
    public static GoogleAIModelCapabilities Resolve(
        string model,
        IReadOnlyDictionary<string, GoogleAIModelCapabilities>? overrides = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        return Match(model, overrides) ?? Match(model, BuiltIn) ?? Default;
    }

    private static GoogleAIModelCapabilities? Match(
        string model,
        IReadOnlyDictionary<string, GoogleAIModelCapabilities>? table)
    {
        if (table is null || table.Count == 0) return null;
        if (table.TryGetValue(model, out var exact)) return exact;

        GoogleAIModelCapabilities? best = null;
        var bestLength = -1;
        foreach (var (key, value) in table)
        {
            if (key.Length > bestLength && model.StartsWith(key, StringComparison.Ordinal))
            {
                best = value;
                bestLength = key.Length;
            }
        }
        return best;
    }

    private static Dictionary<string, GoogleAIModelCapabilities> BuildBuiltIn()
    {
        // Pre-Gemini-3 generations reject inlineData inside functionResponse.parts.
        var noThinking = new GoogleAIModelCapabilities { ThinkingControl = GoogleAIThinkingControl.None, SupportsMultimodalFunctionResponse = false };
        var budget = new GoogleAIModelCapabilities { ThinkingControl = GoogleAIThinkingControl.Budget, SupportsMultimodalFunctionResponse = false, SupportsZeroThinkingBudget = true };

        // Thinking-off rows are live-measured (2026-09-17, generateContent, "Reply with the single word: pong",
        // maxOutputTokens 20): thinkingBudget 0 → no thought tokens on 2.5/3.6/3.7/3.8 Flash; rejected by
        // 3.1 Pro ("only works in thinking mode") and 3.5 Flash-Lite ("invalid argument"); thinkingLevel
        // minimal rejected by 3.1 Pro, 3.7 Flash and 3.8 Flash.
        return new Dictionary<string, GoogleAIModelCapabilities>(StringComparer.Ordinal)
        {
            // Gemini 1.5 / 2.0 — no thinking parameter.
            ["gemini-1.5"] = noThinking,
            ["gemini-2.0"] = noThinking,
            // Gemini 2.5 — thinkingBudget; no multimodal function responses (400 on inlineData).
            ["gemini-2.5"] = budget,
            // Gemini 2.5 Pro cannot disable thinking (vendor minimum budget 128).
            ["gemini-2.5-pro"] = budget with { SupportsZeroThinkingBudget = false },
            // Gemini 3 Pro — levels low/high only; always thinks.
            ["gemini-3-pro"] = new GoogleAIModelCapabilities { SupportsMinimalThinking = false },
            ["gemini-3.1-pro"] = new GoogleAIModelCapabilities { SupportsMinimalThinking = false },
            ["gemini-3.6-flash"] = new GoogleAIModelCapabilities { SupportsZeroThinkingBudget = true },
            ["gemini-3.7-flash"] = new GoogleAIModelCapabilities { SupportsMinimalThinking = false, SupportsZeroThinkingBudget = true },
            // Gemini 4 (Argon / Carbon / Hydrogen; vendor thinking guide and generateContent, both 2026-11-19: minimal is a 400 on all three): levels low..high
            // (Hydrogen also xhigh), «minimal» is «Not supported on Gemini 4 models», so None and Minimal leave as low. Hydrogen's
            // what's-new page says to remove temperature / topP / topK (out-of-range values are a 400). The family prefix is the
            // vendor's own grouping; the thinking guide lists no budget form, so a zero budget is not sent.
            ["gemini-4"] = new GoogleAIModelCapabilities { SupportsMinimalThinking = false },
            // xhigh: live 2026-11-20 with Google.GenAI 2.2.0 (`ThinkingLevel.Xhigh`) - Hydrogen and Neon answer 200, Argon / Carbon answer 400
            // «Thinking level XHIGH is not supported for this model» (as does gemini-3.7-flash), so the row is per id, not per family.
            // Neon is the family row (minimal off, sampling parameters as the family) plus xhigh: only the level was probed.
            ["gemini-4-hydrogen"] = new GoogleAIModelCapabilities { SupportsMinimalThinking = false, SupportsSamplingParameters = false, SupportsXHighThinking = true },
            ["gemini-4-neon"] = new GoogleAIModelCapabilities { SupportsMinimalThinking = false, SupportsXHighThinking = true },
            // Gemini Helium (generateContent, 2026-12-22): minimal / low / medium / high / xhigh all answer 200 under both served ids. Minimal still
            // spends a few thought tokens on a hard prompt, and so does a zero budget, so None leaves as minimal - the form the guide documents.
            ["gemini-helium"] = new GoogleAIModelCapabilities { SupportsXHighThinking = true },
            ["gemini-4-helium"] = new GoogleAIModelCapabilities { SupportsXHighThinking = true },
            // Gemini 3.8 Flash — minimal level returns an error; sampling parameters must not be set.
            ["gemini-3.8-flash"] = new GoogleAIModelCapabilities
            {
                SupportsMinimalThinking = false,
                SupportsSamplingParameters = false,
                SupportsZeroThinkingBudget = true,
            },
        };
    }
}
