#Requires -Version 7.3
# Read module identifiers from PE metadata only. No third-party code is loaded.
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$files = ConvertFrom-Json -InputObject ([Console]::In.ReadToEnd())
foreach ($file in $files) {
    $stream = $reader = $null
    try {
        $stream = [IO.File]::Open($file, 'Open', 'Read', 'ReadWrite,Delete')
        $reader = [Reflection.PortableExecutable.PEReader]::new($stream)
        $meta = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
        $id = $meta.GetGuid($meta.GetModuleDefinition().Mvid)
        [Console]::WriteLine($id.ToString('N'))
    } catch {
        [Console]::WriteLine('-')
    } finally {
        if ($reader) { $reader.Dispose() }
        if ($stream) { $stream.Dispose() }
    }
}
