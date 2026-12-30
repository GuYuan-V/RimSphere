using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using GroupRow = RimSphere.Protocol.ReplicaZones.Group;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaZoneSync
{
    private static readonly Dictionary<int, LocalZone> Groups = new();
    private static bool MemberOf(Building_Storage shelf, Map map, StorageGroup? group) =>
        shelf.Spawned && shelf.Map == map && shelf.storageGroup == group && shelf.settings != null &&
        shelf.Faction is { IsPlayer: true } && shelf.thingIDNumber > 0 && shelf.StorageTabVisible;

    // No partial groups. A caravan, unspawned member or a different storage
    // implementation must never inherit edits intended for a visible shelf.
    private static bool HostGroup(StorageGroup group, Map map)
    {
        if (group.Map != map || group.loadID < 0 || group.MemberCount is < 1 or > ReplicaZones.MaxZones ||
            group.RenamableLabel.Length > 512 || group.GetStoreSettings()?.filter == null) return false;
        foreach (var item in group.members)
            if (item is not Building_Storage shelf || !MemberOf(shelf, map, group) ||
                item.StorageGroupTag != group.members[0].StorageGroupTag) return false;
        return true;
    }

    private static GroupRow[] CaptureGroups(Map map)
    {
        var rows = new List<GroupRow>();
        foreach (var group in map.storageGroups.StorageGroupsForReading)
        {
            if (!HostGroup(group, map)) continue;
            var settings = group.GetStoreSettings();
            var members = group.members.Cast<Building_Storage>().Select(s =>
                new ReplicaZones.Member(s.thingIDNumber, s.def.defName)).ToArray();
            rows.Add(new(group.loadID, group.RenamableLabel, members, (byte)settings.Priority, CaptureFilter(settings.filter)));
        }
        return rows.ToArray();
    }

    private static bool GroupsMatch(Map map, GroupRow[] rows)
    {
        int index = 0;
        foreach (var group in map.storageGroups.StorageGroupsForReading)
        {
            if (!HostGroup(group, map)) continue;
            if (index >= rows.Length) return false;
            var row = rows[index++];
            var settings = group.GetStoreSettings();
            if (group.loadID != row.Id || group.RenamableLabel != row.Label ||
                group.MemberCount != row.Members.Length || (byte)settings.Priority != row.Priority ||
                !Matches(settings.filter, row.Filter)) return false;
            for (int i = 0; i < row.Members.Length; i++)
                if (group.members[i] is not Building_Storage b || b.thingIDNumber != row.Members[i].ThingId ||
                    b.def.defName != row.Members[i].DefName) return false;
        }
        return index == rows.Length;
    }

    private static bool BoundGroup(StorageGroup group, LocalZone view)
    {
        if (!ReferenceEquals(group, view.Target) || group.Map != _map || group.MemberCount != view.Members.Length ||
            group.MemberCount == 0 || !group.Map.storageGroups.HasStorageGroup(group)) return false;
        for (int i = 0; i < view.Members.Length; i++)
            if (group.members[i] is not Building_Storage b || !MemberOf(b, group.Map, group) ||
                !ReplicaClientManager.TryResolveRemoteThing(view.Members[i], out var mapped) || !ReferenceEquals(mapped, b))
                return false;
        return true;
    }

    // Group removal in the game notifies every bill. Only use those hooks on
    // the real host, never when reconciling a transient replica's membership.
    private static void DropGroup(Map map, int id)
    {
        if (!Groups.Remove(id, out var view) || view.Target is not StorageGroup group || group.Map != map) return;
        foreach (var item in group.members)
            if (item is Building_Storage b && b.storageGroup == group) b.storageGroup = null;
        group.members.Clear();
        map.storageGroups.StorageGroupsForReading.Remove(group);
    }

    // Reconcile linked storage members.
    private static void ApplyGroups(Map map, GroupRow[] rows, bool same)
    {
        if (!same)
        {
            var incoming = rows.ToDictionary(r => r.Id);
            foreach (var (id, existing) in Groups.ToArray())
                if (!incoming.TryGetValue(id, out var row) ||
                    !existing.Members.SequenceEqual(row.Members.Select(m => m.ThingId)))
                    DropGroup(map, id);
        }
        foreach (var row in rows)
        {
            Groups.TryGetValue(row.Id, out var view);
            if (view != null && !BoundGroup((StorageGroup)view.Target, view))
            {
                DropGroup(map, row.Id);
                view = null;
            }
            if (view != null && same && !view.Refresh) continue;
            var settings = new ReplicaZones.Row(row.Id, row.Label, 0, false, false, "", false, false,
                row.Priority, [], row.Filter);
            if (view == null)
            {
                var members = new List<Building_Storage>(row.Members.Length);
                foreach (var item in row.Members)
                {
                    if (!ReplicaClientManager.TryResolveRemoteThing(item.ThingId, out var local) ||
                        local is not Building_Storage b || b.def.defName != item.DefName || !MemberOf(b, map, null) ||
                        !ReplicaClientManager.TryGetRemoteId(b, out int id) || id != item.ThingId) break;
                    members.Add(b);
                }
                if (members.Count != row.Members.Length) continue;
                // Negative transient IDs cannot collide with a game's allocator.
                var group = new StorageGroup(map, row.Label) { loadID = int.MinValue + row.Id };
                foreach (var shelf in members)
                {
                    group.members.Add(shelf);
                    shelf.storageGroup = group;
                }
                map.storageGroups.StorageGroupsForReading.Add(group);
                Groups[row.Id] = view = new LocalZone(group, settings)
                    { Members = row.Members.Select(m => m.ThingId).ToArray() };
                Restore(view);
            }
            else
            {
                view.Row = settings;
                var group = (StorageGroup)view.Target;
                if (group.RenamableLabel != row.Label)
                {
                    _applying = true;
                    try { group.RenamableLabel = row.Label; }
                    finally { _applying = false; }
                }
                if (view.Pending == null && !Changed(view)) Restore(view);
            }
        }
    }

    private static LocalZone? GroupBinding(StorageGroup group) =>
        Groups.TryGetValue(group.loadID - int.MinValue, out var view) && ReferenceEquals(view.Target, group) ? view : null;

    internal static void GroupChanged(StorageGroup group)
    {
        if (_map != null && group.Map == _map && GroupBinding(group) is { } view) view.DirtyShelf = true;
    }

    internal static bool RenameGroup(StorageGroup group, string label)
    {
        if (_applying || !ReplicaClientManager.IsReplicaMap(group.Map) ||
            !group.Map.storageGroups.HasStorageGroup(group)) return true;
        if (Active(group.Map) && GroupBinding(group) is { } view && BoundGroup(group, view) &&
            label != group.RenamableLabel)
            SendShape(new() { Action = ZoneAction.GroupRename, ZoneId = view.Row.Id, Name = label,
                ExpectedMembers = view.Members });
        return false;
    }

    // Resolve group operations against the current storage list.
    private static string? ExecuteGroup(Map map, ReplicaZoneEdit edit)
    {
        string stale = RimText.Get("货架或联组成员已改变，请重新选择。");
        var manager = map.storageGroups;
        bool Taken(string name) => manager.HasGroupWithName(name) || map.zoneManager.AllZones.Any(z => z.label == name) ||
            map.haulDestinationManager.AllHaulDestinationsListForReading.OfType<Building_Storage>().Any(b => b.label == name);
        StorageGroup? group = null;
        if (edit.ZoneId >= 0)
        {
            group = manager.StorageGroupsForReading.SingleOrDefault(g => g.loadID == edit.ZoneId);
            if (group == null || !HostGroup(group, map) ||
                !group.members.Cast<Building_Storage>().Select(s => s.thingIDNumber).SequenceEqual(edit.ExpectedMembers))
                return stale;
        }
        switch (edit.Action)
        {
            case ZoneAction.GroupSettings:
                if (group == null) return stale;
                foreach (var member in group.members)
                {
                    var parent = member.ParentStoreSettings?.filter;
                    if (parent == null || edit.Allow.Any(name =>
                        DefDatabase<ThingDef>.GetNamedSilentFail(name) is not { } def || !parent.Allows(def)))
                        return RimText.Get("联组中有货架不支持所选物品。");
                }
                return ExecuteStorage(group, edit);
            case ZoneAction.GroupRename:
                if (group == null) return stale;
                string label = edit.Name.Trim();
                if (group.RenamableLabel == label) return null;
                if (Taken(label)) return RimText.Get("储存名称已被使用。");
                group.RenamableLabel = label;
                return null;
            case ZoneAction.ShelfUnlink:
                if (group == null) return stale;
                var ids = edit.ShelfIds.ToHashSet();
                var leaving = group.members.Cast<Building_Storage>().Where(b => ids.Contains(b.thingIDNumber)).ToArray();
                if (leaving.Length != ids.Count) return stale;
                // SetStorageGroup preserves settings and dissolves singleton
                // groups. The final selected shelf may already be unlinked.
                foreach (var b in leaving)
                    if (b.storageGroup == group) b.SetStorageGroup(null);
                return null;
            case ZoneAction.ShelfLink:
                var all = map.haulDestinationManager.AllHaulDestinationsListForReading.OfType<Building_Storage>()
                    .ToDictionary(b => b.thingIDNumber);
                var shelves = new List<IStorageGroupMember>();
                foreach (int id in edit.ShelfIds)
                {
                    if (!all.TryGetValue(id, out var b) || !MemberOf(b, map, shelves.Count == 0 ? group : null))
                        return stale;
                    if (shelves.Count != 0 && ((IStorageGroupMember)b).StorageGroupTag != shelves[0].StorageGroupTag)
                        return RimText.Get("这些货架不能共享储存设置。");
                    shelves.Add(b);
                }
                if (group == null)
                {
                    string? name = edit.Name.Length == 0 ? null : edit.Name.Trim();
                    if (name != null && Taken(name)) return RimText.Get("储存名称已被使用。");
                    group = manager.NewGroup(name);
                    group.InitFrom(shelves[0]);
                }
                foreach (var shelf in shelves)
                    if (shelf.Group != group) shelf.SetStorageGroup(group);
                return null;
            default: return stale;
        }
    }
}

[HarmonyPatch(typeof(StorageGroup), nameof(StorageGroup.Notify_SettingsChanged))]
internal static class Patch_ReplicaShelfGroupChanged
{
    static void Postfix(StorageGroup __instance) => ReplicaZoneSync.GroupChanged(__instance);
}

[HarmonyPatch(typeof(StorageGroup), nameof(StorageGroup.RenamableLabel), MethodType.Setter)]
internal static class Patch_ReplicaShelfGroupRename
{
    static bool Prefix(StorageGroup __instance, string __0) => ReplicaZoneSync.RenameGroup(__instance, __0);
}
