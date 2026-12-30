#Requires -Version 7.3
# Isolated engine-only control. Do not load RimSphere or the automated probe.
param(
    [Parameter(Mandatory)][string]$Game,
    [Parameter(Mandatory)][string]$List,
    [Parameter(Mandatory)][string]$Out,
    [string]$PairRun,
    [string]$Results,
    [int]$TimeoutSeconds=900,
    [string]$Python=(Join-Path $env:USERPROFILE '.cache/codex-runtimes/codex-primary-runtime/dependencies/python/python.exe'),
    [switch]$PrepareOnly,
    [switch]$PassThru
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../LocalCoopLab/Profiles.ps1')
$Game = (Resolve-Path -LiteralPath $Game).Path
$List = (Resolve-Path -LiteralPath $List).Path
if ((Split-Path -Leaf $Game) -eq 'RimWorld' -or (Get-Item -LiteralPath $Game).LinkType -or
    (Get-Item -LiteralPath "$Game/Mods").LinkType -or !(Test-Path -LiteralPath "$Game/RimWorld.exe")) {
    throw '请用独立的游戏测试目录。'
}
if ($Results -and $PairRun) {throw '请单独使用 -PairRun 或 -Results。'}
if ($Results) {
    $entry = Import-Csv -LiteralPath $Results | Where-Object { [IO.Path]::GetFullPath($_.List) -eq $List } | Select-Object -Last 1
    if (!$entry -or !$entry.Run) { throw "在结果中找不到 $List" }
    $PairRun = $entry.Run
}
if ($PairRun) {
    $PairRun = (Resolve-Path -LiteralPath $PairRun).Path
    $a = @(Get-Content -LiteralPath $List | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $b = @(Get-Content -LiteralPath "$PairRun/workshop.txt" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ([string]::Join('|',$a) -ne [string]::Join('|',$b)) {throw '对照请求列表与原始记录不匹配。'}
}
if (!(Test-Path -LiteralPath $Python -PathType Leaf)) { $Python=(Get-Command python -CommandType Application | Select-Object -First 1).Source }
$Out = [IO.Path]::GetFullPath($Out)
[void][IO.Directory]::CreateDirectory($Out)
$tag = 'Probe-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '-' + [IO.Path]::GetFileNameWithoutExtension($List) + '-Control'
$Run = Join-Path $Out $tag
if (Test-Path -LiteralPath $Run) { throw '对照目录已存在。' }
$profile = New-LabProfile -Run $Run -Role Owner -AutoProbe -FullMods -WorkshopList $List
$xmlPath = Join-Path $profile 'Config/ModsConfig.xml'
$doc = [xml][IO.File]::ReadAllText($xmlPath)
$active = $doc.SelectSingleNode('/ModsConfigData/activeMods')
foreach ($node in @($active.SelectNodes('li'))) {
    if ($node.InnerText -in @('rimsphere.multiplayer','rimsphere.localprobe','rimsphere.example.buildingsetting','rimsphere.example.quicksync')) {
        [void]$active.RemoveChild($node)
    }
}
$doc.Save($xmlPath)
$expected = @(Get-Content -LiteralPath $List | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -notin @('rimsphere.example.buildingsetting','rimsphere.example.quicksync') })
if ($expected -contains 'ferny.loadthemlast') {
    foreach ($id in 'sk.noambient','vr.missilegirl') {
        if ($expected -contains $id) { $expected=@($expected | Where-Object {$_ -ne $id})+@($id) }
    }
}
$actual = @($active.SelectNodes('li') | ForEach-Object { $_.InnerText })
if ([string]::Join('|',$actual) -ne [string]::Join('|',$expected)) {throw '隔离对照清单生成错误。'}
if ($actual -contains 'woolstrand.realruins') {
    $rr = [xml][IO.File]::ReadAllText((Join-Path $profile 'Config/Mod_1552146295_RealRuins_Mod.xml'))
    $cfg = $rr.SettingsBlock.ModSettings
    if ($cfg.offlineMode -ne 'true' -or $cfg.allowUploads -ne 'false' -or $cfg.allowDownloads -ne 'false') {
        throw 'RealRuins 离线设置未生效。'
    }
}
Copy-Item -LiteralPath $List -Destination "$Run/workshop.txt"
Write-Host "Control directory $Run"
if ($PrepareOnly) {
    if ($PassThru) { [PSCustomObject]@{Run=$Run; Game=$Game; List=$List; Pair=$PairRun; Python=$Python} }
    return
}
foreach ($p in Get-Process -Name RimWorld -ErrorAction SilentlyContinue) {
    if (!$p.Path -or [IO.Path]::GetDirectoryName($p.Path) -eq $Game) {throw '指定测试游戏目录已在使用中。'}
}
# Match the rendered workshop pair. In headless mode the engine may fail to
# load DLC definitions and reset the active mod list to Core during recovery.
$proc = Start-LabGame -Game $Game -Profile $profile -Render -BootProbe -Hidden
if (!$proc.WaitForExit($TimeoutSeconds * 1000)) {
    # Only this command's disposable, isolated test process can be stopped.
    if (!$proc.HasExited -and $proc.Path -eq (Join-Path $Game 'RimWorld.exe')) {
        $proc.Kill()
        [void]$proc.WaitForExit(10000)
    }
    $code = -1
} else {
    $proc.WaitForExit()
    $code=$proc.ExitCode
}
$opts=@('-X','utf8','-B',(Join-Path $PSScriptRoot 'control.py'),$Run,'--list',$List,'--exitcode',[string]$code)
if ($PairRun) { $opts+=@('--pair',$PairRun) }
& $Python @opts
$result=$LASTEXITCODE
[PSCustomObject]@{
    Run=$Run; List=$List; Pair=$PairRun; ExitCode=$code; Verification=$result; Table=(Join-Path $Run 'paired.csv')
} | Export-Csv -LiteralPath "$Out/controls.csv" -NoTypeInformation -Append
if ($result) {throw "对照启动或证据异常。请检查 $Run/control.json"}
