using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimSphereLab;

// Disposable local -quicktest only. These assertions check live game objects and
// the host's exported data. They do not simulate a second client or a relay.
internal static partial class Trial
{
    private static bool checkSingle;
    private static int singleStage, singlePass, singleFail, firstTick, queuedAtTick;
    private static long singleLimit;
    private static Pawn? singlePawn;
    private static Map? singleHome;
    private static IntVec3 singleOrigin, firstGoal, lastGoal;
    private static ReplicaCargo.Row? singlePacked, singleCorpse;

    private static void SingleAssert(string name, bool passed)
    {
        if (passed) singlePass++; else singleFail++;
        Log($"SINGLE {(passed ? "PASS" : "FAIL")} {name}");
    }

    private static void SingleStep(string name, Action test)
    {
        int failed = singleFail, passed = singlePass;
        try
        {
            test();
            if (failed == singleFail && passed == singlePass) SingleAssert(name + "_NO_ASSERTION", false);
        }
        catch (Exception e)
        {
            var ex = e.GetBaseException();
            Log($"SINGLE_EXCEPTION {name} {ex}");
            SingleAssert($"{name} {ex.GetType().Name} at {ex.TargetSite?.Name}", false);
        }
    }

    private static void FinishSingle()
    {
        if (singleHome is { Disposed: false } home && checkSingle && owner && !ReplicaClientManager.HasActiveReplica)
            SingleStep("MIRROR", () => SingleMirror(home));
        else SingleAssert("MIRROR_ISOLATION", false);
        Log($"SINGLE_TOTAL pass={singlePass} fail={singleFail}");
        Finish(singleFail == 0 && singlePass > 0 ? "completed" : "single assertion failed");
    }

    private static T SingleCapture<T>(string type, Map map, bool initial = true)
    {
        var cls = typeof(ReplicaClientManager).Assembly.GetType("RimSphere.Client.Replica." + type, true)!;
        return (T)AccessTools.Method(cls, "Capture").Invoke(null, initial ? [map, true] : [map])!;
    }

    private static void TickSingle()
    {
        // The native layout reserves 520 pixels for other UI. The null graphics
        // device can report 0x0, so supply just a viewport (never entries/rects).
        int width = Verse.UI.screenWidth, height = Verse.UI.screenHeight;
        try
        {
            if (width <= 520 || height <= 0)
            {
                if (singleHome == null) Log($"SINGLE_LAYOUT headless={width}x{height} viewport=1280x720");
                Verse.UI.screenWidth = 1280;
                Verse.UI.screenHeight = 720;
            }
            TickSingleCore();
        }
        finally
        {
            Verse.UI.screenWidth = width;
            Verse.UI.screenHeight = height;
        }
    }

    private static void TickSingleCore()
    {
        if (singleHome == null)
        {
            if (Find.CurrentMap is not { IsPlayerHome: true } home || home.mapPawns.FreeColonistsSpawned.Count == 0) return;
            singleHome = home;
            CheckMihoImplants();
            singleLimit = Now + 15000;
            Log("SINGLE_BEGIN offline");
        }
        var map = singleHome;
        if (singleStage == -3)
        {
            if (TickSingleConstruction(map)) return;
            invaderRun = SingleInvader(map);
            singleStage = -2;
            return;
        }
        if (singleStage == -2)
        {
            try
            {
                if (invaderRun!.MoveNext()) return;
            }
            catch (Exception ex)
            {
                Log($"SINGLE_EXCEPTION INVADER {ex.GetBaseException()}");
                SingleAssert("INVADER", false);
            }
            invaderRun?.Dispose();
            invaderRun = null;
            singleStage = 4;
            singleLimit = Now + 120000;
            Log("SINGLE_TRAVEL_BEGIN");
            return;
        }
        if (singleStage >= 4)
        {
            if (Now > singleLimit) { SingleAssert("travel timeout", false); FinishSingle(); return; }
            CheckSingleTravel(map);
            return;
        }
        if (singleStage == 0)
        {
            Resume();
            var colonists = map.mapPawns.FreeColonistsSpawned;
            singlePawn = colonists.FirstOrDefault(p => p.CanTakeOrder && !p.Downed &&
                p.drafter != null && p.workSettings?.EverWork == true && p.timetable != null);
            if (singlePawn == null)
            {
                if (Now > singleLimit) { SingleAssert("controllable colonist", false); FinishSingle(); }
                return;
            }
            var p = singlePawn;
            singleOrigin = p.Position;
            firstTick = Find.TickManager.TicksGame;
            SingleAssert("OFFLINE_HOME", !ReplicaClientManager.HasActiveReplica && map.IsPlayerHome);
            SingleStep("SELECT", () =>
            {
                Find.Selector.ClearSelection();
                Find.Selector.Select(p);
                SingleAssert("SELECT_PAWN", Find.Selector.SingleSelectedThing == p);
                if (colonists.Count >= 2)
                {
                    Find.Selector.Select(colonists.First(t => t != p));
                    SingleAssert("MULTI_SELECT", Find.Selector.SelectedPawns.Count == 2);
                }
                Find.Selector.ClearSelection();
                var entries = Find.ColonistBar.Entries;
                SingleAssert("COLONIST_BAR", colonists.All(t => entries.Count(e => e.pawn == t && e.map == map) == 1));
            });
            SingleStep("DRAFT_AND_QUEUE", () =>
            {
                p.drafter.Drafted = true;
                SingleAssert("DRAFT", p.Drafted);
                var cells = GenRadial.RadialCellsAround(p.Position, 16, false)
                    .Where(c => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) &&
                        c.GetFirstPawn(map) == null && p.CanReach(c, PathEndMode.OnCell, Danger.Some));
                firstGoal = cells.First(c => c.DistanceToSquared(singleOrigin) >= 16);
                lastGoal = cells.First(c => c.DistanceToSquared(singleOrigin) >= 25 && c.DistanceToSquared(firstGoal) >= 16);
                var a = JobMaker.MakeJob(JobDefOf.Goto, firstGoal);
                bool first = p.jobs.TryTakeOrderedJob(a);
                SingleAssert("ORDER_GOTO", first && (p.CurJob == a || p.jobs.jobQueue.Contains(a)));
            });
            singleStage = -1;
            singleLimit = Now + 90000;
            return;
        }
        if (singleStage == -1)
        {
            var p = singlePawn!;
            // Wait for the first job to actually start so queueing cannot
            // replace an idle job between the two orders.
            if (Now < singleLimit && Find.TickManager.TicksGame - firstTick < 900 &&
                p.CurJob?.targetA.Cell != firstGoal)
            {
                Resume();
                return;
            }
            SingleStep("QUEUE", () =>
            {
                var b = JobMaker.MakeJob(JobDefOf.Goto, lastGoal);
                bool second = p.jobs.TryTakeOrderedJob(b, requestQueueing: true);
                SingleAssert("ORDER_AND_QUEUE", second && p.CurJob?.targetA.Cell == firstGoal && p.jobs.jobQueue.Contains(b));
            });
            // Modded first-frame initialization can exceed the entire walk
            // timeout without advancing a single pawn. Give the queued job
            // its own simulation budget plus a wall-clock limit for stalls.
            queuedAtTick = Find.TickManager.TicksGame;
            singleLimit = Now + 90000;
            Log($"SINGLE_QUEUE tick={queuedAtTick} at={p.Position} first={firstGoal} next={lastGoal}");
            singleStage = 1;
            return;
        }
        if (singleStage == 1)
        {
            var p = singlePawn!;
            bool reachedNext = p.Position == lastGoal ||
                (p.CurJob?.def == JobDefOf.Goto && p.CurJob.targetA.Cell == lastGoal);
            if (Now < singleLimit && Find.TickManager.TicksGame - queuedAtTick < 900 &&
                (!reachedNext || p.Position == singleOrigin))
            {
                Resume();
                return;
            }
            Log($"SINGLE_WALK ticks={Find.TickManager.TicksGame - queuedAtTick} at={p.Position} job={p.CurJob?.def.defName} target={p.CurJob?.targetA.Cell}");
            SingleAssert("TICKS_ADVANCE", Find.TickManager.TicksGame > firstTick && Find.TickManager.TicksGame > queuedAtTick);
            SingleAssert("MOVED_THEN_NEXT", p.Position != singleOrigin && reachedNext);
            SingleStep("UNDRAFT", () =>
            {
                p.drafter.Drafted = false;
                SingleAssert("UNDRAFT_CLEARS_QUEUE", !p.Drafted && p.jobs.jobQueue.Count == 0 &&
                    !(p.CurJob is { } job && job.def == JobDefOf.Goto && (job.targetA.Cell == firstGoal || job.targetA.Cell == lastGoal)));
            });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            firstTick = Find.TickManager.TicksGame;
            singleStage++;
            return;
        }
        if (singleStage == 2)
        {
            SingleAssert("PAUSE", Find.TickManager.Paused && Find.TickManager.TicksGame == firstTick);
            SingleStep("WORK", () => SingleWork(map, singlePawn!));
            SingleStep("EXCHANGE", () => CheckSingleExchange(map));
            SingleStep("ZONES", () => SingleZones(map));
            SingleStep("BUILD", () => SingleBuild(map));
            SingleStep("HOST_WORK_ORDERS", () => SingleOrders(map));
            SingleStep("HOST_DEVELOPER", () => SingleDeveloper(map, singlePawn!));
            SingleStep("HOST_ENERGY", () => SingleEnergy(map));
            SingleStep("PRODUCTION", () => SingleProduction(map));
            SingleStep("ITEMS", () => SingleItems(map));
            SingleStep("PAWN_HEALTH", () => SingleHealth(map));
            SingleStep("WEATHER", () =>
            {
                var was = map.weatherManager.curWeather;
                var next = was == WeatherDefOf.Clear ? DefDatabase<WeatherDef>.GetNamed("Rain") : WeatherDefOf.Clear;
                map.weatherManager.TransitionTo(next);
                SingleAssert("WEATHER_CHANGE", map.weatherManager.curWeather == next && next != was);
                map.weatherManager.TransitionTo(was);
            });
            SingleStep("DEVELOPER", SingleDev);
            SingleStep("STATUS", () =>
            {
                var state = SingleCapture<ReplicaColonyStatus>("ReplicaReadouts", map);
                using var w = new BinaryPackWriter();
                ReplicaColonyStatus.Write(w, state);
                var r = new BinaryPackReader(w.WrittenSpan);
                var back = ReplicaColonyStatus.Read(ref r)!;
                SingleAssert("COLONY_WIRE_ROUNDTRIP", r.Remaining == 0 && back.Colonists.Count > 0 &&
                    back.Colonists.Count == state.Colonists.Count && back.WorkSchedule != null && back.Zones != null);
            });
            SingleStep("MANAGEMENT", () => SingleManagement(map, singlePawn!));
            Resume();
            singleStage++;
            singleLimit = Now + 4000;
            return;
        }
        if (Find.TickManager.TicksGame <= firstTick && Now < singleLimit) { Resume(); return; }
        SingleAssert("RESUME", Find.TickManager.TicksGame > firstTick);
        singleStage = -3;
    }

    private static IntVec3 SingleCell(Map map, int width = 1, bool requireWallSupport = false)
    {
        return GenRadial.RadialCellsAround(singleOrigin, 38, false).First(c =>
            Enumerable.Range(0, width).All(i =>
            {
                var cell = c + IntVec3.East * i;
                return cell.InBounds(map) && !cell.Fogged(map) && cell.Standable(map) &&
                    (!requireWallSupport || cell.GetTerrain(map).affordances.Contains(TerrainAffordanceDefOf.Heavy)) &&
                    cell.GetThingList(map).Count == 0 && map.zoneManager.ZoneAt(cell) == null;
            }));
    }

    private static void SingleWork(Map map, Pawn p)
    {
        var work = DefDatabase<WorkTypeDef>.AllDefsListForReading.First(w => w.visible && !p.WorkTypeIsDisabled(w));
        var settings = Current.Game.playSettings;
        bool originalMode = settings.useWorkPriorities;
        var old = p.timetable.times[12];
        var next = old == TimeAssignmentDefOf.Work ? TimeAssignmentDefOf.Joy : TimeAssignmentDefOf.Work;
        int? before = null;
        try
        {
            // In checkbox mode GetPriority returns 3 for all enabled work. Read the saved value in manual mode.
            settings.useWorkPriorities = true;
            before = p.workSettings.GetPriority(work);
            int priority = before == 1 ? 2 : 1;
            p.workSettings.SetPriority(work, priority);
            p.timetable.times[12] = next;
            var copy = SingleCapture<ReplicaWorkSchedule>("ReplicaWorkScheduleSync", map, false);
            var row = copy.Rows.Single(r => r.PawnId == p.thingIDNumber);
            SingleAssert("WORK_PRIORITY", copy.ManualPriorities && p.workSettings.GetPriority(work) == priority &&
                row.Priorities[copy.WorkDefs.IndexOf(work.defName)] == priority);
            SingleAssert("TIMETABLE", copy.TimeDefs[row.Hours[12]] == next.defName);

            settings.useWorkPriorities = false;
            var simple = SingleCapture<ReplicaWorkSchedule>("ReplicaWorkScheduleSync", map, false);
            var simpleRow = simple.Rows.Single(r => r.PawnId == p.thingIDNumber);
            SingleAssert("WORK_SIMPLE", !simple.ManualPriorities && p.workSettings.GetPriority(work) == 3 &&
                simpleRow.Priorities[simple.WorkDefs.IndexOf(work.defName)] == priority);
            settings.useWorkPriorities = true;
            SingleAssert("WORK_RESTORE", p.workSettings.GetPriority(work) == priority);
        }
        finally
        {
            settings.useWorkPriorities = originalMode;
            p.timetable.times[12] = old;
            if (before.HasValue) p.workSettings.SetPriority(work, before.Value);
        }
    }

    private static void SingleZones(Map map)
    {
        var cell = SingleCell(map, 3);
        var second = cell + IntVec3.East;
        var third = second + IntVec3.East;
        map.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil);
        map.terrainGrid.SetTerrain(second, TerrainDefOf.Soil);
        var grow = new Zone_Growing(map.zoneManager);
        map.zoneManager.RegisterZone(grow);
        grow.AddCell(cell);
        SingleAssert("ZONE_CREATE", map.zoneManager.ZoneAt(cell) == grow && grow.CellCount == 1);
        grow.AddCell(second);
        SingleAssert("ZONE_EXPAND", map.zoneManager.ZoneAt(second) == grow && grow.CellCount == 2);
        grow.RemoveCell(second);
        SingleAssert("ZONE_SHRINK", map.zoneManager.ZoneAt(second) == null && grow.CellCount == 1);
        var plantDef = DefDatabase<ThingDef>.GetNamed("Plant_Rice");
        grow.SetPlantDefToGrow(plantDef);
        grow.allowSow = false;
        grow.allowCut = false;
        var plant = (Plant)GenSpawn.Spawn(plantDef, cell, map);
        plant.sown = true;
        plant.Growth = 0.61f;
        var crop = SingleCapture<ReplicaFields>("ReplicaFieldSync", map).Crops.Single(c => c.Id == plant.thingIDNumber);
        SingleAssert("PLANT", crop.Sown && plant.sown && plant.Spawned && Math.Abs(crop.Growth - 0.61f) < 0.001f);
        var stock = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
        map.zoneManager.RegisterZone(stock);
        stock.AddCell(third);
        stock.settings.Priority = StoragePriority.Critical;
        stock.settings.filter.SetAllow(ThingDefOf.Steel, true);
        stock.settings.filter.SetAllow(ThingDefOf.WoodLog, false);
        ReplicaZones.Row[] Copy() => SingleCapture<ReplicaZones>("ReplicaZoneSync", map, false).Unpack().Zones;
        var rows = Copy();
        var g = rows.Single(z => z.Id == grow.ID);
        var s = rows.Single(z => z.Id == stock.ID);
        SingleAssert("SOW_CUT_OFF", g.Growing && g.Plant == plantDef.defName && !g.AllowSow && !g.AllowCut && g.Cells.Length == 1);
        grow.allowSow = grow.allowCut = true;
        SingleAssert("SOW_CUT_ON", Copy().Any(z => z.Id == grow.ID && z.AllowSow && z.AllowCut));
        SingleAssert("STORAGE_FILTER", s.Priority == (byte)StoragePriority.Critical &&
            s.Filter!.Allowed.Contains(ThingDefOf.Steel.defName) && !s.Filter.Allowed.Contains(ThingDefOf.WoodLog.defName));
        grow.Delete(false);
        stock.Delete(false);
        SingleAssert("ZONE_DELETE", map.zoneManager.ZoneAt(cell) == null && map.zoneManager.ZoneAt(third) == null &&
            !Copy().Any(r => r.Id == grow.ID || r.Id == stock.ID));
    }

    private static void SingleBuild(Map map)
    {
        var cell = SingleCell(map);
        var wall = DefDatabase<ThingDef>.GetNamed("Wall");
        var bp = GenConstruct.PlaceBlueprintForBuild(wall, cell, map, Rot4.North, Faction.OfPlayer, ThingDefOf.WoodLog);
        SingleAssert("BLUEPRINT", bp.Spawned && bp.def.entityDefToBuild == wall && bp.Position == cell);
        bp.Destroy(DestroyMode.Cancel);
        SingleAssert("BLUEPRINT_CANCEL", bp.Destroyed && !cell.GetThingList(map).Contains(bp));
    }

    private static void SingleProduction(Map map)
    {
        var work = (Building_WorkTable)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("CraftingSpot"));
        work.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(work, SingleCell(map), map);
        var recipe = work.def.AllRecipes.First(r => r.AvailableNow && !r.IsSurgery);
        var bill = new Bill_Production(recipe) { repeatCount = 3, repeatMode = BillRepeatModeDefOf.RepeatCount };
        work.BillStack.AddBill(bill);
        ReplicaBills.Row[] Rows() => ReplicaBills.Decode(SingleCapture<ReplicaBills>("ReplicaBillSync", map)
            .Tables.Single(t => t.ThingId == work.thingIDNumber).Data);
        SingleAssert("BILL_ADD", Rows().Any(r => r.Recipe == recipe.defName && r.Times == 3));
        bill.suspended = true;
        bill.repeatCount = 7;
        SingleAssert("BILL_EDIT", Rows().Any(r => r.Recipe == recipe.defName && r.Times == 7 && r.Has(ReplicaBills.Options.Suspended)));
        work.BillStack.Delete(bill);
        SingleAssert("BILL_DELETE", Rows().Length == 0);
    }

    // A large quicktest map can exceed one 32 KiB page. Exercise the actual
    // rotating cursor and require the correct record in its own ID range.
    private static T SinglePageFor<T>(Map map, int id)
    {
        string type = typeof(T) == typeof(ReplicaItems) ? "ReplicaItemSync" : "ReplicaCargoSync";
        var capture = AccessTools.Method(typeof(ReplicaClientManager).Assembly.GetType(
            "RimSphere.Client.Replica." + type, true)!, "Capture");
        var visited = new HashSet<int>();
        while (true)
        {
            var page = (T)capture.Invoke(null, [map, false])!;
            var (first, last) = page switch
            {
                ReplicaItems i => (i.FirstId, i.LastId),
                ReplicaCargo c => (c.First, c.Last),
                _ => throw new InvalidOperationException()
            };
            if (!visited.Add(first)) throw new InvalidOperationException("Skipped item range");
            if (id < first || id > last) continue;
            if (visited.Count > 1 || first != 1) Log($"ITEM_PAGE {type} pages={visited.Count} start={first} target={id}");
            return page;
        }
    }

    private static void SingleItems(Map map)
    {
        var steel = GenSpawn.Spawn(ThingDefOf.Steel, SingleCell(map), map);
        foreach (bool forbidden in new[] { true, false })
        {
            steel.SetForbidden(forbidden);
            var row = SinglePageFor<ReplicaItems>(map, steel.thingIDNumber).Unpack().Single(r => r.Id == steel.thingIDNumber);
            SingleAssert(forbidden ? "ITEM_FORBID" : "ITEM_ALLOW", Matches(steel, forbidden) && ((row.Flags & 1) != 0) == forbidden);
        }
        var inner = ThingMaker.MakeThing(ThingDefOf.Bed, ThingDefOf.WoodLog);
        var packed = (MinifiedThing)ThingMaker.MakeThing(inner.def.minifiedDef);
        packed.InnerThing = inner;
        GenSpawn.Spawn(packed, SingleCell(map), map);
        packed.SetForbidden(true);
        Find.Selector.ClearSelection();
        Find.Selector.Select(packed);
        var cargo = SinglePageFor<ReplicaCargo>(map, packed.thingIDNumber).Rows.Single(r => r.Id == packed.thingIDNumber);
        singlePacked = cargo;
        SingleAssert("PACKED", Find.Selector.SingleSelectedThing == packed && cargo.Forbidden &&
            cargo.Type == ReplicaCargo.Kind.Packed && cargo.IconDef == inner.def.defName && cargo.Native?.StuffDef == inner.Stuff.defName);
        Find.Selector.ClearSelection();
    }

    private static void SingleHealth(Map map)
    {
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, forceNoGear: true, canGeneratePawnRelations: false));
        GenSpawn.Spawn(p, SingleCell(map), map);
        ReplicaPawnDetails State() => SingleCapture<ReplicaPawns>("ReplicaPawnSync", map).Rows.Single(r => r.PawnId == p.thingIDNumber);
        SingleStep("EQUIP", () =>
        {
            var knife = (ThingWithComps)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("MeleeWeapon_Knife"), ThingDefOf.Steel);
            p.equipment.AddEquipment(knife);
            SingleAssert("EQUIP", p.equipment.Primary == knife && State().Held.Any(i => i.Id == knife.thingIDNumber && i.Slot == ReplicaHeldSlot.Equipment));
            p.equipment.Remove(knife);
            SingleAssert("UNEQUIP", p.equipment.Primary != knife && State().Held.All(i => i.Id != knife.thingIDNumber));
        });
        SingleStep("INJURY", () =>
        {
            var wound = HediffMaker.MakeHediff(HediffDefOf.Cut, p, p.RaceProps.body.corePart);
            wound.Severity = 2;
            p.health.AddHediff(wound);
            SingleAssert("INJURY", State().Conditions.Any(c => c.Id == wound.loadID && c.Severity > 0));
            wound.Tended(0.75f, 1f);
            SingleAssert("TEND", State().Conditions.Any(c => c.Id == wound.loadID && c.TendTicks > 0 && c.TendQuality > 0));
        });
        p.Kill(null);
        var corpse = p.Corpse;
        SingleAssert("DEATH", p.Dead && corpse?.Spawned == true && !map.mapPawns.FreeColonistsSpawned.Contains(p));
        SingleAssert("DEAD_PORTRAIT", Find.ColonistBar.Entries.Count(e => e.pawn == p && e.map == map) == 1);
        Find.Selector.ClearSelection();
        Find.Selector.Select(corpse);
        var body = SinglePageFor<ReplicaCargo>(map, corpse!.thingIDNumber).Rows.Single(r => r.Id == corpse.thingIDNumber);
        singleCorpse = body;
        SingleAssert("CORPSE", Find.Selector.SingleSelectedThing == corpse && body.Corpse?.PawnId == p.thingIDNumber &&
            body.Native?.Body?.PawnId == p.thingIDNumber && body.Native.DeathTick == corpse!.timeOfDeath);
        Find.Selector.ClearSelection();
    }

    private static void SingleDev()
    {
        bool before = Prefs.DevMode, god = DebugSettings.godMode;
        var scope = typeof(ReplicaClientManager).Assembly.GetType("RimSphere.Client.UI.CoopAccess+RemoteScope", true)!;
        try
        {
            DebugSettings.godMode = true;
            using ((IDisposable)Activator.CreateInstance(scope)!)
                SingleAssert("REMOTE_DEV_RESTRICTED", !Prefs.DevMode && !DebugSettings.godMode);
            SingleAssert("HOST_DEV_RESTORED", Prefs.DevMode == before && DebugSettings.godMode);
        }
        finally { DebugSettings.godMode = god; }
    }
}
