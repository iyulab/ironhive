namespace IronHive.Abstractions.Messages;

/// <summary>
/// 요청과 다르게 처리한 것을 응답이 알리는 항목입니다. 호출자가 요청한 설정을 공급자가 적용하지 못하고 계속 진행한 경우
/// (예외로 끝내기엔 약한 선택 사항) 응답의 <see cref="MessageResponse.Warnings"/> 에 실립니다.
/// </summary>
/// <param name="Code">변하지 않는 식별자 (<see cref="MessageWarningCodes"/>).</param>
/// <param name="Message">사람이 읽는 설명 — 무엇을 요청했고 왜 적용하지 못했는지.</param>
public sealed record MessageWarning(string Code, string Message)
{
    /// <summary>
    /// 사고(thinking)를 요청했지만 <see cref="MessageGenerationRequest.MaxTokens"/> 안에 공급자의 최소 사고 예산이
    /// 들어가지 않아 사고를 켜지 않았음을 알립니다. MaxTokens 를 자동으로 올리지 않습니다(비용이 달라지므로).
    /// </summary>
    /// <param name="minimumBudget">공급자가 받는 최소 사고 예산(토큰).</param>
    /// <param name="maxTokens">요청의 MaxTokens.</param>
    public static MessageWarning ThinkingNotApplied(int minimumBudget, int? maxTokens) => new(
        MessageWarningCodes.ThinkingNotApplied,
        $"ThinkingEffort was requested but thinking was not applied: MaxTokens ({(maxTokens is { } max ? max.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unset")}) leaves less than the " +
        $"provider's minimum thinking budget of {minimumBudget} tokens once room for the answer is kept. Raise MaxTokens to get thinking.");

    /// <summary>
    /// 서버가 <c>reasoning_effort</c> 를 있는 그대로 받지 않아(400) 요청을 서버가 말한 모양으로 한 번 다시 보냈고, 같은 엔드포인트·모델의
    /// 이후 호출도 그 모양으로 보냄을 알립니다. 알림은 그것을 배운 호출의 응답에만 한 번 실립니다.
    /// </summary>
    /// <param name="adaptation">무엇을 바꿔 보냈는지(영문 한 문장).</param>
    public static MessageWarning ReasoningEffortAdapted(string adaptation) => new(MessageWarningCodes.ReasoningEffortAdapted, adaptation);

    /// <summary>
    /// 호출자가 넣은 샘플링 값(<c>temperature</c> · <c>top_p</c> · <c>top_k</c>)을 모델이 받지 않아 요청에 싣지 않았음을 알립니다.
    /// 모델은 자기 기본값으로 동작합니다. 값을 뺀 호출마다 실립니다(값을 넣지 않은 호출에는 없습니다).
    /// </summary>
    /// <param name="model">요청의 모델 id.</param>
    /// <param name="parameters">싣지 않은 값의 wire 이름(<c>temperature</c> · <c>top_p</c> · <c>top_k</c>).</param>
    /// <param name="condition">
    /// 모델이 값을 아예 받지 않는 것이 아니라 이 요청의 조건에서만 받지 않을 때, 그 조건(영문 구 —
    /// <see cref="WhileThinking"/> · <see cref="TogetherWithTemperature"/>). 없으면 <see langword="null"/>.
    /// </param>
    public static MessageWarning SamplingParametersNotApplied(
        string model, IReadOnlyList<string> parameters, string? condition = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return new(MessageWarningCodes.SamplingParametersNotApplied,
            $"The model '{model}' does not accept {string.Join(", ", parameters)}{(condition is null ? "" : " " + condition)}: " +
            $"the request was sent without {(parameters.Count == 1 ? "it" : "them")}, so the model used its default there.");
    }

    /// <summary>
    /// 모델이 응답 형식(<c>response_format</c> — JSON 모드나 JSON 스키마)을 받지 않아 형식 없이 요청을 보냈습니다. 답은 형식 보장이
    /// 없으니, JSON 이 필요한 호출자는 이 경고를 보고 답을 직접 검증합니다.
    /// </summary>
    /// <param name="model">요청한 모델.</param>
    /// <param name="format">뺀 형식의 종류 — <c>json_object</c> 또는 <c>json_schema</c>.</param>
    public static MessageWarning ResponseFormatNotApplied(string model, string format) =>
        new(MessageWarningCodes.ResponseFormatNotApplied,
            $"The model '{model}' does not accept the response format {format}: the request was sent without it, " +
            "so the reply is not held to that format.");

    /// <summary>
    /// 대화의 앞선 사고 블록 일부를 빼고 요청했습니다 — 모델이 그 사고를 한 뒤에 앞부분(시스템 프롬프트 · 도구 목록 · 이전 메시지)이
    /// 바뀌었거나, 다른 공급자가 만든 사고라서 받지 않습니다. 답은 정상이지만 모델은 그 추론을 다시 읽지 못합니다. 앞부분을 그대로 두면
    /// 자기 사고는 남습니다.
    /// </summary>
    /// <param name="model">요청한 모델.</param>
    public static MessageWarning ThinkingHistoryDropped(string model) =>
        new(MessageWarningCodes.ThinkingHistoryDropped,
            $"The model '{model}' does not take some earlier thinking of this conversation: the system prompt, the tools or an earlier message " +
            "changed after it was produced, or another provider produced it. The model answered without that thinking. Keep them unchanged during a conversation to keep it.");

    /// <summary>
    /// <see cref="SamplingParametersNotApplied"/> 의 조건 — 생각(추론)하는 요청은 샘플링 값을 받지 않습니다
    /// (Anthropic 의 thinking, OpenAI 의 <c>reasoning.effort</c> 가 <c>none</c> 보다 높은 요청).
    /// </summary>
    public const string WhileThinking = "while thinking is on";

    /// <summary>
    /// <see cref="SamplingParametersNotApplied"/> 의 조건 — <c>temperature</c> 와 <c>top_p</c> 중 하나만 받는 모델에 둘 다 넣어
    /// <c>top_p</c> 를 뺐습니다.
    /// </summary>
    public const string TogetherWithTemperature = "together with temperature (it takes only one of the two)";
}

/// <summary><see cref="MessageWarning.Code"/> 값.</summary>
public static class MessageWarningCodes
{
    /// <summary>요청한 사고 설정을 적용하지 못했습니다 — <see cref="MessageWarning.ThinkingNotApplied"/>.</summary>
    public const string ThinkingNotApplied = "thinking_not_applied";

    /// <summary>앞부분이 바뀌어 받지 않는 사고 블록을 빼고 보냈습니다 — <see cref="MessageWarning.ThinkingHistoryDropped"/>.</summary>
    public const string ThinkingHistoryDropped = "thinking_history_dropped";

    /// <summary>서버의 400 에 맞춰 <c>reasoning_effort</c> 모양을 바꿔 다시 보냈습니다 — <see cref="MessageWarning.ReasoningEffortAdapted"/>.</summary>
    public const string ReasoningEffortAdapted = "reasoning_effort_adapted";

    /// <summary>모델이 받지 않는 샘플링 값을 요청에 싣지 않았습니다 — <see cref="MessageWarning.SamplingParametersNotApplied"/>.</summary>
    public const string SamplingParametersNotApplied = "sampling_parameters_not_applied";

    /// <summary>모델이 받지 않는 응답 형식을 요청에 싣지 않았습니다 — <see cref="MessageWarning.ResponseFormatNotApplied"/>.</summary>
    public const string ResponseFormatNotApplied = "response_format_not_applied";
}
