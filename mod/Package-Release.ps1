#Requires -Version 7.0
param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._+-]*\z')]
    [string]$Version = '0.1.3.1',
    [string]$OutDir = (Join-Path $PSScriptRoot '../dist'),
    [switch]$Build
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Copy-Playable.ps1')

$output = [IO.Path]::GetFullPath($OutDir, $PWD.Path)
$zipPath = Join-Path $output "RimSphere_v$($Version)_RW1.7.zip"
if (Test-Path -LiteralPath $zipPath) { throw "$zipPath already exists. Choose another -Version or -OutDir." }

# By default package the exact build already tested by the caller.
if ($Build) {
    $solution = Join-Path $PSScriptRoot 'RimSphere.sln'
    dotnet build $solution -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed.' }
    dotnet test $solution -c Release --no-build --nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet test failed.' }
    dotnet publish (Join-Path $PSScriptRoot 'Source/RimSphere.Server') -c Release -o (Join-Path $PSScriptRoot 'Server') --nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
}

# Assemble the archive in memory. No staging tree is copied, reused or removed.
$files = @(Get-RimSpherePlayableFiles)
$buffer = [IO.MemoryStream]::new()
try {
    $zip = [IO.Compression.ZipArchive]::new($buffer, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($file in $files) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, (Join-Path $PSScriptRoot $file), "RimSphere/$file", [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $zip.Dispose() }

    [IO.Directory]::CreateDirectory($output) | Out-Null
    $stream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try { $buffer.WriteTo($stream) } finally { $stream.Dispose() }
} finally { $buffer.Dispose() }

Write-Host "[RimSphere] Created $zipPath ($($files.Count) runtime files)." -ForegroundColor Green
Get-FileHash -LiteralPath $zipPath -Algorithm SHA256
