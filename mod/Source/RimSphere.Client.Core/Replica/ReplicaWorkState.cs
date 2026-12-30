using System.Globalization;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

// Reliable event stream. A periodic baseline repairs missed callbacks and
// late joins, without running a second power simulation on the mirror.
internal sealed class ReplicaWorkState
{
    private readonly record struct Device(int Circuit, int Amount);
    private readonly record struct Reading(int Watts, int Stored);
    private readonly Dictionary<int, Device> _devices = [];
    private readonly Dictionary<int, Reading> _readings = [];
    private readonly Dictionary<int, byte[]> _mining = [];
    private float _refresh;
    private const int PageCells = 8192;

    internal void Refresh() => _refresh = 0;

    internal void Sample(Map map, List<MapDeltaEvent> output, float now)
    {
        bool full = now >= _refresh;
        if (full)
        {
            _refresh = now + 8;
            _devices.Clear();
            _readings.Clear();
        }
        try { SampleMining(map, output, full); }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] 采矿标记同步失败 {e}", 506321); }
        try { SamplePower(map, output); }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] 电网同步失败 {e}", 506322); }
    }

    private void SampleMining(Map map, List<MapDeltaEvent> output, bool full)
    {
        // Two bits per cell. Empty pages are also authoritative, e.g. after
        // cancelling a whole dig while another player is loading the snapshot.
        var pages = new Dictionary<int, byte[]>();
        Write(DesignationDefOf.Mine, 1);
        Write(DesignationDefOf.MineVein, 2);
        int count = map.cellIndices.NumGridCells;
        for (int start = 0; start < count; start += PageCells)
        {
            var data = pages.GetValueOrDefault(start) ?? Array.Empty<byte>();
            if (!full && _mining.TryGetValue(start, out var old) && data.AsSpan().SequenceEqual(old)) continue;
            _mining[start] = data;
            output.Add(new MapDeltaEvent { Kind = MapDeltaEventKind.MiningPage, IntValue = start,
                Label = Convert.ToBase64String(data) });
        }
        void Write(DesignationDef def, int flag)
        {
            foreach (var d in map.designationManager.designationsByDef[def])
            {
                if (!d.target.Cell.InBounds(map)) continue;
                int index = map.cellIndices.CellToIndex(d.target.Cell);
                int start = index / PageCells * PageCells;
                if (!pages.TryGetValue(start, out var bytes)) pages[start] = bytes = new byte[PageCells / 4];
                bytes[(index - start) / 4] |= (byte)(flag << ((index % 4) * 2));
            }
        }
    }

    private static void ApplyMining(Map map, MapDeltaEvent ev)
    {
        int start = ev.IntValue, count = map.cellIndices.NumGridCells;
        if (start < 0 || start >= count || start % PageCells != 0 || ev.Label.Length > 2732) return;
        var bytes = Convert.FromBase64String(ev.Label);
        if (bytes.Length != 0 && bytes.Length != PageCells / 4) return;
        int end = Math.Min(count, start + PageCells);
        var manager = map.designationManager;
        bool prevGuard = Control.WildlifeOrders.ApplyingHostDesignations;
        Control.WildlifeOrders.ApplyingHostDesignations = true;
        try
        {
            Restore(DesignationDefOf.Mine, 1);
            Restore(DesignationDefOf.MineVein, 2);
        }
        finally { Control.WildlifeOrders.ApplyingHostDesignations = prevGuard; }

        int Flags(int i) => bytes.Length == 0 ? 0 : bytes[(i - start) / 4] >> ((i % 4) * 2);
        void Restore(DesignationDef def, int flag)
        {
            var list = manager.designationsByDef[def];
            for (int n = list.Count - 1; n >= 0; --n)
            {
                var d = list[n];
                int i = map.cellIndices.CellToIndex(d.target.Cell);
                if (i >= start && i < end && (Flags(i) & flag) == 0) manager.RemoveDesignation(d);
            }
            if (bytes.Length == 0) return;
            for (int i = start; i < end; ++i)
            {
                if ((Flags(i) & flag) == 0) continue;
                var cell = map.cellIndices.IndexToCell(i);
                if (manager.DesignationAt(cell, def) == null) manager.AddDesignation(new Designation(cell, def));
            }
        }
    }

    private void SamplePower(Map map, List<MapDeltaEvent> output)
    {
        var circuits = new Dictionary<PowerNet, int>();
        foreach (var thing in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial))
        {
            if (thing is not Building { Spawned: true } b || b.GetComp<CompPower>() is not { } power) continue;
            int circuit = 0;
            if (power.PowerNet is { } net && !circuits.TryGetValue(net, out circuit))
            {
                circuit = net.transmitters.FirstOrDefault()?.parent.thingIDNumber ?? b.thingIDNumber;
                circuits.Add(net, circuit);
                var reading = new Reading(Rounded(net.CurrentEnergyGainRate() / CompPower.WattsToWattDaysPerTick),
                    Rounded(net.CurrentStoredEnergy()));
                if (!_readings.TryGetValue(circuit, out var last) || last != reading)
                {
                    _readings[circuit] = reading;
                    output.Add(new MapDeltaEvent { Kind = MapDeltaEventKind.PowerCircuit, ThingId = circuit,
                        IntValue = reading.Watts, Label = reading.Stored.ToString(CultureInfo.InvariantCulture) });
                }
            }
            int id = b.thingIDNumber;
            var device = new Device(circuit, power switch
            {
                CompPowerBattery battery => Rounded(battery.StoredEnergy),
                CompPowerTrader trader => Rounded(trader.PowerOutput),
                _ => 0
            });
            if (_devices.TryGetValue(id, out var prior) && prior == device) continue;
            _devices[id] = device;
            output.Add(new MapDeltaEvent { Kind = MapDeltaEventKind.PowerDevice, ThingId = id,
                IntValue = device.Amount, Label = circuit.ToString(CultureInfo.InvariantCulture) });
        }
        static int Rounded(float value) => (int)Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue);
    }

    private static readonly Dictionary<int, Device> Devices = [];
    private static readonly Dictionary<int, Reading> Readings = [];
    internal static void ClearViewer() { Devices.Clear(); Readings.Clear(); }
    internal static void Forget(int id) { Devices.Remove(id); Readings.Remove(id); }

    internal static void Apply(Map map, MapDeltaEvent ev)
    {
        if (!ReplicaClientManager.IsReplicaMap(map) || map != ReplicaClientManager.ActiveMap) return;
        if (ev.Kind == MapDeltaEventKind.MiningPage) { ApplyMining(map, ev); return; }
        if (ev.ThingId <= 0 || !int.TryParse(ev.Label, NumberStyles.None, CultureInfo.InvariantCulture, out int value)) return;
        if (ev.Kind == MapDeltaEventKind.PowerCircuit)
            Readings[ev.ThingId] = new(ev.IntValue, value);
        else if (ev.Kind == MapDeltaEventKind.PowerDevice &&
            ReplicaClientManager.TryResolveRemoteThing(ev.ThingId, out var t) && t is Building b && b.Map == map)
        {
            Devices[ev.ThingId] = new(value, ev.IntValue);
            if (b.GetComp<CompPower>() is CompPowerBattery battery && battery.Props.storedEnergyMax > 0)
                battery.SetStoredEnergyPct(Math.Clamp(ev.IntValue / battery.Props.storedEnergyMax, 0f, 1f));
            else if (b.GetComp<CompPower>() is CompPowerTrader trader)
                trader.PowerOutput = ev.IntValue;
        }
    }

    [HarmonyPatch(typeof(CompPower), nameof(CompPower.CompInspectStringExtra))]
    private static class Inspect
    {
        private static bool Prefix(CompPower __instance, ref string __result)
        {
            var b = __instance.parent;
            if (b.Map == null || b.Map != ReplicaClientManager.ActiveMap ||
                !ReplicaClientManager.TryGetRemoteId(b, out int id) || !Devices.TryGetValue(id, out var device)) return true;
            if (device.Circuit == 0) __result = "PowerNotConnected".Translate();
            else if (Readings.TryGetValue(device.Circuit, out var reading))
                __result = "PowerConnectedRateStored".Translate(reading.Watts.ToString(), reading.Stored.ToString());
            else return true;
            return false;
        }
    }
}
