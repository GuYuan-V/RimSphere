#Requires -Version 7.3
# A disposable quicktest with no RimSphere, probe, host, save import or network service.
param(
    [Parameter(Mandatory)][string]$Game,
    [Parameter(Mandatory)][string]$List,
    [Parameter(Mandatory)][string]$Out,
    [string]$PairRun, [string]$Results,
    [ValidateRange(10,3600)][int]$TimeoutSeconds=300,
    [ValidateRange(5,600)][int]$ObserveSeconds=35,
    [string]$Python=(Join-Path $env:USERPROFILE '.cache/codex-runtimes/codex-primary-runtime/dependencies/python/python.exe'),
    [switch]$ObserveMap, [switch]$PrepareOnly
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../LocalCoopLab/Profiles.ps1')
$Out=[IO.Path]::GetFullPath($Out)
$job = & (Join-Path $PSScriptRoot 'Control.ps1') -Game $Game -Out $Out -List $List -PairRun $PairRun -Results $Results -Python $Python -PrepareOnly -PassThru
$Game=$job.Game
$Run=$job.Run
$profile=Join-Path $Run 'Owner'
$xml=Join-Path $profile 'Config/ModsConfig.xml'
$doc=[xml][IO.File]::ReadAllText($xml)
$active=$doc.SelectSingleNode('/ModsConfigData/activeMods')
if ($active.li -contains 'local.regression.mapcheck' -or $active.li -match '^rimsphere\.') {
    throw '隔离建图清单中存在辅助或联机组件。'
}
if ($ObserveMap) {
    $node=$doc.CreateElement('li')
    $node.InnerText='local.regression.mapcheck'
    [void]$active.AppendChild($node)
    if ($active.li -contains 'ferny.loadthemlast') {
        foreach ($last in 'sk.noambient','vr.missilegirl') {
            $tail=$active.SelectSingleNode("li[text()='$last']")
            if ($tail) { [void]$active.AppendChild($tail) }
        }
    }
    $doc.Save($xml)
}
if ($PrepareOnly) {return}
foreach ($p in Get-Process -Name RimWorld -ErrorAction SilentlyContinue) {
    if (!$p.Path -or [IO.Path]::GetDirectoryName($p.Path) -eq $Game) {throw '指定测试目录已在使用中。'}
}
if ($ObserveMap) {
    if ((Split-Path -Leaf $Game) -notmatch '^RimSphere(?:QA|WS)-[0-9]+$') {throw '观察器只允许在隔离的 QA 或 WS 副本中部署。'}
    $target=Join-Path $Game 'Mods/LocalMapCheck'
    $source=Join-Path $PSScriptRoot 'MapCheck'
    $build=Join-Path $Run 'observer'
    & dotnet build (Join-Path $source 'MapCheck.csproj') -c Release --nologo -v:q "-p:RimWorldDir=$Game" "-p:BaseIntermediateOutputPath=$build/obj/" -o $build
    if ($LASTEXITCODE) {throw '建图观察器编译失败。'}
    foreach ($part in '','About','Assemblies') {
        $dir=Join-Path $target $part
        if ((Test-Path -LiteralPath $dir) -and (Get-Item -LiteralPath $dir).LinkType) {throw '拒绝向目录链接写入观察器。'}
        [void][IO.Directory]::CreateDirectory($dir)
    }
    foreach ($part in 'About/About.xml','Assemblies/Local.MapCheck.dll') {
        $src=if ($part.StartsWith('About')) { Join-Path $source 'About.xml' } else { Join-Path $build 'Local.MapCheck.dll' }
        $dest=Join-Path $target $part
        if (!(Test-Path -LiteralPath $dest)) { [IO.File]::Copy($src,$dest,$false) }
        if ((Get-FileHash -LiteralPath $src).Hash -ne (Get-FileHash -LiteralPath $dest).Hash) {throw "已有不同版本的观察器，未覆盖 $dest"}
    }
}
$proc=Start-LabGame -Game $Game -Profile $profile -Render -Quick -Hidden
$clock=[Diagnostics.Stopwatch]::StartNew()
$start=$null
$stop='process-exit'
try {
    while (!$proc.WaitForExit(1000)) {
        if ($clock.Elapsed.TotalSeconds -ge $TimeoutSeconds) { $stop='timeout'; break }
        if ($null -eq $start -and (Test-Path -LiteralPath "$profile/output.log") -and
            (Select-String -LiteralPath "$profile/output.log" -Pattern 'ERROR Exception from asynchronous event:|ERROR Critical error in root Start\(\)|Resetting mods config and trying again' -Quiet)) {
            # Keep a short tail for the full stack. The engine has fallen back
            # to the menu and will no longer run the in-game observer.
            $start=$clock.Elapsed.TotalSeconds
        }
        if ($null -eq $start -and (Test-Path -LiteralPath "$profile/output.log") -and
            (Select-String -LiteralPath "$profile/output.log" -Pattern 'Initializing new game with mods:' -SimpleMatch -Quiet)) {
            $start=$clock.Elapsed.TotalSeconds
        }
        if ($null -ne $start -and $clock.Elapsed.TotalSeconds - $start -ge $ObserveSeconds) {
            $stop='sample-end'; break
        }
    }
} finally {
    # Only this process, never the user's game or another lab.
    if (!$proc.HasExited -and $proc.Path -eq (Join-Path $Game 'RimWorld.exe')) {
        $proc.Kill()
        if (!$proc.WaitForExit(10000)) {throw '测试进程未退出。'}
    }
}
$proc.WaitForExit()
$opts=@('-X','utf8','-B',(Join-Path $PSScriptRoot 'play_control.py'),$Run,'--list',$job.List,'--exitcode',[string]$proc.ExitCode,'--stop',$stop)
if ($ObserveMap) { $opts+='--observer' }
if ($job.Pair) { $opts+=@('--pair',$job.Pair) }
& $job.Python @opts
$verification=$LASTEXITCODE
$summary=Get-Content -Raw -LiteralPath "$Run/play.json" | ConvertFrom-Json
[PSCustomObject]@{
    Run=$Run; List=$job.List; Pair=$job.Pair; ExitCode=$proc.ExitCode; Stop=$stop; Observer=[bool]$ObserveMap
    Status=$summary.status; Verification=$verification; Table=(Join-Path $Run 'paired.csv')
} | Export-Csv -LiteralPath "$Out/play-controls.csv" -Append
if ($verification) {throw "建图未通过或证据不足，请检查 $Run/play.json"}
