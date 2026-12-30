#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Game,
    [string[]]$Only,
    [string]$DailyList,
    [switch]$List
)

# Every pass is the result of the scenario assertions in Probe.ps1 and the
# game runtime log scan. A selected subset must never look like the full suite.
$ErrorActionPreference = 'Stop'
$cases = [ordered]@{
    Single = 'Single Expansions'
    SingleDaily = 'Single FullMods'
    Independent = 'CheckIndependent'
    IndependentDaily = 'CheckIndependent FullMods'
    Coop = 'CheckFullOps Expansions'
    CoopDaily = 'CheckFullOps FullMods'
    Orders = 'CheckOrders'
    OrdersDaily = 'CheckOrders FullMods'
    Mismatch = 'CheckModMismatch'
    AmmoMismatch = 'CheckAmmoMismatch'
    Alerts = 'CheckAlerts FullMods'
    Forecast = 'CheckForecast FullMods'
    Caravan = 'CheckCaravan Gap'
    CaravanDaily = 'CheckCaravan FullMods Gap'
    LiveCaravan = 'CheckLiveCaravan Expansions Gap'
    Exchange = 'CheckExchange Gap'
    Pods = 'CheckPods Gap'
    Letters = 'CheckLetters Gap'
    Cargo = 'CheckCargo'
    Session = 'CheckSession Gap'
    Motion = 'Gap'
}
foreach ($name in $Only) {
    if (!$cases.Contains($name)) { throw "不存在的测试 $name" }
}
if ($List) { $cases.GetEnumerator() | Format-Table -AutoSize; return }
$Game = (Resolve-Path -LiteralPath $Game).Path
$client = Join-Path $Game 'Mods/RimSphere/1.7/Assemblies/RimSphere.dll'
$hash = (Get-FileHash -LiteralPath $client).Hash
$components = [ordered]@{}
foreach ($assembly in 'RimSphere.Compat.Api.dll','RimSphere.Protocol.dll','RimSphere.Transport.dll') {
    $file = Join-Path (Split-Path $client) $assembly
    $components[$file] = (Get-FileHash -LiteralPath $file).Hash
}
$probeDll = Join-Path $Game 'Mods/RimSphereLocalProbe/Assemblies/RimSphere.LocalProbe.dll'
$version = [Reflection.AssemblyName]::GetAssemblyName($client).Version.ToString()
$report = Join-Path $env:LOCALAPPDATA ("RimSphere/CoopLab/Suite-" + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
[void][IO.Directory]::CreateDirectory($report)
Write-Host "本轮记录 $report"
$results = foreach ($item in $cases.GetEnumerator()) {
    $name = $item.Key
    if ($Only -and $Only -notcontains $name) { continue }
    $options = @{ Game = $Game; Hidden = $true }
    foreach ($flag in $item.Value.Split(' ')) { $options[$flag] = $true }
    if ($DailyList -and $options.FullMods) { $options.DailyList = $DailyList }
    if (!$options.Single) { $options.Network = 'weak' }
    $start = Get-Date
    $file = Join-Path $report "$name.log"
    $reason = ''
    $runName = $probeHash = ''
    $skips = 0
    Write-Host "开始 $name"
    try {
        if ((Get-FileHash -LiteralPath $client).Hash -ne $hash) { throw '测试期间客户端已变化。' }
        & (Join-Path $PSScriptRoot 'Probe.ps1') @options *> $file
        if ((Get-FileHash -LiteralPath $client).Hash -ne $hash) { throw '测试期间客户端已变化。' }
        foreach ($entry in $components.GetEnumerator()) {
            if ((Get-FileHash -LiteralPath $entry.Key).Hash -ne $entry.Value) { throw '测试期间配套程序集已变化。' }
        }
    } catch {
        $reason = $_.Exception.Message
        Add-Content -LiteralPath $file -Value "FAIL $reason"
    }
    try {
        # Do not infer the trial from the newest directory. Another isolated
        # game installation may be running a suite at the same time.
        $runs = @([regex]::Matches([IO.File]::ReadAllText($file),'Probe-\d{8}-\d{6}-\d{3}') |
            ForEach-Object Value | Sort-Object -Unique)
        if ($runs.Count -ne 1) { throw '无法唯一确定本场实机日志目录。' }
        $runName = $runs[0]
        $root = Join-Path (Split-Path $report) $runName
        $probeHash = (Get-FileHash -LiteralPath $probeDll).Hash
        $sides = if ($options.Single) { 'Owner' } else { 'Owner','Friend' }
        foreach ($side in $sides) {
            $log = [IO.File]::ReadAllText((Join-Path $root "$side/localprobe.log"))
            $skips += [regex]::Matches($log,'\b(SINGLE SKIP|NATIVE_TAB_SKIP)\b').Count
            if ($log -match '\b(LAB_FAIL|SINGLE FAIL|SINGLE_EXCEPTION)\b') { throw "$side 存在探针失败记录。" }
            if ($side -eq 'Owner' -and !$options.Single) {
                if ($log -notmatch '\bexit reason=friend finished moves=') { throw '房主未等到队友完成。' }
            } elseif ($log -notmatch '\bexit reason=completed moves=' -or $log -notmatch '\bLAB_PASS\b') {
                throw "$side 缺少场景完成记录。"
            }
        }
    } catch {
        if (!$reason) {
            $reason = $_.Exception.Message
            Add-Content -LiteralPath $file -Value "FAIL $reason"
        }
    }
    $result = [pscustomobject]@{
        Case = $name; Passed = !$reason; Seconds = [int]((Get-Date) - $start).TotalSeconds
        Options = $item.Value; ClientSha256 = $hash; Reason = $reason
        Run = $runName; ProbeSha256 = $probeHash; ClientVersion = $version; Skipped = $skips
        ApiSha256 = @($components.Values)[0]; ProtocolSha256 = @($components.Values)[1]; TransportSha256 = @($components.Values)[2]
    }
    $result | Export-Csv -Path "$report/results.csv" -Append -Encoding utf8BOM
    Write-Host "$name $($result.Passed) $reason"
    $result
    # A failing probe requests shutdown through its stop flag. Do not kill or
    # attach to another player's running game if a process needs time to exit.
    for ($i = 0; $i -lt 30; $i++) {
        if (!(Get-Process -Name RimWorld -ErrorAction SilentlyContinue | Where-Object {
            $_.Path -and [IO.Path]::GetDirectoryName($_.Path) -eq $Game
        })) { break }
        Start-Sleep -Seconds 1
    }
}
$bad = @($results | Where-Object { !$_.Passed })
Write-Host "已跑 $(@($results).Count) / $($cases.Count)，其中失败 $($bad.Count)"
if ($bad.Count) { throw "未通过 $($bad.Case -join ', ')，见 $report" }
