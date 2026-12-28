#Requires -Version 7.3
param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')]
    [string]$Version = '0.1.3.1',
    [ValidateSet('win-x64', 'linux-x64')]
    [string[]]$Platform = @('win-x64', 'linux-x64'),
    [switch]$Gui,
    [string]$OutDir = (Join-Path $PSScriptRoot '../dist')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = if ($Gui) { Join-Path $PSScriptRoot '../tools/RimSphere.ServerGui/RimSphere.ServerGui.csproj' }
           else { Join-Path $PSScriptRoot 'Source/RimSphere.Server/RimSphere.Server.csproj' }
$kind = if ($Gui) { 'GUI' } else { 'CLI' }
$app = if ($Gui) { 'RimSphere.ServerGui' } else { 'RimSphere.Server' }
$packageRoot = if ($Gui) { 'RimSphere-Server-GUI' } else { 'RimSphere-Server' }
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
                        [System.Formats.Tar.TarEntryType]::RegularFile, "$packageRoot/$($file.Name)")
                    $entry.Mode = if ($file.Name -cin $app,'createdump','start-server.sh','rimsphere.sh') {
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
    $name = "RimSphere-Server-$kind-v$Version-$rid.$extension"
    $destination = Join-Path $output $name
    if (Test-Path -LiteralPath $destination) { throw "$destination already exists. Choose another -Version or -OutDir." }

    # Publish into a new tree. Never copy the installed mod or an operator's Server directory.
    $root = Join-Path $stage $rid
    $artifacts = Join-Path $root 'build'
    $parent = Join-Path $root 'archive'
    $folder = Join-Path $parent $packageRoot
    $extra = if ($Gui) { @("-p:GuiRid=$rid", "-p:GuiSelfContained=true") } else { @() }
    dotnet publish $project -c Release -r $rid --self-contained true --artifacts-path $artifacts -o $folder -p:DebugType=None -p:DebugSymbols=false --nologo @extra
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish $rid" }

    $runtime = Get-Content (Join-Path $folder "$app.runtimeconfig.json") -Raw | ConvertFrom-Json
    $versionNumber = ($runtime.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App').version
    $assets = Get-Content (Join-Path $artifacts "obj/$app/project.assets.json") -Raw | ConvertFrom-Json -AsHashtable
    $pack = $assets.packageFolders.Keys | ForEach-Object {
        Join-Path $_ "microsoft.netcore.app.runtime.$rid/$versionNumber"
    } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (!$pack) { throw "Cannot locate the $rid runtime notices" }
    foreach ($doc in 'LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') {
        Copy-Item -LiteralPath (Join-Path $pack $doc) -Destination $folder
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Server/README.md') -Destination $folder
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Server/DnsClient-LICENSE.txt') -Destination $folder
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Dedicated/server.example.json') -Destination $folder
    if (!$Gui) {
        $script = if ($windows) { 'start-server.cmd' } else { 'start-server.sh' }
        $eol = if ($windows) { "`r`n" } else { "`n" }
        $startup = Get-Content -LiteralPath (Join-Path $PSScriptRoot "Dedicated/$script") -Encoding utf8
        [IO.File]::WriteAllText((Join-Path $folder $script), ($startup -join $eol) + $eol)
        if (!$windows) {
            $manager = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../rimsphere.sh')).Replace("`r`n", "`n")
            [IO.File]::WriteAllText((Join-Path $folder 'rimsphere.sh'), $manager)
            [IO.File]::WriteAllText((Join-Path $folder 'VERSION'), "$Version`n")
        }
    }

    $packageFiles = Get-ChildItem -LiteralPath $folder -Force | Where-Object {
        !($Gui -and $windows -and $_.Name -in 'libHarfBuzzSharp.pdb','libSkiaSharp.pdb')
    }
    foreach ($file in $packageFiles) {
        if ($file.PSIsContainer -or $file.LinkType -or $file.Name -notmatch '^(?:[a-z0-9_.-]+\.(?:dll|so)|RimSphere\.Server(?:Gui)?(?:\.exe|\.(?:runtimeconfig|deps)\.json)?|createdump(?:\.exe)?|start-server\.(?:sh|cmd)|rimsphere\.sh|VERSION|README\.md|server\.example\.json|LICENSE\.TXT|DnsClient-LICENSE\.txt|THIRD-PARTY-NOTICES\.TXT)$' -or
            $file.Name -match 'Assembly-CSharp|UnityStubs|Harmony|steamworks|RimSphere\.(Tests|LocalProbe)|^RimSphere\.dll$') {
            throw "Unexpected package entry: $($file.Name)"
        }
    }
    $required = if ($windows) { "$app.exe",'e_sqlite3.dll','coreclr.dll' } else { $app,'libe_sqlite3.so','libcoreclr.so' }
    foreach ($file in $required + @("$app.dll",'RimSphere.Server.dll','RimSphere.Transport.dll','RimSphere.Protocol.dll','DnsClient.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $folder $file) -PathType Leaf)) { throw "Missing $file" }
    }
    $archive = Join-Path $root $name
    if ($windows) {
        $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($file in $packageFiles) {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $zip, $file.FullName, "$packageRoot/$($file.Name)") | Out-Null
            }
        } finally { $zip.Dispose() }
    } else {
        Write-LinuxServerArchive $folder $archive
    }
    [IO.File]::Copy($archive, $destination, $false)
    if (!$windows -and !$Gui) {
        $digest = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
        [IO.File]::WriteAllText("$destination.sha256", "$digest  $name`n")
        [IO.File]::WriteAllText((Join-Path $output 'rimsphere.sh'), $manager)
    }
    Get-FileHash -LiteralPath $destination -Algorithm SHA256
}
