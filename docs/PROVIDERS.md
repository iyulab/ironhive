# AI 프로바이더

IronHive에서 지원하는 AI 프로바이더별 구현과 설정 방법입니다.

## 개요

각 프로바이더는 `IMessageGenerator`, `IEmbeddingGenerator`, `IImageGenerator` 등 동일 인터페이스를 구현하여 코드 변경 없이 교체 가능합니다. 등록 시 부여한 이름(string key)으로 라우팅됩니다.

---

## OpenAI

**패키지**: `IronHive.Providers.OpenAI`

### 구성 요소

| 클래스 | 설명 |
|--------|------|
| `OpenAIMessageGenerator` | Responses API(`/v1/responses`) 구현. reasoning summary/encrypted content 지원 |
| `OpenAIEmbeddingGenerator` | 텍스트 임베딩 |
| `OpenAIImageGenerator` | 이미지 생성/편집 |
| `OpenAIAudioProcessor` | 음성 합성(TTS) + 음성 인식(STT) |
| `OpenAIModelFinder` | 사용 가능한 모델 목록 조회 |

`IronHive.Providers.OpenAI`는 **Responses API**(`POST /v1/responses`)만 사용한다. Chat Completions(`POST /v1/chat/completions`) — 아래 `IronHive.Providers.OpenAI.Compatible` 패키지를 사용한다.

요청은 **무상태**다 — 매 요청 `store: false` 를 보내 OpenAI 가 응답을 저장하지 않는다(Responses API 기본값은 저장). 대화는 호출자가 보내는 `Messages` 로 이어지고, 추론 모델의 추론은 응답이 준 `reasoning.encrypted_content`(`ThinkingMessageContent.Signature`)를 다음 요청에 되돌려 보내 잇는다.

`StopSequences` 는 **클라이언트에서 지킨다**(0.45.0+) — Responses API 에는 `stop` 파라미터가 없다. 출력은 첫 stop 시퀀스 앞에서 끝나고(시퀀스 자신과 그 뒤의 텍스트·도구 호출은 반환되지 않는다) `DoneReason` 은 `StopSequence` 다. 스트림은 일치 여부가 정해질 때까지 텍스트 끝의 (가장 긴 stop 길이 − 1)자를 붙잡아 두므로 첫 델타가 그만큼 늦게 나온다. 서버는 stop 지점 뒤도 생성하므로 `TokenUsage` 는 반환된 텍스트보다 많은 출력 토큰을 셀 수 있다.

### 등록

```csharp
// 모든 서비스 한 번에 등록
builder.AddOpenAIProviders("openai", new OpenAIConfig
{
    ApiKey = "sk-..."
});

// 일부만 등록
builder.AddOpenAIProviders("openai", new OpenAIConfig { ApiKey = "..." },
    OpenAIServiceType.Messages | OpenAIServiceType.Embeddings);

// 개별 등록
builder.AddMessageGenerator("openai", new OpenAIMessageGenerator(config));
builder.AddEmbeddingGenerator("openai", new OpenAIEmbeddingGenerator(config));
```

### OpenAIConfig

```csharp
public class OpenAIConfig
{
    public string ApiKey { get; set; }          // 필수는 아니다 — 아래 참조
    public string BaseUrl { get; set; }         // 커스텀 엔드포인트·게이트웨이용. 버전 세그먼트 포함
    public string Organization { get; set; }    // 조직 ID (옵션)
    public string Project { get; set; }         // 프로젝트 ID (옵션)
    public TimeSpan Timeout { get; set; }        // 요청 타임아웃. 기본 Timeout.InfiniteTimeSpan(무제한) — 스트림은 응답 시작까지
    public TimeSpan StreamIdleTimeout { get; set; } // 스트림 침묵 허용 시간. 기본 무제한 — 「스트림 idle 타임아웃」 절
    public TimeSpan ConnectTimeout { get; set; } // TCP 연결 타임아웃. 기본 5초
    public HttpClient? HttpClient { get; set; }
    public IDictionary<string, string>? Headers { get; set; }   // 게이트웨이 헤더 — 「추가 요청 헤더」 절
    public CredentialPlacement ApiKeyPlacement { get; set; }    // 키를 어디에·어떻게 — 「키를 보내는 형태」 절. 기본 Authorization: Bearer
}
```

`HttpClient`를 직접 주입하지 않으면 어댑터가 `ConnectTimeout`을 적용하고
`HttpClient.Timeout`을 무제한으로 설정한 기본 클라이언트를 만든다 — 응답이 느린 요청은 `Timeout`을
명시적으로 설정하지 않는 한 무한정 기다리고, 대신 연결 자체가 안 되는 호스트는 `ConnectTimeout` 안에
빠르게 실패한다.

#### 스트림 idle 타임아웃 (`StreamIdleTimeout`)

`StreamIdleTimeout`은 스트리밍 응답이 **침묵할 수 있는 최대 시간**이다 — 요청 후 첫 이벤트까지, 그리고 이벤트
사이. 넘기면 스트림이 `TimeoutException`으로 끝나고 메시지가 «stream idle timeout»을 말한다(요청 타임아웃과
구별된다). 다섯 config 모두에 있다: `OpenAIConfig` · `OpenAICompatibleConfig` · `GpuStackConfig` · `AnthropicConfig` ·
`GoogleAIConfig`/`VertexAIConfig`. 기본은 무제한이고 버퍼링(비스트리밍) 요청에는 적용되지 않는다.

전체 요청 시한(`Timeout`)으로는 **느린 스트림과 죽은 스트림을 가를 수 없다** — 느린 하드웨어에서 몇 분의 프롬프트
평가를 견딜 만큼 길게 잡으면 흘러나오는 긴 답변도 그만큼만 허용하고, 멈춘 스트림은 시한 끝에서야 드러난다. 그
둘을 가르는 것은 읽기 사이 간격이다. 로컬·LAN 서버(llama-server, Ollama, vLLM)라면 첫 토큰 전 프롬프트 평가
시간보다 크게 잡는다.

```csharp
var localConfig = new OpenAICompatibleConfig
{
    BaseUrl = "http://127.0.0.1:8080/v1",
    StreamIdleTimeout = TimeSpan.FromMinutes(3),   // 이 시간 동안 한 줄도 오지 않으면 죽은 스트림
};
```

- 소비자가 이벤트를 처리하는 시간은 세지 않는다 — 다음 이벤트를 기다리는 동안에만 시간이 흐른다.
- Chat Completions 경로(`OpenAICompatible`·GPUStack·`ChatCompletionMessageGenerator`)는 SSE 주석·keep-alive 줄도
  «살아 있음»으로 센다. SDK 기반 경로(Responses · Anthropic · Gemini)는 SDK가 넘기는 이벤트 사이를 잰다.
- **`Timeout`의 스트림 의미**: Chat Completions 경로에서는 응답이 시작될 때까지(응답 헤더)만 제한한다 — 흐르는
  답변을 자르지 않는다. Responses 경로에서는 SDK `NetworkTimeout`으로 전달되어 네트워크 작업 하나(스트림이면 읽기
  한 번)마다 적용된다. 0.51.0부터 `Timeout`을 비워 두면 Responses·Anthropic SDK의 숨은 기본값(각각 100초 · 10분)을
  물려받지 않는다 — 문서화된 기본값(무제한) 그대로다.

#### `BaseUrl`은 버전 세그먼트를 포함한 완전한 엔드포인트다

이 값은 벤더 SDK 엔드포인트로 그대로 전달되고 **어댑터는 `/v1`을 붙이지 않는다.**
`https://gateway.example.com`을 넣으면 요청이 `/responses`·`/models`로 나가 404가 된다 —
올바른 값은 `https://gateway.example.com/v1`이다.

⚠️ 아래 `OpenAICompatibleConfig.BaseUrl`은 **같은 이름에 반대 계약**이다: 그쪽은 «API 경로 없는 서버
주소»이고 `Path`(기본 `/v1`)를 어댑터가 덧붙인다. 두 설정 사이에서 같은 값을 그대로 옮기면 한쪽이
404가 된다. 경로를 자동으로 붙이지 않는 이유는 규칙이 호환 서비스마다 다르기 때문이다
(GPUStack 0.x 서버는 `/v1-openai`). 이 계약은 `BaseUrlPathContractTests`가 와이어 레벨로 고정한다.

#### `ApiKey`가 없어도 등록·요청이 가능하다

자격증명을 요구하지 않는 엔드포인트(호환 로컬 서버, 또는 상류에서 자격증명을 주입하는 게이트웨이)를
위해 키가 비면 placeholder 자격증명이 쓰인다. 실제 OpenAI를 상대로 키를 빠뜨리면 요청 시점에 인증
오류로 드러난다. `OpenAIConfig.Validate()`는 «키가 있는가»에만 답하며 등록 게이트가 아니다.

### 모델 세대별 능력 정책

`reasoning.effort` 가 받는 값은 모델마다 다르고 범위 밖 값은 400(«Unsupported value») 이다.
`OpenAIModelCapabilities.ReasoningEfforts` 가 모델(가장 긴 접두 일치)별 허용 값을 갖고, `OpenAIConfig.ModelCapabilities` 로
덮어쓴다. 요청의 노력도는 받는 값이면 그대로, 아니면 가장 가까운 값(`none` 제외, 동률이면 높은 쪽)으로 간다.
`MessageThinkingEffort.None` 은 «꺼 달라» — `none`, 없으면 그 모델의 최저 값.

| 모델 | `ReasoningEfforts` | 예 |
|---|---|---|
| gpt-4o · gpt-4.1 | `null` — `reasoning` 을 보내지 않음 | 어떤 노력도든 미전송 |
| gpt-5 · -mini · -nano | minimal · low · medium · high | None → `minimal` · XHigh → `high` |
| gpt-5.1 | none · low · medium · high | Minimal → `low` · XHigh → `high` |
| gpt-5.x (기본 · 모르는 모델) | none · low · medium · high · xhigh | Minimal → `low` |
| gpt-5.6 | none · … · xhigh · max | |
| gpt-6-astra · gpt-6.1-sol · gpt-6.2-sol · gpt-6.2-astra | low · medium · high · xhigh · max | None → `low` (the 6.2 models reject `none`) |
| gpt-6-sol · gpt-6-luna · gpt-6.1-terra | 기본 행(none 있음) | None → `none` |
| o1 · o3 · o4 | low · medium · high | None → `low` · XHigh → `high` |

gpt-5 이하 행은 2026-09-17, gpt-6 행은 2026-11-19 `POST /v1/responses` 값 검증 오류 원문으로 실측했다(`none` 은 gpt-6-astra · gpt-6.1-sol · gpt-6.2-* 에서 400 «Supported values are: low … max», gpt-6-sol · luna · 6.1-terra 에서 200).

**샘플링 값(`temperature` · `top_p`)은 받는 모델에만 싣는다** — `OpenAIModelCapabilities.SupportsSamplingParameters`. 추론 세대 모델은 기본 샘플링으로만 돌고 다른 값은 400 이다(«Unsupported value: 'temperature' does not support 0 with this model. Only the default (1) is supported.» · «Unsupported parameter: 'top_p' is not supported with this model.»). 내장 표는 `/v1/responses` 실측(`temperature` 0 · `top_p` 0.9 각각)으로 적었다: `gpt-4` 계열(`gpt-4.1` · `gpt-4o` 와 `-mini`)과 `gpt-5.1` · `gpt-5.2` · `gpt-5.4`(`-mini` · `-nano`)가 `true`, gpt-5 · `-pro` 모델 · gpt-5.5 · gpt-5.6 · gpt-6 · `o3` 와 표에 없는 모델(기본값 — `gpt-3.5` 포함)은 `false` 다(`o1` · `o4` 는 실측하지 못해 같은 세대의 답을 따른다). `true` 인 모델도 **추론하지 않는 요청**에만 값을 받는다 — gpt-5.1 / 5.2 / 5.4 는 `reasoning.effort` 가 `none` 이거나 `reasoning` 이 없을 때 200, low 이상이면 400 이라, 생성기는 wire 에 실제로 나가는 노력도가 `none` 이거나 없을 때만 싣는다(`gpt-4` 계열은 추론을 보내지 않으므로 항상). 값을 싣지 않고, 호출자가 값을 넣었으면 응답에 경고 `sampling_parameters_not_applied` 가 실린다(아래 «공급자가 한 일을 응답이 알린다»). `OpenAIConfig.ModelCapabilities` 로 덮어쓸 수 있다 — 소비자 항목이 이 값을 적지 않으면 `false` 다. `TopK` 는 Responses API 에 없어 이전처럼 싣지 않는다(경고 대상이 아니다). 파인튜닝 id(`ft:<base>:<org>:<suffix>:<id>`)는 기반 모델의 행을 따른다(노력도 · 샘플링 모두) — 그 id 자체에 맞는 소비자 항목이 있으면 그것이 먼저다.

### 지원 기능

- Responses API
- Function Calling (도구 호출)
- 스트리밍
- 추론 노력도 (`ThinkingEffort`) 설정
- 임베딩
- 이미지: 생성 + 편집
- 오디오: 음성 합성(TTS) + 음성 인식(STT)

### ServiceType Flags

```csharp
[Flags]
public enum OpenAIServiceType
{
    Models = 1,
    Messages = 2,
    Embeddings = 4,
    Images = 8,
    Audio = 16,
    All = Models | Messages | Embeddings | Images | Audio
}
```

---

## Anthropic

**패키지**: `IronHive.Providers.Anthropic`

### 구성 요소

| 클래스 | 설명 |
|--------|------|
| `AnthropicMessageGenerator` | Claude 모델 메시지 생성 |
| `AnthropicModelFinder` | Claude 모델 목록 |

### 등록

```csharp
builder.AddAnthropicProviders("anthropic", new AnthropicConfig
{
    ApiKey = "sk-ant-..."
});
```

### AnthropicConfig

```csharp
public class AnthropicConfig
{
    public string? ApiKey { get; set; }          // API 키 또는 AuthToken 중 하나 — 둘 다 비우면 자격 없이 보낸다(환경 변수에서 찾지 않는다)
    public string? AuthToken { get; set; }
    public string? BaseUrl { get; set; }         // 완전한 엔드포인트 (벤더 기본값: https://api.anthropic.com)
    public IDictionary<string, string>? ExtraHeaders { get; set; }
    public int? MaxRetries { get; set; }
    public TimeSpan Timeout { get; set; }        // 요청 타임아웃. 기본 Timeout.InfiniteTimeSpan(무제한)
    public TimeSpan StreamIdleTimeout { get; set; } // 스트림 침묵 허용 시간. 기본 무제한 — 「스트림 idle 타임아웃」 절
    public TimeSpan ConnectTimeout { get; set; } // TCP 연결 타임아웃. 기본 5초
    public HttpClient? HttpClient { get; set; }
    public IDictionary<string, string>? Headers { get; set; }   // ExtraHeaders와 같은 슬롯(합집합) — 「추가 요청 헤더」 절
    public IDictionary<string, AnthropicModelCapabilities>? ModelCapabilities { get; set; } // 모델 세대별 능력 정책 덮어쓰기
}
```

### 모델 세대별 능력 정책

생성기는 「요청된 의도」를 「대상 모델이 받는 wire」로 번역한다. 무엇을 받는지는 세대마다 다르고 그 규칙은
vendor 지식이라 provider 안의 `AnthropicModelCapabilities`가 갖는다 — 내장 표는 모델 id 의 정확 일치 →
가장 긴 접두 일치로 찾고, 없는 모델은 최신 세대와 같다고 본다.

| 세대 | `ThinkingStyle` | `SupportsForcedToolChoice` | 번역 |
|---|---|---|---|
| Claude 4.x (`claude-sonnet-4-5` 등) | `Budget` — `thinking: {type: enabled, budget_tokens}` | `true` | `RequiredToolChoice` → `tool_choice: any` |
| Claude 5.1 / 5.2 (`claude-fable-5-1`, `claude-fable-5-2`, `claude-mythos-5-1`, `claude-mythos-5-2`) · Opus 5.5 · 5.6 (`claude-opus-5-5`, `claude-opus-5-6`) · Sonnet 5.5 · 5.6 (`claude-sonnet-5-5`, `claude-sonnet-5-6`) | `Adaptive` | **`false`** — `any`/`tool`은 400 | `tool_choice: auto` + 시스템 프롬프트 끝에 도구 호출 지시(vendor 마이그레이션 가이드의 처방) |

`Adaptive` 세대는 요청의 노력도를 `output_config.effort` 로 싣는다(Minimal·Low → `low` · Medium → `medium` · High →
`high` · XHigh → `xhigh`, `SupportsXHighEffort=false`(4.6 세대)는 `high`). `MessageThinkingEffort.None` 은 «꺼 달라»다 —
Claude Sonnet 5 · Opus 5 · Fable 은 `thinking` 을 생략해도 생각한다. 어떻게 끄는지는 모델이 받는 것이 달라
`ThinkingOffStyle` 이 정한다: `Disabled`(Sonnet 5 · Opus 4.6~4.8)는 `thinking: {type: "disabled"}`, `BetweenTools`(Sonnet 5.5 —
disabled 는 400)는 `thinking: {type: "between_tools"}` + `output_config.effort: low`(`between_tools` 는 high 이하 effort 만 받고 xhigh/max 는 400, display · budget 과는 함께 갈 수 없다 — 2026-11-19 실측; 도구 호출 사이의 생각은 남는다),
`LowEffort`(기본: Fable · Opus 5.5 · 5.6 · Sonnet 5.6: disabled 는 400(5.6 은 `between_tools` 도 — 2026-12-22 실측) · Opus 5: vendor 가 끄기 대신 낮은 effort 를 권함 · 모르는 모델)는
`output_config.effort: low` 를 보낸다. `AnthropicConfig.ModelCapabilities` 로 모델별로 덮어쓸 수 있다(덮어쓰기도 가장 긴 접두로 찾으므로 `claude-sonnet-5` 로 건 항목은 `claude-sonnet-5-5` 도 덮는다 — 5.5 는 자기 id 로 따로 건다). `Budget` 세대는 생략이 곧 off 이고 `effort` 를 받지 않는다(Haiku 4.5 는
400) — 아무것도 보내지 않는다. 2026-09-17 실키 실측(sonnet-5 · opus-5 · haiku-4-5, None/Low/XHigh 전부 400 없음).
2026-09-24 실키 실측(opus-5-5): `tool_choice: any` 400 · `thinking: disabled` 400 · `effort: low` 정상.

**사고 블록은 전부 되돌려 보낸다** — 서명이 있는 `thinking` · `redacted_thinking` 블록은 모든 어시스턴트 메시지에서 있던 자리 그대로 싣는다. 대화가 덧붙기만 하므로 프롬프트 캐시가 이어지고
모델이 자기 추론을 계속 읽는다. 어느 턴의 사고를 쓸지는 모델마다 다르고 API 가 스스로 뺀다(Haiku 4.5 는 진행 중인 턴만).

**사고 블록은 앞부분에 묶여 있다** — Claude 5.1 이후 모델은 사고 블록의 서명에 그 앞의 내용(시스템 프롬프트 · 도구 목록 · 이전 메시지)을 기록하고, 그것이 바뀐 뒤 블록이 다시 오면
400(«The block is bound to a different conversation»)으로 거절한다(Fable 5.2 · Opus 5.6 · Sonnet 5.6 은 항상, Fable 5.1 · Opus 5.5 · Sonnet 5.5 · Haiku 5.5 는 경우에 따라). 도구 루프에서는 첫 라운드에만
도구 호출을 강제하거나 라운드 사이에 도구 목록을 바꾸는 것으로도 생긴다. provider 는 거절된 요청을 `thinking.block_binding.prefix_mismatch_behavior: "drop_block"`(베타 헤더 포함)으로 한 번 다시 보내
앞부분이 바뀐 블록만 API 가 빼게 하고(스트리밍 · 토큰 세기도 같다), 그 대화의 이후 요청은 처음부터 그렇게 보낸다. 이 설정을 받지 않는 엔드포인트와 생각을 끈 요청에는 사고 블록을 모두 뺀다. 그런 호출의 응답에는 경고 `thinking_history_dropped` 가 실린다.
다른 공급자가 서명한 사고(대화 도중 공급자를 바꾼 경우)는 어떤 설정으로도 400 이라, 거절된 블록을 빼고 다시 보낸 뒤 기억해 둔다(경고는 그때 한 번). 모델은 그 추론을 다시 읽지 못하므로, 루프 동안 시스템 프롬프트와 도구 목록을 그대로 두는 것이 가장 좋다.

**샘플링 값(`temperature` · `top_p` · `top_k`)은 싣지 않고, 뺐다고 알린다** — `SupportsSamplingParameters`(기본값 · 내장 표 전체가 `false`). 이 provider 가 말하는 API 버전(`anthropic-version: 2026-10-21`)에는 이 필드가 없어, 값을 실은 요청은 어느 모델이든 400(«temperature: Extra inputs are not permitted»)이다(`claude-sonnet-4-6` · `claude-haiku-4-5` 실측). 그래서 값을 싣지 않고, 호출자가 값을 넣었으면 응답에 경고 `sampling_parameters_not_applied` 가 실린다(아래 «공급자가 한 일을 응답이 알린다»). 값을 아직 받는 엔드포인트(`BaseUrl` 뒤의 게이트웨이 등)를 쓰면 `ModelCapabilities` 의 소비자 항목으로 `true` 를 준다 — 그때 생성기는 요청의 값을 싣되 두 규칙을 지킨다(옛 버전 `2023-06-01` 에서 Claude 4.x 로 실측): **생각하는 요청**(`ThinkingEffort` 가 `None` 보다 높고 thinking 이 실제로 실린 요청)에는 싣지 않고(`temperature` 0 · `top_p` 0.9 · `top_k` 모두 400 — 경고 «while thinking is on»), `temperature` 와 `top_p` 가 함께 오면 `temperature` 만 싣는다(400 «`temperature` and `top_p` cannot both be specified for this model. Please use only one.» — 경고가 `top_p` 를 «together with temperature» 로 알린다).

노력도를 지정하지 않으면(`ThinkingEffort = null`) `output_config.effort` 를 보내지 않으므로 vendor 기본값이 적용된다 —
Opus 5.5 · 5.6 과 Sonnet 5.6 의 기본값은 `medium` 으로 Opus 5(`high`)보다 한 단계 낮다. 모델 id 만 바꿔 옮기는 호출자는 생각 깊이가 조용히
줄어드니, 이전과 같은 깊이가 필요하면 `ThinkingEffort` 를 명시한다.

`Budget` 세대의 예산(Minimal 1,024 · Low 4,000 · Medium 10,000 · High 20,000 · XHigh 32,000)은 `max_tokens` 보다
작아야 한다(아니면 400 «`max_tokens` must be greater than `thinking.budget_tokens`»). 호출자가 `MaxTokens` 를 주면
모든 provider 와 같은 규칙(`ThinkingBudget.FitWithin` — 한도의 4분의 1, 최소 256 토큰을 답의 자리로 남긴 나머지와 예산 중
작은 쪽)으로 예산을 맞추고, 그것이 vendor 최소 예산 1,024 에 못 미치면 thinking 을 켜지 않는다. `MaxTokens` 를 주지
않으면 `max_tokens` 는 64,000 이라 조정되지 않는다.

내장 표에 없는 새 모델은 `ModelCapabilities`로 코드 수정 없이 선언한다. 소비자 항목이 내장 표보다 우선한다.

```csharp
var capabilities = new AnthropicConfig
{
    ApiKey = "sk-ant-...",
    ModelCapabilities = new Dictionary<string, AnthropicModelCapabilities>
    {
        ["claude-fable-5-2"] = new() { SupportsForcedToolChoice = false },   // 접두 일치 — 날짜 접미사 포함
    }
};
```

행을 손으로 베끼는 대신 모델 목록 API 가 모델마다 알려 주는 것(`capabilities.thinking.types` · `capabilities.effort`)으로 정책을 얻을 수 있다 — `AnthropicModelFinder` 의 `FindCapabilitiesAsync(modelId)` / `ListCapabilitiesAsync()` 가 `AnthropicModelCapabilities` 를 돌려준다. `adaptive` 를 받으면 `Adaptive`(`enabled` 만 받으면 `Budget`), 끄기는 `between_tools` → `disabled` → 낮은 effort 순으로 받는 쪽, `xhigh` 는 effort 의 `xhigh` 플래그다. API 가 말하지 않는 값(강제 `tool_choice`)과 `capabilities` 가 없는 답(게이트웨이)은 내장 표(또는 소비자 항목)의 값 그대로다. 결과는 자동으로 적용되지 않는다 — 한 번 불러 `ModelCapabilities` 에 넘긴다(생성기는 API 를 부르지 않는다):

```csharp
var discovered = new AnthropicConfig { ApiKey = "sk-ant-..." };
using var capabilityFinder = new AnthropicModelFinder(discovered);
discovered.ModelCapabilities = await capabilityFinder.ListCapabilitiesAsync();   // 새 Claude 모델도 코드 수정 없이 받는 끄기·effort 로 나간다
```

벤더가 `disabled` 를 받는다고 답해도 낮은 effort 를 권하는 모델(Claude Opus 5)은 내장 표가 권고를 따르고, `FindCapabilitiesAsync` 는 답을 따른다. `FindCapabilitiesAsync` · `FindModelAsync` 의 `null` 은 API 가 그 모델을 모른다는 뜻뿐이다 — 거부된 키나 서버 오류는 목록 조회와 같은 예외가 된다.

`HttpClient`를 직접 설정하지 않으면 어댑터가 `ConnectTimeout`을 적용하고 `HttpClient.Timeout`을
무제한으로 설정한 기본 클라이언트를 만든다 — 연결 자체가 안 되는 호스트만 `ConnectTimeout` 안에
빠르게 실패하고, 응답이 느린 요청은 `Timeout`을 명시적으로 설정하지 않는 한 무한정 기다린다.

### 지원 기능

- Messages API
- Function Calling
- 스트리밍
- Extended Thinking (`ThinkingContent`) — Claude 3.7+
- 멀티모달 입력 (이미지)
- 시스템 프롬프트

### ServiceType Flags

```csharp
[Flags]
public enum AnthropicServiceType
{
    Models = 1,
    Messages = 2,
    All = Models | Messages
}
```

---

## Google AI (Gemini)

**패키지**: `IronHive.Providers.GoogleAI`

### 구성 요소

| 클래스 | 설명 |
|--------|------|
| `GoogleAIMessageGenerator` | Gemini 메시지 생성 |
| `GoogleAIEmbeddingGenerator` | Gemini 임베딩 |
| `GoogleAIImageGenerator` | Imagen 이미지 생성 |
| `GoogleAIVideoGenerator` | Veo 비디오 생성 |
| `GoogleAIAudioProcessor` | TTS/STT (GenerateContent 기반) |
| `GoogleAIModelFinder` | Gemini 모델 목록 |

### 등록

```csharp
// Google AI Studio
builder.AddGoogleAIProviders("google", new GoogleAIConfig
{
    ApiKey = "AQ....",   // AI Studio auth key (서비스 계정 바인딩) — 2026-09부터 표준 키(AIza…)는 거부된다
    Timeout = TimeSpan.FromMinutes(10)   // 생략 시 무제한 (ConnectTimeout만 적용)
});

// Vertex AI
builder.AddVertexAIProviders("vertex", new VertexAIConfig
{
    Project = "my-project",
    Location = "us-central1"
    // 자격증명은 Application Default Credentials 사용
});
```

> **키 형식**: Gemini API는 2026-09부터 «표준» API 키(`AIza…`)를 전부 거부하고, Google Cloud 서비스 계정에
> 바인딩된 **auth key**(`AQ.` 접두 — AI Studio에서 새로 발급하면 기본값)만 받는다. 2026년 중반 이전에 만든 키가
> `401`/`403`을 내면 AI Studio API Keys 페이지에서 «Standard»인지 확인하고 재발급한다. 라이브러리는 키 형식을
> 검사하지 않는다 — 값을 그대로 전달한다.

### 타임아웃

`GoogleAIConfig.Timeout` / `VertexAIConfig.Timeout`이 요청 타임아웃을 정한다. **생략하면 요청
타임아웃을 두지 않는다** — 대신 `ConnectTimeout`(기본 5초)이 TCP 연결 수립을 제한하므로, 응답이
없는 호스트에서 무한정 멈추지는 않는다. 어댑터는 `HttpClientFactory`를 지정하지 않으면 항상 자체
`HttpClient`를 공급해 `Timeout`을 무제한으로 두므로, 벤더 SDK가 만드는 바닐라 `HttpClient`의 100초
기본값을 조용히 물려받는 일이 없다.

`HttpOptions`로도 같은 값을 지정할 수 있으나(밀리초 단위) **둘을 동시에 설정하면
`InvalidOperationException`을 던진다.** 어느 쪽이 이겼는지 알 수 없는 상태를 만들지 않기 위한 것이며,
`HttpOptions`는 `BaseUrl` 등 나머지 설정에 계속 쓸 수 있다. 시작된 스트림의 멈춤은 `StreamIdleTimeout`이
잡는다(「스트림 idle 타임아웃」 절).

`GoogleAIConfig.Headers` / `VertexAIConfig.Headers`는 벤더 `HttpOptions.Headers`에 병합된다(둘 다 설정 가능, 같은 이름은 값이 같아야 한다) — 「추가 요청 헤더」 절.

### 모델 세대별 능력 정책

Anthropic 과 같은 형태로 `GoogleAIModelCapabilities`가 세대별 wire 규칙을 갖는다(정확 일치 → 가장 긴 접두
일치, 없는 모델은 최신 세대). `GoogleAIConfig.ModelCapabilities` / `VertexAIConfig.ModelCapabilities`로
덮어쓴다.

| 세대 | `ThinkingControl` | `SupportsMinimalThinking` | `SupportsZeroThinkingBudget` | `SupportsSamplingParameters` | `SupportsMultimodalFunctionResponse` |
|---|---|---|---|---|---|
| Gemini 1.5 / 2.0 | `None` — thinking 파라미터 없음 | — | — | `true` | **`false`** — 이미지/오디오 도구 결과는 텍스트 자리표시자로 |
| Gemini 2.5 | `Budget` — `thinkingBudget`(Minimal 1,024 · Low 4,000 · Medium 10,000 · High 20,000 · XHigh 24,576) | — | `true` | `true` | **`false`** — `inlineData` 는 `400 Multimodal function responses are not supported` |
| Gemini 2.5 Pro | `Budget` | — | **`false`** — 끌 수 없음 → 최소 예산 128 | `true` | **`false`** |
| Gemini 3 (기본) | `Level` — `thinkingLevel` | `true` | `false` | `true` | `true` — `functionResponse.parts[].inlineData` |
| Gemini 3 Pro · 3.1 Pro | `Level` | **`false`** — `low`/`high` 만 | `false` — thinking 모드에서만 동작 | `true` | `true` |
| Gemini 3.6 Flash | `Level` | `true` | **`true`** | `true` | `true` |
| Gemini 3.7 Flash | `Level` | **`false`** | **`true`** | `true` | `true` |
| Gemini 3.8 Flash | `Level` | **`false`** — `minimal`은 오류 → `low`로 강등 | **`true`** | **`false`** — `temperature`/`topP`/`topK`를 보내지 않음 | `true` |
| Gemini 4 (Argon · Carbon) | `Level` — low · medium · high | **`false`** — «Not supported on Gemini 4 models» → `low` | `false` | `true` | `true` |
| Gemini 4 Hydrogen | `Level` — low · … · **xhigh**(`XHigh` 요청이 `xhigh` 로 나간다 — 2026-11-20 실측, Google.GenAI 2.2.0) | **`false`** | `false` | **`false`** — vendor: `temperature`/`top_p`/`top_k` 를 빼라 | `true` |
| Gemini 4 Neon | `Level` — low · … · **xhigh**(Hydrogen 처럼 받는다 — 실측) | **`false`**(Gemini 4 행 그대로) | `false` | `true`(Gemini 4 행 그대로) | `true` |
| Gemini Helium (`gemini-helium` · `gemini-4-helium`) | `Level` — **minimal** · low · … · **xhigh**(2026-12-22 실측) | `true` — Gemini 4 중 유일 | `false` — `None` 은 `minimal` 로(어려운 질문에는 조금 생각한다) | `true` | `true`(Gemini 4 행 그대로) |

`xhigh` 는 모델별로 갈린다 — 2026-11-20 실키 실측: Hydrogen · Neon 은 200, Argon · Carbon · 3.7 Flash 는 400 «Thinking level XHIGH is not supported for this model». 그래서 `GoogleAIModelCapabilities.SupportsXHighThinking`(기본 `false`)이 정하고, 받지 않는 모델의 `XHigh` 요청은 그 모델의 최고 단계 `high` 로 간다. Neon 행은 `xhigh` 만 프로브했고 나머지 칸은 Gemini 4 행을 따른다.

Gemini 4 행은 2026-11-19 vendor 가이드와 `generateContent` 실측으로 적었다(`thinkingLevel: minimal` 은 세 모델 모두 400, `low` 는 200; Hydrogen 의 `temperature` 는 범위 안이면 받아서 무시하고 범위 밖이면 400).

**`MessageThinkingEffort.None`(= `ChatOptions.Reasoning.Effort = None`)은 «보내지 않음»이 아니라 «꺼 달라»다.**
Gemini 2.5·3 계열 대부분은 기본으로 생각하고 thinking 토큰이 `maxOutputTokens` 에 포함되므로, 끄지 않으면 짧은
응답이 빈 문자열(`finishReason: MAX_TOKENS`)로 돌아온다. `SupportsZeroThinkingBudget` 이 `true` 인 모델에는
`thinkingBudget: 0` 을, 아닌 모델에는 받는 가장 낮은 단계(`minimal`, 안 받으면 `low` · Budget 모델은 128)를
보낸다 — 끌 수 없는 모델(Pro)은 여전히 생각하므로 출력 예산을 넉넉히 준다. 모르는 모델의 기본값이 `false` 인 것은
예산 0 을 거부하는 모델(3.1 Pro · 3.5 Flash-Lite)에서 호출 자체가 400 이 되기 때문이다. 표의 끄기·`minimal` 행은
2026-09-17 실키 실측.

Budget 모델(Gemini 2.5)의 예산(Minimal 1,024 · Low 4,000 · Medium 10,000 · High 20,000 · XHigh 24,576)도 생각이
`maxOutputTokens` 에 포함되므로 `MaxTokens` 안에 맞춘다(`ThinkingBudget.FitWithin`, 0.57.0). 맞춘 예산이 2.5 모델 모두가
받는 최소값 512(Flash-Lite) 아래면 `None` 과 같이 처리한다 — 끌 수 있으면 `thinkingBudget: 0`, Pro 는 128.

### 지원 기능

- Generate Content API
- Function Calling
- 스트리밍
- 멀티모달: 텍스트, 이미지, 비디오, 오디오, 문서
- 임베딩
- 이미지 생성: Imagen 과 Gemini 이미지 모델
- 비디오 생성: Veo (비동기 폴링 방식)

### ServiceType Flags

```csharp
[Flags]
public enum GoogleAIServiceType
{
    Models = 1,
    Messages = 2,
    Embeddings = 4,
    Images = 8,
    Videos = 16,
    Audio = 32,
    All = Models | Messages | Embeddings | Images | Videos | Audio
}
```

---

## 공급자별 동작 표

공급자를 바꿀 때 무엇이 같고 무엇이 다른지입니다. 손으로 적은 표가 아니라, 공급자 형식의 응답을 네 generator 에 (한 번에 · 스트림으로) 먹여 나온 결과이고 `ProviderBehaviourTableTests` 가 표와 코드가 같은지 확인합니다. 살아 있는 모델의 품질이 아니라 IronHive 가 응답을 옮기는 방식만 말합니다.

<!-- behaviour-table:begin -->
| 동작 | OpenAI (Responses) | Anthropic | Google AI | OpenAI Compatible (Chat Completions) |
|---|---|---|---|---|
| 스트림 = 한 번에 받은 답 (텍스트 · 종료 사유 · 사용량) | 예 | 예 | 예 | 예 |
| 스트림의 도구 인자 | 조각으로 | 조각으로 | 한 번에 | 조각으로 |
| `OutputFormat` 스키마를 싣는 자리 | `json_schema` | `output_config` | `responseJsonSchema` | `response_format` |
| `OutputFormat.Json` 을 싣는 자리 | `json_object` | 시스템 지시문 | `responseMimeType` | `response_format` |
| `StopSequences` 를 싣는 자리 | 보내지 않음 — 클라이언트가 자른다 | `stop_sequences` | `stopSequences` | `stop` |
| 모델의 거절 | `ContentFilter` + 거절 문구 | `ContentFilter` + 거절 문구 | `ContentFilter` | `ContentFilter` + 거절 문구 |
| 사용량 세부 | 캐시 읽기 · 캐시 쓰기 · 추론 | 캐시 읽기 · 캐시 쓰기 · 쓰기의 TTL · 추론 | 캐시 읽기 · 추론 | 캐시 읽기 · 캐시 쓰기 · 추론 |
| 추론을 `ThinkingMessageContent` 로 | 글 + 서명 | 글 + 서명 | 글 | 글 |
| 추론을 다음 요청에 되돌려 보냄 | 서명과 함께 | 서명과 함께 | 글만 | 아니오 |
| 도구 호출에 붙은 추론 서명 | 붙이지 않음 | 붙이지 않음 | 보관하고 되돌려 보냄 | 붙이지 않음 |
| 답의 글에 붙은 추론 서명 | 붙이지 않음 | 붙이지 않음 | 보관하고 되돌려 보냄 | 붙이지 않음 |
| 끝나지 않고 닫힌 스트림 | `ProviderResponseException` | `ProviderResponseException` | `ProviderResponseException` | `ProviderResponseException` |
<!-- behaviour-table:end -->

- **모델의 거절**은 어느 공급자에서나 `ContentFilter` 로 끝난다. 거절 문구를 준 공급자에서는 그 글이 답의 텍스트로 온다. Google AI 는 문구 없이 막는다(막힌 프롬프트).
- **추론을 되돌려 보내는 것**은 이어지는 요청에서 모델이 앞의 추론을 쓰게 하는 일이다. Google AI 는 추론 자체가 아니라 도구 호출에, 도구를 부르지 않은 답이면 글에 서명을 붙인다. 그 서명을 `ToolMessageContent.Signature` · `TextMessageContent.Signature` 로 보관했다가 되돌려 보낸다(스트림에서는 글 뒤의 `SignatureUpdatedContent`).
- **OpenAI Compatible** 열은 서버가 그 필드를 보낼 때의 동작이다. 추론 글 · 캐시 토큰 · 거절 필드를 보내지 않는 서버도 있다.

---

## Microsoft Agent Framework 와 나란히

같은 응답을 양쪽에 먹였을 때 각자를 쓰는 앱이 무엇을 받는지입니다. **2026-12-29 에 잰 결과이고 아래 판의 것입니다.**

- **Agent Framework 쪽**: `Microsoft.Agents.AI` 1.29.0 · `Microsoft.Extensions.AI` 11.1.0 · `OpenAI` 2.15.0 · `Anthropic` 13.25.0 · `Google.GenAI` 2.7.0. 공급자마다 그 SDK 의 `IChatClient` 위에 에이전트를 만들었습니다.
- **IronHive 쪽**: IronHive 0.90.0, 같은 판의 공급자 SDK.
- **공급자의 응답은 우리가 공급자의 형식에 맞춰 적은 것입니다.** 실제 서버의 기록이 아닙니다.
- 이 비교는 IronHive 를 만드는 쪽이 했고, Microsoft 와 제휴하거나 인증받은 것이 아닙니다. 코드는 [comparisons/agent-framework](../comparisons/agent-framework/README.md) 에 있어 그대로 다시 돌릴 수 있습니다.

**둘은 양자택일이 아닙니다.** 표의 차이는 모두 에이전트 아래의 공급자 층에서 납니다. Agent Framework 의 에이전트는 받은 것을 그대로 건네고, 그 층을 `Microsoft.Extensions.AI` 와 공급자 SDK 에 맡깁니다. 에이전트를 IronHive 의 `IChatClient` 위에 올리면 다섯째 열이 됩니다. 마지막 열은 다른 칸의 Agent Framework 쪽 값을 만든 패키지입니다(재서 적었습니다).

| 동작 | 공급자 | Agent Framework | IronHive | IronHive 위의 Agent Framework | 다른 칸을 만든 패키지 |
|---|---|---|---|---|---|
| 스트림 = 한 번에 받은 답 (텍스트 · 종료 사유 · 사용량) | 넷 모두 | 예 | 예 | 예 | — |
| 도구 인자 | OpenAI · Anthropic · OpenAI Compatible | 온전함 · 스트림은 한 번에 | 온전함 · 스트림은 조각으로 | 온전함 · 스트림은 한 번에 | `Microsoft.Extensions.AI.OpenAI` · `Anthropic` |
| 도구 인자 | Google AI | 온전함 · 스트림은 한 번에 | 온전함 · 스트림은 한 번에 | 온전함 · 스트림은 한 번에 | — |
| 출력 스키마를 싣는 자리 | OpenAI | `json_schema` | `json_schema` | `json_schema` | — |
| 출력 스키마를 싣는 자리 | Anthropic | `output_config` | `output_config` | `output_config` | — |
| 출력 스키마를 싣는 자리 | Google AI | `responseJsonSchema` | `responseJsonSchema` | `responseJsonSchema` | — |
| 출력 스키마를 싣는 자리 | OpenAI Compatible | `response_format` | `response_format` | `response_format` | — |
| JSON 모드를 싣는 자리 | OpenAI | `json_object` | `json_object` | `json_object` | — |
| JSON 모드를 싣는 자리 | Anthropic | 보내지 않음 · 응답에 알림 없음 | 시스템 지시문 | 시스템 지시문 | `Anthropic` |
| JSON 모드를 싣는 자리 | Google AI | `responseMimeType` | `responseMimeType` | `responseMimeType` | — |
| JSON 모드를 싣는 자리 | OpenAI Compatible | `response_format` | `response_format` | `response_format` | — |
| 중지 문자열 | OpenAI | 보내지 않음 · 응답에 알림 없음 | 보내지 않음 — 클라이언트가 자른다 | 보내지 않음 — 클라이언트가 자른다 | `Microsoft.Extensions.AI.OpenAI` |
| 중지 문자열 | Anthropic | `stop_sequences` | `stop_sequences` | `stop_sequences` | — |
| 중지 문자열 | Google AI | `stopSequences` | `stopSequences` | `stopSequences` | — |
| 중지 문자열 | OpenAI Compatible | `stop` | `stop` | `stop` | — |
| 모델의 거절 | OpenAI | `stop` · 문구는 `ErrorContent`(Refusal)로 | `ContentFilter` · 문구는 답의 글로 | `content_filter` · 문구는 답의 글로 | `Microsoft.Extensions.AI.OpenAI` |
| 모델의 거절 | Anthropic | `content_filter` · 문구는 답의 글로 | `ContentFilter` · 문구는 답의 글로 | `content_filter` · 문구는 답의 글로 | — |
| 모델의 거절 | Google AI | `종료 사유 없음` · 문구는 `ErrorContent`(코드 없음)로 | `ContentFilter` · 문구 없음(공급자가 안 줌) | `content_filter` · 문구 없음(공급자가 안 줌) | `Google.GenAI` |
| 모델의 거절 | OpenAI Compatible | 한 번에: `stop` · 문구는 `ErrorContent`(Refusal)로 / 스트림: `stop` · 문구 없음 | `ContentFilter` · 문구는 답의 글로 | `content_filter` · 문구는 답의 글로 | `Microsoft.Extensions.AI.OpenAI` |
| 사용량 세부 | OpenAI · OpenAI Compatible | 캐시 읽기 · 추론 | 캐시 읽기 · 캐시 쓰기 · 추론 | 캐시 읽기 · 추론 · `IronHive.CacheWriteInputTokenCount` | `Microsoft.Extensions.AI.OpenAI` |
| 사용량 세부 | Anthropic | 캐시 읽기 · 추론 · `CacheCreationInputTokens` | 캐시 읽기 · 캐시 쓰기 · 쓰기의 TTL · 추론 | 캐시 읽기 · 추론 · `IronHive.CacheWriteInputTokenCount` | `Anthropic` |
| 사용량 세부 | Google AI | 캐시 읽기 · 추론 | 캐시 읽기 · 추론 | 캐시 읽기 · 추론 | — |
| 추론을 받는 꼴 | OpenAI · Anthropic | 글 + 서명 | 글 + 서명 | 글 + 서명 | — |
| 추론을 받는 꼴 | Google AI | 글 + 서명 | 글 | 글 | `Google.GenAI` |
| 추론을 받는 꼴 | OpenAI Compatible | 글 | 글 | 글 | — |
| 추론을 다음 요청에 되돌려 보냄 | OpenAI · Anthropic | 서명과 함께 | 서명과 함께 | 서명과 함께 | — |
| 추론을 다음 요청에 되돌려 보냄 | Google AI | 서명과 함께 | 글만 | 글만 | `Google.GenAI` |
| 추론을 다음 요청에 되돌려 보냄 | OpenAI Compatible | 아니오 | 아니오 | 아니오 | — |
| 도구 호출에 붙은 추론 서명 | OpenAI · Anthropic · OpenAI Compatible | 공급자가 붙이지 않음 | 공급자가 붙이지 않음 | 공급자가 붙이지 않음 | — |
| 도구 호출에 붙은 추론 서명 | Google AI | 되돌려 보냄 | 되돌려 보냄 | 되돌려 보냄 | — |
| 답의 글에 붙은 추론 서명 | OpenAI · Anthropic · OpenAI Compatible | 공급자가 붙이지 않음 | 공급자가 붙이지 않음 | 공급자가 붙이지 않음 | — |
| 답의 글에 붙은 추론 서명 | Google AI | 되돌려 보냄 | 되돌려 보냄 | 되돌려 보냄 | — |
| 끝나지 않고 닫힌 스트림 | 넷 모두 | 예외 없이 끝남 (`FinishReason` 없음) | `ProviderResponseException` | `ProviderResponseException` | `Microsoft.Extensions.AI.OpenAI` · `Anthropic` · `Google.GenAI` |

**IronHive 의 공급자 층이 더 해 주는 것**
- 끝나지 않고 닫힌 스트림을 넷 모두에서 예외로 알립니다. 다른 쪽에서는 비어 있는 `FinishReason` 으로 구분합니다.
- 거절을 넷 모두 `ContentFilter` 로 맞춥니다. 다른 쪽에서는 공급자마다 꼴이 다르므로 `ErrorContent` 와 종료 사유를 함께 봅니다.
- Anthropic 의 JSON 모드를 지시문으로, OpenAI Responses 의 중지 문자열을 클라이언트에서 자르는 것으로 대신합니다.
- 캐시에 쓴 토큰을 공급자와 무관하게 같은 필드로 줍니다. `IChatClient` 로 건널 때는 그 자리가 없어 `IronHive.CacheWriteInputTokenCount` 키로 갑니다.
- 도구 인자를 쓰이는 동안 조각으로 줍니다. `IChatClient` 위에서는 한 번에 옵니다.

**Agent Framework 쪽이 더 하는 것**
- Gemini 의 추론 조각에 서명이 붙어 오면 보관해 되돌려 보냅니다. IronHive 는 글만 보냅니다. 도구 호출과 답의 글에 붙은 서명은 양쪽 모두 되돌려 보냅니다.
- 세션 · 워크플로 · 호스팅 통합은 재지 않았습니다. 그쪽의 폭이 넓습니다.

**읽을 때 알아 둘 것**
- 공급자를 바꿀 때 고치는 줄은 양쪽이 같습니다: 패키지 참조, `using`, 만드는 식, 모델 이름([Wiring.cs](../comparisons/agent-framework/Wiring.cs)).
- `Microsoft.Agents.AI.Anthropic` 1.29.0 은 Anthropic SDK 12 로 지어져 있어, 13 을 쓰는 이 표에서는 SDK 자신의 `AsIChatClient` 를 썼습니다. 그 패키지가 요구하는 판(`Microsoft.Extensions.AI` 11.0.1 · Anthropic 12.53.0)으로 돌리면 세 칸이 달라집니다: OpenAI 의 한 번에 받은 답과 그 거절에 종료 사유가 없고, Anthropic 의 추론 토큰이 없습니다.
- Google 의 거절 칸에서 `ErrorContent` 의 문구는 비어 있습니다. 막힌 까닭은 원시 응답에만 있고, IronHive 도 까닭을 주지 않습니다.
- 끊김은 연결이 조용히 닫힌 경우입니다. TCP 오류로 끊긴 경우는 재지 않았습니다.

---

## 공급자가 한 일을 응답이 알린다 — 종료 사유 · 경고 · 병렬 호출 제어

- **종료 사유는 호출자가 다르게 대응하는 경우를 서로 구분한다.** Anthropic `pause_turn` 은 `Paused`(턴이 끝나지 않았다 — 응답을 그대로 다시 보내야 이어진다. 메시지 루프는 이어 가지 않고 이 사유로 턴을 끝낸다), `refusal` 은 `ContentFilter`(OpenAI · OpenAI 호환의 `refusal` 필드도 같고, 거절 문구는 답의 텍스트로 온다), `model_context_window_exceeded` 는 `ContextExceeded`(출력 한도를 올려서는 풀리지 않고 컨텍스트를 줄여야 한다). 알 수 없는 값은 `null` 이며 위 어느 것도 아니다. M.E.AI 어댑터에서 `ContextExceeded` 는 `ChatFinishReason.Length`, `Paused` 는 `new ChatFinishReason("pause_turn")` 이다.
- **적용하지 못한 사고(thinking)는 응답에 실린다.** 사고 예산은 `MaxTokens` 안에서 답의 자리를 먼저 남기고 정해지는데(`ThinkingBudget.FitWithin`), 남는 예산이 공급자의 최소(Anthropic 1,024 · Gemini 2.5 512, OpenAI 호환은 1)에도 못 미치면 사고를 켜지 않는다. 이때 `MessageResponse.Warnings`(스트리밍은 마지막 `StreamingMessageDoneResponse.Warnings`)에 코드 `thinking_not_applied` 항목이 실린다. M.E.AI 에서는 `ChatResponse.AdditionalProperties[ChatClientAdapter.WarningsKey]`(`"IronHive.Warnings"`). `MaxTokens` 를 자동으로 올리지 않는다(비용이 달라진다) — 사고가 필요하면 호출자가 올린다.
- **모델이 받지 않는 샘플링 값은 빼고, 뺐다고 알린다.** 기본 샘플링으로만 도는 모델(Claude · OpenAI 추론 세대 · Gemini 3.8 Flash / 4 Hydrogen)은 `temperature` · `top_p` · `top_k` 를 400 으로 거절하거나 무시한다. 호출자가 넣은 값이 그 모델에서 호출 전체를 실패시키지 않도록 provider 가 값을 싣지 않고, 뺀 호출의 응답 `Warnings`(스트리밍은 마지막 `StreamingMessageDoneResponse.Warnings`, M.E.AI 는 `AdditionalProperties["IronHive.Warnings"]`)에 코드 `sampling_parameters_not_applied`(`MessageWarningCodes.SamplingParametersNotApplied`) 한 항목이 빠진 이름과 함께 실린다. 값을 넣지 않은 호출에는 없다. 받는지 여부는 Anthropic · OpenAI · Google AI 에서는 모델 능력 표의 `SupportsSamplingParameters`(`ModelCapabilities` 로 덮어쓴다 — Anthropic · OpenAI 는 기본 `false`, Google AI 는 기본 `true`)가, OpenAI 호환에서는 서버의 400 이 정한다(표 없이 협상하고 엔드포인트 · 모델별로 기억 — «OpenAI Compatible» 절). 결정적 출력(`Temperature = 0`)이 필요한 호출은 이 경고를 읽어 지켜졌는지 확인한다.
- **`AllowParallelToolCalls = false` 는 지키거나 거절한다.** Anthropic 은 `disable_parallel_tool_use`, OpenAI · OpenAI 호환은 `parallel_tool_calls` 로 보낸다. Google AI 에는 이를 막는 제어가 없어서 도구를 보내면서 `false` 를 주면 `NotSupportedException` 을 던진다(안전을 위한 제어를 조용히 무시하지 않는다). `null`·`true` 와 도구 없는 요청은 그대로다.

---

## 요청마다 해석되는 키 (`ApiKeyResolver`) — OpenAI · Anthropic · Google AI · OpenAI Compatible · GPUStack

키를 OS 자격증명 저장소 같은 곳에 두고 거기서 교체·회수한다면, 키 값을 config 에 복사해 넣는 대신
「어디서 가져오는지」를 넘긴다. 리졸버는 **요청마다** 호출되고, 그 값이 provider 의 자격증명 헤더
(`Authorization: Bearer …` — OpenAI 계열과 Anthropic · `x-goog-api-key` — Google)로 나간다 — 교체한 키가 provider 를 다시 만들지 않아도 다음
호출부터 쓰인다. null/빈 값이면 `ApiKey` 로 돌아간다.

```csharp
builder.AddOpenAIProviders("openai", new OpenAIConfig
{
    ApiKeyResolver = () => secretStore.Read("openai"),   // 매 요청
});
```

- 소비자가 준 `HttpClient`(Google 은 `HttpClientFactory`)와 함께 쓸 수 없다 — 키는 IronHive 가 만드는 HTTP 클라이언트의
  핸들러(`IronHive.Abstractions.Http.ResolvedCredentialHandler`)가 쓰므로, 그 조합은 생성 시 `InvalidOperationException`
  이다(조용히 정적 키를 영원히 보내는 대신). 자체 `HttpClient` 가 필요하면 그 핸들러를 거기에 직접 넣는다.
- `Validate()` 는 리졸버를 자격증명으로 센다.
- `OpenAICompatibleConfig` · `GpuStackConfig` 의 변환(`ToOpenAI` — 모델 목록 · 임베딩 · rerank · 이미지 · 오디오 클라이언트가 이것으로 만들어진다)은 리졸버를 함께 넘긴다.
  리졸버가 빈 값을 줄 때의 대체는 설정한 `ApiKey` 다(리졸버가 전에 준 값이 아니다 — 회수한 키는 다시 나가지 않는다). `BaseUrlResolver` 도 설정했으면
  **변환 결과의 모든 클라이언트가 요청마다 주소와 키를 한 쌍으로 읽는다**: 설정이 다른 서버를 답하면 다음 요청부터 그 서버로, 그 서버의 키로 간다
  (채팅과 같다 — 새 서버의 키가 옛 주소로, 옛 키가 새 서버로 가지 않는다). 이미 보낸 요청은 보낸 서버와 키를 그대로 쓴다.

## 키를 보내는 형태 (`ApiKeyPlacement`) — OpenAI · OpenAI Compatible · GPUStack

OpenAI 와이어의 키 슬롯은 기본으로 `Authorization: Bearer <key>` 를 보낸다. 앞단 게이트웨이가 다른 형태를 요구하면
키를 `Headers` 로 옮기지 않고 키 슬롯의 **형태**를 바꾼다(`IronHive.Abstractions.Http.CredentialPlacement`):

```csharp
var gatewayConfig = new OpenAICompatibleConfig
{
    BaseUrl = "https://gateway.example.com",
    ApiKey = "…",
    ApiKeyPlacement = CredentialPlacement.InHeader("api-key"),     // api-key: <key>
    // CredentialPlacement.Authorization("Basic")                  // Authorization: Basic <key> — 키는 인코딩된 user:password
    // CredentialPlacement.Authorization(null)                     // Authorization: <key> (scheme 없음)
};
```

- 두 요청 경로(벤더 SDK — 모델 목록·Responses, 이 패키지의 HTTP 클라이언트 — Chat Completions·임베딩·rerank)가 같은
  형태로 보낸다. 다른 헤더에 실을 때 SDK 의 `Authorization: Bearer` 는 지워진다 — 키가 두 번 나가지 않는다.
- `ApiKeyResolver` 도 같은 형태로 나가고(요청마다), 주입한 `HttpClient` 와도 함께 쓸 수 있다.
- 키는 준 그대로 보낸다. 키가 없으면 자격증명 헤더 자체를 보내지 않는다.
- `Headers` 는 `Authorization` 과 이 placement 의 헤더 이름을 거부한다(아래 절의 규칙 그대로 — 자격증명은 헤더가 아니다).
- `GpuStackConfig`·`OpenAICompatibleConfig` 의 값은 변환되는 모든 config(`ToOpenAI` · `ToOpenAICompatible` · rerank)로 넘어간다.
- Anthropic · Google 와이어는 대상이 아니다 — 벤더 SDK 의 헤더(Anthropic `Authorization: Bearer` · Google `x-goog-api-key`)를 그대로 쓴다. Anthropic 은 SDK 13 부터 `x-api-key` 대신 Bearer 로 보낸다 — `x-api-key` 만 읽는 게이트웨이는 Bearer 를 받아야 한다.

## 추가 요청 헤더 (`Headers`) — 네 provider 공통

게이트웨이 뒤의 엔드포인트(API 관리 계층·사내 프록시·테넌트 라우팅)는 자기 헤더를 요구한다 — 구독 키, 테넌트
id, 추적 헤더. 네 provider config(`OpenAIConfig`·`OpenAICompatibleConfig`·`AnthropicConfig`·`GoogleAIConfig`/
`VertexAIConfig`)가 같은 이름·같은 타입의 `Headers`(`IDictionary<string, string>?`)를 갖고, 그 provider가 보내는
**모든 요청**에 실린다. 소비자는 어느 벤더 SDK가 뒤에 있는지 보지 않고 설정한다. 기본값은 빈 딕셔너리(이름은 대소문자 무시)라
설정 콜백에서 `config.Headers["User-Agent"] = "…"` 처럼 바로 넣을 수 있고, 비어 있으면 아무것도 보내지 않는다.

```csharp
var anthropicConfig = new AnthropicConfig
{
    ApiKey = "sk-ant-...",
    Headers = new Dictionary<string, string> { ["Ocp-Apim-Subscription-Key"] = "…", ["X-Tenant-Id"] = "acme" }
};
```

**우선순위 규칙은 문서가 아니라 코드가 강제한다** (`IronHive.Abstractions.Http.ProviderRequestHeaders`):

- **자격증명은 헤더가 아니다.** `Headers`에 자격증명 헤더 이름(`Authorization`, `x-api-key`, `x-goog-api-key` —
  provider별, 대소문자 무관)이 오면 클라이언트 생성 시 `ArgumentException`이 그 이름과 자격증명 슬롯
  (`ApiKey`/`AuthToken`/`Credential`)을 댄다. bearer 토큰 자체를 바꾸는 게이트웨이는 그 키를 `ApiKey`에 준다.
  「설정한 헤더가 자격증명을 덮는가, 덮이는가」가 SDK 파이프라인 위치에 따라 달라지던 상태를 애매한 경우를
  거부해서 없앴다.
- **같은 헤더의 두 출처는 값이 같아야 한다.** Anthropic의 `ExtraHeaders`, Google의 `HttpOptions.Headers`는
  벤더 이름의 같은 슬롯이고 `Headers`와 합집합으로 보내진다. 같은 이름·다른 값은 생성 시 예외.
- 그 외의 헤더는 준 그대로 보내진다. 같은 이름의 SDK 기본값과 만나면 **provider마다 벤더 semantics가 다르다**:
  OpenAI/Compatible은 설정값이 SDK 기본값을 **대체**한다(OpenAI SDK 경로는 `BeforeTransport` policy — `PerCall`에
  두면 credential policy가 덮는 함정이 있어 라이브러리가 그 위치를 소유한다); Anthropic은 벤더 SDK가 `ExtraHeaders`를
  자기 헤더 **뒤에 추가**(`TryAddWithoutValidation`)하므로 같은 이름이면 값이 둘이 간다; Google은 벤더
  `HttpOptions.Headers` semantics를 따른다. 게이트웨이 헤더는 SDK가 스스로 두는 이름이 아니므로 실무에서는
  차이가 없고, `User-Agent` 같은 SDK 이름을 덮으려 할 때만 드러난다.
- 소비자가 준 `HttpClient`의 `DefaultRequestHeaders`는 건드리지 않는다 — 헤더는 요청 단위로 실린다(공유
  `IHttpClientFactory` 클라이언트가 다른 provider와 섞이지 않게).

### 호출 단위 헤더 (`MessageGenerationRequest.Headers`)

한 클라이언트가 여러 실행 단위(에이전트·작업·사용자)를 대신해 부를 때, 게이트웨이가 호출마다 읽는 값(귀속 태그,
세션·추적 id)은 config 가 아니라 요청에 싣는다. 네 provider 모두 버퍼·스트리밍·토큰 카운트 호출에 실어 보낸다.

| 들어가는 길 | 멤버 |
|---|---|
| provider 직접 호출 | `MessageGenerationRequest.Headers` |
| `IMessageService` | `MessageRequest.Headers`(그 요청이 부르는 모든 provider 호출) |
| 에이전트 | `AgentInvokeOptions.Headers` |
| M.E.AI `IChatClient`(`ChatClientAdapter`) | `ChatOptions.AdditionalProperties[ChatClientAdapter.RequestHeadersKey]` — `IDictionary<string, string>` 또는 `IReadOnlyDictionary<string, string>`, 다른 타입은 `ArgumentException` |

```csharp
var options = new AgentInvokeOptions
{
    Headers = new Dictionary<string, string> { ["X-Gateway-Tag"] = "folder-42" }
};
```

- **config 위에 얹힌다.** config `Headers` 는 그대로 가고, 같은 이름이면 **요청 값이 이긴다**(클라이언트 기본값 위의 호출
  값 — HTTP 클라이언트 관례). 한 번만 보내진다(Anthropic 도 값이 둘 가지 않는다).
- **자격증명 규칙은 같다.** 자격증명 헤더 이름이면 그 호출이 `ArgumentException` 으로 거부되고 요청은 나가지 않는다.
- 그 호출에만 실린다 — 다음 호출로 새지 않는다.

## 공급자 고유 필드 (`ExtraBody`) — OpenAI Compatible

타입 멤버가 모델링하지 않는 서버 확장 필드를 양방향으로 통과시킨다.

- **요청**: `MessageRequest.ExtraBody`(또는 `AgentInvokeOptions.ExtraBody`)의 필드가 요청 JSON 본문에 deep merge 된다 —
  객체는 객체에 합쳐지고, 그 밖의 값은 그 자리의 값(이 라이브러리가 넣은 필드 포함)을 대체한다. llama.cpp·vLLM 의
  샘플링 확장 같은 값을 보낼 때 쓴다.
- **응답**: 타입 멤버가 매핑하지 않은 **최상위** 응답 필드가 `MessageResponse.ExtraBody`(스트리밍은 done 프레임)에 실린다 —
  llama.cpp 의 `timings`(`prompt_ms`·`predicted_ms`)가 대표적이다. `choices` 안의 필드와 봉투 필드(`object`·`created`)는
  싣지 않는다. 도구 루프에서는 마지막 생성 호출의 값이다. `IChatClient` 브리지는 이것을 `ChatResponse.AdditionalProperties`
  (필드마다 `JsonElement`)로 옮긴다.
- **지원 범위**: OpenAI Compatible(Chat Completions) provider 가 양방향을 지킨다. 공식 SDK 가 요청 본문을 만드는 OpenAI ·
  Anthropic · Google AI provider 는 요청 `ExtraBody` 에 항목이 있으면 조용히 버리지 않고 `NotSupportedException` 을 던지며,
  응답 `ExtraBody` 는 `null` 이다.
- **임베딩**: `EmbeddingRequestOptions.ExtraBody` 를 `EmbedBatchAsync(model, inputs, options)`(또는 `IEmbeddingService` 의
  같은 오버로드)로 넘기면 같은 규칙으로 `/embeddings` 요청 본문에 합쳐진다(llama.cpp·vLLM 의 풀링·잘림 옵션 등). OpenAI
  Compatible·GPUStack 은 raw-HTTP `OpenAICompatibleEmbeddingGenerator` 로 이를 보내고, OpenAI · Google AI 임베딩 생성기는
  항목이 있으면 `NotSupportedException` 을 던진다. `IEmbeddingGenerator<string, Embedding<float>>` 브리지는 채팅 브리지와
  같이 요청 쪽 `AdditionalProperties` 를 옮기지 않는다.

```csharp
using System.Text.Json.Nodes;

var response = await messageService.GenerateMessageAsync(new MessageRequest
{
    Provider = "local",
    Model = "qwen3",
    Messages = [Message.User("Hi")],
    ExtraBody = new JsonObject { ["n_probs"] = 5 },
});
var predictedMs = response.ExtraBody?["timings"]?["predicted_ms"]?.GetValue<double>();
```

## 토큰 로그 확률 (`LogProbabilities`) — OpenAI Compatible · Google AI

`MessageRequest.LogProbabilities = new LogProbabilityOptions { TopAlternatives = k }` 이면 출력 토큰마다 로그 확률과
위치별 상위 `k` 개(0~20) 대안을 요청한다(`logprobs`/`top_logprobs`). `MessageResponse.LogProbabilities` 가 순서대로 싣는다 —
스트리밍은 done 프레임이 전체를 싣고, OpenAI Compatible 은 텍스트 델타마다 그 토큰들도 싣는다. 요청하지 않으면 `null`, 요청했는데 서버가 구현하지
않아 싣지 않으면 빈 목록이다. 1 토큰 판정기(`MaxTokens = 1`, `Temperature = 0`)는 `LogProbabilities[0].Alternatives` 로
분포를 읽는다. Google AI 는 `responseLogprobs`/`logprobs` 로 요청하고 `candidates[].logprobsResult` 를 옮긴다 — 단, Gemini API 가
모델에 따라 logprobs 를 막아 두면(2026-09 기준 Developer API 의 2.5/3.8 계열: «Logprobs is not enabled») 그 오류가 그대로 온다.
OpenAI(Responses) · Anthropic provider 는 요청되면 `NotSupportedException` 을 던진다(답을 로그 확률 없이 돌려주지 않는다).

## OpenAI Compatible (범용 호환)

**패키지**: `IronHive.Providers.OpenAI.Compatible`

OpenAI `/v1` API와 호환되는 모든 서버를 지원합니다: Ollama, LM Studio, vLLM, llama.cpp server 등. 이 패키지가 소유한 `ChatCompletionMessageGenerator`가 Chat Completions API(`POST /v1/chat/completions`)를 구현한다. 연결 정보(`BaseUrl`/`ApiKey`/`HttpClient`)만 `IronHive.Providers.OpenAI`의 `OpenAIConfig`를 재사용하고, GPUStack 프로바이더(아래)도 동일한 생성기에 위임한다. 임베딩은 같은 이유(서버 확장 필드)로 이 패키지의 raw-HTTP `OpenAICompatibleEmbeddingGenerator`(`POST /embeddings`)가 맡는다 — OpenAI SDK 의 `OpenAIEmbeddingGenerator` 가 아니다(0.40.0).

**추론 예산.** `ThinkingEffort` 를 주면 그 단계의 예산(Minimal 256 · Low 512 · Medium 1,024 · High 2,048 · XHigh 4,096)을
서버마다 읽는 이름 셋(vLLM `thinking_token_budget`, llama.cpp `reasoning_budget_tokens` · `thinking_budget_tokens`)으로
보내고, `chat_template_kwargs` 의 `enable_thinking`/`thinking` 을 켠다. 추론과 답은 `max_tokens` 를 나눠 쓰므로 예산은
`MaxTokens` 안에 맞춘다(`ThinkingBudget.FitWithin` — 한도의 4분의 1, 최소 256 토큰을 답에 남김, 0.57.0). 맞출 자리가 없으면
(예: Medium · `MaxTokens` 256) 그 요청은 추론을 끄고 보낸다 — 빈 답 대신 짧은 답이다. `ExtraBody` 로 준 이름은 그 이름만 대체한다.

**`reasoning_effort` 의 400 은 어댑터가 협상한다.** 서버가 이 필드를 아예 받지 않으면(«Unsupported parameter: 'reasoning_effort'» — 노력도 `None` 을 보낸 호출도 마찬가지) 같은 요청을 필드 없이 한 번 다시 보내고, 추론하는 모델이 도구가 든 호출을 거절하면(«function tools with reasoning effort are not supported … set reasoning effort to none» — 필드를 보내지 않은 호출도 받는다) 도구가 든 호출을 `reasoning_effort: none` 으로 한 번 다시 보낸다. 서버가 요구한 모양은 그 엔드포인트(생성기 하나)·모델에 대해 기억해서 이후 호출은 처음부터 그 모양으로 나가고, 도구가 없는 호출은 호출자의 추론을 그대로 둔다. 배운 호출의 응답(스트리밍은 done 프레임)에만 경고 `reasoning_effort_adapted`(`MessageWarningCodes.ReasoningEffortAdapted`) 한 번이 실린다. 값을 거절하면서 받는 값을 나열하는 400(«Unsupported value … Supported values are: 'low', 'medium', 'high'»)은 나열된 값 가운데 호출자가 요청한 값에 가장 가까운 것(같은 거리면 낮은 쪽)으로 한 번 다시 보낸다 — `None` 을 못 받는 모델에서 `None` 은 모델 기본값이 아니라 서버가 받는 가장 낮은 값이 된다(필드를 빼면 호출자가 정한 노력도가 아니게 되므로 빼지 않는다). 같은 `(모델, 요청 값)` 은 기억하고, 배운 호출에만 같은 경고 한 번이 실린다. 나열된 값을 읽을 수 없거나(따옴표로 묶인 단어만 읽는다) 요청한 값이 이미 나열돼 있으면 400 이 그대로 올라온다. **아무것도 이름 대지 않는 400**(게이트웨이가 벤더의 메시지를 넘기지 않는 경우)은 샘플링 값을 뺀 뒤(아래)에도 같으면 값을 `low` · `medium` · `high` 가운데 가장 가까운 이웃(같은 거리면 낮은 쪽 — `minimal` · `medium` → `low`, `low` · `high` → `medium`, `xhigh` → `high`)으로 옮겨 한 번 더 보낸다 — 응답 형식을 빼기 전이다(옮기는 쪽이 호출자의 요청을 더 많이 지킨다). `none` 을 요청한 호출은 옮기지 않고(추론이 켜진다), 어떤 값도 `none` 으로 옮기지 않는다. 호출자의 값이 아닌 것 — 이 모델에 대해 배운 값, 이 호출에서 서버가 나열한 목록에서 고른 값 — 도 옮기지 않는다(서버가 받는 값이라 옮기면 거절될 뿐이다). 옮긴 요청이 답을 받고 그 뒤 다른 변경이 없었을 때만 `(모델, 요청 값)` 으로 기억하고 경고 `reasoning_effort_adapted` 를 싣는다. 그 뒤 형식까지 빼야 했으면 이번 호출의 경고에만 «기억하지 않음» 으로 싣는다. `reasoning_effort` · 따옴표 친 이름 · JSON `param` 을 대는 400 은 이 길로 답하지 않는다. 스트림이 시작된 뒤의 오류는 다시 보내지 않는다.

**샘플링 값의 400 도 어댑터가 협상한다.** 기본 샘플링으로만 도는 모델은 `temperature` · `top_p` · `top_k` 를(또는 기본값이 아닌 값을) 400 으로 거절한다 — «`temperature` is deprecated for this model.» · «Unsupported value: 'temperature' does not support 0 with this model. Only the default (1) is supported.» · «Unsupported parameter: 'top_p' is not supported with this model.». 거절이 나는지는 엔드포인트와 모델이 함께 정하므로(같은 모델 앞의 게이트웨이가 값을 스스로 빼고 200 을 답하기도 한다) 모델 id 표를 두지 않고 400 을 읽는다: 이름이 불린 값을 빼고 다시 보내고, 그 요청이 답을 받으면 엔드포인트(생성기 하나) · 모델 · 요청이 추론하는지(`reasoning_effort` 가 `none` 보다 높은지)별로 기억해서 같은 종류의 이후 호출은 처음부터 빼고 보낸다 — 추론할 때만 값을 거절하는 모델이 있어, 추론하는 호출에서 배운 것이 추론하지 않는 호출의 값을 빼지 않는다. 거절은 JSON 본문의 오류 메시지에서 읽는다(서버가 되돌려 보낸 요청 본문의 글자는 읽지 않는다). 값을 거절한 경우에도 뺀다 — 빼면 그 모델이 받는 유일한 값(기본값)이 된다. 호출자가 넣은 값이 빠진 호출의 응답에는 **매번** 경고 `sampling_parameters_not_applied`(`MessageWarningCodes.SamplingParametersNotApplied`, 빠진 이름 전부를 한 항목에)가 실린다 — 배운 호출만이 아니다. 값을 넣지 않은 호출에는 경고가 없다. 둘 중 하나만 받는 모델의 400(«`temperature` and `top_p` cannot both be specified for this model. Please use only one.»)도 같은 방식으로 답한다 — `temperature` 는 두고 `top_p` 를 빼며(경고에 이유가 실린다), `top_p` 만 넣은 이후 호출은 그대로 싣는다. **아무것도 이름 대지 않는 400**(게이트웨이가 벤더의 메시지를 넘기지 않고 «The upstream rejected the request» 만 답하는 경우 — 따옴표 친 이름도, 샘플링 값의 이름도, JSON 의 `param` 도 없음)에 요청이 샘플링 값을 실었으면 그 값을 **전부** 빼고 한 번 더 보낸다. 그 요청이 답을 받을 때만 (빠진 값 전부를) 기억하고 경고를 싣는다 — 다른 원인의 400 은 두 번째 요청에서 그대로 올라오고 아무것도 배우지 않는다. 값 자체에 대한 400(범위 밖 · 형식 오류), 다른 것을 이름 대는 400, 요청에 없는 값에 대한 거절은 그대로 올라온다. 한 호출은 이 협상과 `reasoning_effort` 협상을 합쳐 많아야 세 번 다시 보낸다(서버는 400 하나에 하나만 말한다).

**응답 형식(`response_format` — `OutputFormat`)의 400 도 협상한다.** JSON 모드나 JSON 스키마를 받지 않는 모델이 있다. 400 이 `response_format` 을 이름 대며 모델 거절을 말하면(«Unsupported parameter: 'response_format' is not supported with this model.») 형식을 빼고 다시 보낸다. **아무것도 이름 대지 않는 400** 은 샘플링 값부터 빼고, 다음으로 `reasoning_effort` 를 옮긴다(위). 그 뒤에도 같은 400 이면 — 또는 그 둘이 없었으면 — 형식을 빼고 한 번 더 보낸다. 그 요청이 답을 받으면 **형식의 거절만** 기억한다: 샘플링 값 없이도, 노력도를 옮기고도 실패했으므로 그것들은 원인이 아니다(이번 호출에서는 빠진 채로 경고에 실리고, 다음 호출은 다시 싣고 스스로 확인한다). 기억은 엔드포인트 · 모델 · 추론 여부 · 형식 종류(`json_object` / `json_schema`)별이다. 형식이 빠진 호출의 응답에는 매번 경고 `response_format_not_applied`(`MessageWarningCodes.ResponseFormatNotApplied`)가 실린다 — 답은 그 형식을 보장하지 않으니 JSON 이 필요한 호출자는 이 경고를 보고 답을 직접 검증한다. `json_schema` 를 `json_object` 로 바꿔 보내지는 않는다. 형식의 값(스키마)에 대한 400 은 그대로 올라온다.

모델 목록도 이 패키지의 `OpenAICompatibleModelFinder`(그리고 게이트웨이를 `BaseUrl` 로 가리키는 `OpenAIModelFinder`)가 원시 응답을 읽는다 — 목록 항목에 서버·게이트웨이가 알려 주는 한도가 있으면 `LanguageModelCard` 로(컨텍스트: vLLM `max_model_len` · OpenRouter/Together/Fireworks `context_length` · Groq `context_window` · Mistral `max_context_length` · OpenRouter `top_provider.context_length`; 최대 출력: `max_output_tokens` · Groq `max_completion_tokens` · OpenRouter `top_provider.max_completion_tokens` — 먼저 있는 것), 없으면 지금처럼 `ModelCard` 로 돌려준다. llama.cpp 의 `meta.n_ctx_train` 은 학습 컨텍스트라 서버 실행 컨텍스트와 다를 수 있어 읽지 않는다.

### 등록

`ApiKey`는 **옵션**이다. 이 절이 다루는 서버들은 기본적으로 자격증명을 요구하지 않으므로 생략해도
등록·요청이 모두 동작한다. 요구하는 서버에만 설정한다.

```csharp
// Ollama
builder.AddOpenAICompatibleProviders("ollama", new OpenAICompatibleConfig
{
    BaseUrl = "http://localhost:11434"
});

// LM Studio
builder.AddOpenAICompatibleProviders("lmstudio", new OpenAICompatibleConfig
{
    BaseUrl = "http://localhost:1234"
});

// vLLM
builder.AddOpenAICompatibleProviders("vllm", new OpenAICompatibleConfig
{
    BaseUrl = "http://localhost:8000",
    ApiKey = "..."  // vLLM 인증 토큰 (옵션)
});
```

### ServiceType Flags

```csharp
[Flags]
public enum OpenAICompatibleServiceType
{
    Models = 1,
    Language = 2,
    Embeddings = 4,
    Rerank = 8,
    Images = 16,
    Audio = 32,
    All = Models | Language | Embeddings | Rerank | Images | Audio
}
```

`Images`/`Audio`는 각각 `OpenAIImageGenerator`/`OpenAIAudioProcessor`(둘 다 `IronHive.Providers.OpenAI`)를 `config.ToOpenAI()`로 등록한다 — 실제 지원 여부는 서버/배포된 모델에 따라 다르다(예: 이미지 생성을 지원하지 않는 순수 LLM 서버는 `Images` 요청 시 오류를 반환한다).

### 리랭킹

Cohere 형태의 `POST /rerank`(<https://docs.cohere.com/reference/rerank>)를 구현하는 서버(Infinity, vLLM 등)를 지원한다. `CohereDocumentReranker`가 `IDocumentReranker`를 구현하며, `hive.Rerank`(`IRerankService`)를 통해 프로바이더 이름으로 라우팅된다.

⚠️ 모든 자체 호스팅 rerank 서버가 이 형태를 따르는 건 아니다 — 예를 들어 HuggingFace TEI(text-embeddings-inference)의 `/rerank`는 `documents`/`model`/`top_n` 대신 `texts`/`raw_scores`/`return_text`를 쓰는 독자 포맷이라 이 클라이언트와 호환되지 않는다.

```csharp
builder.AddOpenAICompatibleProviders("tei", new OpenAICompatibleConfig
{
    BaseUrl = "http://localhost:8080"
}, OpenAICompatibleServiceType.Rerank);

var results = await hive.Rerank.RerankAsync(
    "tei", "rerank-model", "가장 관련 있는 문서는?",
    documents: ["문서 A", "문서 B", "문서 C"],
    topN: 2);
// results: documents의 원본 인덱스 + 점수, 점수 내림차순
```

---

## GPUStack

**패키지**: `IronHive.Providers.OpenAI.Compatible`

GPUStack 전용 최적화 프로바이더 (base URL 경로 `GpuStackConfig.Path`, 기본 `/v1/` — GPUStack 0.x 서버는 `Path = "/v1-openai/"`). 메시지 생성은 별도 클래스 없이 `OpenAICompatibleMessageGenerator`가 처리한다 — `GpuStackConfig.ToOpenAICompatible()`(internal)이 `OpenAICompatibleConfig`로 변환하고(`Path`를 `GpuStackConfig.Path`로, resolver·`TokenLimitParameter`·`ConnectTimeout` 그대로 전달), 그 결과를 넘긴다. `OpenAICompatibleConfig`용 제네레이터와 로직이 완전히 동일했기 때문에 GPUStack 전용 클래스는 제거되었다. `GpuStackConfig.ToOpenAI()`도 동일하게 표면을 `ChatCompletions`로 고정한다.

```csharp
builder.AddGpuStackProviders("gpustack", new GpuStackConfig
{
    BaseUrl = "http://gpustack-server:8080",
    ApiKey = "..."
});
```

### ServiceType Flags

```csharp
[Flags]
public enum GpuStackServiceType
{
    Models = 1,
    Language = 2,
    Embeddings = 4,
    Rerank = 8,
    Images = 16,
    Audio = 32,
    All = Models | Language | Embeddings | Rerank | Images | Audio
}
```

`Images`(SGLang 백엔드)/`Audio`(VoxBox 백엔드, TTS/STT)도 chat/embeddings/models와 같은 `GpuStackConfig.Path` 경로를 쓰므로 `config.ToOpenAI()`를 그대로 재사용한다.

### 리랭킹

GPUStack은 Jina 호환(Cohere 호환의 상위 호환) `POST /v1/rerank`를 제공한다 — llama-box 백엔드에서만 지원되며, `GpuStackConfig.Path` 를 바꿔도 이 경로는 `/v1/` 그대로다. `GpuStackConfig.ToRerankConfig()`(internal)가 이 경로를 targeting하는 `OpenAIConfig`를 만들고, `CohereDocumentReranker`(`IronHive.Providers.OpenAI.Compatible.Reranking`)에 넘겨진다.

```csharp
builder.AddGpuStackProviders("gpustack", new GpuStackConfig
{
    BaseUrl = "http://gpustack-server:8080",
    ApiKey = "..."
}, GpuStackServiceType.Rerank);

var results = await hive.Rerank.RerankAsync(
    "gpustack", "bge-reranker-v2-m3", "query", documents: ["doc1", "doc2"]);
```

---

## 데이터로 선언하는 provider (`ProviderDeclaration`) — `IronHive.Providers.Declarations`

사람이 엔드포인트를 추가하는 호스트(설정 파일, "연결 추가" 화면)는 와이어마다 config 타입이 달라 같은 switch 를 직접 쓰게 된다.
`ProviderDeclaration` 은 그 선언을 **직렬화되는 데이터**로 두고, 팩토리가 어댑터의 규칙을 한 곳에서 적용한다.

```csharp
using Microsoft.Extensions.AI;

var declaration = new ProviderDeclaration
{
    Id = "corp-gateway",                              // 호스트가 정하는 이름 — 클라이언트의 provider 이름이 된다
    Wire = WireFormat.OpenAIChatCompletions,          // OpenAIChatCompletions · OpenAIResponses · Anthropic · GoogleAI
    BaseUrl = "https://gateway.example.com/v1",       // 버전 세그먼트까지 포함한 엔드포인트 (끝의 / 는 무시)
    ApiKey = "…",                                     // 키가 없는 서버면 null
    KeyHeader = "api-key",                            // 키를 싣는 헤더 — null 이면 와이어 기본
    Settings = new ServerSettings                     // 서버마다 다른 동작 — 비운 항목은 어댑터 기본값 그대로
    {
        StreamIdleTimeout = TimeSpan.FromMinutes(2),                    // 첫 토큰이 느린 로컬 서버
        InstructionsPlacement = InstructionsPlacement.LeadingUserTurn,  // 두 번째 system 메시지를 거부하는 채팅 템플릿
    },
    Models = new Dictionary<string, ModelDeclaration>
    {
        ["claude-x"] = new() { Wire = WireFormat.Anthropic, BaseUrl = "https://gateway.example.com/anthropic" },
    },
};

IChatClient client = ProviderClientFactory.Create(declaration, "llama-3.3");
```

- `Wire` 는 이름으로 직렬화된다(`"Wire":"OpenAIChatCompletions"`). 선언은 JSON·YAML 로 저장하고 그대로 읽는다.
- `KeyHeader` / `KeyScheme`: 기본(null)은 OpenAI 와이어 `Authorization: Bearer`, Anthropic 벤더 SDK 의 `Authorization: Bearer`, Gemini `x-goog-api-key`.
  `KeyScheme` 을 비우면(`""`) 키만, `"Basic"` 같은 단어를 주면 그 scheme 으로 보낸다. 게이트웨이 자기 헤더(`api-key`)는 모든 와이어에서 쓸 수 있다 —
  Gemini 는 벤더 SDK 가 `x-goog-api-key` 를 항상 쓰므로 그 헤더에도 키가 함께 나간다.
- 와이어가 실을 수 없는 조합(Anthropic 의 `x-api-key` · Bearer 가 아닌 `Authorization`, Gemini 의 `Authorization`)은 조용히 떨어지지 않고 provider 이름을 단 `ArgumentException` 이다.
- `Settings`(`ServerSettings`): 호스트가 코드에서 서버마다 따로 고르던 동작을 선언에 둔다 — `ConnectTimeout` · `Timeout` · `StreamIdleTimeout`(모든 와이어), `MaxRetries`(Responses · Anthropic 만 —
  Chat Completions 어댑터는 요청을 한 번만 보내고 Gemini 어댑터에는 이 설정이 없다), `InstructionsPlacement` · `TokenLimitParameter` · `CarryImageToolResultsAsUserMessage` · `StripNullFromSchemaTypeLists`(Chat Completions 만).
  비운 항목(`null`)은 어댑터 기본값이므로 `Settings` 가 없는 기존 선언은 그대로다. `Models[id].Settings` 는 항목 단위로 provider 의 값을 덮어쓴다(채팅 템플릿·추론 속도는 모델마다 다르다).
  와이어가 실을 수 없는 항목과 0 이하의 시간·음수 재시도는 조용히 버려지지 않고 provider 이름과 항목 경로(`Settings.X` · `Models['id'].Settings.X`)를 단 `ArgumentException` 이다. 열거형은 이름으로, 시간은 `hh:mm:ss` 로 직렬화된다.
- 저장소·UI·같은 id 의 선언이 여럿일 때 무엇이 이기는가는 호스트의 몫이다.
- **만료되고 갱신되는 키**: `ApiKey` 를 비우고 팩토리에 키 소스를 넘긴다 — `ProviderClientFactory.Create(declaration, model, () => ReadToken())`
  (`CreateGenerator` 도 같다). 클라이언트를 만들 때 한 번, 그 뒤 **요청마다** 불린다(동시에 불릴 수 있으니 싸게). 소스가 유일한 자격이다: null/빈 값이면
  생성 또는 그 요청이 provider 이름을 단 `InvalidOperationException` 으로 실패하고 아무것도 나가지 않는다 — 이전 키로도, 키 없이도.
  `ApiKey` 와 함께 주거나, 키 헤더가 클라이언트를 만들 때 한 번만 쓰이는 조합(Anthropic 의 게이트웨이 헤더, Gemini 의 `x-goog-api-key` 가 아닌 헤더)은 `ArgumentException` 이다.

---

## `IChatClient` 를 provider 엔드포인트로 서빙 — `IronHive.Providers.Endpoints`

`Declarations` 가 «선언한 엔드포인트 → `IChatClient`» 라면, 이 패키지는 그 반대다: **`IChatClient` → provider 형태 HTTP 엔드포인트**. 키 없는 로컬 페이지나 OpenAI/Anthropic/Gemini SDK 클라이언트가
호스트 자신의 origin 으로 말하면, 호스트가 고른 모델이 답한다 — 클라이언트의 코드는 모델이 바뀌어도 그대로다. 마운트는 명시적이고 기본으로 켜지는 것은 없다.

```csharp
using IronHive.Providers.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder();
var app = builder.Build();

IChatClient client = ProviderClientFactory.Create(new ProviderDeclaration
{
    Id = "corp-gateway",
    Wire = WireFormat.OpenAIChatCompletions,
    BaseUrl = "https://gateway.example.com/v1",
    ApiKey = "…",
}, "llama-3.3");

// 같은 클라이언트를 네 와이어로 — 클라이언트 SDK 의 base URL 을 이 서버로 돌리면 된다
app.MapOpenAIChatCompletions("/v1/chat/completions", client);   // POST /v1/chat/completions
app.MapOpenAIResponses("/v1/responses", client);                // POST /v1/responses (무상태 부분집합)
app.MapAnthropicMessages("/v1/messages", client);               // POST /v1/messages
app.MapGeminiGenerateContent("/v1beta", client);                // POST /v1beta/models/{model}:generateContent · :streamGenerateContent

// 어떤 모델이 답하는지, 호출자가 무엇을 요청할 수 있는지는 호스트의 몫이다
app.MapOpenAIChatCompletions("/local/v1/chat/completions", o =>
{
    o.ClientResolver = (http, model) => new ValueTask<IChatClient?>(model == "fast" ? client : null);   // null 이면 «모델 없음» 오류
    o.ConfigureChatOptions = (http, chat) =>
    {
        chat.MaxOutputTokens = Math.Min(chat.MaxOutputTokens ?? 1024, 1024);                           // 호출자가 요청한 값을 깎는다
        return ValueTask.CompletedTask;
    };
});
```

- **번역만 한다.** 마운트 경로 · 인증 · CORS · 어느 모델 · 키 처리는 호스트의 몫이다(`Map*` 가 돌려주는 `IEndpointConventionBuilder` 에 `RequireAuthorization()` 등을 단다). 패키지는 다른 IronHive 어셈블리를 참조하지 않는다.
- **상태가 없다.** 호출자의 도구는 호출되지 않는 선언(`AIFunctionDeclaration`)으로 `IChatClient` 에 닿고, 모델의 도구 호출은 호출자에게 돌아가며 결과는 다음 턴 요청에 실려 온다. 도구를 스스로 호출하는 클라이언트
  (`UseFunctionInvocation`)를 `ClientResolver` 가 돌려주면 그 선언을 호출하려 한다 — 그것을 고르는 것도 호스트의 몫이다.
- **지원 범위.** 텍스트 · 이미지(Chat Completions 는 오디오도) · 도구와 도구 결과 · `tool_choice` · 구조화 출력(`response_format` / `generationConfig.responseMimeType`) · 샘플링 파라미터 · usage · 스트리밍.
  선택지가 여럿(`n` / `candidateCount` > 1)이거나 서버 도구 · 내장 도구 · 확장 사고는 서빙하지 않고 와이어의 오류 모양으로 400 을 준다.
  Responses 는 **무상태 부분집합**만이다: 대화 전체가 `input` 으로 오고(문자열 · 메시지 · `function_call` · `function_call_output` 항목) 아무것도 저장하지 않으므로 `previous_response_id` · `conversation` · `background` 는 400 이다.
- **오류는 와이어 모양이다**(OpenAI `error{message,type,param,code}` · Anthropic `{type:"error",error}` · Gemini `error{code,message,status}`): 잘못된 요청 400 · 없는 모델 404 · 큰 본문 413 · 업스트림 429 는 429.
  예상 밖 실패는 500 이고 업스트림 메시지(주소 · 키 조각)는 `ExposeErrorDetails` 를 켜야만 담긴다. 스트림이 시작되기 전 실패는 일반 오류 응답이고 시작된 뒤 실패는 스트림 안의 오류 이벤트로 끝난다.
- Gemini 의 함수 호출 결과는 id 가 없으면 이름으로 호출과 짝지어진다(양쪽에서 이름이 id 를 대신한다).

---

## 공통 메시지 요청 파라미터

에이전트의 `AgentParametersConfig` 또는 `MessageRequest`에서 설정:

```csharp
var request = new MessageRequest
{
    Provider = "openai",
    Model = "gpt-4o-mini",
    Messages = messages,
    // 생성 파라미터
    ThinkingEffort = MessageThinkingEffort.High,  // 추론 노력도 (지원 모델)
    ThinkingOutput = MessageThinkingOutput.Summary, // 추론 내용 노출 (None · Summary · Full, 미설정은 provider 기본)
    // AgentConfig.Parameters에서 설정
};

// AgentParametersConfig
var agent = hive.CreateAgentFrom(cfg => cfg.Parameters = new AgentParametersConfig
{
    MaxTokens = 4096,
    Temperature = 0.7f,
    TopP = 0.9f,
    TopK = 50,
    StopSequences = ["END", "STOP"]
});
```

`ThinkingOutput` 은 추론을 **보여 줄지만** 정한다 — 추론을 할지·얼마나 할지는 `ThinkingEffort` 다(`ChatOptions.Reasoning.Output`
/ `.Effort` 와 같은 분리). 미설정이면 provider 기본을 그대로 둔다.

| provider | `None` | `Summary` | `Full` |
|---|---|---|---|
| Google AI | `includeThoughts: false` | `includeThoughts: true`(노력도 없이도 — 기본으로 생각하는 모델의 요약) | `Summary` 와 같음 |
| Anthropic (Adaptive 세대, 노력도와 함께) | `display: omitted` — thinking 블록은 빈 텍스트 + 서명으로 남는다 | `display: summarized` | `summarized`(원문 사고는 제공되지 않음) |
| OpenAI (Responses) | 요약 미요청(`reasoning.encrypted_content` 는 멀티턴 연속성용으로 유지) | `summary: auto` | `summary: detailed` |

Anthropic Budget 세대(Claude 4.x)와 Gemini 1.5/2.0 에는 노출 파라미터가 없어 무시된다. 2026-09-17 live 실측:
gemini-2.5-flash Summary → 요약 861자 · None/미설정 → 0, claude-sonnet-5 None → 빈 thinking 블록 · Summary → 요약 텍스트.

---

## 프로바이더 선택 가이드

어떤 모델이 가장 좋은지는 이 문서가 답하지 않는다 — 모델과 값은 몇 달마다 바뀐다. 여기서는 **패키지가 무엇을 할 수 있는가**로 고른다.

| 필요한 것 | OpenAI | Anthropic | Google AI | OpenAI Compatible |
|---|---|---|---|---|
| 메시지 (도구 · 스트림 · 구조화 출력 · 추론) | 예 | 예 | 예 | 예 |
| 모델 목록 조회 | 예 | 예 | 예 | 예 |
| 임베딩 | 예 | — | 예 | 예 |
| 리랭킹 | — | — | — | 예 (`POST /rerank` 를 여는 서버) |
| 이미지 생성 | 예 | — | 예 | 서버가 지원할 때 |
| 음성 (합성 · 인식) | 예 | — | 예 | 서버가 지원할 때 |
| 비디오 생성 | — | — | 예 | — |
| 내 서버에서 실행 (데이터가 밖으로 나가지 않음) | — | — | — | 예 (Ollama · LM Studio · vLLM · llama.cpp · GPUStack) |

- **한 앱에 여럿을 함께 등록할 수 있다.** 메시지는 Anthropic, 임베딩은 다른 공급자처럼 나눠 쓴다. 요청의 `Provider` 가 어디로 갈지 정한다.
- **공급자를 바꿀 때 달라지는 것**은 [공급자별 동작 표](#공급자별-동작-표)에 있다.
- **어느 모델이 있는지**는 모델 목록 조회로 묻는다. 컨텍스트 길이와 가격은 공급자의 문서를 본다: [OpenAI](https://developers.openai.com/api/docs/models) · [Anthropic](https://platform.claude.com/docs/en/models/overview) · [Google AI](https://ai.google.dev/gemini-api/docs/models).

---

## 관련 문서

- [SETUP.md](SETUP.md) — 설정 및 DI 통합
- [ARCHITECTURE.md](ARCHITECTURE.md) — 아키텍처 개요
