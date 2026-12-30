using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static int animalStep;
    private static long animalStart, animalPoll, animalReport;
    private static Pawn probeHusky = null!, probeWild = null!;
    private static readonly Pawn[] initialCrows = new Pawn[3];
    private static Pawn probeNew = null!, animalTrader = null!, forSale = null!;
    private static Pawn? dropped;
    private static MainTabWindow_PawnTable? openAnimals;
    private static PawnTable? liveTable;
    private static Pawn[] paintedAnimals = [];
    private static string[] paintedLines = [], paintedColumns = [];
    private static int animalPaints, lastAnimalPaints;
    private static TrainableDef HaulSkill => DefDatabase<TrainableDef>.GetNamed("Haul");

    private static void OnAnimalPaint(MainTabWindow_Animals __instance, bool __runOriginal)
    {
        if (__instance != openAnimals || liveTable == null ||
            UnityEngine.Event.current?.type != UnityEngine.EventType.Repaint) return;
        // Observe only the cache the game just drew. Do not invalidate it or
        // repopulate it from MapPawns when testing an already-open window.
        var cache = ((List<Pawn>)AccessTools.Field(typeof(PawnTable), "cachedPawns").GetValue(liveTable)!).ToArray();
        if (ThemedAnimals.Enabled)
        {
            if (__runOriginal || !ThemedAnimals.Rendered(cache)) return;
        }
        else if (!__runOriginal) return;
        paintedAnimals = cache;
        paintedLines = paintedAnimals.Select(AnimalLine).ToArray();
        paintedColumns = liveTable.Columns.Select(c => c.defName).ToArray();
        AnimalContinuity.Observe(paintedAnimals);
        animalPaints++;
    }

    // The host's freshly opened table is our reference. On the guest leave
    // the actual tab open so missed Notify_PawnsChanged events fail the test.
    private static Pawn[] AnimalRows(Map map, out PawnTable table)
    {
        if (Find.CurrentMap != map) throw new InvalidOperationException("wrong active map for animals tab");
        if (!owner)
        {
            if (openAnimals == null)
            {
                var harmony = new Harmony("rimsphere.localprobe.animals");
                ThemedAnimals.Install(harmony);
                harmony.Patch(
                    AccessTools.Method(typeof(MainTabWindow_Animals), nameof(MainTabWindow_Animals.DoWindowContents)),
                    postfix: new HarmonyMethod(typeof(Trial), nameof(OnAnimalPaint)) { priority = Priority.Last });
                Find.MainTabsRoot.SetCurrentTab(DefDatabase<MainButtonDef>.GetNamed("Animals"), false);
                openAnimals = Find.WindowStack.WindowOfType<MainTabWindow_Animals>() ??
                    throw new InvalidOperationException("animals tab did not open");
            }
            table = (PawnTable)AccessTools.Field(typeof(MainTabWindow_PawnTable), "table").GetValue(openAnimals)!;
            liveTable ??= table;
            if (!Find.WindowStack.Windows.Contains(openAnimals) || table != liveTable)
            {
                Log($"ANIMAL_WINDOW_CHANGED open={Find.WindowStack.Windows.Contains(openAnimals)} replaced={table != liveTable}");
                throw new InvalidOperationException("animals tab closed or replaced mid-test");
            }
            return ((List<Pawn>)AccessTools.Field(typeof(PawnTable), "cachedPawns").GetValue(table)!).ToArray();
        }
        table = (PawnTable)AccessTools.Method(typeof(MainTabWindow_PawnTable), "CreateTable")
            .Invoke(new MainTabWindow_Animals(), null)!;
        AccessTools.Method(typeof(PawnTable), "RecachePawns").Invoke(table, null);
        return ((List<Pawn>)AccessTools.Field(typeof(PawnTable), "cachedPawns").GetValue(table)!).ToArray();
    }

    private static Pawn AnimalSpawn(Map map, string kind, string name, bool owned, float age, bool numerical = false)
    {
        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(DefDatabase<PawnKindDef>.GetNamed(kind),
            owned ? Faction.OfPlayer : null, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true,
            canGeneratePawnRelations: false, fixedBiologicalAge: age));
        var cell = GenRadial.RadialCellsAround(opsColonist!.Position, 32, false).First(c => c.InBounds(map) &&
            c.Standable(map) && !c.Fogged(map) && c.GetFirstPawn(map) == null && c.GetEdifice(map) == null);
        GenSpawn.Spawn(p, cell, map);
        p.Name = new NameSingle(name, numerical);
        return p;
    }

    private static void PrepareAnimalTable(Map map)
    {
        probeHusky = AnimalSpawn(map, "Husky", "茜茜", true, 4);
        probeHusky.training.Train(TrainableDefOf.Obedience, opsColonist!, complete: true);
        probeHusky.training.SetWantedRecursive(HaulSkill, false);
        opsColonist!.relations.AddDirectRelation(PawnRelationDefOf.Bond, probeHusky);
        probeHusky.playerSettings.Master = opsColonist;
        probeHusky.playerSettings.followDrafted = true;
        probeHusky.playerSettings.followFieldwork = false;
        probeHusky.playerSettings.medCare = MedicalCareCategory.HerbalOrWorse;
        probeHusky.playerSettings.AreaRestrictionInPawnCurrentMap = map.areaManager.Home;
        for (int i = 0; i < initialCrows.Length; i++)
            initialCrows[i] = AnimalSpawn(map, "Crow", $"乌鸦 {i + 1}", true, i == 0 ? 3 : .25f, numerical: true);
        File.WriteAllLines(OpsFile("animal-order-ids"), initialCrows.Take(2).Select(p => p.thingIDNumber.ToString()));
        probeWild = AnimalSpawn(map, "Crow", "待驯乌鸦", false, 2);
        PrepareAnimalTrader(map);
        PrepareHeldAnimal(map);
        AnimalRefresh.Prepare(map);
        ThemedAnimals.PrepareHandler(map);
        File.WriteAllText(OpsFile("animal-dog"), probeHusky.thingIDNumber.ToString());
        File.WriteAllText(OpsFile("animal-crow"), initialCrows[0].thingIDNumber.ToString());
        File.WriteAllText(OpsFile("animal-market"), forSale.thingIDNumber.ToString());
        SaveAnimalRows(map);
    }

    private static void PrepareAnimalTrader(Map map)
    {
        var faction = Find.FactionManager.AllFactionsListForReading.First(f => f != Faction.OfPlayer &&
            f.def.humanlikeFaction && !f.def.hidden && !f.HostileTo(Faction.OfPlayer));
        animalTrader = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed("Town_Trader"), faction);
        GenSpawn.Spawn(animalTrader, CellFinder.RandomClosewalkCellNear(opsColonist!.Position, map, 4), map);
        forSale = AnimalSpawn(map, "Crow", "商队乌鸦", false, 3);
        forSale.SetFaction(faction);
        animalTrader.trader ??= new Pawn_TraderTracker(animalTrader);
        animalTrader.trader.traderKind = DefDatabase<TraderKindDef>.AllDefs.First(k =>
            !k.orbital && k.tradeCurrency == TradeCurrency.Silver && k.WillTrade(forSale.def));
        LordMaker.MakeNewLord(faction, new LordJob_TradeWithColony(faction, animalTrader.Position),
            map, new[] { animalTrader, forSale });
        animalTrader.mindState.wantsToTradeWithColony = true;
        if (!animalTrader.trader.CanTradeNow || !animalTrader.trader.Goods.Contains(forSale))
            throw new InvalidDataException("animal missing from trader caravan");
    }

    private static void BuyCrow(Map map)
    {
        var buyer = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Downed &&
            !p.WorkTagIsDisabled(WorkTags.Social) && p.health.capacities.GetLevel(PawnCapacityDefOf.Talking) >= .95f) ?? opsColonist!;
        TradeSession.SetupWith(animalTrader, buyer, false);
        try
        {
            var deal = TradeSession.deal;
            var money = ThingMaker.MakeThing(ThingDefOf.Silver);
            money.stackCount = 450;
            GenSpawn.Spawn(money, buyer.Position, map);
            deal.CurrencyTradeable.AddThing(money, Transactor.Colony);
            int before = Silver(map);
            var line = deal.AllTradeables.OfType<Tradeable_Pawn>().Single(t => t.thingsTrader.Contains(forSale));
            line.AdjustTo(1);
            deal.UpdateCurrencyCount();
            int payment = -deal.CurrencyTradeable.CountToTransfer;
            if (payment <= 0 || !deal.TryExecute(out bool traded) || !traded || before - Silver(map) != payment ||
                !forSale.IsColonyAnimal || forSale.GetLord() != null || animalTrader.trader.Goods.Contains(forSale))
                throw new InvalidDataException($"animal trade failed price={payment} actual={before - Silver(map)}");
            Log($"ANIMAL_TRADE_SETTLED id={forSale.thingIDNumber} price={payment} silver={before}->{Silver(map)}");
        }
        finally { TradeSession.Close(); }
    }

    private static int AnimalId(Pawn p) => owner ? p.thingIDNumber : Viewer.TryGetRemoteId(p, out var id) ? id : -1;

    private static string AnimalLine(Pawn p)
    {
        var master = p.playerSettings?.Master == null ? "" : TrainableUtility.MasterString(p);
        return $"{AnimalId(p)}:{p.def.defName}:{p.Name?.ToStringShort}:{p.Name?.Numerical}:{p.gender}:{p.ageTracker.AgeBiologicalYears}:{master}";
    }

    // Ask the native sorter how the displayed rows should be ordered. Feed
    // it the already painted order so genuinely equal keys may stay tied.
    private static bool AnimalOrderMatches(PawnTable table, Pawn[] rows)
    {
        var sorted = (IEnumerable<Pawn>)AccessTools.Method(table.GetType(), "LabelSortFunction")
            .Invoke(table, [rows])!;
        return rows.SequenceEqual(sorted);
    }

    private static void SaveAnimalRows(Map map)
    {
        var rows = AnimalRows(map, out _);
        if (!rows.Contains(probeHusky) || initialCrows.Any(bird => !rows.Contains(bird)) ||
            rows.Distinct().Count() != rows.Length ||
            rows.Contains(probeWild) != (animalStep == 1) || rows.Contains(probeNew) != (animalStep == 1) ||
            rows.Contains(forSale) != (animalStep == 3))
            throw new InvalidDataException("unexpected host animals tab");
        // Held pets have their own read-only section until they land.
        var lines = rows.Where(p => p.Spawned).Select(AnimalLine).Order().ToArray();
        File.WriteAllLines(OpsFile("animal-rows" + animalStep), lines);
        Log($"ANIMAL_HOST step={animalStep} rows={lines.Length} {string.Join(",", lines)} " + AnimalDetails(probeHusky, opsColonist));
    }

    private static string AnimalDetails(Pawn? dog, Pawn? trainer) =>
        $"master={dog?.playerSettings?.Master?.LabelShort} trainer={trainer?.LabelShort} " +
        $"bond={(dog != null && trainer?.relations?.DirectRelationExists(PawnRelationDefOf.Bond, dog) == true)} " +
        $"reverse={(trainer != null && dog?.relations?.DirectRelationExists(PawnRelationDefOf.Bond, trainer) == true)} " +
        $"learned={dog?.training?.HasLearned(TrainableDefOf.Obedience)} haul={dog?.training?.GetWanted(HaulSkill)} " +
        $"drafted={dog?.playerSettings?.followDrafted} field={dog?.playerSettings?.followFieldwork} " +
        $"area={dog?.playerSettings?.AreaRestrictionInPawnCurrentMap?.Label}";

    private static bool AnimalOrders(Map map, bool enabled)
    {
        var one = owner ? initialCrows[0] : OpsResolve(animalSlaughterId) as Pawn;
        var two = owner ? initialCrows[1] : OpsResolve(animalReleaseId) as Pawn;
        bool Has(Pawn p, DesignationDef def) => map.designationManager.DesignationOn(p, def) != null;
        return one?.Map == map && two?.Map == map &&
            Has(one, DesignationDefOf.Slaughter) == enabled && !Has(one, DesignationDefOf.ReleaseAnimalToWild) &&
            Has(two, DesignationDefOf.ReleaseAnimalToWild) == enabled && !Has(two, DesignationDefOf.Slaughter);
    }

    private static int animalSlaughterId, animalReleaseId;

    private static bool AnimalState(Pawn dog, Pawn trainer, int step)
    {
        var expected = step == 1 ? null : trainer;
        return dog.playerSettings != null && dog.playerSettings.Master == expected && ThemedAnimals.HandlerMatches(dog, step) &&
            dog.playerSettings.medCare == (step == 1 ? MedicalCareCategory.Best : MedicalCareCategory.HerbalOrWorse) &&
            AnimalOrders(dog.Map, step == 1) &&
            dog.playerSettings.followDrafted == (step != 1) && dog.playerSettings.followFieldwork == (step == 1) &&
            trainer.relations?.DirectRelationExists(PawnRelationDefOf.Bond, dog) == true &&
            dog.relations?.DirectRelationExists(PawnRelationDefOf.Bond, trainer) == true &&
            dog.training?.HasLearned(TrainableDefOf.Obedience) == true && dog.training.GetWanted(HaulSkill) == (step == 1) &&
            dog.playerSettings.AreaRestrictionInPawnCurrentMap == (step == 1 ? null : dog.Map.areaManager.Home);
    }

    private static void TickAnimalHost(Map map)
    {
        if (animalStep >= 3)
        {
            AnimalRefresh.Host(map);
            AnimalContinuity.Host(map);
            return;
        }
        if (!OpsSeen("animal-change" + animalStep)) return;
        if (!AnimalState(probeHusky, opsColonist!, animalStep + 1))
        {
            if (Now >= animalReport)
            {
                animalReport = Now + 1800;
                Log($"ANIMAL_HOST_WAIT step={animalStep + 1} " + AnimalDetails(probeHusky, opsColonist));
            }
            return;
        }
        if (++animalStep == 1)
        {
            ReleaseHeldAnimal(map);
            probeWild.SetFaction(Faction.OfPlayer);
            probeWild.Name = new NameSingle("驯服乌鸦");
            probeNew = AnimalSpawn(map, "Crow", "新入群乌鸦", true, 2);
            File.WriteAllLines(OpsFile("animal-release"), [probeWild.thingIDNumber.ToString(), probeNew.thingIDNumber.ToString()]);
        }
        else if (animalStep == 2)
        {
            probeWild.SetFaction(null);
            probeNew.Name = null;
            probeNew.SetFaction(null);
            if (probeWild.Name == null || probeNew.Name != null)
                throw new InvalidDataException("expected one named and one unnamed wild bird");
        }
        else BuyCrow(map);
        SaveAnimalRows(map);
        OpsMark("animal-host" + animalStep);
    }

    private static bool ReleasedBoth(Map map, out string details)
    {
        var pair = File.ReadAllLines(OpsFile("animal-release")).Select(id => OpsResolve(int.Parse(id)) as Pawn).ToArray();
        details = string.Join(",", pair.Select(p => p == null ? "missing" :
            $"{AnimalId(p)}:{p.Name?.ToStringShort ?? "<null>"}:{p.Faction?.def.defName ?? "wild"}:{p.Spawned}"));
        return pair.Length == 2 && pair.All(p => p != null && p.Spawned && p.Map == map && p.Faction == null) &&
            pair[0]!.Name?.ToStringShort == "驯服乌鸦" && pair[1]!.Name == null;
    }

    private static void ChooseMaster(Pawn dog, Pawn? master)
    {
        var choices = ((IEnumerable<Widgets.DropdownMenuElement<Pawn>>)AccessTools.Method(
            typeof(TrainableUtility), "MasterSelectButton_GenerateMenu").Invoke(null, [dog])!).ToArray();
        if (choices.Any(c => c.payload != null && (c.payload.Map != dog.Map || AnimalId(c.payload) <= 0)))
            throw new InvalidDataException("master menu lists an unrelated colonist");
        var pick = choices.Single(c => c.payload == master);
        if (pick.option.action == null) throw new InvalidDataException("no enabled master option");
        pick.option.action();
    }

    private static void AnimalChange(PawnTable table, Pawn dog, Pawn? master)
    {
        if (ThemedAnimals.Enabled) ThemedAnimals.Change(dog, master);
        else ChooseMaster(dog, master);
        ChangeAnimalColumn(table, dog, "FollowDrafted", master != null);
        ChangeAnimalColumn(table, dog, "FollowFieldwork", master == null);
        dog.playerSettings.medCare = master == null ? MedicalCareCategory.Best : MedicalCareCategory.HerbalOrWorse;
        ChangeAnimalColumn(table, (Pawn)OpsResolve(animalSlaughterId)!, "Slaughter", master == null);
        ChangeAnimalColumn(table, (Pawn)OpsResolve(animalReleaseId)!, "ReleaseAnimalToWild", master == null);
        if (!AnimalOrders(dog.Map, master != null))
            throw new InvalidDataException("animal designation changed locally without host acknowledgement");
        dog.training.SetWantedRecursive(HaulSkill, master == null);
        AccessTools.Method(WorkType("ReplicaZoneSync"), "SendAssignment")
            .Invoke(null, [dog, master == null ? null : dog.Map.areaManager.Home]);

    }

    private static void ChangeAnimalColumn(PawnTable table, Pawn pawn, string column, bool enabled)
    {
        var worker = DefDatabase<PawnColumnDef>.GetNamed(column).Worker;
        if (!paintedColumns.Contains(column) || !worker.VisibleCurrently ||
            !(bool)AccessTools.Method(worker.GetType(), "HasCheckbox").Invoke(worker, [pawn])!)
            throw new InvalidDataException("missing animal column " + column);
        AccessTools.Method(worker.GetType(), "SetValue").Invoke(worker, [pawn, enabled, table]);
    }

    // Keep the roster fixed for these steps. A new spawn, removal or reopened
    // window would mask stale sorting and stale training-dependent columns.
    private static class AnimalRefresh
    {
        private static int phase;
        private static readonly Dictionary<string, int> skills = new();
        private static readonly List<(Pawn Pet, Pawn_TrainingTracker Training, Pawn? Master)> saved = [];
        internal static bool Started => phase != 0;

        internal static void Prepare(Map map)
        {
            if (ModsConfig.OdysseyActive)
            {
                Add("Dig", "Megavole", "Megasloth");
                Add("Forage", "Pig", "WildBoar");
            }
            File.WriteAllLines(OpsFile("animal-skills"), skills.Select(pair => $"{pair.Key} {pair.Value}"));
            void Add(string name, params string[] candidates)
            {
                var td = DefDatabase<TrainableDef>.GetNamedSilentFail(name);
                if (td == null || DefDatabase<PawnColumnDef>.GetNamedSilentFail("Animal" + name) == null)
                {
                    Log($"ANIMAL_SPECIAL_SKIPPED skill={name} reason=missing-def");
                    return;
                }
                var kind = candidates.Select(k => DefDatabase<PawnKindDef>.GetNamedSilentFail(k)).FirstOrDefault(k =>
                    k?.race.race.specialTrainables?.Contains(td) == true &&
                    Pawn_TrainingTracker.CanAssignToTrain(td, k.race, out bool visible).Accepted && visible);
                if (kind == null)
                {
                    Log($"ANIMAL_SPECIAL_SKIPPED skill={name} reason=no-eligible-species");
                    return;
                }
                var p = AnimalSpawn(map, kind.defName, "训练-" + name, true, 3);
                if (!p.training.CanAssignToTrain(td, out bool visible).Accepted || !visible)
                    throw new InvalidDataException("invalid training fixture " + name);
                skills.Add(name, p.thingIDNumber);
                Log($"ANIMAL_SPECIAL pet={p.def.defName} skill={name} id={p.thingIDNumber}");
            }
        }

        private static bool Value(Pawn p, string name) =>
            name == "Dig" ? p.playerSettings.animalDig : p.playerSettings.animalForage;

        internal static void Host(Map map)
        {
            int next = phase + 1;
            if (next > 5 || !OpsSeen("animal-refresh" + next)) return;
            Pawn Pet(int id) => map.mapPawns.SpawnedColonyAnimals.Single(p => p.thingIDNumber == id);
            if (next == 1)
            {
                // Move the last numbered crow ahead of the other two by name alone.
                initialCrows[2].Name = new NameSingle("青羽");
            }
            else if (next == 2)
            {
                initialCrows[0].ageTracker.AgeBiologicalTicks = 2L * GenDate.TicksPerYear - 10;
                // A quicktest can already have trained pets. Temporarily park
                // the trackers of these disposable host animals, then restore.
                foreach (var pet in map.mapPawns.SpawnedColonyAnimals.ToArray())
                {
                    if (pet.training == null || pet.playerSettings == null) continue;
                    saved.Add((pet, pet.training, pet.playerSettings.Master));
                    pet.playerSettings.Master = null;
                    pet.training = new Pawn_TrainingTracker(pet);
                    pet.training.Train(TrainableDefOf.Tameness, null, complete: true);
                }
            }
            else if (next == 3)
            {
                // Cross a birthday with a change much smaller than the old
                // 2,500-tick threshold. The game is paused throughout.
                initialCrows[0].ageTracker.AgeBiologicalTicks = 2L * GenDate.TicksPerYear + 10;
                foreach (var entry in saved)
                {
                    if (entry.Pet == probeHusky)
                        entry.Pet.training.Train(TrainableDefOf.Obedience, opsColonist!, complete: true);
                    else entry.Pet.training = entry.Training;
                    entry.Pet.playerSettings.Master = entry.Master;
                }
                foreach (var (name, id) in skills)
                {
                    var p = Pet(id);
                    p.training.Train(DefDatabase<TrainableDef>.GetNamed(name), opsColonist!, complete: true);
                    if (name == "Dig") p.playerSettings.animalDig = false;
                    else p.playerSettings.animalForage = false;
                }
            }
            else if (skills.Any(kv => Value(Pet(kv.Value), kv.Key) != (next == 4))) return;
            phase = next;
            var rows = AnimalRows(map, out _).Where(p => p.Spawned).Select(AnimalLine).Order();
            File.WriteAllLines(OpsFile("animal-refresh-rows" + phase), rows);
            OpsMark("animal-refresh-ready" + phase);
        }

        internal static void Next()
        {
            if (phase == 0)
                foreach (var line in File.ReadAllLines(OpsFile("animal-skills")))
                {
                    var pair = line.Split(' ');
                    skills.Add(pair[0], int.Parse(pair[1]));
                }
            lastAnimalPaints = animalPaints;
            animalStart = Now;
            OpsMark("animal-refresh" + ++phase);
        }

        internal static bool Guest(PawnTable table, Pawn[] rows, string[] lines, bool painted, bool sorted)
        {
            bool ready = OpsSeen("animal-refresh-ready" + phase);
            bool columns = paintedColumns.Contains("FollowDrafted") == (phase != 2) &&
                           paintedColumns.Contains("FollowFieldwork") == (phase != 2);
            bool learned = rows.Any(p => p.training?.HasLearned(TrainableDefOf.Obedience) == true) == (phase != 2);
            foreach (var (name, id) in skills)
            {
                // A pre-existing quicktest animal can already know this skill
                // during the rename-only phase. Phase 2 resets every tracker.
                if (phase == 1) break;
                if (OpsResolve(id) is not Pawn p) { learned = false; break; }
                bool trained = phase >= 3;
                columns &= paintedColumns.Contains("Animal" + name) == trained;
                learned &= p.training?.HasLearned(DefDatabase<TrainableDef>.GetNamed(name)) == trained &&
                           (!trained || Value(p, name) == (phase == 4));
            }
            if (!ready || !painted || !sorted || !columns || !learned ||
                !lines.Order().SequenceEqual(File.ReadAllLines(OpsFile("animal-refresh-rows" + phase))))
            {
                if (Now >= animalReport)
                {
                    animalReport = Now + 1800;
                    Log($"ANIMAL_REFRESH_WAIT phase={phase} ready={ready} paint={animalPaints} sorted={sorted} " +
                        $"learned={learned} visible={string.Join(",", paintedColumns)} rows={string.Join(",", lines)}");
                }
                if (Now - animalStart > 9500) Finish($"animal refresh mismatch phase={phase}");
                return false;
            }
            if (phase == 1) Log("ANIMAL_RENAME_SORT " + string.Join(",", rows.Select(p => p.Name?.ToStringShort)));
            if (phase == 2) Log("ANIMAL_TRAINING_HIDDEN");
            if (phase == 3) Log("ANIMAL_TRAINING_COLUMNS " + string.Join(",", paintedColumns));
            if (phase is 2 or 3)
            {
                int crowId = int.Parse(File.ReadAllText(OpsFile("animal-crow")));
                var crow = rows.Single(p => AnimalId(p) == crowId);
                if (crow.ageTracker.AgeBiologicalYears != phase - 1)
                    throw new InvalidDataException("animal birthday failed to refresh");
                Log($"ANIMAL_BIRTHDAY age={crow.ageTracker.AgeBiologicalYears} ticks={crow.ageTracker.AgeBiologicalTicks}");
            }
            if (phase is 3 or 4)
                foreach (var (name, id) in skills)
                {
                    var pet = (Pawn)OpsResolve(id)!;
                    ChangeAnimalColumn(table, pet, "Animal" + name, phase == 3);
                    if (Value(pet, name) == (phase == 3))
                        throw new InvalidDataException("animal setting applied before host confirmation " + name);
                    Log($"ANIMAL_WORK_SENT skill={name} enabled={phase == 3} awaiting-host");
                }
            if (phase < 3 || phase < 5 && skills.Count > 0) { Next(); return false; }
            Log((skills.Count > 0 ? "ANIMAL_ODYSSEY_ROUNDTRIP " : "ANIMAL_ODYSSEY_UNAVAILABLE ") +
                string.Join(",", skills.Keys));
            AnimalContinuity.Begin(rows);
            return false;
        }
    }

    // A missing MapPawns registration is different from the destroyed mirror
    // above. The registry repair must keep the same live pawn and its settings.
    // Then take a second bonded trainer away and back via a real caravan.
    private static class AnimalContinuity
    {
        private static int stage, dogId, handlerId;
        private static Pawn pet = null!, handler = null!;
        private static Caravan caravan = null!;
        private static string? paintedLink;
        internal static bool Started => stage != 0;

        private static string Link(Pawn animal)
        {
            var bond = (PawnColumnWorker_Bond)DefDatabase<PawnColumnDef>.GetNamed("Bond").Worker;
            var master = DefDatabase<PawnColumnDef>.GetNamed("Master").Worker;
            object? Sort(string method) => AccessTools.Method(typeof(PawnColumnWorker_Master), method).Invoke(master, [animal]);
            return $"{TrainableUtility.MasterString(animal)}|{bond.GetCompareValueFor(animal)}|" +
                   $"{Sort("GetValueToCompare1")}|{Sort("GetValueToCompare2")}|" +
                   TrainableUtility.GetIconTooltipText(animal).Replace("\n", " ");
        }

        internal static void Observe(Pawn[] rows)
        {
            if (stage < 2) return;
            var p = rows.FirstOrDefault(row => AnimalId(row) == dogId);
            paintedLink = p == null ? null : Link(p);
        }

        internal static void Begin(Pawn[] rows)
        {
            dogId = int.Parse(File.ReadAllText(OpsFile("animal-dog")));
            pet = rows.Single(p => AnimalId(p) == dogId);
            var registry = pet.Map.mapPawns;
            registry.DeRegisterPawn(pet);
            if (!pet.Spawned || OpsResolve(dogId) != pet || registry.AllPawnsSpawned.Contains(pet) ||
                registry.SpawnedPawnsInFaction(Faction.OfPlayer).Contains(pet) || registry.ColonyAnimals.Contains(pet))
                throw new InvalidDataException("failed to isolate animal registry loss");
            Log($"ANIMAL_REGISTRY_DROPPED id={dogId}");
            Next();
        }

        private static void Next()
        {
            lastAnimalPaints = animalPaints;
            animalStart = Now;
            paintedLink = null;
            if (++stage > 1) OpsMark("animal-travel" + stage);
        }

        internal static void Host(Map map)
        {
            int next = Math.Max(2, stage + 1);
            if (next > 6 || !OpsSeen("animal-travel" + next)) return;
            switch (next)
            {
                case 2:
                    handler = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist,
                        Faction.OfPlayer, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true,
                        forceNoGear: true, canGeneratePawnRelations: false));
                    GenSpawn.Spawn(handler, CellFinder.RandomClosewalkCellNear(opsColonist!.Position, map, 4), map);
                    pet = AnimalSpawn(map, "Husky", "云朵", true, 4);
                    pet.training.Train(TrainableDefOf.Obedience, handler, complete: true);
                    handler.relations.AddDirectRelation(PawnRelationDefOf.Bond, pet);
                    pet.playerSettings.Master = handler;
                    File.WriteAllLines(OpsFile("animal-travel-ids"),
                        [pet.thingIDNumber.ToString(), handler.thingIDNumber.ToString()]);
                    break;
                case 3:
                    handler.DeSpawn();
                    caravan = CaravanMaker.MakeCaravan([handler], Faction.OfPlayer, map.Tile, addToWorldPawnsIfNotAlready: true);
                    if (handler.Spawned || !caravan.ContainsPawn(handler))
                        throw new InvalidDataException("trainer not in caravan");
                    pet.playerSettings.Master = handler;
                    break;
                case 4:
                    if (pet.playerSettings.Master != null) return;
                    break;
                case 5:
                    CaravanEnterMapUtility.Enter(caravan, map, _ => CellFinder.RandomClosewalkCellNear(pet.Position, map, 4));
                    break;
                case 6:
                    if (pet.playerSettings.Master != handler) return;
                    break;
            }
            if (handler.Spawned != (next is not (3 or 4)) ||
                pet.playerSettings.Master != (next is 4 or 5 ? null : handler) ||
                !handler.relations.DirectRelationExists(PawnRelationDefOf.Bond, pet))
                throw new InvalidDataException("invalid host trainer state " + next);
            stage = next;
            string expected = Link(pet);
            Log($"ANIMAL_TRAVEL_HOST stage={stage} trainer={handler.thingIDNumber} {expected}");
            File.WriteAllText(OpsFile("animal-link" + stage), expected);
            OpsMark("animal-travel-ready" + stage);
        }

        internal static bool Guest(Map map, Pawn[] rows, bool painted, bool sorted)
        {
            if (Now - animalStart > (stage == 1 ? 6000 : 10000))
            {
                Finish($"animal continuity mismatch stage={stage} painted={paintedLink}");
                return false;
            }
            if (!painted || !sorted) return false;
            if (stage == 1)
            {
                var registry = map.mapPawns;
                if (!pet.Spawned || OpsResolve(dogId) != pet || !rows.Contains(pet) ||
                    rows.Count(p => AnimalId(p) == dogId) != 1 ||
                    registry.AllPawnsSpawned.Count(p => p == pet) != 1 ||
                    registry.SpawnedPawnsInFaction(Faction.OfPlayer).Count(p => p == pet) != 1 ||
                    registry.ColonyAnimals.Count(p => p == pet) != 1 ||
                    pet.playerSettings.Master != OpsResolve(opsColonistId)) return false;
                Log($"ANIMAL_REGISTRY_RECOVERED id={dogId} elapsed={Now - animalStart}ms");
                Next();
                return false;
            }
            if (!OpsSeen("animal-travel-ready" + stage)) return false;
            if (stage == 2 && handlerId == 0)
            {
                var ids = File.ReadAllLines(OpsFile("animal-travel-ids"));
                dogId = int.Parse(ids[0]);
                handlerId = int.Parse(ids[1]);
                return false;
            }
            string expected = File.ReadAllText(OpsFile("animal-link" + stage));
            var trainer = OpsResolve(handlerId) as Pawn;
            bool away = stage is 3 or 4;
            if (OpsResolve(dogId) is not Pawn animal || !rows.Contains(animal) ||
                (away ? trainer != null : trainer?.Map != map) ||
                animal.playerSettings?.Master != (stage is 2 or 6 ? trainer : null) ||
                Link(animal) != expected || paintedLink != expected)
            {
                if (Now >= animalReport)
                {
                    Log($"ANIMAL_TRAVEL_WAIT stage={stage} trainer={trainer?.LabelShort} expected={expected} actual={paintedLink}");
                    animalReport = Now + 1800;
                }
                return false;
            }
            Log($"ANIMAL_TRAVEL_MATCH stage={stage} away={away} {expected}");
            if (stage == 3) ChooseMaster(animal, null);
            if (stage == 5) ChooseMaster(animal, trainer);
            if (stage < 6) { Next(); return false; }
            Log("ANIMAL_TRAVEL_ROUNDTRIP");
            Log($"ANIMAL_TABLE_LIVE repaints={animalPaints}");
            Find.MainTabsRoot.EscapeCurrentTab(false);
            openAnimals = null;
            liveTable = null;
            Log("ANIMAL_TAB_ROUNDTRIP");
            return true;
        }
    }

    // Verify the animal table from the guest's view.
    private static bool TickAnimalGuest(Map map)
    {
        if (Now < animalPoll) return false;
        animalPoll = Now + 120;
        if (animalStart == 0) animalStart = Now;
        var rows = AnimalRows(map, out var table);
        var lines = rows.Select(AnimalLine).ToArray();
        bool sorted = AnimalOrderMatches(table, rows);
        bool painted = animalPaints > lastAnimalPaints && rows.SequenceEqual(paintedAnimals) && lines.SequenceEqual(paintedLines);
        if (AnimalContinuity.Started) return AnimalContinuity.Guest(map, rows, painted, sorted);
        if (AnimalRefresh.Started) return AnimalRefresh.Guest(table, rows, lines, painted, sorted);
        var dog = OpsResolve(int.Parse(File.ReadAllText(OpsFile("animal-dog")))) as Pawn;
        var trainer = OpsResolve(opsColonistId) as Pawn;
        int stockId = int.Parse(File.ReadAllText(OpsFile("animal-market")));
        if (animalSlaughterId == 0)
        {
            var ids = File.ReadAllLines(OpsFile("animal-order-ids"));
            animalSlaughterId = int.Parse(ids[0]);
            animalReleaseId = int.Parse(ids[1]);
        }
        var stock = OpsResolve(stockId) as Pawn;
        bool ready = animalStep == 0 || OpsSeen("animal-host" + animalStep);
        string release = "";
        bool released = animalStep < 2 || ready && ReleasedBoth(map, out release);
        if (dropped != null && Now - animalStart > 6000)
        {
            Finish("lost purchased animal did not recover within 6s");
            return false;
        }
        if (!ready || trainer == null || dog == null || !CheckHeldAnimal(map, animalStep) ||
            stock == null || !stock.Spawned || stock.Map != map || stock.IsColonyAnimal != (animalStep == 3) ||
            !released || !painted || !sorted ||
            !lines.Order().SequenceEqual(File.ReadAllLines(OpsFile("animal-rows" + animalStep))) ||
            !AnimalState(dog, trainer, animalStep))
        {
            if (Now >= animalReport)
            {
                animalReport = Now + 1800;
                Log($"ANIMAL_WAIT step={animalStep} ready={ready} stock={stock?.IsColonyAnimal} rows={string.Join(",", lines)} " +
                    $"registry={map.mapPawns.ColonyAnimals.Count} painted={animalPaints} sorted={sorted} released={release} " + AnimalDetails(dog, trainer));
            }
            if (Now - animalStart > 13000) Finish($"animals tab mismatch step={animalStep}");
            return false;
        }
        if (dropped != null)
        {
            if (dropped == stock || rows.Contains(dropped) || !rows.Contains(stock))
                throw new InvalidDataException("stale animal row after recovery");
            Log($"ANIMAL_MIRROR_RECOVERED id={stockId} elapsed={Now - animalStart}ms");
            AnimalRefresh.Next();
            return false;
        }
        lastAnimalPaints = animalPaints;
        Log($"ANIMAL_TAB_MATCH step={animalStep} rows={lines.Length} painted={animalPaints} {string.Join(",", lines)} " + AnimalDetails(dog, trainer));
        if (animalStep == 3)
        {
            Log($"ANIMAL_TRADE_RECEIVED id={stockId}");
            // Simulate an erroneous despawn only on the viewing client. No
            // further host edits, reconnect, manual refresh or local respawn.
            dropped = stock;
            AccessTools.Method(typeof(Viewer), "ApplyDeltaEvent").Invoke(null, [map, new MapDeltaEvent
                { Kind = MapDeltaEventKind.PawnDespawned, ThingId = stockId }]);
            if (stock.Spawned || OpsResolve(stockId) != null || map.mapPawns.ColonyAnimals.Contains(stock))
                throw new InvalidDataException("failed to remove projected animal");
            animalStart = Now;
            Log($"ANIMAL_MIRROR_DROPPED id={stockId}");
            return false;
        }
        if (animalStep is 1 or 2) Log($"ANIMAL_ORDERS care={dog.playerSettings.medCare} slaughter={animalStep == 1} release={animalStep == 1}");
        if (ThemedAnimals.Enabled && animalStep == 2) Log("ANIMAL_THEME_HANDLER_ROUNDTRIP");
        if (animalStep == 2) Log("ANIMAL_RELEASE_BOTH " + release);
        else AnimalChange(table, dog, animalStep == 0 ? null : trainer);
        OpsMark("animal-change" + animalStep++);
        animalStart = Now;
        return false;
    }
}
