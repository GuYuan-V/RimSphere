using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static Type WorkType(string name) =>
        typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica." + name, true)!;
    private static List<MapDeltaEvent> WorkSample(Map map)
    {
        var output = new List<MapDeltaEvent>();
        var type = WorkType("ReplicaWorkState");
        AccessTools.Method(type, "Sample").Invoke(Activator.CreateInstance(type), [map, output, 1f]);
        return MapDeltaEvent.DecodeList(MapDeltaEvent.EncodeList(output));
    }

    private static void SingleOrders(Map map)
    {
        var at = SingleCell(map);
        bool Apply(string name, int id = 0)
        {
            var cmd = new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateOrder, DefName = name,
                PackedCells = [RemoteCommandPacket.PackCell(at.x, at.z)],
                ClickedThingIds = id > 0 ? [id] : [] };
            var r = new BinaryPackReader(PacketRegistry.SerializePayload(cmd));
            return (bool)AccessTools.Method(typeof(RemoteControlHost), "ApplyWorkOrder")
                .Invoke(null, [map, at, RemoteCommandPacket.Read(ref r), new Designator_Cancel()])!;
        }
        var wall = DefDatabase<ThingDef>.GetNamed("Wall");
        var bp = GenConstruct.PlaceBlueprintForBuild(wall, at, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
        int old = bp.thingIDNumber;
        SingleAssert("REMOTE_CANCEL_SELECTED", Apply("CancelThing", old) && bp.Destroyed);
        if (bp.Spawned) bp.Destroy(DestroyMode.Cancel);
        var second = GenConstruct.PlaceBlueprintForBuild(wall, at, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
        int transitioned = second.thingIDNumber;
        if (!second.TryReplaceWithSolidThing(map.mapPawns.FreeColonistsSpawned.First(), out var created, out _) ||
            created is not Frame frame) throw new InvalidOperationException("No real construction frame.");
        SingleAssert("REMOTE_CANCEL_WRONG_FRAME", !Apply("CancelThing", old) && frame.Spawned);
        SingleAssert("REMOTE_CANCEL_TRANSITION", Apply("CancelThing", transitioned) && frame.Destroyed);
        if (frame.Spawned) frame.Destroy(DestroyMode.Cancel);
        var done = ThingMaker.MakeThing(wall, ThingDefOf.WoodLog);
        done.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(done, at, map);
        SingleAssert("REMOTE_CANCEL_PROTECTS_FINISHED", !Apply("CancelThing", transitioned) && done.Spawned);
        done.Destroy();
        SingleAssert("REMOTE_MINE_OPEN_GROUND", !Apply("Mine"));
        var rock = GenSpawn.Spawn(ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("MineableSteel")), at, map);
        SingleAssert("REMOTE_MINE", Apply("Mine") && map.designationManager.DesignationAt(at, DesignationDefOf.Mine) != null);
        SingleAssert("REMOTE_MINE_MASK", WorkSample(map).Any(e => e.Kind == MapDeltaEventKind.MiningPage && e.Label.Length != 0));
        SingleAssert("REMOTE_CANCEL_DRAG", Apply("Cancel") && map.designationManager.DesignationAt(at, DesignationDefOf.Mine) == null);
        SingleAssert("REMOTE_VEIN", Apply("MineVein") && map.designationManager.DesignationAt(at, DesignationDefOf.MineVein) != null);
        Apply("Cancel");
        rock.Destroy();
        var targets = new List<MapDeltaEvent>();
        AccessTools.Method(WorkType("ReplicaAlertNavigation"), "Capture")
            .Invoke(null, [map, new Alert_NeedColonistBeds(), 0, targets]);
        SingleAssert("BED_ALERT_PAWNS", targets.Any(t => t.ThingId > 0 && t.Kind == MapDeltaEventKind.AlertTarget));
    }

    private static void SingleEnergy(Map map)
    {
        var battery = SingleBuilding<Building>(map, "Battery");
        try
        {
            var comp = battery.GetComp<CompPowerBattery>();
            comp.SetStoredEnergyPct(.5f);
            map.powerNetManager.UpdatePowerNetsAndConnections_First();
            var events = WorkSample(map);
            var row = events.Single(e => e.Kind == MapDeltaEventKind.PowerDevice && e.ThingId == battery.thingIDNumber);
            SingleAssert("HOST_BATTERY_WD", row.IntValue == (int)Math.Round(comp.StoredEnergy));
            SingleAssert("HOST_GRID_STORED", events.Any(e => e.Kind == MapDeltaEventKind.PowerCircuit &&
                e.ThingId.ToString() == row.Label && int.Parse(e.Label) >= row.IntValue));
        }
        finally { battery.Destroy(); }
    }

    private static void MirrorWork(Map map, Pawn colonist, int remote)
    {
        void Receive(MapDeltaEvent e) => AccessTools.Method(typeof(Viewer), "ApplyDeltaEvent")
            .Invoke(null, [map, MapDeltaEvent.DecodeList(MapDeltaEvent.EncodeList([e])).Single()]);
        var cell = new IntVec3(12, 0, 13);
        int before = map.listerThings.AllThings.Count;
        DebugThingPlaceHelper.DebugSpawn(ThingDefOf.Steel, cell, 1, direct: true);
        SingleAssert("MIRROR_DEV_NO_LOCAL_SPAWN", map.listerThings.AllThings.Count == before);
        if (colonist.needs?.food is { } food)
        {
            Receive(new() { Kind = MapDeltaEventKind.NeedLevel, ThingId = remote, DefName = food.def.defName, IntValue = 3200 });
            AccessTools.Method(typeof(Need), "OffsetDebugPercent").Invoke(food, [.1f]);
            SingleAssert("MIRROR_DEV_NEED_AUTHORITY", Math.Abs(food.CurLevelPercentage - .32f) < .001f);
        }
        var bp = GenConstruct.PlaceBlueprintForBuild(DefDatabase<ThingDef>.GetNamed("Wall"), cell, map,
            Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
        new Designator_Cancel().DesignateThing(bp);
        SingleAssert("MIRROR_CANCEL_NO_LOCAL_MUTATION", bp.Spawned);
        if (bp.Spawned) bp.Destroy(DestroyMode.Vanish);
        int i = map.cellIndices.CellToIndex(cell);
        var bits = new byte[2048];
        bits[i / 4] = (byte)(1 << (2 * (i % 4)));
        Receive(new() { Kind = MapDeltaEventKind.MiningPage, Label = Convert.ToBase64String(bits) });
        SingleAssert("MIRROR_DIG_RESTORE", map.designationManager.DesignationAt(cell, DesignationDefOf.Mine) != null);
        Receive(new() { Kind = MapDeltaEventKind.MiningPage });
        SingleAssert("MIRROR_DIG_CLEAR", map.designationManager.DesignationAt(cell, DesignationDefOf.Mine) == null);
        const int lampId = 360002, cableId = 360003, batteryId = 360004;
        Building Spawn(string def, int id, ushort x)
        {
            Receive(new() { Kind = MapDeltaEventKind.ThingSpawned, DefName = def, ThingId = id,
                CellX = x, CellZ = 16, Flags = 8, IntValue = 1 });
            return map.listerThings.AllThings.OfType<Building>().Single(t => Viewer.TryGetRemoteId(t, out int n) && n == id);
        }
        var lamp = Spawn("StandingLamp", lampId, 16);
        var cable = Spawn("PowerConduit", cableId, 18);
        var battery = Spawn("Battery", batteryId, 20);
        void Supply(bool on)
        {
            var data = new ReplicaFields();
            data.Buildings.Add(new(lampId, -1, (byte)(on ? 79 : 77), 0, ""));
            AccessTools.Method(WorkType("ReplicaFieldSync"), "Apply").Invoke(null, [map, data]);
            var comp = lamp.GetComp<CompPowerTrader>();
            object? bolt = AccessTools.Field(typeof(CompPowerTrader), "overlayNeedsPower").GetValue(comp);
            SingleAssert(on ? "MIRROR_LAMP_ON" : "MIRROR_LAMP_OFF", comp.PowerOn == on &&
                lamp.GetComp<CompGlower>().Glows == on && (bolt == null) == on);
        }
        Supply(true);
        Supply(false);
        Receive(new() { Kind = MapDeltaEventKind.PowerCircuit, ThingId = cableId, IntValue = 10277, Label = "4794" });
        Receive(new() { Kind = MapDeltaEventKind.PowerDevice, ThingId = cableId, Label = cableId.ToString() });
        Receive(new() { Kind = MapDeltaEventKind.PowerDevice, ThingId = batteryId, IntValue = 120, Label = cableId.ToString() });
        var text = cable.GetComp<CompPower>().CompInspectStringExtra();
        SingleAssert("MIRROR_GRID_TOTALS", text.Contains("10277") && text.Contains("4794"));
        SingleAssert("MIRROR_BATTERY_CHARGE", Math.Abs(battery.GetComp<CompPowerBattery>().StoredEnergy - 120) < 0.1f);
        var alert = new RemoteAlertDto { Label = "Target" };
        Viewer.SyncedHostAlerts.Add(alert);
        Receive(new() { Kind = MapDeltaEventKind.AlertTarget, ThingId = remote, IntValue = 0 });
        Receive(new() { Kind = MapDeltaEventKind.AlertTarget, ThingId = batteryId, IntValue = 0 });
        var jump = AccessTools.Method(WorkType("ReplicaAlertNavigation"), "Jump");
        jump.Invoke(null, [map, alert]);
        SingleAssert("MIRROR_ALERT_PAWN", Find.Selector.IsSelected(colonist));
        jump.Invoke(null, [map, alert]);
        SingleAssert("MIRROR_ALERT_CYCLE", Find.Selector.IsSelected(battery));
        Find.Selector.ClearSelection();
        Viewer.SyncedHostAlerts.Clear();
        foreach (var id in new[] { lampId, cableId, batteryId })
            Receive(new() { Kind = MapDeltaEventKind.ThingDespawned, ThingId = id });
    }
}
