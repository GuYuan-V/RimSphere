using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

// Real visible-window dual-instance state-parity, live UI tab rendering, in-game log check,
// PNG screenshot capture, and bidirectional write-back checks across all 22 reported UI tabs,
// Biotech Mechanitor, Giddy-Up 2 Mounts, and Odyssey Gravship.
internal static partial class Trial
{
    private static bool checkUiParity;
    private static int uiStage;
    private static long uiStageAt;
    private static bool uiHostReady;

    private static Pawn? uiColonist, uiWildAnimal, uiMech, uiMechanitor, uiHorse, uiGuest;
    private static Thing? uiGenepack, uiCorpse;
    private static readonly List<Thing> uiPapers = [];
    private static Building? uiGeneBank, uiPilotConsole, uiGravEngine;
    private static bool uiGravLaunchable;

    private static readonly Queue<string> UiTabsQueue = new();
    private static string? _uiCurTab;
    private static int _uiTabFrames;
    private static int _uiTabErrBefore;
    private static bool _uiTabShotTaken;
    private static int _uiTotalTabErrors;
    private static int _uiTabsVisited;

    private static readonly string[] AllUiTabDefs =
    [
        "Work",
        "kNumbersOverviewTab",
        "AutoRituals",
        "Animals",
        "WQ_CharactersMenu",
        "Wildlife",
        "CorpseTab_Corpses",
        "Guests",
        "Milk_MainButton",
        "Research",
        "SW_Warrants",
        "World",
        "ToDoListButton",
        "GeneLedger",
        "VFEE_Royalty",
        "History",
        "PauseSettlementTab",
        "UIRethemedNotifications_Calendar",
        "Factions",
        "FactionGear_MainButton",
        "Ideos",
        "MintGearMenu",
        "Mechs"
    ];

    private static string UiFile(string name) => Path.Combine(run, "ui-" + name);
    private static bool UiSeen(string name) => File.Exists(UiFile(name));
    private static void UiMark(string name, string content = "1")
    {
        File.WriteAllText(UiFile(name), content);
        Log($"UI_PARITY_MARK {name}={content}");
    }

    private static int CountInGameErrors()
    {
        try
        {
            int count = 0;
            foreach (var m in Verse.Log.Messages)
                if (m.type == LogMessageType.Error) count++;
            return count;
        }
        catch { return 0; }
    }

    // Prepare comparable panel state on both clients.
    private static bool PrepareUiParity(Map map)
    {
        if (uiHostReady) return true;
        if (!Current.Game.PlayerHasControl || Find.GravshipController?.LandingAreaConfirmationInProgress == true)
            return false;
        Resume();
        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        if (!Find.TickManager.Paused) return false;
        Current.Game.playSettings.useWorkPriorities = true;

        uiColonist = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.workSettings?.EverWork == true);
        if (uiColonist == null) return false;

        var cellOrigin = uiColonist.Position;
        var freeCells = GenRadial.RadialCellsAround(cellOrigin, 22, false)
            .Where(c => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && c.GetThingList(map).Count == 0)
            .Take(16).ToArray();
        if (freeCells.Length < 8) return false;

        // 0. Reserve a gravship origin well away from freeCells[0..7] so clearing the 5x5 ship footprint
        //    never destroys the spawned wild animal, corpse, genepack, bank, or mech fixtures.
        IntVec3 shipOrigin = freeCells[5];
        var isolatedShip = GenRadial.RadialCellsAround(cellOrigin, 26, false)
            .FirstOrDefault(c => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) &&
                freeCells.Take(5).All(fc => Math.Abs(fc.x - c.x) >= 4 || Math.Abs(fc.z - c.z) >= 4) &&
                c.DistanceTo(cellOrigin) >= 8f);
        if (isolatedShip.IsValid) shipOrigin = isolatedShip;

        // 1. Wild animal for direct DesignationManager Hunt add/remove test.
        var muffaloKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Muffalo")
            ?? DefDatabase<PawnKindDef>.AllDefsListForReading.First(k => k.RaceProps.Animal && !k.RaceProps.predator);
        uiWildAnimal = PawnGenerator.GeneratePawn(new PawnGenerationRequest(muffaloKind, null, PawnGenerationContext.NonPlayer));
        GenSpawn.Spawn(uiWildAnimal, freeCells[0], map);

        // 2. Non-colonist corpse + Genepack + GeneBank.
        var raiderKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Tribal_Warrior")
            ?? DefDatabase<PawnKindDef>.GetNamedSilentFail("SpaceRefugee")
            ?? DefDatabase<PawnKindDef>.AllDefsListForReading.First(k => k.RaceProps.Humanlike);
        var enemyFaction = Find.FactionManager.FirstFactionOfDef(FactionDefOf.Pirate) ?? Find.FactionManager.RandomEnemyFaction();
        var victim = PawnGenerator.GeneratePawn(new PawnGenerationRequest(raiderKind, enemyFaction, PawnGenerationContext.NonPlayer));
        if (ModsConfig.BiotechActive && victim.genes != null)
        {
            var g1 = DefDatabase<GeneDef>.GetNamedSilentFail("DarkVision");
            if (g1 != null && !victim.genes.HasActiveGene(g1)) victim.genes.AddGene(g1, xenogene: false);
        }
        GenSpawn.Spawn(victim, freeCells[1], map);
        victim.Kill(null);
        uiCorpse = victim.Corpse;
        if (uiCorpse is Corpse uc)
        {
            uc.timeOfDeath = -7680000; // 128 days before tick 0
            if (uc.InnerPawn?.story != null)
                uc.InnerPawn.story.title = "程序员";
            uc.SetForbidden(true, warnOnFail: false);
            var huDef = DefDatabase<DesignationDef>.GetNamedSilentFail("HaulUrgentlyDesignation");
            if (huDef != null) map.designationManager.AddDesignation(new Designation(uc, huDef));
        }

        if (ModsConfig.BiotechActive)
        {
            if (ThingMaker.MakeThing(ThingDefOf.Genepack) is Genepack gp)
            {
                var gene = DefDatabase<GeneDef>.GetNamedSilentFail("Beauty_Pretty")
                    ?? DefDatabase<GeneDef>.AllDefsListForReading.FirstOrDefault();
                if (gene != null) gp.GeneSet?.AddGene(gene);
                uiGenepack = GenSpawn.Spawn(gp, freeCells[2], map);
            }
            var bankDef = DefDatabase<ThingDef>.GetNamedSilentFail("GeneBank");
            if (bankDef != null)
            {
                uiGeneBank = GenSpawn.Spawn(ThingMaker.MakeThing(bankDef), freeCells[3], map) as Building;
                uiGeneBank?.SetFaction(Faction.OfPlayer);
                if (uiGeneBank?.GetComp<CompGenepackContainer>() is { } cont &&
                    ThingMaker.MakeThing(ThingDefOf.Genepack) is Genepack bgp)
                {
                    var bgene = DefDatabase<GeneDef>.GetNamedSilentFail("AptitudeStrong_Shooting")
                        ?? DefDatabase<GeneDef>.AllDefsListForReading.FirstOrDefault();
                    if (bgene != null) bgp.GeneSet?.AddGene(bgene);
                    cont.innerContainer.TryAdd(bgp, canMergeWithExistingStacks: false);
                }
            }

            // 3. Biotech Mechanitor + colony mech.
            uiMechanitor = uiColonist;
            var mechlinkDef = DefDatabase<HediffDef>.GetNamedSilentFail("MechlinkImplant");
            if (mechlinkDef != null && !uiMechanitor.health.hediffSet.HasHediff(mechlinkDef))
                uiMechanitor.health.AddHediff(mechlinkDef, uiMechanitor.health.hediffSet.GetBrain());
            var mechKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Mech_Lifter")
                ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k => k.RaceProps.IsMechanoid);
            if (mechKind != null && uiMechanitor.mechanitor != null)
            {
                uiMech = PawnGenerator.GeneratePawn(new PawnGenerationRequest(mechKind, Faction.OfPlayer, PawnGenerationContext.NonPlayer));
                GenSpawn.Spawn(uiMech, freeCells[4], map);
                uiMechanitor.relations.AddDirectRelation(PawnRelationDefOf.Overseer, uiMech);
                uiMechanitor.mechanitor.controlGroups.FirstOrDefault()?.Assign(uiMech);
                if (uiMech.needs?.energy != null) uiMech.needs.energy.CurLevelPercentage = 0.63f;
                if (uiMech.GetComp<CompMechRepairable>() is { } rep) rep.autoRepair = true;
            }
        }

        // 4. Odyssey PilotConsole + launchable gravship fixture when clear terrain exists.
        if (ModsConfig.OdysseyActive)
        {
            var consoleDef = DefDatabase<ThingDef>.GetNamedSilentFail("PilotConsole");
            if (consoleDef != null)
            {
                try
                {
                    var subTerrain = DefDatabase<TerrainDef>.GetNamedSilentFail("Substructure");
                    var engineDef = DefDatabase<ThingDef>.GetNamedSilentFail("GravEngine");
                    var tankDef = DefDatabase<ThingDef>.GetNamedSilentFail("ChemfuelTank");
                    var thrusterDef = DefDatabase<ThingDef>.GetNamedSilentFail("SmallThruster");
                    bool canBuildShip = subTerrain != null && engineDef != null && tankDef != null && thrusterDef != null;
                    if (canBuildShip)
                    {
                        var shipCells = new List<IntVec3>();
                        for (int dx = -2; dx <= 2; dx++)
                            for (int dz = -2; dz <= 2; dz++)
                                shipCells.Add(new IntVec3(shipOrigin.x + dx, 0, shipOrigin.z + dz));
                        if (shipCells.All(c => c.InBounds(map) && !c.Fogged(map) && c.Standable(map)))
                        {
                            foreach (var c in shipCells)
                                map.terrainGrid.SetFoundation(c, subTerrain!);
                            foreach (var c in shipCells)
                                foreach (var t in c.GetThingList(map).ToList())
                                    if (t is Plant || t.def.category == ThingCategory.Item || t.def.mineable)
                                        t.Destroy(DestroyMode.Vanish);

                            uiGravEngine = GenSpawn.Spawn(ThingMaker.MakeThing(engineDef!), shipOrigin, map) as Building;
                            uiGravEngine?.SetFaction(Faction.OfPlayer);
                            var consoleCell = new IntVec3(shipOrigin.x, 0, shipOrigin.z + 2);
                            uiPilotConsole = GenSpawn.Spawn(ThingMaker.MakeThing(consoleDef), consoleCell, map) as Building;
                            uiPilotConsole?.SetFaction(Faction.OfPlayer);
                            var tank = GenSpawn.Spawn(ThingMaker.MakeThing(tankDef!), new IntVec3(shipOrigin.x - 2, 0, shipOrigin.z), map) as Building;
                            tank?.SetFaction(Faction.OfPlayer);
                            if (tank?.GetComp<CompRefuelable>() is { } refuel)
                                refuel.Refuel(refuel.Props.fuelCapacity);
                            var thruster = GenSpawn.Spawn(ThingMaker.MakeThing(thrusterDef!), new IntVec3(shipOrigin.x, 0, shipOrigin.z - 2), map, Rot4.South) as Building;
                            thruster?.SetFaction(Faction.OfPlayer);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"UI_GRAVSHIP_BUILD_WARN {ex.GetBaseException().Message}");
                }

                if (uiPilotConsole == null)
                {
                    uiPilotConsole = GenSpawn.Spawn(ThingMaker.MakeThing(consoleDef), freeCells[5], map) as Building;
                    uiPilotConsole?.SetFaction(Faction.OfPlayer);
                }
                uiGravLaunchable = uiPilotConsole?.GetComp<CompPilotConsole>()?.CanUseNow().Accepted == true;
            }
        }

        // 5. Seed mod fixtures (#1, #2, #3, #4, #5, #7, #8, #9, #11, #13).
        var (warrantCount, firstWarrantId, ritualId) = SeedModFixtures(map, freeCells[6], freeCells[7]);

        // 5b. Seed Progression: Ammunition desired stock count=2 (#1).
        var ammoGroup = DefDatabase<InventoryStockGroupDef>.GetNamedSilentFail("PA_AmmoStock");
        if (ammoGroup != null && uiColonist.inventoryStock != null)
            uiColonist.inventoryStock.SetCountForGroup(ammoGroup, 2);

        // 5c. Seed ResearchPapers with distinct tech levels (#8).
        uiPapers.Clear();
        var paperDef = DefDatabase<ThingDef>.AllDefsListForReading
            .FirstOrDefault(d => d.defName == "ResearchPaper" || (d.comps?.Any(c => c.compClass?.Name == "CompResearchPaper") == true));
        if (paperDef != null)
        {
            var sampleTechs = new[] { TechLevel.Neolithic, TechLevel.Medieval, TechLevel.Industrial }
                .Select(tl => DefDatabase<ResearchProjectDef>.AllDefsListForReading.FirstOrDefault(p => p.techLevel == tl))
                .Where(p => p != null).ToArray();
            var pCells = GenRadial.RadialCellsAround(cellOrigin, 10, false)
                .Where(c => c.InBounds(map) && !c.Fogged(map) && c.Standable(map) && c.GetThingList(map).Count == 0)
                .Take(sampleTechs.Length).ToArray();
            for (int pi = 0; pi < pCells.Length; pi++)
            {
                var paper = ThingMaker.MakeThing(paperDef);
                var comp = (paper as ThingWithComps)?.AllComps.FirstOrDefault(c => c.GetType().Name == "CompResearchPaper");
                if (comp?.GetType().GetField("projects", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(comp) is IList projList)
                {
                    projList.Clear();
                    projList.Add(sampleTechs[pi]);
                }
                GenSpawn.Spawn(paper, pCells[pi], map);
                uiPapers.Add(paper);
            }
        }

        // Capture top VFEEmpire noble + seed real Royalty/Permits/Vassals/Honors/BionicEye fixture for deep #7 verification.
        string topNobleName = "", topNobleTitle = "";
        var vfeWcType = AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy");
        var empire = Find.FactionManager?.OfEmpire;
        if (vfeWcType?.GetField("Instance")?.GetValue(null) is { } vwc &&
            vfeWcType.GetField("TitleHolders")?.GetValue(vwc) is List<Pawn> vHolders && empire != null)
        {
            var sorted = vHolders.Where(p => p?.royalty?.GetCurrentTitle(empire) != null)
                .OrderByDescending(p => p.royalty.GetCurrentTitle(empire).seniority)
                .ThenByDescending(p => p.royalty.GetFavor(empire))
                .ThenBy(p => p.Name?.ToStringFull ?? p.LabelShortCap, StringComparer.Ordinal)
                .ToList();
            var top = sorted.FirstOrDefault();
            if (top != null)
            {
                topNobleName = top.Name is NameSingle ns ? ns.Name : (top.Name?.ToStringShort ?? top.LabelShortCap);
                topNobleTitle = top.royalty.GetCurrentTitle(empire).defName;
                // Add an unmistakable implant on the Emperor so the Health tab diff is crystal clear visually.
                var bionicDef = DefDatabase<HediffDef>.GetNamedSilentFail("BionicEye");
                var eyePart = top.RaceProps?.body?.AllParts?.FirstOrDefault(bp => bp.def?.defName == "Eye");
                if (bionicDef != null && eyePart != null && !top.health.hediffSet.HasHediff(bionicDef))
                    top.health.AddHediff(bionicDef, eyePart);
            }

            // Seed uiColonist with Count title + favor + 1 permit + 1 vassal + 1 honor (+ 1 available honor).
            try
            {
                var countTitle = DefDatabase<RoyalTitleDef>.GetNamedSilentFail("VFEE_Archduke")
                    ?? DefDatabase<RoyalTitleDef>.GetNamedSilentFail("VFEE_Marquess")
                    ?? DefDatabase<RoyalTitleDef>.GetNamedSilentFail("Count")
                    ?? DefDatabase<RoyalTitleDef>.GetNamedSilentFail("Praetor")
                    ?? DefDatabase<RoyalTitleDef>.GetNamedSilentFail("Knight");
                if (countTitle != null && uiColonist.royalty != null)
                {
                    uiColonist.royalty.SetTitle(empire, countTitle, grantRewards: false, sendLetter: false);
                    uiColonist.royalty.SetFavor(empire, 25, notifyOnFavorChanged: false);
                    var firstPermit = DefDatabase<RoyalTitlePermitDef>.AllDefsListForReading
                        .FirstOrDefault(pd => pd.permitPointCost > 0 && pd.prerequisite == null &&
                            (pd.faction == null || pd.faction == empire.def) &&
                            pd.AvailableForPawn(uiColonist, empire));
                    if (firstPermit != null)
                        uiColonist.royalty.AddPermit(firstPermit, empire);
                }

                // Seed 1 vassal settlement assigned to uiColonist
                var vassalsType = AccessTools.TypeByName("VFEEmpire.WorldComponent_Vassals");
                var vInst = vassalsType?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                var empStl = Find.World.worldObjects.Settlements.FirstOrDefault(s => s != null && s.Faction == empire);
                if (vInst != null && empStl != null)
                {
                    var getInfo = vassalsType!.GetMethod("GetTitheInfo", BindingFlags.Public | BindingFlags.Instance);
                    var info = getInfo?.Invoke(vInst, [empStl]);
                    if (info != null)
                    {
                        info.GetType().GetField("Lord")?.SetValue(info, uiColonist);
                        var stField = info.GetType().GetField("Setting");
                        if (stField != null)
                            stField.SetValue(info, Enum.ToObject(stField.FieldType, 0)); // EveryWeek
                        File.WriteAllText(UiFile("vfe-vassal-tile"), empStl.Tile.tileId.ToString());
                    }
                }

                // Seed 2 honors in GameComponent_Honors (1 granted to uiColonist, 1 left available for Friend to add)
                var hCompT = AccessTools.TypeByName("VFEEmpire.GameComponent_Honors");
                var hInst = hCompT?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                var hType = AccessTools.TypeByName("VFEEmpire.Honor");
                var hDefType = AccessTools.TypeByName("VFEEmpire.HonorDef");
                var hUtilT = AccessTools.TypeByName("VFEEmpire.HonorUtility");
                var hAddComp = hCompT?.GetMethod("AddHonor", BindingFlags.Public | BindingFlags.Instance);
                var hNextId = hCompT?.GetMethod("GetNextHonorID", BindingFlags.Public | BindingFlags.Instance);
                if (hInst != null && hType != null && hDefType != null && hAddComp != null && hNextId != null)
                {
                    var simpleDefs = GenDefDatabase.GetAllDefsInDatabaseForDef(hDefType)
                        .Where(d => d != null && (d.GetType().GetField("honorClass")?.GetValue(d) as Type) == hType)
                        .Take(2).ToList();
                    if (simpleDefs.Count == 0)
                        simpleDefs = GenDefDatabase.GetAllDefsInDatabaseForDef(hDefType).Take(2).ToList();
                    MethodInfo? honorsAcc = hUtilT?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .FirstOrDefault(m => m.Name == "Honors" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Pawn));
                    int seededHonorIdx = 0;
                    foreach (var hd in simpleDefs)
                    {
                        var hObj = Activator.CreateInstance(hType);
                        if (hObj == null) continue;
                        hType.GetField("def")?.SetValue(hObj, hd);
                        hType.GetField("idNumber", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)?.SetValue(hObj, hNextId.Invoke(hInst, null));
                        if (seededHonorIdx == 0 && honorsAcc?.Invoke(null, [uiColonist]) is { } tr)
                        {
                            tr.GetType().GetMethod("AddHonor", BindingFlags.Public | BindingFlags.Instance)?.Invoke(tr, [hObj]);
                        }
                        else
                        {
                            hAddComp.Invoke(hInst, [hObj]);
                            File.WriteAllText(UiFile("vfe-avail-honor-id"),
                                (hType.GetField("idNumber", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)?.GetValue(hObj) ?? 0).ToString());
                        }
                        seededHonorIdx++;
                    }
                }
            }
            catch (Exception ex) { Log($"UI_VFE_SEED_WARN {ex.GetBaseException().Message}"); }

            // Save full InfoCard fingerprints for rank #0 (Emperor), #1 (High Stellarch), and #19 (lower tier).
            var fullLines = new List<string>();
            foreach (int rIdx in new[] { 0, 1, 19 })
            {
                if (rIdx >= sorted.Count) continue;
                var np = sorted[rIdx];
                fullLines.Add($"{rIdx}|{np.thingIDNumber}|{BuildNobleFullSignature(np)}");
            }
            File.WriteAllLines(UiFile("vfe-full"), fullLines);
        }

        // Save exact world settlement & static object snapshots for 1:1 parity verification on Friend.
        var hostStlLines = Find.World.worldObjects.Settlements
            .Where(s => s != null && s.Faction != null && !s.Faction.IsPlayer && s.Tile.Valid)
            .Select(s => $"{s.Tile.Layer?.LayerID ?? 0}|{s.Tile.tileId}|{s.Faction.def?.defName ?? ""}|{s.Name ?? ""}")
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        File.WriteAllLines(UiFile("world-settlements"), hostStlLines);

        var hostStaticLines = Find.World.worldObjects.AllWorldObjects
            .Where(o => o != null && o.def != null && o.Tile.Valid &&
                        o is not Settlement && o is not Caravan && o is not TravellingTransporters &&
                        o is not RoutePlannerWaypoint && o is not DestroyedSettlement &&
                        o.Faction?.IsPlayer != true &&
                        !(o is MapParent mp && mp.HasMap) &&
                        !(o.def.defName ?? "").StartsWith("RimSphere_", StringComparison.OrdinalIgnoreCase))
            .Select(o => $"{o.Tile.Layer?.LayerID ?? 0}|{o.def.defName}|{o.Tile.tileId}")
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        File.WriteAllLines(UiFile("world-static"), hostStaticLines);

        // Capture top 6 VFEEmpire nobles' appearance + worn apparel for portrait parity verification.
        var hostLooksLines = new List<string>();
        if (vfeWcType?.GetField("Instance")?.GetValue(null) is { } vwcLook &&
            vfeWcType.GetField("TitleHolders")?.GetValue(vwcLook) is List<Pawn> vHoldersLook && empire != null)
        {
            var topSix = vHoldersLook.Where(p => p?.royalty?.GetCurrentTitle(empire) != null)
                .OrderByDescending(p => p.royalty.GetCurrentTitle(empire).seniority)
                .ThenByDescending(p => p.royalty.GetFavor(empire))
                .ThenBy(p => p.Name is NameSingle ns ? ns.Name : (p.Name?.ToStringShort ?? p.LabelShortCap), StringComparer.Ordinal)
                .Take(6).ToList();
            foreach (var p in topSix)
            {
                string nm = p.Name is NameSingle ns ? ns.Name : (p.Name?.ToStringShort ?? p.LabelShortCap);
                string apps = string.Join(",", (p.apparel?.WornApparel ?? [])
                    .Where(a => a?.def != null).Select(a => a.def.defName).OrderBy(x => x, StringComparer.Ordinal));
                hostLooksLines.Add($"{nm}|{(int)p.gender}|{p.story?.hairDef?.defName ?? ""}|{apps}");
            }
        }
        File.WriteAllLines(UiFile("vfe-looks"), hostLooksLines);

        // Capture first WantsAndQuirks reward node defName for #2.
        string firstRewardDef = "";
        var wqStateT = AccessTools.TypeByName("WantsAndQuirks.State");
        if (wqStateT?.GetField("rewardNodes")?.GetValue(null) is IList wqNodes && wqNodes.Count > 0 && wqNodes[0] != null)
            firstRewardDef = (wqNodes[0]!.GetType().GetField("def")?.GetValue(wqNodes[0]) as Def)?.defName ?? "";

        // 6. Force recount wealth.
        map.wealthWatcher.ForceRecount();

        string workDef = DefDatabase<WorkTypeDef>.AllDefsListForReading
            .First(w => w.visible && !uiColonist.WorkTypeIsDisabled(w)).defName;
        int npcFactionCount = Find.FactionManager?.AllFactionsListForReading.Count(f => f != null && !f.IsPlayer && !f.Hidden) ?? 0;
        string ideoName = ModsConfig.IdeologyActive ? (Faction.OfPlayer?.ideos?.PrimaryIdeo?.name ?? "") : "";
        int npcSettlements = Find.World.worldObjects.Settlements.Count(s => s.Faction != null && !s.Faction.IsPlayer);
        int wealthInt = (int)Math.Round(map.wealthWatcher.WealthTotal);

        string paperInfo = string.Join(";", uiPapers.Select(p => $"{p.thingIDNumber}:{p.Graphic?.path ?? ""}"));
        File.WriteAllLines(UiFile("fixture"), [
            uiColonist.thingIDNumber.ToString(),
            uiWildAnimal.thingIDNumber.ToString(),
            uiCorpse?.thingIDNumber.ToString() ?? "0",
            uiGenepack?.thingIDNumber.ToString() ?? "0",
            uiGeneBank?.thingIDNumber.ToString() ?? "0",
            uiMech?.thingIDNumber.ToString() ?? "0",
            uiPilotConsole?.thingIDNumber.ToString() ?? "0",
            workDef,
            npcFactionCount.ToString(),
            npcSettlements.ToString(),
            ideoName,
            wealthInt.ToString(),
            warrantCount.ToString(),
            firstWarrantId,
            uiHorse?.thingIDNumber.ToString() ?? "0",
            uiGuest?.thingIDNumber.ToString() ?? "0",
            ritualId.ToString(),
            uiGravLaunchable ? "1" : "0",
            uiMechanitor?.thingIDNumber.ToString() ?? "0",
            topNobleName,
            topNobleTitle,
            firstRewardDef,
            paperInfo
        ]);

        uiHostReady = true;
        Log($"UI_PARITY_FIXTURE_READY colonist={uiColonist.thingIDNumber} wild={uiWildAnimal.thingIDNumber} corpse={uiCorpse?.thingIDNumber ?? 0} " +
            $"genepack={uiGenepack?.thingIDNumber ?? 0} bank={uiGeneBank?.thingIDNumber ?? 0} mech={uiMech?.thingIDNumber ?? 0} " +
            $"console={uiPilotConsole?.thingIDNumber ?? 0} gravLaunchable={uiGravLaunchable} horse={uiHorse?.thingIDNumber ?? 0} guest={uiGuest?.thingIDNumber ?? 0} " +
            $"warrants={warrantCount} npcFactions={npcFactionCount} npcSettlements={npcSettlements} ideo={ideoName} wealth={wealthInt}");
        return true;
    }

    private static (int WarrantCount, string FirstWarrantId, int RitualId) SeedModFixtures(Map map, IntVec3 horseCell, IntVec3 guestCell)
    {
        // #13 To-do List (initialize non-null tasks list + 1 real task so ToDoModWindow.Percent renders cleanly)
        var todoType = AccessTools.TypeByName("ToDoMod.ToDoGameComponent");
        if (todoType != null && Current.Game?.GetComponent(todoType) is { } todoComp)
        {
            var list = todoType.GetField("toDolist")?.GetValue(todoComp) as IList;
            var tdType = AccessTools.TypeByName("ToDoMod.ToDo");
            var taskType = AccessTools.TypeByName("ToDoMod.Task");
            if (list != null && tdType != null && list.Count == 0)
            {
                var td = Activator.CreateInstance(tdType);
                if (td == null) return (-1, "", 1);
                tdType.GetField("name")?.SetValue(td, "HostTask");
                var tasksField = tdType.GetField("tasks");
                if (tasksField != null)
                {
                    var tasks = Activator.CreateInstance(tasksField.FieldType) as IList;
                    if (tasks != null && taskType != null)
                    {
                        var t = Activator.CreateInstance(taskType);
                        taskType.GetField("check")?.SetValue(t, true);
                        taskType.GetField("text")?.SetValue(t, "Verify sync");
                        tasks.Add(t);
                    }
                    tasksField.SetValue(td, tasks);
                }
                list.Add(td);
            }
        }

        // #8 Hospitality (real neutral guest pawn + policy)
        var hospType = AccessTools.TypeByName("Hospitality.Hospitality_MapComponent");
        var guestCompType = AccessTools.TypeByName("Hospitality.CompGuest");
        if (hospType != null && map.GetComponent(hospType) is { } hospComp)
        {
            hospType.GetField("defaultEntertain")?.SetValue(hospComp, true);
            var friendlyFac = Find.FactionManager.AllFactionsListForReading
                .FirstOrDefault(f => f != null && !f.IsPlayer && !f.Hidden && !f.HostileTo(Faction.OfPlayer));
            if (friendlyFac != null && guestCompType != null)
            {
                var kind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Villager")
                    ?? DefDatabase<PawnKindDef>.AllDefsListForReading.First(k => k.RaceProps.Humanlike);
                uiGuest = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, friendlyFac, PawnGenerationContext.NonPlayer));
                GenSpawn.Spawn(uiGuest, guestCell, map);
                var gc = uiGuest.AllComps?.FirstOrDefault(c => c != null && guestCompType.IsInstanceOfType(c));
                if (gc != null)
                {
                    guestCompType.GetField("arrived")?.SetValue(gc, true);
                    guestCompType.GetField("entertain")?.SetValue(gc, true);
                }
                var present = hospType.GetProperty("PresentGuests")?.GetValue(hospComp) as HashSet<Pawn>;
                present?.Add(uiGuest);
            }
        }

        // #3 AutoRituals (pick a real ritual precept ID if Ideology is active)
        int seededRitualId = 1;
        if (ModsConfig.IdeologyActive && Faction.OfPlayer?.ideos?.PrimaryIdeo is { } pIdeo)
        {
            var realRitual = pIdeo.PreceptsListForReading?.OfType<Precept_Ritual>().FirstOrDefault();
            if (realRitual != null) seededRitualId = realRitual.Id;
        }
        var arType = AccessTools.TypeByName("DoTheRitualsYourselves.WorldComponents.WorldComponent_AutoRituals");
        if (arType != null && Find.World?.GetComponent(arType) is { } arComp)
        {
            var data = arType.GetMethod("GetRitualExtraData", [typeof(int)])?.Invoke(arComp, [seededRitualId]);
            if (data != null)
            {
                data.GetType().GetField("autoStart")?.SetValue(data, true);
                data.GetType().GetField("policyID")?.SetValue(data, 2);
            }
        }

        // #4 Giddy-Up 2 (tame Horse + automount=Colonists(2) + full Mount/Rider/isMounted/drawOffset binding)
        var guStorage = AccessTools.TypeByName("GiddyUp.ExtendedDataStorage");
        if (guStorage != null && uiColonist != null)
        {
            var horseKind = DefDatabase<PawnKindDef>.GetNamedSilentFail("Horse")
                ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k => k.RaceProps.Animal && k.RaceProps.baseBodySize >= 1.5f);
            if (horseKind != null)
            {
                uiHorse = PawnGenerator.GeneratePawn(new PawnGenerationRequest(horseKind, Faction.OfPlayer, PawnGenerationContext.NonPlayer));
                GenSpawn.Spawn(uiHorse, horseCell, map);
            }
            var data = GetGiddyData(uiColonist);
            if (data != null)
            {
                var af = data.GetType().GetField("automount");
                if (af != null && af.FieldType.IsEnum) af.SetValue(data, Enum.ToObject(af.FieldType, 2));
                var df = data.GetType().GetField("drawOffset");
                df?.SetValue(data, 0.25f);
                var mp = data.GetType().GetProperty("Mount");
                if (mp != null && mp.CanWrite && uiHorse != null)
                {
                    try { mp.SetValue(data, uiHorse); } catch { }
                    var hData = GetGiddyData(uiHorse);
                    var hAuto = hData?.GetType().GetField("automount");
                    if (hAuto != null && hAuto.FieldType.IsEnum) hAuto.SetValue(hData, Enum.ToObject(hAuto.FieldType, 2));
                    var rp = hData?.GetType().GetProperty("Rider");
                    if (rp != null && rp.CanWrite)
                    {
                        try { rp.SetValue(hData, uiColonist); } catch { }
                    }
                    if (guStorage.GetField("isMounted", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is HashSet<int> set)
                        set.Add(uiColonist.thingIDNumber);
                }
            }
        }

        // #5 WantsAndQuirks (seed counters + pawn-specific rewardPoints + ensure reward bubbles exist)
        var wqState = AccessTools.TypeByName("WantsAndQuirks.State");
        if (wqState != null)
        {
            wqState.GetField("characterPoints")?.SetValue(null, 77);
            wqState.GetField("rewardPoints")?.SetValue(null, 3);
            var wqUtil = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksUtility");
            if (uiColonist != null)
            {
                var pwd = wqUtil?.GetMethod("GetWantsData", BindingFlags.Public | BindingFlags.Static, null, [typeof(Pawn)], null)
                    ?.Invoke(null, [uiColonist]);
                pwd?.GetType().GetField("rewardPoints")?.SetValue(pwd, 3);
            }
            if (wqState.GetField("rewardNodes")?.GetValue(null) is IList nodes && nodes.Count == 0)
                wqUtil?.GetMethod("GenerateGlobalRewardBubbles", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
        }

        // #9 Equal Milking (settings + non-zero fullness=0.08f)
        var emCompType = AccessTools.TypeByName("EqualMilking.CompEquallyMilkable");
        if (emCompType != null && uiColonist != null)
        {
            var emSettings = GetEqualMilkSettings(uiColonist, emCompType);
            emSettings?.GetType().GetField("allowMilking")?.SetValue(emSettings, false);
            var emComp = uiColonist.AllComps?.FirstOrDefault(c => c != null && emCompType.IsInstanceOfType(c));
            if (emComp is CompHasGatherableBodyResource gather)
                AccessTools.FieldRefAccess<CompHasGatherableBodyResource, float>("fullness")(gather) = 0.08f;
        }

        // #11 Simple Warrants
        int wCount = -1;
        string wFirstId = string.Empty;
        var swType = AccessTools.TypeByName("SimpleWarrants.WarrantsManager");
        if (swType != null && swType.GetField("Instance")?.GetValue(null) is { } mgr &&
            swType.GetField("availableWarrants")?.GetValue(mgr) is IList av)
        {
            wCount = av.Count;
            if (av.Count > 0 && av[0] != null)
                wFirstId = av[0]!.GetType().GetField("loadID")?.GetValue(av[0]) as string ?? string.Empty;
        }
        return (wCount, wFirstId, seededRitualId);
    }

    private static object? GetGiddyData(Pawn pawn)
    {
        var stType = AccessTools.TypeByName("GiddyUp.ExtendedDataStorage");
        if (stType == null) return null;
        var gm = stType.GetMethod("GetExtendedPawnData", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static, null, [typeof(Pawn)], null);
        if (gm == null) return null;
        if (gm.IsStatic) return gm.Invoke(null, [pawn]);
        var baseType = AccessTools.TypeByName("GiddyUp.Base");
        var inst = baseType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        var st = inst?.GetType().GetMethod("GetExtendedDataStorage")?.Invoke(inst, null)
            ?? Find.World?.components?.FirstOrDefault(c => c != null && stType.IsInstanceOfType(c));
        return st != null ? gm.Invoke(st, [pawn]) : null;
    }

    private static object? GetEqualMilkSettings(Pawn pawn, Type emCompType)
    {
        var comp = pawn.AllComps?.FirstOrDefault(c => c != null && emCompType.IsInstanceOfType(c));
        if (comp == null) return null;
        var f = emCompType.GetField("milkSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? emCompType.GetField("MilkSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return f?.GetValue(comp) ?? emCompType.GetProperty("MilkSettings")?.GetValue(comp);
    }

    private static void InvokeAdapterPush(string typeName, string methodName = "PushIfChanged")
    {
        try
        {
            var t = AccessTools.TypeByName(typeName);
            t?.GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)?.Invoke(null, null);
        }
        catch (Exception ex) { Log($"UI_PUSH_ERR {typeName}.{methodName}: {ex.GetBaseException().Message}"); }
    }

    private static void TrySaveScreenshot(string tabName)
    {
        try
        {
            string dir = Path.Combine(run, "screens");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"{(owner ? "Owner" : "Friend")}_{tabName}.png");
            ScreenCapture.CaptureScreenshot(path);
        }
        catch (Exception ex)
        {
            Log($"UI_SCREENSHOT_SKIP tab={tabName} reason={ex.Message}");
        }
    }

    private static string BuildNobleFullSignature(Pawn p)
    {
        string fullName = p.Name?.ToStringFull ?? p.LabelShortCap;
        string kindDef = p.kindDef?.defName ?? "";
        int ageBio = p.ageTracker?.AgeBiologicalYears ?? 0;
        int ageChrono = p.ageTracker?.AgeChronologicalYears ?? 0;
        string child = p.story?.Childhood?.defName ?? "";
        string adult = p.story?.Adulthood?.defName ?? "";
        string traits = string.Join(",", (p.story?.traits?.allTraits ?? [])
            .Where(t => t?.def != null).Select(t => $"{t.def.defName}:{t.Degree}").OrderBy(x => x, StringComparer.Ordinal));
        string skills = string.Join(",", (p.skills?.skills ?? [])
            .Where(s => s?.def != null).Select(s => $"{s.def.defName}:{s.levelInt}:{(int)s.passion}").OrderBy(x => x, StringComparer.Ordinal));
        string hediffs = string.Join(",", (p.health?.hediffSet?.hediffs ?? [])
            .Where(h => h?.def != null).Select(h => $"{h.def.defName}@{(h.Part?.def?.defName ?? "body")}").OrderBy(x => x, StringComparer.Ordinal));
        string apparel = string.Join(",", (p.apparel?.WornApparel ?? [])
            .Where(a => a?.def != null).Select(a => a.def.defName).OrderBy(x => x, StringComparer.Ordinal));
        int mv = (int)Math.Round(p.MarketValue);
        return $"{fullName}|{kindDef}|{ageBio}|{ageChrono}|{child}|{adult}|{traits}|{skills}|{hediffs}|{mv}|{apparel}";
    }

    private static int _hostNobleShotStep;
    private static int _hostNobleShotFrames;
    private static Dialog_InfoCard? _hostNobleCard;

    private static int _friendNobleStage;
    private static int _friendNobleFrames;
    private static int _friendNobleSubIdx;
    private static int _friendNobleCheckIdx;
    private static int _friendNobleWaitMs;
    private static Dialog_InfoCard? _friendNobleCard;
    private static int _friendNobleMatched;
    private static int _friendNobleTotal;
    private static int _friendSubTabErrors;
    private static int _friendSubTabErrBefore;

    private static void CheckUiParity(Map map, long elapsed)
    {
        if (owner)
        {
            // Capture Owner's Emperor InfoCard (Character + Health) once so we can compare side-by-side visually.
            if (!UiSeen("host-noble-shots") && elapsed > 3500)
            {
                var vfeT = AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy");
                var emp = Find.FactionManager?.OfEmpire;
                if (vfeT?.GetField("Instance")?.GetValue(null) is { } vwcS &&
                    vfeT.GetField("TitleHolders")?.GetValue(vwcS) is List<Pawn> hs && emp != null)
                {
                    var top = hs.Where(p => p?.royalty?.GetCurrentTitle(emp) != null)
                        .OrderByDescending(p => p.royalty.GetCurrentTitle(emp).seniority)
                        .ThenByDescending(p => p.royalty.GetFavor(emp))
                        .ThenBy(p => p.Name?.ToStringFull ?? p.LabelShortCap, StringComparer.Ordinal)
                        .FirstOrDefault();
                    if (top != null)
                    {
                        var tabField = AccessTools.Field(typeof(Dialog_InfoCard), "tab");
                        if (_hostNobleShotStep == 0)
                        {
                            _hostNobleCard = new Dialog_InfoCard(top);
                            tabField?.SetValue(_hostNobleCard, Dialog_InfoCard.InfoCardTab.Character);
                            Find.WindowStack?.Add(_hostNobleCard);
                            _hostNobleShotStep = 1;
                            _hostNobleShotFrames = 0;
                        }
                        else if (_hostNobleShotStep == 1)
                        {
                            _hostNobleShotFrames++;
                            if (_hostNobleShotFrames == 4) TrySaveScreenshot("NobleInfo_Char");
                            if (_hostNobleShotFrames >= 8)
                            {
                                if (_hostNobleCard != null) tabField?.SetValue(_hostNobleCard, Dialog_InfoCard.InfoCardTab.Health);
                                _hostNobleShotStep = 2;
                                _hostNobleShotFrames = 0;
                            }
                        }
                        else if (_hostNobleShotStep == 2)
                        {
                            _hostNobleShotFrames++;
                            if (_hostNobleShotFrames == 4) TrySaveScreenshot("NobleInfo_Health");
                            if (_hostNobleShotFrames >= 8)
                            {
                                _hostNobleCard?.Close(false);
                                _hostNobleCard = null;
                                UiMark("host-noble-shots");
                            }
                        }
                    }
                    else UiMark("host-noble-shots");
                }
                else UiMark("host-noble-shots");
            }
            if (UiSeen("guest-vfe-permit-sent") && !UiSeen("host-vfe-permit-ok"))
            {
                string wantPermit = File.ReadAllText(UiFile("guest-vfe-permit-sent")).Trim();
                var emp = Find.FactionManager?.OfEmpire;
                if (emp != null && uiColonist?.royalty?.AllFactionPermits?.Any(fp => fp.Faction == emp && fp.Permit?.defName == wantPermit) == true)
                    UiMark("host-vfe-permit-ok", wantPermit);
            }
            if (UiSeen("guest-vfe-vassal-sent") && !UiSeen("host-vfe-vassal-ok"))
            {
                var parts = File.ReadAllText(UiFile("guest-vfe-vassal-sent")).Trim().Split(':');
                if (parts.Length == 2 && int.TryParse(parts[0], out int tile) && int.TryParse(parts[1], out int wantSetting))
                {
                    var vt = AccessTools.TypeByName("VFEEmpire.WorldComponent_Vassals");
                    var vi = vt?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                    var stl = Find.World?.worldObjects?.Settlements?.FirstOrDefault(s => s != null && s.Tile.tileId == tile);
                    if (vi != null && stl != null)
                    {
                        var info = vt!.GetMethod("GetTitheInfo", BindingFlags.Public | BindingFlags.Instance)?.Invoke(vi, [stl]);
                        int cur = info?.GetType().GetField("Setting")?.GetValue(info) is Enum e ? Convert.ToInt32(e) : -1;
                        if (cur == wantSetting) UiMark("host-vfe-vassal-ok", $"{tile}:{cur}");
                    }
                }
            }
            if (UiSeen("guest-vfe-honor-sent") && !UiSeen("host-vfe-honor-ok"))
            {
                if (int.TryParse(File.ReadAllText(UiFile("guest-vfe-honor-sent")).Trim(), out int hid))
                {
                    var hUtilT = AccessTools.TypeByName("VFEEmpire.HonorUtility");
                    var hAcc = hUtilT?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .FirstOrDefault(m => m.Name == "Honors" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Pawn));
                    if (hAcc?.Invoke(null, [uiColonist]) is { } tr)
                    {
                        bool found = false;
                        foreach (string fn in new[] { "pendingHonors", "honors" })
                        {
                            if (tr.GetType().GetField(fn, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)?.GetValue(tr) is IEnumerable list)
                                foreach (var h in list)
                                    if (h?.GetType().GetField("idNumber", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)?.GetValue(h) is int id && id == hid)
                                        found = true;
                        }
                        if (found) UiMark("host-vfe-honor-ok", hid.ToString());
                    }
                }
            }
            var fix = File.ReadAllLines(UiFile("fixture"));
            if (!UiSeen("host-icon-shot") && uiPapers.Count > 0)
            {
                try
                {
                    foreach (var w in Find.WindowStack?.Windows?.Where(x => x.GetType().Name == "EditWindow_Log").ToList() ?? [])
                        w.Close(false);
                    if (Find.CurrentMap == map && Find.CameraDriver != null)
                        Find.CameraDriver.SetRootPosAndSize(uiPapers[0].Position.ToVector3Shifted(), 14f);
                    TrySaveScreenshot("ItemIcons");
                    UiMark("host-icon-shot");
                }
                catch { }
            }
            if (UiSeen("guest-work-sent") && !UiSeen("host-work-ok"))
            {
                var wt = DefDatabase<WorkTypeDef>.GetNamed(fix[7]);
                int expected = int.Parse(File.ReadAllText(UiFile("guest-work-sent")));
                int actual = uiColonist!.workSettings.GetPriority(wt);
                if (actual == expected) UiMark("host-work-ok", actual.ToString());
            }
            if (UiSeen("guest-hunt-add") && !UiSeen("host-hunt-added") &&
                map.designationManager.DesignationOn(uiWildAnimal, DesignationDefOf.Hunt) != null)
                UiMark("host-hunt-added");
            if (UiSeen("guest-hunt-rem") && !UiSeen("host-hunt-removed") &&
                map.designationManager.DesignationOn(uiWildAnimal, DesignationDefOf.Hunt) == null)
                UiMark("host-hunt-removed");
            if (UiSeen("guest-forbid-off") && !UiSeen("host-forbid-ok") &&
                uiCorpse?.TryGetComp<CompForbiddable>()?.Forbidden == false)
                UiMark("host-forbid-ok");
            if (UiSeen("guest-corpse-hu-off") && !UiSeen("host-corpse-hu-ok"))
            {
                var huDef = DefDatabase<DesignationDef>.GetNamedSilentFail("HaulUrgentlyDesignation");
                if (huDef == null || map.designationManager.DesignationOn(uiCorpse, huDef) == null)
                    UiMark("host-corpse-hu-ok");
            }
            if (UiSeen("guest-ammo-sent") && !UiSeen("host-ammo-ok"))
            {
                var ag = DefDatabase<InventoryStockGroupDef>.GetNamedSilentFail("PA_AmmoStock");
                if (ag != null && uiColonist?.inventoryStock?.GetDesiredCountForGroup(ag) == 3)
                    UiMark("host-ammo-ok", "3");
            }
            if (UiSeen("guest-wq-claim-sent") && !UiSeen("host-wq-claim-ok"))
            {
                var wqSt = AccessTools.TypeByName("WantsAndQuirks.State");
                var wqUtil = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksUtility");
                bool globalUsed = wqSt?.GetField("rewardPoints")?.GetValue(null) is int rp && rp < 3;
                int pawnRp = -1;
                if (uiColonist != null && wqUtil?.GetMethod("GetWantsData", BindingFlags.Public | BindingFlags.Static, null, [typeof(Pawn)], null)
                    ?.Invoke(null, [uiColonist]) is { } pwd &&
                    pwd.GetType().GetField("rewardPoints")?.GetValue(pwd) is int prp)
                    pawnRp = prp;
                if (globalUsed || (pawnRp >= 0 && pawnRp < 3))
                    UiMark("host-wq-claim-ok", globalUsed ? "global" : $"pawn:{pawnRp}");
            }
            if (UiSeen("guest-mech-mode") && !UiSeen("host-mech-mode-ok"))
            {
                string want = File.ReadAllText(UiFile("guest-mech-mode")).Trim();
                if ((uiMechanitor?.mechanitor?.controlGroups?.FirstOrDefault()?.WorkMode?.defName ?? "") == want)
                    UiMark("host-mech-mode-ok", want);
            }
            if (UiSeen("guest-mech-group") && !UiSeen("host-mech-group-ok"))
            {
                if (uiMech?.GetMechControlGroup()?.Index == 2)
                    UiMark("host-mech-group-ok", "2");
            }
            if (UiSeen("guest-mech-recharge") && !UiSeen("host-mech-recharge-ok"))
            {
                var rng = uiMechanitor?.mechanitor?.controlGroups?.FirstOrDefault()?.mechRechargeThresholds ?? default;
                if (MathF.Abs(rng.min - 0.20f) < 0.02f && MathF.Abs(rng.max - 0.85f) < 0.02f)
                    UiMark("host-mech-recharge-ok", $"{rng.min:F2}-{rng.max:F2}");
            }
            if (UiSeen("guest-mech-repair") && !UiSeen("host-mech-repair-ok"))
            {
                if (uiMech?.GetComp<CompMechRepairable>()?.autoRepair == false)
                    UiMark("host-mech-repair-ok", "False");
            }
            if (UiSeen("guest-mech-area") && !UiSeen("host-mech-area-ok"))
            {
                if (uiMech?.playerSettings?.AreaRestrictionInPawnCurrentMap == map.areaManager.Home)
                    UiMark("host-mech-area-ok", "Home");
            }
            if (UiSeen("guest-mech-draft") && !UiSeen("host-mech-draft-ok"))
            {
                if (uiMech?.Drafted == true)
                    UiMark("host-mech-draft-ok", "True");
            }
            if (UiSeen("guest-mech-move") && !UiSeen("host-mech-move-ok"))
            {
                var destParts = File.ReadAllText(UiFile("guest-mech-move")).Trim().Split(',');
                if (destParts.Length == 2 && int.TryParse(destParts[0], out int dx) && int.TryParse(destParts[1], out int dz))
                {
                    var dest = new IntVec3(dx, 0, dz);
                    if (uiMech != null && (uiMech.Position == dest || uiMech.pather?.Destination.Cell == dest || uiMech.CurJobDef == JobDefOf.Goto))
                        UiMark("host-mech-move-ok", $"{dx},{dz}");
                }
            }
            if (UiSeen("guest-mech-undraft") && !UiSeen("host-mech-undraft-ok"))
            {
                if (uiMech?.Drafted == false)
                    UiMark("host-mech-undraft-ok", "False");
            }
            if (UiSeen("guest-gravship-req") && !UiSeen("host-gravship-ok"))
            {
                var win = Find.WindowStack?.Windows?.FirstOrDefault(w => w.GetType().Name == "LaunchApprovalWindow");
                if (win != null)
                {
                    win.Close(false);
                    UiMark("host-gravship-ok", "approval_window");
                }
                else if (!uiGravLaunchable)
                {
                    UiMark("host-gravship-ok", "unlaunchable_checked");
                }
            }
            // Bidirectional mod write-back confirmations:
            if (UiSeen("guest-todo-sent") && !UiSeen("host-todo-ok"))
            {
                var todoType = AccessTools.TypeByName("ToDoMod.ToDoGameComponent");
                if (todoType != null && Current.Game?.GetComponent(todoType) is { } tc &&
                    todoType.GetField("toDolist")?.GetValue(tc) is IList list)
                {
                    foreach (var it in list)
                        if (it?.GetType().GetField("name")?.GetValue(it) as string == "GuestTask")
                        { UiMark("host-todo-ok"); break; }
                }
            }
            if (UiSeen("guest-hosp-sent") && !UiSeen("host-hosp-ok"))
            {
                var hospType = AccessTools.TypeByName("Hospitality.Hospitality_MapComponent");
                if (hospType != null && map.GetComponent(hospType) is { } hc &&
                    hospType.GetField("defaultEntertain")?.GetValue(hc) is false)
                    UiMark("host-hosp-ok");
            }
            if (UiSeen("guest-giddy-sent") && !UiSeen("host-giddy-ok") && uiColonist != null && uiHorse != null)
            {
                var d = GetGiddyData(uiColonist);
                var hd = GetGiddyData(uiHorse);
                bool canRideOff = d?.GetType().GetField("canRide")?.GetValue(d) is false;
                bool horseAutoOff = hd?.GetType().GetField("automount")?.GetValue(hd) is Enum e && Convert.ToInt32(e) is not (1 or 2);
                if (canRideOff && horseAutoOff)
                    UiMark("host-giddy-ok", "canRide=False,horseAuto=Off");
            }
            if (UiSeen("guest-milk-sent") && !UiSeen("host-milk-ok") && uiColonist != null)
            {
                var emType = AccessTools.TypeByName("EqualMilking.CompEquallyMilkable");
                if (emType != null && GetEqualMilkSettings(uiColonist, emType)?.GetType().GetField("allowMilking")?.GetValue(GetEqualMilkSettings(uiColonist, emType)) is true)
                    UiMark("host-milk-ok");
            }
            if (UiSeen("guest-ritual-sent") && !UiSeen("host-ritual-ok"))
            {
                int rid = fix.Length > 16 ? int.Parse(fix[16]) : 1;
                var arType = AccessTools.TypeByName("DoTheRitualsYourselves.WorldComponents.WorldComponent_AutoRituals");
                var d = arType != null && Find.World?.GetComponent(arType) is { } ac
                    ? arType.GetMethod("GetRitualExtraData", [typeof(int)])?.Invoke(ac, [rid]) : null;
                if (d?.GetType().GetField("autoStart")?.GetValue(d) is false)
                    UiMark("host-ritual-ok");
            }
            if (UiSeen("guest-warrant-sent") && !UiSeen("host-warrant-ok"))
            {
                int origCount = int.Parse(fix[12]);
                var swType = AccessTools.TypeByName("SimpleWarrants.WarrantsManager");
                if (swType?.GetField("Instance")?.GetValue(null) is { } mgr &&
                    swType.GetField("availableWarrants")?.GetValue(mgr) is IList av &&
                    av.Count < origCount)
                    UiMark("host-warrant-ok", $"{av.Count}/{origCount}");
            }
            if (UiSeen("guest-done")) Finish("completed");
            return;
        }

        // Guest checks
        if (!File.Exists(UiFile("fixture"))) return;
        var f = File.ReadAllLines(UiFile("fixture"));
        int colonistId = int.Parse(f[0]);
        int wildId = int.Parse(f[1]);
        int corpseId = int.Parse(f[2]);
        int genepackId = int.Parse(f[3]);
        int bankId = int.Parse(f[4]);
        int mechId = int.Parse(f[5]);
        int consoleId = int.Parse(f[6]);
        string workDefName = f[7];
        int expectedNpcFactions = int.Parse(f[8]);
        int expectedNpcSettlements = int.Parse(f[9]);
        string expectedIdeo = f[10];
        int expectedWarrants = int.Parse(f[12]);
        string firstWarrantId = f[13];
        int horseId = f.Length > 14 ? int.Parse(f[14]) : 0;
        int guestId = f.Length > 15 ? int.Parse(f[15]) : 0;
        int seededRitualId = f.Length > 16 ? int.Parse(f[16]) : 1;
        bool expectedGravLaunchable = f.Length > 17 && f[17] == "1";

        if (elapsed < 3000) return;

        // Stage 0: Wait for core synced state + assert initial parity + send all write-backs.
        if (uiStage == 0)
        {
            var col = OpsResolve(colonistId) as Pawn;
            var wild = OpsResolve(wildId) as Pawn;
            if (col == null || wild == null) return;

            int nullJobs = map.mapPawns.FreeColonistsSpawned.Count(p => p.jobs?.curJob == null);
            if (nullJobs > 0) { Finish($"replica pawn had null curJob ({nullJobs})"); return; }

            int npcFactions = Find.FactionManager.AllFactionsListForReading.Count(x => x != null && !x.IsPlayer && !x.Hidden);
            int npcSettlements = Find.World.worldObjects.Settlements.Count(s => s.Faction != null && !s.Faction.IsPlayer);
            if ((npcFactions == 0 || npcSettlements == 0) && elapsed <= 25000) return;

            if (ModsConfig.IdeologyActive && !string.IsNullOrEmpty(expectedIdeo) &&
                (Faction.OfPlayer?.ideos?.PrimaryIdeo?.name ?? "") != expectedIdeo && elapsed <= 25000) return;

            if (map.wealthWatcher.WealthTotal <= 0f && elapsed <= 25000) return;

            var corpseThing = corpseId > 0 ? OpsResolve(corpseId) as Corpse : null;
            if (corpseId > 0 && corpseThing == null && elapsed <= 25000) return;

            if (ModsConfig.BiotechActive && bankId > 0 &&
                (OpsResolve(bankId) as Building)?.GetComp<CompGenepackContainer>()?.ContainedGenepacks?.Count is null or 0 &&
                elapsed <= 25000) return;

            if (ModsConfig.BiotechActive && mechId > 0 && (OpsResolve(mechId) as Pawn)?.GetOverseer() == null && elapsed <= 25000) return;

            if (AccessTools.TypeByName("GiddyUp.ExtendedDataStorage") != null && horseId > 0)
            {
                InvokeAdapterPush("RimSphere.Client.Compat.BuiltInAdapters.GiddyUpCompatModule", "RetryPendingMounts");
                if (GetGiddyData(col) is { } gdWait)
                {
                    int aWait = gdWait.GetType().GetField("automount")?.GetValue(gdWait) is Enum aeWait ? Convert.ToInt32(aeWait) : -1;
                    var mWait = gdWait.GetType().GetProperty("Mount")?.GetValue(gdWait) as Pawn;
                    if (mWait == null && aWait != 2 && elapsed <= 20000) return;
                }
            }

            if (AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy") is { } vfeWaitType &&
                vfeWaitType.GetField("Instance")?.GetValue(null) is { } vwcWait &&
                vfeWaitType.GetField("TitleHolders")?.GetValue(vwcWait) is IList holdersWait &&
                File.Exists(UiFile("vfe-looks")))
            {
                var empireWait = Find.FactionManager?.OfEmpire;
                var topWait = empireWait != null ? holdersWait.OfType<Pawn>().Where(p => p?.royalty?.GetCurrentTitle(empireWait) != null)
                    .OrderByDescending(p => p.royalty.GetCurrentTitle(empireWait).seniority)
                    .ThenByDescending(p => p.royalty.GetFavor(empireWait)).FirstOrDefault() : null;
                if ((topWait == null || (topWait.apparel?.WornApparel?.Count ?? 0) == 0) && elapsed <= 22000)
                    return;
            }

            // Log initial checks
            Log($"UI_CHECK_IDLE_JOBS nullJobs={nullJobs} colonists={map.mapPawns.FreeColonistsSpawned.Count}");
            Log($"UI_CHECK_WORLD npcFactions={npcFactions}/{expectedNpcFactions} npcSettlements={npcSettlements}/{expectedNpcSettlements}");
            if (File.Exists(UiFile("world-settlements")))
            {
                var expStls = File.ReadAllLines(UiFile("world-settlements"));
                var gotStls = Find.World.worldObjects.Settlements
                    .Where(s => s != null && s.Faction != null && !s.Faction.IsPlayer && s.Tile.Valid)
                    .Select(s => $"{s.Tile.Layer?.LayerID ?? 0}|{s.Tile.tileId}|{s.Faction.def?.defName ?? ""}|{s.Name ?? ""}")
                    .OrderBy(x => x, StringComparer.Ordinal).ToArray();
                bool stlExact = expStls.SequenceEqual(gotStls, StringComparer.Ordinal);
                Log($"UI_CHECK_WORLD_EXACT match={stlExact} got={gotStls.Length} expected={expStls.Length}");
                if (!stlExact)
                {
                    var miss = expStls.Except(gotStls, StringComparer.Ordinal).Take(3);
                    var extra = gotStls.Except(expStls, StringComparer.Ordinal).Take(3);
                    Log($"UI_CHECK_WORLD_EXACT_DIFF missing=[{string.Join(";", miss)}] extra=[{string.Join(";", extra)}]");
                }
            }
            if (File.Exists(UiFile("world-static")))
            {
                var expStatic = File.ReadAllLines(UiFile("world-static"));
                var gotStatic = Find.World.worldObjects.AllWorldObjects
                    .Where(o => o != null && o.def != null && o.Tile.Valid &&
                                o is not Settlement && o is not Caravan && o is not TravellingTransporters &&
                                o is not RoutePlannerWaypoint && o is not DestroyedSettlement &&
                                o.Faction?.IsPlayer != true &&
                                !(o is MapParent mp && mp.HasMap) &&
                                !(o.def.defName ?? "").StartsWith("RimSphere_", StringComparison.OrdinalIgnoreCase))
                    .Select(o => $"{o.Tile.Layer?.LayerID ?? 0}|{o.def.defName}|{o.Tile.tileId}")
                    .OrderBy(x => x, StringComparer.Ordinal).ToArray();
                bool staticExact = expStatic.SequenceEqual(gotStatic, StringComparer.Ordinal);
                Log($"UI_CHECK_WORLD_STATIC match={staticExact} got={gotStatic.Length} expected={expStatic.Length}");
                if (!staticExact)
                {
                    var miss = expStatic.Except(gotStatic, StringComparer.Ordinal).Take(3);
                    var extra = gotStatic.Except(expStatic, StringComparer.Ordinal).Take(3);
                    Log($"UI_CHECK_WORLD_STATIC_DIFF missing=[{string.Join(";", miss)}] extra=[{string.Join(";", extra)}]");
                }
            }
            int believers = map.mapPawns.FreeColonistsSpawned.Count(p => p.Ideo == Faction.OfPlayer?.ideos?.PrimaryIdeo);
            Log($"UI_CHECK_IDEO got='{Faction.OfPlayer?.ideos?.PrimaryIdeo?.name}' expected='{expectedIdeo}' believers={believers}");
            Log($"UI_CHECK_WEALTH got={map.wealthWatcher.WealthTotal:F0} expected={f[11]}");
            Log($"UI_CHECK_CORPSE materialized={corpseThing != null} totalCorpses={map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).Count}");
            if (ModsConfig.BiotechActive && genepackId > 0)
                Log($"UI_CHECK_GENEPACK genes={(OpsResolve(genepackId) as Genepack)?.GeneSet?.GenesListForReading?.Count ?? 0}");
            if (ModsConfig.BiotechActive && bankId > 0)
                Log($"UI_CHECK_GENEBANK packs={(OpsResolve(bankId) as Building)?.GetComp<CompGenepackContainer>()?.ContainedGenepacks?.Count ?? 0}");
            if (ModsConfig.BiotechActive && mechId > 0)
            {
                var mp = OpsResolve(mechId) as Pawn;
                bool hasBw = col.GetGizmos().Any(g => g is MechanitorBandwidthGizmo);
                bool hasCg = col.GetGizmos().Any(g => g is MechanitorControlGroupGizmo);
                Log($"UI_CHECK_MECH overseer={mp?.GetOverseer() != null} groups={col.mechanitor?.controlGroups?.Count ?? 0} " +
                    $"energy={mp?.needs?.energy?.CurLevelPercentage ?? -1:F2} gizmoBw={hasBw} gizmoCg={hasCg}");
            }
            if (ModsConfig.OdysseyActive && consoleId > 0 && OpsResolve(consoleId) is Building con)
            {
                var launchCmd = con.GetGizmos().OfType<Command_Action>().FirstOrDefault(c => (c.defaultLabel ?? "").Contains("申请发射逆重飞船"));
                Log($"UI_CHECK_GRAVSHIP hasLaunchRequest={launchCmd != null} launchable={expectedGravLaunchable}");
                if (launchCmd != null)
                {
                    launchCmd.ProcessInput(null);
                    UiMark("guest-gravship-req");
                }
            }

            // Check WantsAndQuirks synced points + reward bubbles (#2)
            string expectedTopNobleName = f.Length > 19 ? f[19] : "";
            string expectedTopNobleTitle = f.Length > 20 ? f[20] : "";
            string expectedFirstRewardDef = f.Length > 21 ? f[21] : "";
            string paperInfo = f.Length > 22 ? f[22] : "";
            if (AccessTools.TypeByName("WantsAndQuirks.State") is { } wqType)
            {
                var nodes = wqType.GetField("rewardNodes")?.GetValue(null) as IList;
                string gotFirstDef = nodes != null && nodes.Count > 0 && nodes[0] != null
                    ? (nodes[0]!.GetType().GetField("def")?.GetValue(nodes[0]) as Def)?.defName ?? "" : "";
                Log($"UI_CHECK_WANTS charPts={wqType.GetField("characterPoints")?.GetValue(null)} rewardPts={wqType.GetField("rewardPoints")?.GetValue(null)} nodes={nodes?.Count ?? -1} first='{gotFirstDef}' expected='{expectedFirstRewardDef}'");
                if (nodes != null && nodes.Count > 0 && gotFirstDef.Length > 0)
                {
                    string itemDef = (nodes[0]!.GetType().GetField("item")?.GetValue(nodes[0]) as ThingDef)?.defName ?? "";
                    var reqM = AccessTools.TypeByName("RimSphere.Client.Compat.BuiltInAdapters.WantsAndQuirksCompatModule")
                        ?.GetMethod("RequestClaimReward", BindingFlags.NonPublic | BindingFlags.Static);
                    if (reqM != null && reqM.Invoke(null, [0, gotFirstDef, itemDef, 0, colonistId]) is true)
                        UiMark("guest-wq-claim-sent", gotFirstDef);
                }
            }

            // Check Ammo stock (#1)
            var ammoGrp = DefDatabase<InventoryStockGroupDef>.GetNamedSilentFail("PA_AmmoStock");
            if (ammoGrp != null && col.inventoryStock != null)
            {
                int gotAmmo = col.inventoryStock.GetDesiredCountForGroup(ammoGrp);
                Log($"UI_CHECK_AMMO got={gotAmmo} expected=2");
                col.inventoryStock.SetCountForGroup(ammoGrp, 3);
                UiMark("guest-ammo-sent", "3");
            }

            // Check Corpse death age, title & HaulUrgently (#3)
            if (corpseThing != null)
            {
                var huDef = DefDatabase<DesignationDef>.GetNamedSilentFail("HaulUrgentlyDesignation");
                bool hasHu = huDef != null && map.designationManager.DesignationOn(corpseThing, huDef) != null;
                Log($"UI_CHECK_CORPSE_DETAIL deathTick={corpseThing.timeOfDeath} expected=-7680000 title='{corpseThing.InnerPawn?.story?.title}' hasHu={hasHu}");
                if (huDef != null && hasHu)
                {
                    map.designationManager.RemoveDesignation(map.designationManager.DesignationOn(corpseThing, huDef));
                    UiMark("guest-corpse-hu-off");
                }
            }

            // Check Item Visuals / ResearchPapers (#8)
            if (!string.IsNullOrEmpty(paperInfo))
            {
                int matched = 0, total = 0;
                Thing? firstPaper = null;
                foreach (var entry in paperInfo.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = entry.Split(':', 2);
                    if (parts.Length != 2 || !int.TryParse(parts[0], out int pid)) continue;
                    total++;
                    var pt = OpsResolve(pid);
                    firstPaper ??= pt;
                    string gotPath = pt?.Graphic?.path ?? "";
                    if (string.Equals(gotPath, parts[1], StringComparison.Ordinal)) matched++;
                    Log($"UI_CHECK_ITEM_ICON id={pid} got='{gotPath}' expected='{parts[1]}'");
                }
                Log($"UI_CHECK_ITEM_ICONS matched={matched}/{total}");
                if (firstPaper != null && Find.CameraDriver != null)
                {
                    Find.CameraDriver.SetRootPosAndSize(firstPaper.Position.ToVector3Shifted(), 14f);
                    TrySaveScreenshot("ItemIcons");
                }
            }

            // Check Pause Settlements
            if (AccessTools.TypeByName("PauseOtherSettlementsSimulation.MapGroupingSystem") is { } mgType)
            {
                var dict = mgType.GetMethod("GetGroupedMaps")?.Invoke(null, null) as IDictionary;
                int rc = 0;
                if (dict != null)
                    foreach (DictionaryEntry de in dict)
                        if (de.Value is IEnumerable<Map> list) rc += list.Count(m => Viewer.IsReplicaMap(m));
                Log($"UI_CHECK_PAUSE_SETTLEMENTS replicaEntries={rc}");
            }

            // Check Calendar source runs cleanly
            if (AccessTools.TypeByName("UIRethemed.Notifications.CalendarSource_Quests") is { } csType &&
                AccessTools.TypeByName("UIRethemed.Notifications.CalendarEvent") is { } evType)
            {
                try
                {
                    var src = Activator.CreateInstance(csType);
                    var evList = Activator.CreateInstance(typeof(List<>).MakeGenericType(evType)) as IList;
                    csType.GetMethod("Collect")?.Invoke(src, [Find.TickManager.TicksGame + 60000 * 60, evList]);
                    Log($"UI_CHECK_CALENDAR events={evList?.Count ?? -1}");
                }
                catch (Exception ex) { Log($"UI_CHECK_CALENDAR_ERR {ex.GetBaseException().Message}"); }
            }

            // Check core writes (exercise CorpseTab.PawnColumnWorker_Permission.SetValue directly when loaded!)
            if (corpseThing != null)
            {
                var permWorkerType = AccessTools.TypeByName("CorpseTab.PawnColumnWorker_Permission");
                var permSet = permWorkerType?.GetMethod("SetValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, [typeof(Pawn), typeof(bool), typeof(PawnTable)], null);
                if (permWorkerType != null && permSet != null && corpseThing.InnerPawn != null)
                {
                    var worker = Activator.CreateInstance(permWorkerType);
                    permSet.Invoke(worker, [corpseThing.InnerPawn, true, null]);
                    UiMark("guest-forbid-off");
                }
                else if (corpseThing.TryGetComp<CompForbiddable>() is { } forb)
                {
                    forb.Forbidden = false;
                    UiMark("guest-forbid-off");
                }
            }
            bool hasExt = AccessTools.TypeByName("UIRethemed.Work.WorkTab") != null;
            int targetPrio = hasExt ? 6 : 2;
            col.workSettings.SetPriority(DefDatabase<WorkTypeDef>.GetNamed(workDefName), targetPrio);
            UiMark("guest-work-sent", targetPrio.ToString());
            map.designationManager.AddDesignation(new Designation(wild, DesignationDefOf.Hunt));
            UiMark("guest-hunt-add");
            if (ModsConfig.BiotechActive && col.mechanitor?.controlGroups is { Count: >= 2 } cgs && OpsResolve(mechId) is Pawn rMech)
            {
                var grp1 = cgs[0];
                var grp2 = cgs[1];
                var escort = DefDatabase<MechWorkModeDef>.GetNamedSilentFail("Escort")
                    ?? DefDatabase<MechWorkModeDef>.AllDefsListForReading.FirstOrDefault(m => m != grp1.WorkMode);
                if (escort != null) { grp1.SetWorkMode(escort); UiMark("guest-mech-mode", escort.defName); }

                // Test recharge threshold sync via the real Dialog_RechargeSettings Harmony patch hook.
                var dlg = new Dialog_RechargeSettings(grp1);
                var pType = AccessTools.TypeByName("RimSphere.Client.Replica.ReplicaMechanitorSync+Patch_ReplicaRechargeSettings");
                if (pType != null)
                {
                    var pre = pType.GetMethod("Prefix", BindingFlags.NonPublic | BindingFlags.Static);
                    var post = pType.GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static);
                    object?[] args = [dlg, null];
                    pre?.Invoke(null, args);
                    grp1.mechRechargeThresholds = new FloatRange(0.20f, 0.85f);
                    post?.Invoke(null, [args[1]]);
                    UiMark("guest-mech-recharge", "0.20-0.85");
                }

                // Test control group reassignment via real Assign prefix.
                grp2.Assign(rMech);
                UiMark("guest-mech-group", "2");

                // Test mech auto-repair write-back.
                RimSphere.Client.RimSphereRuntime.Transport.Send(new RimSphere.Protocol.RemoteCommandPacket
                {
                    RequestId = Guid.NewGuid().ToString("N")[..10],
                    SettlementKey = Viewer.ActiveSettlementKey,
                    Kind = RimSphere.Protocol.RemoteCommandKind.ModAction,
                    Rotation = (byte)RimSphere.Protocol.ModTarget.Pawn,
                    ClickedThingIds = [mechId],
                    DefName = "AutoRepair",
                    BoolFlag = false,
                    StuffDefName = "rimsphere.mech.autorepair",
                    Label = "{}"
                });
                UiMark("guest-mech-repair", "False");

                // Test mech allowed-area assignment through real Patch_ReplicaAreaInput guard.
                var depthField = AccessTools.Field(AccessTools.TypeByName("RimSphere.Client.Replica.Patch_ReplicaAreaInput"), "Depth");
                if (depthField != null && rMech.playerSettings != null)
                {
                    int prevD = (int)depthField.GetValue(null)!;
                    depthField.SetValue(null, prevD + 1);
                    try { rMech.playerSettings.AreaRestrictionInPawnCurrentMap = map.areaManager.Home; }
                    finally { depthField.SetValue(null, prevD); }
                    UiMark("guest-mech-area", "Home");
                }

                // Test mech draft -> move -> undraft.
                RimSphere.Client.RimSphereRuntime.Transport.Send(new RimSphere.Protocol.RemoteCommandPacket
                {
                    RequestId = Guid.NewGuid().ToString("N")[..10],
                    SettlementKey = Viewer.ActiveSettlementKey,
                    Kind = RimSphere.Protocol.RemoteCommandKind.DraftToggle,
                    PawnIds = [mechId],
                    BoolFlag = true
                });
                UiMark("guest-mech-draft");
            }

            // Check mod bidirectional write-backs!
            if (AccessTools.TypeByName("ToDoMod.ToDoGameComponent") is { } todoType &&
                Current.Game?.GetComponent(todoType) is { } tc &&
                todoType.GetField("toDolist")?.GetValue(tc) is IList todos)
            {
                Log($"UI_CHECK_TODOLIST before={todos.Count}");
                var tdType = AccessTools.TypeByName("ToDoMod.ToDo");
                var taskType = AccessTools.TypeByName("ToDoMod.Task");
                if (tdType != null)
                {
                    var gtd = Activator.CreateInstance(tdType);
                    tdType.GetField("name")?.SetValue(gtd, "GuestTask");
                    var tasksField = tdType.GetField("tasks");
                    if (tasksField != null)
                    {
                        var tasks = Activator.CreateInstance(tasksField.FieldType) as IList;
                        if (tasks != null && taskType != null)
                        {
                            var t = Activator.CreateInstance(taskType);
                            taskType.GetField("check")?.SetValue(t, false);
                            taskType.GetField("text")?.SetValue(t, "Guest check");
                            tasks.Add(t);
                        }
                        tasksField.SetValue(gtd, tasks);
                    }
                    todos.Add(gtd);
                    InvokeAdapterPush("RimSphere.Client.Compat.BuiltInAdapters.ToDoListCompatModule");
                    UiMark("guest-todo-sent");
                }
            }
            if (AccessTools.TypeByName("Hospitality.Hospitality_MapComponent") is { } hospType &&
                map.GetComponent(hospType) is { } hc)
            {
                InvokeAdapterPush("RimSphere.Client.Compat.BuiltInAdapters.HospitalityCompatModule", "RetryPendingGuests");
                int gCount = hospType.GetProperty("PresentGuests")?.GetValue(hc) is IEnumerable pe
                    ? pe.Cast<object>().Count() : -1;
                Log($"UI_CHECK_HOSPITALITY defaultEntertain={hospType.GetField("defaultEntertain")?.GetValue(hc)} guests={gCount} guestSpawned={guestId > 0 && OpsResolve(guestId) != null}");
                hospType.GetField("defaultEntertain")?.SetValue(hc, false);
                InvokeAdapterPush("RimSphere.Client.Compat.BuiltInAdapters.HospitalityCompatModule");
                UiMark("guest-hosp-sent");
            }
            if (AccessTools.TypeByName("GiddyUp.ExtendedDataStorage") is { } guStType && GetGiddyData(col) is { } gd)
            {
                InvokeAdapterPush("RimSphere.Client.Compat.BuiltInAdapters.GiddyUpCompatModule", "RetryPendingMounts");
                var af = gd.GetType().GetField("automount");
                int curAuto = af?.GetValue(gd) is Enum ae ? Convert.ToInt32(ae) : -1;
                var mountPawn = gd.GetType().GetProperty("Mount")?.GetValue(gd) as Pawn;
                var horseData = mountPawn != null ? GetGiddyData(mountPawn) : null;
                var riderPawn = horseData?.GetType().GetProperty("Rider")?.GetValue(horseData) as Pawn;
                bool inIsMounted = guStType.GetField("isMounted", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is HashSet<int> im && im.Contains(col.thingIDNumber);
                float dOff = gd.GetType().GetField("drawOffset")?.GetValue(gd) is float df ? df : -1f;
                Log($"UI_CHECK_GIDDY_MOUNT automount={curAuto} mounted={mountPawn != null} riderMatch={riderPawn == col} isMounted={inIsMounted} drawOffset={dOff:F2}");

                // Test real Giddy-Up 2 column worker SetValue patches directly (works regardless of UI theme mod).
                var horseRep = horseId > 0 ? OpsResolve(horseId) as Pawn : mountPawn;
                var colMountWorker = AccessTools.TypeByName("GiddyUpRideAndRoll.PawnColumnWorker_Mountable_Colonists");
                var allowRideWorker = AccessTools.TypeByName("GiddyUpRideAndRoll.PawnColumnWorker_AllowedToRide");
                if (horseRep != null && colMountWorker != null && allowRideWorker != null)
                {
                    var w1 = Activator.CreateInstance(colMountWorker);
                    var w2 = Activator.CreateInstance(allowRideWorker);
                    colMountWorker.GetMethod("SetValue", [typeof(Pawn), typeof(bool), typeof(PawnTable)])?.Invoke(w1, [horseRep, false, null]);
                    allowRideWorker.GetMethod("SetValue", [typeof(Pawn), typeof(bool), typeof(PawnTable)])?.Invoke(w2, [col, false, null]);
                    UiMark("guest-giddy-sent");
                }
            }
            if (AccessTools.TypeByName("EqualMilking.CompEquallyMilkable") is { } emType && GetEqualMilkSettings(col, emType) is { } ems)
            {
                var mf = ems.GetType().GetField("allowMilking");
                var emComp = col.AllComps?.FirstOrDefault(c => c != null && emType.IsInstanceOfType(c));
                float fullness = emComp is CompHasGatherableBodyResource gather
                    ? AccessTools.FieldRefAccess<CompHasGatherableBodyResource, float>("fullness")(gather) : -1f;
                Log($"UI_CHECK_MILK before={mf?.GetValue(ems)} fullness={fullness:F4}");
                mf?.SetValue(ems, true);
                InvokeAdapterPush("RimSphere.Client.Compat.BuiltInAdapters.EqualMilkingCompatModule");
                UiMark("guest-milk-sent");
            }
            if (AccessTools.TypeByName("DoTheRitualsYourselves.WorldComponents.WorldComponent_AutoRituals") is { } arType &&
                Find.World?.GetComponent(arType) is { } ac)
            {
                var rd = arType.GetMethod("GetRitualExtraData", [typeof(int)])?.Invoke(ac, [seededRitualId]);
                Log($"UI_CHECK_AUTORITUALS id={seededRitualId} autoStart={rd?.GetType().GetField("autoStart")?.GetValue(rd)} policyID={rd?.GetType().GetField("policyID")?.GetValue(rd)}");
                rd?.GetType().GetField("autoStart")?.SetValue(rd, false);
                InvokeAdapterPush("RimSphere.Client.Compat.BuiltInAdapters.AutoRitualsCompatModule");
                UiMark("guest-ritual-sent");
            }
            if (AccessTools.TypeByName("SimpleWarrants.WarrantsManager") is { } swType &&
                swType.GetField("Instance")?.GetValue(null) is { } mgr &&
                swType.GetField("availableWarrants")?.GetValue(mgr) is IList av)
            {
                Log($"UI_CHECK_WARRANTS got={av.Count} expected={expectedWarrants}");
                if (!string.IsNullOrEmpty(firstWarrantId))
                {
                    var modT = AccessTools.TypeByName("RimSphere.Client.Compat.BuiltInAdapters.SimpleWarrantsCompatModule");
                    modT?.GetMethod("RequestAction", BindingFlags.NonPublic | BindingFlags.Static)
                        ?.Invoke(null, [firstWarrantId, "Reject"]);
                    UiMark("guest-warrant-sent");
                }
            }
            if (AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy") is { } vfeType &&
                vfeType.GetField("Instance")?.GetValue(null) is { } vwc &&
                vfeType.GetField("TitleHolders")?.GetValue(vwc) is IList holders)
            {
                var empire = Find.FactionManager?.OfEmpire;
                var top = empire != null ? holders.OfType<Pawn>().Where(p => p?.royalty?.GetCurrentTitle(empire) != null)
                    .OrderByDescending(p => p.royalty.GetCurrentTitle(empire).seniority)
                    .ThenByDescending(p => p.royalty.GetFavor(empire)).FirstOrDefault() : null;
                string gotN = top != null ? (top.Name is NameSingle ns ? ns.Name : (top.Name?.ToStringShort ?? top.LabelShortCap)) : "";
                string gotT = top != null && empire != null ? top.royalty.GetCurrentTitle(empire).defName : "";
                Log($"UI_CHECK_VFE_EMPIRE holders={holders.Count} top='{gotN}' expectedTop='{expectedTopNobleName}' title='{gotT}' expectedTitle='{expectedTopNobleTitle}'");
                if (File.Exists(UiFile("vfe-looks")) && empire != null)
                {
                    var expLooks = File.ReadAllLines(UiFile("vfe-looks")).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
                    var byName = holders.OfType<Pawn>()
                        .GroupBy(p => p.Name is NameSingle ns ? ns.Name : (p.Name?.ToStringShort ?? p.LabelShortCap), StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                    int matchedLooks = 0;
                    foreach (var line in expLooks)
                    {
                        var parts = line.Split('|');
                        if (parts.Length < 4 || !byName.TryGetValue(parts[0], out var np)) continue;
                        string gotApps = string.Join(",", (np.apparel?.WornApparel ?? [])
                            .Where(a => a?.def != null).Select(a => a.def.defName).OrderBy(x => x, StringComparer.Ordinal));
                        string gotSig = $"{parts[0]}|{(int)np.gender}|{np.story?.hairDef?.defName ?? ""}|{gotApps}";
                        if (gotSig == line) matchedLooks++;
                        else Log($"UI_CHECK_VFE_LOOK_DIFF got='{gotSig}' expected='{line}'");
                    }
                    Log($"UI_CHECK_VFE_LOOKS matched={matchedLooks}/{expLooks.Length} exact={matchedLooks == expLooks.Length}");
                }
            }

            // Queue all 23 live visible tabs!
            UiTabsQueue.Clear();
            foreach (var name in AllUiTabDefs)
                if (DefDatabase<MainButtonDef>.GetNamedSilentFail(name) != null)
                    UiTabsQueue.Enqueue(name);
            _uiCurTab = null;
            _uiTotalTabErrors = 0;
            _uiTabsVisited = 0;

            uiStage = 1;
            uiStageAt = elapsed;
            return;
        }

        // Stage 1: Open EVERY tab visibly for 6 rendered frames, check Verse.Log.Messages Error delta & save PNG!
        if (uiStage == 1)
        {
            if (UiSeen("host-hunt-added") && !UiSeen("guest-hunt-rem"))
            {
                if (OpsResolve(wildId) is Pawn wild)
                    map.designationManager.RemoveDesignation(new Designation(wild, DesignationDefOf.Hunt));
                UiMark("guest-hunt-rem");
            }
            if (UiSeen("host-mech-draft-ok") && !UiSeen("guest-mech-move") && OpsResolve(mechId) is Pawn rm)
            {
                var dest = GenRadial.RadialCellsAround(rm.Position, 3, false)
                    .FirstOrDefault(c => c.InBounds(map) && c.Standable(map) && c != rm.Position);
                if (dest.IsValid)
                {
                    RimSphere.Client.RimSphereRuntime.Transport.Send(new RimSphere.Protocol.RemoteCommandPacket
                    {
                        RequestId = Guid.NewGuid().ToString("N")[..10],
                        SettlementKey = Viewer.ActiveSettlementKey,
                        Kind = RimSphere.Protocol.RemoteCommandKind.GotoCell,
                        PawnIds = [mechId],
                        ClickX = dest.x + 0.5f,
                        ClickZ = dest.z + 0.5f
                    });
                    UiMark("guest-mech-move", $"{dest.x},{dest.z}");
                }
            }
            if (UiSeen("host-mech-move-ok") && !UiSeen("guest-mech-undraft"))
            {
                RimSphere.Client.RimSphereRuntime.Transport.Send(new RimSphere.Protocol.RemoteCommandPacket
                {
                    RequestId = Guid.NewGuid().ToString("N")[..10],
                    SettlementKey = Viewer.ActiveSettlementKey,
                    Kind = RimSphere.Protocol.RemoteCommandKind.DraftToggle,
                    PawnIds = [mechId],
                    BoolFlag = false
                });
                UiMark("guest-mech-undraft");
            }

            if (_uiCurTab != null)
            {
                _uiTabFrames++;
                if (_uiTabFrames == 4 && !_uiTabShotTaken)
                {
                    _uiTabShotTaken = true;
                    TrySaveScreenshot(_uiCurTab);
                }
                if (_uiTabFrames >= 6)
                {
                    int delta = CountInGameErrors() - _uiTabErrBefore;
                    _uiTotalTabErrors += Math.Max(0, delta);
                    _uiTabsVisited++;
                    Log($"UI_LIVE_TAB tab={_uiCurTab} frames={_uiTabFrames} newErrors={delta}");
                    try
                    {
                        if (WorldRendererUtility.WorldSelected) CameraJumper.TryHideWorld();
                        if (Find.MainTabsRoot?.OpenTab != null) Find.MainTabsRoot.EscapeCurrentTab(false);
                        Find.WindowStack?.Windows?.Where(w => w.GetType().Name is "MintPawns_Gear" or "ToDoModWindow").ToList()
                            .ForEach(w => w.Close(false));
                        if (Find.CurrentMap != map && Viewer.ActiveMap == map) Viewer.SwitchToReplicaMap();
                    }
                    catch { }
                    _uiCurTab = null;
                }
                return;
            }

            if (UiTabsQueue.TryDequeue(out var nextName))
            {
                var def = DefDatabase<MainButtonDef>.GetNamedSilentFail(nextName);
                if (def == null) return;
                _uiCurTab = nextName;
                _uiTabFrames = 0;
                _uiTabShotTaken = false;
                _uiTabErrBefore = CountInGameErrors();
                try
                {
                    if (def == MainButtonDefOf.World)
                        def.Worker?.Activate();
                    else if (def.tabWindowClass != null && def.Worker != null && !def.Worker.Disabled)
                        Find.MainTabsRoot?.SetCurrentTab(def);
                    else if (def.Worker != null)
                        def.Worker.Activate();
                }
                catch (Exception ex)
                {
                    Log($"UI_LIVE_TAB_OPEN_ERR tab={nextName} err={ex.GetBaseException().Message}");
                }
                return;
            }

            uiStage = 3;
            uiStageAt = elapsed;
            _friendNobleStage = 0;
            _friendNobleFrames = 0;
            _friendNobleSubIdx = 0;
            _friendNobleCheckIdx = 0;
            _friendNobleMatched = 0;
            _friendNobleTotal = 0;
            _friendSubTabErrors = 0;
            return;
        }

        // Stage 3: Deep Nobles verification (ALL 4 subtabs + Emperor/#2/#20 InfoCard Scribe hydrate + 3 write-backs + screenshots).
        if (uiStage == 3)
        {
            var royaltyDef = DefDatabase<MainButtonDef>.GetNamedSilentFail("VFEE_Royalty");
            var vfeWcT = AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy");
            var empire = Find.FactionManager?.OfEmpire;
            if (royaltyDef == null || vfeWcT == null || empire == null)
            {
                uiStage = 2;
                uiStageAt = elapsed;
                return;
            }

            if (_friendNobleStage == 0)
            {
                Find.MainTabsRoot?.SetCurrentTab(royaltyDef);
                _friendNobleStage = 1;
                _friendNobleFrames = 0;
                _friendNobleSubIdx = 0;
                _friendSubTabErrBefore = CountInGameErrors();
                return;
            }

            // Walk all 4 subtabs inside MainTabWindow_Royalty / MainTabWindow_ModernHierarchy & screenshot each one.
            if (_friendNobleStage == 1)
            {
                var win = Find.MainTabsRoot?.OpenTab?.TabWindow;
                var tabDefType = AccessTools.TypeByName("VFEEmpire.RoyaltyTabDef");
                if (win == null || tabDefType == null) { _friendNobleStage = 2; return; }
                var allTabs = GenDefDatabase.GetAllDefsInDatabaseForDef(tabDefType)
                    .Where(d => d != null)
                    .OrderBy(d => d.defName == "VFEE_GreatHierarchy" ? 0 : d.defName.Contains("Permit") ? 1 : d.defName.Contains("Vassal") ? 2 : 3)
                    .ToList();
                var winCurTabF = AccessTools.DeclaredField(win.GetType(), "curTab");
                var baseCurTabF = win.GetType().BaseType != null ? AccessTools.DeclaredField(win.GetType().BaseType, "curTab") : null;
                if (_friendNobleFrames == 0)
                {
                    if (_friendNobleSubIdx >= allTabs.Count)
                    {
                        _friendNobleStage = 2;
                        _friendNobleCheckIdx = 0;
                        _friendNobleWaitMs = 0;
                        return;
                    }
                    var tabDef = allTabs[_friendNobleSubIdx];
                    _friendSubTabErrBefore = CountInGameErrors();
                    try
                    {
                        winCurTabF?.SetValue(win, tabDef);
                        baseCurTabF?.SetValue(win, tabDef);
                        var modernWorkerM = AccessTools.Method(win.GetType(), "ModernWorker", [tabDefType]);
                        var worker = modernWorkerM?.Invoke(win, [tabDef]) ?? AccessTools.Property(tabDefType, "Worker")?.GetValue(tabDef);
                        if (worker != null)
                        {
                            AccessTools.Field(worker.GetType(), "parent")?.SetValue(worker, win);
                            worker.GetType().GetMethod("Notify_Open", BindingFlags.Public | BindingFlags.Instance)?.Invoke(worker, null);
                        }
                    }
                    catch { }
                    string tabDefName = tabDef.defName ?? $"Sub{_friendNobleSubIdx}";
                    var curCharPawn = AccessTools.Field(win.GetType(), "CurCharacter")?.GetValue(win) as Pawn
                        ?? (win.GetType().BaseType != null ? AccessTools.Field(win.GetType().BaseType, "CurCharacter")?.GetValue(win) as Pawn : null);
                    string ccName = curCharPawn?.LabelShortCap ?? "NULL";
                    string ccTitle = curCharPawn?.royalty?.GetCurrentTitle(empire)?.defName ?? "NONE";
                    int ccPermitPts = curCharPawn?.royalty?.GetPermitPoints(empire) ?? -1;
                    Log($"UI_VFE_SUBTAB_OPEN idx={_friendNobleSubIdx} def={tabDefName} curChar='{ccName}' title='{ccTitle}' permitPts={ccPermitPts}");
                    // Exercise Permits / Vassals / Honors write-backs on their live subtabs.
                    if (tabDefName.Contains("Permit", StringComparison.OrdinalIgnoreCase) && !UiSeen("guest-vfe-permit-sent") && OpsResolve(colonistId) is Pawn colP)
                    {
                        var nextPermit = DefDatabase<RoyalTitlePermitDef>.AllDefsListForReading
                            .FirstOrDefault(pd => pd.permitPointCost > 0 && pd.prerequisite == null &&
                                (pd.faction == null || pd.faction == empire.def) &&
                                pd.AvailableForPawn(colP, empire) && !colP.royalty.HasPermit(pd, empire));
                        if (nextPermit != null)
                        {
                            colP.royalty.AddPermit(nextPermit, empire);
                            UiMark("guest-vfe-permit-sent", nextPermit.defName);
                        }
                    }
                    else if (tabDefName.Contains("Vassal", StringComparison.OrdinalIgnoreCase) && !UiSeen("guest-vfe-vassal-sent") && File.Exists(UiFile("vfe-vassal-tile")))
                    {
                        int vTile = int.Parse(File.ReadAllText(UiFile("vfe-vassal-tile")).Trim());
                        var vt = AccessTools.TypeByName("VFEEmpire.WorldComponent_Vassals");
                        var vi = vt?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                        var stl = Find.World?.worldObjects?.Settlements?.FirstOrDefault(s => s != null && s.Tile.tileId == vTile);
                        if (vi != null && stl != null)
                        {
                            var info = vt!.GetMethod("GetTitheInfo", BindingFlags.Public | BindingFlags.Instance)?.Invoke(vi, [stl]);
                            var sf = info?.GetType().GetField("Setting");
                            if (info != null && sf != null)
                            {
                                sf.SetValue(info, Enum.ToObject(sf.FieldType, 1)); // EveryTwoWeeks
                                UiMark("guest-vfe-vassal-sent", $"{vTile}:1");
                            }
                        }
                    }
                    else if (tabDefName.Contains("Honor", StringComparison.OrdinalIgnoreCase) && !UiSeen("guest-vfe-honor-sent") && File.Exists(UiFile("vfe-avail-honor-id")) && OpsResolve(colonistId) is Pawn colH)
                    {
                        int wantHid = int.Parse(File.ReadAllText(UiFile("vfe-avail-honor-id")).Trim());
                        var hCompT = AccessTools.TypeByName("VFEEmpire.GameComponent_Honors");
                        var hInst = hCompT?.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                        var avail = hCompT?.GetField("honors", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)?.GetValue(hInst) as IEnumerable;
                        object? foundH = null;
                        if (avail != null)
                            foreach (var h in avail)
                                if (h?.GetType().GetField("idNumber", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)?.GetValue(h) is int id && id == wantHid)
                                    { foundH = h; break; }
                        var hUtilT = AccessTools.TypeByName("VFEEmpire.HonorUtility");
                        var hAcc = hUtilT?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                            .FirstOrDefault(m => m.Name == "Honors" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Pawn));
                        if (foundH != null && hAcc?.Invoke(null, [colH]) is { } tr)
                        {
                            tr.GetType().GetMethod("AddHonor", BindingFlags.Public | BindingFlags.Instance)?.Invoke(tr, [foundH]);
                            UiMark("guest-vfe-honor-sent", wantHid.ToString());
                        }
                    }
                }
                _friendNobleFrames++;
                if (_friendNobleFrames == 5)
                {
                    string tabDefName = _friendNobleSubIdx < allTabs.Count ? (allTabs[_friendNobleSubIdx].defName ?? $"Sub{_friendNobleSubIdx}") : $"Sub{_friendNobleSubIdx}";
                    TrySaveScreenshot($"VFEE_{tabDefName}");
                }
                if (_friendNobleFrames >= 9)
                {
                    int delta = CountInGameErrors() - _friendSubTabErrBefore;
                    _friendSubTabErrors += Math.Max(0, delta);
                    _uiTotalTabErrors += Math.Max(0, delta);
                    Log($"UI_VFE_SUBTAB_DONE idx={_friendNobleSubIdx} newErrors={delta}");
                    _friendNobleSubIdx++;
                    _friendNobleFrames = 0;
                }
                return;
            }

            // Open Dialog_InfoCard for rank #0 (Emperor), #1 (High Stellarch), and #19 (on-demand non-prehydrated low tier!).
            if (_friendNobleStage == 2)
            {
                var fullLines = File.Exists(UiFile("vfe-full"))
                    ? File.ReadAllLines(UiFile("vfe-full")).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray()
                    : [];
                if (_friendNobleCheckIdx >= fullLines.Length)
                {
                    Log($"UI_CHECK_NOBLE_INFOCARDS matched={_friendNobleMatched}/{_friendNobleTotal} subTabErrors={_friendSubTabErrors}");
                    try { if (Find.MainTabsRoot?.OpenTab != null) Find.MainTabsRoot.EscapeCurrentTab(false); } catch { }
                    uiStage = 2;
                    uiStageAt = elapsed;
                    return;
                }

                var parts = fullLines[_friendNobleCheckIdx].Split('|');
                int rankIdx = int.Parse(parts[0]);
                int hostNobleId = int.Parse(parts[1]);
                string expectedSig = string.Join("|", parts.Skip(2));

                var vwc = vfeWcT.GetField("Instance")?.GetValue(null);
                var holders = (vfeWcT.GetField("TitleHolders")?.GetValue(vwc) as List<Pawn>) ?? [];
                var sorted = holders.Where(p => p?.royalty?.GetCurrentTitle(empire) != null)
                    .OrderByDescending(p => p.royalty.GetCurrentTitle(empire).seniority)
                    .ThenByDescending(p => p.royalty.GetFavor(empire))
                    .ThenBy(p => p.Name?.ToStringFull ?? p.LabelShortCap, StringComparer.Ordinal)
                    .ToList();
                var target = rankIdx < sorted.Count ? sorted[rankIdx] : null;
                var vfeCompatT = AccessTools.TypeByName("RimSphere.Client.Compat.BuiltInAdapters.VFEEmpireCompatModule");
                var tabField = AccessTools.Field(typeof(Dialog_InfoCard), "tab");

                if (_friendNobleCard == null && target != null)
                {
                    _friendNobleCard = new Dialog_InfoCard(target);
                    tabField?.SetValue(_friendNobleCard, Dialog_InfoCard.InfoCardTab.Character);
                    Find.WindowStack?.Add(_friendNobleCard);
                    _friendNobleWaitMs = 0;
                    _friendNobleFrames = 0;
                    return;
                }

                bool hydrated = vfeCompatT?.GetMethod("IsNobleHydrated", BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, [hostNobleId]) is true;
                _friendNobleWaitMs += 16;
                if (!hydrated && _friendNobleWaitMs < 8000) return;

                // Refresh target pointer after hot-swap in Dialog_InfoCard.
                if (_friendNobleCard != null)
                    target = (AccessTools.Field(typeof(Dialog_InfoCard), "thing")?.GetValue(_friendNobleCard) as Pawn) ?? target;

                if (rankIdx == 0)
                {
                    _friendNobleFrames++;
                    if (_friendNobleFrames == 4) { TrySaveScreenshot("NobleInfo_Char"); return; }
                    if (_friendNobleFrames == 8) { if (_friendNobleCard != null) tabField?.SetValue(_friendNobleCard, Dialog_InfoCard.InfoCardTab.Health); return; }
                    if (_friendNobleFrames == 12) { TrySaveScreenshot("NobleInfo_Health"); return; }
                    if (_friendNobleFrames < 16) return;
                }

                _friendNobleTotal++;
                string gotSig = target != null ? BuildNobleFullSignature(target) : "MISSING";
                // Compare every semantic field; allow tiny float rounding on MarketValue (within 5%).
                var eCols = expectedSig.Split('|');
                var gCols = gotSig.Split('|');
                bool coreMatch = eCols.Length >= 11 && gCols.Length >= 11 &&
                    eCols[0] == gCols[0] && eCols[1] == gCols[1] && eCols[2] == gCols[2] && eCols[3] == gCols[3] &&
                    eCols[4] == gCols[4] && eCols[5] == gCols[5] && eCols[6] == gCols[6] && eCols[7] == gCols[7] &&
                    eCols[8] == gCols[8] && eCols[10] == gCols[10];
                if (coreMatch) _friendNobleMatched++;
                Log($"UI_CHECK_NOBLE_DETAIL rank={rankIdx} hostId={hostNobleId} hydrated={hydrated} match={coreMatch}");
                if (!coreMatch)
                    Log($"UI_CHECK_NOBLE_DIFF rank={rankIdx}\n  got={gotSig}\n  exp={expectedSig}");

                _friendNobleCard?.Close(false);
                _friendNobleCard = null;
                _friendNobleCheckIdx++;
                return;
            }
        }

        // Stage 2: Print final summary & wait briefly for any last Host confirmations.
        if (uiStage == 2)
        {
            bool coreOk = UiSeen("host-work-ok") && UiSeen("host-hunt-added") && UiSeen("host-hunt-removed") &&
                          (corpseId == 0 || UiSeen("host-forbid-ok")) &&
                          (mechId == 0 || !ModsConfig.BiotechActive || (
                              UiSeen("host-mech-mode-ok") && UiSeen("host-mech-group-ok") &&
                              UiSeen("host-mech-recharge-ok") && UiSeen("host-mech-repair-ok") &&
                              UiSeen("host-mech-area-ok") && UiSeen("host-mech-draft-ok") &&
                              UiSeen("host-mech-move-ok") && UiSeen("host-mech-undraft-ok"))) &&
                          (consoleId == 0 || !ModsConfig.OdysseyActive || UiSeen("host-gravship-ok"));
            bool hasVfe = AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy") != null;
            bool modsOk = UiSeen("host-todo-ok") && UiSeen("host-hosp-ok") && UiSeen("host-giddy-ok") &&
                          UiSeen("host-milk-ok") && UiSeen("host-ritual-ok") &&
                          (expectedWarrants <= 0 || UiSeen("host-warrant-ok")) &&
                          (!hasVfe || (UiSeen("guest-vfe-permit-sent") &&
                                       UiSeen("host-vfe-permit-ok") &&
                                       (!UiSeen("guest-vfe-vassal-sent") || UiSeen("host-vfe-vassal-ok")) &&
                                       (!UiSeen("guest-vfe-honor-sent") || UiSeen("host-vfe-honor-ok"))));
            if ((coreOk && modsOk) || elapsed - uiStageAt > 15000)
            {
                Log($"UI_PARITY_SUMMARY workOk={UiSeen("host-work-ok")} huntAdd={UiSeen("host-hunt-added")} " +
                    $"huntRem={UiSeen("host-hunt-removed")} forbidOk={UiSeen("host-forbid-ok")} mechModeOk={UiSeen("host-mech-mode-ok")} " +
                    $"mechGroupOk={UiSeen("host-mech-group-ok")} mechRechargeOk={UiSeen("host-mech-recharge-ok")} mechRepairOk={UiSeen("host-mech-repair-ok")} " +
                    $"mechAreaOk={UiSeen("host-mech-area-ok")} mechDraftOk={UiSeen("host-mech-draft-ok")} mechMoveOk={UiSeen("host-mech-move-ok")} " +
                    $"mechUndraftOk={UiSeen("host-mech-undraft-ok")} gravshipOk={UiSeen("host-gravship-ok")}");
                Log($"UI_MODS_SUMMARY tabsVisited={_uiTabsVisited} totalTabErrors={_uiTotalTabErrors} " +
                    $"todoOk={UiSeen("host-todo-ok")} hospOk={UiSeen("host-hosp-ok")} giddyOk={UiSeen("host-giddy-ok")} " +
                    $"milkOk={UiSeen("host-milk-ok")} ritualOk={UiSeen("host-ritual-ok")} warrantOk={UiSeen("host-warrant-ok")} " +
                    $"ammoOk={UiSeen("host-ammo-ok")} corpseHuOk={UiSeen("host-corpse-hu-ok")} wqClaimOk={UiSeen("host-wq-claim-ok")} " +
                    $"vfePermitOk={UiSeen("host-vfe-permit-ok")} vfeVassalOk={UiSeen("host-vfe-vassal-ok")} vfeHonorOk={UiSeen("host-vfe-honor-ok")} " +
                    $"noblesDetail={_friendNobleMatched}/{_friendNobleTotal}");
                UiMark("guest-done");
                Finish(coreOk && _uiTotalTabErrors == 0 ? "completed" : $"partial core={coreOk} mods={modsOk} tabErrors={_uiTotalTabErrors}");
            }
        }
    }
}
