using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static class ReplicaBuildingCommand
{
    internal static void Send(Building target, string action, int value, string argument = "", string previous = "",
        Pawn? pawn = null)
    {
        var rights = ReplicaClientManager.CurrentPermissions;
        if (!RimSphereRuntime.IsConnected) return;
        if (!target.Spawned || target.Map != ReplicaClientManager.ActiveMap ||
            target.Map != Find.CurrentMap || !ReplicaClientManager.TryGetRemoteId(target, out int id) ||
            !rights.CanManageZonesAndStorage() ||
            (pawn != null && !rights.CanControlHostPawns()))
        {
            Messages.Message(RimText.Get("当前没有操作这座建筑的权限。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        var packet = new RemoteCommandPacket
        {
            SettlementKey = ReplicaClientManager.ActiveSettlementKey, RequestId = Guid.NewGuid().ToString("N")[..10],
            Kind = target is Building_Bed ? RemoteCommandKind.EditBed : RemoteCommandKind.EditGrower,
            ClickedThingIds = [id], Label = action, DefName = argument, StuffDefName = previous, IntValue = value
        };
        if (pawn != null)
        {
            if (!ReplicaClientManager.TryGetRemoteId(pawn, out int pawnId)) return;
            packet.PawnIds.Add(pawnId);
        }
        RimSphereRuntime.Transport.Send(packet);
    }

    internal static Building? Resolve(Map map, RemoteCommandPacket cmd)
    {
        if (cmd.ClickedThingIds.Count != 1 || map.Disposed || ReplicaClientManager.IsReplicaMap(map)) return null;
        int id = cmd.ClickedThingIds[0];
        return map.listerBuildings.allBuildingsColonist.FirstOrDefault(b => b.thingIDNumber == id &&
            b.Spawned && b.Map == map && b.Faction == Faction.OfPlayer);
    }
}

internal static class ReplicaBedEdits
{
    private static bool Editing(Building_Bed? bed) => bed is { Spawned: true } &&
        ReplicaClientManager.IsReplicaMap(bed.Map) && ReplicaClientManager.TryGetRemoteId(bed, out _);

    [HarmonyPatch(typeof(CompAssignableToPawn_Bed), nameof(CompAssignableToPawn_Bed.TryAssignPawn))]
    private static class Assign
    {
        public static bool Prefix(CompAssignableToPawn_Bed __instance, Pawn __0) => Change(__instance, __0, true);
    }

    [HarmonyPatch(typeof(CompAssignableToPawn_Bed), nameof(CompAssignableToPawn_Bed.TryUnassignPawn))]
    private static class Unassign
    {
        public static bool Prefix(CompAssignableToPawn_Bed __instance, Pawn __0) => Change(__instance, __0, false);
    }

    private static bool Change(CompAssignableToPawn_Bed comp, Pawn pawn, bool assign)
    {
        if (comp.parent is not Building_Bed bed || !Editing(bed)) return true;
        if (pawn != null)
        {
            ReplicaClientManager.TryGetRemoteId(pawn.ownership?.OwnedBed, out int oldBed);
            ReplicaBuildingCommand.Send(bed, assign ? "Assign" : "Release", oldBed, pawn: pawn);
        }
        return false;
    }

    [HarmonyPatch(typeof(Building_Bed), nameof(Building_Bed.Medical), MethodType.Setter)]
    private static class Medical
    {
        public static bool Prefix(Building_Bed __instance, bool __0)
        {
            if (!Editing(__instance)) return true;
            if (__instance.Medical != __0) ReplicaBuildingCommand.Send(__instance, "Medical", __0 ? 1 : 0);
            return false;
        }
    }

    [HarmonyPatch(typeof(Building_Bed), nameof(Building_Bed.SetBedOwnerTypeByInterface))]
    private static class Ownership
    {
        public static bool Prefix(Building_Bed __instance, BedOwnerType __0)
        {
            if (!Editing(__instance)) return true;
            // Grouped commands may call the method once for the entire selection.
            foreach (var bed in Find.Selector.SelectedObjects.OfType<Building_Bed>().Append(__instance).Distinct())
                if (Editing(bed) && bed.ForOwnerType != __0)
                    ReplicaBuildingCommand.Send(bed, "Type", (int)__0, previous: bed.ForOwnerType.ToString());
            return false;
        }
    }

    internal static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (ReplicaBuildingCommand.Resolve(map, cmd) is not Building_Bed bed || bed.CompAssignableToPawn is not { } comp)
            return RimText.Get("这张床已移走。");
        string changed = RimText.Get("床位已变化，请按最新状态重新选择。");
        static bool Locked(Building_Bed b) => b.OwnersForReading.Any(p => RemoteControlHost.IsPawnLockedToHost(p.thingIDNumber));
        switch (cmd.Label)
        {
            case "Medical" when cmd.PawnIds.Count == 0 && cmd.IntValue is 0 or 1:
                if (!bed.def.building.bed_canBeMedical || Locked(bed)) return RimText.Get("这张床不能更改医疗用途。");
                bed.Medical = cmd.IntValue == 1;
                return null;
            case "Type" when cmd.PawnIds.Count == 0 && cmd.IntValue is >= 0 and <= 2:
                var type = (BedOwnerType)cmd.IntValue;
                if (bed.ForOwnerType == type) return null;
                if (!Enum.IsDefined(type) || bed.ForOwnerType.ToString() != cmd.StuffDefName ||
                    !bed.def.building.bed_humanlike || bed.ForHumanBabies ||
                    (type == BedOwnerType.Slave && !ModsConfig.IdeologyActive)) return changed;
                var room = bed.GetRoom();
                if (type == BedOwnerType.Prisoner && (room == null || !Building_Bed.RoomCanBePrisonCell(room)))
                    return RimText.Get("请在封闭房间内设置囚犯床。");
                var beds = new HashSet<Building_Bed> { bed };
                if (room != null)
                    foreach (var other in room.ContainedBeds)
                        if (other.Faction == Faction.OfPlayer && (other.ForPrisoners || type == BedOwnerType.Prisoner))
                            beds.Add(other);
                if (beds.Any(Locked)) return RimText.Get("房间内有房主锁定的床位。");
                foreach (var b in beds) b.ForOwnerType = type;
                return null;
            case "Assign" or "Release" when cmd.PawnIds.Count == 1:
                var pawn = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == cmd.PawnIds[0]);
                if (pawn?.ownership == null || pawn.Faction != Faction.OfPlayer || pawn.Dead || bed.ForPrisoners ||
                    bed.Medical || RemoteControlHost.IsPawnLockedToHost(pawn.thingIDNumber)) return changed;
                var current = pawn.ownership.OwnedBed;
                if (cmd.Label == "Release")
                {
                    if (current != bed || !comp.AssignedPawnsForReading.Contains(pawn)) return changed;
                    comp.TryUnassignPawn(pawn);
                    return pawn.ownership.OwnedBed == bed ? changed : null;
                }
                if (current == bed) return null;
                if ((current?.thingIDNumber ?? 0) != cmd.IntValue || !comp.HasFreeSlot ||
                    !comp.AssigningCandidates.Contains(pawn) || !comp.CanAssignTo(pawn).Accepted || comp.IdeoligionForbids(pawn))
                    return changed;
                comp.TryAssignPawn(pawn);
                return pawn.ownership.OwnedBed == bed ? null : changed;
            default: return RimText.Get("不支持这项床位操作。");
        }
    }
}
