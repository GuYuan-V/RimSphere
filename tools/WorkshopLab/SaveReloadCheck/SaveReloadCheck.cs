using RimWorld;
using Verse;

namespace LocalRegression;

// Static state must outlive the old Game. A new component is instantiated
// while Scribe reads the new Game, before the previous instance is collected.
[StaticConstructorOnStartup]
internal static class SaveReloadTrial
{
    private const string Name = "Local-Workshop-Control";
    private static readonly string Profile = Path.GetFullPath(GenFilePaths.SaveDataFolderPath);
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static Map? previous, reloaded;
    private static Snapshot? baseline;
    private static bool itemsMatched;
    private static int resumedAt;
    private static bool enabled;
    private static readonly string Samples = Path.Combine(Profile, "snapshots.tsv");

    static SaveReloadTrial()
    {
        string[] args = Environment.GetCommandLineArgs();
        var owner = new DirectoryInfo(Profile);
        if (owner.Name != "Owner" || owner.Parent is not { } run ||
            !run.Name.StartsWith("Probe-", StringComparison.Ordinal) || !run.Name.EndsWith("-Control", StringComparison.Ordinal) ||
            !args.Contains("-quicktest") || !args.Contains("-savedatafolder=" + Profile, Paths) ||
            args.Any(a => a.StartsWith("-CoopLab", StringComparison.OrdinalIgnoreCase)) ||
            !File.Exists(Path.Combine(Profile, "reload.request"))) return;
        try
        {
            if (!Paths.Equals(File.ReadAllText(Path.Combine(Profile, "reload.request")).Trim(), Profile) ||
                File.Exists(Samples) || File.Exists(Path.Combine(Profile, "reload.status")) ||
                (owner.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Control must use a fresh local profile.");
            Manifest();
            File.WriteAllText(Samples, "Stage\tMapId\tTile\tWidth\tHeight\tTick\tColonists\tPawnIds\tThings\tStacks\tUnits\n");
            enabled = true;
        }
        catch (Exception e) { Finish(false, e.ToString()); }
    }

    private static void Manifest()
    {
        var resolved = new List<string>();
        using (var output = new StreamWriter(Path.Combine(Profile, "loaded.tsv")))
        {
            output.WriteLine("PackageId\tFolder\tDefs\tThingDefs\tItemDefs\tAssemblies");
            foreach (var pack in LoadedModManager.RunningModsListForReading)
            {
                string key = pack.PackageId.ToLowerInvariant() + "\t" + pack.FolderName;
                resolved.Add(key);
                int defs = 0, things = 0, items = 0;
                foreach (var def in pack.AllDefs)
                {
                    defs++;
                    if (def is not ThingDef td) continue;
                    things++;
                    if (td.category == ThingCategory.Item) items++;
                }
                output.WriteLine($"{key}\t{defs}\t{things}\t{items}\t{pack.assemblies.loadedAssemblies.Count()}");
            }
        }
        string[] expected = File.ReadAllLines(Path.Combine(Profile, "expected.tsv")).Skip(1).ToArray();
        if (!resolved.SequenceEqual(expected, Paths) || resolved.Any(id => id.StartsWith("rimsphere.", StringComparison.OrdinalIgnoreCase)) ||
#if OBSERVER3
            !ModsConfig.IsActive("local.regression.savereloadcheck3") ||
            ModsConfig.IsActive("local.regression.savereloadcheck2") || ModsConfig.IsActive("local.regression.savereloadcheck") ||
#elif OBSERVER2
            !ModsConfig.IsActive("local.regression.savereloadcheck2") || ModsConfig.IsActive("local.regression.savereloadcheck") ||
#else
            !ModsConfig.IsActive("local.regression.savereloadcheck") ||
#endif
            ModsConfig.IsActive("local.regression.mapcheck"))
            throw new InvalidDataException("Active package order or physical folder mismatch. Compare loaded.tsv and expected.tsv.");
        Log.Message($"[SaveReloadCheck] verified packs={resolved.Count}");
#if OBSERVER2 || OBSERVER3
        // Observe the exact post-patch item set the generator enumerates.
        // Never initialize outcomes, invoke chemical effects or consume Rand.
        using var rows = new StreamWriter(Path.Combine(Profile, "workshop-drugs.tsv"));
        rows.WriteLine("PackageId\tFolder\tDefName\tChemical\tIngestible\tOutcomes\tCanBeAddicted");
        foreach (var def in DefDatabase<ThingDef>.AllDefsListForReading)
        {
            if (def.category != ThingCategory.Item || def.GetCompProperties<CompProperties_Drug>() is not { } drug) continue;
            var list = def.ingestible?.outcomeDoers;
            var state = list == null ? "MISSING" : list.Any(x => x == null) ? "NULL_ENTRY" : list.Count.ToString();
            rows.WriteLine($"{def.modContentPack?.PackageId}\t{def.modContentPack?.FolderName}\t{def.defName}\t{drug.chemical?.defName}\t{def.ingestible != null}\t{state}\t{drug.chemical?.canBeAddicted}");
            if (drug.chemical?.canBeAddicted == true && (state == "MISSING" || state == "NULL_ENTRY"))
                Log.Message($"[SaveReloadCheck] generation risk def={def.defName} folder={def.modContentPack?.FolderName} chemical={drug.chemical.defName} outcomes={state}");
        }
#endif
    }

    private sealed record Snapshot(int MapId, int Tile, IntVec3 Size, int Tick, string Pawns,
        int AllThings, int Stacks, long Units, string[] Inventory);

    private static Snapshot Observe(Map map, string stage)
    {
        int[] ids = map.mapPawns.FreeColonistsSpawned.Select(p => p.thingIDNumber).Order().ToArray();
        var all = map.listerThings.AllThings;
        var items = all.Where(t => t.Spawned && t.Map == map && t.def.category == ThingCategory.Item).ToArray();
        var inventory = items.GroupBy(i => i.def.defName).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}\t{g.Count()}\t{g.Sum(t => (long)t.stackCount)}").ToArray();
        File.WriteAllLines(Path.Combine(Profile, stage + "-items.tsv"), inventory.Prepend("DefName\tStacks\tUnits"));
        var s = new Snapshot(map.uniqueID, map.Tile.tileId, map.Size, Find.TickManager.TicksGame, string.Join(",", ids),
            all.Count, items.Length, items.Sum(t => (long)t.stackCount), inventory);
        File.AppendAllText(Samples, $"{stage}\t{s.MapId}\t{s.Tile}\t{s.Size.x}\t{s.Size.z}\t{s.Tick}\t{ids.Length}\t{s.Pawns}\t{s.AllThings}\t{s.Stacks}\t{s.Units}\n");
        Log.Message($"[SaveReloadCheck] {stage} home={s.MapId} colonists={ids.Length} things={s.AllThings} stacks={s.Stacks} units={s.Units} tick={s.Tick}");
        if (ids.Length == 0 || ids.Distinct().Count() != ids.Length || ids.Any(id => id <= 0) || all.Count == 0)
            throw new InvalidDataException("No healthy colonist roster or no map content.");
        return s;
    }

    private static string SavePath()
    {
        string dir = Path.Combine(Profile, "Saves");
        string path = Path.GetFullPath(GenFilePaths.FilePathForSavedGame(Name));
        if (!Paths.Equals(path, Path.Combine(dir, Name + ".rws")) ||
            !Paths.Equals(Path.GetFullPath(GenFilePaths.SaveDataFolderPath), Profile) ||
            (Directory.CreateDirectory(dir).Attributes & FileAttributes.ReparsePoint) != 0 ||
            (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            throw new IOException("Refusing a redirected save path.");
        return path;
    }

    internal static void Update()
    {
        if (!enabled || Current.ProgramState != ProgramState.Playing || LongEventHandler.AnyEventNowOrWaiting ||
            Find.CurrentMap is not { IsPlayerHome: true } home) return;
        try
        {
            if (previous == null)
            {
                if (home.mapPawns.FreeColonistsSpawnedCount == 0) return;
                string path = SavePath();
                if (File.Exists(path)) throw new IOException("Control never overwrites a save.");
                previous = home;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                baseline = Observe(home, "before");
                GameDataSaveLoader.SaveGame(Name);
                long bytes = new FileInfo(SavePath()).Length;
                if (bytes <= 0) throw new IOException("No save written.");
                Log.Message($"[SaveReloadCheck] saved bytes={bytes}");
                GameDataSaveLoader.CheckVersionAndLoadGame(Name);
                return;
            }
            if (ReferenceEquals(previous, home)) return;
            if (reloaded == null)
            {
                var s = Observe(home, "reloaded");
                if (s.MapId != baseline!.MapId || s.Tile != baseline.Tile || s.Size != baseline.Size ||
                    s.Pawns != baseline.Pawns || s.Tick < baseline.Tick)
                    throw new InvalidDataException("Reloaded home, tile, colonists or game time mismatch.");
                itemsMatched = baseline.Inventory.SequenceEqual(s.Inventory);
                reloaded = home;
                resumedAt = s.Tick;
            }
            if (!ReferenceEquals(home, reloaded)) throw new InvalidDataException("Map changed again during observation.");
            if (Find.TickManager.TicksGame - resumedAt < 120)
            {
#if OBSERVER3
                // Only in the isolated quicktest after the saved and reloaded snapshots.
                // A mod may open a pause-forcing intro letter without changing CurTimeSpeed.
                // Never accept a dialog choice or advance the clock artificially.
                foreach (var window in Find.WindowStack.Windows.Where(w => w.forcePause).ToArray())
                {
                    Log.Message($"[SaveReloadCheck] dismiss pausing {window.GetType().FullName} tick={Find.TickManager.TicksGame}");
                    Find.WindowStack.TryRemove(window, doCloseSound: false);
                }
#endif
                if (Find.TickManager.CurTimeSpeed != TimeSpeed.Normal) Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                return;
            }
            var advanced = Observe(home, "advanced");
            if (advanced.Pawns != baseline!.Pawns)
                throw new InvalidDataException("Colonist roster changed while advancing the test map.");
            Finish(itemsMatched, $"advanced={advanced.Tick - resumedAt} sameItemCounts={itemsMatched}");
        }
        catch (Exception e) { Finish(false, e.ToString()); }
    }

    private static void Finish(bool success, string detail)
    {
        enabled = false;
        string status = success ? "PASS" : "FAIL";
        Log.Message($"[SaveReloadCheck] {status} {detail}");
        File.WriteAllText(Path.Combine(Profile, "reload.status"), status + "\n" + detail + "\n");
        UnityEngine.Application.Quit();
    }
}

public sealed class SaveReloadCheck(Game game) : GameComponent
{
    public override void GameComponentUpdate()
    {
        if (ReferenceEquals(Current.Game, game)) SaveReloadTrial.Update();
    }
}
