using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaZoneSync
{
    // Validate the requested cells on the host map.
    private static string? ExecuteShape(Map map, ReplicaZoneEdit edit)
    {
        if (edit.Cells.Length > 0 && edit.Cells[^1] >= map.cellIndices.NumGridCells) return RimText.Get("划区超出地图。");
        var cells = Array.ConvertAll(edit.Cells, i => map.cellIndices.IndexToCell(i));
        string name = edit.Name.Trim();
        var areas = map.areaManager;
        if (edit.Action is ZoneAction.HomeAdd or ZoneAction.HomeRemove or ZoneAction.IgnoreRoof)
        {
            foreach (var cell in cells)
                if (edit.Action == ZoneAction.IgnoreRoof)
                {
                    if (cell.Fogged(map)) continue;
                    areas.BuildRoof[cell] = false;
                    areas.NoRoof[cell] = false;
                }
                else areas.Home[cell] = edit.Action == ZoneAction.HomeAdd;
            return null;
        }
        if (edit.Action >= ZoneAction.AreaCreate)
        {
            var area = areas.AllAreas.OfType<Area_Allowed>().FirstOrDefault(a => a.ID == edit.ZoneId && a.Map == map);
            if (area == null && edit.Action != ZoneAction.AreaCreate) return RimText.Get("活动区已不存在。");
            switch (edit.Action)
            {
                case ZoneAction.AreaCreate:
                case ZoneAction.AreaCopy:
                    if (!areas.TryMakeNewAllowed(out var created)) return RimText.Get("活动区已达到上限。");
                    if (edit.Action == ZoneAction.AreaCopy)
                        foreach (var c in area!.ActiveCells) created[c] = true;
                    break;
                case ZoneAction.AreaDelete: area!.Delete(); break;
                case ZoneAction.AreaColor: area!.SetColor(UnpackColor(edit.Value)); break;
                case ZoneAction.AreaInvert: area!.Invert(); break;
                case ZoneAction.AreaRename:
                    if (areas.AllAreas.Any(a => a != area && a.Label == name)) return RimText.Get("活动区名称已被使用。");
                    area!.RenamableLabel = name;
                    break;
                case ZoneAction.AreaAdd:
                case ZoneAction.AreaRemove:
                    foreach (var c in cells) area![c] = edit.Action == ZoneAction.AreaAdd;
                    break;
                default: return RimText.Get("活动区操作无效。");
            }
            return null;
        }
        if (edit.Action is ZoneAction.CreateGrowing or ZoneAction.CreateStockpile)
            return Extend(map, null, cells, edit.Action == ZoneAction.CreateGrowing, (StorageSettingsPreset)edit.Value);

        var zone = map.zoneManager.AllZones.FirstOrDefault(z => z.ID == edit.ZoneId && z.Map == map);
        if (zone is not (Zone_Growing or Zone_Stockpile) || zone.CellCount == 0) return RimText.Get("目标区域已不存在。");
        switch (edit.Action)
        {
            case ZoneAction.Expand:
                return Extend(map, zone, cells, zone is Zone_Growing, StorageSettingsPreset.DefaultStockpile);
            case ZoneAction.Shrink:
                foreach (var cell in cells)
                    if (!cell.Fogged(map) && map.zoneManager.ZoneAt(cell) == zone) zone.RemoveCell(cell);
                if (zone.CellCount > 0) zone.CheckContiguous();
                break;
            case ZoneAction.Delete: zone.Delete(false); break;
            case ZoneAction.Hide: zone.Hidden = edit.Value != 0; break;
            case ZoneAction.Rename:
                if (map.zoneManager.AllZones.Any(z => z != zone && z.label == name) ||
                    map.storageGroups.HasGroupWithName(name)) return RimText.Get("区域名称已被使用。");
                zone.RenamableLabel = name;
                break;
            default: return RimText.Get("区域操作无效。");
        }
        return null;
    }

    // The native tool also changes Find.Selector.SelectedZone. Use its placement check
    // in the host map context, then register the connected shapes without hijacking host input.
    private static string? Extend(Map map, Zone? selected, IntVec3[] cells, bool growing, StorageSettingsPreset preset)
    {
        if (!ReferenceEquals(Find.CurrentMap, map)) return RimText.Get("划区地图已切换。");
        Designator_ZoneAdd? tool = growing
            ? DesignatorUtility.FindAllowedDesignator<Designator_ZoneAdd_Growing>()
            : preset == StorageSettingsPreset.DumpingStockpile
                ? DesignatorUtility.FindAllowedDesignator<Designator_ZoneAddStockpile_Dumping>()
                : DesignatorUtility.FindAllowedDesignator<Designator_ZoneAddStockpile_Resources>();
        if (tool == null) return RimText.Get("房主当前无法使用该划区工具。");
        var open = new HashSet<IntVec3>();
        foreach (var c in cells)
            if (map.zoneManager.ZoneAt(c) == null && tool.CanDesignateCell(c).Accepted) open.Add(c);
        if (open.Count == 0) return RimText.Get("没有可用的划区格子。");

        var pending = new Queue<IntVec3>();
        var parts = new List<List<IntVec3>>();
        foreach (var start in cells)
        {
            if (!open.Remove(start)) continue;
            bool touches = false;
            var part = new List<IntVec3>();
            pending.Enqueue(start);
            while (pending.Count != 0)
            {
                var c = pending.Dequeue();
                part.Add(c);
                foreach (var offset in GenAdj.CardinalDirections)
                {
                    var adjacent = c + offset;
                    if (open.Remove(adjacent)) pending.Enqueue(adjacent);
                    else if (selected != null && adjacent.InBounds(map) && map.zoneManager.ZoneAt(adjacent) == selected)
                        touches = true;
                }
            }
            if (selected == null || touches) parts.Add(part);
            if (selected == null && (parts.Count > 128 || parts.Count + map.zoneManager.AllZones.Count > ReplicaZones.MaxZones))
                return RimText.Get("划分出的区域过多，请缩小范围。");
        }
        if (parts.Count == 0) return RimText.Get("扩展格必须与目标区域相邻。");
        foreach (var part in parts)
        {
            var zone = selected;
            if (zone == null)
            {
                zone = growing ? new Zone_Growing(map.zoneManager) : new Zone_Stockpile(preset, map.zoneManager);
                map.zoneManager.RegisterZone(zone);
            }
            foreach (var cell in part) zone.AddCell(cell);
            if (selected == null && zone is Zone_Stockpile stock) stock.slotGroup.RemoveHaulDesignationOnStoredThings();
        }
        if (selected is Zone_Stockpile expanded) expanded.slotGroup.RemoveHaulDesignationOnStoredThings();
        return null;
    }
}
