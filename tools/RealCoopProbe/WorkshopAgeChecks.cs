using RimWorld;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;
internal static partial class Trial
{
    private static string? previousAgeState;
    private static void PrepareFixedAgeKind(Map map, bool initial)
    {
        if (!File.Exists(Path.Combine(run,"request-content.flag"))) return;
        var kind = DefDatabase<PawnKindDef>.GetNamedSilentFail("zhuer");
        if (kind?.modContentPack?.PackageId.ToLowerInvariant() != "pupa.insectgirls" ||
            kind.minGenerationAge != 37 || kind.maxGenerationAge != 37) return;
        Pawn Place()
        {
            var cell = GenRadial.RadialCellsAround(team[0].Position, 14, false)
                .First(c => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && c.GetThingList(map).Count == 0);
            var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, null, PawnGenerationContext.NonPlayer,
                forceGenerateNewPawn:true, fixedBiologicalAge:37f, canGeneratePawnRelations:false));
            GenSpawn.Spawn(p,cell,map);
            return p;
        }
        var live = Place();
        string label = initial ? "fixed-start" : "fixed-join";
        File.WriteAllText(FileFor(label), live.thingIDNumber.ToString());
        if (initial)
        {
            var body = Place();
            body.Kill(null);
            if (body.Corpse?.Spawned != true) throw new InvalidOperationException("zhuer corpse fixture");
            File.WriteAllText(FileFor("fixed-body"), body.Corpse.Position.x + "," + body.Corpse.Position.z);
        }
        Log($"FIXED_KIND_SENT {label} zhuer {live.thingIDNumber}");
    }

    private static bool CheckFixedAgeKind(Map map, bool initial)
    {
        string label = initial ? "fixed-start" : "fixed-join";
        if (!File.Exists(FileFor(label))) return true;
        int id = int.Parse(File.ReadAllText(FileFor(label)));
        var live = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => Viewer.TryGetRemoteId(p,out var other) && other == id);
        string state = $"{label} id={id} kind={live?.kindDef?.defName ?? "missing"} years={live?.ageTracker?.AgeBiologicalYears}";
        bool bodyOK = !initial;
        if (initial)
        {
            int[] pos = File.ReadAllText(FileFor("fixed-body")).Split(',').Select(int.Parse).ToArray();
            // As with an actual click, request a full non-colonist corpse.
            // The replica initially retains only lightweight markers for those.
            var cell = new IntVec3(pos[0],0,pos[1]);
            var cargo = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaCargoSync", true)!;
            HarmonyLib.AccessTools.Method(cargo, "MaterializeAt").Invoke(null, [map, cell]);
            var things = cell.GetThingList(map);
            var body = things.OfType<Corpse>().Select(c => c.InnerPawn).FirstOrDefault(p => p?.kindDef?.defName == "zhuer");
            state += $" cell={pos[0]},{pos[1]} things={string.Join(",",things.Select(t => t.def.defName))} corpseDead={body?.Dead} years={body?.ageTracker?.AgeBiologicalYears}";
            bodyOK = body is { Dead:true } && body.ageTracker.AgeBiologicalYears == 37;
        }
        if (previousAgeState != state) { previousAgeState = state; Log($"FIXED_KIND_STATUS {state}"); }
        if (!bodyOK || live?.kindDef?.defName != "zhuer" || live.ageTracker.AgeBiologicalYears != 37) return false;
        Log($"FIXED_KIND_OK {label} zhuer id={id} age=37 corpse={initial}");
        return true;
    }
}
