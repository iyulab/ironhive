using Google.Apis.Http;
using Google.GenAI.Types;

namespace IronHive.Providers.GoogleAI;

/// <summary>
/// Google AI 플랫폼 API에 연결하는 데 필요한 구성 설정을 나타냅니다.
/// </summary>
public class GoogleAIConfig
{
    /// <summary>
    /// Google AI API에 대한 요청을 인증하는 데 사용되는 API 키를 가져오거나 설정합니다.
    /// </summary>
    /// <remarks>
    /// 비어 있으면 키 없이 보냅니다. 환경 변수(<c>GOOGLE_API_KEY</c>, <c>GEMINI_API_KEY</c>)에서 찾지 않습니다. 직접 넣은
    /// <see cref="HttpClientFactory"/> 의 클라이언트에는 SDK 가 쓴 자리 표시 값(<c>unresolved</c>)이 그대로 닿습니다.
    /// </remarks>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Optional resolver called on every request for the API key — a key kept in a secret store and rotated or
    /// revoked there takes effect on the next call, without rebuilding the provider. A null or blank answer falls
    /// back to <see cref="ApiKey"/>. Cannot be combined with a consumer-supplied <see cref="HttpClientFactory"/>: the key is written by a
    /// handler in the HTTP client IronHive builds (construction throws <see cref="InvalidOperationException"/>).
    /// </summary>
    public Func<string?>? ApiKeyResolver { get; set; }

    /// <summary>The key to construct the vendor client with: the resolver's answer, else <see cref="ApiKey"/>.</summary>
    internal string? ResolveApiKey()
    {
        var resolved = ApiKeyResolver?.Invoke();
        return string.IsNullOrWhiteSpace(resolved) ? ApiKey : resolved;
    }

    /// <summary>
    /// API 요청의 타임아웃 시간입니다.
    /// (Default: <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> — 무제한)
    /// </summary>
    /// <remarks>
    /// 기본값(무제한)일 때는 요청 타임아웃을 두지 않습니다. 대신 <see cref="ConnectTimeout"/>이 TCP
    /// 연결 수립을 제한하므로, 응답이 없는 호스트에서 무한정 멈추지는 않습니다.
    /// <para>
    /// <see cref="HttpOptions"/>의 타임아웃과 함께 설정할 수 없습니다 — 둘 다 지정하면
    /// 어느 쪽이 이겼는지 알 수 없는 상태가 되므로 <see cref="InvalidOperationException"/>을 던집니다.
    /// </para>
    /// </remarks>
    public TimeSpan Timeout { get; set; } = System.Threading.Timeout.InfiniteTimeSpan;

    /// <summary>
    /// 스트리밍 응답이 침묵할 수 있는 최대 시간 — 요청 후 첫 이벤트까지, 그리고 이벤트 사이.
    /// (Default: <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> — 무제한)
    /// </summary>
    /// <remarks>
    /// 넘기면 스트림이 <see cref="TimeoutException"/>으로 끝납니다(메시지가 «stream idle timeout»을 말하므로 요청
    /// 타임아웃과 구별됩니다). 전체 요청 시한과 달리 느린 스트림과 죽은 스트림을 가릅니다. 소비자가 이벤트를 처리하는
    /// 시간은 세지 않습니다. 버퍼링(비스트리밍) 요청에는 적용되지 않습니다.
    /// </remarks>
    public TimeSpan StreamIdleTimeout { get; set; } = System.Threading.Timeout.InfiniteTimeSpan;

    /// <summary>
    /// TCP 연결(connect) 타임아웃입니다. (Default: 5초)
    /// </summary>
    /// <remarks>
    /// <see cref="HttpClientFactory"/>를 직접 지정하면 이 값은 무시됩니다 — 연결 타임아웃은 그
    /// 팩토리가 생성하는 <see cref="HttpClient"/>의 책임이 됩니다.
    /// </remarks>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Google AI API에 대한 HTTP 요청의 구성 옵션을 나타냅니다.
    /// BaseUrl과 같은 속성을 포함하여 API 엔드포인트를 사용자 정의할 수 있습니다.
    /// </summary>
    /// <remarks>
    /// 타임아웃만 조정하려면 <see cref="Timeout"/>을 쓰십시오 — 단위(밀리초)를 노출하지 않습니다.
    /// </remarks>
    public HttpOptions? HttpOptions { get; set; }

    /// <summary>
    /// Google API 클라이언트가 사용할 <see cref="HttpClient"/>를 생성하는 팩토리입니다.
    /// </summary>
    /// <remarks>
    /// 지정하지 않으면 어댑터가 <see cref="ConnectTimeout"/>을 적용하고
    /// <see cref="System.Net.Http.HttpClient.Timeout"/>을 무제한으로 설정한 기본 클라이언트를
    /// 생성합니다 — 벤더 SDK가 만드는 바닐라 <see cref="HttpClient"/>의 100초 기본값을 조용히
    /// 물려받지 않도록 하기 위함입니다.
    /// </remarks>
    public Func<HttpClient>? HttpClientFactory { get; set; }

    /// <summary>
    /// Extra request headers sent on every request — the uniform slot every IronHive provider config
    /// has; on this provider they are merged into the vendor <see cref="HttpOptions"/>' own
    /// <c>Headers</c>, and both may be set as long as they agree. A gateway's subscription key or
    /// routing header goes here.
    /// </summary>
    /// <remarks>
    /// The credential is not a header: <c>x-goog-api-key</c> and <c>Authorization</c> are refused here and
    /// belong to <see cref="ApiKey"/>. See <see cref="IronHive.Abstractions.Http.ProviderRequestHeaders"/>
    /// for the rules. The dictionary is empty by default (names compare case-insensitively), so
    /// <c>config.Headers["X"] = "v"</c> works without assigning one first.
    /// </remarks>
    public IDictionary<string, string>? Headers { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 모델(또는 모델 id 접두)별 능력 정책 덮어쓰기입니다. 내장 표(<see cref="GoogleAIModelCapabilities.BuiltIn"/>)보다
    /// 우선하며, 내장 표에 없는 새 모델을 코드 수정 없이 선언할 때 씁니다.
    /// </summary>
    public IDictionary<string, GoogleAIModelCapabilities>? ModelCapabilities { get; set; }

    /// <summary>
    /// API key 유무를 검증합니다.
    /// </summary>
    public bool Validate()
    {
        return ApiKeyResolver != null || !string.IsNullOrWhiteSpace(ApiKey);
    }
}
