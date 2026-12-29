using System.Text;
using System.Text.Json;

// Prints one JSON object: { cells: { row: { vendor: cell } }, layers: the same shape }. compare.ps1 lays the arms side by side.
Console.OutputEncoding = new UTF8Encoding(false);
#if AGENT_FRAMEWORK
var probes = AgentFrameworkArm.Rows;
#else
var probes = IronHiveArm.Rows;
#endif
var raw = args.Contains("--raw");
var table = new Dictionary<string, Dictionary<string, string>>();
var layers = new Dictionary<string, Dictionary<string, string>>();
foreach (var (row, probe) in probes)
{
    table[row] = [];
    layers[row] = [];
    foreach (var vendor in Recordings.All)
    {
        try { table[row][vendor.Name] = await probe(vendor); }
        catch (Exception e) { table[row][vendor.Name] = $"PROBE FAILED {e.GetType().Name}: {e.Message}"; }
#if AGENT_FRAMEWORK
        layers[row][vendor.Name] = LayerWatch.Take();
#endif
        if (raw) Console.Error.WriteLine($"[{row}] [{vendor.Name}] {Evidence.Take()}");
    }
}
Console.WriteLine(JsonSerializer.Serialize(new { cells = table, layers }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

/// <summary>What a cell was read from, printed with --raw.</summary>
internal static class Evidence
{
    private static readonly StringBuilder Text = new();
    public static void Add(string line) => Text.Append("\n    ").Append(line);
    public static string Take() { var t = Text.ToString(); Text.Clear(); return t; }
}

internal static class Row
{
    public const string Stream = "스트림 = 한 번에 받은 답 (텍스트 · 종료 사유 · 사용량)";
    public const string ToolArguments = "도구 인자";
    public const string Schema = "출력 스키마를 싣는 자리";
    public const string JsonMode = "JSON 모드를 싣는 자리";
    public const string Stop = "중지 문자열";
    public const string Refusal = "모델의 거절";
    public const string Usage = "사용량 세부";
    public const string Reasoning = "추론을 받는 꼴";
    public const string Replay = "추론을 다음 요청에 되돌려 보냄";
    public const string ToolSignature = "도구 호출에 붙은 추론 서명";
    public const string TextSignature = "답의 글에 붙은 추론 서명";
    public const string Cut = "끝나지 않고 닫힌 스트림";

    /// <summary>The first field of <paramref name="candidates"/> every body carries.</summary>
    public static string? Field(IEnumerable<string> bodies, string[] candidates)
        => candidates.FirstOrDefault(c => bodies.All(b => b.Contains($"\"{c}\"", StringComparison.Ordinal)));

    public static string Replayed(string body)
        => body.Contains(Recordings.Signature, StringComparison.Ordinal) ? "서명과 함께"
            : body.Contains("Because.", StringComparison.Ordinal) ? "글만"
            : body.Contains("previous_response_id", StringComparison.Ordinal) ? "서버에 저장된 앞 응답을 id 로 가리킴" : "아니오";
}
