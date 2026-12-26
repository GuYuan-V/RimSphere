using HarmonyLib;
using RimSphere.Client.World;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static void SingleMirror(Map home)
    {
        var shell = AccessTools.Field(typeof(Viewer), "_shellGame");
        if (!checkSingle || !owner || shell.GetValue(null) != null || Current.Game == null ||
            !Environment.GetCommandLineArgs().Contains("-quicktest") || Verse.UI.screenWidth <= 520)
        { SingleAssert("MIRROR_GUARD", false); return; }
        var permissions = Viewer.CurrentPermissions;
        var wasVisible = Find.PlaySettings.showColonistBar;
        var clock = Find.TickManager.CurTimeSpeed;
        var portraits = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.TravelPortraits", true)!;
        var travel = typeof(Viewer).Assembly.GetType("RimSphere.Client.World.TravelSync", true)!;
        const int size = 60;
        const string key = "offline-mirror";
        var tile = home.Tile;
        int destination = (tile.tileId + 1) % tile.Layer.TilesCount;
        var coord = tile.Layer.LongLatOf(destination);
        var snap = new MapSnapshotData
        {
            SettlementKey = key, SettlementName = "Probe", SizeX = size, SizeZ = size,
            TerrainGrid = new ushort[size * size], RoofGrid = new ushort[size * size],
            FogGrid = new byte[size * size], HostTileLong = coord.x, HostTileLat = coord.y,
            HostTicksGame = Find.TickManager.TicksGame, HostTimeSpeed = 0
        };
        var defs = new Dictionary<string, ushort>();
        var source = home.mapPawns.FreeColonistsSpawned.First();
        var look = (CompactPawnLook)AccessTools.Method(portraits, "Capture").Invoke(null, [source, snap, defs])!;
        snap.Pawns.Add(look);
        snap.PawnStates.Add(new CompactPawnDelta { ThingId = look.ThingId, X = 29.5f, Z = 29.5f, Rotation = 2, HealthPercent = 100 });
        try
        {
            Find.PlaySettings.showColonistBar = true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            Find.Selector.ClearSelection();
            // The shell cleanup in OpenReplicaFromSnapshot must not see the real
            // quicktest map. Only enable isolated-viewer mode after generation.
            AccessTools.Method(typeof(Viewer), "OpenReplicaFromSnapshot").Invoke(null, [MapSnapshotData.Decode(snap.Encode())]);
            var map = Viewer.ActiveMap!;
            if (map == null || !Viewer.IsReplicaMap(map) || map == home) { SingleAssert("MIRROR_OPEN", false); return; }
            shell.SetValue(null, Current.Game);
            var queue = (Queue<Action>)AccessTools.Field(typeof(Viewer), "ProgressiveBuildQueue").GetValue(null)!;
            while (queue.TryDequeue(out var build)) build();
            AccessTools.Field(typeof(Viewer), "_buildingThings").SetValue(null, false);
            var fog = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaFogSync", true)!;
            AccessTools.Method(fog, "Apply").Invoke(null, [map, new byte[size * size / 8]]);
            Find.ColonistBar.MarkColonistsDirty();
            var original = map.mapPawns.FreeColonistsSpawned.Single();
            SingleAssert("WORLD_HOME_COORD", Viewer.ActiveParent is { Spawned: true } parent &&
                parent.Tile.tileId == destination && parent.Map == map && parent.SettlementKey == key);
            SingleStep("WORLD_REGISTRY", () =>
            {
                var paramsDto = SharedWorldSync.Capture(Find.World.info);
                SingleAssert("WORLD_PARAMS", paramsDto.SeedString == Find.World.info.seedString &&
                    paramsDto.PlanetCoverage == Find.World.info.planetCoverage &&
                    paramsDto.Temperature == (int)Find.World.info.overallTemperature);
                var colony = new SettlementInfoDto { SettlementKey = key, OwnerPlayerId = "host",
                    SettlementName = "ProbeRenamed", TileId = destination, LayerId = tile.Layer.LayerID };
                var other = new SettlementInfoDto { SettlementKey = "second", OwnerPlayerId = "other",
                    SettlementName = "Other", TileId = (destination + 1) % tile.Layer.TilesCount, LayerId = tile.Layer.LayerID };
                SharedWorldSync.SyncRemoteSettlements([colony, other], "viewer");
                var markers = Find.WorldObjects.AllWorldObjects.OfType<RemoteSettlement>().ToList();
                SingleAssert("WORLD_MARKER", markers.Count == 1 && markers[0].Tile.tileId == other.TileId &&
                    markers[0].Label == other.SettlementName && Viewer.ActiveParent!.SettlementLabel == colony.SettlementName);
                SharedWorldSync.SyncRemoteSettlements([colony], "viewer");
                SingleAssert("WORLD_REMOVE", !Find.WorldObjects.AllWorldObjects.OfType<RemoteSettlement>().Any() &&
                    Viewer.ActiveParent!.Spawned);
            });
            SingleAssert("MIRROR_GROUND", Find.ColonistBar.Entries.Count == 1 &&
                Find.ColonistBar.Entries.Single().pawn == original && Viewer.TryGetRemoteId(original, out var id) && id == look.ThingId);
            void Change(MapDeltaEventKind kind) =>
                AccessTools.Method(typeof(Viewer), "ApplyDeltaEvent").Invoke(null, [map, new MapDeltaEvent
                {
                    Kind = kind, ThingId = look.ThingId, DefName = snap.ResolveDef(look.KindDefIdx),
                    StuffDefName = snap.ResolveDef(look.RaceDefIdx), Flags = ReplicaHostilityFlags.PackSpawn(1, false),
                    CellX = 28, CellZ = 27, Rotation = 2, Label = look.DisplayName
                }]);
            void Send(TravelKind? state, bool locked = false)
            {
                var packet = new TravelStatePacket { SettlementKey = key, DefTable = snap.DefTable };
                if (state is { } kind)
                    packet.Groups.Add(new TravelGroupDto
                    {
                        Id = 911, Kind = kind, Label = "Trip", TileId = tile.tileId, LayerId = tile.Layer.LayerID,
                        Destination = destination, DestinationLayer = tile.Layer.LayerID, Progress = 32,
                        Pawns = [look], Locked = locked
                    });
                var copy = PacketRegistry.DeserializePayload(packet.Type, PacketRegistry.SerializePayload(packet));
                AccessTools.Method(travel, "Apply").Invoke(null, [copy]);
                AccessTools.Method(portraits, "Tick").Invoke(null, null);
            }
            TravelMarker[] Markers() => Find.WorldObjects.AllWorldObjects.OfType<TravelMarker>().ToArray();
            void CheckBar(string name, Pawn expected)
            {
                var bar = Find.ColonistBar.Entries;
                var layout = Find.ColonistBar.DrawLocs;
                SingleAssert(name, bar.Count == 1 && layout.Count == 1 &&
                    Find.ColonistBar.TryGetEntryAt(layout[0] + Find.ColonistBar.Size * 0.5f, out var hit) &&
                    hit.pawn == expected && bar[0].pawn == expected && !expected.Spawned &&
                    bar[0].map == null && bar[0].group == 0 && map.mapPawns.FreeColonistsSpawned.Count == 0 &&
                    !Viewer.TryGetRemoteId(expected, out _));
            }
            Send(TravelKind.Boarded);
            SingleAssert("MIRROR_NO_DUPLICATE", Find.ColonistBar.Entries.Count == 1 && original.Spawned);
            Change(MapDeltaEventKind.PawnDespawned);
            AccessTools.Method(portraits, "Tick").Invoke(null, null);
            CheckBar("MIRROR_BOARD", original);
            // Cold join: no ground entity and no in-memory passenger record.
            AccessTools.Method(portraits, "Clear").Invoke(null, null);
            Send(TravelKind.Flight);
            var passenger = Find.ColonistBar.Entries.Single().pawn;
            CheckBar("MIRROR_FLIGHT", passenger);
            var flight = Markers().Single();
            SingleAssert("MIRROR_MIDFLIGHT", passenger != original && passenger.def == source.def &&
                passenger.LabelShortCap.ToString() == look.DisplayName && flight.GetInspectString().Contains("32%") &&
                flight.GetGizmos().OfType<Command_Action>().Any(g => g.defaultLabel == "查看目的地"));
            Viewer.CurrentPermissions = ColonyPermissionFlags.View;
            Send(TravelKind.Caravan);
            CheckBar("MIRROR_CARAVAN", passenger);
            var marker = Markers().Single();
            bool Commands(bool disabled) =>
                marker.GetGizmos().OfType<Command_Action>().Count(g =>
                    (g.defaultLabel == "前往" || g.defaultLabel == "停止") && g.Disabled == disabled) == 2;
            SingleAssert("MIRROR_VIEW_ONLY", !flight.Spawned && Commands(true));
            Viewer.CurrentPermissions = ColonyPermissionFlags.DefaultCoopMember;
            SingleAssert("MIRROR_PERMITTED", Commands(false));
            Send(TravelKind.Caravan, true);
            SingleAssert("MIRROR_LOCKED", Commands(true));
            Change(MapDeltaEventKind.PawnSpawned);
            Send(null);
            SingleAssert("MIRROR_LANDING", Markers().Length == 0 && passenger.Spawned && passenger.Map == map &&
                passenger.Position == new IntVec3(28, 0, 27) && map.mapPawns.FreeColonistsSpawned.Single() == passenger &&
                Viewer.TryGetRemoteId(passenger, out int restoredId) && restoredId == look.ThingId &&
                Find.ColonistBar.Entries.Single().pawn == passenger);
            Change(MapDeltaEventKind.PawnDespawned);
            Send(TravelKind.Boarded);
            Send(null);
            SingleAssert("MIRROR_NO_STALE", Find.ColonistBar.Entries.Count == 0 && Markers().Length == 0);
            Change(MapDeltaEventKind.PawnSpawned);
            SingleAssert("MIRROR_LATE_LANDING", Find.ColonistBar.Entries.Single().pawn == passenger && passenger.Spawned);
            SingleStep("MIRROR_CARGO", () => SingleMirrorCargo(map));
        }
        finally
        {
            // No update tick may run with the quicktest save marked as a shell.
            shell.SetValue(null, null);
            Find.Selector.ClearSelection();
            if (!home.Disposed) Current.Game.CurrentMap = home;
            try { Viewer.CloseReplica(notifyServer: false); }
            finally
            {
                Viewer.CurrentPermissions = permissions;
                Find.PlaySettings.showColonistBar = wasVisible;
                Find.ColonistBar.MarkColonistsDirty();
                Find.TickManager.CurTimeSpeed = clock;
            }
            SingleAssert("MIRROR_RESTORED", !home.Disposed && Find.CurrentMap == home && !Viewer.HasActiveReplica &&
                !Viewer.ShouldIsolatePureCoopReplica);
        }
    }

    private static void SingleMirrorCargo(Map map)
    {
        if (singleCorpse == null || singlePacked == null) { SingleAssert("MIRROR_CARGO_FIXTURES", false); return; }
        var rows = new[] { singleCorpse with { X = 31, Z = 30 }, singlePacked with { X = 32, Z = 30 } };
        var status = new ReplicaColonyStatus { Cargo = ReplicaCargo.Page(1, 1, rows.OrderBy(r => r.Id)) };
        using var w = new BinaryPackWriter();
        ReplicaColonyStatus.Write(w, status);
        var reader = new BinaryPackReader(w.WrittenSpan);
        var page = ReplicaColonyStatus.Read(ref reader)!.Cargo!;
        var sync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaCargoSync", true)!;
        AccessTools.Method(sync, "Apply").Invoke(null, [map, page]);
        foreach (var row in rows)
        {
            var cell = new IntVec3(row.X, 0, row.Z);
            AccessTools.Method(sync, "MaterializeAt").Invoke(null, [map, cell]);
            var thing = cell.GetThingList(map).SingleOrDefault(t => Viewer.TryGetRemoteId(t, out int id) && id == row.Id);
            if (thing == null) { SingleAssert("MIRROR_MISSING_" + row.Type, false); continue; }
            Find.Selector.ClearSelection();
            Find.Selector.Select(thing);
            bool selected = Find.Selector.SingleSelectedThing == thing;
            if (row.Type == ReplicaCargo.Kind.Corpse)
                SingleAssert("MIRROR_CORPSE", selected && thing is Corpse c && c.InnerPawn.Dead &&
                    c.GetInspectTabs().Any(tab => tab is ITab_Pawn_Health) && c.timeOfDeath == row.Native?.DeathTick &&
                    Find.ColonistBar.Entries.Any(e => e.pawn == c.InnerPawn));
            else
                SingleAssert("MIRROR_PACKED", selected && thing is MinifiedThing packed &&
                    packed.InnerThing.def.defName == row.IconDef && !packed.InnerThing.Spawned &&
                    packed.InnerThing.Stuff?.defName == row.Native?.StuffDef);
        }
    }
}
