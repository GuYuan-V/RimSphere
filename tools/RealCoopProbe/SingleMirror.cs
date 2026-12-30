using HarmonyLib;
using RimSphere.Client.World;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

// Real Scribe component of the disposable test mod. Never included in RimSphere.
public sealed class ProbeJournal : GameComponent
{
    public int Progress;
    public ProbeJournal(Game game) { }
    public override void ExposeData() => Scribe_Values.Look(ref Progress, "probeProgress");
}

internal static partial class Trial
{
    private static Map? trackedFleckMap;
    private static int replayedLightning;
    private static void CountLightning(Map ___parent, FleckCreationData fleckData)
    {
        if (trackedFleckMap == ___parent && fleckData.def?.defName == "LightningGlow" &&
            Math.Abs(fleckData.spawnPosition.x - 30.5f) < .01f && Math.Abs(fleckData.spawnPosition.z - 30.5f) < .01f)
            replayedLightning++;
    }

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
            SingleStep("ADDICTION", SingleAddiction);
            // The shell cleanup in OpenReplicaFromSnapshot must not see the real
            // quicktest map. Only enable isolated-viewer mode after generation.
            AccessTools.Method(typeof(Viewer), "OpenReplicaFromSnapshot").Invoke(null, [MapSnapshotData.Decode(snap.Encode())]);
            var map = Viewer.ActiveMap!;
            if (map == null || !Viewer.IsReplicaMap(map) || map == home) { SingleAssert("MIRROR_OPEN", false); return; }
            shell.SetValue(null, Current.Game);
            SingleAssert("MIRROR_NO_ROGUE_RUINS", map.listerThings.AllThings.Count == 0 &&
                !map.AllCells.Any(c => map.roofGrid.RoofAt(c) != null));
            var queue = (Queue<Action>)AccessTools.Field(typeof(Viewer), "ProgressiveBuildQueue").GetValue(null)!;
            while (queue.TryDequeue(out var build)) build();
            AccessTools.Field(typeof(Viewer), "_buildingThings").SetValue(null, false);
            var fog = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaFogSync", true)!;
            AccessTools.Method(fog, "Apply").Invoke(null, [map, new byte[size * size / 8]]);
            Find.ColonistBar.MarkColonistsDirty();
            var original = map.mapPawns.FreeColonistsSpawned.Single();
            SingleStep("MIRROR_WORK", () => MirrorWork(map, original, look.ThingId));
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
                RunWorldMarkerChecks(colony, other);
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
            SingleStep("MIRROR_V619_REGRESSIONS", () => SingleMirrorRegressions(home, map));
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

    private static void SingleMirrorRegressions(Map home, Map replica)
    {
        // 1. Native bullet sprite resolution & decorative groundcover filter
        var shotRenderer = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaShotRenderer", true)!;
        var resolvedBullet = (ThingDef?)AccessTools.Method(shotRenderer, "ResolveProjectileDef").Invoke(null, ["Bullet_AssaultRifle"]);
        SingleAssert("MIRROR_NATIVE_BULLET", resolvedBullet?.graphicData != null && resolvedBullet.graphic?.MatSingle != null);

        var sampler = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaHostSampler", true)!;
        var filterFn = AccessTools.Method(sampler, "IsFilteredDecorativeGroundcover");
        var cell = SingleCell(home);
        var grass = (Plant)GenSpawn.Spawn(DefDatabase<ThingDef>.GetNamed("Plant_Grass"), cell, home);
        grass.sown = false;
        var berry = (Plant)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Plant_Berry"));
        berry.sown = false;
        var tree = (Plant)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Plant_TreeOak"));
        tree.sown = false;
        var rice = (Plant)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Plant_Rice"));
        rice.sown = true;
        bool prevSyncGrass = RimSphere.Client.RimSphereMod.Settings.SyncDecorativeWildPlants;
        try
        {
            RimSphere.Client.RimSphereMod.Settings.SyncDecorativeWildPlants = false;
            SingleAssert("MIRROR_GROUNDCOVER_FILTER",
                filterFn.Invoke(null, [grass, home]) is bool filtered && filtered == !GameplayGrass(grass) &&
                filterFn.Invoke(null, [berry, home]) is false &&
                filterFn.Invoke(null, [tree, home]) is false &&
                filterFn.Invoke(null, [rice, home]) is false);
        }
        finally
        {
            RimSphere.Client.RimSphereMod.Settings.SyncDecorativeWildPlants = prevSyncGrass;
            if (grass.Spawned) grass.Destroy(DestroyMode.Vanish);
        }

        // 2. A visitor generated independently by the viewer must match the host.
        Faction hostileFaction = Find.FactionManager.AllFactions.FirstOrDefault(f => f.HostileTo(Faction.OfPlayer)) ?? Faction.OfPirates;
        Pawn hostEnemy = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Drifter, hostileFaction,
            PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        Pawn repEnemy = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Drifter, hostileFaction,
            PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        var knife = (ThingWithComps)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("MeleeWeapon_Knife"), ThingDefOf.Steel);
        repEnemy.equipment?.DestroyAllEquipment();
        repEnemy.equipment?.AddEquipment(knife);
        repEnemy.health?.hediffSet?.hediffs.Clear();
        repEnemy.health?.hediffSet?.DirtyCache();
        try
        {
            GenSpawn.Spawn(hostEnemy, SingleCell(home), home);
            hostEnemy.equipment.DestroyAllEquipment();
            hostEnemy.apparel.DestroyAll();
            hostEnemy.inventory.innerContainer.ClearAndDestroyContents();
            var rifle = (ThingWithComps)ThingMaker.MakeThing(ThingDef.Named("Gun_AssaultRifle"));
            rifle.TryGetComp<CompQuality>().SetQuality(QualityCategory.Poor, null);
            hostEnemy.equipment.AddEquipment(rifle);
            var code = rifle.TryGetComp<CompBiocodable>();
            code?.CodeFor(hostEnemy);
            var pants = (Apparel)ThingMaker.MakeThing(ThingDef.Named("Apparel_Pants"), ThingDefOf.Cloth);
            pants.TryGetComp<CompQuality>().SetQuality(QualityCategory.Good, null);
            hostEnemy.apparel.Wear(pants);
            var meals = ThingMaker.MakeThing(ThingDef.Named("MealSurvivalPack"));
            meals.stackCount = 3;
            hostEnemy.inventory.innerContainer.TryAdd(meals);
            hostEnemy.skills.GetSkill(SkillDefOf.Shooting).levelInt = 19;
            HediffDef gunshotDef = DefDatabase<HediffDef>.GetNamed("Gunshot");
            var w1 = HediffMaker.MakeHediff(gunshotDef, hostEnemy, hostEnemy.RaceProps.body.corePart);
            w1.Severity = 7f;
            w1.sourceDef = rifle.def;
            w1.sourceToolLabel = "Probe";
            hostEnemy.health.AddHediff(w1);
            var ear = hostEnemy.RaceProps.body.AllParts.First(part => part.def.defName == "Ear");
            var missing = (Hediff_MissingPart)HediffMaker.MakeHediff(HediffDefOf.MissingBodyPart, hostEnemy, ear);
            missing.lastInjury = HediffDefOf.Cut;
            missing.IsFresh = true;
            hostEnemy.health.AddHediff(missing);

            var reg = AccessTools.Method(typeof(Viewer), "RegisterReplicaThing");
            var byId = (System.Collections.IDictionary)AccessTools.Field(typeof(Viewer), "PuppetsByRemoteId").GetValue(null)!;
            var byPawn = (System.Collections.IDictionary)AccessTools.Field(typeof(Viewer), "PuppetsByLocalPawn").GetValue(null)!;
            GenSpawn.Spawn(repEnemy, new IntVec3(25, 0, 25), replica);
            var pState = new Viewer.PuppetVisualState
            {
                RemoteThingId = hostEnemy.thingIDNumber, LocalPawn = repEnemy,
                CurrentDrawPos = repEnemy.DrawPos, TargetDrawPos = repEnemy.DrawPos,
                HealthPercent = 90, Flags = ReplicaHostilityFlags.Hostile
            };
            reg.Invoke(null, [hostEnemy.thingIDNumber, repEnemy]);
            byId[hostEnemy.thingIDNumber] = pState;
            byPawn[repEnemy] = pState;

            var syncType = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaPawnSync", true)!;
            var capture = AccessTools.Method(syncType, "Capture");
            var apply = AccessTools.Method(syncType, "Apply");
            var dmgType = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaDamageNumbers", true)!;
            var dmgList = (System.Collections.IList)AccessTools.Field(dmgType, "Entries").GetValue(null)!;
            dmgList.Clear();

            ReplicaPawns Transfer(bool initial)
            {
                var rows = (ReplicaPawns)capture.Invoke(null, [home, initial])!;
                var events = new List<MapDeltaEvent>();
                if (!initial)
                {
                    rows.AddProfileEvents(events);
                    foreach (var row in rows.Rows) row.Profile = [];
                }
                var snap = new MapSnapshotData { SizeX = 1, SizeZ = 1, TerrainGrid = [0], RoofGrid = [0],
                    FogGrid = [0], ColonyStatus = new() { Pawns = rows } };
                var result = MapSnapshotData.Decode(snap.Encode()).ColonyStatus!.Pawns!;
                foreach (var e in MapDeltaEvent.DecodeList(MapDeltaEvent.EncodeList(events))) result.AttachProfile(e);
                return result;
            }
            var firstSnap = Transfer(true);
            var enemyRow = firstSnap.Rows.SingleOrDefault(r => r.PawnId == hostEnemy.thingIDNumber);
            apply.Invoke(null, [replica, firstSnap]);
            SingleAssert("MIRROR_ENEMY_HEALTH", enemyRow?.Profile.Length > 0 &&
                repEnemy.health!.hediffSet!.hediffs.Any(h => h.def == gunshotDef && h.sourceToolLabel == "Probe") &&
                repEnemy.health.hediffSet.hediffs.OfType<Hediff_MissingPart>().Any(h =>
                    h.Part == ear && h.IsFresh && h.lastInjury == missing.lastInjury));
            SingleAssert("MIRROR_ENEMY_VITALS", hostEnemy.health.hediffSet.BleedRateTotal > 0f &&
                repEnemy.health!.hediffSet!.BleedRateTotal == hostEnemy.health.hediffSet.BleedRateTotal &&
                repEnemy.health.hediffSet.PainTotal == hostEnemy.health.hediffSet.PainTotal &&
                repEnemy.health.capacities.GetLevel(PawnCapacityDefOf.Hearing) ==
                    hostEnemy.health.capacities.GetLevel(PawnCapacityDefOf.Hearing));
            SingleAssert("MIRROR_ENEMY_PROFILE", hostEnemy.ageTracker.AgeBiologicalTicks / 60000 ==
                repEnemy.ageTracker.AgeBiologicalTicks / 60000 && hostEnemy.gender == repEnemy.gender &&
                repEnemy.skills.GetSkill(SkillDefOf.Shooting).levelInt == 19);
            SingleAssert("MIRROR_ENEMY_EQUIPMENT", repEnemy.equipment?.Primary?.def == rifle.def &&
                repEnemy.equipment.Primary.TryGetComp<CompQuality>().Quality == QualityCategory.Poor &&
                (code == null || repEnemy.equipment.Primary.TryGetComp<CompBiocodable>()?.CodedPawn == repEnemy));
            SingleAssert("MIRROR_ENEMY_APPAREL", repEnemy.apparel.WornApparel.Count == 1 &&
                repEnemy.apparel.WornApparel.Any(i => i.Stuff == pants.Stuff && i.def == pants.def &&
                i.TryGetComp<CompQuality>().Quality == QualityCategory.Good));
            SingleAssert("MIRROR_ENEMY_MEALS", repEnemy.inventory.innerContainer.Count == 1 &&
                repEnemy.inventory.innerContainer.Any(i => i.def == meals.def && i.stackCount == 3));

            var w2 = HediffMaker.MakeHediff(gunshotDef, hostEnemy, hostEnemy.RaceProps.body.corePart);
            w2.Severity = 11f;
            hostEnemy.health.AddHediff(w2);
            var delta1 = Transfer(false);
            apply.Invoke(null, [replica, delta1]);
            SingleAssert("MIRROR_DAMAGE_NUMBERS", dmgList.Count > 0);
            SingleStep("MIRROR_DAMAGE_FRAME", () =>
            {
                // Exercise the real batch handler. Change only the wire copy, never
                // the host pawn, and restore the unmodified row before later tests.
                var conditions = delta1.Rows.Single(r => r.PawnId == hostEnemy.thingIDNumber).Conditions;
                int i = conditions.FindIndex(h => h.DefName == gunshotDef.defName && !h.Permanent);
                var original = conditions[i];
                var handler = AccessTools.Method(typeof(Viewer), "ApplyDeltaBatch");
                CombatVisualEvent Hit(float damage) => new()
                {
                    Kind = CombatVisualKind.DamagePulse, SourceThingId = hostEnemy.thingIDNumber,
                    StartX = 25.5f, StartZ = 25.5f, TargetX = 25.5f, TargetZ = 25.5f, Value = damage
                };
                var frame = new ReplicaDeltaBatchPacket
                {
                    SettlementKey = Viewer.ActiveSettlementKey, Sequence = 100,
                    ColonyStatus = new() { Pawns = delta1 }, CombatVisuals = [Hit(2), Hit(3)]
                };
                try
                {
                    dmgList.Clear();
                    conditions[i] = original with { Severity = original.Severity + 5f };
                    handler.Invoke(null, [frame]);
                    SingleAssert("MIRROR_DAMAGE_BATCH_ONCE", dmgList.Count == 2 &&
                        repEnemy.health?.hediffSet?.hediffs.Any(h => h.def == gunshotDef && h.Severity == conditions[i].Severity) == true);
                    handler.Invoke(null, [frame]);
                    SingleAssert("MIRROR_DAMAGE_REPLAY", dmgList.Count == 2);
                    conditions[i] = original with { Severity = original.Severity + 6f };
                    frame.Sequence++;
                    frame.CombatVisuals.Clear();
                    handler.Invoke(null, [frame]);
                    SingleAssert("MIRROR_DAMAGE_NEXT_FALLBACK", dmgList.Count == 3);
                }
                finally
                {
                    conditions[i] = original;
                    apply.Invoke(null, [replica, delta1]);
                    AccessTools.Method(dmgType, "Clear").Invoke(null, null);
                }
            });
            missing.Tended(0.75f, 1f);
            hostEnemy.equipment.DestroyAllEquipment();
            hostEnemy.apparel.DestroyAll();
            hostEnemy.inventory.innerContainer.ClearAndDestroyContents();
            apply.Invoke(null, [replica, Transfer(false)]);
            SingleAssert("MIRROR_ENEMY_TEND", repEnemy.health!.hediffSet!.hediffs.OfType<Hediff_MissingPart>()
                .Any(h => h.Part == ear && h.TryGetComp<HediffComp_TendDuration>()?.tendTicksLeft > 0) &&
                repEnemy.health!.hediffSet!.BleedRateTotal == hostEnemy.health.hediffSet.BleedRateTotal);
            SingleAssert("MIRROR_ENEMY_STRIPPED", repEnemy.equipment?.Primary == null &&
                repEnemy.apparel.WornApparel.Count == 0 && repEnemy.inventory.innerContainer.Count == 0);

            hostEnemy.health.RemoveAllHediffs();
            bool sawClear = false;
            for (int p = 0; p < 5 && !sawClear; p++)
            {
                var d = Transfer(false);
                apply.Invoke(null, [replica, d]);
                sawClear = repEnemy.health!.hediffSet!.hediffs.Count == 0;
            }
            SingleAssert("MIRROR_ENEMY_HEAL_CLEAR", sawClear);
            SingleStep("MIRROR_CHANGES", () => SingleHealthEquipment(hostEnemy, repEnemy,
                initial => apply.Invoke(null, [replica, Transfer(initial)])));
            SingleStep("CAPTIVITY", () => SingleCaptivity(hostEnemy, repEnemy,
                initial => apply.Invoke(null, [replica, Transfer(initial)])));
            SingleStep("INDEPENDENT", () => SingleIndependent(hostEnemy, repEnemy,
                initial => apply.Invoke(null, [replica, Transfer(initial)])));
        }
        finally
        {
            if (hostEnemy.Spawned) hostEnemy.Destroy(DestroyMode.Vanish);
            if (repEnemy.Spawned) repEnemy.Destroy(DestroyMode.Vanish);
        }

        // 3. ModCatalogHelper + ServerConfigExport + Gizmo/Component scanning (exercises all active mods!)
        var helper = typeof(Viewer).Assembly.GetType("RimSphere.Client.UI.ModCatalogHelper", true)!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var catalog = (System.Collections.ICollection)AccessTools.Method(helper, "BuildCatalog")!.Invoke(null, [false])!;
        sw.Stop();
        var ids = catalog.Cast<object>().Select(m =>
            (string)AccessTools.Property(m.GetType(), "PackageId").GetValue(m)!).ToList();
        SingleAssert("MOD_CATALOG_SCAN", ids.Contains("brrainz.harmony") &&
            ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() == catalog.Count &&
            !ids.Contains("rimsphere.multiplayer") && sw.ElapsedMilliseconds < 2500);

        var activeMods = RimSphere.Client.MultiModScanner.CaptureActiveMods();
        var portable = new ServerConfigExport.PortableServerConfig
        {
            ServerName = "ProbeExport",
            RequiredMods = activeMods.Where(m => m.Category != ModCategory.ClientOptional).ToList(),
            ModPolicy = RimSphere.Client.MultiModScanner.BuildEffectivePolicy()
        };
        string json = ServerConfigExport.Serialize(portable, includePassword: false);
        bool okExport = ServerConfigExport.TryDeserialize(json, out var imported, out _) &&
            imported != null && imported.RequiredMods.Count == portable.RequiredMods.Count;
        SingleAssert("MOD_CONFIG_EXPORT_ROUNDTRIP", okExport);

        var colonist = home.mapPawns.FreeColonistsSpawned.FirstOrDefault();
        if (colonist != null)
        {
            var qCmd = new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.QueryGizmos, PawnIds = [colonist.thingIDNumber],
                RequestId = "probe-gizmo", MayControlHostPawns = true
            };
            var execGizmo = AccessTools.Method(typeof(RimSphere.Client.Control.RemoteControlHost), "ExecuteQueryGizmos");
            execGizmo.Invoke(null, [home, qCmd]);
            var project = AccessTools.Method(typeof(RimSphere.Client.Control.RemoteControlHost), "ProjectCommands");
            var projected = (IEnumerable<(Command, RemoteGizmoDescriptor)>)project.Invoke(null, [colonist])!;
            var keys = projected.Select(t => t.Item2.GizmoKey).ToArray();
            SingleAssert("MOD_GIZMO_SCAN", keys.Length > 0 && keys.All(k => !string.IsNullOrWhiteSpace(k)) &&
                keys.Distinct().Count() == keys.Length);
        }
        else SingleAssert("MOD_GIZMO_SCAN", false);

        // Environment Grids (GasGrid: all 4 gases, SnowGrid, SandGrid, PollutionGrid, GameConditions)
        var envSync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaEnvironmentSync", true)!;
        var envCap = AccessTools.Method(envSync, "Capture")!;
        var envApply = AccessTools.Method(envSync, "Apply")!;
        var envReset = AccessTools.Method(envSync, "ResetHostMap")!;
        var anyGasField = AccessTools.Field(typeof(GasGrid), "anyGasEverAdded")!;
        var activeCondsField = AccessTools.Field(typeof(GameConditionManager), "activeConditions")!;

        bool CanHoldSnow(IntVec3 c) =>
            c.InBounds(home) && c.InBounds(replica) &&
            home.edificeGrid[c] == null && replica.edificeGrid[c] == null &&
            (home.terrainGrid.TerrainAt(c)?.holdSnowOrSand ?? false) &&
            (replica.terrainGrid.TerrainAt(c)?.holdSnowOrSand ?? false);

        bool CanHoldSand(IntVec3 c)
        {
            if (!CanHoldSnow(c)) return false;
            var ht = home.terrainGrid.TerrainAt(c);
            var rt = replica.terrainGrid.TerrainAt(c);
            return ht != TerrainDefOf.Sand && ht != TerrainDefOf.SoftSand &&
                   rt != TerrainDefOf.Sand && rt != TerrainDefOf.SoftSand;
        }

        IntVec3 PickOverlap(Func<IntVec3, bool> pred, IntVec3 fallback, params IntVec3[] avoid)
        {
            for (int z = 5; z < 55; z++)
            {
                for (int x = 5; x < 55; x++)
                {
                    var c = new IntVec3(x, 0, z);
                    if (avoid.Contains(c)) continue;
                    if (pred(c)) return c;
                }
            }
            return fallback;
        }

        var cGas0 = new IntVec3(30, 0, 30);
        var cGas1 = new IntVec3(31, 0, 30);
        var cGas2 = new IntVec3(32, 0, 30);
        var cGas3 = new IntVec3(33, 0, 30);
        var cGasExp = new IntVec3(30, 0, 31);
        var cSnow = PickOverlap(CanHoldSnow, new IntVec3(34, 0, 30), cGas0, cGas1, cGas2, cGas3, cGasExp);
        var cSand = PickOverlap(CanHoldSand, new IntVec3(35, 0, 30), cGas0, cGas1, cGas2, cGas3, cGasExp, cSnow);
        var cPol = PickOverlap(
            c => !ModsConfig.BiotechActive || (home.pollutionGrid.CanPollute(c) && replica.pollutionGrid.CanPollute(c)),
            new IntVec3(36, 0, 30), cGas0, cGas1, cGas2, cGas3, cGasExp, cSnow, cSand);

        bool testSnow = CanHoldSnow(cSnow);
        bool testSand = ModsConfig.OdysseyActive && home.sandGrid != null && CanHoldSand(cSand);
        bool testPol = ModsConfig.BiotechActive && home.pollutionGrid != null && home.pollutionGrid.CanPollute(cPol) && replica.pollutionGrid.CanPollute(cPol);

        var prevGas0 = home.gasGrid.GetDirect(cGas0);
        var prevGas1 = home.gasGrid.GetDirect(cGas1);
        var prevGas2 = home.gasGrid.GetDirect(cGas2);
        var prevGas3 = home.gasGrid.GetDirect(cGas3);
        var prevGasExp = home.gasGrid.GetDirect(cGasExp);
        var origAnyGas = (bool)anyGasField.GetValue(home.gasGrid)!;
        var origConds = ((List<GameCondition>)activeCondsField.GetValue(home.gameConditionManager)!).ToList();
        var origRepConds = ((List<GameCondition>)activeCondsField.GetValue(replica.gameConditionManager)!).ToList();
        float origSnow = home.snowGrid.GetDepth(cSnow);
        float origSand = ModsConfig.OdysseyActive && home.sandGrid != null ? home.sandGrid.GetDepth(cSand) : 0f;
        bool origPol = ModsConfig.BiotechActive && home.pollutionGrid != null && home.pollutionGrid.IsPolluted(cPol);
        try
        {
            // Clear any prior cached host state left by SingleChecks earlier in this run.
            envReset.Invoke(null, [home]);

            home.gasGrid.SetDirect(cGas0, 0, 255, 0, 0); // ToxGas
            anyGasField.SetValue(home.gasGrid, true);
            home.gasGrid.SetDirect(cGas1, 255, 0, 0, 0); // BlindSmoke
            home.gasGrid.SetDirect(cGas2, 0, 0, 255, 0); // RotStink
            home.gasGrid.SetDirect(cGas3, 0, 0, 0, 255); // DeadlifeDust
            if (testSnow) home.snowGrid.SetDepth(cSnow, 0.8f);
            if (testSand) home.sandGrid!.SetDepth(cSand, 0.6f);
            if (testPol) home.pollutionGrid!.SetPolluted(cPol, true, silent: true);

            var falloutDef = DefDatabase<GameConditionDef>.GetNamedSilentFail("ToxicFallout");
            if (falloutDef != null)
            {
                var gc = GameConditionMaker.MakeCondition(falloutDef, 60000);
                gc.gameConditionManager = home.gameConditionManager;
                gc.suppressEndMessage = true;
                ((List<GameCondition>)activeCondsField.GetValue(home.gameConditionManager)!).Add(gc);
            }

            ReplicaEnvironment? WireRoundTrip(ReplicaEnvironment? src)
            {
                if (src == null) return null;
                using var w = new BinaryPackWriter();
                ReplicaColonyStatus.Write(w, new ReplicaColonyStatus { Environment = src });
                var r = new BinaryPackReader(w.WrittenSpan);
                return ReplicaColonyStatus.Read(ref r)?.Environment;
            }

            var envSnap = WireRoundTrip((ReplicaEnvironment?)envCap.Invoke(null, [home, true]));
            int i0 = home.cellIndices.CellToIndex(cGas0), i1 = home.cellIndices.CellToIndex(cGas1),
                i2 = home.cellIndices.CellToIndex(cGas2), i3 = home.cellIndices.CellToIndex(cGas3),
                iSnow = home.cellIndices.CellToIndex(cSnow), iSand = home.cellIndices.CellToIndex(cSand),
                iPol = home.cellIndices.CellToIndex(cPol);

            // Remap captured home-map cells onto the 60x60 offline replica map to verify Apply() directly.
            ReplicaEnvironment Remap(ReplicaEnvironment src)
            {
                var dst = new ReplicaEnvironment { Flags = src.Flags, Flags2 = src.Flags2 };
                foreach (var g in src.GasCells)
                {
                    var cell = home.cellIndices.IndexToCell(g.Cell);
                    if (cell.InBounds(replica)) dst.GasCells.Add(new GasCell(replica.cellIndices.CellToIndex(cell), g.Packed));
                }
                if ((src.Flags & ReplicaEnvironmentFlags.SnowFull) != 0 && src.SnowFullGrid.Length == home.cellIndices.NumGridCells)
                {
                    dst.SnowFullGrid = new byte[replica.cellIndices.NumGridCells];
                    if (cSnow.InBounds(replica)) dst.SnowFullGrid[replica.cellIndices.CellToIndex(cSnow)] = src.SnowFullGrid[iSnow];
                }
                if ((src.Flags & ReplicaEnvironmentFlags.SandFull) != 0 && src.SandFullGrid.Length == home.cellIndices.NumGridCells)
                {
                    dst.SandFullGrid = new byte[replica.cellIndices.NumGridCells];
                    if (cSand.InBounds(replica)) dst.SandFullGrid[replica.cellIndices.CellToIndex(cSand)] = src.SandFullGrid[iSand];
                }
                if ((src.Flags & ReplicaEnvironmentFlags.PollutionFull) != 0 && src.PollutionFullMask.Length == ((home.cellIndices.NumGridCells + 7) >> 3))
                {
                    dst.PollutionFullMask = new byte[(replica.cellIndices.NumGridCells + 7) >> 3];
                    if (cPol.InBounds(replica) && (src.PollutionFullMask[iPol >> 3] & (1 << (iPol & 7))) != 0)
                    {
                        int ri = replica.cellIndices.CellToIndex(cPol);
                        dst.PollutionFullMask[ri >> 3] |= (byte)(1 << (ri & 7));
                    }
                }
                dst.Conditions.AddRange(src.Conditions);
                return dst;
            }

            if (envSnap != null) envApply.Invoke(null, [replica, Remap(envSnap)]);

            bool capTox = envSnap != null && envSnap.GasCells.Any(g => g.Cell == i0 && ((g.Packed >> 8) & 0xFF) > 0);
            bool capOtherGas = envSnap != null &&
                envSnap.GasCells.Any(g => g.Cell == i1 && (g.Packed & 0xFF) > 0) &&
                envSnap.GasCells.Any(g => g.Cell == i2 && ((g.Packed >> 16) & 0xFF) > 0) &&
                envSnap.GasCells.Any(g => g.Cell == i3 && ((g.Packed >> 24) & 0xFF) > 0);
            bool capSnow = !testSnow || (envSnap != null && envSnap.SnowFullGrid.Length == home.cellIndices.NumGridCells && envSnap.SnowFullGrid[iSnow] > 5);
            bool capSand = !testSand || (envSnap != null && envSnap.SandFullGrid.Length == home.cellIndices.NumGridCells && envSnap.SandFullGrid[iSand] > 3);
            bool capPol = !testPol || (envSnap != null && envSnap.PollutionFullMask.Length > (iPol >> 3) && (envSnap.PollutionFullMask[iPol >> 3] & (1 << (iPol & 7))) != 0);
            bool capCond = falloutDef == null || (envSnap != null && envSnap.Conditions.Any(c => c.DefName == falloutDef.defName));

            bool okTox = capTox && replica.gasGrid.DensityAt(cGas0, GasType.ToxGas) > 0 && (bool)anyGasField.GetValue(replica.gasGrid)!;
            bool okOtherGas = capOtherGas &&
                replica.gasGrid.DensityAt(cGas1, GasType.BlindSmoke) > 0 &&
                replica.gasGrid.DensityAt(cGas2, GasType.RotStink) > 0 &&
                replica.gasGrid.DensityAt(cGas3, GasType.DeadlifeDust) > 0;
            bool okSnowSand = capSnow && capSand &&
                (!testSnow || replica.snowGrid.GetDepth(cSnow) > 0.3f) &&
                (!testSand || replica.sandGrid!.GetDepth(cSand) > 0.3f);
            bool okPol = capPol && (!testPol || replica.pollutionGrid.IsPolluted(cPol));
            bool okCond = capCond && (falloutDef == null || replica.gameConditionManager.ConditionIsActive(falloutDef));

            if (!okTox || !okOtherGas || !okSnowSand || !okPol || !okCond)
                Log($"MIRROR_ENV_DIAG snap={(envSnap != null)} capTox={capTox} repTox={replica.gasGrid.DensityAt(cGas0, GasType.ToxGas)} anyGas={(bool)anyGasField.GetValue(replica.gasGrid)!} capOther={capOtherGas} capSnow={capSnow} testSnow={testSnow} hSnow={home.snowGrid.GetDepth(cSnow):0.00} rSnow={replica.snowGrid.GetDepth(cSnow):0.00} capSand={capSand} testSand={testSand} hSand={(testSand ? home.sandGrid!.GetDepth(cSand) : -1f):0.00} rSand={(testSand ? replica.sandGrid!.GetDepth(cSand) : -1f):0.00} capPol={capPol} testPol={testPol} capCond={capCond} cSnow={cSnow} cSand={cSand} cPol={cPol}");

            SingleAssert("MIRROR_ENV_TOX_GAS", okTox);
            SingleAssert("MIRROR_ENV_ALL_GASES", okOtherGas);
            SingleAssert("MIRROR_ENV_SNOW_SAND", okSnowSand);
            SingleAssert("MIRROR_ENV_POLLUTION", okPol);
            SingleAssert("MIRROR_ENV_CONDITIONS", okCond);

            // Live delta: expand ToxGas to cGas0 + (0,0,1), clear cGas0, end ToxicFallout
            home.gasGrid.SetDirect(cGas0, 0u);
            home.gasGrid.SetDirect(cGasExp, 0, 200, 0, 0);
            if (falloutDef != null)
                ((List<GameCondition>)activeCondsField.GetValue(home.gameConditionManager)!).RemoveAll(c => c?.def == falloutDef);

            var envDelta = WireRoundTrip((ReplicaEnvironment?)envCap.Invoke(null, [home, false]));
            if (envDelta != null) envApply.Invoke(null, [replica, Remap(envDelta)]);
            bool okDelta = envDelta != null &&
                replica.gasGrid.DensityAt(cGas0, GasType.ToxGas) == 0 &&
                replica.gasGrid.DensityAt(cGasExp, GasType.ToxGas) > 0 &&
                (falloutDef == null || !replica.gameConditionManager.ConditionIsActive(falloutDef));
            if (!okDelta)
                Log($"MIRROR_ENV_DIAG delta={(envDelta != null)} flags={envDelta?.Flags} flags2={envDelta?.Flags2} gCount={envDelta?.GasCells.Count ?? -1} cCount={envDelta?.Conditions.Count ?? -1} rep0={replica.gasGrid.DensityAt(cGas0, GasType.ToxGas)} repExp={replica.gasGrid.DensityAt(cGasExp, GasType.ToxGas)} falloutActive={(falloutDef != null && replica.gameConditionManager.ConditionIsActive(falloutDef))}");
            SingleAssert("MIRROR_ENV_GAS_DELTA_CLEAR", okDelta);
        }
        finally
        {
            home.gasGrid.SetDirect(cGas0, prevGas0);
            home.gasGrid.SetDirect(cGas1, prevGas1);
            home.gasGrid.SetDirect(cGas2, prevGas2);
            home.gasGrid.SetDirect(cGas3, prevGas3);
            home.gasGrid.SetDirect(cGasExp, prevGasExp);
            replica.gasGrid.SetDirect(cGasExp, 0u);
            anyGasField.SetValue(home.gasGrid, origAnyGas);
            if (testSnow) home.snowGrid.SetDepth(cSnow, origSnow);
            if (testSand) home.sandGrid!.SetDepth(cSand, origSand);
            if (ModsConfig.BiotechActive && home.pollutionGrid != null) home.pollutionGrid.SetPolluted(cPol, origPol, silent: true);
            ((List<GameCondition>)activeCondsField.GetValue(home.gameConditionManager)!).Clear();
            ((List<GameCondition>)activeCondsField.GetValue(home.gameConditionManager)!).AddRange(origConds);
            ((List<GameCondition>)activeCondsField.GetValue(replica.gameConditionManager)!).Clear();
            ((List<GameCondition>)activeCondsField.GetValue(replica.gameConditionManager)!).AddRange(origRepConds);
            envReset.Invoke(null, [home]);
        }

        // Generic mod visual sync (Fleck burst + third-party visual MapComponent)
        var fleckSync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaModFleckSync", true)!;
        var fleckEnq = AccessTools.Method(fleckSync, "Enqueue")!;
        var fleckDrain = AccessTools.Method(fleckSync, "Drain")!;
        var fleckApply = AccessTools.Method(fleckSync, "Apply")!;
        var fleckReset = AccessTools.Method(fleckSync, "ResetHostMap")!;
        var lightningDef = DefDatabase<FleckDef>.GetNamedSilentFail("LightningGlow");
        if (lightningDef != null)
        {
            fleckReset.Invoke(null, [home]);
            var fd = FleckMaker.GetDataStatic(new IntVec3(30, 0, 30).ToVector3Shifted(), home, lightningDef, 2.0f);
            fleckEnq.Invoke(null, [home, fd]);
            var drained = (List<ReplicaFleckEvent>?)fleckDrain.Invoke(null, [home, null]);
            bool fleckOk = false;
            if (drained is { Count: > 0 })
            {
                using var fw = new BinaryPackWriter();
                var envF = new ReplicaEnvironment { Flags2 = ReplicaEnvironmentFlags2.HasFlecks };
                envF.Flecks.AddRange(drained);
                ReplicaColonyStatus.Write(fw, new ReplicaColonyStatus { Environment = envF });
                var fr = new BinaryPackReader(fw.WrittenSpan);
                var decF = ReplicaColonyStatus.Read(ref fr)?.Environment?.Flecks;
                if (decF is { Count: > 0 })
                {
                    trackedFleckMap = replica;
                    replayedLightning = 0;
                    try { fleckApply.Invoke(null, [replica, decF]); }
                    finally { trackedFleckMap = null; }
                    fleckOk = decF.Any(f => f.DefName == "LightningGlow") && replayedLightning == 1;
                }
            }
            SingleAssert("MIRROR_MOD_FLECK_SYNC", fleckOk);
            fleckReset.Invoke(null, [home]);
        }

        var godShieldComp = home.components?.FirstOrDefault(c => c?.GetType().FullName == "GodHandMod.MapComponent_GodProtection");
        if (godShieldComp != null)
        {
            var repShieldComp = replica.components?.FirstOrDefault(c => c?.GetType().FullName == "GodHandMod.MapComponent_GodProtection");
            var mcSync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaModMapCompSync", true)!;
            var mcCap = AccessTools.Method(mcSync, "Capture")!;
            var mcApply = AccessTools.Method(mcSync, "Apply")!;
            var mcReset = AccessTools.Method(mcSync, "ResetHostMap")!;
            var addShield = AccessTools.Method(godShieldComp.GetType(), "AddShield");
            var activeShieldsProp = AccessTools.Property(godShieldComp.GetType(), "ActiveShields");
            var origHostShields = ((System.Collections.IList)activeShieldsProp!.GetValue(godShieldComp)!).Cast<object>().ToList();
            var origRepShields = repShieldComp != null
                ? ((System.Collections.IList)activeShieldsProp.GetValue(repShieldComp)!).Cast<object>().ToList()
                : [];
            try
            {
                mcReset.Invoke(null, [home]);
                addShield?.Invoke(godShieldComp, [new IntVec3(30, 0, 30), 6.5f, 6000, true, 0f]);
                var captured = (List<ReplicaModMapComponent>?)mcCap.Invoke(null, [home, true, 0f, false]);
                bool mcOk = false;
                if (captured != null && repShieldComp != null)
                {
                    var match = captured.FirstOrDefault(x => x.TypeName == "GodHandMod.MapComponent_GodProtection");
                    if (match != null)
                    {
                        using var mw = new BinaryPackWriter();
                        var envM = new ReplicaEnvironment { Flags2 = ReplicaEnvironmentFlags2.HasMapComponents };
                        envM.MapComponents.Add(match);
                        ReplicaColonyStatus.Write(mw, new ReplicaColonyStatus { Environment = envM });
                        var mr = new BinaryPackReader(mw.WrittenSpan);
                        var decM = ReplicaColonyStatus.Read(ref mr)?.Environment?.MapComponents;
                        if (decM is { Count: > 0 })
                        {
                            mcApply.Invoke(null, [replica, decM]);
                            var repList = (System.Collections.IList)activeShieldsProp.GetValue(repShieldComp)!;
                            mcOk = repList.Count > origRepShields.Count;
                        }
                    }
                }
                SingleAssert("MIRROR_MOD_MAPCOMP_SYNC", mcOk);
            }
            finally
            {
                var hList = (System.Collections.IList)activeShieldsProp.GetValue(godShieldComp)!;
                hList.Clear();
                foreach (var s in origHostShields) hList.Add(s);
                if (repShieldComp != null)
                {
                    var rList = (System.Collections.IList)activeShieldsProp.GetValue(repShieldComp)!;
                    rList.Clear();
                    foreach (var s in origRepShields) rList.Add(s);
                }
                mcReset.Invoke(null, [home]);
            }
        }

        // Generic low-bandwidth Mote/Ethereal visual projection
        var visSync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaModVisualThingSync", true)!;
        var visCap = AccessTools.Method(visSync, "Capture")!;
        var visApply = AccessTools.Method(visSync, "Apply")!;
        var visClear = AccessTools.Method(visSync, "Clear")!;
        var visReset = AccessTools.Method(visSync, "ResetHostMap")!;
        var visCountProp = AccessTools.Property(visSync, "ActiveCount")!;
        var visHas = AccessTools.Method(visSync, "HasOverlay")!;
        var visResolveId = AccessTools.Method(visSync, "ResolveVisualId")!;

        ThingDef? probeMoteDef =
            DefDatabase<ThingDef>.GetNamedSilentFail("MoteGodJudgment") ??
            DefDatabase<ThingDef>.GetNamedSilentFail("Mote_PowerBeam") ??
            DefDatabase<ThingDef>.GetNamedSilentFail("Mote_PsycastPsychicEffect") ??
            DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                d != null && d.category == ThingCategory.Mote && d.graphicData != null &&
                typeof(Mote).IsAssignableFrom(d.thingClass) &&
                !typeof(MoteText).IsAssignableFrom(d.thingClass) &&
                !typeof(MoteBubble).IsAssignableFrom(d.thingClass) &&
                !typeof(MoteProgressBar).IsAssignableFrom(d.thingClass) &&
                !typeof(MoteLeaf).IsAssignableFrom(d.thingClass) &&
                !d.defName.StartsWith("Mote_Feedback", StringComparison.Ordinal) &&
                d.drawerType != DrawerType.None);

        Mote? spawnedMote1 = null;
        Mote? spawnedMote2 = null;
        try
        {
            visReset.Invoke(null, [home]);
            visClear.Invoke(null, null);

            if (probeMoteDef != null)
            {
                ReplicaEnvironment PackVis(object tuple)
                {
                    var upserts = (List<ReplicaVisualThing>?)tuple.GetType().GetField("Item1")!.GetValue(tuple);
                    var removed = (List<int>?)tuple.GetType().GetField("Item2")!.GetValue(tuple);
                    bool full = (bool)(tuple.GetType().GetField("Item3")!.GetValue(tuple) ?? false);
                    var e = new ReplicaEnvironment();
                    if (full) e.Flags2 |= ReplicaEnvironmentFlags2.VisualFull;
                    if (upserts is { Count: > 0 }) { e.VisualThings.AddRange(upserts); e.Flags2 |= ReplicaEnvironmentFlags2.HasVisualThings; }
                    if (removed is { Count: > 0 }) { e.RemovedVisualIds.AddRange(removed); e.Flags2 |= ReplicaEnvironmentFlags2.HasVisualRemovals; }
                    return e;
                }

                ReplicaEnvironment? WireVis(ReplicaEnvironment e)
                {
                    if (e.IsEmpty) return null;
                    using var vw = new BinaryPackWriter();
                    ReplicaColonyStatus.Write(vw, new ReplicaColonyStatus { Environment = e });
                    var vr = new BinaryPackReader(vw.WrittenSpan);
                    return ReplicaColonyStatus.Read(ref vr)?.Environment;
                }

                // Baseline capture seeds any pre-existing ambient/mod motes already on the map.
                var tBase = visCap.Invoke(null, [home, true, 99f, null])!;
                var eBase = WireVis(PackVis(tBase));
                if (eBase != null)
                    visApply.Invoke(null, [replica, eBase.VisualThings, eBase.RemovedVisualIds, (eBase.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0]);
                int baselineCount = (int)visCountProp.GetValue(null)!;

                // Spawn TWO simultaneous Motes (both have thingIDNumber == -1 in RimWorld!)
                Mote SpawnProbeMote(IntVec3 pos)
                {
                    var m = (Mote)ThingMaker.MakeThing(probeMoteDef);
                    m.exactPosition = pos.ToVector3Shifted();
                    m.Scale = 1.5f;
                    GenSpawn.Spawn(m, pos, home);
                    m.ForceSpawnTick(Find.TickManager.TicksGame - 60);
                    m.spawnRealTime = UnityEngine.Time.realtimeSinceStartup - 1f;
                    return m;
                }

                // Pick two unfogged cells (including Mote.unattachedDrawOffset so fog culling never hides the probe mote).
                IntVec3 drawOff = probeMoteDef.mote?.unattachedDrawOffset.ToIntVec3() ?? IntVec3.Zero;
                IntVec3 moteCell1 = SingleCell(home);
                IntVec3 moteCell2 = new IntVec3(moteCell1.x + 2, 0, moteCell1.z);
                for (int z = 10; z < home.Size.z - 55; z += 4)
                {
                    bool found = false;
                    for (int x = 10; x < home.Size.x - 10; x += 4)
                    {
                        var c1 = new IntVec3(x, 0, z);
                        var c2 = new IntVec3(x + 2, 0, z);
                        var d1 = c1 + drawOff;
                        var d2 = c2 + drawOff;
                        if (c1.InBounds(home) && c2.InBounds(home) && d1.InBounds(home) && d2.InBounds(home) &&
                            !d1.Fogged(home) && !d2.Fogged(home))
                        {
                            moteCell1 = c1;
                            moteCell2 = c2;
                            found = true;
                            break;
                        }
                    }
                    if (found) break;
                }

                spawnedMote1 = SpawnProbeMote(moteCell1);
                spawnedMote2 = SpawnProbeMote(moteCell2);
                int id1 = (int)visResolveId.Invoke(null, [spawnedMote1])!;
                int id2 = (int)visResolveId.Invoke(null, [spawnedMote2])!;
                bool idsOk = id1 < 0 && id2 < 0 && id1 != id2;
                bool inDrawBeforeDestroy = home.dynamicDrawManager.DrawThings.Count(t => t?.def == probeMoteDef) >= 2;

                var t1 = visCap.Invoke(null, [home, false, 100f, null])!;
                var e1 = WireVis(PackVis(t1));
                if (e1 != null)
                    visApply.Invoke(null, [replica, e1.VisualThings, e1.RemovedVisualIds, (e1.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0]);
                int activeAfterSpawn = (int)visCountProp.GetValue(null)!;
                bool hasDef = (bool)visHas.Invoke(null, [probeMoteDef.defName])!;

                // Idle unchanged capture must emit 0 upserts & 0 removals
                var t2 = visCap.Invoke(null, [home, false, 101f, null])!;
                var e2 = PackVis(t2);
                bool idleEmpty = e2.IsEmpty;

                // Despawn both motes -> capture must emit BOTH removals and restore baseline count
                spawnedMote1.Destroy(DestroyMode.Vanish);
                spawnedMote1 = null;
                spawnedMote2.Destroy(DestroyMode.Vanish);
                spawnedMote2 = null;
                var t3 = visCap.Invoke(null, [home, false, 102f, null])!;
                var e3 = WireVis(PackVis(t3));
                bool removedOk = e3 != null && e3.RemovedVisualIds.Contains(id1) && e3.RemovedVisualIds.Contains(id2);
                if (e3 != null)
                    visApply.Invoke(null, [replica, e3.VisualThings, e3.RemovedVisualIds, (e3.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0]);
                int activeAfterDespawn = (int)visCountProp.GetValue(null)!;

                bool visOk = idsOk && activeAfterSpawn == baselineCount + 2 && hasDef && idleEmpty && removedOk && activeAfterDespawn == baselineCount;
                if (!visOk)
                    Log($"MIRROR_VIS_DIAG def={probeMoteDef.defName} base={baselineCount} id1={id1} id2={id2} idsOk={idsOk} activeAfterSpawn={activeAfterSpawn} hasDef={hasDef} idleEmpty={idleEmpty} idleUp={e2.VisualThings.Count} idleRm={e2.RemovedVisualIds.Count} removedOk={removedOk} activeAfterDespawn={activeAfterDespawn} inDraw={inDrawBeforeDestroy}");
                SingleAssert("MIRROR_MOD_VISUAL_THING_SYNC", visOk);
            }
            else
            {
                SingleAssert("MIRROR_MOD_VISUAL_THING_SYNC", false);
            }
        }
        finally
        {
            if (spawnedMote1 is { Destroyed: false }) spawnedMote1.Destroy(DestroyMode.Vanish);
            if (spawnedMote2 is { Destroyed: false }) spawnedMote2.Destroy(DestroyMode.Vanish);
            visClear.Invoke(null, null);
            visReset.Invoke(null, [home]);
        }

        // Non-mote graphics use drawSize directly.
        ThingDef? singleGraphicMoteDef =
            DefDatabase<ThingDef>.GetNamedSilentFail("Mote_GodJudgmentFalling") ??
            DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d =>
                d != null && d.category == ThingCategory.Mote && d.graphicData != null &&
                d.graphicData.graphicClass != null &&
                !typeof(Graphic_Mote).IsAssignableFrom(d.graphicData.graphicClass) &&
                typeof(Mote).IsAssignableFrom(d.thingClass) &&
                !typeof(MoteText).IsAssignableFrom(d.thingClass) &&
                !typeof(MoteBubble).IsAssignableFrom(d.thingClass) &&
                !typeof(MoteProgressBar).IsAssignableFrom(d.thingClass) &&
                !typeof(MoteLeaf).IsAssignableFrom(d.thingClass) &&
                !d.defName.StartsWith("Mote_Feedback", StringComparison.Ordinal) &&
                d.drawerType != DrawerType.None);
        if (singleGraphicMoteDef != null)
        {
            Mote? scaleMote = null;
            try
            {
                visReset.Invoke(null, [home]);
                visClear.Invoke(null, null);
                IntVec3 drawOff = singleGraphicMoteDef.mote?.unattachedDrawOffset.ToIntVec3() ?? IntVec3.Zero;
                IntVec3 sCell = SingleCell(home);
                for (int z = 10; z < home.Size.z - 55; z += 4)
                {
                    bool found = false;
                    for (int x = 10; x < home.Size.x - 10; x += 4)
                    {
                        var c = new IntVec3(x, 0, z);
                        var d = c + drawOff;
                        if (c.InBounds(home) && d.InBounds(home) && !d.Fogged(home))
                        {
                            sCell = c;
                            found = true;
                            break;
                        }
                    }
                    if (found) break;
                }
                scaleMote = (Mote)ThingMaker.MakeThing(singleGraphicMoteDef);
                scaleMote.exactPosition = sCell.ToVector3Shifted();
                scaleMote.Scale = 20f;
                GenSpawn.Spawn(scaleMote, sCell, home);
                scaleMote.ForceSpawnTick(Find.TickManager.TicksGame - 60);
                scaleMote.spawnRealTime = UnityEngine.Time.realtimeSinceStartup - 1f;
                int scaleId = (int)visResolveId.Invoke(null, [scaleMote])!;
                var tScale = visCap.Invoke(null, [home, false, 110f, null])!;
                var upserts = (List<ReplicaVisualThing>?)tScale.GetType().GetField("Item1")!.GetValue(tScale);
                var hit = upserts?.FirstOrDefault(v => v.ThingId == scaleId);
                var expected = singleGraphicMoteDef.graphicData.drawSize;
                bool scaleOk = hit.HasValue &&
                    MathF.Abs(hit.Value.Width - Math.Max(0.05f, MathF.Abs(expected.x))) <= 0.15f &&
                    MathF.Abs(hit.Value.Height - Math.Max(0.05f, MathF.Abs(expected.y))) <= 0.15f;
                if (!scaleOk)
                    Log($"MIRROR_VIS_SCALE_DIAG def={singleGraphicMoteDef.defName} hasHit={hit.HasValue} got=({hit?.Width ?? -1f},{hit?.Height ?? -1f}) expected=({expected.x},{expected.y})");
                SingleAssert("MIRROR_MOD_VISUAL_SCALE", scaleOk);
            }
            finally
            {
                if (scaleMote is { Destroyed: false }) scaleMote.Destroy(DestroyMode.Vanish);
                visClear.Invoke(null, null);
                visReset.Invoke(null, [home]);
            }
        }

        // Quest sync + idle 0-byte dedup + host-authoritative dismiss/accept
        var qSync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaQuestSync", true)!;
        var qCap = AccessTools.Method(qSync, "Capture")!;
        var qApply = AccessTools.Method(qSync, "Apply")!;
        var qExec = AccessTools.Method(qSync, "Execute")!;
        var qReset = AccessTools.Method(qSync, "ResetHostMap")!;
        var qClear = AccessTools.Method(qSync, "Clear")!;
        var qFind = AccessTools.Method(qSync, "FindSynced")!;
        var hostComp = Current.Game?.GetComponent<RimSphere.Client.RimSphereGameComponent>();
        string origHostKey = hostComp?.SettlementKey ?? string.Empty;
        string hostKey = string.IsNullOrEmpty(origHostKey) ? "probe-home" : origHostKey;
        Quest? probeQuest = null;
        var prevShellProp = AccessTools.Field(typeof(Viewer), "_shellGame")!;
        var prevShell = prevShellProp.GetValue(null);
        try
        {
            if (hostComp != null && string.IsNullOrEmpty(origHostKey))
                hostComp.SettlementKey = hostKey;
            qReset.Invoke(null, [home]);
            qClear.Invoke(null, null);

            probeQuest = Quest.MakeRaw();
            probeQuest.name = "Probe Relic Quest";
            probeQuest.description = "Verify quest sync and remote accept.";
            probeQuest.challengeRating = 2;
            probeQuest.appearanceTick = Find.TickManager.TicksGame;
            probeQuest.acceptanceExpireTick = Find.TickManager.TicksGame + 60000;
            var choicePart = new QuestPart_Choice { quest = probeQuest };
            var rewardChoice = new QuestPart_Choice.Choice();
            var silverReward = new Reward_Items();
            var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
            silver.stackCount = 50;
            silverReward.items.Add(silver);
            rewardChoice.rewards.Add(silverReward);
            choicePart.choices.Add(rewardChoice);
            probeQuest.AddPart(choicePart);
            Find.QuestManager.Add(probeQuest);

            ReplicaQuests? WireQuests(ReplicaQuests? src)
            {
                if (src == null) return null;
                using var qw = new BinaryPackWriter();
                ReplicaColonyStatus.Write(qw, new ReplicaColonyStatus { Quests = src });
                var qr = new BinaryPackReader(qw.WrittenSpan);
                return ReplicaColonyStatus.Read(ref qr)?.Quests;
            }

            // Capture on host (not in pure-coop shell) -> wire -> apply on replica (in pure-coop shell)
            prevShellProp.SetValue(null, null);
            var q1 = WireQuests((ReplicaQuests?)qCap.Invoke(null, [home, true]));
            var qIdle = (ReplicaQuests?)qCap.Invoke(null, [home, false]);
            bool idleOk = qIdle == null;

            prevShellProp.SetValue(null, Current.Game);
            if (q1 != null) qApply.Invoke(null, [replica, q1]);
            var synced1 = (ReplicaQuestEntry?)qFind.Invoke(null, [probeQuest.id]);
            bool snapOk = synced1 != null &&
                synced1.Name == "Probe Relic Quest" &&
                synced1.State == (byte)QuestState.NotYetAccepted &&
                synced1.Choices.Count == 1 &&
                synced1.Choices[0].RewardLines.Count > 0 &&
                synced1.Choices[0].RewardDefs.Contains("Silver");

            // Execute dismiss on host -> sync update to replica
            prevShellProp.SetValue(null, null);
            var dismissCmd = new RemoteCommandPacket
            {
                RequestId = "pq-dismiss",
                SettlementKey = hostKey,
                Kind = RemoteCommandKind.EditQuest,
                Label = "dismiss",
                IntValue = -1
            };
            dismissCmd.ClickedThingIds.Add(probeQuest.id);
            string? dismissErr = (string?)qExec.Invoke(null, [home, dismissCmd]);
            var q2 = WireQuests((ReplicaQuests?)qCap.Invoke(null, [home, false]));
            prevShellProp.SetValue(null, Current.Game);
            if (q2 != null) qApply.Invoke(null, [replica, q2]);
            var synced2 = (ReplicaQuestEntry?)qFind.Invoke(null, [probeQuest.id]);
            bool dismissOk = dismissErr == null && probeQuest.dismissed && synced2 != null &&
                (synced2.Flags & ReplicaQuestFlags.Dismissed) != 0;

            // Execute accept (choice 0) on host -> sync Ongoing state to replica
            prevShellProp.SetValue(null, null);
            var acceptCmd = new RemoteCommandPacket
            {
                RequestId = "pq-accept",
                SettlementKey = hostKey,
                Kind = RemoteCommandKind.EditQuest,
                Label = "accept",
                IntValue = 0
            };
            acceptCmd.ClickedThingIds.Add(probeQuest.id);
            string? acceptErr = (string?)qExec.Invoke(null, [home, acceptCmd]);
            var q3 = WireQuests((ReplicaQuests?)qCap.Invoke(null, [home, false]));
            prevShellProp.SetValue(null, Current.Game);
            if (q3 != null) qApply.Invoke(null, [replica, q3]);
            var synced3 = (ReplicaQuestEntry?)qFind.Invoke(null, [probeQuest.id]);
            bool acceptOk = acceptErr == null && probeQuest.State == QuestState.Ongoing && synced3 != null &&
                synced3.State == (byte)QuestState.Ongoing;

            bool qAllOk = snapOk && idleOk && dismissOk && acceptOk;
            if (!qAllOk)
                Log($"MIRROR_QUEST_DIAG snapOk={snapOk} idleOk={idleOk} dismissOk={dismissOk} dismissErr='{dismissErr}' acceptOk={acceptOk} acceptErr='{acceptErr}' state={probeQuest.State}");
            SingleAssert("MIRROR_QUEST_SYNC", qAllOk);
        }
        finally
        {
            if (hostComp != null) hostComp.SettlementKey = origHostKey;
            prevShellProp.SetValue(null, prevShell);
            if (probeQuest != null && Find.QuestManager.Contains(probeQuest))
                Find.QuestManager.Remove(probeQuest);
            qClear.Invoke(null, null);
            qReset.Invoke(null, [home]);
        }

        // Generic standalone mod quest/progression state sync + XML ref scrubber
        var msSync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaModStateSync", true)!;
        var msSanitize = AccessTools.Method(msSync, "SanitizeXmlForReplica")!;
        var msCap = AccessTools.Method(msSync, "Capture")!;
        var msApply = AccessTools.Method(msSync, "Apply")!;
        var msReset = AccessTools.Method(msSync, "ResetHostMap")!;
        string? scrubbed = (string?)msSanitize.Invoke(null, ["<c><bookDef>DemoBook</bookDef><boundQuest>Quest_14</boundQuest><other>Pawn_7</other></c>"]);
        string? rejected = (string?)msSanitize.Invoke(null, ["<c><li Class=\"Verse.Pawn\">x</li></c>"]);
        bool scrubOk = scrubbed != null &&
            scrubbed.Contains("<bookDef>DemoBook</bookDef>", StringComparison.Ordinal) &&
            scrubbed.Contains("<boundQuest>null</boundQuest>", StringComparison.Ordinal) &&
            scrubbed.Contains("<other>null</other>", StringComparison.Ordinal) &&
            rejected == null;

        SingleAssert("MIRROR_MOD_SCRUB", scrubOk);
        var journal = Current.Game!.GetComponent<ProbeJournal>() ?? throw new InvalidOperationException("missing journal");
        int originalProgress = journal.Progress;
        string journalKey = "G:" + typeof(ProbeJournal).FullName;
        var prevShell2 = prevShellProp.GetValue(null);
        try
        {
            msReset.Invoke(null, [home]);
            prevShellProp.SetValue(null, null);
            journal.Progress = 135;
            float checkAt = 100f;
            List<ReplicaModMapComponent> CapturePages(bool initial)
            {
                var all = new List<ReplicaModMapComponent>();
                int maximumPages = 1 + (Current.Game.components.Count + Find.World.components.Count)
                    / ReplicaEnvironment.MaxModStateComponents;
                for (int page = 0; page < maximumPages; page++)
                {
                    var data = (List<ReplicaModMapComponent>?)msCap.Invoke(null, [home, initial && page == 0, checkAt]);
                    checkAt += 5f;
                    if (data == null) break;
                    if (data.Count > ReplicaEnvironment.MaxModStateComponents) throw new InvalidDataException("Journal overflow");
                    all.AddRange(data);
                    if (data.Count < ReplicaEnvironment.MaxModStateComponents) break;
                }
                return all;
            }
            var msCap1 = CapturePages(true);
            Log($"MIRROR_MOD_STATE components={msCap1.Count} limit={ReplicaEnvironment.MaxModStateComponents}");
            SingleAssert("MIRROR_MOD_STATE_INITIAL", msCap1.Count(c => c.TypeName == journalKey) == 1);
            SingleAssert("MIRROR_MOD_STATE_IDLE", CapturePages(false).All(c => c.TypeName != journalKey));
            SingleAssert("MIRROR_MOD_STATE_REJOIN", CapturePages(true).Count(c => c.TypeName == journalKey) == 1);
            journal.Progress = 246;
            var delta = CapturePages(false);
            if (delta?.SingleOrDefault(c => c.TypeName == journalKey) is { } update && update.TypeName == journalKey)
            {
                using var msw = new BinaryPackWriter();
                var envMs = new ReplicaEnvironment { Flags2 = ReplicaEnvironmentFlags2.HasModStateComponents };
                envMs.ModStateComponents.Add(update);
                ReplicaColonyStatus.Write(msw, new ReplicaColonyStatus { Environment = envMs });
                var msr = new BinaryPackReader(msw.WrittenSpan);
                var decMs = ReplicaColonyStatus.Read(ref msr)?.Environment?.ModStateComponents;
                journal.Progress = 0;
                prevShellProp.SetValue(null, Current.Game);
                msApply.Invoke(null, [replica, decMs]);
                SingleAssert("MIRROR_MOD_STATE_COMP_SYNC", journal.Progress == 246 && Scribe.mode == LoadSaveMode.Inactive);
            }
            else SingleAssert("MIRROR_MOD_STATE_DELTA", false);
        }
        finally
        {
            journal.Progress = originalProgress;
            prevShellProp.SetValue(null, prevShell2);
            msReset.Invoke(null, [home]);
        }
    }
}
