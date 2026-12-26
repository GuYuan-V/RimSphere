#Requires -Version 7.0
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$RimWorldDir = 'D:\SteamLibrary\steamapps\common\RimWorld',
    [ValidatePattern('^[\p{L}\p{N}_-][\p{L}\p{N} ._-]*(?<![ .])\z')]
    [string]$ModFolderName = 'RimSphere'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Copy-Playable.ps1')

$root = [IO.Path]::GetFullPath($RimWorldDir, $PWD.Path)
if (![IO.Directory]::Exists($root)) { throw "Missing RimWorld folder: $root" }
$target = Join-Path $root "Mods/$ModFolderName"

# Validate the complete manifest and every existing destination before writing.
$files = @(Get-RimSpherePlayableFiles)
foreach ($file in $files) {
    Assert-RimSphereFilePath -Root $root -Relative "Mods/$ModFolderName/$file" -Destination
}
$metadata = Join-Path $target 'About/About.xml'
if (Test-Path -LiteralPath $metadata) {
    $about = [xml][IO.File]::ReadAllText($metadata)
    if ($about.ModMetaData.packageId -ne 'rimsphere.multiplayer') {
        throw "Another mod already occupies $target"
    }
}

if ($PSCmdlet.ShouldProcess($target, "Install $($files.Count) RimSphere runtime files")) {
    foreach ($file in $files) {
        $destination = Join-Path $target $file
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        [IO.File]::Copy((Join-Path $PSScriptRoot $file), $destination, $true)
    }
    Write-Host "[RimSphere] Installed to $target. Existing player and server data were left in place." -ForegroundColor Green
}
