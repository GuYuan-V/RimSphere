using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI;
using Client = RimSphere.Client.RimSphereRuntime;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

// End-to-end dual-instance live operation test over the real LocalCoopLab relay.
internal static partial class Trial
{
    private static bool checkFullOps;
    private static int opsStage;
    private static int opsColonistId, opsRaiderId, opsSpotId, opsBenchId, opsBedId, opsHeaterId;
    private static long custodyStart;
    private static int opsBpCellPacked, opsPlanCellPacked, opsGotoCellPacked;
    private static int opsEnvCell1Packed, opsEnvCell2Packed, opsEnvCell3Packed;
    private static bool opsEnvHasPol, opsEnvHasTox, opsEnvInitialOk, opsEnvDeltaOk;
    private static string opsProjectDef = "";
    private static string opsWorkDef = "";
    private static Pawn? opsColonist, opsRaider;
    private static Building_WorkTable? opsSpot;
    private static Building? opsBench, opsHeater;
    private static Building_Bed? opsBed;
    private static ThingWithComps? opsRaiderWeapon;
    private static int opsRaiderApparelCount;
    private static bool opsSawChat, opsSawSelection, opsSawGizmos, opsLockReplyReceived;
    private static int opsGizmoCount;
    private static HediffDef? _gunshotDef;
    private static HediffDef GunshotDef => _gunshotDef ??= DefDatabase<HediffDef>.GetNamed("Gunshot");
    private static readonly System.Reflection.MethodInfo ResolveThingMethod =
        AccessTools.Method(typeof(Viewer), "TryResolveRemoteThing");

    private static Thing? OpsResolve(int remoteId)
    {
        object?[] args = [remoteId, null];
        return ResolveThingMethod.Invoke(null, args) is true ? args[1] as Thing : null;
    }

    private static string OpsFile(string name) => Path.Combine(run, "ops-" + name);
    private static bool OpsSeen(string name) => File.Exists(OpsFile(name));
    // Alternate writers. A host-only return value prevents the guest's optimistic
    // UI state from passing the test before a snapshot actually arrived.
    private static readonly (int Priority, MedicalCareCategory Care, bool Self)[] WorkSteps =
    [
        (3, MedicalCareCategory.Best, false),
        (1, MedicalCareCategory.NoMeds, true),
        (2, MedicalCareCategory.NormalOrWorse, false),
        (0, MedicalCareCategory.HerbalOrWorse, true),
        (4, MedicalCareCategory.Best, false)
    ];
    private static long workReport;

    // Include both ends of the day, disjoint bits of one assignment and
    // adjacent hours, then validate all untouched cells as well.
    private static TimeAssignmentDef WorkHour(int step, int hour) => (step, hour) switch
    {
        (1, 0 or 23) or (2, 10) => TimeAssignmentDefOf.Sleep,
        (1, 11 or 12) or (2, 23) or (3, 0 or 11 or 23) => TimeAssignmentDefOf.Work,
        (1, 15) or (2, 0 or 12) or (3, 13 or 14) => TimeAssignmentDefOf.Joy,
        _ => TimeAssignmentDefOf.Anything
    };

    private static void WriteWorkHours(Pawn pawn, int step)
    {
        for (int h = 0; h < ReplicaWorkSchedule.HoursPerDay; h++)
            pawn.timetable.SetAssignment(h, WorkHour(step, h));
    }

    private static void WriteWorkSettings(Pawn pawn, int step)
    {
        var target = WorkSteps[step];
        pawn.workSettings.SetPriority(DefDatabase<WorkTypeDef>.GetNamed(opsWorkDef), target.Priority);
        pawn.playerSettings.medCare = target.Care;
        pawn.playerSettings.selfTend = target.Self;
        WriteWorkHours(pawn, step);
    }

    private static bool MatchesWorkSettings(int step)
    {
        var p = owner ? opsColonist : OpsResolve(opsColonistId) as Pawn;
        if (p?.timetable?.times?.Count != ReplicaWorkSchedule.HoursPerDay ||
            p.workSettings?.EverWork != true || p.playerSettings == null) return false;
        var target = WorkSteps[step];
        int priority = p.workSettings.GetPriority(DefDatabase<WorkTypeDef>.GetNamed(opsWorkDef));
        bool ok = Current.Game.playSettings.useWorkPriorities && priority == target.Priority &&
            p.playerSettings.medCare == target.Care && p.playerSettings.selfTend == target.Self &&
            p.timetable.times.Select((t, h) => t == WorkHour(step, h)).All(match => match);
        if (ok || Now >= workReport)
        {
            Log($"OPS_WORK_{(ok ? "MATCH" : "WAIT")} step={step} {opsWorkDef}={priority} care={p.playerSettings.medCare} " +
                $"self={p.playerSettings.selfTend} hours={string.Join(",", p.timetable.times.Select(t => t?.defName))}");
            workReport = Now + 1800;
        }
        return ok;
    }

    // Pass a key event through the production hooks, including input gating
    // and restoration. The headless test edits native data without drawing.
    private static void FlushWorkPanel(bool isWork)
    {
        var sync = WorkType("ReplicaWorkScheduleSync");
        MainTabWindow_PawnTable panel = isWork ? new MainTabWindow_Work() : new MainTabWindow_Schedule();
        object?[] args = [panel, null];
        var previous = UnityEngine.Event.current;
        try
        {
            UnityEngine.Event.current = new UnityEngine.Event
                { type = UnityEngine.EventType.KeyDown, rawType = UnityEngine.EventType.KeyDown };
            AccessTools.Method(sync, "Prefix").Invoke(null, args);
            try { AccessTools.Method(sync, "Postfix").Invoke(null, [args[1]]); }
            finally { AccessTools.Method(sync, "Finalizer").Invoke(null, [args[1]]); }
        }
        finally { UnityEngine.Event.current = previous; }
    }

    private static Policy[][]? testPolicies;
    private static void PreparePolicies()
    {
        Policy[][] tables = [
            Current.Game.foodRestrictionDatabase.AllFoodRestrictions.Cast<Policy>().ToArray(),
            Current.Game.drugPolicyDatabase.AllPolicies.Cast<Policy>().ToArray(),
            Current.Game.outfitDatabase.AllOutfits.Cast<Policy>().ToArray(),
            Current.Game.readingPolicyDatabase.AllReadingPolicies.Cast<Policy>().ToArray()
        ];
        // SetDefault moves policies to the front of a list. Use the host's IDs
        // and labels as the expected result, never the guest's display order.
        var file = OpsFile("policy-targets");
        if (owner)
            File.WriteAllLines(file, tables.SelectMany(t => t.Take(2)).Select(x => $"{x.id}\t{x.label}"));
        var expected = File.ReadAllLines(file);
        testPolicies = tables.Select((t, k) => Enumerable.Range(0, 2).Select(i =>
            t.Single(x => $"{x.id}\t{x.label}" == expected[2*k+i])).ToArray()).ToArray();
        if (!owner)
        {
            // Exercise different order deterministically in the isolated game.
            Current.Game.drugPolicyDatabase.SetDefault((DrugPolicy)testPolicies[1][1]);
            if (Current.Game.drugPolicyDatabase.AllPolicies[0] == testPolicies[1][0])
                throw new InvalidOperationException("Expected a different local default");
        }
        Log("OPS_POLICY_TARGETS " + string.Join(" ", expected) +
            " original defaults=" + string.Join(",", tables.Select(t => t[0].id)) +
            " actual first drug=" + Current.Game.drugPolicyDatabase.AllPolicies[0].id);
    }

    private static void ChoosePolicies(Pawn p, int i)
    {
        p.foodRestriction.CurrentFoodPolicy = (FoodPolicy)testPolicies![0][i];
        p.drugs.CurrentPolicy = (DrugPolicy)testPolicies[1][i];
        p.outfits.CurrentApparelPolicy = (ApparelPolicy)testPolicies[2][i];
        p.reading.CurrentPolicy = (ReadingPolicy)testPolicies[3][i];
        p.playerSettings.hostilityResponse = i == 0 ? HostilityResponseMode.Flee : HostilityResponseMode.Ignore;
    }

    private static bool HasPolicies(Pawn p, int i) =>
        p.foodRestriction?.CurrentFoodPolicy == testPolicies![0][i] &&
        p.drugs?.CurrentPolicy == testPolicies[1][i] &&
        p.outfits?.CurrentApparelPolicy == testPolicies[2][i] &&
        p.reading?.CurrentPolicy == testPolicies[3][i] &&
        p.playerSettings?.hostilityResponse == (i == 0 ? HostilityResponseMode.Flee : HostilityResponseMode.Ignore);
    private static void OpsMark(string name) { Log("ops " + opsStage + " " + name); File.WriteAllText(OpsFile(name), "1"); }
    private static void OpsSend(RemoteCommandPacket cmd)
    {
        cmd.SettlementKey = Viewer.ActiveSettlementKey;
        if (string.IsNullOrEmpty(cmd.RequestId)) cmd.RequestId = "ops-" + Guid.NewGuid().ToString("N")[..8];
        Client.Transport.Send(cmd);
    }

    private static void AttachFullOpsHooks(Harmony patch)
    {
        var sync = WorkType("ReplicaItemSync");
        if (!owner)
            patch.Patch(AccessTools.Method(sync, "Reconcile"), postfix: new HarmonyMethod(typeof(Trial), nameof(CheckItemPage)));
        if (owner)
        {
            var chatAlerts = typeof(Client).Assembly.GetType("RimSphere.Client.UI.ChatAlerts", true)!;
            patch.Patch(AccessTools.Method(chatAlerts, "Receive"),
                postfix: new HarmonyMethod(typeof(Trial), nameof(OpsOnChat)));
            patch.Patch(AccessTools.Method(WorkType("CoopSelections"), "Receive"),
                postfix: new HarmonyMethod(typeof(Trial), nameof(OpsOnSelection)));
        }
        else
        {
            patch.Patch(AccessTools.Method(typeof(RemoteControlClient), nameof(RemoteControlClient.OnRemoteReply)),
                postfix: new HarmonyMethod(typeof(Trial), nameof(OpsOnGizmos)));
        }
    }

    private static void OpsOnChat(ChatBroadcastPacket packet)
    {
        if (packet.Text == "OPS_PING_CHAT") opsSawChat = true;
    }

    private static void OpsOnSelection(CoopSelectionPacket packet)
    {
        if (packet.SenderId != Client.LocalPlayerId && packet.Targets.Any(t =>
            t.Kind == SelectionKind.Thing && t.ThingId == opsColonist?.thingIDNumber)) opsSawSelection = true;
    }

    private static void OpsOnGizmos(RemoteReplyPacket reply)
    {
        if (!reply.Success)
            Log($"OPS_REPLY_ERR req={reply.RequestId} msg={reply.Message}");
        if (!reply.Success && reply.RequestId.StartsWith("trade-")) Finish("trade rejected " + reply.Message);
        if (reply.RequestId == "ops-lock-check")
        {
            if (reply.Success) Finish("locked pawn accepted");
            else opsLockReplyReceived = true;
        }
        if (reply.Success && reply.RequestId == "ops-query-gizmos" && reply.Gizmos.Count > 0)
        {
            opsSawGizmos = true;
            opsGizmoCount = reply.Gizmos.Count;
        }
    }

    private static void SeedArrivalGas(Map map)
    {
        RemoteCommandPacket.UnpackCell(opsEnvCell1Packed, out int x, out int z);
        var a = new IntVec3(x, 0, z);
        var b = a + new IntVec3(1, 0, 0);
        Log($"OPS_HOST_BEFORE_ARRIVAL tox={map.gasGrid.DensityAt(a, GasType.ToxGas)} smoke={map.gasGrid.DensityAt(b, GasType.BlindSmoke)}");
        // Some load hooks advance one tick before the pause takes effect.
        // Seed just before snapshot capture, while the host is stationary.
        map.gasGrid.SetDirect(a, 0, opsEnvHasTox ? (byte)255 : (byte)0, 0, 0);
        map.gasGrid.SetDirect(b, 255, 0, 0, 0);
        AccessTools.Field(typeof(GasGrid), "anyGasEverAdded")!.SetValue(map.gasGrid, true);
        Log($"OPS_HOST_ARRIVAL tox={map.gasGrid.DensityAt(a, GasType.ToxGas)} smoke={map.gasGrid.DensityAt(b, GasType.BlindSmoke)}");
    }

    // Prepare targets shared by the host and guest checks.
    private static bool PrepareFullOps(Map map)
    {
        if (opsColonist != null)
        {
            // A mod can resume quicktest on load. These fixtures compare the same
            // instant on both peers, before a job runs or either gas cloud disperses.
            if (Find.TickManager.CurTimeSpeed != TimeSpeed.Paused)
            {
                Log("OPS_FIXTURE_PAUSE_RESTORED ticks=" + Find.TickManager.TicksGame);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            }
            return true;
        }
        Resume();
        var capable = map.mapPawns.FreeColonistsSpawned.Where(p =>
            p.CanTakeOrder && !p.Downed && p.drafter != null && p.workSettings?.EverWork == true && p.timetable != null).ToList();
        opsColonist = capable.FirstOrDefault(p => !p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor)) ?? capable.FirstOrDefault();
        if (opsColonist == null) return false;
        opsColonist.ownership?.UnclaimBed();
        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        opsColonistId = opsColonist.thingIDNumber;
        if (independent) opsStage = 17;

        IntVec3 FindSpot(IntVec3 near, ThingDef? def = null)
        {
            var size = def?.size ?? IntVec2.One;
            return GenRadial.RadialCellsAround(near, 45, false).First(c =>
                GenAdj.OccupiedRect(c, Rot4.North, size).All(x =>
                    x.InBounds(map) && !x.Fogged(map) && x.Standable(map) &&
                    x.GetThingList(map).All(t => t is Plant { sown: false }) &&
                    map.zoneManager.ZoneAt(x) == null));
        }

        opsSpot = (Building_WorkTable)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("CraftingSpot"));
        opsSpot.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(opsSpot, FindSpot(opsColonist.Position, opsSpot.def), map, Rot4.North);
        opsSpotId = opsSpot.thingIDNumber;

        var benchDef = DefDatabase<ThingDef>.GetNamed("SimpleResearchBench");
        opsBench = (Building)ThingMaker.MakeThing(benchDef, benchDef.MadeFromStuff ? ThingDefOf.WoodLog : null);
        opsBench.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(opsBench, FindSpot(opsColonist.Position, benchDef), map, Rot4.North);
        opsBenchId = opsBench.thingIDNumber;

        var bedDef = DefDatabase<ThingDef>.GetNamed("Bed");
        opsBed = (Building_Bed)ThingMaker.MakeThing(bedDef, ThingDefOf.WoodLog);
        opsBed.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(opsBed, FindSpot(opsColonist.Position, bedDef), map, Rot4.North);
        opsBedId = opsBed.thingIDNumber;

        opsHeater = (Building)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Heater"));
        opsHeater.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(opsHeater, FindSpot(opsColonist.Position, opsHeater.def), map, Rot4.North);
        opsHeaterId = opsHeater.thingIDNumber;
        if (!independent) PrepareCooler(map, def => FindSpot(opsColonist.Position, def));
        PrepareDoorHunt(map, () => FindSpot(opsColonist.Position));

        Faction hostile = Find.FactionManager.AllFactions.FirstOrDefault(f => f.def.humanlikeFaction && !f.def.hidden && f.HostileTo(Faction.OfPlayer)) ?? Faction.OfPirates;
        opsRaider = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Drifter, hostile,
            PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false));
        opsRaiderWeapon = (ThingWithComps)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("MeleeWeapon_Knife"), ThingDefOf.Steel);
        opsRaider.equipment?.DestroyAllEquipment();
        opsRaider.equipment?.AddEquipment(opsRaiderWeapon);
        opsRaiderApparelCount = opsRaider.apparel?.WornApparelCount ?? 0;
        GenSpawn.Spawn(opsRaider, FindSpot(opsColonist.Position), map);
        opsRaiderId = opsRaider.thingIDNumber;

        var rWound = HediffMaker.MakeHediff(GunshotDef, opsRaider, opsRaider.RaceProps.body.corePart);
        rWound.Severity = 8f;
        opsRaider.health.AddHediff(rWound);
        var cWound = HediffMaker.MakeHediff(GunshotDef, opsColonist, opsColonist.RaceProps.body.corePart);
        cWound.Severity = 5f;
        opsColonist.health.AddHediff(cWound);

        bool IsClearCell(IntVec3 x) =>
            x.InBounds(map) && !x.Fogged(map) && x.Standable(map) &&
            x.GetThingList(map).All(t => t is Plant { sown: false }) &&
            map.zoneManager.ZoneAt(x) == null;
        IntVec3 bpCell = FindSpot(opsColonist.Position);
        IntVec3 planCell = GenRadial.RadialCellsAround(bpCell + new IntVec3(4, 0, 0), 45, false).FirstOrDefault(c =>
            c != bpCell && map.fertilityGrid.FertilityAt(c) >= 0.7f &&
            IsClearCell(c) && IsClearCell(c + new IntVec3(2, 0, 0)));
        if (planCell == IntVec3.Zero || !planCell.IsValid) planCell = FindSpot(bpCell + new IntVec3(4, 0, 0));
        IntVec3 gotoCell = GenRadial.RadialCellsAround(opsColonist.Position, 12, false).FirstOrDefault(c =>
            c != opsColonist.Position && IsClearCell(c) &&
            map.reachability.CanReach(opsColonist.Position, c, PathEndMode.OnCell, TraverseParms.For(opsColonist)));
        if (gotoCell == IntVec3.Zero || !gotoCell.IsValid) gotoCell = FindSpot(opsColonist.Position + new IntVec3(6, 0, 0));
        opsBpCellPacked = RemoteCommandPacket.PackCell(bpCell.x, bpCell.z);
        opsPlanCellPacked = RemoteCommandPacket.PackCell(planCell.x, planCell.z);
        opsGotoCellPacked = RemoteCommandPacket.PackCell(gotoCell.x, gotoCell.z);

        if (Find.ResearchManager.GetProject() is { } activeProj)
            Find.ResearchManager.StopProject(activeProj);
        opsProjectDef = FixtureResearch(null, out _).defName;
        Log($"OPS_RESEARCH_CHOICE {opsProjectDef}");

        var work = DefDatabase<WorkTypeDef>.AllDefsListForReading.First(w => w.visible && !opsColonist.WorkTypeIsDisabled(w));
        opsWorkDef = work.defName;
        Current.Game.playSettings.useWorkPriorities = true;
        if (independent) opsColonist.workSettings.SetPriority(work, 3);
        else WriteWorkSettings(opsColonist, 0);

        // Seed initial Gas (ToxGas + BlindSmoke), Snow, Pollution (if Biotech), and ToxicFallout for Round 36 live sync test.
        IntVec3 envCell1 = GenRadial.RadialCellsAround(opsColonist.Position + new IntVec3(-4, 0, 0), 45, true).First(c =>
            c.InBounds(map) && c.x + 2 < map.Size.x && !c.Fogged(map) && c.Standable(map) &&
            map.edificeGrid[c] == null && (map.terrainGrid.TerrainAt(c)?.holdSnowOrSand ?? false) &&
            Enumerable.Range(1, 2).All(dx => {
                var next = c + new IntVec3(dx, 0, 0);
                return !next.Fogged(map) && next.Standable(map) && map.edificeGrid[next] == null;
            }));
        IntVec3 envCell2 = envCell1 + new IntVec3(1, 0, 0);
        IntVec3 envCell3 = envCell1 + new IntVec3(2, 0, 0);
        opsEnvHasTox = ModsConfig.BiotechActive;
        map.gasGrid.SetDirect(envCell1, 0, opsEnvHasTox ? (byte)255 : (byte)0, 0, 0); // ToxGas (Biotech)
        map.gasGrid.SetDirect(envCell2, 255, 0, 0, 0); // BlindSmoke
        AccessTools.Field(typeof(GasGrid), "anyGasEverAdded")!.SetValue(map.gasGrid, true);
        map.snowGrid.SetDepth(envCell1, 0.8f);
        opsEnvHasPol = ModsConfig.BiotechActive && map.pollutionGrid != null && map.pollutionGrid.CanPollute(envCell1);
        if (opsEnvHasPol) map.pollutionGrid!.SetPolluted(envCell1, true, silent: true);
        var falloutDef = DefDatabase<GameConditionDef>.GetNamedSilentFail("ToxicFallout");
        if (falloutDef != null && !map.gameConditionManager.ConditionIsActive(falloutDef))
        {
            var gc = GameConditionMaker.MakeCondition(falloutDef, 60000);
            gc.gameConditionManager = map.gameConditionManager;
            gc.suppressEndMessage = true;
            ((List<GameCondition>)AccessTools.Field(typeof(GameConditionManager), "activeConditions")!.GetValue(map.gameConditionManager)!).Add(gc);
        }
        opsEnvCell1Packed = RemoteCommandPacket.PackCell(envCell1.x, envCell1.z);
        opsEnvCell2Packed = RemoteCommandPacket.PackCell(envCell2.x, envCell2.z);
        opsEnvCell3Packed = RemoteCommandPacket.PackCell(envCell3.x, envCell3.z);

        int hostRoofCount = map.AllCells.Count(c => map.roofGrid.RoofAt(c) != null);
        if (independent) PrepareAnimalTable(map);
        PrepareThemedArea(map);
        File.WriteAllText(OpsFile("fixture"), string.Join(",",
            opsColonistId, opsRaiderId, opsSpotId, opsBenchId, opsBedId, opsHeaterId,
            opsBpCellPacked, opsPlanCellPacked, opsGotoCellPacked, opsProjectDef, opsWorkDef, opsRaiderApparelCount, hostRoofCount,
            opsEnvCell1Packed, opsEnvCell2Packed, opsEnvCell3Packed, opsEnvHasPol ? "1" : "0", opsEnvHasTox ? "1" : "0"));
        Log($"OPS_FIXTURE_READY colonist={opsColonistId} raider={opsRaiderId} project={opsProjectDef} work={opsWorkDef} hostRoofs={hostRoofCount} envTox={opsEnvHasTox} envPol={opsEnvHasPol}");
        return true;
    }

    private static void CheckFullOps(Map map, long elapsed)
    {
        if (independent && owner) TickAnimalHost(map);
        if (elapsed > (owner ? 150000 : 120000))
        {
            Finish($"fullops timeout stage={opsStage}");
            return;
        }
        if (opsStage >= 30 && opsStage < 50) { CheckTradeLoop(map); return; }
        if (owner) { TickFullOpsHost(map); return; }
        TickFullOpsGuest(map, elapsed);
    }

    private static void TickFullOpsHost(Map map)
    {
        RemoteCommandPacket.UnpackCell(opsBpCellPacked, out int bx, out int bz);
        RemoteCommandPacket.UnpackCell(opsPlanCellPacked, out int px, out int pz);
        RemoteCommandPacket.UnpackCell(opsGotoCellPacked, out int gx, out int gz);
        var bpCell = new IntVec3(bx, 0, bz);
        var planCell = new IntVec3(px, 0, pz);
        var gotoCell = new IntVec3(gx, 0, gz);

        switch (opsStage)
        {
            case 0 when opsColonist!.Drafted && opsColonist.drafter?.FireAtWill == false &&
                        (opsColonist.CurJobDef == JobDefOf.Goto || opsColonist.Position == gotoCell):
                Log("OPS_HOST_COMBAT_OK"); opsStage = 1; OpsMark("host-combat"); break;
            case 1 when !opsColonist!.Drafted:
                Log("OPS_HOST_UNDRAFT_OK"); opsStage = 2; OpsMark("host-undraft"); break;
            case 2 when WallBlueprintAt(map, bpCell) is { } placed:
                File.WriteAllText(OpsFile("bp-id"), placed.thingIDNumber.ToString());
                Log("OPS_HOST_BP_PLACED"); opsStage = 3; OpsMark("host-bp-placed"); break;
            case 3 when ConstructionCleared(map, bpCell):
                Log("OPS_HOST_BP_CANCELLED"); opsStage = 4; OpsMark("host-bp-cancelled"); break;
            case 4 when CheckDoorHunt(map) && CheckExtension(map) && map.planManager.PlanAt(planCell) != null:
                Log("OPS_HOST_PLAN_ADDED"); opsStage = 5; OpsMark("host-plan-added"); break;
            case 5 when map.planManager.PlanAt(planCell) == null:
                Log("OPS_HOST_PLAN_REMOVED"); opsStage = 6; OpsMark("host-plan-removed"); break;
            case 6 when map.zoneManager.AllZones.OfType<Zone_Growing>().Any(z => z.GetPlantDefToGrow()?.defName == "Plant_Rice" && !z.allowSow) &&
                        map.zoneManager.AllZones.OfType<Zone_Stockpile>().Any(z => z.settings.Priority == StoragePriority.Critical) &&
                        ConfirmThemedCopy(map):
                Log("OPS_HOST_ZONES_OK"); opsStage = 7; OpsMark("host-zones-ok"); break;
            case 7 when opsSpot!.BillStack.Bills.OfType<Bill_Production>().Any(b => b.repeatCount == 5 && b.suspended):
                Log("OPS_HOST_BILLS_OK"); opsStage = 8; OpsMark("host-bills-ok"); break;
            case 8 when Find.ResearchManager.GetProject()?.defName == opsProjectDef:
                Log("OPS_HOST_RESEARCH_STARTED"); opsStage = 9; OpsMark("host-research-on"); break;
            case 9 when Find.ResearchManager.GetProject() == null:
                Log("OPS_HOST_RESEARCH_STOPPED"); opsStage = 10; OpsMark("host-research-off"); break;
            case 10 when opsBed!.Medical:
                Log("OPS_HOST_BED_MEDICAL"); opsStage = 11; OpsMark("host-bed-med"); break;
            case 11 when !opsBed!.Medical && opsColonist!.ownership.OwnedBed == opsBed:
                Log("OPS_HOST_BED_ASSIGNED"); opsStage = 12; OpsMark("host-bed-assigned"); break;
            case 12 when opsColonist!.ownership.OwnedBed == null:
                Log("OPS_HOST_BED_RELEASED"); opsStage = 13; OpsMark("host-bed-released"); break;
            case 13 when CheckFacilities(map):
                Log("OPS_HOST_FACILITY_OK"); opsStage = 14; OpsMark("host-facility-ok"); break;
            case 14 when MatchesWorkSettings(1):
                WriteWorkSettings(opsColonist!, 2);
                OpsMark("host-work-return");
                opsStage = 140;
                break;
            case 140 when MatchesWorkSettings(3):
                WriteWorkSettings(opsColonist!, 4);
                Log("OPS_HOST_WORK_PAWN_OK");
                RemoteControlHost.TogglePawnHostLock(opsColonist!);
                opsStage = 15;
                OpsMark("host-locked");
                break;
            case 15 when OpsSeen("guest-lock-tested"):
                if (opsColonist!.Drafted) { Finish("pawn lock failed on host"); return; }
                RemoteControlHost.TogglePawnHostLock(opsColonist);
                Log("OPS_HOST_LOCK_VERIFIED");
                opsStage = 16;
                OpsMark("host-lock-verified");
                break;
            case 16 when opsSawChat && opsSawSelection && OpsSeen("guest-env-initial"):
                RemoteCommandPacket.UnpackCell(opsEnvCell1Packed, out int e1x, out int e1z);
                RemoteCommandPacket.UnpackCell(opsEnvCell2Packed, out int e2x, out int e2z);
                RemoteCommandPacket.UnpackCell(opsEnvCell3Packed, out int e3x, out int e3z);
                if (opsEnvHasTox)
                {
                    map.gasGrid.SetDirect(new IntVec3(e1x, 0, e1z), 0u); // clear initial ToxGas
                    map.gasGrid.SetDirect(new IntVec3(e3x, 0, e3z), 0, 220, 0, 0); // spawn live new ToxGas cloud
                }
                else
                {
                    map.gasGrid.SetDirect(new IntVec3(e2x, 0, e2z), 0u); // clear initial BlindSmoke
                    map.gasGrid.SetDirect(new IntVec3(e3x, 0, e3z), 220, 0, 0, 0); // spawn live new BlindSmoke cloud
                }
                var fo = DefDatabase<GameConditionDef>.GetNamedSilentFail("ToxicFallout");
                if (fo != null)
                    ((List<GameCondition>)AccessTools.Field(typeof(GameConditionManager), "activeConditions")!.GetValue(map.gameConditionManager)!).RemoveAll(c => c?.def == fo);
                Log("OPS_HOST_CHAT_OK OPS_HOST_ENV_DELTA_SENT");
                OpsMark("host-done");
                opsStage = 17;
                break;
            case 17 when OpsSeen("guest-ready-capture"):
                // Change the same living enemy before capture so the next profile
                // must update an existing pawn rather than create a new one.
                var injury = opsRaider!.health.hediffSet.hediffs.First(h =>
                    h.def == GunshotDef && h.Part == opsRaider.RaceProps.body.corePart && h.Severity == 8f);
                injury.Tended(.75f, 1f);
                opsRaider.equipment.DestroyAllEquipment();
                var rifle = (ThingWithComps)ThingMaker.MakeThing(ThingDef.Named("Gun_AssaultRifle"));
                rifle.TryGetComp<CompQuality>().SetQuality(QualityCategory.Poor, null);
                rifle.HitPoints = 39;
                opsRaider.equipment.AddEquipment(rifle);
                OpsMark("host-treated-equipped");
                opsStage = 170;
                break;
            case 170 when OpsSeen("guest-verified-treatment"):
                opsRaider!.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
                opsRaider.guest.Recruitable = true;
                opsRaider.guest.resistance = 7.25f;
                opsRaider.guest.SetExclusiveInteraction(PrisonerInteractionModeDefOf.MaintainOnly);
                opsRaider.playerSettings.medCare = MedicalCareCategory.NoMeds;
                OpsMark("host-captured");
                opsStage = 18;
                break;
            case 18 when opsRaider!.guest.ExclusiveInteractionMode == PrisonerInteractionModeDefOf.AttemptRecruit &&
                         (int)opsRaider.playerSettings.medCare == 4:
                opsRaider.guest.resistance = 2.5f;
                OpsMark("host-verified-care-recruit");
                opsStage = 19;
                break;
            case 19 when OpsSeen("guest-care-returned"):
                if (ModsConfig.IdeologyActive)
                {
                    opsRaider!.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave);
                    opsRaider.needs.TryGetNeed<Need_Suppression>().CurLevel = .625f;
                    OpsMark("host-enslaved");
                    opsStage = 20;
                }
                else opsStage = 21;
                break;
            case 20 when opsRaider!.guest.slaveInteractionMode == SlaveInteractionModeDefOf.NoInteraction:
                OpsMark("host-verified-slave");
                opsStage = 21;
                break;
            case 21:
                opsRaider!.guest.SetGuestStatus(null);
                if (opsRaider.Faction != Faction.OfPlayer) opsRaider.SetFaction(Faction.OfPlayer);
                PreparePolicies();
                ChoosePolicies(opsRaider, 0);
                if (!HasPolicies(opsRaider, 0)) { Finish("host failed to set policies after recruitment"); return; }
                OpsMark("host-recruited");
                opsStage = 22;
                break;
            case 22 when HasPolicies(opsRaider!, 1):
                Log("OPS_HOST_POLICIES_ACCEPTED");
                ChoosePolicies(opsRaider!, 0);
                OpsMark("host-policy-return");
                opsStage = 30;
                break;
        }
    }

    private static void TickFullOpsGuest(Map map, long elapsed)
    {
        if (elapsed < 1500 || AccessTools.Field(typeof(Viewer), "_buildingThings").GetValue(null) is true) return;
        switch (opsStage)
        {
            case 0:
                var parts = File.ReadAllText(OpsFile("fixture")).Split(',');
                opsColonistId = int.Parse(parts[0]);
                opsRaiderId = int.Parse(parts[1]);
                opsSpotId = int.Parse(parts[2]);
                opsBenchId = int.Parse(parts[3]);
                opsBedId = int.Parse(parts[4]);
                opsHeaterId = int.Parse(parts[5]);
                opsBpCellPacked = int.Parse(parts[6]);
                opsPlanCellPacked = int.Parse(parts[7]);
                opsGotoCellPacked = int.Parse(parts[8]);
                opsProjectDef = parts[9];
                opsWorkDef = parts[10];
                opsRaiderApparelCount = int.Parse(parts[11]);
                int hostRoofCount = int.Parse(parts[12]);
                opsEnvCell1Packed = int.Parse(parts[13]);
                opsEnvCell2Packed = int.Parse(parts[14]);
                opsEnvCell3Packed = int.Parse(parts[15]);
                opsEnvHasPol = parts[16] == "1";
                opsEnvHasTox = parts.Length > 17 && parts[17] == "1";

                if (!OpsSeen("guest-env-initial"))
                {
                    int guestRoofCount = map.AllCells.Count(c => map.roofGrid.RoofAt(c) != null);
                    if (guestRoofCount != hostRoofCount) { Finish($"roof mismatch on replica map guest={guestRoofCount} host={hostRoofCount}"); return; }

                    RemoteCommandPacket.UnpackCell(opsEnvCell1Packed, out int g1x, out int g1z);
                    RemoteCommandPacket.UnpackCell(opsEnvCell2Packed, out int g2x, out int g2z);
                    var ec1 = new IntVec3(g1x, 0, g1z);
                    var ec2 = new IntVec3(g2x, 0, g2z);
                    var gFallout = DefDatabase<GameConditionDef>.GetNamedSilentFail("ToxicFallout");
                    opsEnvInitialOk =
                        (!opsEnvHasTox || map.gasGrid.DensityAt(ec1, GasType.ToxGas) > 0) &&
                        map.gasGrid.DensityAt(ec2, GasType.BlindSmoke) > 0 &&
                        map.snowGrid.GetDepth(ec1) > 0.3f &&
                        (!opsEnvHasPol || map.pollutionGrid.IsPolluted(ec1)) &&
                        (gFallout == null || map.gameConditionManager.ConditionIsActive(gFallout));
                    if (!opsEnvInitialOk)
                    {
                        if (elapsed > 15000)
                            Finish($"env initial mismatch hasTox={opsEnvHasTox} tox={map.gasGrid.DensityAt(ec1, GasType.ToxGas)} smoke={map.gasGrid.DensityAt(ec2, GasType.BlindSmoke)} snow={map.snowGrid.GetDepth(ec1):0.00} pol={(opsEnvHasPol ? map.pollutionGrid.IsPolluted(ec1) : true)} fallout={(gFallout == null || map.gameConditionManager.ConditionIsActive(gFallout))}");
                        return;
                    }
                    Log($"OPS_REPLICA_CLEAN_MAP things={map.listerThings.AllThings.Count} roofs={guestRoofCount}/{hostRoofCount}");
                    Log($"OPS_ENV_INITIAL tox={map.gasGrid.DensityAt(ec1, GasType.ToxGas)} smoke={map.gasGrid.DensityAt(ec2, GasType.BlindSmoke)}");
                    OpsMark("guest-env-initial");
                }

                if (OpsResolve(opsColonistId) is not Pawn col || OpsResolve(opsRaiderId) is not Pawn rai)
                    return;
                opsColonist = col;
                opsRaider = rai;

                bool CoreWound(Pawn p, float severity) => p.health.hediffSet.hediffs.Any(h => h.def == GunshotDef &&
                    h.Part == p.RaceProps.body.corePart && Math.Abs(h.Severity - severity) < .01f);
                bool colInjured = CoreWound(col, 5f);
                bool raiInjured = CoreWound(rai, 8f);
                if (!colInjured || !raiInjured)
                {
                    if (elapsed > 15000) Finish($"health sync missing col={colInjured} rai={raiInjured}");
                    return;
                }
                if (opsRaider.health.hediffSet.BleedRateTotal <= 0f)
                { Finish("raider bleed rate is 0"); return; }
                if (rai.equipment?.Primary?.def.defName != "MeleeWeapon_Knife" ||
                    rai.equipment.Primary.Stuff != ThingDefOf.Steel || rai.apparel.WornApparelCount != opsRaiderApparelCount)
                {
                    if (elapsed > 15000) Finish($"gear mismatch {rai.equipment?.Primary?.def.defName} clothing={rai.apparel?.WornApparelCount}/{opsRaiderApparelCount}");
                    return;
                }
                Log("OPS_WEAPON_AND_APPAREL");
                Log("OPS_PAWN_AND_ENEMY_HEALTH");
                if (independent)
                {
                    if (!Viewer.CanSwitchBetweenHomeAndReplica || originalHome == null || map == originalHome)
                    { Finish("expected distinct homes"); return; }
                    if (Find.CurrentMap != map && !Viewer.SwitchToReplicaMap()) { Finish("cannot visit"); return; }
                    opsStage = 171;
                    break;
                }

                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.DraftToggle, PawnIds = [opsColonistId], BoolFlag = true });
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.FireAtWillToggle, PawnIds = [opsColonistId], BoolFlag = false });
                RemoteCommandPacket.UnpackCell(opsGotoCellPacked, out int gx, out int gz);
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.GotoCell, PawnIds = [opsColonistId], ClickX = gx + 0.5f, ClickZ = gz + 0.5f, PackedCells = [opsGotoCellPacked] });
                opsStage = 1;
                break;

            case 1 when OpsSeen("host-combat"):
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.DraftToggle, PawnIds = [opsColonistId], BoolFlag = false });
                opsStage = 2;
                break;

            case 2 when OpsSeen("host-undraft"):
                Log("OPS_COMBAT_ORDERS");
                GuestPlaceWall(map);
                opsStage = 3;
                break;

            case 3 when OpsSeen("host-bp-placed"):
                if (!GuestCancelWall(map)) return;
                opsStage = 4;
                break;

            case 4 when OpsSeen("host-bp-cancelled"):
                if (!ConstructionCleared(map, WallProbeCell()) || !CheckDoorHunt(map) || !CheckExtension(map)) return;
                Log("OPS_BLUEPRINT_ROUNDTRIP");
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateOrder, DefName = "PlanAdd", PackedCells = [opsPlanCellPacked] });
                opsStage = 5;
                break;

            case 5 when OpsSeen("host-plan-added"):
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateOrder, DefName = "PlanRemove", PackedCells = [opsPlanCellPacked] });
                opsStage = 6;
                break;

            case 6 when OpsSeen("host-plan-removed"):
                if (!RequestThemedCopy(map)) return;
                Log("OPS_DESIGNATIONS");
                RemoteCommandPacket.UnpackCell(opsPlanCellPacked, out int zcx, out int zcz);
                int idxGrow = map.cellIndices.CellToIndex(new IntVec3(zcx, 0, zcz));
                int idxStock = map.cellIndices.CellToIndex(new IntVec3(zcx + 2, 0, zcz));
                OpsSend(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.EditZone,
                    ZoneEdit = new ReplicaZoneEdit { Action = ZoneAction.CreateGrowing, Cells = [idxGrow] }
                });
                OpsSend(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.EditZone,
                    ZoneEdit = new ReplicaZoneEdit { Action = ZoneAction.CreateStockpile, Value = (int)StorageSettingsPreset.DefaultStockpile, Cells = [idxStock] }
                });
                opsStage = 7;
                break;

            case 7:
                RemoteCommandPacket.UnpackCell(opsPlanCellPacked, out int z1x, out int z1z);
                var gzObj = map.zoneManager.ZoneAt(new IntVec3(z1x, 0, z1z)) as Zone_Growing;
                var szObj = map.zoneManager.ZoneAt(new IntVec3(z1x + 2, 0, z1z)) as Zone_Stockpile;
                if (gzObj == null || szObj == null) return;
                var zSync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaZoneSync", true)!;
                var localZones = (System.Collections.IDictionary)AccessTools.Field(zSync, "Local").GetValue(null)!;
                int gId = -1, sId = -1;
                foreach (System.Collections.DictionaryEntry entry in localZones)
                {
                    var zObj = AccessTools.Field(entry.Value!.GetType(), "Target")?.GetValue(entry.Value);
                    if (ReferenceEquals(zObj, gzObj)) gId = (int)entry.Key;
                    else if (ReferenceEquals(zObj, szObj)) sId = (int)entry.Key;
                }
                if (gId < 0 || sId < 0) return;
                OpsSend(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.EditZone,
                    ZoneEdit = new ReplicaZoneEdit { Action = ZoneAction.Settings, ZoneId = gId, Plant = "Plant_Rice", AllowSow = false, AllowCut = true }
                });
                OpsSend(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.EditZone,
                    ZoneEdit = new ReplicaZoneEdit { Action = ZoneAction.Settings, ZoneId = sId, Priority = (byte)StoragePriority.Critical }
                });
                opsStage = 8;
                break;

            case 8 when OpsSeen("host-zones-ok") && ConfirmThemedCopy(map):
                Log("OPS_ZONES");
                if (OpsResolve(opsSpotId) is not Building_WorkTable wt) return;
                var rec = wt.def.AllRecipes.FirstOrDefault(r => r.AvailableNow && r.AvailableOnNow(wt) && !r.IsSurgery && r.MakeNewBill() is Bill_Production);
                if (rec == null) { Finish("no recipe on crafting spot"); return; }
                // Use native client BillStack hook path (exactly what clicking Add Bill in UI does).
                var bSync = typeof(Viewer).Assembly.GetType("RimSphere.Client.Replica.ReplicaBillSync", true)!;
                var views = (System.Collections.IDictionary)AccessTools.Field(bSync, "Views").GetValue(null)!;
                if (!views.Contains(opsSpotId)) return;
                var view = views[opsSpotId]!;
                long baseRev = (long)AccessTools.Field(view.GetType(), "Revision").GetValue(view)!;
                if (baseRev <= 0) return;
                var newRow = new ReplicaBills.Row(
                    Id: -1,
                    Recipe: rec.defName,
                    Flags: ReplicaBills.Options.Suspended,
                    Mode: ReplicaBills.Repeat.Count,
                    Times: 5,
                    Target: 0,
                    Unpause: -1,
                    Radius: 999f,
                    Worker: 0,
                    MinSkill: 0,
                    MaxSkill: 20,
                    Output: ReplicaBills.Store.Best,
                    OutputId: 0,
                    IncludeId: 0,
                    HitPoints: new ReplicaHitPoints(0f, 1f),
                    Quality: new ReplicaQuality(0, 6),
                    Name: "",
                    Filter: new ReplicaStorageFilter([], [], new ReplicaHitPoints(0f, 1f), new ReplicaQuality(0, 6)));
                OpsSend(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.EditBill, ClickedThingIds = [opsSpotId],
                    BillEdit = new ReplicaBillEdit { ThingId = opsSpotId, BaseRevision = baseRev, Data = ReplicaBills.Encode([newRow]) }
                });
                opsStage = 9;
                break;

            case 9 when OpsSeen("host-bills-ok"):
            {
                // In a pure mirror, exercise the actual guest API and Harmony
                // input route. An independent guest owns a different manager,
                // so this case must send directly and leave its home alone.
                var choice = DefDatabase<ResearchProjectDef>.GetNamed(opsProjectDef);
                if (Viewer.ShouldIsolatePureCoopReplica &&
                    (choice.IsHidden || !choice.CanStartNow || Find.ResearchManager.GetProject() != null)) break;
                Log("OPS_BILLS");
                if (Viewer.ShouldIsolatePureCoopReplica)
                {
                    Log("OPS_GUEST_RESEARCH_START " + choice.defName);
                    Find.ResearchManager.SetCurrentProject(choice);
                }
                else OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.SetResearchProject, BoolFlag = true, DefName = opsProjectDef, StuffDefName = "" });
                opsStage = 10;
                break;
            }

            case 10 when OpsSeen("host-research-on") &&
                (!Viewer.ShouldIsolatePureCoopReplica || Find.ResearchManager.GetProject()?.defName == opsProjectDef):
                if (Viewer.ShouldIsolatePureCoopReplica)
                {
                    Log("OPS_GUEST_RESEARCH_STOP " + opsProjectDef);
                    Find.ResearchManager.StopProject(DefDatabase<ResearchProjectDef>.GetNamed(opsProjectDef));
                }
                else OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.SetResearchProject, BoolFlag = false, DefName = opsProjectDef, StuffDefName = opsProjectDef });
                opsStage = 11;
                break;

            case 11 when OpsSeen("host-research-off") &&
                (!Viewer.ShouldIsolatePureCoopReplica || Find.ResearchManager.GetProject() == null):
                Log("OPS_RESEARCH");
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditBed, ClickedThingIds = [opsBedId], Label = "Medical", IntValue = 1 });
                opsStage = 12;
                break;

            case 12 when OpsSeen("host-bed-med"):
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditBed, ClickedThingIds = [opsBedId], Label = "Medical", IntValue = 0 });
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditBed, ClickedThingIds = [opsBedId], Label = "Assign", PawnIds = [opsColonistId] });
                opsStage = 13;
                break;

            case 13 when OpsSeen("host-bed-assigned"):
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditBed, ClickedThingIds = [opsBedId], Label = "Release", PawnIds = [opsColonistId] });
                opsStage = 14;
                break;

            case 14 when OpsSeen("host-bed-released") && CheckFacilities(map):
                Log("OPS_BED");
                opsStage = 15;
                break;

            case 15 when OpsSeen("host-facility-ok") && MatchesWorkSettings(0):
                Log("OPS_FACILITY");
                WriteWorkHours((Pawn)OpsResolve(opsColonistId)!, 1);
                FlushWorkPanel(isWork: false);
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.SetWorkPriority, PawnIds = [opsColonistId], DefName = opsWorkDef, IntValue = 1 });
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditPawn, PawnIds = [opsColonistId], PawnEdit = new ReplicaPawnEdit { Action = ReplicaPawnAction.SetCare, Value = (int)MedicalCareCategory.NoMeds } });
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditPawn, PawnIds = [opsColonistId], PawnEdit = new ReplicaPawnEdit { Action = ReplicaPawnAction.SetSelfTend, Value = 1 } });
                opsStage = 16;
                break;

            case 16 when OpsSeen("host-work-return") && MatchesWorkSettings(2):
                WriteWorkSettings((Pawn)OpsResolve(opsColonistId)!, 3);
                FlushWorkPanel(isWork: true);
                FlushWorkPanel(isWork: false);
                AccessTools.Method(WorkType("ReplicaPawnSync"), "Tick").Invoke(null, null);
                opsStage = 161;
                break;
            case 161 when OpsSeen("host-locked") && MatchesWorkSettings(4):
                Log("OPS_TIMETABLE_ROUNDTRIP");
                Log("OPS_WORK_CARE_ROUNDTRIP");
                Log("OPS_WORK_TIMETABLE");
                opsLockReplyReceived = false;
                OpsSend(new RemoteCommandPacket { RequestId = "ops-lock-check", Kind = RemoteCommandKind.DraftToggle, PawnIds = [opsColonistId], BoolFlag = true });
                opsStage = 160;
                break;

            case 160 when opsLockReplyReceived:
                OpsMark("guest-lock-tested");
                opsStage = 17;
                break;

            case 17 when OpsSeen("host-lock-verified"):
                Log("OPS_PAWN_LOCK");
                Client.Transport.Send(new ChatSendPacket { ChatChannel = ChatChannel.Global, Text = "OPS_PING_CHAT" });
                var sel = new CoopSelectionPacket { SettlementKey = Viewer.ActiveSettlementKey };
                sel.Targets.Add(new SelectionTarget(SelectionKind.Thing, opsColonistId, (ushort)opsColonist!.Position.x, (ushort)opsColonist.Position.z));
                Client.Transport.Send(sel);
                OpsSend(new RemoteCommandPacket { RequestId = "ops-query-gizmos", Kind = RemoteCommandKind.QueryGizmos, PawnIds = [opsColonistId] });
                opsStage = 18;
                break;

            case 18 when OpsSeen("host-done") && opsSawGizmos:
                RemoteCommandPacket.UnpackCell(opsEnvCell1Packed, out int d1x, out int d1z);
                RemoteCommandPacket.UnpackCell(opsEnvCell2Packed, out int d2x, out int d2z);
                RemoteCommandPacket.UnpackCell(opsEnvCell3Packed, out int d3x, out int d3z);
                var dc1 = new IntVec3(d1x, 0, d1z);
                var dc2 = new IntVec3(d2x, 0, d2z);
                var dc3 = new IntVec3(d3x, 0, d3z);
                var dFallout = DefDatabase<GameConditionDef>.GetNamedSilentFail("ToxicFallout");
                opsEnvDeltaOk = (opsEnvHasTox
                    ? map.gasGrid.DensityAt(dc1, GasType.ToxGas) == 0 && map.gasGrid.DensityAt(dc3, GasType.ToxGas) > 0
                    : map.gasGrid.DensityAt(dc2, GasType.BlindSmoke) == 0 && map.gasGrid.DensityAt(dc3, GasType.BlindSmoke) > 0) &&
                    (dFallout == null || !map.gameConditionManager.ConditionIsActive(dFallout));
                if (!opsEnvDeltaOk) return;
                Log("OPS_ENV_LIVE_GAS_DELTA");
                Log($"OPS_CHAT_SELECTION OPS_GIZMOS count={opsGizmoCount}");
                OpsMark("guest-ready-capture");
                opsStage = 170;
                break;
            case 171:
                if (!TickAnimalGuest(map)) return;
                opsStage = 172;
                break;
            case 172:
                if (!TickNativeTabs(map)) return;
                OpsMark("guest-ready-capture");
                opsStage = 170;
                break;
            case 170 when OpsSeen("host-treated-equipped") && OpsResolve(opsRaiderId) is Pawn treated &&
                          treated.equipment?.Primary is { HitPoints: 39 } changed &&
                          changed.def.defName == "Gun_AssaultRifle" &&
                          changed.TryGetComp<CompQuality>()?.Quality == QualityCategory.Poor &&
                          treated.health.hediffSet.hediffs.Any(h => h.def == GunshotDef &&
                              h.Part == treated.RaceProps.body.corePart && h.TryGetComp<HediffComp_TendDuration>()?.tendTicksLeft > 0):
                Log("OPS_LIVE_TEND_AND_WEAPON_SWAP");
                OpsMark("guest-verified-treatment");
                opsStage = 19;
                break;
            case 19 when OpsSeen("host-captured") && OpsResolve(opsRaiderId) is Pawn captive &&
                         map.mapPawns.PrisonersOfColonySpawned.Contains(captive) && captive.guest.resistance == 7.25f:
                // Modify native fields exactly like the dropdown and visitor tab, without OpsSend.
                captive.playerSettings.medCare = (MedicalCareCategory)4;
                captive.guest.SetExclusiveInteraction(PrisonerInteractionModeDefOf.AttemptRecruit);
                OpsMark("guest-care-recruit");
                opsStage = 20;
                break;
            case 20 when OpsSeen("host-verified-care-recruit") && OpsResolve(opsRaiderId) is Pawn returned &&
                         returned.guest.resistance == 2.5f && (int)returned.playerSettings.medCare == 4 &&
                         returned.guest.ExclusiveInteractionMode == PrisonerInteractionModeDefOf.AttemptRecruit:
                Log("OPS_PRISONER_ROUNDTRIP");
                custodyStart = Now;
                OpsMark("guest-care-returned");
                opsStage = ModsConfig.IdeologyActive ? 21 : 22;
                break;
            case 21 when OpsSeen("host-enslaved") && OpsResolve(opsRaiderId) is Pawn slave &&
                         map.mapPawns.SlavesOfColonySpawned.Contains(slave) &&
                         slave.needs.TryGetNeed<Need_Suppression>()?.CurLevel == .625f:
                slave.guest.slaveInteractionMode = SlaveInteractionModeDefOf.NoInteraction;
                OpsMark("guest-slave-change");
                opsStage = 22;
                break;
            case 22 when OpsSeen("host-recruited") && testPolicies == null:
                PreparePolicies();
                break;
            case 22 when OpsSeen("host-recruited") && OpsResolve(opsRaiderId) is Pawn recruited &&
                         recruited.IsColonist && !recruited.IsSlave && !recruited.IsPrisoner &&
                         !map.mapPawns.SlavesAndPrisonersOfColonySpawned.Contains(recruited) && HasPolicies(recruited, 0):
                if (ModsConfig.IdeologyActive && !OpsSeen("host-verified-slave")) { Finish("slave mode ignored"); return; }
                Log("OPS_CAPTIVITY_TO_COLONIST ideology=" + ModsConfig.IdeologyActive);
                ChoosePolicies(recruited, 1);
                OpsMark("guest-policy-assigned");
                opsStage = 23;
                break;
            case 23 when OpsSeen("host-policy-return") && OpsResolve(opsRaiderId) is Pawn reassigned && HasPolicies(reassigned, 0):
                if (independent && !CheckHomeSpeed()) return;
                Log("OPS_POLICIES_ROUNDTRIP");
                if (independent)
                {
                    CheckHomeSave();
                    if (!Viewer.SwitchToHomeMap() || Find.CurrentMap != originalHome ||
                        !Viewer.SwitchToReplicaMap() || Find.CurrentMap != map ||
                        !Viewer.SwitchToHomeMap() || Find.CurrentMap != originalHome)
                    { Finish("wrong home after switching"); return; }
                    Log("OPS_INDEPENDENT_HOME_RETURN");
                    Viewer.CloseReplica();
                    SaveAfterLeaving();
                    RimSphere.Client.RimSphereRuntime.Disconnect("probe reload");
                    reloadingHome = true;
                    GameDataSaveLoader.CheckVersionAndLoadGame(LocalHomeCopy);
                    return;
                }
                OpsMark("guest-ready-trade");
                opsStage = 30;
                break;
            case 22 or 23 when Now - custodyStart > 27000 && OpsResolve(opsRaiderId) is Pawn stalled:
                Finish($"guest stage {opsStage}: colonist={stalled.IsColonist} slave={stalled.IsSlave} prisoner={stalled.IsPrisoner} registered={map.mapPawns.SlavesAndPrisonersOfColonySpawned.Contains(stalled)} food={stalled.foodRestriction?.CurrentFoodPolicy.id} clothes={stalled.outfits?.CurrentApparelPolicy.id} drugs={stalled.drugs?.CurrentPolicy.id} reading={stalled.reading?.CurrentPolicy.id} hostility={stalled.playerSettings?.hostilityResponse}");
                break;
        }
    }
}
