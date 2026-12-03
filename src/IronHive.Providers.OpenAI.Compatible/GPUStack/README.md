# GPUStack Provider

**공식 문서**: https://docs.gpustack.ai/latest/integrations/openai-compatible-apis/
**Base URL**: `http://localhost:8080` (기본값)
**URL 패턴**: `{BaseUrl}{Path}` — `Path` 기본 `/v1/`
**최종 업데이트**: 2026-05-15

---

## 호환성

- Chat Completions API
- Embeddings API
- Models API
- Rerank API (`POST /v1/rerank`, Jina/Cohere 호환 — llama-box 백엔드에서만, `Path` 와 무관하게 `/v1/`)
- Images API (SGLang 백엔드)
- Audio API — TTS/STT (VoxBox 백엔드)

## 특징

### 로컬 실행

GPUStack은 로컬 또는 온프레미스 환경에서 실행되는 GPU 클러스터 관리 플랫폼으로, OpenAI 호환 API를 표준 `/v1/` 경로로 제공합니다.

### API 경로

`GpuStackConfig`는 `BaseUrl` 뒤에 `Path`(기본 `/v1/`)를 붙입니다 — GPUStack 이 문서화한 표준 경로라, 같은 설정으로
GPUStack 앞에 둔 OpenAI 호환 게이트웨이에도 닿습니다.

```
http://localhost:8080/v1/chat/completions
http://localhost:8080/v1/embeddings
http://localhost:8080/v1/models
```

GPUStack 은 예전 경로 `/v1-openai/` 도 같게 받습니다. `/v1/` 에 아무것도 없는 GPUStack 0.x 서버만
`Path = "/v1-openai/"` 로 둡니다(앞뒤 `/` 는 생략 가능).

### 커스텀 서버 URL

기본값은 `http://localhost:8080`이지만, 다른 호스트나 포트로 실행 중인 경우 설정을 변경할 수 있습니다.

```csharp
var config = new GpuStackConfig
{
    BaseUrl = "http://192.168.1.100:8080",
    ApiKey = "your-api-key"
};
```

### 동적 엔드포인트·API 키 (런타임 회전)

엔드포인트와 API 키를 시작 시점에 고정하지 않고 **매 요청마다 동적으로** 조회할 수 있습니다.
설정 소스(DB, secret store, 관리자 콘솔)에서 값이 바뀌면 채팅에는 재시작 없이 즉시 반영됩니다(다른 클라이언트는 아래 참조).
`BaseUrlResolver`와 `ApiKeyResolver`는 대칭으로 동작하며, resolver가 `null`이거나
빈 문자열을 반환하면 정적 `BaseUrl`/`ApiKey`로 fallback합니다(하위 호환).

```csharp
var config = new GpuStackConfig
{
    // 정적 값은 fallback으로 유지
    BaseUrl = "http://localhost:8080",
    ApiKey = "bootstrap-key",

    // 매 요청 시 평가 — secret rotation / 콘솔 변경이 무중단 반영됨 (예: 환경 변수, secret store, DB 조회)
    BaseUrlResolver = () => Environment.GetEnvironmentVariable("GPUSTACK_ENDPOINT"),
    ApiKeyResolver = () => Environment.GetEnvironmentVariable("GPUSTACK_API_KEY"),
};
```

메시지 생성은 `OpenAICompatibleMessageGenerator`(GPUStack 전용 클래스가 아니라 `OpenAICompatibleConfig`와
공유하는 클래스)가 처리합니다 — `GpuStackConfig.ToOpenAICompatible()`이 `BaseUrlResolver`/`ApiKeyResolver`를
그대로 전달하며 `OpenAICompatibleConfig`로 변환합니다. 채팅은 `BaseUrlResolver`가 새 주소를 답하면 inner generator를
재생성해 따라가고, 키는 재생성 없이 요청마다 묻습니다. 채팅 밖의 클라이언트(`ToOpenAI()`로 만드는 모델 목록·임베딩·
rerank·이미지·오디오)는 **변환 시점의 주소에 머뭅니다**: 설정이 그 주소를 답하는 동안 키는 요청마다 묻고, 주소가 옮겨
간 뒤에는 그 주소와 함께 읽어 둔 키를 보냅니다(새 서버의 키는 옛 주소로 가지 않습니다).

## 제한사항

GPUStack은 Chat Completions API 기반(`ChatCompletionMessageGenerator`)으로 동작합니다.
배포된 모델에 따라 지원 기능이 다를 수 있습니다. Rerank는 llama-box 백엔드에서만 지원되며
`Path` 와 무관하게 `/v1/`을 사용합니다.

---

## 사용 예제

### 기본 사용법

```csharp
using IronHive.Abstractions;
using IronHive.Providers.OpenAI.Compatible.GpuStack;

// GPUStack 설정 - 기본 로컬 서버 사용
var config = new GpuStackConfig
{
    ApiKey = "your-api-key"
};

// 또는 커스텀 서버 URL 사용
var customConfig = new GpuStackConfig
{
    BaseUrl = "http://192.168.1.100:8080",
    ApiKey = "your-api-key"
};

// Hive 서비스 빌더에 추가
builder.AddGpuStackProviders(
    providerName: "gpustack",
    config: config,
    serviceType: GpuStackServiceType.All
);

// 특정 서비스만 추가
builder.AddGpuStackProviders(
    providerName: "gpustack",
    config: config,
    serviceType: GpuStackServiceType.Language | GpuStackServiceType.Embeddings
);
```

### 메시지 생성

```csharp
var response = await hive.Messages.GenerateMessageAsync(new MessageRequest
{
    Provider = "gpustack",
    Model = "your-deployed-model",
    Messages = [Message.User("안녕하세요!")],
});
```

### 임베딩 생성

```csharp
float[] embedding = await hive.Embeddings.EmbedAsync("gpustack", "your-embedding-model", "임베딩할 텍스트");
```

### 사용 가능한 모델 조회

```csharp
var catalog = await hive.Models.ListModelsAsync("gpustack");
foreach (var model in catalog?.Models ?? [])
{
    Console.WriteLine($"Model: {model.ModelId}");
}
```
