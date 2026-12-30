using RimWorld;
using System.Text;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private const string GroundReport = "workshop-ground.tsv";
    private const string GroundColumns = "PackageId\tFolder\tDefName\tHostId\tX\tZ\tCount\tStuff\tQuality\tHitPoints\tForbidden\tRuntimeType";
    private const string GroundHeader = GroundColumns + "\tResult\tEvidence";
    private static bool WorkshopGroundRequested => checkOrders &&
        File.Exists(Path.Combine(run, "workshop.txt")) && File.Exists(Path.Combine(run, "request-content.flag"));

    private static string GroundText(string value) => value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    // Read the real Thing on each side. Never construct an expectation from
    // ReplicaItems or apply a deserialized test object to the guest map.
    private static string[] GroundFields(Thing t, int hostId) =>
    [
        t.def.modContentPack.PackageId.ToLowerInvariant(), t.def.modContentPack.FolderName, t.def.defName,
        hostId.ToString(), t.Position.x.ToString(), t.Position.z.ToString(), t.stackCount.ToString(),
        t.Stuff?.defName ?? "", t.TryGetComp<CompQuality>()?.Quality.ToString() ?? "",
        t.def.useHitPoints ? t.HitPoints.ToString() : "",
        t.TryGetComp<CompForbiddable>()?.Forbidden.ToString() ?? "", t.GetType().FullName ?? ""
    ];

    private static string? GroundSkip(ThingDef def)
    {
        if (!def.EverHaulable || def.IsBlueprint || def.IsFrame || def.size.x != 1 || def.size.z != 1 ||
            def.stackLimit < 1 || def.passability != Traversability.Standable) return "not a standable 1x1 stack";
        if (!ReferenceEquals(def, DefDatabase<ThingDef>.GetNamedSilentFail(def.defName))) return "shadowed definition";
        var type = def.thingClass;
        // Some mods declare explosive traps as Items. A carryable category
        // alone is insufficient to justify calling SpawnSetup on a real map.
        if (type != typeof(Thing) && type != typeof(ThingWithComps) && type != typeof(Apparel) &&
            type != typeof(Medicine)) return "nonstandard class " + type?.Name;
        if (def.comps != null)
            foreach (var prop in def.comps)
            {
                var comp = prop?.compClass;
                if (comp == null || comp.IsAbstract || typeof(IThingHolder).IsAssignableFrom(comp) ||
                    typeof(CompExplosive).IsAssignableFrom(comp) || comp.Name.Contains("Spawn") ||
                    comp.Name.Contains("Destroy") || comp.Name.Contains("Hatch") || comp.Name.Contains("Explos"))
                    return "unsafe component " + comp?.Name;
                if (comp.Assembly != typeof(ThingComp).Assembly &&
                    comp.GetMethod(nameof(ThingComp.PostSpawnSetup), [typeof(bool)])?.DeclaringType != typeof(ThingComp))
                    return "custom spawn callback " + comp.Name;
            }
        return null;
    }

    private static string GroundKind(ThingDef def) =>
        def.IsApparel ? "apparel" : def.IsWeapon ? "weapon" : def.IsStuff ? "material" :
        def.IsMedicine ? "medicine" : def.ingestible != null ? "food" : def.stackLimit > 1 ? "stack" : "item";

    // PrepareOrders has paused the disposable owner before opening its first
    // subscription. Keep the command target, colonists and existing cells clear.
    private static void PrepareWorkshopGround(Map map)
    {
        if (!owner || !WorkshopGroundRequested) return;
        // Drafting and generating test pawns can trigger speed-changing mods.
        // Re-establish the pause before touching the ground and verify it.
        if (!Find.TickManager.Paused) Find.TickManager.Pause();
        if (!Environment.GetCommandLineArgs().Contains("-quicktest") || Find.CurrentMap != map ||
            !map.IsPlayerHome || map.Disposed || !Find.TickManager.Paused || Scribe.mode != LoadSaveMode.Inactive ||
            Viewer.IsReplicaMap(map))
        {
            Log($"GROUND_PRECONDITION current={Find.CurrentMap == map} home={map.IsPlayerHome} disposed={map.Disposed} paused={Find.TickManager.Paused} speed={Find.TickManager.CurTimeSpeed} scribe={Scribe.mode} replica={Viewer.IsReplicaMap(map)}");
            throw new InvalidOperationException("workshop ground requires a paused quicktest home");
        }
        var requested = File.ReadAllLines(Path.Combine(run, "workshop.txt")).Select(s => s.Trim())
            .Where(p => p.Length > 0 && !p.StartsWith("ludeon.", StringComparison.OrdinalIgnoreCase) &&
                !p.StartsWith("rimsphere.", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var origin = team[0].Position;
        using var cells = GenRadial.RadialCellsAround(origin, 48, false).Where(c =>
            c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && c.DistanceToSquared(origin) > 25 &&
            c.DistanceToSquared(goal) > 9 && c.GetThingList(map).Count == 0 && map.zoneManager.ZoneAt(c) == null).GetEnumerator();
        using var output = new StreamWriter(Path.Combine(folder, GroundReport), false, new UTF8Encoding(false)) { AutoFlush = true };
        output.WriteLine(GroundHeader);
        int samples = 0, sampledPacks = 0, skipped = 0, errors = 0;
        void Note(string package, string source, string def, string result, string why)
        {
            if (result == "ERROR") errors++;
            if (result == "SKIP") skipped++;
            var row = new string[12];
            row[0] = package.ToLowerInvariant();
            row[1] = source;
            row[2] = def;
            output.WriteLine($"{string.Join('\t', row)}\t{result}\t{GroundText(why)}");
        }
        var seen = new HashSet<int>();
        Rand.PushState(78413);
        try
        {
            foreach (var pack in LoadedModManager.RunningModsListForReading)
            {
                if (!requested.Remove(pack.PackageId)) continue;
                var safe = new List<ThingDef>();
                var reasons = new Dictionary<string, int>();
                foreach (var def in pack.AllDefs.OfType<ThingDef>().Where(d => d.category == ThingCategory.Item))
                {
                    try
                    {
                        var reason = GroundSkip(def);
                        if (reason == null && def.modContentPack == pack) safe.Add(def);
                        else
                        {
                            reason ??= "resolved to a different source";
                            reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                        }
                    }
                    catch (Exception e) { Note(pack.PackageId, pack.FolderName, def.defName, "ERROR", e.GetBaseException().Message); }
                }
                if (safe.Count == 0 && reasons.Count == 0)
                    Note(pack.PackageId, pack.FolderName, "", "SKIP", "no item definitions in package");
                if (reasons.Count > 0)
                    Note(pack.PackageId, pack.FolderName, "", "SKIP", string.Join("; ", reasons.Select(r => $"{r.Key}={r.Value}")));
                // Take different kinds first, then a second example from the
                // same kind. Give quality, material and non-unit counts priority.
                var choices = safe.OrderByDescending(d => (d.MadeFromStuff ? 4 : 0) +
                        (d.HasComp<CompQuality>() ? 2 : 0) + (d.stackLimit > 1 ? 1 : 0))
                    .ThenBy(d => d.defName, StringComparer.Ordinal).GroupBy(GroundKind)
                    .SelectMany(g => g.Select((def, i) => (def, i))).OrderBy(pair => pair.i);
                int placed = 0;
                foreach (var (def, _) in choices)
                {
                    if (placed >= 3) break;
                    if (!cells.MoveNext())
                    {
                        Note(pack.PackageId, pack.FolderName, def.defName, "SKIP", "no safe empty cell remaining");
                        break;
                    }
                    try
                    {
                        var stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
                        if (def.MadeFromStuff && stuff == null)
                        {
                            Note(pack.PackageId, pack.FolderName, def.defName, "SKIP", "no available default material");
                            continue;
                        }
                        var item = ThingMaker.MakeThing(def, stuff);
                        item.stackCount = Math.Min(3, def.stackLimit);
                        item.TryGetComp<CompQuality>()?.SetQuality(QualityCategory.Good, null);
                        if (def.useHitPoints && item.MaxHitPoints > 2) item.HitPoints = item.MaxHitPoints - 1;
                        var cell = cells.Current;
                        if (cell.GetThingList(map).Count != 0 || GenSpawn.Spawn(item, cell, map) != item ||
                            !item.Spawned || item.Position != cell || item.Map != map || item.thingIDNumber <= 0 ||
                            !seen.Add(item.thingIDNumber) || item.def != def || item.Stuff != stuff)
                            throw new InvalidOperationException("unexpected spawn result");
                        if (item.TryGetComp<CompForbiddable>() != null) item.SetForbidden(samples % 2 == 0);
                        output.WriteLine($"{string.Join('\t', GroundFields(item, item.thingIDNumber))}\tSPAWNED\t{GroundKind(def)}");
                        if (++placed == 1) sampledPacks++;
                        samples++;
                    }
                    catch (Exception e) { Note(pack.PackageId, pack.FolderName, def.defName, "ERROR", e.GetBaseException().Message); }
                }
            }
        }
        finally { Rand.PopState(); }
        foreach (var id in requested) Note(id, "", "", "ERROR", "requested package not loaded");
        File.WriteAllText(FileFor("workshop-ground"), samples.ToString());
        Log($"WORKSHOP_GROUND_HOST sampledPacks={sampledPacks} samples={samples} skips={skipped} errors={errors}");
    }

    // Guest stage zero, after incremental initial construction. The shared
    // file is an oracle only: the actual data must arrive via the live map.
    private static bool CheckWorkshopGround(Map map)
    {
        if (owner || !WorkshopGroundRequested) return true;
        if (!Viewer.IsReplicaMap(map) || Viewer.ActiveMap != map) throw new InvalidOperationException("expected a live guest map");
        var rows = File.ReadAllLines(Path.Combine(run, "Owner", GroundReport));
        if (rows.FirstOrDefault() != GroundHeader) throw new InvalidDataException("invalid ground witness");
        int expected = int.Parse(File.ReadAllText(FileFor("workshop-ground")));
        var found = new Dictionary<int, Thing>();
        var duplicates = new HashSet<int>();
        foreach (var t in map.listerThings.AllThings)
            if (t.Spawned && t.Map == map && Viewer.TryGetRemoteId(t, out int id) && !found.TryAdd(id, t))
                duplicates.Add(id);
        using var output = new StreamWriter(Path.Combine(folder, GroundReport), false, new UTF8Encoding(false)) { AutoFlush = true };
        output.WriteLine(GroundHeader);
        var columns = GroundColumns.Split('\t');
        var seen = new HashSet<int>();
        int matched = 0, failed = 0;
        foreach (var line in rows.Skip(1))
        {
            var row = line.Split('\t');
            if (row.Length != columns.Length + 2) throw new InvalidDataException("invalid ground row");
            if (row[^2] != "SPAWNED")
            {
                if (row[^2] != "SKIP") failed++;
                output.WriteLine(line);
                continue;
            }
            var id = int.Parse(row[3]);
            string why;
            if (!seen.Add(id) || duplicates.Contains(id)) why = "duplicate remote id";
            else if (!found.TryGetValue(id, out var item)) why = "missing remote id";
            else
            {
                var actual = GroundFields(item, id);
                why = string.Join("; ", columns.Select((c, i) => row[i] == actual[i] ? "" : $"{c} expected={row[i]}")
                    .Where(s => s.Length != 0));
                if (why.Length == 0)
                {
                    matched++;
                    output.WriteLine($"{string.Join('\t', actual)}\tMATCH\t{row[^1]}");
                    continue;
                }
                actual.CopyTo(row, 0);
            }
            row[^2] = "ERROR";
            row[^1] = why;
            output.WriteLine(string.Join('\t', row));
            if (++failed <= 5) Log($"WORKSHOP_GROUND_DIFF id={id} def={row[2]} {why}");
        }
        Log($"WORKSHOP_GROUND_GUEST expected={expected} matched={matched} errors={failed}");
        if (failed == 0 && matched == expected) return true;
        Finish("workshop ground discrepancy");
        return false;
    }
}
