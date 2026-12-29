# IronHive 와 Microsoft Agent Framework — 공급자 층의 동작 비교

같은 응답을 양쪽에 먹이고, 각자를 쓰는 앱이 무엇을 받는지 표로 냅니다. 결과와 읽는 법은 [docs/PROVIDERS.md](../../docs/PROVIDERS.md#microsoft-agent-framework-와-나란히) 에 있습니다. IronHive 의 패키지에는 들어가지 않습니다.

이 비교는 IronHive 를 만드는 쪽이 했습니다. Microsoft 와 제휴하거나 인증받은 것이 아닙니다. 틀린 칸을 찾으면 이슈로 알려 주십시오.

```powershell
pwsh comparisons/agent-framework/compare.ps1                        # .NET 10 SDK 와 PowerShell 7. 키는 필요 없습니다
dotnet comparisons/agent-framework/bin/maf-latest/Debug/net10.0/AgentFrameworkBench.dll --raw   # 칸마다 근거(요청 본문 · 내용의 형)
```

`Arm` 넷이 각자 복원합니다. 한쪽의 패키지 판이 다른 쪽을 바꾸지 않게 하려는 것입니다.

| Arm | 무엇 |
|---|---|
| `maf-latest` | Agent Framework 에이전트 + 최신 Microsoft.Extensions.AI 와 공급자 SDK. 표의 «Agent Framework» 열 |
| `ironhive` | IronHive 의 generator 를 직접, 같은 최신 공급자 SDK 로 |
| `together` | IronHive 의 `IChatClient` 위에서 도는 Agent Framework 에이전트 |
| `maf` | Agent Framework 의 패키지가 요구하는 판을 그대로 복원(Microsoft.Extensions.AI 11.0.1 · Anthropic 12.53.0) |

- **응답은 우리가 공급자의 형식에 맞춰 적은 것입니다**([Recordings.cs](Recordings.cs)). 실제 서버의 기록이 아닙니다.
- **다른 칸이 어느 패키지에서 오는지**도 잽니다([LayerWatch.cs](LayerWatch.cs)). 에이전트와 그 아래 `IChatClient` 사이에서, 에이전트가 받은 것을 그대로 건네는지 봅니다.
- **재지 않는 것**: 모델의 품질, 속도, 도구 고리, 세션, 워크플로, 호스팅.
