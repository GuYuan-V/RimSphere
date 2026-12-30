using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaZoneSync
{
    private static bool BoundShelf(Building_Storage shelf, out int id)
    {
        id = 0;
        return Active(shelf.Map) && _built && shelf.Spawned &&
            ReplicaClientManager.TryGetRemoteId(shelf, out id) &&
            ReplicaClientManager.TryResolveRemoteThing(id, out var mapped) && ReferenceEquals(mapped, shelf) &&
            (shelf.storageGroup is { } g ? GroupBinding(g) is { } group && BoundGroup(g, group) :
                Shelves.TryGetValue(id, out var entry) && ReferenceEquals(entry.Target, shelf) && IsShelf(shelf, _map!));
    }

    internal static bool NameIndependent(IStorageGroupMember member, string name)
    {
        if (member is not Building_Storage b || !ReplicaClientManager.IsReplicaMap(b.Map)) return true;
        // The game's rename button creates a one-shelf group on first use.
        if (b.storageGroup == null && BoundShelf(b, out int id))
            SendShape(new() { Action = ZoneAction.ShelfLink, ZoneId = -1, ShelfIds = [id], Name = name });
        return false;
    }

    internal static IEnumerable<Gizmo> ShelfTools(Building_Storage shelf)
    {
        if (!BoundShelf(shelf, out _) || Find.CurrentMap != shelf.Map) yield break;
        var selected = Find.Selector.SelectedObjects.OfType<Building_Storage>().ToArray();
        if (selected.Length == 0 || selected[0] != shelf) yield break;
        // Do not use StorageGroupUtility's static tmpMembers: another selected
        // building can replace it before the command or dialog is confirmed.
        var group = shelf.storageGroup;
        var binding = group == null ? null : GroupBinding(group);
        var tag = ((IStorageGroupMember)shelf).StorageGroupTag;
        var ids = new List<int>();
        var link = new List<int>();
        bool canUnlink = group != null;
        string? reason = null;
        foreach (var item in selected)
        {
            if (((IStorageGroupMember)item).StorageGroupTag != tag || !BoundShelf(item, out int id))
            {
                reason = RimText.Get("请选择已同步且储存类型相同的货架。");
                canUnlink = false;
                break;
            }
            if (item.storageGroup != null && item.storageGroup != group)
                reason = RimText.Get("请先选择已有联组，再选择独立货架。跨组操作请先脱组。");
            if (item.storageGroup != group) canUnlink = false;
            ids.Add(id);
            if (item == shelf || item.storageGroup == null) link.Add(id);
        }
        var map = shelf.Map;
        string key = ReplicaClientManager.ActiveSettlementKey;
        void Send(ZoneAction action, int[] members)
        {
            if (!Active(map) || key != ReplicaClientManager.ActiveSettlementKey || shelf.storageGroup != group ||
                !BoundShelf(shelf, out _) || (group != null && !ReferenceEquals(GroupBinding(group), binding))) return;
            SendShape(new() { Action = action, ZoneId = binding?.Row.Id ?? -1,
                ExpectedMembers = binding?.Members ?? [], ShelfIds = members });
        }
        Command_Action Button(string label, Action action, string? disabled = null)
        {
            var button = new Command_Action
            {
                defaultLabel = label.Translate(), defaultDesc = (label + "Desc").Translate(),
                icon = ContentFinder<Texture2D>.Get("UI/Commands/" + label), action = action, groupable = false
            };
            if (disabled != null) button.Disable(disabled);
            else if (label != "SelectAllLinked" &&
                     !ReplicaClientManager.CurrentPermissions.CanPlanZones())
                button.Disable(RimText.Get("需要区域与储存权限。"));
            return button;
        }
        if (reason == null && link.Count < 2)
            reason = (selected.Length < 2 ? "LinkStorageDisabledSelectTwo" : "AlreadyLinked").Translate();
        yield return Button("LinkStorageSettings", () => Send(ZoneAction.ShelfLink, link.ToArray()), reason);
        if (group == null || binding == null) yield break;
        yield return Button("UnlinkStorageSettings", () => Send(ZoneAction.ShelfUnlink, ids.ToArray()),
            canUnlink ? null : RimText.Get("请只选择同一个联组中的货架。"));
        yield return Button("SelectAllLinked", () =>
        {
            if (!Active(map) || !BoundGroup(group, binding)) return;
            foreach (var member in group.members)
                if (!Find.Selector.IsSelected(member)) Find.Selector.Select(member, playSound: false);
        });
    }

    internal static bool RemoveLocal(StorageGroup group)
    {
        if (!ReplicaClientManager.IsReplicaMap(group.Map) || GroupBinding(group) is not { } view) return true;
        DropGroup(group.Map, view.Row.Id);
        return false;
    }
}

[HarmonyPatch(typeof(Dialog_RenameBuildingStorage_CreateNew), "OnRenamed")]
internal static class Patch_ReplicaShelfNameNew
{
    static bool Prefix(IStorageGroupMember ___building, string __0) => ReplicaZoneSync.NameIndependent(___building, __0);
}

[HarmonyPatch(typeof(StorageGroup), nameof(StorageGroup.RemoveMember))]
internal static class Patch_ReplicaShelfMemberRemoved
{
    static bool Prefix(StorageGroup __instance) => ReplicaZoneSync.RemoveLocal(__instance);
}

[HarmonyPatch(typeof(StorageGroupUtility), nameof(StorageGroupUtility.SetStorageGroup))]
internal static class Patch_ReplicaShelfSetGroup
{
    static bool Prefix(IStorageGroupMember __0) => __0 is not Building_Storage b || !ReplicaClientManager.IsReplicaMap(b.Map);
}
