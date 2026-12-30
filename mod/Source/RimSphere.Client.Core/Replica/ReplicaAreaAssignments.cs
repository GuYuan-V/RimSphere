using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaZoneSync
{
    private static readonly AccessTools.FieldRef<Pawn_PlayerSettings, Dictionary<Map, Area>> PawnAreas =
        AccessTools.FieldRefAccess<Pawn_PlayerSettings, Dictionary<Map, Area>>("allowedAreas");
    private static readonly Dictionary<int, ReplicaZones.Assignment> Assignments = new();
    private sealed record PendingAssignment(string RequestId, int AreaId, long Sent);
    private static readonly Dictionary<int, PendingAssignment> PendingAssignments = new();

    private static bool CanAssignHost(Pawn pawn, Map map) =>
        pawn.thingIDNumber > 0 && pawn.Spawned && pawn.Map == map && !pawn.Dead &&
        pawn.Faction == Faction.OfPlayer && pawn.HostFaction == null &&
        (pawn.IsFreeColonist || pawn.IsColonyAnimal || pawn.IsColonyMech) && pawn.playerSettings?.SupportsAllowedAreas == true &&
        !pawn.RaceProps.Dryad && (!pawn.IsMutant || pawn.mutant.Def.respectsAllowedArea) &&
        !Transfer.PawnTransferService.TryGetGuestOwner(pawn.thingIDNumber, out _) &&
        !Combat.WarClientManager.TryGetInvader(pawn.thingIDNumber, out _);

    private static IEnumerable<ReplicaZones.Assignment> CaptureAssignments(Map map)
    {
        foreach (var p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
        {
            if (!CanAssignHost(p, map)) continue;
            int areaId;
            var area = p.playerSettings.AreaRestrictionInPawnCurrentMap;
            if (area == null) areaId = ReplicaZones.Unrestricted;
            else if (area == map.areaManager.Home) areaId = ReplicaZones.HomeArea;
            else if (area is Area_Allowed && area.Map == map && map.areaManager.AllAreas.Contains(area))
                areaId = area.ID;
            else continue;
            yield return new(p.thingIDNumber, areaId, RemoteControlHost.IsPawnLockedToHost(p.thingIDNumber));
        }
    }

    private static string? AssignHost(Map map, RemoteCommandPacket cmd, ReplicaZoneEdit edit)
    {
        if (cmd.PawnIds.Count != 1 || cmd.PawnIds[0] != edit.PawnId ||
            RemoteControlHost.IsPawnLockedToHost(edit.PawnId)) return RimText.Get("活动区分配目标无效或已锁定。");
        var pawn = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer)
            .FirstOrDefault(p => p.thingIDNumber == edit.PawnId);
        if (pawn == null || !CanAssignHost(pawn, map)) return RimText.Get("只能分配本殖民地支持活动区的殖民者、动物或机械体。");
        Area? area = edit.ZoneId switch
        {
            ReplicaZones.Unrestricted => null,
            ReplicaZones.HomeArea => map.areaManager.Home,
            _ => map.areaManager.AllAreas.FirstOrDefault(a => a is Area_Allowed && a.ID == edit.ZoneId)
        };
        if (edit.ZoneId != ReplicaZones.Unrestricted && area?.Map != map) return RimText.Get("所选活动区已不存在。");
        if (pawn.playerSettings.AreaRestrictionInPawnCurrentMap != area)
            pawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
        return null;
    }

    // Only the host runs the setter's job cancellation logic. The native client
    // selector reads the projected, map-specific restriction directly.
    private static void ProjectAssignment(Map map, int id, int areaId)
    {
        if (!ReplicaClientManager.TryResolveRemoteThing(id, out var thing) ||
            thing is not Pawn { Spawned: true, playerSettings: { } settings } pawn || pawn.Map != map ||
            !ReplicaClientManager.TryGetPuppetState(pawn, out var puppet) || puppet.RemoteThingId != id) return;
        var areas = PawnAreas(settings);
        if (areaId == ReplicaZones.Unrestricted) areas.Remove(map);
        else if (areaId == ReplicaZones.HomeArea) areas[map] = map.areaManager.Home;
        else if (Allowed.TryGetValue(areaId, out var area)) areas[map] = area;
    }

    private static bool HasPawnControl => !ReplicaClientManager.IsSilentInspecting &&
        _map != null && Active(Find.CurrentMap) &&
        ReplicaClientManager.CurrentPermissions.CanControlHostPawns();

    private static void ApplyAssignments(Map map, ReplicaZones.Assignment[] rows, bool same)
    {
        if (!same)
        {
            Assignments.Clear();
            foreach (var row in rows) Assignments.Add(row.PawnId, row);
            foreach (int id in PendingAssignments.Keys.ToArray())
                if (!Assignments.ContainsKey(id)) PendingAssignments.Remove(id);
        }
        // Re-resolve even on identical layers. A puppet may have arrived late.
        foreach (var row in rows)
        {
            if (PendingAssignments.TryGetValue(row.PawnId, out var pending) &&
                !row.Locked && HasPawnControl && pending.AreaId != row.AreaId &&
                (pending.AreaId < 0 || Allowed.ContainsKey(pending.AreaId))) continue;
            PendingAssignments.Remove(row.PawnId);
            ProjectAssignment(map, row.PawnId, row.AreaId);
        }
    }

    internal static void SendAssignment(Pawn pawn, Area? area)
    {
        if (_applying || !_built || !pawn.Spawned || !Active(pawn.Map) || pawn.Map != Find.CurrentMap ||
            !HasPawnControl || !RimSphereRuntime.IsConnected ||
            !ReplicaClientManager.TryGetPuppetState(pawn, out var puppet) || puppet.LockedToHost ||
            !Assignments.TryGetValue(puppet.RemoteThingId, out var row) || row.Locked ||
            !ReplicaClientManager.TryResolveRemoteThing(row.PawnId, out var current) || current != pawn ||
            pawn.playerSettings?.SupportsAllowedAreas != true || pawn.playerSettings.AreaRestrictionInPawnCurrentMap == area) return;
        int areaId;
        if (area == null) areaId = ReplicaZones.Unrestricted;
        else if (area == pawn.Map.areaManager.Home) areaId = ReplicaZones.HomeArea;
        else
        {
            var match = Allowed.FirstOrDefault(kv => kv.Value == area);
            if (match.Value == null || area.Map != pawn.Map) return;
            areaId = match.Key;
        }
        var cmd = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditZone, RequestId = Guid.NewGuid().ToString("N")[..12],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey, PawnIds = [row.PawnId],
            ZoneEdit = new() { Action = ZoneAction.AssignPawn, ZoneId = areaId, PawnId = row.PawnId }
        };
        if (!RimSphereRuntime.Transport.Send(cmd)) return;
        PendingAssignments[row.PawnId] = new(cmd.RequestId, areaId, Environment.TickCount64);
        ProjectAssignment(pawn.Map, row.PawnId, areaId);
    }

    private static void PollAssignments(Map map, long now)
    {
        if (PendingAssignments.Count == 0) return;
        foreach (var (id, item) in PendingAssignments.ToArray())
        {
            if (HasPawnControl && now - item.Sent < 5000) continue;
            PendingAssignments.Remove(id);
            if (Assignments.TryGetValue(id, out var row)) ProjectAssignment(map, id, row.AreaId);
        }
    }

    private static bool ReplyAssignment(Map map, RemoteReplyPacket reply)
    {
        foreach (var (id, pending) in PendingAssignments)
        {
            if (pending.RequestId != reply.RequestId) continue;
            if (reply.Success) return true; // Wait for the host's authoritative snapshot.
            PendingAssignments.Remove(id);
            if (Assignments.TryGetValue(id, out var row)) ProjectAssignment(map, id, row.AreaId);
            return true;
        }
        return false;
    }
}

// Scope forwarding to the native selectors, including Shift+click on the column
// header. Never interpret automatic cleanup or a mod's background write as input.
[HarmonyPatch]
internal static class Patch_ReplicaAreaInput
{
    [ThreadStatic] internal static int Depth;
    static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(AreaAllowedGUI), nameof(AreaAllowedGUI.DoAllowedAreaSelectors));
        yield return AccessTools.Method(typeof(PawnColumnWorker_AllowedArea), "HeaderClicked");
    }
    static void Prefix() => Depth++;
    static void Finalizer() => Depth--;
}

[HarmonyPatch(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.AreaRestrictionInPawnCurrentMap), MethodType.Setter)]
internal static class Patch_ReplicaAreaAssignment
{
    static bool Prefix(Pawn ___pawn, Area? __0)
    {
        if (!ReplicaClientManager.IsReplicaMap(___pawn?.MapHeld)) return true;
        if (Patch_ReplicaAreaInput.Depth > 0) ReplicaZoneSync.SendAssignment(___pawn!, __0);
        return false;
    }
}
