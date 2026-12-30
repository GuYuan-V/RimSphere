#Requires -Version 7.3
param(
    [Parameter(Mandatory)][string]$Game,
    [Parameter(Mandatory)][string[]]$Lists,
    [Parameter(Mandatory)][string]$Out,
    [switch]$CheckWorkshopContent,
    [ValidateSet('Motion','Orders','Coop','Independent','Caravan')][string]$Scenario = 'Orders',
    [ValidateSet('weak','clean','slow')][string]$Network = 'clean'
)
$ErrorActionPreference = 'Stop'
$lab = Join-Path $env:LOCALAPPDATA 'RimSphere/CoopLab'
$Game = (Resolve-Path -LiteralPath $Game).Path
$sha = (Get-FileHash -LiteralPath "$Game/Mods/RimSphere/1.7/Assemblies/RimSphere.dll").Hash
[void][IO.Directory]::CreateDirectory($Out)
foreach ($list in $Lists) {
    if (Test-Path -LiteralPath "$Out/pause.flag") { break }
    $file = (Resolve-Path -LiteralPath $list).Path
    $tag = [IO.Path]::GetFileNameWithoutExtension($file) + '-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
    $log = Join-Path $Out "$tag.log"
    $options = @{ Game=$Game; WorkshopList=$file; Hidden=$true; Network=$Network }
    if ($CheckWorkshopContent) { $options.CheckWorkshopContent=$true }
    if ($Scenario -ne 'Motion') { $options['Check' + $(if ($Scenario -eq 'Coop') { 'FullOps' } else { $Scenario })] = $true }
    $status = 'PASS'
    $reason = ''
    Write-Host "Running $tag $Scenario"
    $start = Get-Date
    try {
        if ((Get-FileHash -LiteralPath "$Game/Mods/RimSphere/1.7/Assemblies/RimSphere.dll").Hash -ne $sha) { throw 'Build changed' }
        & (Join-Path $PSScriptRoot '../LocalCoopLab/Probe.ps1') @options *> $log
    } catch {
        $reason = $_.Exception.Message
        $status = 'FAIL'
        Add-Content -LiteralPath $log -Value "FAIL $reason"
    }
    $id = [regex]::Match([IO.File]::ReadAllText((Resolve-Path -LiteralPath $log).Path),'Probe-[0-9]{8}-[0-9]{6}-[0-9]{3}').Value
    $run = if ($id) { Join-Path $lab $id } else { '' }
    if (!$run) { throw "No game started. See $log" }
    if ($status -eq 'PASS' -and (Test-Path -LiteralPath "$run/review.txt")) { $status = 'REVIEW' }
    [pscustomobject]@{ Run=$run; List=$file; Scenario=$Scenario; Status=$status; Network=$Network; SHA256=$sha
        Seconds=[int]((Get-Date)-$start).TotalSeconds; Reason=$reason } | Export-Csv -LiteralPath "$Out/results.csv" -Append
    Write-Host "$tag $id $status"
    for ($i=0;$i -lt 30;$i++) {
        if (!(Get-Process -Name RimWorld -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq "$Game\RimWorld.exe" })) { break }
        Start-Sleep -Seconds 1
    }
    if ($i -eq 30) { throw "Isolated game has not exited. See $log" }
}
