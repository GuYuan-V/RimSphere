# Runtime manifest shared by local installs and player archives. Never enumerate
# Server/ recursively: it may also contain a live database, operator settings and logs.
function Get-RimSpherePlayableFiles {
    $files = @(
        'LoadFolders.xml'
        'About/About.xml'
        'About/Preview.png'
        'Common/Defs/RimSphere_Defs.xml'
        'Common/Languages/ChineseSimplified (简体中文)/Keyed/RimSphere.xml'
        'Common/Languages/English/Keyed/RimSphere.xml'
        'Common/Languages/ChineseSimplified (简体中文)/DefInjected/MainButtonDef/RimSphere.xml'
        'Common/Languages/ChineseSimplified (简体中文)/DefInjected/WorldObjectDef/RimSphere.xml'
        'Common/Languages/ChineseTraditional (繁體中文)/DefInjected/MainButtonDef/RimSphere.xml'
        'Common/Languages/ChineseTraditional (繁體中文)/DefInjected/WorldObjectDef/RimSphere.xml'
        'Common/Languages/ChineseTraditional (繁體中文)/Keyed/RimSphere.xml'
        'Common/Textures/UI/Buttons/RimSphereIcon.png'
        '1.7/Assemblies/RimSphere.dll'
        '1.7/Assemblies/RimSphere.deps.json'
        '1.7/Assemblies/RimSphere.Compat.Api.dll'
        '1.7/Assemblies/RimSphere.Protocol.dll'
        '1.7/Assemblies/RimSphere.Transport.dll'
        '1.7/Assemblies/DnsClient.dll'
        '1.7/Patches/RimSphere_Anty.xml'
        '1.7/Patches/RimSphere_OARatkin.xml'
        'Server/README.md'
        'Server/DnsClient.dll'
        'Server/DnsClient-LICENSE.txt'
        'Server/Microsoft.Data.Sqlite.dll'
        'Server/RimSphere.Protocol.dll'
        'Server/RimSphere.Server.deps.json'
        'Server/RimSphere.Server.dll'
        'Server/RimSphere.Server.exe'
        'Server/RimSphere.Server.runtimeconfig.json'
        'Server/RimSphere.Transport.dll'
        'Server/SQLitePCLRaw.batteries_v2.dll'
        'Server/SQLitePCLRaw.core.dll'
        'Server/SQLitePCLRaw.provider.e_sqlite3.dll'
        'Server/runtimes/browser-wasm/nativeassets/net9.0/e_sqlite3.a'
        foreach ($arch in 'arm64','x64','x86') {
            "Server/runtimes/win-$arch/native/e_sqlite3.dll"
        }
        foreach ($rid in 'maccatalyst-arm64','maccatalyst-x64','osx-arm64','osx-x64') {
            "Server/runtimes/$rid/native/libe_sqlite3.dylib"
        }
        foreach ($arch in 'arm','arm64','armel','mips64','musl-arm','musl-arm64','musl-riscv64',
            'musl-s390x','musl-x64','ppc64le','riscv64','s390x','x64','x86') {
            "Server/runtimes/linux-$arch/native/libe_sqlite3.so"
        }
    )
    foreach ($file in $files) {
        Assert-RimSphereFilePath -Root $PSScriptRoot -Relative $file
    }
    return $files
}

# Reject links anywhere below the source or installation root. A linked parent
# could otherwise direct a write outside Mods or pull unrelated content into a zip.
function Assert-RimSphereFilePath([string]$Root, [string]$Relative, [switch]$Destination) {
    $path = $Root
    $parts = $Relative.Split('/')
    for ($i = 0; $i -lt $parts.Count; $i++) {
        $path = Join-Path $path $parts[$i]
        if (!(Test-Path -LiteralPath $path)) {
            if ($Destination) { return }
            throw "Missing playable file: $Relative. Build the mod and publish the server first."
        }
        $item = Get-Item -LiteralPath $path -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ($Destination -and $item.LinkType -eq 'HardLink')) {
            throw "Refusing to follow a link: $path"
        }
        $leaf = $i -eq $parts.Count - 1
        if ($leaf -eq $item.PSIsContainer) { throw "Unexpected file or folder: $path" }
        if ($leaf -and !$Destination -and $item.Length -eq 0) { throw "Empty playable file: $path" }
    }
}
