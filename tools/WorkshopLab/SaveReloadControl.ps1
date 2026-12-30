#Requires -Version 7.3
# Single-game Workshop control without RimSphere or its probe. -PrepareOnly
# writes and builds under obj/compat19 and never installs or launches anything.
param(
    [string]$Game='D:\SteamLibrary\steamapps\common\RimSphereWS-20261229',
    [string]$List=(Join-Path $PSScriptRoot '../../obj/compat19/plan/recover/combined3/manual/profiles/prepatcher.txt'),
    [string]$Out=(Join-Path $PSScriptRoot '../../obj/compat19/reload-controls'),
    [ValidateRange(1,5000)][int]$WorkshopCount=1162,
    [ValidateRange(60,7200)][int]$TimeoutSeconds=1500,
    [string]$PairRun,
    [switch]$PrepareOnly
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../LocalCoopLab/Profiles.ps1')
$Game=(Resolve-Path -LiteralPath $Game).Path
$List=(Resolve-Path -LiteralPath $List).Path
$Out=[IO.Path]::GetFullPath($Out)
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../obj/compat19'))
$observerId='local.regression.savereloadcheck3'
$observerDir='LocalSaveReloadCheck3'
$source=Join-Path $PSScriptRoot 'SaveReloadCheck'

function Assert-ControlDirectory([string]$Path) {
    if ((Test-Path -LiteralPath $Path) -and
        (!(Test-Path -LiteralPath $Path -PathType Container) -or
         ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw "拒绝使用目录链接或非目录路径 $Path"
    }
}
if ((Split-Path -Leaf $Game) -notmatch '^RimSphere(?:WS|QA)-[0-9]+$') {throw '只能使用独立 WS / QA 副本。'}
foreach ($dir in $Game,"$Game/Mods") { Assert-ControlDirectory $dir }
if (!$Out.StartsWith($root + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
    throw '对照输出必须位于项目 obj/compat19 的子目录。'
}
for ($dir=$Out; $dir.Length -ge $root.Length; $dir=Split-Path -Parent $dir) { Assert-ControlDirectory $dir }

# The pack identity and its physical directory are distinct. Resolve duplicate
# package IDs by checking the actual numeric workshop folder selected at boot.
$manifest=Get-Content -Raw -LiteralPath ([IO.Path]::ChangeExtension($List,'.json')) | ConvertFrom-Json -AsHashtable
$folders=$manifest.workshop
$folderIds=@(Get-Content -LiteralPath ([IO.Path]::ChangeExtension($List,'.ids')) | Where-Object { $_ })
$ids=@(Get-Content -LiteralPath $List|ForEach-Object {$_.Trim().ToLowerInvariant()}|Where-Object { $_ })
$official=@{'ludeon.rimworld'='Core'}
foreach ($dlc in 'Royalty','Ideology','Biotech','Anomaly','Odyssey') { $official["ludeon.rimworld.$dlc"]=$dlc }
$workshopIds=@($ids | Where-Object {!$official.ContainsKey($_)})
$orderedFolders=@($workshopIds| ForEach-Object { [string]$folders[$_] })
if ($folders.Count -ne $WorkshopCount -or $workshopIds.Count -ne $WorkshopCount -or
    ($orderedFolders -join '|') -cne ($folderIds -join '|') -or
    @($folderIds | Sort-Object -Unique).Count -ne $WorkshopCount -or
    $folderIds -match '[^0-9]' -or $ids -match '^(rimsphere\.|local\.regression\.)' -or
    $ids -contains 'ferny.modconfigs' -or $ids -contains '3256902751') {
    throw '包名、目录号、数量或隔离条件不符，请核对 .txt / .json / .ids。'
}
if ($PairRun) { $PairRun=(Resolve-Path -LiteralPath $PairRun).Path }
$job=& (Join-Path $PSScriptRoot 'Control.ps1') -Game $Game -List $List -Out $Out -PairRun $PairRun -PrepareOnly -PassThru 6>$null
$run=$job.Run
$profile=Join-Path $run 'Owner'
Write-Host "隔离存读档对照 $run"
$xml=Join-Path $profile 'Config/ModsConfig.xml'
$doc=[xml][IO.File]::ReadAllText($xml)
$active=$doc.SelectSingleNode('/ModsConfigData/activeMods')
$entry=$doc.CreateElement('li')
$entry.InnerText=$observerId
[void]$active.AppendChild($entry)
if ($ids -contains 'ferny.loadthemlast') {
    foreach ($id in 'sk.noambient','vr.missilegirl') {
        $last=$active.SelectSingleNode("li[text()='$id']")
        if ($last) { [void]$active.AppendChild($last) }
    }
}
$doc.Save($xml)
$expected=@($active.SelectNodes('li')|ForEach-Object {$_.InnerText})
if ($expected.Count -ne $ids.Count+1 -or $expected -match '^rimsphere\.') {throw '隔离对照意外加载了项目组件。'}
if ($PairRun) {
    $pair=@(Import-Csv -LiteralPath "$PairRun/Owner/workshop.tsv" -Delimiter "`t" | Where-Object {$_.PackageId -notmatch '^rimsphere\.'})
    if (($pair.PackageId -join '|') -ne (($expected | Where-Object { $_ -ne $observerId }) -join '|')) {
        throw '参照实机与本次对照的加载顺序不同。'
    }
}
$keys=foreach ($id in $expected) {
    $folder=if ($id -eq $observerId) {$observerDir} elseif ($official.ContainsKey($id)) {$official[$id]} else {$folders[$id]}
    "$id`t$folder"
}
if ($PairRun) {
    $refKeys=@($pair|ForEach-Object {"$($_.PackageId)`t$($_.Folder)"})
    if (($refKeys -join '|') -ne (($keys | Where-Object { $_ -notlike "$observerId`t*" }) -join '|')) {
        throw '参照实机与本次对照有工坊目录差异。'
    }
}
@("PackageId`tFolder") + $keys | Set-Content -LiteralPath "$profile/expected.tsv" -Encoding utf8NoBOM
Set-Content -LiteralPath "$profile/reload.request" -Value $profile -Encoding utf8NoBOM
$build=Join-Path $run 'observer'
& dotnet build "$source/SaveReloadCheck.csproj" -c Release --nologo -v:q "-p:RimWorldDir=$Game" "-p:ObserverVersion=3" `
    "-p:BaseIntermediateOutputPath=$build/obj/" "-p:MSBuildProjectExtensionsPath=$build/obj/" -o "$build/bin" | Out-Host
if ($LASTEXITCODE) {throw '独立观察器编译失败。'}
$target=Join-Path $Game "Mods/$observerDir"
$files=@{'About/About.xml'="$source/About3.xml"; 'Assemblies/Local.SaveReloadCheck3.dll'="$build/bin/Local.SaveReloadCheck3.dll"}
foreach ($dir in $target,"$target/About","$target/Assemblies") { Assert-ControlDirectory $dir }
foreach ($part in $files.Keys) {
    $dest=Join-Path $target $part
    if (Test-Path -LiteralPath $dest) {
        if (((Get-Item -LiteralPath $dest -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-FileHash -LiteralPath $dest).Hash -ne (Get-FileHash -LiteralPath $files[$part]).Hash) {
            throw "已有不同版本的观察器，未覆盖 $dest"
        }
    }
}
if ($PrepareOnly) {
    [PSCustomObject]@{Run=$run;Workshop=$WorkshopCount;Packs=$keys.Count;Pair=$PairRun;Mode='prepared-only';Timeout=$TimeoutSeconds}
    return
}
foreach ($process in Get-Process -Name RimWorld -ErrorAction SilentlyContinue) {
    if (!$process.Path -or [IO.Path]::GetDirectoryName($process.Path) -eq $Game) {throw '指定测试游戏正在运行。'}
}
foreach ($part in $files.Keys) {
    $dest=Join-Path $target $part
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $dest))
    if (!(Test-Path -LiteralPath $dest)) { [IO.File]::Copy($files[$part],$dest,$false) }
    if ((Get-FileHash -LiteralPath $dest).Hash -ne (Get-FileHash -LiteralPath $files[$part]).Hash) {
        throw "观察器校验失败 $dest"
    }
}
$proc=Start-LabGame -Game $Game -Profile $profile -Quick -Render -Hidden
$stop='exit'
try {
    if (!$proc.WaitForExit($TimeoutSeconds * 1000)) { $stop='timeout' }
} finally {
    if (!$proc.HasExited -and $proc.Path -eq (Join-Path $Game 'RimWorld.exe')) {
        $proc.Kill()
        if (!$proc.WaitForExit(10000)) {throw '测试游戏未能及时退出。'}
    }
}
$proc.WaitForExit()
& (Join-Path $PSScriptRoot 'ReviewSaveReload.ps1') -Run $run -PairRun $PairRun -Stop $stop -ExitCode $proc.ExitCode
