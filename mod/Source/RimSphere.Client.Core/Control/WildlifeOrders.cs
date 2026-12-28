using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Control;

// A wildlife table row and a reverse designator both refer to a particular
// animal. Never resolve that animal by its former cell on the owner.
internal static class WildlifeOrders
{
    [HarmonyPatch(typeof(PawnColumnWorker_Designator), "SetValue")]
    private static class WildlifeTable
    {
        private static bool Prefix(PawnColumnWorker_Designator __instance, Pawn __0, bool __1)
        {
            if (__instance is not (PawnColumnWorker_Hunt or PawnColumnWorker_Tame) ||
                !ReplicaClientManager.IsReplicaMap(__0.MapHeld)) return true;
            Send([__0], __instance is PawnColumnWorker_Hunt ? DesignationDefOf.Hunt : DesignationDefOf.Tame, __1);
            return false;
        }
    }

    [HarmonyPatch]
    private static class SelectedAnimal
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Designator_Hunt), nameof(Designator.DesignateThing));
            yield return AccessTools.DeclaredMethod(typeof(Designator_Tame), nameof(Designator.DesignateThing));
        }
        private static bool Prefix(Designator __instance, Thing __0)
        {
            if (__0 is not Pawn p || !ReplicaClientManager.IsReplicaMap(p.MapHeld)) return true;
            Send([p], __instance is Designator_Hunt ? DesignationDefOf.Hunt : DesignationDefOf.Tame, true);
            return false;
        }
    }

    internal static bool Cancel(Pawn pawn)
    {
        if (pawn.Map is not { } map || !ReplicaClientManager.IsReplicaMap(map)) return false;
        foreach (var def in new[] { DesignationDefOf.Hunt, DesignationDefOf.Tame })
        {
            if (map.designationManager.DesignationOn(pawn, def) == null) continue;
            Send([pawn], def, false);
            return true;
        }
        return false;
    }

    internal static bool Forward(Designator d, IEnumerable<IntVec3> cells)
    {
        if (d is not (Designator_Hunt or Designator_Tame)) return false;
        var map = Find.CurrentMap;
        var targets = cells.Where(c => c.InBounds(map) && !c.Fogged(map))
            .SelectMany(c => c.GetThingList(map)).OfType<Pawn>().Where(p => d.CanDesignateThing(p).Accepted);
        Send(targets, d is Designator_Hunt ? DesignationDefOf.Hunt : DesignationDefOf.Tame, true);
        return true;
    }

    private static void Send(IEnumerable<Pawn> pawns, DesignationDef type, bool value)
    {
        var map = Find.CurrentMap;
        if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(map)) return;
        if (!ReplicaClientManager.CurrentPermissions.CanBuildAndPlan())
        {
            Messages.Message("房主未授权建造与规划指令。", MessageTypeDefOf.RejectInput, false);
            return;
        }
        var ids = new HashSet<int>();
        foreach (var pawn in pawns)
            if (pawn.Map == map && ReplicaClientManager.TryGetRemoteId(pawn, out int id)) ids.Add(id);
        if (ids.Count == 0)
        {
            Messages.Message("未找到可同步的动物。", MessageTypeDefOf.RejectInput, false);
            return;
        }
        foreach (var batch in ids.Chunk(256))
            if (!RimSphereRuntime.Transport.Send(new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.DesignateOrder, SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                RequestId = Guid.NewGuid().ToString("N"), DefName = type.defName, Label = "Wildlife",
                ClickedThingIds = [.. batch], BoolFlag = value
            })) Messages.Message("动物指令未发出，请重试。", MessageTypeDefOf.RejectInput, false);
    }

    internal static int Execute(Map map, RemoteCommandPacket cmd)
    {
        if (map != Find.CurrentMap || ReplicaClientManager.IsReplicaMap(map) || cmd.PawnIds.Count != 0) return 0;
        bool hunt = cmd.DefName == DesignationDefOf.Hunt.defName;
        if (!hunt && cmd.DefName != DesignationDefOf.Tame.defName) return 0;
        var type = hunt ? DesignationDefOf.Hunt : DesignationDefOf.Tame;
        var opposite = hunt ? DesignationDefOf.Tame : DesignationDefOf.Hunt;
        Designator tool = hunt ? new Designator_Hunt() : new Designator_Tame();
        bool targeted = cmd.Label == "Wildlife";
        IEnumerable<Pawn> candidates;
        if (targeted)
        {
            if (cmd.PackedCells.Count != 0 || cmd.ClickedThingIds.Count is < 1 or > 256) return 0;
            var ids = cmd.ClickedThingIds.ToHashSet();
            candidates = map.mapPawns.AllPawnsSpawned.Where(p => ids.Contains(p.thingIDNumber));
        }
        else
        {
            // Earlier clients send only cells for a dragged order.
            if (cmd.ClickedThingIds.Count != 0 || cmd.PackedCells.Count is < 1 or > 1024) return 0;
            candidates = cmd.PackedCells.Select(c =>
            {
                RemoteCommandPacket.UnpackCell(c, out int x, out int z);
                return new IntVec3(x, 0, z);
            }).Where(c => c.InBounds(map)).SelectMany(c => c.GetThingList(map)).OfType<Pawn>().Distinct();
        }
        int applied = 0;
        var manager = map.designationManager;
        foreach (var pawn in candidates.ToArray())
        {
            if (!pawn.Spawned || pawn.Map != map || pawn.Dead || pawn.Faction == Faction.OfPlayer ||
                !pawn.AnimalOrWildMan() || pawn.Position.Fogged(map)) continue;
            var existing = manager.DesignationOn(pawn, type);
            if (targeted && !cmd.BoolFlag)
            {
                if (existing != null) manager.RemoveDesignation(existing);
            }
            else if (existing == null)
            {
                if (!tool.CanDesignateThing(pawn).Accepted) continue;
                manager.TryRemoveDesignationOn(pawn, opposite);
                manager.AddDesignation(new Designation(pawn, type));
            }
            applied++;
        }
        return applied;
    }
}
