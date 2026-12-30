# Read IL metadata. No Workshop assembly is executed, imported or written.
param(
    [string]$Plan = (Join-Path $PSScriptRoot "../../obj/compat19/plan"),
    [string]$Cecil = (Join-Path $env:USERPROFILE ".nuget/packages/microsoft.net.illink.tasks/10.0.9/tools/net/Mono.Cecil.dll")
)
$ErrorActionPreference = 'Stop'
$metadata = Get-Content -LiteralPath "$Plan/manifest.json" -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
$root = [System.IO.Path]::GetFullPath((Get-Content -LiteralPath "$Plan/summary.json" -Raw -Encoding utf8 | ConvertFrom-Json).root)
Add-Type -Path $Cecil
if (-not ('WorkshopReadOnly' -as [type])) {
    Add-Type -ReferencedAssemblies @($Cecil,'netstandard.dll','System.Collections.dll','System.Linq.dll') -TypeDefinition @'
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Mono.Cecil;
public static class WorkshopReadOnly {
    public static IEnumerable<string> Scan(string path) {
        var lines = new HashSet<string>();
        try {
            using var asm = AssemblyDefinition.ReadAssembly(path, new ReaderParameters{ ReadSymbols=false, InMemory=true });
            var module = asm.MainModule;
            lines.Add("assembly\t" + asm.Name.Name + "\t" + string.Join(",",module.AssemblyReferences.Where(r =>
                r.Name == "Assembly-CSharp" || r.Name == "RimWorld" || r.Name == "mscorlib" || r.Name == "System.Runtime"
                || r.Name.StartsWith("UnityEngine.")).Select(r=>r.Name+"="+r.Version)));
            foreach (var type in module.GetTypes()) foreach (var method in type.Methods) {
                if (!method.HasBody) continue;
                var who = type.FullName + "::" + method.Name;
                foreach (var ins in method.Body.Instructions) {
                    if (ins.Operand is string literal) {
                        if (literal.IndexOf("Ludeon Studios", StringComparison.OrdinalIgnoreCase)>=0 ||
                            literal.IndexOf("locallow", StringComparison.OrdinalIgnoreCase)>=0)
                            lines.Add("official-path-literal\t"+who+"\tprofile");
                        if (literal.Contains("ModsConfig.xml", StringComparison.OrdinalIgnoreCase))
                            lines.Add("mods-config-literal\t"+who+"\tModsConfig.xml");
                        if (literal.Contains("-savedatafolder", StringComparison.OrdinalIgnoreCase))
                            lines.Add("save-override-literal\t"+who+"\tsavedatafolder");
                        if (literal.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
                            literal.Contains("http://", StringComparison.OrdinalIgnoreCase))
                            lines.Add("url-literal\t"+who+"\tURL");
                        continue;
                    }
                    if (!(ins.Operand is MethodReference called)) continue;
                    var target = called.DeclaringType.FullName;
                    var name = called.Name;
                    string category=null;
                    if (target == "System.Environment") {
                        if (name.Contains("CommandLine")) category = "args";
                        if (name=="GetFolderPath" || name.Contains("EnvironmentVariable")) category="special-folder";
                        if (name=="Exit" || name=="FailFast") category="exit";
                    } else if (target == "System.Diagnostics.Process" && name=="Start") category="start";
                    else if (target == "System.Diagnostics.ProcessStartInfo") category="process-options";
                    else if (target == "Verse.GenCommandLine") category="args";
                    else if (target == "Verse.GenFilePaths") category="game-profile";
                    else if (target == "UnityEngine.Application" && name.Contains("persistentDataPath")) category="unity-profile";
                    else if (target == "Verse.ModsConfig" && (name.StartsWith("Set") || name=="Save" || name=="Reset")) category="modlist-write";
                    else if ((target == "System.IO.File" || target == "System.IO.Directory") &&
                       (name.StartsWith("Write") || name.StartsWith("Append") || name=="Create" || name=="Move" ||
                        name=="Delete" || name=="Copy" || name=="Replace")) category="file-change";
                    else if ((target.StartsWith("System.Net.") || target.StartsWith("UnityEngine.Networking.")) &&
                       (name.Contains("Send") || name.Contains("Post") || name.Contains("Put") || name.Contains("Upload")
                        || name.Contains("GetRequestStream") || name.Contains("Connect"))) category="net-send";
                    else if (target == "System.Net.WebClient" || target == "System.Net.Http.HttpClient" ||
                             target == "System.Net.WebRequest" || target.StartsWith("UnityEngine.Networking.UnityWebRequest"))
                        category="net-api";
                    else if (target.StartsWith("Steamworks.") && (name.Contains("Subscribe") || name.Contains("Send") ||
                              name.Contains("Upload") || name.Contains("Publish"))) category="steam-change";
                    if (category != null) lines.Add(category+"\t"+who+"\t"+target+"::"+name);
                }
            }
        } catch(Exception e) {lines.Add("unreadable\t-\t"+e.GetType().Name);}
        return lines;
    }
}
'@
}
$output = Join-Path $Plan "metadata.tsv"
$writer = [System.IO.StreamWriter]::new($output, $false, [System.Text.UTF8Encoding]::new($true))
try {
    $writer.WriteLine("WorkshopId`tPackageId`tFile`tCategory`tMethod`tReference")
    foreach ($mod in $metadata.Values) {
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $dir = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($root, $mod.id))
        if (!$dir.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { continue }
        foreach ($folder in $mod.folders) {
            $asm = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($dir,$folder,'Assemblies'))
            if (!$asm.StartsWith($dir + '\', [StringComparison]::OrdinalIgnoreCase) -or ![System.IO.Directory]::Exists($asm)) {continue}
            foreach ($file in [System.IO.Directory]::EnumerateFiles($asm,'*.dll')) {
                if (!$seen.Add($file)) {continue}
                $rel = [System.IO.Path]::GetRelativePath($dir,$file)
                foreach ($line in [WorkshopReadOnly]::Scan($file)) {
                    $writer.WriteLine("$($mod.id)`t$($mod.package)`t$rel`t$line")
                }
            }
        }
    }
} finally {
    $writer.Dispose()
}
Write-Output $output
