using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaZoneSync
{
    private static bool Active(Map? map) => map == _map && ReplicaClientManager.CurrentReplica(map);

    private static void SendShape(ReplicaZoneEdit edit)
    {
        if (!Active(_map) || _applying) return;
        string? reason = null;
        if (!ReplicaClientManager.CurrentPermissions.CanPlanZones())
            reason = RimText.Get("房主尚未授予区域与储存权限。");
        else if (edit.Cells.Length > ReplicaZoneEdit.MaxEditCells)
            reason = string.Format(RimText.Get("单次划区最多支持 {0} 格。"), ReplicaZoneEdit.MaxEditCells);
        else if (!edit.RequiresPlanning || !edit.Valid())
            reason = RimText.Get("区域名称或操作无效。");
        else if (!RimSphereRuntime.IsConnected || !RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditZone,
            RequestId = Guid.NewGuid().ToString("N")[..12],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            ZoneEdit = edit
        })) reason = RimText.Get("区域指令发送失败，请检查连接。");
        if (reason != null) Messages.Message(reason, MessageTypeDefOf.RejectInput, false);
    }

    internal static bool ZoneInput(Zone zone, ZoneAction action, string name = "", int value = 0)
    {
        if (_applying || zone is not (MirrorGrowing or MirrorStockpile)) return true;
        if (Active(zone.Map))
            foreach (var (id, entry) in Local)
                if (entry.Target == zone)
                {
                    SendShape(new() { ZoneId = id, Action = action, Name = name, Value = value });
                    break;
                }
        return false;
    }

    internal static bool AreaInput(Area area, ZoneAction action, string name = "", int value = 0)
    {
        if (_applying || area is not Area_Allowed || !Active(area.areaManager?.map)) return true;
        foreach (var (id, local) in Allowed)
            if (local == area)
            {
                SendShape(new() { ZoneId = id, Action = action, Name = name, Value = value });
                break;
            }
        return false;
    }

    internal static void CreatedArea(AreaManager manager, Area_Allowed area, Area? copied)
    {
        if (_applying || !Active(manager.map)) return;
        // Do not keep a speculative area, or match it to a server ID by name.
        // The native copy dialog can safely finish writing into its detached scratch area.
        manager.AllAreas.Remove(area);
        if (copied != null) AreaInput(copied, ZoneAction.AreaCopy);
        else SendShape(new() { Action = ZoneAction.AreaCreate });
    }

    internal static Type? MirrorType(Type type)
    {
        if (_map == null || !Active(Find.CurrentMap)) return null;
        if (type == typeof(Zone_Growing)) return typeof(MirrorGrowing);
        return type == typeof(Zone_Stockpile) ? typeof(MirrorStockpile) : null;
    }

    // Translate a zone tool into map cells for the host.
    public static bool TryForwardDesignator(Designator designator, IEnumerable<IntVec3> cells)
    {
        ZoneAction? requested = designator switch
        {
            Designator_ZoneAdd_Growing => ZoneAction.CreateGrowing,
            Designator_ZoneAddStockpile => ZoneAction.CreateStockpile,
            Designator_ZoneDelete => ZoneAction.Shrink,
            Designator_AreaAllowedExpand => ZoneAction.AreaAdd,
            Designator_AreaAllowedClear => ZoneAction.AreaRemove,
            Designator_AreaHomeExpand => ZoneAction.HomeAdd,
            Designator_AreaHomeClear => ZoneAction.HomeRemove,
            Designator_AreaIgnoreRoof => ZoneAction.IgnoreRoof,
            _ => null
        };
        if (!requested.HasValue) return false;
        var map = Find.CurrentMap;
        if (!ReplicaClientManager.IsReplicaMap(map)) return false;
        if (!Active(map)) return true;
        var indices = cells.Where(c => c.InBounds(map)).Select(c => map.cellIndices.CellToIndex(c))
            .Distinct().Take(ReplicaZoneEdit.MaxEditCells + 1).Order().ToArray();
        if (indices.Length == 0) return true;
        var action = requested.Value;
        if (indices.Length > ReplicaZoneEdit.MaxEditCells)
        {
            Messages.Message(string.Format(RimText.Get("单次划区最多支持 {0} 格。"), ReplicaZoneEdit.MaxEditCells), MessageTypeDefOf.RejectInput, false);
            return true;
        }
        Zone? At(int i) => map.zoneManager.ZoneAt(map.cellIndices.IndexToCell(i));
        int id = 0;
        if (action == ZoneAction.Shrink)
        {
            // Stamp the specific remote zone for each subset. Stale erase strokes
            // must not remove a newly created zone on the same cells.
            foreach (var group in indices.GroupBy(At))
            {
                if (group.Key == null || (designator is Designator_ZoneDelete_Shrink &&
                    group.Key != Find.Selector.SelectedZone)) continue;
                if (TryZoneId(group.Key, out id))
                    SendShape(new() { Action = action, ZoneId = id, Cells = group.ToArray() });
            }
            return true;
        }
        if (action is ZoneAction.CreateGrowing or ZoneAction.CreateStockpile)
        {
            bool Compatible(Zone? z) => action == ZoneAction.CreateGrowing ? z is MirrorGrowing : z is MirrorStockpile;
            Zone? selected = Find.Selector.SelectedZone;
            var touched = indices.Select(At).Where(Compatible).Distinct().Take(2).ToArray();
            if (indices.Length == 1 && touched.Length == 1)
            {
                Find.Selector.ClearSelection();
                Find.Selector.Select(touched[0], playSound: false, forceDesignatorDeselect: false);
                return true;
            }
            if (!Compatible(selected)) selected = touched.Length == 1 ? touched[0] : null;
            indices = indices.Where(i => At(i) == null).ToArray();
            if (indices.Length == 0) return true;
            bool explicitExpand = designator is Designator_ZoneAddStockpile_Expand or Designator_ZoneAdd_Growing_Expand;
            if (selected != null && !explicitExpand)
            {
                // The architect tool starts a new zone when the stroke is separate
                // from an earlier selection. Only the explicit expand tool requires it.
                bool touches = false;
                foreach (var index in indices)
                {
                    var cell = map.cellIndices.IndexToCell(index);
                    foreach (var offset in GenAdj.CardinalDirections)
                    {
                        var n = cell + offset;
                        if (!n.InBounds(map) || map.zoneManager.ZoneAt(n) != selected) continue;
                        touches = true;
                        break;
                    }
                    if (touches) break;
                }
                if (!touches) selected = null;
            }
            if (selected != null && TryZoneId(selected, out id)) action = ZoneAction.Expand;
            else if (explicitExpand) return true;
        }
        else if (action is ZoneAction.AreaAdd or ZoneAction.AreaRemove)
        {
            var selected = Designator_AreaAllowed.SelectedArea;
            if (selected == map.areaManager.Home)
                action = action == ZoneAction.AreaAdd ? ZoneAction.HomeAdd : ZoneAction.HomeRemove;
            else
            {
                var area = Allowed.FirstOrDefault(pair => pair.Value == selected);
                if (area.Value == null) return true;
                id = area.Key;
            }
        }
        int preset = action == ZoneAction.CreateStockpile && designator is Designator_ZoneAddStockpile stock
            ? (int)AccessTools.FieldRefAccess<Designator_ZoneAddStockpile, StorageSettingsPreset>(stock, "preset") : 0;
        SendShape(new() { Action = action, ZoneId = id, Cells = indices, Value = preset });
        return true;
    }

    private static bool TryZoneId(Zone zone, out int id)
    {
        foreach (var pair in Local)
            if (pair.Value.Target == zone) { id = pair.Key; return true; }
        id = 0;
        return false;
    }
}

// Native 1.7 compares exact zone types during drag previews. Scope the substitution
// to this call only, as the game's designator instance is shared between maps.
[HarmonyPatch]
internal static class Patch_ReplicaZoneToolType
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(Designator_ZoneAdd), nameof(Designator_ZoneAdd.SelectedUpdate));
        yield return AccessTools.DeclaredMethod(typeof(Designator_ZoneAdd), nameof(Designator_ZoneAdd.CanDesignateCell));
    }
    public static void Prefix(ref Type ___zoneTypeToPlace, out Type? __state)
    {
        __state = null;
        if (ReplicaZoneSync.MirrorType(___zoneTypeToPlace) is not { } mirror) return;
        __state = ___zoneTypeToPlace;
        ___zoneTypeToPlace = mirror;
    }
    public static void Finalizer(ref Type ___zoneTypeToPlace, Type? __state)
    {
        if (__state != null) ___zoneTypeToPlace = __state;
    }
}

[HarmonyPatch(typeof(Zone), nameof(Zone.RenamableLabel), MethodType.Setter)]
internal static class Patch_ReplicaZoneRename
{
    public static bool Prefix(Zone __instance, string __0) => ReplicaZoneSync.ZoneInput(__instance, ZoneAction.Rename, __0 ?? "");
}

[HarmonyPatch(typeof(Zone), nameof(Zone.Hidden), MethodType.Setter)]
internal static class Patch_ReplicaZoneHide
{
    public static bool Prefix(Zone __instance, bool __0) => ReplicaZoneSync.ZoneInput(__instance, ZoneAction.Hide, value: __0 ? 1 : 0);
}

[HarmonyPatch(typeof(Area_Allowed), nameof(Area_Allowed.RenamableLabel), MethodType.Setter)]
internal static class Patch_ReplicaAreaRename
{
    public static bool Prefix(Area_Allowed __instance, string __0) =>
        ReplicaZoneSync.AreaInput(__instance, ZoneAction.AreaRename, __0 ?? "");
}

[HarmonyPatch(typeof(Area_Allowed), nameof(Area_Allowed.SetColor))]
internal static class Patch_ReplicaAreaColor
{
    public static bool Prefix(Area_Allowed __instance, Color __0) =>
        ReplicaZoneSync.AreaInput(__instance, ZoneAction.AreaColor, value: ReplicaZoneSync.PackColor(__0) | 255);
}

[HarmonyPatch(typeof(Area), nameof(Area.Delete))]
internal static class Patch_ReplicaAreaDelete
{
    public static bool Prefix(Area __instance) => ReplicaZoneSync.AreaInput(__instance, ZoneAction.AreaDelete);
}

[HarmonyPatch(typeof(Area), nameof(Area.Invert))]
internal static class Patch_ReplicaAreaInvert
{
    public static bool Prefix(Area __instance) => ReplicaZoneSync.AreaInput(__instance, ZoneAction.AreaInvert);
}

[HarmonyPatch(typeof(Dialog_ManageAreas), "DoAreaRow")]
internal static class Patch_ReplicaAreaRow
{
    internal static Area? Source;
    public static void Prefix(Area __1) => Source = __1;
    public static void Finalizer() => Source = null;
}

// Animals and Schedule can open UI Rethemed's own manager. It defers Copy
// until after drawing the row and creates an empty area before filling it.
// Forward the original source ID before TryMakeNewAllowed consumes the edit.
[HarmonyPatch]
internal static class Patch_ReplicaThemedAreaCopy
{
    private static readonly System.Reflection.MethodInfo? Copy =
        AccessTools.TypeByName("UIRethemed.Core.ManageAreasWindow")?.GetMethod("Copy",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public, null, [typeof(Area)], null);

    private static bool Prepare() => Copy?.ReturnType == typeof(void);
    private static System.Reflection.MethodBase TargetMethod() => Copy!;
    private static bool Prefix(Area __0) => ReplicaZoneSync.AreaInput(__0, ZoneAction.AreaCopy);
}

[HarmonyPatch(typeof(AreaManager), nameof(AreaManager.TryMakeNewAllowed))]
internal static class Patch_ReplicaAreaCreate
{
    public static void Postfix(AreaManager __instance, Area_Allowed __0, bool __result)
    {
        if (__result && __0 != null) ReplicaZoneSync.CreatedArea(__instance, __0, Patch_ReplicaAreaRow.Source);
    }
}
