namespace IronHive.Providers.Anthropic;

/// <summary>
/// Anthropic API 호출에 필요한 설정 정보를 나타냅니다.
/// </summary>
/// <remarks>
/// 인증 방식은 다음 두 가지 중 하나를 사용할 수 있습니다(둘 다 설정하면 생성 시 <see cref="ArgumentException"/>).
/// <list type="bullet">
/// <item>
/// <description>
/// <see cref="ApiKey"/>: 기본 인증 방식. HTTP 헤더 <c>Authorization: Bearer &lt;key&gt;</c> 로 전송됩니다(Anthropic SDK 13 부터 —
/// 그 전에는 <c>x-api-key</c>).
/// </description>
/// </item>
/// <item>
/// <description>
/// <see cref="AuthToken"/>: Bearer 토큰 방식. HTTP 헤더 
/// <c>Authorization: Bearer &lt;token&gt;</c> 로 전송됩니다.
/// </description>
/// </item>
/// </list>
/// 둘 다 비어 있으면 자격 없이 보냅니다 — 키를 받지 않는 서버를 위한 형태입니다. 환경 변수(<c>ANTHROPIC_API_KEY</c>,
/// <c>ANTHROPIC_AUTH_TOKEN</c>)나 이 컴퓨터의 Anthropic 프로필에서 키를 찾지 않습니다. 직접 넣은 <see cref="HttpClient"/> 는 자기 처리기로
/// 자격을 쓸 수 있으므로 헤더를 지우지 않고, SDK 가 쓴 자리 표시 값(<c>Bearer unresolved</c>)이 그 처리기에 닿습니다.
/// </remarks>
public class AnthropicConfig
{
    /// <summary>
    /// Anthropic API의 기본 URL입니다.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Anthropic API 인증에 사용되는 API Key입니다.
    /// </summary>
    /// <remarks>
    /// HTTP 요청 시 <c>Authorization: Bearer &lt;key&gt;</c> 헤더로 전송됩니다.
    /// <see cref="AuthToken"/>과 함께 설정할 수 없습니다. 둘 다 비어 있으면 자격 없이 보냅니다.
    /// </remarks>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Optional resolver called on every request for the API key — a key kept in a secret store and rotated or
    /// revoked there takes effect on the next call, without rebuilding the provider. A null or blank answer falls
    /// back to <see cref="ApiKey"/>. Cannot be combined with a consumer-supplied <see cref="HttpClient"/>: the key is written by a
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
    /// Anthropic API 인증에 사용되는 Bearer 토큰입니다.
    /// </summary>
    /// <remarks>
    /// HTTP 요청 시 <c>Authorization: Bearer &lt;token&gt;</c> 헤더에 포함되어 전송됩니다.
    /// <see cref="ApiKey"/>와 함께 설정할 수 없습니다. 둘 다 비어 있으면 자격 없이 보냅니다.
    /// </remarks>
    public string? AuthToken { get; set; }

    /// <summary>
    /// 추가적인 HTTP 요청 헤더를 설정할 수 있는 딕셔너리입니다. 기본값은 빈 딕셔너리이며 이름은 대소문자를 구분하지 않습니다.
    /// </summary>
    public IDictionary<string, string>? ExtraHeaders { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extra request headers sent on every request — the uniform slot every IronHive provider config
    /// has; on this provider it is the same set as <see cref="ExtraHeaders"/> (the vendor's own name),
    /// and both may be set as long as they agree. A gateway's subscription key or routing header goes here.
    /// The vendor SDK adds these after its own headers without replacing them, so a name the SDK sets
    /// itself (e.g. <c>User-Agent</c>) arrives with two values on this provider rather than yours alone.
    /// </summary>
    /// <remarks>
    /// The credential is not a header: <c>Authorization</c> and <c>x-api-key</c> are refused here and belong
    /// to <see cref="ApiKey"/> / <see cref="AuthToken"/>. See
    /// <see cref="IronHive.Abstractions.Http.ProviderRequestHeaders"/> for the rules. The dictionary is empty by
    /// default (names compare case-insensitively), so <c>config.Headers["X"] = "v"</c> works without assigning one first.
    /// </remarks>
    public IDictionary<string, string>? Headers { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// API 호출 실패 시 재시도할 최대 횟수입니다.
    /// </summary>
    public int? MaxRetries { get; set; }

    /// <summary>
    /// API 요청의 타임아웃 시간입니다.
    /// (Default: <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> — 무제한)
    /// </summary>
    /// <remarks>
    /// 기본값(무제한)일 때는 요청 타임아웃을 두지 않습니다. 대신 <see cref="ConnectTimeout"/>이 TCP
    /// 연결 수립을 제한하므로, 응답이 없는 호스트에서 무한정 멈추지는 않습니다.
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
    /// <see cref="HttpClient"/>를 직접 설정하면 이 값은 무시됩니다 — 연결 타임아웃은 그 클라이언트의
    /// 책임이 됩니다.
    /// </remarks>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 사용자 정의 <see cref="HttpClient"/>를 설정할 수 있습니다.
    /// </summary>
    /// <remarks>
    /// 지정하지 않으면 어댑터가 <see cref="ConnectTimeout"/>을 적용하고
    /// <see cref="System.Net.Http.HttpClient.Timeout"/>을 무제한으로 설정한 기본 클라이언트를
    /// 생성합니다 — 벤더 SDK가 만드는 바닐라 <see cref="HttpClient"/>의 100초 기본값을 조용히
    /// 물려받지 않도록 하기 위함입니다.
    /// </remarks>
    public HttpClient? HttpClient { get; set; }

    /// <summary>
    /// 모델(또는 모델 id 접두)별 능력 정책 덮어쓰기입니다. 내장 표(<see cref="AnthropicModelCapabilities.BuiltIn"/>)보다
    /// 우선하며, 내장 표에 없는 새 모델을 코드 수정 없이 선언할 때 씁니다. 모델 목록 API 가 모델마다 알려 주는 값으로 채우려면
    /// <see cref="AnthropicModelFinder.ListCapabilitiesAsync"/> 의 결과를 넘깁니다.
    /// </summary>
    /// <example>
    /// <code>
    /// ModelCapabilities = new Dictionary&lt;string, AnthropicModelCapabilities&gt;
    /// {
    ///     ["claude-fable-5-2"] = new() { SupportsForcedToolChoice = false },
    /// }
    /// </code>
    /// </example>
    public IDictionary<string, AnthropicModelCapabilities>? ModelCapabilities { get; set; }

    /// <summary>
    /// Prompt caching for every request (default <see cref="AnthropicPromptCaching.FiveMinutes"/>): automatic caching with
    /// the chosen lifetime, or <see cref="AnthropicPromptCaching.Off"/>. See <see cref="AnthropicPromptCaching"/> for what it
    /// costs and where it pays.
    /// </summary>
    public AnthropicPromptCaching PromptCaching { get; set; } = AnthropicPromptCaching.FiveMinutes;
    
    /// <summary>
    /// 설정 값의 유효성을 검증합니다.
    /// </summary>
    /// <returns>
    /// <see cref="ApiKey"/> 또는 <see cref="AuthToken"/> 중 
    /// 하나 이상이 유효한 값이면 <c>true</c>, 그렇지 않으면 <c>false</c>.
    /// </returns>
    public bool Validate()
    {
        return ApiKeyResolver != null
            || !string.IsNullOrWhiteSpace(ApiKey)
            || !string.IsNullOrWhiteSpace(AuthToken);
    }
}