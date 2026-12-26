using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaZoneSync
{
    private static readonly Dictionary<int, Area_Allowed> Allowed = new();
    private static readonly Dictionary<int, LocalZone> Shelves = new();
    private static bool _built, _applying;

    // A grouped building's settings belong to a different owner and must
    // not be modified through a stale independent shelf ID.
    private static bool IsShelf(Building_Storage shelf, Map map) =>
        shelf.Spawned && shelf.Map == map && shelf.storageGroup == null && shelf.settings != null &&
        shelf.Faction is { IsPlayer: true } && shelf.thingIDNumber > 0;

    private static bool ExtraMatches(Map map, ReplicaZones.Layer layer)
    {
        int count = 0;
        foreach (var area in map.areaManager.AllAreas)
        {
            if (area is not Area_Allowed a) continue;
            if (count >= layer.Areas.Length) return false;
            var row = layer.Areas[count++];
            if (a.ID != row.Id || a.Label != row.Label || PackColor(a.Color) != row.Rgba ||
                !Matches(a, row.Cells)) return false;
        }
        if (count != layer.Areas.Length) return false;
        count = 0;
        foreach (var item in map.haulDestinationManager.AllHaulDestinationsListForReading)
        {
            if (item is not Building_Storage shelf || !IsShelf(shelf, map)) continue;
            if (count >= layer.Shelves.Length) return false;
            var row = layer.Shelves[count++];
            if (row.ThingId != shelf.thingIDNumber || row.DefName != shelf.def.defName ||
                row.Priority != (byte)shelf.settings.Priority || !Matches(shelf.settings.filter, row.Filter)) return false;
        }
        return count == layer.Shelves.Length && GroupsMatch(map, layer.Groups) &&
               CaptureAssignments(map).SequenceEqual(layer.Assignments);
    }

    public static void OnBuilt(Map map)
    {
        if (!ReplicaClientManager.IsReplicaMap(map) || !ReferenceEquals(map.Parent, ReplicaClientManager.ActiveParent)) return;
        if (_map != map) { Clear(); _map = map; }
        _built = true;
        if (_applied != null)
        {
            ApplyGroups(map, _applied.Layer.Groups, false);
            ApplyShelves(map, _applied.Layer.Shelves, false);
            ApplyAssignments(map, _applied.Layer.Assignments, false);
        }
    }

    private static void ApplyShelves(Map map, ReplicaZones.Shelf[] rows, bool same)
    {
        if (!same)
        {
            var live = rows.Select(r => r.ThingId).ToHashSet();
            foreach (int id in Shelves.Keys.ToArray())
                if (!live.Contains(id)) Shelves.Remove(id);
        }
        foreach (var row in rows)
        {
            if (!ReplicaClientManager.TryResolveRemoteThing(row.ThingId, out var thing) ||
                thing is not Building_Storage building || building.def.defName != row.DefName ||
                !IsShelf(building, map))
            {
                Shelves.Remove(row.ThingId);
                continue;
            }
            bool exists = Shelves.TryGetValue(row.ThingId, out var view) && ReferenceEquals(view.Target, building);
            if (exists && same && !view!.Refresh) continue;
            var projected = new ReplicaZones.Row(row.ThingId, row.DefName, 0, false,
                false, "", false, false, row.Priority, [], row.Filter);
            if (!exists)
                Shelves[row.ThingId] = view = new LocalZone(building, projected);
            else
                view!.Row = projected;
            if (!exists || (view!.Pending == null && !Changed(view))) Restore(view!);
        }
    }

    internal static void ShelfChanged(Building_Storage shelf)
    {
        if (_map != null && shelf.Spawned && shelf.Map == _map &&
            ReplicaClientManager.TryGetRemoteId(shelf, out var id) && Shelves.TryGetValue(id, out var view) &&
            ReferenceEquals(view.Target, shelf)) view.DirtyShelf = true;
    }

    private static Color UnpackColor(int rgba) =>
        new Color32((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);

    private static void ApplyAllowed(Map map, ReplicaZones.Allowed[] areas)
    {
        _applying = true;
        try
        {
            var manager = map.areaManager;
            var live = areas.Select(a => a.Id).ToHashSet();
            foreach (var id in Allowed.Keys.ToArray())
                if (!live.Contains(id)) Allowed.Remove(id);
            // A freshly generated map contains a default local allowed area. Remove
            // only this map's unused projections, never run global pawn cleanup.
            foreach (var loose in manager.AllAreas.OfType<Area_Allowed>().ToArray())
            {
                if (Allowed.ContainsValue(loose)) continue;
                if (Designator_AreaAllowed.SelectedArea == loose) Designator_AreaAllowed.ClearSelectedArea();
                manager.AllAreas.Remove(loose);
            }
            foreach (var row in areas)
            {
                if (!Allowed.TryGetValue(row.Id, out var area))
                {
                    Allowed[row.Id] = area = new Area_Allowed(manager, row.Label);
                    manager.AllAreas.Add(area);
                }
                area.SetLabel(row.Label);
                if (PackColor(area.Color) != row.Rgba) area.SetColor(UnpackColor(row.Rgba));
                ApplyArea(area, row.Cells);
            }
        }
        finally { _applying = false; }
    }
}

[HarmonyPatch(typeof(Building_Storage), nameof(Building_Storage.Notify_SettingsChanged))]
internal static class Patch_ReplicaShelfChanged
{
    public static void Postfix(Building_Storage __instance) => ReplicaZoneSync.ShelfChanged(__instance);
}

[HarmonyPatch(typeof(StorageGroupUtility), nameof(StorageGroupUtility.StorageGroupMemberGizmos))]
internal static class Patch_ReplicaShelfGroupTools
{
    public static bool Prefix(IStorageGroupMember __0, ref IEnumerable<Gizmo> __result)
    {
        if (__0 is not Building_Storage b || !ReplicaClientManager.IsReplicaMap(b.Map)) return true;
        __result = ReplicaZoneSync.ShelfTools(b);
        return false;
    }
}
