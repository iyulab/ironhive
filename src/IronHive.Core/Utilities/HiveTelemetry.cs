using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace IronHive.Core.Utilities;

/// <summary>
/// 오케스트레이션과 그 안의 에이전트 실행을 OpenTelemetry 로 냅니다. 이름과 속성은 GenAI semantic conventions(개발 단계 —
/// 판 번호가 없어 2026-12-23 의 main 을 따랐습니다)의 in-process <c>invoke_agent</c> span · 지표를 씁니다.
/// </summary>
/// <remarks>
/// 모델 호출과 도구 실행의 span · 토큰 지표는 내지 않습니다. 그것은 Microsoft.Extensions.AI 의 <c>UseOpenTelemetry()</c> ·
/// <c>UseFunctionInvocation()</c> 이 <c>IChatClient</c> 위에서 냅니다.
/// </remarks>
public static class HiveTelemetry
{
    /// <summary>
    /// 계측 소스 이름
    /// </summary>
    public const string SourceName = "IronHive";

    /// <summary>
    /// 버전
    /// </summary>
    public const string Version = "1.0.0";

    /// <summary>
    /// 추적을 위한 ActivitySource
    /// </summary>
    public static readonly ActivitySource ActivitySource = new(SourceName, Version);

    /// <summary>
    /// 메트릭을 위한 Meter
    /// </summary>
    public static readonly Meter Meter = new(SourceName, Version);

    // GenAI Semantic Convention 속성 이름
    public static class Attributes
    {
        // 요청 속성
        public const string GenAiRequestModel = "gen_ai.request.model";

        // 응답 속성
        public const string GenAiResponseModel = "gen_ai.response.model";
        public const string GenAiResponseId = "gen_ai.response.id";
        public const string GenAiResponseFinishReasons = "gen_ai.response.finish_reasons";

        // 토큰 사용량
        public const string GenAiUsageInputTokens = "gen_ai.usage.input_tokens";
        public const string GenAiUsageOutputTokens = "gen_ai.usage.output_tokens";

        // 작업 유형
        public const string GenAiOperationName = "gen_ai.operation.name";

        // Agent 속성
        public const string GenAiAgentName = "gen_ai.agent.name";
        public const string GenAiAgentDescription = "gen_ai.agent.description";

        // Orchestration 속성
        public const string OrchestrationName = "ironhive.orchestration.name";
        public const string OrchestrationId = "ironhive.orchestration.id";
        public const string OrchestrationPattern = "ironhive.orchestration.pattern";

        // 오류 속성
        /// <summary>The failure's class - the exception's full type name (<c>error.type</c>, OpenTelemetry general conventions).</summary>
        public const string ErrorType = "error.type";
    }

    // 작업 이름 상수
    public static class Operations
    {
        public const string AgentInvoke = "invoke_agent";
        /// <summary>An orchestration run (several agents as one workflow); its pattern and steps are the <c>ironhive.orchestration.*</c> attributes.</summary>
        public const string InvokeWorkflow = "invoke_workflow";
    }

    // 메트릭 정의
    private static readonly Histogram<double> _agentDuration = Meter.CreateHistogram(
        "gen_ai.invoke_agent.duration",
        "s",
        "The end-to-end duration of a single in-process agent invocation",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries =
                [0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1800, 3600, 7200, 21600, 43200, 86400],
        });

    /// <summary>
    /// 에이전트 실행 하나의 시간을 <c>gen_ai.invoke_agent.duration</c> 에 기록합니다. 횟수는 이 히스토그램의 count 이고, 실패는
    /// <c>error.type</c> 이 있는 기록입니다.
    /// </summary>
    /// <param name="agentName">에이전트 이름.</param>
    /// <param name="model">에이전트가 요청한 모델.</param>
    /// <param name="duration">실행 시간.</param>
    /// <param name="errorType">실패의 종류(예외 형식 이름, 시간 초과는 <see cref="TimeoutErrorType"/>). 성공이면 null.</param>
    public static void RecordAgentDuration(string agentName, string? model, TimeSpan duration, string? errorType = null)
    {
        var tags = new TagList
        {
            { Attributes.GenAiOperationName, Operations.AgentInvoke },
            { Attributes.GenAiAgentName, agentName },
        };
        if (!string.IsNullOrEmpty(model))
            tags.Add(Attributes.GenAiRequestModel, model);
        if (errorType is not null)
            tags.Add(Attributes.ErrorType, errorType);

        _agentDuration.Record(duration.TotalSeconds, tags);
    }

    /// <summary>에이전트가 시간 안에 끝나지 않은 실행의 <c>error.type</c>.</summary>
    public const string TimeoutErrorType = "timeout";

    /// <summary>
    /// Agent 호출을 위한 Activity를 시작합니다.
    /// </summary>
    public static Activity? StartAgentActivity(string agentName, string? description = null, string? model = null)
    {
        var activity = ActivitySource.StartActivity(
            $"{Operations.AgentInvoke} {agentName}",
            ActivityKind.Internal);

        if (activity != null)
        {
            activity.SetTag(Attributes.GenAiOperationName, Operations.AgentInvoke);
            activity.SetTag(Attributes.GenAiAgentName, agentName);
            if (description != null)
                activity.SetTag(Attributes.GenAiAgentDescription, description);
            if (!string.IsNullOrEmpty(model))
                activity.SetTag(Attributes.GenAiRequestModel, model);
        }

        return activity;
    }

    /// <summary>
    /// 오케스트레이션을 위한 Activity를 시작합니다.
    /// </summary>
    public static Activity? StartOrchestrationActivity(string name, string pattern, string? orchestrationId = null)
    {
        var activity = ActivitySource.StartActivity(
            $"{Operations.InvokeWorkflow} {name}",
            ActivityKind.Internal);

        if (activity != null)
        {
            activity.SetTag(Attributes.GenAiOperationName, Operations.InvokeWorkflow);
            activity.SetTag(Attributes.GenAiAgentName, name);
            activity.SetTag(Attributes.OrchestrationName, name);
            activity.SetTag(Attributes.OrchestrationPattern, pattern);
            if (orchestrationId != null)
                activity.SetTag(Attributes.OrchestrationId, orchestrationId);
        }

        return activity;
    }

    /// <summary>
    /// 응답 정보로 Activity를 업데이트합니다.
    /// </summary>
    public static void SetResponseInfo(
        this Activity? activity,
        string? responseId,
        string? model,
        string? finishReason,
        int? inputTokens,
        int? outputTokens)
    {
        if (activity == null) return;

        if (responseId != null)
            activity.SetTag(Attributes.GenAiResponseId, responseId);
        if (model != null)
            activity.SetTag(Attributes.GenAiResponseModel, model);
        if (finishReason != null)
            activity.SetTag(Attributes.GenAiResponseFinishReasons, new[] { finishReason });
        if (inputTokens.HasValue)
            activity.SetTag(Attributes.GenAiUsageInputTokens, inputTokens.Value);
        if (outputTokens.HasValue)
            activity.SetTag(Attributes.GenAiUsageOutputTokens, outputTokens.Value);
    }

    /// <summary>
    /// 에러 정보로 Activity를 업데이트합니다 — <c>error.type</c>(예외 형식 이름)과 Error 상태.
    /// </summary>
    /// <remarks>
    /// Microsoft.Extensions.AI 의 GenAI span 과 같은 형태다(<c>error.type</c> + 상태 설명 = 예외 메시지). 예외 메시지·스택
    /// 트레이스를 span 속성으로 따로 싣지 않는다 — 스택 트레이스는 span 마다 수 KB 를 더하고, 메시지는 상태 설명에
    /// 이미 있다. 상태 설명까지 빼야 하는 호스트는 span 처리기 한 곳에서 모든 계층(이 span 과 M.E.AI span)을 함께 거른다.
    /// </remarks>
    public static void SetError(this Activity? activity, Exception exception)
    {
        if (activity == null) return;

        activity.SetTag(Attributes.ErrorType, exception.GetType().FullName);
        activity.SetStatus(ActivityStatusCode.Error, exception.Message);
    }
}
