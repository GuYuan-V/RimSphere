using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private static IEnumerator<bool>? travelSteps;

    private static void CheckSingleTravel(Map map)
    {
        travelSteps ??= ExerciseTravel(map).GetEnumerator();
        try
        {
            if (Now < singleLimit - 3000 && travelSteps.MoveNext()) return;
            if (Now >= singleLimit - 3000) SingleAssert("TRAVEL_TIMEOUT", false);
        }
        catch (Exception e)
        {
            var why = e.GetBaseException();
            Log($"TRAVEL_ERROR {why.Message} {why.StackTrace}");
            SingleAssert($"TRAVEL_EXCEPTION {why.GetType().Name}", false);
        }
        finally
        {
            if (Find.TickManager.Paused) Resume();
        }
        travelSteps.Dispose();
        travelSteps = null;
        Resume();
        SingleStep("MEDIA", () => CheckSingleMedia(map));
        FinishSingle();
    }

    // Only the disposable single-player probe calls this iterator. Let the game's
    // own skyfallers, world travel and cooldown advance between probe frames.
    private static IEnumerable<bool> ExerciseTravel(Map map)
    {
        const string key = "offline-travel-probe";
        var sync = typeof(ReplicaHostSampler).Assembly.GetType("RimSphere.Client.World.TravelSync", true)!;
        var capture = AccessTools.Method(sync, "Capture", [typeof(Map), typeof(string)]);
        var execute = AccessTools.Method(sync, "Execute", [typeof(Map), typeof(RemoteCommandPacket)]);
        List<TravelGroupDto> Groups()
        {
            var state = (TravelStatePacket)capture.Invoke(null, [map, key])!;
            var reader = new BinaryPackReader(PacketRegistry.SerializePayload(state));
            return TravelStatePacket.Read(ref reader).Groups;
        }
        RemoteCommandPacket Order(TravelGroupDto g, string action, int value = -1, int cell = -1) => new()
        {
            Kind = RemoteCommandKind.EditTravel, SenderPlayerId = "probe", SettlementKey = key,
            RequestId = Guid.NewGuid().ToString("N"), MayControlHostPawns = true,
            Label = action, DefName = g.Kind.ToString(), IntValue = value, Rotation = Rot4.East.AsByte,
            ClickedThingIds = [g.Id], PackedCells = [map.Tile.Layer.LayerID, g.Version, cell, g.TileId, g.LayerId]
        };
        string? Send(RemoteCommandPacket cmd)
        {
            // Register only for the synchronous call. No live connection is
            // present to keep a sampling session alive across game ticks.
            ReplicaHostSampler.OnStreamState(new ReplicaStreamStatePacket
                { SettlementKey = key, ShouldStream = true, ViewerCount = 1 });
            try { return (string?)execute.Invoke(null, [map, cmd]); }
            finally { ReplicaHostSampler.OnStreamState(new ReplicaStreamStatePacket { SettlementKey = key }); }
        }
        bool Run(string name, RemoteCommandPacket cmd)
        {
            var error = Send(cmd);
            if (error != null) Log($"TRAVEL_REJECTED {name} {error}");
            SingleAssert(name, error == null);
            return error == null;
        }
        if (!GenWorldClosest.TryFindClosestTile(map.Tile, t =>
                Find.WorldGrid.ApproxDistanceInTiles(map.Tile, t) is >= 7f and <= 13f &&
                !Find.World.Impassable(t) && t.LayerDef.canFormCaravans &&
                !Find.WorldObjects.AllWorldObjects.Any(o => o.Tile == t), out var away, 2048))
        {
            SingleAssert("TRAVEL_OPEN_TILE", false);
            yield break;
        }
        SingleStep("CARAVAN", () =>
        {
            var walker = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
                PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, forceNoGear: true, canGeneratePawnRelations: false));
            var party = CaravanMaker.MakeCaravan([walker], Faction.OfPlayer, away, addToWorldPawnsIfNotAlready: true);
            TravelGroupDto WalkGroup() => Groups().Single(g => g.Kind == TravelKind.Caravan && g.Id == party.ID);
            var cells = new List<PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(away, cells);
            var target = cells.First(t => !Find.World.Impassable(t) && party.CanReach(t));
            var move = Order(WalkGroup(), "Move", target.tileId);
            if (!Run("CARAVAN_MOVE", move)) return;
            SingleAssert("CARAVAN_MOVING", party.pather.Moving && WalkGroup().Destination == target.tileId);
            Run("CARAVAN_STOP", Order(WalkGroup(), "Stop"));
            SingleAssert("CARAVAN_STOPPED", !party.pather.Moving && WalkGroup().Destination == -1);
            SingleAssert("CARAVAN_REPLAY_BLOCKED", Send(move) != null && !party.pather.Moving);
            // Leave the landing tile free for the actual shuttle.
            party.Tile = target;
        });

        var def = DefDatabase<ThingDef>.GetNamedSilentFail("PassengerShuttle");
        var dlc = ModsConfig.ActiveModsInLoadOrder.Where(m => m.Official).Select(m => m.PackageId);
        Log($"TRAVEL_DLC active={ModsConfig.OdysseyActive} shuttle={def != null} official={string.Join(",", dlc)}");
        SingleAssert("ODYSSEY", ModsConfig.OdysseyActive && def != null);
        if (!ModsConfig.OdysseyActive || def == null) yield break;
        static bool CanPilot(Pawn candidate) => candidate.Spawned && !candidate.Downed && candidate.CanTakeOrder &&
            !StatDefOf.PilotingAbility.Worker.IsDisabledFor(candidate) &&
            candidate.GetStatValue(StatDefOf.PilotingAbility) > 0.1f;
        var candidates = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Downed && p.CanTakeOrder)
            .OrderByDescending(p => p.skills?.GetSkill(SkillDefOf.Intellectual)?.Level ?? 0).ToArray();
        var pilot = candidates.FirstOrDefault(CanPilot);
        // Progression: Education disables PilotingAbility until the pawn has
        // orbital proficiency. Use its own training API on the disposable
        // fixture, never override the stat worker or bypass boarding checks.
        if (pilot == null && checkSingle && owner && Environment.GetCommandLineArgs().Contains("-quicktest") &&
            AccessTools.TypeByName("ProgressionEducation.ProficiencyUtility") is { } training &&
            training.Assembly.GetType("ProgressionEducation.DefsOf") is { } definitions &&
            definitions.GetField("PE_VehicleTrack")?.GetValue(null) is { } track &&
            definitions.GetField("PE_OrbitalPilotingTier")?.GetValue(null) is { } tier &&
            training.GetMethod("GrantTier", [typeof(Pawn), track.GetType(), tier.GetType()]) is { } train)
        {
            foreach (var candidate in candidates)
            {
                if (candidate.story?.traits == null || !candidate.RaceProps.Humanlike) continue;
                train.Invoke(null, [candidate, track, tier]);
                if (!CanPilot(candidate)) continue;
                pilot = candidate;
                Log($"TRAVEL_PILOT_TRAINED id={pilot.thingIDNumber} tier=PE_OrbitalPilotingTier");
                break;
            }
        }
        SingleAssert("SHUTTLE_PILOT_QUALIFIED", pilot != null && CanPilot(pilot));
        if (pilot == null) { Log($"TRAVEL_NO_PILOT available={candidates.Length}"); yield break; }
        Log($"TRAVEL_PILOT id={pilot.thingIDNumber} ability={pilot.GetStatValue(StatDefOf.PilotingAbility)}");
        IntVec3 Pad()
        {
            // Skyfaller placement can divert to a better nearby cell even if the
            // targeting check was accepted. Use a clear pad for the exact-cell test.
            var center = pilot.Spawned ? pilot.Position : map.Center;
            foreach (var cell in GenRadial.RadialCellsAround(center, 58, true))
            {
                // An adjacent pilot boards synchronously. Require an actual
                // walk so the in-progress duplicate and launch guards run.
                if (!cell.InBounds(map) || cell.DistanceToSquared(map.Center) < 100 ||
                    cell.DistanceToSquared(center) < 144 || cell.CloseToEdge(map, 10))
                    continue;
                var footprint = GenAdj.OccupiedRect(cell, Rot4.East, def.size);
                if (!footprint.All(x => CanPrepareGround(map, x))) continue;
                if (pilot.Spawned && !map.reachability.CanReach(pilot.Position, cell, Verse.AI.PathEndMode.OnCell,
                    TraverseParms.For(pilot))) continue;
                PrepareGround(map, footprint);
                if (!RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(cell, map, def, Rot4.East).Accepted ||
                    !GenSpawn.CanSpawnAt(def, cell, map, Rot4.East, false) ||
                    footprint.Any(x => x.GetFirstPawn(map) != null || x.GetEdifice(map) != null ||
                        x.GetThingList(map).Any(t => t.def.preventDroppingThingsOn))) continue;
                return cell;
            }
            throw new InvalidOperationException("No empty shuttle pad on the quicktest map");
        }
        var shuttle = (Building_PassengerShuttle)ThingMaker.MakeThing(def);
        shuttle.SetFaction(Faction.OfPlayer);
        var startPad = Pad();
        Log($"TRAVEL_BOARD origin={pilot.Position} pad={startPad}");
        GenSpawn.Spawn(shuttle, startPad, map, Rot4.East);
        var hold = shuttle.TransporterComp;
        var tank = shuttle.RefuelableComp;
        if (shuttle.FuelLevel > 0f) tank.ConsumeFuel(shuttle.FuelLevel);
        tank.Refuel(60f);
        TravelGroupDto OnMap() => Groups().Single(g => g.Kind == TravelKind.Boarded && g.Id == shuttle.thingIDNumber);
        bool HasPilot(TravelGroupDto g) => g.Pawns.Any(p => p.ThingId == pilot.thingIDNumber);
        SingleAssert("SHUTTLE_BUILT", shuttle.Spawned && OnMap().Fuel == 60 && OnMap().ShuttleDef == def.defName);
        RemoteControlHost.TogglePawnHostLock(pilot);
        try
        {
            SingleAssert("BOARD_LOCK_REJECTED", Send(Order(OnMap(), "Board", pilot.thingIDNumber)) != null &&
                !hold.LoadingInProgressOrReadyToLaunch);
        }
        finally { RemoteControlHost.TogglePawnHostLock(pilot); }
        SingleAssert("BOARD_INVALID_REJECTED", Send(Order(OnMap(), "Board", shuttle.thingIDNumber)) != null &&
            !hold.LoadingInProgressOrReadyToLaunch);
        if (!Run("BOARD_ORDER", Order(OnMap(), "Board", pilot.thingIDNumber))) yield break;
        SingleAssert("BOARD_IN_PROGRESS", pilot.Spawned && hold.LoadingInProgressOrReadyToLaunch &&
            Send(Order(OnMap(), "Board", pilot.thingIDNumber)) != null &&
            Send(Order(OnMap(), "LaunchFromMap", away.tileId)) != null);
        Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
        int boardLimit = Find.TickManager.TicksGame + 3600;
        while (pilot.Spawned && Find.TickManager.TicksGame < boardLimit) yield return true;
        SingleAssert("SHUTTLE_BOARD", !pilot.Spawned && hold.innerContainer.Contains(pilot) &&
            shuttle.ShuttleComp.HasPilot && HasPilot(OnMap()));
        if (pilot.Spawned) yield break;
        var fuel = ThingMaker.MakeThing(ThingDefOf.Chemfuel);
        fuel.stackCount = 75;
        SingleAssert("SHUTTLE_LOAD_FUEL", hold.innerContainer.TryAdd(fuel));
        var denied = Order(OnMap(), "RefuelFromCargo", 8);
        denied.MayControlHostPawns = false;
        SingleAssert("SHUTTLE_NO_ACCESS", Send(denied) != null && shuttle.FuelLevel == 60);
        var stale = Order(OnMap(), "RefuelFromCargo", 8);
        stale.PackedCells[1] ^= 1;
        SingleAssert("SHUTTLE_STALE_REJECTED", Send(stale) != null && shuttle.FuelLevel == 60);
        var wrongOrigin = Order(OnMap(), "RefuelFromCargo", 8);
        wrongOrigin.PackedCells[3] = away.tileId;
        SingleAssert("SHUTTLE_WRONG_ORIGIN", Send(wrongOrigin) != null && shuttle.FuelLevel == 60);
        int lastFlight = shuttle.LaunchableComp.lastLaunchTick;
        SingleAssert("SHUTTLE_DEV_REJECTED", Send(Order(OnMap(), "DEV: End cooldown")) != null &&
            shuttle.LaunchableComp.lastLaunchTick == lastFlight);
        if (!Run("SHUTTLE_REFUEL", Order(OnMap(), "RefuelFromCargo", 8))) yield break;
        SingleAssert("SHUTTLE_CARGO_CONSUMED", OnMap().Fuel == 68 && fuel.stackCount == 67);
        RemoteControlHost.TogglePawnHostLock(pilot);
        try
        {
            var locked = OnMap();
            SingleAssert("SHUTTLE_LOCKED_PILOT", locked.Locked && Send(Order(locked, "Unload")) != null &&
                hold.innerContainer.Contains(pilot));
        }
        finally { RemoteControlHost.TogglePawnHostLock(pilot); }
        var launch = Order(OnMap(), "LaunchFromMap", away.tileId);
        string? prompt = Send(launch);
        if (prompt?.StartsWith("单程", StringComparison.Ordinal) != true) Log($"TRAVEL_PROMPT {prompt}");
        SingleAssert("SHUTTLE_ONE_WAY_CONFIRM", prompt?.StartsWith("单程", StringComparison.Ordinal) == true &&
            shuttle.Spawned && shuttle.FuelLevel == 68);
        if (!shuttle.Spawned) yield break;
        launch = Order(OnMap(), "LaunchFromMap", away.tileId);
        launch.BoolFlag = true;
        if (!Run("SHUTTLE_TAKEOFF", launch)) yield break;
        SingleAssert("SHUTTLE_LEAVING", !shuttle.Spawned && Groups().Any(g =>
            g.Kind == TravelKind.Flight && HasPilot(g) && g.Destination == away.tileId));
        bool flightSeen = false;
        Find.TickManager.CurTimeSpeed = TimeSpeed.Fast;
        Caravan? landed;
        while ((landed = Find.WorldObjects.Caravans.FirstOrDefault(c => c.PawnsListForReading.Contains(pilot))) == null)
        {
            if (!flightSeen && Find.WorldObjects.TravellingTransporters.Any(t => t.Pawns.Contains(pilot)))
                flightSeen = Groups().Any(g => g.Kind == TravelKind.Flight && HasPilot(g) && g.Destination == away.tileId);
            yield return true;
        }
        SingleAssert("SHUTTLE_WORLD_FLIGHT", flightSeen);
        TravelGroupDto Camp() => Groups().Single(g => g.Kind == TravelKind.Caravan && g.Id == landed.ID);
        SingleAssert("SHUTTLE_CAMP", landed.Shuttle == shuttle && shuttle.Map == null && landed.Tile == away &&
            Camp().ShuttleDef == def.defName && HasPilot(Camp()));
        SingleAssert("SHUTTLE_CANNOT_WALK", Send(Order(Camp(), "Move", map.Tile.tileId)) != null && !landed.pather.Moving);
        float before = shuttle.FuelLevel;
        float spare = CaravanShuttleUtility.FuelInCaravan(landed);
        if (!Run("SHUTTLE_CAMP_REFUEL", Order(Camp(), "RefuelFromCargo"))) yield break;
        SingleAssert("SHUTTLE_CAMP_FUEL", spare > 0 && shuttle.FuelLevel == before + spare &&
            CaravanShuttleUtility.FuelInCaravan(landed) == 0 && Camp().Fuel == (int)shuttle.FuelLevel);
        var launcher = shuttle.LaunchableComp;
        int ready = launcher.lastLaunchTick + launcher.Props.cooldownTicks;
        if (Find.TickManager.TicksGame < ready)
        {
            var pad = Pad();
            SingleAssert("SHUTTLE_COOLDOWN", Send(Order(Camp(), "LaunchFromCaravan", map.Tile.tileId,
                RemoteCommandPacket.PackCell(pad.x, pad.z))) != null && landed.Spawned);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Superfast;
            while (Find.TickManager.TicksGame < ready) yield return true;
        }
        SingleAssert("SHUTTLE_NO_MAP_READY", shuttle.Map == null &&
            CaravanShuttleUtility.CanLaunchCaravanShuttle(landed).Accepted);
        SingleAssert("SHUTTLE_BAD_LANDING", Send(Order(Camp(), "LaunchFromCaravan", map.Tile.tileId,
            RemoteCommandPacket.PackCell(map.Size.x + 1, map.Size.z + 1))) != null && landed.Spawned);
        var home = Pad();
        int cell = RemoteCommandPacket.PackCell(home.x, home.z);
        if (!Run("SHUTTLE_RELAUNCH", Order(Camp(), "LaunchFromCaravan", map.Tile.tileId, cell))) yield break;
        SingleAssert("SHUTTLE_RETURN_PATH", !landed.Spawned && Groups().Any(g => g.Kind == TravelKind.Flight &&
            g.Destination == map.Tile.tileId && g.LandingCell == cell && HasPilot(g)));
        Find.TickManager.CurTimeSpeed = TimeSpeed.Fast;
        while (!shuttle.Spawned) yield return true;
        Log($"TRAVEL_PAD ordered={home} landed={shuttle.Position} rotation={shuttle.Rotation} sameMap={shuttle.Map == map}");
        SingleAssert("SHUTTLE_HOME", shuttle.Map == map && shuttle.Position == home);
        if (!hold.innerContainer.Contains(pilot) && pilot.Spawned)
        {
            if (!Run("SHUTTLE_REBOARD", Order(OnMap(), "Board", pilot.thingIDNumber))) yield break;
            boardLimit = Find.TickManager.TicksGame + 3600;
            while (pilot.Spawned && Find.TickManager.TicksGame < boardLimit) yield return true;
            SingleAssert("SHUTTLE_REBOARDED", hold.innerContainer.Contains(pilot));
        }
        if (hold.innerContainer.Contains(pilot)) Run("SHUTTLE_UNLOAD", Order(OnMap(), "Unload"));
        SingleAssert("SHUTTLE_PASSENGER_HOME", pilot.Spawned && pilot.Map == map && !Groups().Any(HasPilot));
    }
}
