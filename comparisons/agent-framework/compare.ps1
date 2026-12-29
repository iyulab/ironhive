# Builds and runs the arms, then writes the table: Agent Framework | IronHive | Agent Framework over IronHive.
# Vendors whose three cells are equal share a line. The last column names the package a differing Agent Framework cell comes from
# (LayerWatch.cs measures it). No network beyond the restore: the answers are written in Recordings.cs.
param(
    [string]$IronHiveVersion = '0.90.0',
    [string]$IronHiveFeed = '',      # a folder with an unpublished package
    [string]$OutFile = ''
)
$ErrorActionPreference = 'Stop'
$PSStyle.OutputRendering = 'PlainText'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$here = $PSScriptRoot
$results = 'maf', 'maf-latest', 'ironhive', 'together' | ForEach-Object -Parallel {
    $props = @("-p:Arm=$_", "-p:IronHiveVersion=$using:IronHiveVersion")
    if ($using:IronHiveFeed) { $props += "-p:IronHiveFeed=$using:IronHiveFeed" }
    $log = & dotnet build "$using:here/AgentFrameworkBench.csproj" --nologo -v q @props 2>&1
    if ($LASTEXITCODE -ne 0) { throw "build of arm '$_' failed:`n$($log -join "`n")" }
    $json = & dotnet "$using:here/bin/$_/Debug/net10.0/AgentFrameworkBench.dll"
    if ($LASTEXITCODE -ne 0) { throw "arm '$_' failed" }
    [pscustomobject]@{ Arm = $_; Out = ($json -join "`n" | ConvertFrom-Json -AsHashtable) }
} -ThrottleLimit 4
$arms = @{}
foreach ($r in $results) { $arms[$r.Arm] = $r.Out.cells }
$layers = ($results | Where-Object Arm -eq 'maf-latest').Out.layers
if ($arms.Count -ne 4) { throw "only $($arms.Count) of 4 arms answered" }
$failed = foreach ($a in $arms.Keys) { foreach ($row in $arms[$a].Keys) { foreach ($v in $arms[$a][$row].Keys) {
    if ($arms[$a][$row][$v] -like 'PROBE FAILED*') { "$a / $row / ${v}: $($arms[$a][$row][$v])" } } } }
if ($failed) { throw ($failed -join "`n") }

function Table([string[]]$columns, [string[]]$titles) {
    "| 동작 | 공급자 | $($titles -join ' | ') | 다른 칸을 만든 패키지 |"
    '|' + ('---|' * ($titles.Count + 3))
    foreach ($row in $arms[$columns[0]].Keys) {
        $groups = [ordered]@{}
        foreach ($v in $arms[$columns[0]][$row].Keys) {
            $key = ($columns | ForEach-Object { $arms[$_][$row][$v] }) -join ' | '
            $groups[$key] = @(@($groups[$key]) + $v | Where-Object { $_ })
        }
        foreach ($g in $groups.GetEnumerator()) {
            $who = @($g.Value).Count -eq 4 ? '넷 모두' : ($g.Value -replace ' \(.*\)$', '' -join ' · ')
            # The same finish reason is spelled `content_filter` by one side and `ContentFilter` by the other: not a difference.
            $first = @($g.Value)[0]
            $same = ($arms[$columns[0]][$row][$first] -replace '_', '') -eq ($arms[$columns[1]][$row][$first] -replace '_', '')
            $where = if ($same) { '—' } else {
                $names = @($g.Value | ForEach-Object { $layers[$row][$_] } | Select-Object -Unique)
                if ($names -contains '' -or $names -contains $null) { throw "no layer measured for '$row'" }
                $names -join ' · ' }
            "| $row | $who | $($g.Key) | $where |"
        }
    }
}
$out = Table @('maf-latest', 'ironhive', 'together') @('Agent Framework', 'IronHive', 'IronHive 위의 Agent Framework')
if ($OutFile) { $out | Set-Content -Path $OutFile -Encoding utf8NoBOM } else { $out }
'' ; 'Documented packages as restored (maf) against the newest vendor SDKs (maf-latest):'
foreach ($row in $arms['maf'].Keys) { foreach ($v in $arms['maf'][$row].Keys) {
    if ($arms['maf'][$row][$v] -ne $arms['maf-latest'][$row][$v]) { "- $row / ${v}: $($arms['maf'][$row][$v])  =>  $($arms['maf-latest'][$row][$v])" } } }
