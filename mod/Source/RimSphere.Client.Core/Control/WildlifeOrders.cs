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
    // Guard set around host->replica designation writes so we never bounce synced state back upstream.
    [ThreadStatic] internal static bool ApplyingHostDesignations;

    private static bool IsAnimalOrder(DesignationDef? def) =>
        def != null && (def == DesignationDefOf.Hunt || def == DesignationDefOf.Tame ||
                        def == DesignationDefOf.Slaughter || def == DesignationDefOf.ReleaseAnimalToWild);

    private static bool IsDirectThingOrder(DesignationDef? def) =>
        def != null && (def == DesignationDefOf.Strip || def == DesignationDefOf.Open ||
                        def == DesignationDefOf.Haul || def == DesignationDefOf.Deconstruct ||
                        def == DesignationDefOf.Uninstall || def == DesignationDefOf.Mine ||
                        def == DesignationDefOf.CutPlant || def == DesignationDefOf.HarvestPlant ||
                        def == DesignationDefOf.SmoothFloor || def == DesignationDefOf.SmoothWall);

    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.AddDesignation))]
    private static class DirectAddDesignation
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(DesignationManager __instance, Designation __0) =>
            InterceptDirect(__instance, __0, add: true);
    }

    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation))]
    private static class DirectRemoveDesignation
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(DesignationManager __instance, Designation __0) =>
            InterceptDirect(__instance, __0, add: false);
    }

    private static bool InterceptDirect(DesignationManager manager, Designation? des, bool add)
    {
        if (ApplyingHostDesignations || des?.def == null || manager?.map is not { } map ||
            !ReplicaClientManager.IsReplicaMap(map))
            return true;

        if (IsAnimalOrder(des.def) && des.target.Thing is Pawn p)
        {
            Send([p], des.def, add);
            return false;
        }
        if (IsDirectThingOrder(des.def) || (des.def.targetType == TargetType.Thing && des.target.HasThing))
        {
            if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(map))
                return false;
            if (!ReplicaClientManager.CurrentPermissions.CanBuildAndPlan())
            {
                Messages.Message(RimText.Get("房主未授权建造与规划指令。"), MessageTypeDefOf.RejectInput, false);
                return false;
            }
            if (des.target.HasThing && des.target.Thing is { } thing)
            {
                if (!ReplicaClientManager.TryGetRemoteId(thing, out int remoteId))
                    return false;
                RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.DesignateOrder,
                    SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                    RequestId = Guid.NewGuid().ToString("N")[..10],
                    DefName = des.def.defName,
                    Label = add ? "DirectAdd" : "DirectRemove",
                    ClickedThingIds = [remoteId],
                    PackedCells = [RemoteCommandPacket.PackCell(thing.Position.x, thing.Position.z)],
                    BoolFlag = add
                });
                return false;
            }
            if (des.target.Cell.InBounds(map))
            {
                RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.DesignateOrder,
                    SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                    RequestId = Guid.NewGuid().ToString("N")[..10],
                    DefName = des.def.defName,
                    Label = add ? "DirectAdd" : "DirectRemove",
                    PackedCells = [RemoteCommandPacket.PackCell(des.target.Cell.x, des.target.Cell.z)],
                    BoolFlag = add
                });
                return false;
            }
        }
        return true;
    }

    private static DesignationDef? Order(object source) => source switch
    {
        Designator_Hunt or PawnColumnWorker_Hunt => DesignationDefOf.Hunt,
        Designator_Tame or PawnColumnWorker_Tame => DesignationDefOf.Tame,
        Designator_Slaughter or PawnColumnWorker_Slaughter => DesignationDefOf.Slaughter,
        Designator_ReleaseAnimalToWild or PawnColumnWorker_ReleaseAnimalToWild => DesignationDefOf.ReleaseAnimalToWild,
        _ => null
    };

    [HarmonyPatch(typeof(PawnColumnWorker_Designator), "SetValue")]
    private static class WildlifeTable
    {
        private static bool Prefix(PawnColumnWorker_Designator __instance, Pawn __0, bool __1)
        {
            if (Order(__instance) is not { } type || !ReplicaClientManager.IsReplicaMap(__0.MapHeld)) return true;
            Send([__0], type, __1);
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
            yield return AccessTools.DeclaredMethod(typeof(Designator_Slaughter), nameof(Designator.DesignateThing));
            yield return AccessTools.DeclaredMethod(typeof(Designator_ReleaseAnimalToWild), nameof(Designator.DesignateThing));
        }
        private static bool Prefix(Designator __instance, Thing __0)
        {
            if (__0 is not Pawn p || !ReplicaClientManager.IsReplicaMap(p.MapHeld)) return true;
            Send([p], Order(__instance)!, true);
            return false;
        }
    }

    internal static bool Cancel(Pawn pawn)
    {
        if (pawn.Map is not { } map || !ReplicaClientManager.IsReplicaMap(map)) return false;
        foreach (var def in new[] { DesignationDefOf.Hunt, DesignationDefOf.Tame,
            DesignationDefOf.Slaughter, DesignationDefOf.ReleaseAnimalToWild })
        {
            if (map.designationManager.DesignationOn(pawn, def) == null) continue;
            Send([pawn], def, false);
            return true;
        }
        return false;
    }

    internal static bool Forward(Designator d, IEnumerable<IntVec3> cells)
    {
        if (Order(d) is not { } type) return false;
        var map = Find.CurrentMap;
        var targets = cells.Where(c => c.InBounds(map) && !c.Fogged(map))
            .SelectMany(c => c.GetThingList(map)).OfType<Pawn>().Where(p => d.CanDesignateThing(p).Accepted);
        Send(targets, type, true);
        return true;
    }

    private static void Send(IEnumerable<Pawn> pawns, DesignationDef type, bool value)
    {
        var map = Find.CurrentMap;
        if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(map)) return;
        if (type == DesignationDefOf.Slaughter || type == DesignationDefOf.ReleaseAnimalToWild)
        {
            // Colony animals require individual pawn-control permission and
            // lock checks. Never send these through the wildlife batch route.
            foreach (var pawn in pawns.Distinct())
                if (pawn.Map == map) ReplicaPawnSync.SendAnimalDesignation(pawn, type, value);
            return;
        }
        if (!ReplicaClientManager.CurrentPermissions.CanBuildAndPlan())
        {
            Messages.Message(RimText.Get("房主未授权建造与规划指令。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        var ids = new HashSet<int>();
        foreach (var pawn in pawns)
            if (pawn.Map == map && ReplicaClientManager.TryGetRemoteId(pawn, out int id)) ids.Add(id);
        if (ids.Count == 0)
        {
            Messages.Message(RimText.Get("未找到可同步的动物。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        foreach (var batch in ids.Chunk(256))
            if (!RimSphereRuntime.Transport.Send(new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.DesignateOrder, SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                RequestId = Guid.NewGuid().ToString("N"), DefName = type.defName, Label = "Wildlife",
                ClickedThingIds = [.. batch], BoolFlag = value
            })) Messages.Message(RimText.Get("动物指令未发出，请重试。"), MessageTypeDefOf.RejectInput, false);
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
