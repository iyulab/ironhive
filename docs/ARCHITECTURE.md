# 아키텍처

## 개요

IronHive는 **이름 기반 레지스트리(Named Registry) + Builder 패턴**을 중심으로 설계된 모듈형 .NET 10 AI 프레임워크입니다.

```
HiveServiceBuilder
    │
    ▼
IHiveService
    ├── Models       (IModelService)
    ├── Messages     (IMessageService)
    ├── Embeddings   (IEmbeddingService)
    ├── Rerank       (IRerankService)
    ├── Images       (IImageService)
    ├── Videos       (IVideoService)
    └── Audio        (IAudioService)
```

---

## 레이어 구조

```
┌──────────────────────────────────────────────────────┐
│  Application (콘솔, ASP.NET Core, 기타)              │
├──────────────────────────────────────────────────────┤
│  IronHive.Core                                       │
│  ┌──────────────┬────────────────┬────────────────┐  │
│  │  Services    │  Agent         │  Microsoft/    │  │
│  │  - Message   │  - BasicAgent  │  Adapters      │  │
│  │  - Embedding │  - Middleware  │  (M.E.AI)      │  │
│  │  - Image     │  - Orch.       │                │  │
│  │  - Audio     │                │                │  │
│  │  - Video     │                │                │  │
│  │  - Model     │                │                │  │
│  └──────────────┴────────────────┴────────────────┘  │
│  ┌──────────────┐                                    │
│  │  Tools       │                                    │
│  │  - Function  │                                    │
│  │  - Collection│                                    │
│  └──────────────┘                                    │
├──────────────────────────────────────────────────────┤
│  IronHive.Abstractions (인터페이스 & DTO만)           │
├───────────────┬──────────────────────────────────────┤
│ Providers     │ Plugins                              │
│ - OpenAI      │ - MCP                                │
│ - Anthropic   │ - OpenAPI                            │
│ - GoogleAI    │                                      │
│ - OAI Compat  │                                      │
└───────────────┴──────────────────────────────────────┘
```

---

## 의존성 규칙

의존성은 항상 **위 → 아래** 방향입니다.

```
Application
    ↓
IronHive.Core
    ↓
IronHive.Abstractions   ← Providers, Plugins도 여기에 의존
```

- **Abstractions** — 인터페이스, DTO, enum만. 외부 패키지 의존 없음.
- **Core** — Abstractions 구현. OpenTelemetry, System.Text.Json 의존.
- **Providers** — Abstractions 참조(Core 비참조). 각 LLM SDK 의존.
- **Plugins** — Abstractions 참조(Core 비참조).

---

## 핵심 인터페이스

### AI 서비스

| 인터페이스 | 역할 |
|-----------|------|
| `IMessageGenerator` | 프로바이더 저수준 LLM 호출 (`GenerateMessageAsync`, `GenerateStreamingMessageAsync`, `CountTokensAsync`) |
| `IMessageService` | 애플리케이션 고수준 LLM 호출 (도구 실행 루프 포함) |
| `IEmbeddingGenerator` | 프로바이더 임베딩 생성 |
| `IEmbeddingService` | 애플리케이션 임베딩 서비스 |
| `IImageGenerator` | 이미지 생성/편집 |
| `IVideoGenerator` | 비디오 생성 |
| `IAudioProcessor` | TTS / STT |
| `IModelFinder` | 모델 목록 조회 |

### Agent / Orchestration

| 인터페이스/클래스 | 역할 |
|-----------------|------|
| `IAgent` | Provider + Model + Instructions + Tools를 묶는 에이전트 |
| `IAgentOrchestrator` | 멀티에이전트 실행 및 스트리밍 |
| `ICheckpointStore` | 오케스트레이션 상태 저장/재개 |
| `IContextScope` | 서브에이전트 메시지 범위 한정 |
| `IResultDistiller` | 결과 요약/압축 |
| `ITypedExecutor<TIn,TOut>` | 타입 안전 실행기 |
| `ISpeakerSelector` | GroupChat 발언자 선택 전략 |
| `ITerminationCondition` | GroupChat 종료 조건 |

### 도구

| 인터페이스 | 역할 |
|-----------|------|
| `ITool` | 도구 정의 (UniqueName, Description, Parameters, RequiresApproval) |
| `IToolCollection` | 등록된 도구 관리 및 실행 |

---

## 이름 기반 라우팅

모든 Generator는 문자열 키(이름)로 등록됩니다. 요청 시 `Provider` 필드로 어떤 구현을 사용할지 결정합니다:

```csharp
var hive = new HiveServiceBuilder()
    .AddMessageGenerator("openai", openAIGenerator)
    .AddMessageGenerator("claude", anthropicGenerator)
    .Build();

// 요청 시 이름으로 라우팅
var agent = hive.CreateAgentFrom(cfg => {
    cfg.Provider = "claude";  // AnthropicMessageGenerator 사용
    cfg.Model = "claude-sonnet-5-5";
});
```

---

## 오케스트레이션 아키텍처

```
OrchestratorBase (공통 기반)
├── ExecuteAgentAsync()          — 에이전트 실행 + OTEL 추적
├── ExecuteAgentStreamingAsync() — 스트리밍 실행
├── SaveCheckpointAsync()        — 체크포인트 저장
├── LoadCheckpointAsync()        — 체크포인트 로드
├── DeleteCheckpointAsync()      — 체크포인트 삭제 (완료 시)
├── CheckApprovalAsync()         — HITL 승인 확인
├── ExtractMessage()             — 응답에서 메시지 추출
└── AggregateTokenUsage()        — 토큰 사용량 집계
```

---

## Microsoft.Extensions.AI 호환

IronHive 구현체를 M.E.AI 생태계와 연동합니다. 브리지는 별도 패키지 `IronHive.Extensions.AI`(네임스페이스 같음)이고
`IronHive.Abstractions` + `Microsoft.Extensions.AI.Abstractions` 에만 의존한다 — provider 하나를 `IChatClient` 로만 쓰는 호스트는
`IronHive.Core` 없이 `IronHive.Providers.<X>` + `IronHive.Extensions.AI` 만 참조한다(예: `new GoogleAIMessageGenerator(config).AsChatClient("gemini-2.5-flash", "googleai")`).

```csharp
// ChatClientAdapter/EmbeddingGeneratorAdapter는 provider 하나에 바인딩된 raw
// IMessageGenerator/IEmbeddingGenerator를 받는다. HiveServiceBuilder로 등록한 provider를
// 재구성 없이 그대로 쓰려면 각 서비스의 Generators 딕셔너리에서 꺼낸다 — GetOrFirstValue는 provider를
// 지정하지 않으면 단일 등록된 provider를 자동 선택하고, 둘 이상이면 예외를 던진다.

// IronHive → M.E.AI IChatClient
var chatClient = hive.Messages.Generators.GetOrFirstValue("openai")
    .AsChatClient("gpt-4o", "openai");

// IronHive → M.E.AI IEmbeddingGenerator<string, Embedding<float>>
var embedder = hive.Embeddings.Generators.GetOrFirstValue("openai")
    .AsEmbeddingGenerator("text-embedding-3-small", "openai");

// M.E.AI AITool(예: MCP McpClientTool) → IronHive ITool — 실행까지 위임한다.
// ApprovalRequiredAIFunction 은 승인 필요로 남고, 표시가 없는 도구는 여기서 정하지 않으면 묻지 않고 실행된다.
var tool = new AIToolAdapter(mcpClientTool, requiresApproval: true);
```

`IChatClient` 브리지는 M.E.AI의 도구 결과(`FunctionResultContent`)를 구조를 유지한 채 `ToolOutput`으로 옮긴다 —
결과가 `AIContent`(또는 그 목록)이면 텍스트는 텍스트, 이미지(`DataContent` `image/*`)는 이미지 블록이 되어 이미지 도구 결과를
네이티브로 싣는 provider(Anthropic · GoogleAI)까지 그대로 닿는다. 옮길 수 없는 블록은 버리지 않고 무엇이 반환됐는지 텍스트로
알린다. 결과에 예외가 기록돼 있으면 실패(`IsSuccess=false`)로 표시해 오류 플래그를 가진 provider가 그것을 싣는다 — 모델에게 보일
문구는 invoker가 정한 `Result`이며, 오류 상세를 노출할지는 invoker 설정이 정한다. 그 밖의 값은 이전처럼 문자열 형태로 간다.
Chat Completions 계열 wire는 도구 메시지에 이미지 자리가 없어 기본은 텍스트로 평탄화된다(이미지는 자리표시 한 줄).
`OpenAICompatibleConfig`/`GpuStackConfig` 의 `CarryImageToolResultsAsUserMessage = true` 로 켜면 그 라운드의 도구 메시지들
**뒤에** user 메시지 하나가 이미지를 `image_url` part 로 싣는다(호출 id·이름으로 소개) — OpenAI 호환 서버는 tool 메시지의
이미지 part 를 거부하므로, 그런 서버 뒤의 vision 모델이 도구 이미지를 보는 유일한 길이다.

인자를 읽을 수 없는 도구 호출은 `FunctionCallContent.Exception` 을 채워 낸다 — 응답이 출력 한도에서 호출 도중에 멈췄거나(마지막 호출),
인자가 JSON 객체가 아닐 때다. `FunctionInvokingChatClient` 는 이 값을 보지 않고 도구를 실행하므로, 직접 쓰는 호스트는 `FunctionInvoker` 에서 거른다.

`ChatOptions` 의 요청 knob 은 `MessageGenerationRequest` 로 간다 — `MaxOutputTokens` → `MaxTokens`, 샘플링
파라미터, `Tools`/`ToolMode`, `Instructions` → `Instructions`(요청별 지시 — 각 provider 가 시스템 프롬프트와 도구 **뒤**에 둔다:
Anthropic 둘째 system block · Gemini 둘째 system part · OpenAI Responses 첫 input 의 developer 메시지 · Chat Completions 는
system 메시지 끝 — `InstructionsPlacement` 로 둘째 system 메시지 또는 마지막 user 메시지 앞머리. 대화 안의 System 메시지는 전부 순서대로 `System` 이 된다),
`ResponseFormat` → `OutputFormat`(스키마를 실은 JSON 은 그 스키마로, 스키마 없는 JSON 은
`OutputFormat.Json` — 스키마를 지어내지 않는다: 속성 없는 object 스키마는 Gemini·Anthropic 이 «빈 객체»로 읽어 `{}` 만 답한다, `Text` 는 null), 그리고 `Reasoning.Effort` → `ThinkingEffort`(`ExtraHigh` → `XHigh`),
`Reasoning.Output` → `ThinkingOutput`(노출만 — 추론 여부와 무관). `Effort = None` 은
«꺼 달라»로 전달되고(provider 가 모델별로 끄는 형태를 고른다 — [PROVIDERS.md](PROVIDERS.md) Google AI 절), 설정하지
않으면 null 로 남아 모델 기본값을 쓴다.

**IronHive 가 싣지 않는 knob 도 있고, 그것은 목록으로 고정돼 있다** — `ConversationId`(provider 측 대화 상태:
IronHive 는 히스토리를 직접 재생한다) · `FrequencyPenalty`/`PresencePenalty`/`Seed`(요청 계약에 없다) ·
`AllowMultipleToolCalls` · `AllowBackgroundResponses`/`ContinuationToken`(지연 응답 표면 없음) ·
`RawRepresentationFactory`/`AdditionalProperties`(정의상 번역 불가). `ChatOptions` 의 모든 knob 은 «매핑됨» 또는
«의도적 제외(사유)» 중 정확히 하나에 들어가야 하며, 그렇지 않으면 테스트가 실패한다 — 이름이 바뀐 쌍
(`Reasoning` → `ThinkingEffort`)이 조용히 누락됐던 적이 있어, 싱크 쪽이 아니라 **옵션 쪽에서 전수로** 센다.

provider 가 멀티턴 연속성을 위해 붙이는 **서명**은 두 자리로 나간다 — tool call 의 서명(Gemini 3 의 `thought_signature`)은
`FunctionCallContent.AdditionalProperties[ChatClientAdapter.SignatureKey]`(`"IronHive.Signature"`)에, thinking 블록의 서명
(Anthropic `signature`)은 M.E.AI 표준 슬롯 `TextReasoningContent.ProtectedData` 에 실린다. 도구를 부르지 않은 답의 글에 붙은 서명(Gemini)은
글 뒤의 빈 `TextReasoningContent` 에 `ProtectedData` 와 `SignatureKey` 를 함께 실어 내고, 되돌아오면 `TextMessageContent.Signature` 로 복원한다. 그 콘텐츠를 히스토리에 그대로
되돌려 보내면 `ToolMessageContent.Signature` / `ThinkingMessageContent.Signature` 로 복원된다 — 값은 불투명하며 소비자가
해석할 것이 없다. thinking 블록은 `TextReasoningContent` 로 나가며(스트리밍은 델타마다 한 조각 + 서명을 `ProtectedData` 에
실은 빈 조각), `ToChatResponse` 가 그 조각들을 한 블록으로 합친다 — `ProtectedData` 는 합쳐도 남고 블록 경계를 가른다.
`AdditionalProperties` 는 합칠 때 첫 조각 것만 남으므로 서명을 거기 두면 사라진다(0.32.0 이전 결함).
가려진 추론(Anthropic `redacted_thinking`)은 빈 텍스트 + `ProtectedData` 원문 + `AdditionalProperties[ChatClientAdapter.RedactedReasoningKey] = true`
로 나간다. Anthropic 번역은 서명 있는 블록을 모든 메시지에서 그대로 되돌려 보내고, 서명 없는 thinking 블록은 재전송하지 않는다(API 가 요청 전체를 거절하고, 블록이 없는 턴은 받는다).
`AdditionalProperties["IndexThinking.ThinkingContent"]` 는 그것을 읽는 소비자를 위해 그대로 남는다. 히스토리를 자체 형식으로
저장했다가 되살리는 소비자는 `ProtectedData` 와 위 두 `AdditionalProperties` 항목을 함께 보존해야 서명이 살아남는다.

---

## 관측성 (Observability)

오케스트레이터가 `HiveTelemetry` 로 자기 층만 냅니다 — `AddSource("IronHive")` · `AddMeter("IronHive")` 로 구독합니다:

| 나오는 것 | 언제 | 이름 · 속성 |
|---|---|---|
| span `invoke_agent {에이전트}` | 오케스트레이터가 에이전트 하나를 실행할 때 | `gen_ai.agent.name` · `gen_ai.request.model` · `gen_ai.response.*` · `gen_ai.usage.*`, 실패면 `error.type` |
| span `invoke_workflow {이름}` | `GraphOrchestrator` 실행 | `gen_ai.agent.name` · `ironhive.orchestration.*` |
| 히스토그램 `gen_ai.invoke_agent.duration`(초) | 에이전트 실행마다(스트리밍 포함) | `gen_ai.agent.name` · `gen_ai.request.model`, 실패면 `error.type` |

에이전트를 오케스트레이터 없이 직접 부르면 이 라이브러리의 span 은 없습니다. **모델 호출 · 도구 실행 · 토큰 사용량**은 Microsoft.Extensions.AI 의 층이 냅니다 —
생성기를 `ChatClientAdapter` 로 `IChatClient` 로 만들고 그 파이프라인에 `UseOpenTelemetry()` 를 답니다.

이름과 속성은 [OpenTelemetry GenAI semantic conventions](https://github.com/open-telemetry/semantic-conventions-genai)의 in-process agent 정의를 따릅니다. 그 규약은 아직 개발 단계이고 판 번호가 없어, 2026-12-23 의 main 을 기준으로 했습니다.

---

## 프로젝트 레이아웃

```
src/
├── IronHive.Abstractions/           # 인터페이스, DTO, enum
│   ├── Tools/                       # ITool, FunctionTool, FunctionToolFactory, [FunctionTool]
├── IronHive.Core/                   # 핵심 구현
│   ├── Agent/                       # BasicAgent, 미들웨어, 오케스트레이터
│   │   └── Orchestration/           # 6개 오케스트레이터 + 빌더 + 체크포인트
│   ├── Microsoft/                   # M.E.AI 어댑터
│   ├── Services/                    # 서비스 구현체
│   ├── Tools/                       # ToolCollection
│   └── Utilities/                   # HiveTelemetry 등
├── IronHive.Providers.*/            # LLM 프로바이더
│   ├── IronHive.Providers.OpenAI
│   ├── IronHive.Providers.Anthropic
│   ├── IronHive.Providers.GoogleAI  # Gemini + Vertex AI
│   └── IronHive.Providers.OpenAI.Compatible  # Ollama, GPUStack 등
└── IronHive.Plugins.*/              # 플러그인
    ├── IronHive.Plugins.MCP
    └── IronHive.Plugins.OpenAPI
```
