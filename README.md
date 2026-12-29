# IronHive

<p align="center">
  <img src="assets/ironhive.png" alt="IronHive Logo" width="200"/>
</p>

<p align="center">
  <a href="https://github.com/iyulab/ironhive/actions/workflows/ci.yml">
    <img src="https://github.com/iyulab/ironhive/actions/workflows/ci.yml/badge.svg" alt="CI">
  </a>
  <a href="https://www.nuget.org/packages/IronHive.Core">
    <img src="https://img.shields.io/nuget/v/IronHive.Core?label=NuGet" alt="NuGet">
  </a>
  <a href="https://github.com/iyulab/ironhive/blob/main/LICENSE">
    <img src="https://img.shields.io/github/license/iyulab/ironhive" alt="License">
  </a>
</p>

**IronHive**는 기업용 AI 애플리케이션을 위한 .NET 10 파이프라인 프레임워크입니다. `HiveServiceBuilder` 로 멀티 Provider LLM(OpenAI · Anthropic · Google AI · OpenAI 호환)을 등록하고, `IHiveService` 로 에이전트 · 멀티에이전트 오케스트레이션을 씁니다.

배경 해설: [여러 회사의 AI 모델을 한 방식으로 부르기](https://research.iyulab.com/technology/ironhive/) ([English](https://research.iyulab.com/en/technology/ironhive/))

## 주요 기능

- **멀티 Provider LLM** — OpenAI, Anthropic, Google AI (Gemini/Vertex AI), OpenAI Compatible (Ollama, LM Studio, GPUStack 등). `HiveServiceBuilder` 에 이름을 붙여 등록한다: `AddOpenAIProviders` · `AddAnthropicProviders` · `AddGoogleAIProviders` · `AddVertexAIProviders` · `AddOpenAICompatibleProviders` · `AddGpuStackProviders`(각 provider 패키지). 마지막 인자 `…ServiceType` 플래그(기본 `All`)로 등록할 서비스(모델 목록·메시지·임베딩·이미지·오디오 등)를 고른다. 에이전트는 `hive.CreateAgentFrom(cfg => …)` · `CreateAgentFromYaml(yaml)`([docs/AGENTS.md](docs/AGENTS.md))
- **모델 목록의 한도** — `IModelFinder.ListModelsAsync`/`FindModelAsync` 가 목록 API 가 알려 주는 컨텍스트와 최대 출력을 `LanguageModelCard.ContextWindow`·`MaxOutputTokens` 로 싣는다(Google AI `inputTokenLimit`·`outputTokenLimit`, Anthropic `max_input_tokens`·`max_tokens`, OpenAI 와이어 서버·게이트웨이의 `max_model_len`·`context_length`·`context_window`·`max_completion_tokens`·`top_provider.*` — `OpenAIModelFinder`·`OpenAICompatibleModelFinder`, 등록 시 자동). 알려 주지 않는 서버는 null. `FindModelAsync` 의 `null` 은 «그런 모델 없음» 만 뜻한다 — 거부된 키·서버 오류·닿지 않는 서버는 목록 조회와 같은 예외를 던진다. Anthropic 은 모델의 `capabilities` 도 카드에 싣는다 — `InputModalities`(`text` + 지원 보고된 `image`·`pdf`)와 `Features`(`thinking`·`effort`·`structured-output`·`citations`·`batch`·`web-search`·`code-execution`); `capabilities` 가 없는 응답이면 둘 다 null; 타입 있는 값이 필요하면 `AnthropicModelFinder.FindCapabilitiesAsync`/`ListCapabilitiesAsync` 가 thinking 타입·effort 단계를 `AnthropicModelCapabilities` 로 돌려준다(결과를 `AnthropicConfig.ModelCapabilities` 에 넘기면 내장 표에 없는 새 Claude 모델도 받는 끄기·effort 로 나간다)
- **모델이 받지 않는 샘플링 값** — 기본 샘플링으로만 도는 모델에 넣은 `Temperature` · `TopP` · `TopK` 는 호출을 400 으로 끝내지 않는다: provider 가 값을 빼고 보내고, 응답 `MessageResponse.Warnings`(스트리밍은 done 프레임, M.E.AI 는 `AdditionalProperties["IronHive.Warnings"]`)에 `sampling_parameters_not_applied`(`MessageWarningCodes.SamplingParametersNotApplied`)로 알린다. Anthropic · OpenAI · Google AI 는 모델 능력 표의 `SupportsSamplingParameters`(`AnthropicConfig.ModelCapabilities` · `OpenAIConfig.ModelCapabilities` · `GoogleAIConfig.ModelCapabilities` 로 덮어쓴다)가, OpenAI 호환은 서버의 400 이 정한다(설정 없이 협상하고 엔드포인트 · 모델별로 기억). 값을 받는 모델(예: gpt-4o)에는 그대로 실린다
- **모델이 받지 않는 추론 노력도** — OpenAI 호환 provider 는 `reasoning_effort` 값을 거절하는 400 에(받는 값을 나열하면 가장 가까운 값으로, 게이트웨이가 이름 없이 넘기면 `low` · `medium` · `high` 의 이웃으로) 옮겨 다시 보내고, 응답 `Warnings` 에 `reasoning_effort_adapted`(`MessageWarningCodes.ReasoningEffortAdapted`)로 알린다. 엔드포인트 · 모델 · 요청 값별로 기억한다
- **모델이 받지 않는 응답 형식** — OpenAI 호환 provider 는 `OutputFormat`(JSON 모드 · 스키마)을 거절하는 모델의 400(이름을 대든, 게이트웨이가 이름 없이 넘기든)에 형식을 빼고 다시 보내고, 응답 `Warnings` 에 `response_format_not_applied`(`MessageWarningCodes.ResponseFormatNotApplied`)로 알린다. 엔드포인트 · 모델 · 형식 종류별로 기억한다. 답은 형식 보장이 없으니 JSON 이 필요한 호출자는 이 경고를 확인한다
- **사용량 내역** — `MessageTokenUsage` 가 입력·출력 합계 외에 캐시 읽기(`CachedInputTokens`), 캐시 쓰기(`CacheWriteInputTokens`)와 그 TTL 별 내역(`CacheWritesByTtl` — Anthropic 5분/1시간), 추론 토큰(`ReasoningTokens`)을 공급자가 보고하는 만큼 싣는다 — 공급자마다 다르게 매기는 부분을 소비자가 다시 계산할 수 있다. M.E.AI 어댑터는 `UsageDetails.ReasoningTokenCount` 와 `AdditionalCounts[ChatClientAdapter.CacheWriteInputTokenCountKey]` 로 옮긴다
- **Anthropic 프롬프트 캐싱** — `AnthropicConfig.PromptCaching`(기본 `FiveMinutes`): 요청마다 최상위 `cache_control`(자동 캐싱)을 실어 API 가 마지막 캐시 가능 블록에 브레이크포인트를 두게 한다 — 도구 루프·다회 대화의 다음 요청이 같은 접두를 캐시 읽기 단가로 읽는다. `OneHour` 는 1시간 수명, `Off` 는 끈다. 모델 최소 길이(512~4,096 토큰)보다 짧은 프롬프트는 캐시되지 않는다
- **멀티에이전트 오케스트레이션** — `SequentialOrchestrator` · `ParallelOrchestrator` · `HubSpokeOrchestrator`(각자의 `…OrchestratorOptions` 로 생성), `HandoffOrchestratorBuilder` · `GroupChatOrchestratorBuilder` · `GraphOrchestratorBuilder`(DAG). 공통 옵션 — 타임아웃 · `StopOnAgentFailure` · 에이전트 미들웨어 · 승인 핸들러 · 컨텍스트 스코프 · 결과 distiller — 은 옵션 객체 또는 빌더의 `Set…` 으로 준다([docs/ORCHESTRATION.md](docs/ORCHESTRATION.md))
- **문서 처리는 이 패키지에 없다** — 문서 파싱은 [FileFlux](https://github.com/iyulab/FileFlux), 적재·청킹·벡터 검색 같은 RAG 파이프라인은 [FluxIndex](https://github.com/iyulab/FluxIndex)·[FluxFeed](https://github.com/iyulab/FluxFeed) 를 쓴다
- **리랭킹** — `hive.Rerank`. OpenAI Compatible · GPUStack 의 `Rerank` 서비스 타입(Cohere 형태 `/rerank`)이 등록한다
- **다중 모달리티** — 이미지 생성(`hive.Images`), 음성 TTS/STT(`hive.Audio`), 비디오 생성(`hive.Videos`). 해당 서비스를 가진 provider 를 등록하면 따라온다(OpenAI · OpenAI Compatible · GPUStack: 이미지·오디오, Google AI/Vertex AI: 이미지·비디오·오디오)
- **플러그인** — MCP: `McpClientManager.AddOrUpdate(new McpHttpClientConfig{…}` / `McpStdioClientConfig{…})` 로 서버를 붙이고 세션의 도구를 에이전트 도구에 더한다(HTTP/Stdio/OAuth). OpenAPI: `new OpenApiClientManager(tools)` 에 `await AddOrUpdateAsync(client)` 로 `OpenApiClient` 를 등록하면 스펙의 연산이 그 `IToolCollection` 에 도구로 들어간다([docs/PLUGINS.md](docs/PLUGINS.md))
- **M.E.AI 호환** — 패키지 `IronHive.Extensions.AI`(의존: Abstractions 뿐 — Core 없이 provider 를 `IChatClient` 로): `generator.AsChatClient(model, provider)` · `AsEmbeddingGenerator(model[, dimensions])`(차원을 주면 `EmbeddingGeneratorMetadata.DefaultModelDimensions` 로 알리고 벡터 크기를 검사) · `AIToolAdapter`(임의의 `AITool`을 `ITool`로 래핑·실행 — MCP `McpClientTool` 등; `ApprovalRequiredAIFunction` 표시를 지키고, 표시 없는 도구는 `requiresApproval` 인자로 정한다). 도구 인자 스트리밍(opt-in): `ChatOptions.AdditionalProperties[ChatClientAdapter.StreamToolArgumentsKey] = true` 이면 스트리밍 응답이 인자를 쓰이는 동안 `FunctionCallDeltaContent`(`CallId` · 첫 조각의 `Name` · `ArgumentsFragment`)로도 내고, 완전한 `FunctionCallContent` 가 뒤따른다(Chat Completions·Responses·Anthropic — Anthropic 은 이때 도구마다 `eager_input_streaming` 을 켜서 서버가 입력을 끝까지 모았다 보내지 않게 한다(`MessageGenerationRequest.StreamToolArguments`, 서버 검증 없음). Google 은 호출을 한 번에 보낸다). `using IronHive.Extensions.AI;`
- **에이전트 미들웨어** — `RetryMiddleware` · `TimeoutMiddleware` · `CircuitBreakerMiddleware` · `FallbackMiddleware` · `RateLimitMiddleware` · `BulkheadMiddleware` · `CachingMiddleware` · `LoggingMiddleware` · `CompositeMiddleware`. opt-in: `agent.WithMiddleware(…)`. 메시지 단위 미들웨어(예: `ToolResultBudgetMiddleware`)는 `HiveServiceBuilder.AddMessageMiddleware(…)`([docs/MIDDLEWARE.md](docs/MIDDLEWARE.md))
- **함수 도구** — `tools.AddFunctionTool<T>()`(또는 인스턴스·델리게이트 오버로드)로 .NET 메서드를 에이전트 도구(`IToolCollection`)로 등록([docs/TOOLS.md](docs/TOOLS.md))
- **텔레메트리** — 오케스트레이터가 `HiveTelemetry.SourceName`(`"IronHive"`) 이름의 `ActivitySource` · `Meter` 로 에이전트 실행의 trace·metric 을 낸다(모델 호출 · 토큰은 M.E.AI 의 `UseOpenTelemetry()`). OpenTelemetry 의 `AddSource`/`AddMeter` 로 구독하면 켜진다
- **구조화 출력** — `OutputFormat.For<T>()`/`For(schema)` 는 스키마로 구속, `OutputFormat.Json` 은 스키마 없는 JSON 모드(provider 네이티브 JSON 모드로 번역 — OpenAI `json_object`, Gemini `responseMimeType`, Anthropic 은 시스템 지시). `AgentInvokeOptions.OutputFormat` 또는 `IChatClient` 의 `ChatOptions.ResponseFormat` 으로 켠다
- **도구 결과 텍스트화** — `ToolOutput.ToText()`가 결과 블록을 문자열 하나로 평탄화(텍스트는 줄바꿈으로, 텍스트 아닌 블록은 `[image content omitted]` 또는 호출자가 준 문구) — 텍스트만 나르는 소비자·wire 용([docs/TOOLS.md](docs/TOOLS.md))
- **도구 결과 합계 예산** — `ToolResultBudgetMiddleware`가 한 호출의 도구 루프 전체에서 모델에 보내는 결과 텍스트 합계를 제한(작은 문맥 창 대응, [docs/TOOLS.md](docs/TOOLS.md))
- **공급자 고유 필드** — `MessageRequest.ExtraBody`(임베딩은 `EmbeddingRequestOptions.ExtraBody`, `EmbedBatchAsync(model, inputs, options)`) 가 요청 본문에 합쳐지고, 매핑되지 않은 응답 필드(예: llama.cpp `timings`)가 `MessageResponse.ExtraBody` 로 돌아온다(OpenAI Compatible, [docs/PROVIDERS.md](docs/PROVIDERS.md))
- **호출 단위 헤더** — `MessageGenerationRequest.Headers`(`MessageRequest.Headers` · `AgentInvokeOptions.Headers` · `ChatOptions.AdditionalProperties[ChatClientAdapter.RequestHeadersKey]`)가 그 호출에만 추가 HTTP 헤더를 싣는다 — 한 클라이언트로 여러 실행 단위를 돌리며 게이트웨이 귀속 태그·추적 id 를 호출마다 다르게 보낼 때. 네 provider 공통, config `Headers` 위에 얹히고 같은 이름이면 요청 값이 이긴다([docs/PROVIDERS.md](docs/PROVIDERS.md) «호출 단위 헤더»)
- **게이트웨이 자격증명 형태** — OpenAI 와이어(OpenAI · OpenAI Compatible · GPUStack)의 키 슬롯이 `ApiKeyPlacement`(`CredentialPlacement.Authorization("Basic")` · `.Authorization(null)` · `.InHeader("api-key")`, 기본 `Bearer`)로 키를 보낼 헤더와 scheme 을 정한다 — 키는 계속 `ApiKey`/`ApiKeyResolver` 에 있다([docs/PROVIDERS.md](docs/PROVIDERS.md))
- **토큰 로그 확률** — `MessageRequest.LogProbabilities`(상위 대안 0~20)로 출력 토큰별 로그 확률을 받는다(`MessageResponse.LogProbabilities`, 스트리밍 done 프레임에도; OpenAI Compatible · Google AI, [docs/PROVIDERS.md](docs/PROVIDERS.md))
- **도메인 예외** — 컨텍스트 윈도우 초과 시 프로바이더별 오류를 `ContextOverflowException`(`ContextWindow`·`RequestTokens` 포함)으로 정규화 — 문자열 파싱 없이 `catch`로 압축·복구 로직 작성 가능. 프로바이더 대신 자기 OpenAI SDK 클라이언트(또는 `Microsoft.Extensions.AI.OpenAI`)를 쓰는 경우 `OpenAIErrors.TryMapContextOverflow(ex)`/`TryMapRateLimit(ex)`/`TryMapBilling(ex)`(`IronHive.Providers.OpenAI`)로 같은 매핑을 받는다. 계정이 지불할 수 없는 거절(HTTP 402, OpenAI `insufficient_quota`, Anthropic `billing_error`)은 `BillingException` — 기다려도 풀리지 않으므로 `RateLimitException` 과 구분된다. OpenAI 호환 클라이언트(`IronHive.Providers.OpenAI.Compatible`)의 그 밖의 HTTP 오류는 `ProviderHttpException` — `HttpRequestException`(같은 `StatusCode`)이면서 서버가 보낸 `Retry-After`/`retry-after-ms` 를 `RetryAfter` 로 싣는다(503 + 힌트 = «기다려라», 힌트 없음 = 다른 곳으로). 이미 시작된 스트림의 실패(스트림 안의 오류 이벤트, 완료 신호 없이 끊긴 연결)는 네 프로바이더 모두 정상 완료가 아니라 예외다 — 위 타입 중 맞는 것, 나머지는 `ProviderResponseException`(`ErrorCode`, 같은 오류의 스트림 밖 HTTP 상태 `EquivalentStatusCode`)

## 왜 IronHive인가

.NET 의 에이전트 프레임워크로는 Microsoft Agent Framework 가 유력한 기본 선택지입니다. `IChatClient` 를 주는 서비스면 무엇이든, 로컬 모델까지 쓸 수 있고, 워크플로와 호스팅 통합의 폭이 넓습니다. IronHive 가 힘을 쓰는 곳은 그 아래의 **공급자 층**입니다.

- **한 꼴의 실패** — 컨텍스트 초과 · 속도 제한 · 결제 거절 · 중간에 끊긴 스트림이 공급자와 무관하게 같은 예외 타입으로 옵니다. 공급자가 요청의 일부를 받지 않아 빼거나 바꾸면 응답의 경고(`Warnings`)가 말합니다.
- **모델이 받는 요청** — 모델 세대마다 다른 추론 설정 · 도구 강제 · 샘플링 제한을 능력 표로 갖고, 같은 요청을 그 모델이 받는 모양으로 바꿉니다. 추론 블록과 서명은 다음 요청에 그대로 되돌려 보냅니다.
- **사용량의 세부** — 캐시에서 읽은 · 캐시에 쓴(보관 시간별) · 추론에 쓴 토큰을 공급자와 무관하게 같은 필드로 받습니다.
- ** 로컬 추론 루프** — [lm-supply](https://github.com/iyulab/lm-supply)로 LLM 생성·임베딩·리랭킹·OCR까지 GGUF/ONNX 백엔드로 순수 .NET에서 실행합니다. 클라우드 계정이나 네트워크 연결 없이도 에이전트 루프 전체가 동작합니다.
- **RAG 는 같은 생태계의 전용 스택으로** — 문서 처리([FileFlux](https://github.com/iyulab/FileFlux)/[WebFlux](https://github.com/iyulab/WebFlux))부터 하이브리드 검색([FluxIndex](https://github.com/iyulab/FluxIndex))까지 같은 .NET 생태계 패키지로 구성합니다.

둘은 함께 쓸 수 있습니다 — IronHive 의 생성기는 `ChatClientAdapter` 로 `IChatClient` 가 되므로 Agent Framework 의 에이전트가 그 위에서 돕니다. 호스팅 통합이나 내구성 있는 워크플로가 먼저라면 Agent Framework 를, 여러 공급자를 바꿔 가며 같은 동작을 얻는 것이 먼저라면 IronHive 를 고르십시오. 같은 응답을 먹였을 때 무엇이 다른지는 [표](docs/PROVIDERS.md#microsoft-agent-framework-와-나란히)에 있습니다.

## 설치

```bash
dotnet add package IronHive.Core
dotnet add package IronHive.Providers.OpenAI    # 또는 Anthropic, GoogleAI 등
```

## 빠른 시작

### Standalone (콘솔)

```csharp
using IronHive.Abstractions;
using IronHive.Abstractions.Agent;
using IronHive.Abstractions.Messages;
using IronHive.Core;
using IronHive.Core.Agent;
using IronHive.Providers.OpenAI;

var hive = new HiveServiceBuilder()
    .AddOpenAIProviders("openai", new OpenAIConfig { ApiKey = "your-api-key" })
    .Build();

var agent = hive.CreateAgentFrom(cfg =>
{
    cfg.Provider = "openai";
    cfg.Model = "gpt-4o-mini";
    cfg.Instructions = "당신은 친절한 도우미입니다.";
});

// 단순 텍스트 호출
var response = await agent.InvokeAsync("안녕하세요");

// per-request 옵션 (에이전트 기본값 위에 이 호출에만 overlay)
var response2 = await agent.InvokeAsync("안녕하세요", new AgentInvokeOptions
{
    ThinkingEffort = MessageThinkingEffort.High,
    ThinkingOutput = MessageThinkingOutput.Summary,  // 추론 요약을 응답에 싣기 (None 이면 숨김)
    Suggestions = new SuggestionOptions(),  // 후속 질의 제안 활성화
    MaxTokens = 2048,  // 추론과 답이 나눠 쓰는 한도 — 예산 방식 provider 는 추론 예산을 이 안에 맞춘다(ThinkingBudget.FitWithin)
});

// 스트리밍
await foreach (var chunk in agent.InvokeStreamingAsync("안녕하세요"))
{
    // chunk 처리
}
```

### ASP.NET Core DI 통합

```csharp
// Program.cs
builder.Services.AddHiveService((hiveBuilder, sp) =>
    hiveBuilder
        .AddOpenAIProviders("openai", new OpenAIConfig
        {
            ApiKey = builder.Configuration["OpenAI:ApiKey"]!
        })
        .Build());

// 서비스에서 IHiveService 주입
public class ChatService(IHiveService hive)
{
    public async Task<string> ChatAsync(string text)
    {
        var agent = hive.CreateAgentFrom(cfg =>
        {
            cfg.Provider = "openai";
            cfg.Model = "gpt-4o-mini";
        });
        var response = await agent.InvokeAsync(text);
        return response.Message?.Content
            .OfType<TextMessageContent>()
            .FirstOrDefault()?.Value ?? string.Empty;
    }
}
```

## 패키지

| 패키지 | 설명 |
|--------|------|
| `IronHive.Abstractions` | 인터페이스 및 계약 (의존: `Microsoft.Extensions.DependencyInjection.Abstractions` 뿐) |
| `IronHive.Core` | 핵심 구현 (에이전트, 오케스트레이터, 서비스) |
| `IronHive.Extensions.AI` | provider 를 Microsoft.Extensions.AI `IChatClient` / `IEmbeddingGenerator` 로 — Abstractions 만 의존(Core 불필요) |
| `IronHive.Providers.OpenAI` | OpenAI 전용 (Responses API, Embeddings, 이미지, TTS/STT) — `AddOpenAIProviders`. OpenAI 호환 서비스는 `IronHive.Providers.OpenAI.Compatible` |
| `IronHive.Providers.Anthropic` | Anthropic Claude — `AddAnthropicProviders` |
| `IronHive.Providers.GoogleAI` | Google Gemini + Vertex AI (이미지, 비디오, 오디오 포함) — `AddGoogleAIProviders` · `AddVertexAIProviders` |
| `IronHive.Providers.OpenAI.Compatible` | Ollama, LM Studio, vLLM, llama.cpp, GPUStack 등 — Chat Completions · 임베딩 · 리랭킹(`/rerank`) · 이미지 · 오디오. `AddOpenAICompatibleProviders` · `AddGpuStackProviders` |
| `IronHive.Providers.Declarations` | provider 를 데이터로 — `ProviderDeclaration`(id · 와이어 · 엔드포인트 · 키 위치 · 모델별 예외)을 `ProviderClientFactory.Create(declaration, model)` 로 `IChatClient`(또는 `CreateGenerator` 로 `IMessageGenerator`)로. 만료·갱신되는 키는 `Create(declaration, model, keySource)` — 요청마다 묻고, 값이 없으면 아무것도 보내지 않고 실패한다. "엔드포인트 추가" 화면이 있는 호스트가 어댑터 네 개 위의 switch 를 직접 갖지 않는다 |
| `IronHive.Providers.Endpoints` | `IChatClient` 를 provider 형태 HTTP 엔드포인트로 — `Declarations` 의 안쪽 짝. `app.MapOpenAIChatCompletions("/v1/chat/completions", o => o.ClientResolver = …)` 가 키 없는 페이지·OpenAI SDK 클라이언트를 호스트가 고른 모델로 응답한다(텍스트·이미지·도구·`response_format`·usage). 마운트 경로·인증·모델 선택은 호스트의 몫이고 기본으로 켜지는 것은 없다. 다른 IronHive 어셈블리를 참조하지 않는다. Chat Completions(`MapOpenAIChatCompletions`) · Responses 무상태 부분집합(`MapOpenAIResponses`) · Anthropic Messages(`MapAnthropicMessages`) · Gemini(`MapGeminiGenerateContent`), 모두 스트리밍 포함. 대화 상태(`previous_response_id` 등)는 지키지 않는다 |
| `IronHive.Plugins.MCP` | Model Context Protocol (HTTP/Stdio/OAuth) — `McpClientManager` |
| `IronHive.Plugins.OpenAPI` | OpenAPI 도구 자동 생성 — `OpenApiClientManager` |

> **출력 길이 파라미터 선택 (0.16.0~)** — OpenAI 가 `max_tokens` 를 `max_completion_tokens` 로
> 개명하면서 생태계가 갈렸다. 최신 OpenAI 모델은 구 이름을 **거부**하고, 다수의 self-hosted 서버는
> 새 이름을 **모른 채 무시**한다 — 모르는 필드는 오류가 아니라 침묵이므로, 상한이 조용히 사라지고
> 증상은 "응답이 예상보다 길다" 뿐이다. 어디서나 통하는 이름이 없어 **선택지로 제공**한다:
>
> ```csharp
> var config = new OpenAICompatibleConfig
> {
>     BaseUrl = "http://localhost:11434",
>     TokenLimitParameter = TokenLimitParameter.MaxTokens   // 구 이름만 아는 서버
> };
> ```
>
> 기본값은 `MaxCompletionTokens` — 종전 동작 그대로라 기존 설정은 영향받지 않는다. `Both` 는 둘 다
> 받아들이는 엔드포인트에서만 쓴다(구 이름을 거부하는 곳에서는 요청 전체가 실패한다).
> `MaxTokens` 를 지정하지 않으면 어느 설정에서도 두 필드 모두 전송되지 않는다.

> **`localhost` 와 연결 타임아웃 (0.41.0~)** — 각 provider 가 직접 만드는 전송은 호스트의 주소들을 경주시킨다
> (RFC 8305): `localhost` 가 `::1` 부터 풀려도 IPv4 전용 로컬 서버(llama-server · Ollama 기본값)에 곧바로 붙는다.
> 그 전에는 Windows 에서 거부된 IPv6 연결이 약 2 초 걸려 OpenAI-compatible 의 2 초 `ConnectTimeout` 이 먼저 끝났다.
> `HttpClient` 를 직접 주입하는 경우 같은 동작은 `IronHive.Abstractions.Http.ProviderConnect.CreateHandler(timeout)` 로 얻는다.
> OpenAI-compatible · GPUStack 의 기본 `ConnectTimeout` 은 0.46.1 부터 3 초다 — Windows 가 거부된 연결을 알리는 ~2 초보다 길어야 꺼진 서버가 타임아웃이 아니라 거부로 보고된다.

> **스트림 idle 타임아웃 `StreamIdleTimeout` (0.51.0~)** — 모든 provider config 에 있다. 스트리밍 응답이 이 시간보다 오래
> 침묵하면(첫 이벤트 전, 또는 이벤트 사이) `TimeoutException`(«stream idle timeout»)으로 끝난다. 전체 요청 시한과 달리
> 느린 스트림(긴 프롬프트 평가 뒤 흐르는 답변)과 죽은 스트림을 가른다 — 로컬 서버라면 첫 토큰 전 평가 시간보다 크게.
> 기본 무제한. `OpenAICompatibleConfig` · `GpuStackConfig` 는 이 버전부터 `Timeout` 도 갖는다. 같은 예산을 직접 쓰려면
> `IronHive.Abstractions.Http.ProviderStreams.WithIdleTimeout`. 상세: [docs/PROVIDERS.md](docs/PROVIDERS.md) 「스트림 idle 타임아웃」.

> **도구 이미지 운반 `CarryImageToolResultsAsUserMessage` (0.49.0~)** — Chat Completions 의 `tool` 메시지는 텍스트만
> 담고, OpenAI 호환 서버(vLLM · llama.cpp)는 그 자리의 이미지 part 를 거부한다. 기본(꺼짐)은 종전대로 이미지를 자리표시
> 한 줄로 바꾼다. 켜면 도구 메시지는 텍스트와 `[image image/png — attached in the next message]` 를 갖고, 그 라운드의 도구
> 메시지들 뒤 user 메시지 하나가 이미지를 싣는다 — 로컬 vision 모델이 MCP 도구가 그린 그림을 보는 경로다.
>
> ```csharp
> var config = new OpenAICompatibleConfig { BaseUrl = "http://127.0.0.1:8080", CarryImageToolResultsAsUserMessage = true };
> ```

> **스키마 타입 목록 펴기 `StripNullFromSchemaTypeLists` (0.85.0~)** — .NET 의 선택적 nullable 매개변수(`int? offset = null`)는
> 도구 스키마에 `"type": ["integer", "null"]` 로 나간다. 유효한 JSON Schema 지만, 타입을 이름 하나로 찾는 도구 호출 파서(일부 Python
> 서버)는 모델이 그 매개변수를 채우는 순간 `unhashable type: 'list'` 로 스트림을 끝낸다. 켜면 모든 깊이의 타입 목록에서 `"null"` 을
> 빼고(하나 남으면 그 타입으로) 보낸다 — 도구 자신의 스키마는 그대로. 기본은 꺼짐, `GpuStackConfig` 는 기본으로 켠다(끌 수 있다). 선언은
> `ServerSettings.StripNullFromSchemaTypeLists`.

> **요청별 지시 `MessageGenerationRequest.Instructions` (0.70.0~)** — `ChatOptions.Instructions`(M.E.AI)가 여기로 온다. 요청마다
> 달라질 수 있는 텍스트라 provider 는 시스템 프롬프트와 도구 정의 **뒤**에 둔다 — 지시만 바뀐 요청도 접두부 캐시가 프롬프트와
> 도구를 다시 쓴다. Chat Completions(OpenAI 호환)는 기본으로 system 메시지 끝에 붙이고(모든 chat template 이 받는다),
> sliding-window attention 모델(Gemma 3n/4 E-series)을 llama-server 로 돌리면 `--swa-full` 없이는 프롬프트 앞쪽이 바뀐 요청이 전부 다시 계산된다
> (Gemma 4 E4B 실측: 기본 `SystemAppend` 0/601 토큰 캐시, `--swa-full` 56/601, `LeadingUserTurn` 579/601) — 그런 서버에는 `LeadingUserTurn` 을 고른다.
> 도구를 system 턴 안에 그리는 template 의 서버에는 `InstructionsPlacement` 로 위치를 고른다 — `LeadingUserTurn`(0.71.0~)은 지시를
> 마지막 user 메시지 앞머리에 두어 모든 template 에서 프롬프트 · 도구 · 이전 턴까지 캐시에 남기고, `SeparateSystemMessage` 는 둘째
> system 메시지로 보낸다(Qwen 2.5/3 · Llama 3.x 는 도구 뒤에 둔다; Gemma 3 는 거부, DeepSeek-R1 distill 은 프롬프트를, gpt-oss 는 지시를 버린다).

> **SDK 재시도 횟수 `MaxRetries` (0.46.0~)** — `OpenAIConfig` · `OpenAICompatibleConfig` · `GpuStackConfig` · `AnthropicConfig`
> 가 같은 이름·의미를 갖는다: 실패한 요청(전송 실패 · 408 · 429 · 5xx)을 SDK 가 몇 번 다시 보내는가. `null` 은 SDK 기본값
> (OpenAI 계열 3회 = 최대 4 요청), `0` 은 한 번만 보낸다. 연결 확인처럼 즉답이 필요하거나 `RetryMiddleware` 로 직접 재시도하는
> 곳에서는 `0` 으로 둬야 재시도가 곱해지지 않는다.

## 문서

| 문서 | 설명 |
|------|------|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | 시스템 아키텍처 및 설계 원칙 |
| [docs/SETUP.md](docs/SETUP.md) | HiveServiceBuilder 구성 및 DI 통합 |
| [docs/AGENTS.md](docs/AGENTS.md) | 에이전트 생성 및 호출 |
| [docs/MIDDLEWARE.md](docs/MIDDLEWARE.md) | 미들웨어 시스템 (Retry, Timeout, CircuitBreaker 등) |
| [docs/ORCHESTRATION.md](docs/ORCHESTRATION.md) | 멀티에이전트 오케스트레이션 패턴 |
| [docs/TOOLS.md](docs/TOOLS.md) | FunctionTool 및 커스텀 도구 |
| [docs/PROVIDERS.md](docs/PROVIDERS.md) | AI 프로바이더 설정 |
| [docs/PLUGINS.md](docs/PLUGINS.md) | MCP / OpenAPI 플러그인 |
| [docs/SERVICES.md](docs/SERVICES.md) | IHiveService 서비스 상세 |

## Skills (AI 코딩 에이전트용)

AI 코딩 에이전트(GitHub Copilot, Claude Code, Cursor 등)에서 IronHive Skills를 사용하려면:

```bash
npx skills add iyulab/ironhive
```

설치 후 에이전트가 IronHive API 패턴, 오케스트레이션, 툴 사용법을 자동으로 인식합니다.

## 요구 사항

- .NET 10.0+

## 라이선스

MIT — [LICENSE](./LICENSE) 참조.
