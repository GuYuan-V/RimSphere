#Requires -Version 7.3
param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')]
    [string]$Version = '6.10-dev',
    [ValidateSet('win-x64', 'linux-x64')]
    [string[]]$Platform = @('win-x64', 'linux-x64'),
    [string]$OutDir = (Join-Path $PSScriptRoot '../dist')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = Join-Path $PSScriptRoot 'Source/RimSphere.Server/RimSphere.Server.csproj'
$stage = Join-Path $PSScriptRoot "Source/RimSphere.Server/obj/packages/$([guid]::NewGuid().ToString('N'))"
$output = [IO.Path]::GetFullPath($OutDir, $PWD.Path)
[IO.Directory]::CreateDirectory($output) | Out-Null

function Write-LinuxServerArchive([string]$Folder, [string]$Archive) {
    # Explicit modes are essential when building a Linux server on Windows.
    $stream = [IO.File]::Open($Archive, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try {
        $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionLevel]::Optimal, $true)
        try {
            $tar = [System.Formats.Tar.TarWriter]::new($gzip, $true)
            try {
                foreach ($file in Get-ChildItem -LiteralPath $Folder -File | Sort-Object Name) {
                    $entry = [System.Formats.Tar.PaxTarEntry]::new(
                        [System.Formats.Tar.TarEntryType]::RegularFile, "RimSphere-Server/$($file.Name)")
                    $entry.Mode = if ($file.Name -cin 'RimSphere.Server','createdump','start-server.sh') {
                        [IO.UnixFileMode]493 # 0755
                    } else {
                        [IO.UnixFileMode]420 # 0644
                    }
                    $inputStream = $file.OpenRead()
                    try {
                        $entry.DataStream = $inputStream
                        $tar.WriteEntry($entry)
                    } finally { $inputStream.Dispose() }
                }
            } finally { $tar.Dispose() }
        } finally { $gzip.Dispose() }
    } finally { $stream.Dispose() }
}

foreach ($rid in $Platform) {
    $windows = $rid -eq 'win-x64'
    $extension = if ($windows) { 'zip' } else { 'tar.gz' }
    $name = "RimSphere-Server-v$Version-$rid.$extension"
    $destination = Join-Path $output $name
    if (Test-Path -LiteralPath $destination) { throw "$destination already exists. Choose another -Version or -OutDir." }

    # Publish into a new tree. Never copy the installed mod or an operator's Server directory.
    $root = Join-Path $stage $rid
    $artifacts = Join-Path $root 'build'
    $parent = Join-Path $root 'archive'
    $folder = Join-Path $parent 'RimSphere-Server'
    dotnet publish $project -c Release -r $rid --self-contained true --artifacts-path $artifacts -o $folder -p:DebugType=None -p:DebugSymbols=false --nologo
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish $rid" }

    $runtime = Get-Content (Join-Path $folder 'RimSphere.Server.runtimeconfig.json') -Raw | ConvertFrom-Json
    $versionNumber = ($runtime.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App').version
    $assets = Get-Content (Join-Path $artifacts 'obj/RimSphere.Server/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
    $pack = $assets.packageFolders.Keys | ForEach-Object {
        Join-Path $_ "microsoft.netcore.app.runtime.$rid/$versionNumber"
    } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (!$pack) { throw "Cannot locate the $rid runtime notices" }
    foreach ($doc in 'LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') {
        Copy-Item -LiteralPath (Join-Path $pack $doc) -Destination $folder
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Server/README.md') -Destination $folder
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Dedicated/server.example.json') -Destination $folder
    $script = if ($windows) { 'start-server.cmd' } else { 'start-server.sh' }
    $eol = if ($windows) { "`r`n" } else { "`n" }
    $startup = Get-Content -LiteralPath (Join-Path $PSScriptRoot "Dedicated/$script") -Encoding utf8
    [IO.File]::WriteAllText((Join-Path $folder $script), ($startup -join $eol) + $eol)

    foreach ($file in Get-ChildItem -LiteralPath $folder -Force) {
        if ($file.PSIsContainer -or $file.LinkType -or $file.Name -notmatch '^(?:[a-z0-9_.-]+\.(?:dll|so)|RimSphere\.Server(?:\.exe|\.(?:runtimeconfig|deps)\.json)?|createdump(?:\.exe)?|start-server\.(?:sh|cmd)|README\.md|server\.example\.json|LICENSE\.TXT|THIRD-PARTY-NOTICES\.TXT)$' -or
            $file.Name -match 'Assembly-CSharp|UnityStubs|Harmony|steamworks|RimSphere\.(Tests|LocalProbe)|^RimSphere\.dll$') {
            throw "Unexpected package entry: $($file.Name)"
        }
    }
    $required = if ($windows) { 'RimSphere.Server.exe','e_sqlite3.dll','coreclr.dll' } else { 'RimSphere.Server','libe_sqlite3.so','libcoreclr.so' }
    foreach ($file in $required + @('RimSphere.Server.dll','RimSphere.Transport.dll','RimSphere.Protocol.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $folder $file) -PathType Leaf)) { throw "Missing $file" }
    }
    $archive = Join-Path $root $name
    if ($windows) {
        [IO.Compression.ZipFile]::CreateFromDirectory($parent, $archive)
    } else {
        Write-LinuxServerArchive $folder $archive
    }
    [IO.File]::Copy($archive, $destination, $false)
    Get-FileHash -LiteralPath $destination -Algorithm SHA256
}
