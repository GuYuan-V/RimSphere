using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>Native areas and editable zone settings on friendly replica maps.</summary>
internal static partial class ReplicaZoneSync
{
    private static readonly AccessTools.FieldRef<ZoneManager, Zone[]> ZoneGrid =
        AccessTools.FieldRefAccess<ZoneManager, Zone[]>("zoneGrid");
    private sealed record Cache(ReplicaZones.Layer Layer, ReplicaZones Packet);
    private static readonly ConditionalWeakTable<Map, Cache> Host = new();
    private static readonly Dictionary<int, LocalZone> Local = new();
    private static Cache? _applied;
    private static Map? _map;

    public static void Clear()
    {
        Local.Clear();
        Shelves.Clear();
        if (_map is { Disposed: false })
            foreach (int id in Groups.Keys.ToArray()) DropGroup(_map, id);
        Groups.Clear();
        Allowed.Clear();
        Assignments.Clear();
        PendingAssignments.Clear();
        _built = false;
        _applying = false;
        _nextPoll = 0;
        _applied = null;
        _map = null;
    }

    public static ReplicaZones Capture(Map map)
    {
        if (Host.TryGetValue(map, out var previous) && Matches(map, previous.Layer))
            return previous.Packet;

        var rows = new List<ReplicaZones.Row>();
        foreach (var zone in map.zoneManager.AllZones)
        {
            if (!Supported(zone)) continue;
            // Zone.Cells shuffles the game's list. Read the backing cells without mutating host state.
            var cells = new int[zone.CellCount];
            for (int i = 0; i < cells.Length; i++) cells[i] = map.cellIndices.CellToIndex(zone.cells[i]);
            Array.Sort(cells);
            var crop = zone as Zone_Growing;
            rows.Add(new(zone.ID, zone.RenamableLabel, Rgba(zone), zone.Hidden, crop != null,
                crop?.PlantDefToGrow?.defName ?? string.Empty, crop?.allowSow == true, crop?.allowCut == true,
                Priority(zone), cells, zone is Zone_Stockpile stock ? CaptureFilter(stock.settings.filter) : null));
        }
        var areas = map.areaManager;
        var layer = new ReplicaZones.Layer(map.Size.x, map.Size.z, CaptureArea(areas.Home),
            CaptureArea(areas.BuildRoof), CaptureArea(areas.NoRoof), rows.ToArray())
        {
            Areas = areas.AllAreas.OfType<Area_Allowed>().Select(a =>
                new ReplicaZones.Allowed(a.ID, a.Label, PackColor(a.Color), CaptureArea(a))).ToArray(),
            Assignments = CaptureAssignments(map).ToArray(),
            Groups = CaptureGroups(map),
            Shelves = map.haulDestinationManager.AllHaulDestinationsListForReading.OfType<Building_Storage>()
                .Where(b => IsShelf(b, map)).Select(b => new ReplicaZones.Shelf(b.thingIDNumber, b.def.defName,
                    (byte)b.settings.Priority, CaptureFilter(b.settings.filter))).ToArray()
        };
        var packet = ReplicaZones.Pack(layer);
        Host.AddOrUpdate(map, new Cache(layer, packet));
        return packet;
    }

    private static bool Supported(Zone zone) => zone.CellCount > 0 && zone is Zone_Growing or Zone_Stockpile;
    private static byte Priority(Zone zone) => zone is Zone_Stockpile stock ? (byte)stock.settings.Priority : (byte)0;
    private static int Rgba(Zone zone) => PackColor(zone.color);
    internal static int PackColor(Color32 c)
    {
        return c.r << 24 | c.g << 16 | c.b << 8 | c.a;
    }

    private static int[] CaptureArea(Area area)
    {
        var cells = new int[area.TrueCount];
        int i = 0;
        foreach (var cell in area.ActiveCells) cells[i++] = area.Map.cellIndices.CellToIndex(cell);
        return cells;
    }

    private static bool Matches(Area area, int[] cells)
    {
        if (area.TrueCount != cells.Length) return false;
        foreach (int index in cells)
            if (!area[index]) return false;
        return true;
    }

    // Compare membership as well as count so moving a zone without resizing it still syncs.
    private static bool Matches(Map map, ReplicaZones.Layer layer)
    {
        var areas = map.areaManager;
        if (layer.Width != map.Size.x || layer.Height != map.Size.z || !Matches(areas.Home, layer.Home) ||
            !Matches(areas.BuildRoof, layer.BuildRoof) || !Matches(areas.NoRoof, layer.NoRoof)) return false;
        var grid = ZoneGrid(map.zoneManager);
        int i = 0;
        foreach (Zone zone in map.zoneManager.AllZones)
        {
            if (!Supported(zone)) continue;
            if (i >= layer.Zones.Length) return false;
            var row = layer.Zones[i++];
            if (zone.ID != row.Id || zone.CellCount != row.Cells.Length || zone.Hidden != row.Hidden ||
                zone.RenamableLabel != row.Label || Rgba(zone) != row.Rgba || Priority(zone) != row.Priority ||
                (zone is Zone_Growing) != row.Growing) return false;
            if (zone is Zone_Growing crop && (crop.PlantDefToGrow?.defName != row.Plant ||
                crop.allowSow != row.AllowSow || crop.allowCut != row.AllowCut)) return false;
            if (zone is Zone_Stockpile stock && !Matches(stock.settings.filter, row.Filter)) return false;
            foreach (int index in row.Cells)
                if (grid[index] != zone) return false;
        }
        return i == layer.Zones.Length && ExtraMatches(map, layer);
    }

    // Rebuild zone membership before applying storage settings.
    public static void Apply(Map map, ReplicaZones? state)
    {
        if (state == null || !ReplicaClientManager.IsReplicaMap(map) || !state.Fits(map.Size.x, map.Size.z)) return;
        if (_map != map) { Clear(); _map = map; }
        bool same = _applied != null && state.SameAs(_applied.Packet);
        var layer = same ? _applied!.Layer : state.Unpack();
        var areas = map.areaManager;
        // Spawning replica buildings can auto-expand Home after initial snapshot application.
        ApplyArea(areas.Home, layer.Home);
        ApplyArea(areas.BuildRoof, layer.BuildRoof);
        ApplyArea(areas.NoRoof, layer.NoRoof);
        if (!same) ApplyAllowed(map, layer.Areas);
        if (_built)
        {
            ApplyGroups(map, layer.Groups, same);
            ApplyShelves(map, layer.Shelves, same);
            ApplyAssignments(map, layer.Assignments, same);
        }
        if (same && Local.Count == layer.Zones.Length &&
            Local.Values.All(item => item.Zone.CellCount == item.Row.Cells.Length && !item.Refresh)) return;

        var selected = Find.Selector.SelectedZone;
        int? reselect = null;
        // Remove changed footprints first so a cell can transfer between zones in one update.
        var incoming = layer.Zones.ToDictionary(row => row.Id);
        var grid = ZoneGrid(map.zoneManager);
        foreach (var (id, old) in Local.ToArray())
        {
            if (incoming.TryGetValue(id, out var row) && row.Growing == old.Row.Growing &&
                row.Rgba == old.Row.Rgba && old.Zone.CellCount == row.Cells.Length &&
                row.Cells.AsSpan().SequenceEqual(old.Row.Cells)) continue;
            if (map.zoneManager.AllZones.Contains(old.Zone))
            {
                foreach (var c in old.Zone.cells)
                {
                    int index = map.cellIndices.CellToIndex(c);
                    if (grid[index] == old.Zone) grid[index] = null!;
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Zone);
                }
                if (old.Zone == selected) reselect = id;
                old.Zone.Deregister();
            }
            Local.Remove(id);
        }

        foreach (var row in layer.Zones)
        {
            if (Local.TryGetValue(row.Id, out var existing))
            {
                existing.Row = row;
                // Native UI input can happen between an incoming packet and our next poll.
                if (existing.Pending == null && !Changed(existing)) Restore(existing);
                continue;
            }
            // Things can arrive separately during progressive map creation. Retry a blocked footprint
            // on the next status without constructing a partial zone and churning it every second.
            if (!CanPlace(map, grid, row)) continue;
            Zone zone = row.Growing ? new MirrorGrowing(map.zoneManager) : new MirrorStockpile(map.zoneManager);
            int color = row.Rgba;
            zone.color = new Color32((byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color);
            var local = new LocalZone(zone, row);
            Restore(local);
            // As during vanilla load, populate the grid before registration so stockpile slots
            // are registered once. AddCell would generate tutorials, plant warnings and Home.
            foreach (int index in row.Cells)
            {
                var c = map.cellIndices.IndexToCell(index);
                zone.cells.Add(c);
                grid[index] = zone;
                map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Zone);
            }
            map.zoneManager.RegisterZone(zone);
            Local[row.Id] = local;
            if (reselect == row.Id && map == Find.CurrentMap)
                Find.Selector.Select(zone, playSound: false, forceDesignatorDeselect: false);
        }
        _applied = new Cache(layer, state);
    }

    private static bool CanPlace(Map map, Zone[] grid, ReplicaZones.Row row)
    {
        foreach (int index in row.Cells)
        {
            if (grid[index] != null) return false;
            var cell = map.cellIndices.IndexToCell(index);
            if (!row.Growing && map.haulDestinationManager.SlotGroupAt(cell) != null) return false;
            foreach (Thing t in map.thingGrid.ThingsListAt(cell))
                if (!t.def.CanOverlapZones) return false;
        }
        return true;
    }

    private static void ApplyArea(Area area, int[] cells)
    {
        if (Matches(area, cells)) return;
        // Clear invalidates the native overlay once. The frozen replica has no path or work jobs.
        area.Clear();
        foreach (int cell in cells) area.InnerGrid[cell] = true;
    }

    private static void Restore(LocalZone local)
    {
        if (local.Target is Building_Storage or StorageGroup)
        {
            if (local.Target is Building_Storage shelf && (!shelf.Spawned || shelf.storageGroup != null)) return;
            local.Refresh = false;
            local.Baseline = local.Row;
            var settings = ((IStoreSettingsParent)local.Target).GetStoreSettings();
            if ((byte)settings.Priority != local.Row.Priority)
                settings.Priority = (StoragePriority)local.Row.Priority;
            if (local.Row.Filter != null && !Matches(settings.filter, local.Row.Filter))
            {
                ProjectFilter(settings.filter, local.Row.Filter);
                local.Baseline = local.Row with { Filter = CaptureFilter(settings.filter) };
            }
            local.DirtyShelf = false;
            return;
        }
        var zone = local.Zone;
        var row = local.Row;
        local.Refresh = false;
        local.Baseline = row;
        zone.label = row.Label;
        if (zone.Hidden != row.Hidden)
        {
            _applying = true;
            try { zone.Hidden = row.Hidden; }
            finally { _applying = false; }
        }
        if (zone is MirrorGrowing crop)
        {
            var plant = DefDatabase<ThingDef>.GetNamedSilentFail(row.Plant);
            crop.MissingPlant = plant?.plant == null ? row.Plant : string.Empty;
            crop.SetPlantDefToGrow(plant?.plant != null ? plant : ThingDefOf.Plant_Potato);
            crop.allowSow = row.AllowSow;
            crop.allowCut = row.AllowCut;
            if (crop.MissingPlant.Length != 0)
                local.Baseline = row with { Plant = crop.PlantDefToGrow.defName };
        }
        else if (zone is MirrorStockpile stock)
        {
            if ((byte)stock.settings.Priority != row.Priority) stock.settings.Priority = (StoragePriority)row.Priority;
            if (row.Filter != null && !Matches(stock.settings.filter, row.Filter))
            {
                ProjectFilter(stock.settings.filter, row.Filter);
                // A locally missing mod def must never turn into a request to remove that item.
                local.Baseline = row with { Filter = CaptureFilter(stock.settings.filter) };
            }
            stock.FilterChanged = false;
        }
    }

    // Use the real native controls. Their setters and designators forward remote orders.
    private sealed class MirrorGrowing(ZoneManager manager) : Zone_Growing(manager)
    {
        public string MissingPlant = string.Empty;
        public override void Delete(bool playSound) => ZoneInput(this, ZoneAction.Delete);
        public override string GetInspectString()
        {
            if (MissingPlant.Length > 0) return string.Format(RimText.Get("本地缺少作物定义 {0}"), MissingPlant);
            return $"{PlantDefToGrow.LabelCap}  {"CommandAllowSow".Translate()} {(allowSow ? "✓" : "×")}  " +
                   $"{"CommandAllowCut".Translate()} {(allowCut ? "✓" : "×")}\n{base.GetInspectString()}";
        }
    }

    private sealed class MirrorStockpile(ZoneManager manager)
        : Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, manager), IStoreSettingsParent
    {
        public bool FilterChanged;
        void IStoreSettingsParent.Notify_SettingsChanged() => FilterChanged = true;
        public override void Delete(bool playSound) => ZoneInput(this, ZoneAction.Delete);
        public override string GetInspectString() =>
            base.GetInspectString() + "\n" + "Priority".Translate() + ": " + settings.Priority.Label().CapitalizeFirst();
    }
}
