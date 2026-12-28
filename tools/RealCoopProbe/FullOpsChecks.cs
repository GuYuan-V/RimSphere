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
    private static bool opsSawChat, opsSawGizmos, opsLockReplyReceived;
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
    private static void OpsMark(string name) { Log("ops " + opsStage + " " + name); File.WriteAllText(OpsFile(name), "1"); }
    private static void OpsSend(RemoteCommandPacket cmd)
    {
        cmd.SettlementKey = Viewer.ActiveSettlementKey;
        if (string.IsNullOrEmpty(cmd.RequestId)) cmd.RequestId = "ops-" + Guid.NewGuid().ToString("N")[..8];
        Client.Transport.Send(cmd);
    }

    private static void AttachFullOpsHooks(Harmony patch)
    {
        if (owner)
        {
            var chatAlerts = typeof(Client).Assembly.GetType("RimSphere.Client.UI.ChatAlerts", true)!;
            patch.Patch(AccessTools.Method(chatAlerts, "Receive"),
                postfix: new HarmonyMethod(typeof(Trial), nameof(OpsOnChat)));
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

    private static void OpsOnGizmos(RemoteReplyPacket reply)
    {
        if (!reply.Success)
            Log($"OPS_REPLY_ERR req={reply.RequestId} msg={reply.Message}");
        if (reply.RequestId == "ops-lock-check")
            opsLockReplyReceived = true;
        if (reply.Gizmos.Count > 0)
        {
            opsSawGizmos = true;
            opsGizmoCount = reply.Gizmos.Count;
        }
    }

    private static bool PrepareFullOps(Map map)
    {
        if (opsColonist != null) return true;
        Resume();
        var capable = map.mapPawns.FreeColonistsSpawned.Where(p =>
            p.CanTakeOrder && !p.Downed && p.drafter != null && p.workSettings?.EverWork == true && p.timetable != null).ToList();
        opsColonist = capable.FirstOrDefault(p => !p.WorkTagIsDisabled(WorkTags.Caring)) ?? capable.FirstOrDefault();
        if (opsColonist == null) return false;
        opsColonist.ownership?.UnclaimBed();
        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        opsColonistId = opsColonist.thingIDNumber;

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

        Faction hostile = Find.FactionManager.AllFactions.FirstOrDefault(f => f.HostileTo(Faction.OfPlayer)) ?? Faction.OfPirates;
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

        var research = DefDatabase<ResearchProjectDef>.AllDefsListForReading.First(t =>
            t.knowledgeCategory == null && t.baseCost > 0 && t.CanStartNow &&
            (t.tab == null || Find.ResearchManager.TabInfoVisible(t.tab)));
        opsProjectDef = research.defName;
        if (Find.ResearchManager.GetProject() is { } activeProj)
            Find.ResearchManager.StopProject(activeProj);

        var work = DefDatabase<WorkTypeDef>.AllDefsListForReading.First(w => w.visible && !opsColonist.WorkTypeIsDisabled(w));
        opsWorkDef = work.defName;
        Current.Game.playSettings.useWorkPriorities = true;
        opsColonist.workSettings.SetPriority(work, 3);

        // Seed initial Gas (ToxGas + BlindSmoke), Snow, Pollution (if Biotech), and ToxicFallout for Round 36 live sync test.
        IntVec3 envCell1 = GenRadial.RadialCellsAround(opsColonist.Position + new IntVec3(-4, 0, 0), 45, true).First(c =>
            c.InBounds(map) && c.x + 2 < map.Size.x && !c.Fogged(map) && c.Standable(map) &&
            map.edificeGrid[c] == null && (map.terrainGrid.TerrainAt(c)?.holdSnowOrSand ?? false));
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
        File.WriteAllText(OpsFile("fixture"), string.Join(",",
            opsColonistId, opsRaiderId, opsSpotId, opsBenchId, opsBedId, opsHeaterId,
            opsBpCellPacked, opsPlanCellPacked, opsGotoCellPacked, opsProjectDef, opsWorkDef, opsRaiderApparelCount, hostRoofCount,
            opsEnvCell1Packed, opsEnvCell2Packed, opsEnvCell3Packed, opsEnvHasPol ? "1" : "0", opsEnvHasTox ? "1" : "0"));
        Log($"OPS_FIXTURE_READY colonist={opsColonistId} raider={opsRaiderId} project={opsProjectDef} work={opsWorkDef} hostRoofs={hostRoofCount} envTox={opsEnvHasTox} envPol={opsEnvHasPol}");
        return true;
    }

    private static void CheckFullOps(Map map, long elapsed)
    {
        if (elapsed > (owner ? 150000 : 120000))
        {
            Finish($"fullops timeout stage={opsStage}");
            return;
        }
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
            case 2 when bpCell.GetThingList(map).Any(t => t is Blueprint_Build):
                Log("OPS_HOST_BP_PLACED"); opsStage = 3; OpsMark("host-bp-placed"); break;
            case 3 when !bpCell.GetThingList(map).Any(t => t is Blueprint_Build):
                Log("OPS_HOST_BP_CANCELLED"); opsStage = 4; OpsMark("host-bp-cancelled"); break;
            case 4 when map.planManager.PlanAt(planCell) != null:
                Log("OPS_HOST_PLAN_ADDED"); opsStage = 5; OpsMark("host-plan-added"); break;
            case 5 when map.planManager.PlanAt(planCell) == null:
                Log("OPS_HOST_PLAN_REMOVED"); opsStage = 6; OpsMark("host-plan-removed"); break;
            case 6 when map.zoneManager.AllZones.OfType<Zone_Growing>().Any(z => z.GetPlantDefToGrow()?.defName == "Plant_Rice" && !z.allowSow) &&
                        map.zoneManager.AllZones.OfType<Zone_Stockpile>().Any(z => z.settings.Priority == StoragePriority.Critical):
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
            case 13 when MathF.Abs(opsHeater!.GetComp<CompTempControl>().TargetTemperature - 24f) < 0.01f &&
                         opsHeater.GetComp<CompFlickable>().WantsFlick():
                Log("OPS_HOST_FACILITY_OK"); opsStage = 14; OpsMark("host-facility-ok"); break;
            case 14 when opsColonist!.workSettings.GetPriority(DefDatabase<WorkTypeDef>.GetNamed(opsWorkDef)) == 1 &&
                         opsColonist.playerSettings.medCare == MedicalCareCategory.NoMeds &&
                         opsColonist.playerSettings.selfTend:
                Log("OPS_HOST_WORK_PAWN_OK");
                RemoteControlHost.TogglePawnHostLock(opsColonist);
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
            case 16 when opsSawChat && OpsSeen("guest-env-initial"):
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
                    Log("OPS_ENV_INITIAL");
                    OpsMark("guest-env-initial");
                }

                if (OpsResolve(opsColonistId) is not Pawn col || OpsResolve(opsRaiderId) is not Pawn rai)
                    return;
                opsColonist = col;
                opsRaider = rai;

                bool colInjured = opsColonist.health.hediffSet.hediffs.Any(h => h.def == GunshotDef);
                bool raiInjured = opsRaider.health.hediffSet.hediffs.Any(h => h.def == GunshotDef);
                if (!colInjured || !raiInjured)
                {
                    if (elapsed > 15000) Finish($"health sync missing col={colInjured} rai={raiInjured}");
                    return;
                }
                if (opsRaider.health.hediffSet.BleedRateTotal <= 0f)
                { Finish("raider bleed rate is 0"); return; }
                Log("OPS_PAWN_AND_ENEMY_HEALTH");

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
                OpsSend(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.DesignateBuild, DefName = "Wall", StuffDefName = "WoodLog",
                    PackedCells = [opsBpCellPacked], Rotation = 0
                });
                opsStage = 3;
                break;

            case 3 when OpsSeen("host-bp-placed"):
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateOrder, DefName = "Cancel", PackedCells = [opsBpCellPacked] });
                opsStage = 4;
                break;

            case 4 when OpsSeen("host-bp-cancelled"):
                Log("OPS_BLUEPRINT_ROUNDTRIP");
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateOrder, DefName = "PlanAdd", PackedCells = [opsPlanCellPacked] });
                opsStage = 5;
                break;

            case 5 when OpsSeen("host-plan-added"):
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateOrder, DefName = "PlanRemove", PackedCells = [opsPlanCellPacked] });
                opsStage = 6;
                break;

            case 6 when OpsSeen("host-plan-removed"):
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

            case 8 when OpsSeen("host-zones-ok"):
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
                Log("OPS_BILLS");
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.SetResearchProject, BoolFlag = true, DefName = opsProjectDef, StuffDefName = "" });
                opsStage = 10;
                break;

            case 10 when OpsSeen("host-research-on"):
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.SetResearchProject, BoolFlag = false, DefName = opsProjectDef, StuffDefName = opsProjectDef });
                opsStage = 11;
                break;

            case 11 when OpsSeen("host-research-off"):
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

            case 14 when OpsSeen("host-bed-released"):
                Log("OPS_BED");
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditGrower, ClickedThingIds = [opsHeaterId], Label = "Temperature", IntValue = 3000 });
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditGrower, ClickedThingIds = [opsHeaterId], Label = "Flick", IntValue = 0 });
                opsStage = 15;
                break;

            case 15 when OpsSeen("host-facility-ok"):
                Log("OPS_FACILITY");
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.SetWorkPriority, PawnIds = [opsColonistId], DefName = opsWorkDef, IntValue = 1 });
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditPawn, PawnIds = [opsColonistId], PawnEdit = new ReplicaPawnEdit { Action = ReplicaPawnAction.SetCare, Value = (int)MedicalCareCategory.NoMeds } });
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.EditPawn, PawnIds = [opsColonistId], PawnEdit = new ReplicaPawnEdit { Action = ReplicaPawnAction.SetSelfTend, Value = 1 } });
                opsStage = 16;
                break;

            case 16 when OpsSeen("host-locked"):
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
                OpsSend(new RemoteCommandPacket { Kind = RemoteCommandKind.QueryGizmos, PawnIds = [opsColonistId] });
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
                Finish("completed");
                break;
        }
    }
}
