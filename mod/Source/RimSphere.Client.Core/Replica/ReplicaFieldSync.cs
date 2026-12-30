using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

internal static class ReplicaFieldSync
{
    private static readonly AccessTools.FieldRef<CompPowerTrader, bool> Power =
        AccessTools.FieldRefAccess<CompPowerTrader, bool>("powerOnInt");
    private static readonly Action<CompPowerTrader> UpdatePowerOverlays =
        AccessTools.MethodDelegate<Action<CompPowerTrader>>(AccessTools.Method(typeof(CompPowerTrader), "UpdateOverlays"));
    private static readonly AccessTools.FieldRef<CompFlickable, bool> Switch =
        AccessTools.FieldRefAccess<CompFlickable, bool>("switchOnInt");
    internal static readonly AccessTools.FieldRef<CompFlickable, bool> Wanted =
        AccessTools.FieldRefAccess<CompFlickable, bool>("wantSwitchOn");
    private sealed class Cursor
    {
        internal int Plants, Buildings, Rooms, Dirt, People;
        internal readonly List<Plant> Sown = [];
        internal float NextPeople;
    }
    private static readonly ConditionalWeakTable<Map, Cursor> Cursors = new();
    private static bool _built;
    private static readonly Queue<ReplicaFields> Pending = new();
    private static readonly HashSet<int> InitializedBuildings = new();
    internal static bool Restoring { get; private set; }

    // Cycle through the game's indexed collections. A new subscriber must not
    // reset another viewer's progress on a large farm.
    private static IEnumerable<T> Page<T>(IReadOnlyList<T> values, int first, int count)
    {
        for (int i = 0, n = Math.Min(count, values.Count); i < n; i++)
            yield return values[(first + i) % values.Count];
    }
    private static int Advance(int first, int count, int size) =>
        size == 0 || count >= size ? 0 : (first + count) % size;

    // One baseline per host stream. Initial growth rides in the spawn record, so
    // the first live pulse doesn't have to resend the entire biome. A second
    // viewer's snapshot must not replace the first viewer's pending changes.
    internal sealed class WildPlants
    {
        private readonly Dictionary<int, (int Stage, int Health)> _sent = new();
        private int _next;
        private float _sampleAt;

        internal int SpawnValue(Thing thing)
        {
            if (thing is not Plant p) return thing.stackCount;
            try
            {
                float growth = p.Growth;
                if (!p.sown && float.IsFinite(growth))
                {
                    _sent.TryAdd(p.thingIDNumber, (ReplicaPlantState.VisualStage(growth, p.HarvestableNow),
                        p.def.useHitPoints ? p.HitPoints : -1));
                    float packedGrowth = ReplicaPlantState.QuantizeWildGrowth(
                        growth, p.def.plant?.harvestMinGrowth ?? 0f, p.HarvestableNow);
                    return ReplicaPlantState.Pack(packedGrowth, false);
                }
                return ReplicaPlantState.Pack(growth, p.sown);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 读取植物生长状态失败：{ex.Message}", 507781);
                return thing.stackCount;
            }
        }

        internal void Forget(int id) => _sent.Remove(id);

        internal void AppendChanges(Map map, ReplicaFields data, float now)
        {
            if (now < _sampleAt) return;
            _sampleAt = now + 0.95f;
            var plants = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
            int remaining = Math.Min(96, 8192 - data.Crops.Count);
            int budget = Math.Min(2048, plants.Count);
            for (int n = 0; n < budget && remaining > 0; n++)
            {
                if (_next >= plants.Count) _next = 0;
                if (plants[_next++] is not Plant { Spawned: true } p || p.Map != map) continue;
                int id = p.thingIDNumber;
                if (p.sown)
                {
                    _sent.Remove(id);
                    continue;
                }
                if (ReplicaHostSampler.IsFilteredDecorativeGroundcover(p, map)) continue;
                try
                {
                    float growth = p.Growth;
                    if (!float.IsFinite(growth)) continue;
                    int hp = p.def.useHitPoints ? p.HitPoints : -1;
                    var state = (ReplicaPlantState.VisualStage(growth, p.HarvestableNow), hp);
                    if (_sent.TryGetValue(id, out var last) && last == state) continue;
                    data.Crops.Add(new(id, Mathf.Clamp01(growth), Math.Max(0, p.Age), hp, false));
                    _sent[id] = state;
                    remaining--;
                }
                catch (Exception ex) { Log.WarningOnce($"[RimSphere] 野生植物读取失败：{ex.Message}", 507780); }
            }
        }
    }

    // Capture interactive building settings.
    public static ReplicaFields Capture(Map map, bool initial)
    {
        var c = initial ? new Cursor() : Cursors.GetValue(map, static _ => new Cursor());
        var data = new ReplicaFields();
        c.Sown.Clear();
        foreach (var obj in map.listerThings.ThingsInGroup(ThingRequestGroup.Plant))
            if (obj is Plant { sown: true, Spawned: true } p && p.Map == map) c.Sown.Add(p);
        int cropCount = initial ? 8192 : 1536;
        foreach (var plant in Page(c.Sown, c.Plants, cropCount))
        {
            float growth = plant.Growth;
            if (!float.IsFinite(growth)) continue;
            data.Crops.Add(new(plant.thingIDNumber, Mathf.Clamp01(growth), Math.Max(0, plant.Age),
                plant.def.useHitPoints ? plant.HitPoints : -1, plant.sown));
        }
        c.Plants = Advance(c.Plants, cropCount, c.Sown.Count);
        c.Sown.Clear();
        var buildings = map.listerBuildings.allBuildingsColonist;
        int buildingCount = initial ? 4096 : 1024;
        foreach (var b in Page(buildings, c.Buildings, buildingCount))
        {
            if (b == null || !b.Spawned || b.Map != map) continue;
            try
            {
                byte flags = 0;
                if (b.GetComp<CompPowerTrader>() is { } power) flags |= (byte)(1 | (power.PowerOn ? 2 : 0));
                if (b.GetComp<CompFlickable>() is { } flick)
                    flags |= (byte)(4 | (flick.SwitchIsOn ? 8 : 0) | (Wanted(flick) ? 64 : 0));
                float target = 0;
                if (b.GetComp<CompTempControl>() is { } temp && float.IsFinite(temp.TargetTemperature))
                {
                    flags |= 16;
                    target = temp.TargetTemperature;
                    if (temp.operatingAtHighPower) flags |= 128;
                }
                string crop = (b as Building_PlantGrower)?.GetPlantDefToGrow()?.defName ?? "";
                if (crop.Length is > 0 and <= 512) flags |= 32;
                data.Buildings.Add(new(b.thingIDNumber, b.def.useHitPoints ? b.HitPoints : -1, flags, target, crop));
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 读取建筑状态失败：{ex.Message}", 507772); }
        }
        c.Buildings = Advance(c.Buildings, buildingCount, buildings.Count);
        var rooms = map.regionGrid.AllRooms;
        foreach (var room in Page(rooms, c.Rooms, 512))
        {
            if (room.Dereferenced || room.UsesOutdoorTemperature || !float.IsFinite(room.Temperature)) continue;
            foreach (var cell in room.Cells)
            {
                if (!cell.InBounds(map)) continue;
                data.Rooms.Add(new(map.cellIndices.CellToIndex(cell), room.Temperature));
                break;
            }
        }
        c.Rooms = Advance(c.Rooms, 512, rooms.Count);
        var filth = map.listerThings.ThingsInGroup(ThingRequestGroup.Filth);
        foreach (var t in Page(filth, c.Dirt, 512))
            if (t is Filth { thickness: > 0 } f) data.Filth.Add(new(f.thingIDNumber, f.thickness));
        c.Dirt = Advance(c.Dirt, 512, filth.Count);
        if (initial || Time.realtimeSinceStartup >= c.NextPeople)
        {
            c.NextPeople = Time.realtimeSinceStartup + 2.8f;
            var people = map.mapPawns.FreeColonistsSpawned;
            int n = initial ? 12 : 3;
            foreach (var pawn in Page(people, c.People, n))
                ReplicaSocialSync.Capture(pawn, people, data);
            c.People = Advance(c.People, n, people.Count);
        }
        try { Compat.ComponentFields.Capture(map, data, initial); }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] 建筑和物品组件读取失败：{e.Message}", 509567); }
        return data;
    }

    public static void Clear()
    {
        Pending.Clear();
        InitializedBuildings.Clear();
        ReplicaSocialSync.Clear();
        _built = false;
        Restoring = false;
    }

    public static void OnBuilt(Map map)
    {
        _built = true;
        while (Pending.TryDequeue(out var data)) Apply(map, data);
    }

    private static T? Resolve<T>(Map map, int id) where T : Thing =>
        ReplicaClientManager.TryResolveRemoteThing(id, out var obj) && obj is T item && item.Spawned && item.Map == map ? item : null;

    // Restore fields without echoing commands to the host.
    public static void Apply(Map map, ReplicaFields? data)
    {
        if (data == null || map.Disposed || map != ReplicaClientManager.ActiveMap || !ReplicaClientManager.IsReplicaMap(map)) return;
        ReplicaSocialSync.Apply(data);
        if (!_built)
        {
            if (Pending.Count >= 8) Pending.Dequeue();
            Pending.Enqueue(data);
            return;
        }
        Restoring = true;
        try
        {
            foreach (var row in data.Crops)
            {
                if (Resolve<Plant>(map, row.Id) is not { } p) continue;
                try
                {
                    int stage = ReplicaPlantState.VisualStage(p.Growth, p.HarvestableNow);
                    bool changedSowing = p.sown != row.Sown;
                    p.sown = row.Sown;
                    if (p.Age != row.Age) p.Age = row.Age;
                    if (p.Growth != row.Growth) p.Growth = row.Growth;
                    if (row.Health > 0 && p.def.useHitPoints) p.HitPoints = row.Health;
                    if (changedSowing || stage != ReplicaPlantState.VisualStage(p.Growth, p.HarvestableNow))
                        p.DirtyMapMesh(map);
                }
                catch (Exception ex) { Log.WarningOnce($"[RimSphere] 作物状态更新失败：{ex.Message}", 507773); }
            }
            bool lighting = false;
            foreach (var row in data.Buildings)
            {
                if (Resolve<Building>(map, row.Id) is not { } b) continue;
                try
                {
                    bool dirty = row.Health > 0 && b.def.useHitPoints && b.HitPoints != row.Health;
                    if (dirty) b.HitPoints = row.Health;
                    bool powerChanged = !InitializedBuildings.Add(row.Id);
                    if ((row.State & 1) != 0 && b.GetComp<CompPowerTrader>() is { } power)
                    {
                        bool nextPower = (row.State & 2) != 0;
                        if (Power(power) != nextPower) { Power(power) = nextPower; dirty = true; powerChanged = true; }
                    }
                    if ((row.State & 4) != 0 && b.GetComp<CompFlickable>() is { } flick)
                    {
                        bool nextSwitch = (row.State & 8) != 0;
                        bool nextWant = (row.State & 64) != 0;
                        if (Switch(flick) != nextSwitch) { Switch(flick) = nextSwitch; dirty = true; powerChanged = true; }
                        if (Wanted(flick) != nextWant) { Wanted(flick) = nextWant; powerChanged = true; }
                    }
                    if ((row.State & 16) != 0 && b.GetComp<CompTempControl>() is { } temp)
                    {
                        temp.targetTemperature = row.Target;
                        temp.operatingAtHighPower = (row.State & 128) != 0;
                    }
                    if ((row.State & 32) != 0 && b is Building_PlantGrower grower &&
                        DefDatabase<ThingDef>.GetNamedSilentFail(row.CropDef) is { plant: not null } def &&
                        grower.GetPlantDefToGrow() != def) grower.SetPlantDefToGrow(def);
                    // Only rebuild power overlays and glow grids when power/flick state actually transitions
                    // (or on initial bind for this building) to prevent periodic 200+ ms stalls on large maps.
                    if (powerChanged && (row.State & 5) != 0)
                    {
                        if (b.GetComp<CompPowerTrader>() is { } supply) UpdatePowerOverlays(supply);
                        if (b.GetComp<CompGlower>() is { } light)
                        {
                            light.UpdateLit(map);
                            lighting = true;
                        }
                    }
                    if (dirty) b.DirtyMapMesh(map);
                }
                catch (Exception ex) { Log.WarningOnce($"[RimSphere] 建筑状态更新失败：{ex.Message}", 507774); }
            }
            if (lighting) map.glowGrid.GlowGridUpdate_First();
            foreach (var f in data.Filth)
                if (Resolve<Filth>(map, f.Id) is { } dirt && dirt.thickness != f.Thickness)
                {
                    dirt.thickness = Math.Clamp(f.Thickness, 1, Math.Max(1, dirt.def.filth.maxThickness));
                    dirt.DirtyMapMesh(map);
                }
            try { Compat.ComponentFields.Apply(map, data); }
            catch (Exception e) { Log.WarningOnce($"[RimSphere] 建筑和物品组件同步失败：{e.Message}", 509568); }
            foreach (var row in data.Rooms)
                if ((uint)row.Cell < (uint)map.cellIndices.NumGridCells &&
                    map.cellIndices.IndexToCell(row.Cell).GetRoom(map) is { UsesOutdoorTemperature: false } room)
                    room.Temperature = row.Degrees;
        }
        finally { Restoring = false; }
    }

    internal static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (ReplicaBuildingCommand.Resolve(map, cmd) is not { } b || cmd.PawnIds.Count != 0) return RimText.Get("建筑已移走。");
        switch (cmd.Label)
        {
            case "Crop" when b is Building_PlantGrower grower:
                var plant = DefDatabase<ThingDef>.GetNamedSilentFail(cmd.DefName);
                if (plant?.plant == null || !PlantUtility.CanSowOnGrower(plant, grower) ||
                    !Command_SetPlantToGrow.IsPlantAvailable(plant, map)) return RimText.Get("该建筑不能种植这种作物。");
                if (grower.GetPlantDefToGrow() == plant) return null;
                if ((grower.GetPlantDefToGrow()?.defName ?? "") != cmd.StuffDefName) return RimText.Get("作物刚刚已由其他人更改。");
                grower.SetPlantDefToGrow(plant);
                return null;
            case "Flick" when cmd.IntValue is 0 or 1 && b.GetComp<CompFlickable>() is { } flick:
                if (Wanted(flick) == (cmd.IntValue == 1)) return null;
                Wanted(flick) = cmd.IntValue == 1;
                FlickUtility.UpdateFlickDesignation(b);
                return null;
            case "Temperature" when cmd.IntValue is >= -11000 and <= 11000 &&
                b.GetComp<CompTempControl>() is { } temp:
                temp.TargetTemperature = cmd.IntValue == 0 ? 21f :
                    Math.Clamp(temp.TargetTemperature + cmd.IntValue / 1000f, -273.15f, 1000f);
                return null;
            default: return RimText.Get("这座建筑不支持此操作。");
        }
    }
}
