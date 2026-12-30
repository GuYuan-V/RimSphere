using System.Security.Cryptography;
using System.Text;
using Verse;

namespace RimSphereLab;

[StaticConstructorOnStartup]
internal static class WorkshopStartup
{
    // Both machines have loaded Defs here. Later the owner's generated game
    // can inject work types while the joining peer is still in the main menu.
    static WorkshopStartup() => Trial.WriteWorkshopManifest();
}

internal static partial class Trial
{
    // Record what the engine resolved after loading, including the actual copy
    // of a duplicate package. Requested XML alone cannot prove this.
    internal static void WriteWorkshopManifest()
    {
        if (run.Length == 0 || !File.Exists(Path.Combine(run, "workshop.txt"))) return;
        var rows = new List<string> { "PackageId\tFolder\tDefs\tAssemblies\tFingerprint" };
        using var index = new StreamWriter(Path.Combine(folder, "workshop-defs.tsv"), false, new UTF8Encoding(false));
        foreach (var pack in LoadedModManager.RunningModsListForReading)
        {
            var assemblies = pack.assemblies.loadedAssemblies.Select(a => a.ManifestModule.ModuleVersionId.ToString("N"))
                .OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var defs = pack.AllDefs.Select(d => d.GetType().FullName + "/" + d.defName)
                .OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var bytes = Encoding.UTF8.GetBytes(string.Join("\n", assemblies.Concat(defs)));
            foreach (string def in defs) index.WriteLine(pack.PackageId + "\t" + def);
            rows.Add(string.Join("\t", pack.PackageId.ToLowerInvariant(), pack.FolderName, defs.Length, assemblies.Length,
                Convert.ToHexString(SHA256.HashData(bytes))));
        }
        File.WriteAllLines(Path.Combine(folder, "workshop.tsv"), rows, new UTF8Encoding(false));
        Log($"WORKSHOP_MANIFEST packs={rows.Count - 1}");
        // Vanilla walks every matching drug while creating a pawn (including
        // randomly generated book authors). Record incomplete patched defs
        // before map generation, even if the async generation job later aborts.
        using var drugs = new StreamWriter(Path.Combine(folder, "workshop-drugs.tsv"), false, new UTF8Encoding(false));
        drugs.WriteLine("PackageId\tFolder\tDefName\tChemical\tIngestible\tOutcomes");
        foreach (var def in DefDatabase<ThingDef>.AllDefsListForReading)
        {
            if (def.category != ThingCategory.Item || def.GetCompProperties<RimWorld.CompProperties_Drug>() is not { } drug) continue;
            var outcomes = def.ingestible?.outcomeDoers;
            var state = outcomes == null ? "MISSING" : outcomes.Any(d => d == null) ? "NULL_ENTRY" : outcomes.Count.ToString();
            drugs.WriteLine($"{def.modContentPack?.PackageId}\t{def.modContentPack?.FolderName}\t{def.defName}\t{drug.chemical?.defName}\t{def.ingestible != null}\t{state}");
        }
    }
}
