using HarmonyLib;
using RimSphere.Client;
using System.Xml.Linq;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Client = RimSphere.Client.RimSphereRuntime;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static int homeStep, homeTick;
    private const string LocalHomeCopy = "RSL-HomeCheck";
    private static bool reloadingHome;
    private static string expectedGuid = "";
    private static int expectedHomeTile;
    private static int expectedSecondTile, secondGold;
    private static int[] expectedPeople = [];
    private static Pawn[] temporary = [];
    private static int testMedicineOwner = -1;

    private static System.Collections.IDictionary? StockSettings()
    {
        var type = AccessTools.TypeByName("SmartMedicine.SmartMedicineGameComp");
        return type == null ? null :
            (System.Collections.IDictionary)AccessTools.Method(type, "Settings").Invoke(null, null)!;
    }

    private static void SeedMedicine(Pawn local, Pawn copy)
    {
        if (StockSettings() is not { } settings) return;
        testMedicineOwner = local.thingIDNumber;
        foreach (var pawn in new[] { local, copy })
        {
            var wrapper = Activator.CreateInstance(settings.GetType().GetGenericArguments()[1])!;
            var table = (Dictionary<ThingDef, int>)AccessTools.Property(wrapper.GetType(), "Dictionary").GetValue(wrapper)!;
            table[ThingDefOf.MedicineIndustrial] = pawn == local ? 7 : 3;
            settings[pawn] = wrapper;
        }
    }

    private static void CheckMedicineSave(XElement game)
    {
        if (testMedicineOwner < 0) return;
        var table = game.Element("components")!.Elements("li").Single(x =>
            (string?)x.Attribute("Class") == "SmartMedicine.SmartMedicineGameComp").Element("dict")!;
        var keys = table.Element("keys")!.Elements().Select(x => x.Value).ToArray();
        var local = originalHome!.mapPawns.FreeColonistsSpawned.Single(p => p.thingIDNumber == testMedicineOwner);
        if (!keys.Contains("Thing_" + local.ThingID) || temporary.Any(p => keys.Contains("Thing_" + p.ThingID)) ||
            !StockSettings()!.Contains(temporary[0]))
            throw new InvalidDataException("medical settings leaked a projection or lost a live entry");
        Log($"OPS_MEDICINE_ISOLATED kept={keys.Length}");
    }

    private static void VerifyMedicineReload(Map home)
    {
        if (testMedicineOwner < 0) return;
        var local = home.mapPawns.FreeColonistsSpawned.Single(p => p.thingIDNumber == testMedicineOwner);
        var wrapper = StockSettings()![local]!;
        var table = (Dictionary<ThingDef, int>)AccessTools.Property(wrapper.GetType(), "Dictionary").GetValue(wrapper)!;
        if (table[ThingDefOf.MedicineIndustrial] != 7) throw new InvalidDataException("missing stock-up setting");
        Log("OPS_MEDICINE_RELOADED stock=7");
    }

    private static void CheckDiscardedTradePawns()
    {
        // No active view forces both the standalone catalog copies and the
        // fallback negotiator. These never reach the normal pawn spawn hook.
        var client = WorkType("ReplicaTradeClient");
        TradeLine Row(PawnKindDef kind) =>
            new(kind.race.defName, kind.defName, 0, 1, 0, 1, 100, 50, true, true, false, KindDef: kind.defName);
        var panel = new TradePanel
        {
            Rows = [Row(PawnKindDefOf.Colonist), Row(DefDatabase<PawnKindDef>.GetNamed("Muffalo"))],
            Counts = [0, 0]
        };
        var build = AccessTools.Method(client, "BuildTradeables");
        var first = ((Tradeable[])build.Invoke(null, [panel])!).Select(row => (Pawn)row.AnyThing).ToArray();
        var negotiator = (Pawn)AccessTools.Method(client, "ResolveNegotiator").Invoke(null, [panel])!;
        var next = ((Tradeable[])build.Invoke(null, [panel])!).Select(row => (Pawn)row.AnyThing).ToArray();
        if (first.Length != 2 || next.Length != 2 || first.Any(p => !p.Destroyed || Find.WorldPawns.Contains(p)) ||
            next.Any(p => p.Destroyed || p.Spawned) || negotiator.Destroyed || negotiator.Spawned)
            throw new InvalidDataException("catalog refresh leaked temporary pawns");
        var close = AccessTools.Method(client, "Clear");
        close.Invoke(null, null);
        close.Invoke(null, null);
        Pawn[] copies = [..first, ..next, negotiator];
        if (copies.Any(p => !p.Destroyed || Find.WorldPawns.Contains(p)) ||
            !originalHome!.mapPawns.FreeColonistsSpawned.Select(p => p.thingIDNumber).Order().SequenceEqual(expectedPeople))
            throw new InvalidDataException("closing trade retained a display pawn or removed a real colonist");
        temporary = [..temporary, ..copies];
        Log("OPS_TRADE_CLEANUP human=2 animal=2 negotiator=1");
    }

    private static void SaveAfterLeaving()
    {
        if (Viewer.HasActiveReplica || temporary.Any(p => Find.WorldPawns.Contains(p)))
            throw new InvalidDataException("remote pawn leaked to WorldPawns");
        var late = new PlayLogEntry_Interaction(InteractionDefOf.Chitchat, temporary[0], temporary[1], null);
        Find.PlayLog.Add(late);
        if (Find.PlayLog.AllEntries.Contains(late)) throw new InvalidDataException("removed puppet left a log");
        CheckDiscardedTradePawns();
        GameDataSaveLoader.SaveGame("RSL-AfterExit");
        var xml = File.ReadAllText(GenFilePaths.FilePathForSavedGame("RSL-AfterExit"));
        if (xml.Contains("Faction_-910") || temporary.Any(p => xml.Contains(">" + p.ThingID + "<") || xml.Contains(">Thing_" + p.ThingID + "<")))
            throw new InvalidDataException("remote faction or pawn after leaving");
        Log("OPS_AFTER_EXIT_CLEAN");
    }
    private static void CheckHomeSave()
    {
        var mirror = Find.CurrentMap;
        var home = originalHome!;
        expectedHomeTile = home.Tile.tileId;
        expectedGuid = Current.Game.GetComponent<RimSphereGameComponent>().SaveGuid;
        expectedPeople = home.mapPawns.FreeColonistsSpawned.Select(p => p.thingIDNumber).OrderBy(x => x).ToArray();
        if (mirror == home || !Viewer.IsViewingReplicaMap || expectedPeople.Length == 0 || expectedGuid.Length == 0)
            throw new InvalidOperationException("unexpected home setup");
        void LogTest(Map area, bool expected)
        {
            var people = area.mapPawns.FreeColonistsSpawned;
            var entry = new PlayLogEntry_Interaction(InteractionDefOf.Chitchat, people[0], people[1], null);
            Find.PlayLog.Add(entry);
            if (Find.PlayLog.AllEntries.Contains(entry) != expected)
                throw new InvalidDataException("wrong play log scope");
        }
        LogTest(home, true);
        LogTest(mirror, false);
        temporary = mirror.mapPawns.FreeColonistsSpawned.ToArray();
        SeedMedicine(home.mapPawns.FreeColonistsSpawned[0], temporary[0]);
        Log("OPS_HOME_LOG_ISOLATION");
        var second = AddOutpost(home);
        expectedSecondTile = second.Tile.tileId;
        var gold = ThingMaker.MakeThing(ThingDefOf.Gold);
        gold.stackCount = 21;
        GenSpawn.Spawn(gold, second.AllCells.First(c => c.Standable(second) && !c.Fogged(second)), second);
        secondGold = second.listerThings.ThingsOfDef(ThingDefOf.Gold).Sum(t => t.stackCount);
        Current.Game.CurrentMap = mirror;
        if (Find.Maps.IndexOf(second) < Find.Maps.IndexOf(mirror)) throw new InvalidDataException("unexpected map order");
        var type = typeof(Client).Assembly.GetType("RimSphere.Client.ManagedGame", true)!;
        var managed = Activator.CreateInstance(type, nonPublic: true)!;
        AccessTools.Method(type, "Capture").Invoke(managed, null);
        var pack = (Task<(byte[] Bytes, string Digest)>)AccessTools.Field(type, "_pack").GetValue(managed)!;
        var bytes = pack.GetAwaiter().GetResult().Bytes;
        using (var unpacked = new MemoryStream())
        {
            var meta = ManagedSavePacket.Inspect(bytes, unpacked);
            unpacked.Position = 0;
            var copy = XDocument.Load(unpacked).Root!.Element("game")!;
            CheckMedicineSave(copy);
            if (meta.Guid != expectedGuid || copy.Element("maps")!.Elements("li").Count() != 2 ||
                Find.CurrentMap != mirror || !Viewer.IsViewingReplicaMap)
                throw new InvalidDataException("managed save includes remote map");
            Log($"OPS_MANAGED_CAPTURE maps=2 compressed={bytes.Length}");
        }
        GameDataSaveLoader.SaveGame(LocalHomeCopy);
        var file = GenFilePaths.FilePathForSavedGame(LocalHomeCopy);
        var saved = XDocument.Load(file).Root!.Element("game")!;
        CheckMedicineSave(saved);
        if (saved.Element("maps")!.Elements("li").Count() != 2 || saved.Descendants("def").Any(x =>
                x.Value is "RimSphere_RemoteSettlement" or "RimSphere_LiveReplicaParent") ||
            !Viewer.IsViewingReplicaMap || Find.CurrentMap != mirror || !Find.Maps.Contains(home))
            throw new InvalidDataException("saved mirror or lost session");
        Log($"OPS_HOME_SAVE maps=2 bytes={new FileInfo(file).Length} viewer={Viewer.IsViewingReplicaMap}");
    }
    private static long homeWait;

    // Exercise on the independently founded guest while the real second game
    // remains connected. Server notice delivery itself has a separate socket test.
    private static bool CheckHomeSpeed()
    {
        if (Now < homeWait) return false;
        var clock = Find.TickManager;
        void Expect(bool ok, string detail)
        {
            if (ok) return;
            Log($"HOME_CLOCK_FAILED step={homeStep} reason={detail} tick={clock.TicksGame} baseline={homeTick} " +
                $"speed={clock.CurTimeSpeed} paused={clock.Paused} rate={clock.TickRateMultiplier} view={Viewer.IsViewingReplicaMap}");
            throw new InvalidOperationException(detail);
        }
        void Policy(string value) => AccessTools.Method(typeof(Client), "HandlePacket").Invoke(null,
            [new ServerNoticePacket { Code = "HOME_CLOCK", Message = value }]);
        string Warning() => (string)AccessTools.Property(WorkType("HomeClock"), "Alert").GetValue(null)!;
        switch (homeStep)
        {
            case 0:
                Expect(Viewer.IsViewingReplicaMap && !Viewer.ShouldIsolatePureCoopReplica, "expected an independent visit");
                Resume();
                clock.CurTimeSpeed = TimeSpeed.Fast;
                Expect(clock.CurTimeSpeed == TimeSpeed.Fast && clock.Paused, "default must freeze home");
                homeTick = clock.TicksGame;
                clock.DoSingleTick();
                break;
            case 1:
                Expect(clock.TicksGame == homeTick && clock.TickRateMultiplier == 0, "home advanced while frozen");
                Log($"HOME_CLOCK_PAUSE unchanged={homeTick}");
                Policy("normal");
                Expect(!clock.Paused && clock.TickRateMultiplier == 1, "one-speed cap");
                break;
            case 2:
                Expect(clock.TicksGame > homeTick && clock.CurTimeSpeed == TimeSpeed.Fast, "one-speed did not advance");
                Log($"HOME_CLOCK_NORMAL rate={clock.TickRateMultiplier} delta={clock.TicksGame - homeTick}");
                Policy("keep");
                Expect(clock.TickRateMultiplier > 1 && !clock.Paused, "keep original speed");
                homeTick = clock.TicksGame;
                break;
            case 3:
                Expect(clock.TicksGame > homeTick && clock.CurTimeSpeed == TimeSpeed.Fast, "keep did not advance");
                // Global TickList drives pawn jobs independently of MapPre/PostTick.
                // Verify real home actors still tick, and no puppet runs its own jobs.
                var scheduled = AccessTools.GetDeclaredFields(typeof(TickManager))
                    .Where(f => f.FieldType == typeof(TickList))
                    .Select(f => f.GetValue(clock)).OfType<TickList>()
                    .SelectMany(list => (List<List<Thing>>)AccessTools.Field(typeof(TickList), "thingLists").GetValue(list)!)
                    .SelectMany(bucket => bucket).OfType<Pawn>().ToList();
                int local = scheduled.Count(p => p.Map == originalHome);
                int mirror = scheduled.Count(p => Viewer.IsReplicaMap(p.Map));
                Expect(local > 0 && mirror == 0 && Find.CurrentMap.mapPawns.AllPawnsSpawned.Count > 0,
                    $"wrong pawn scheduling home={local}, replica={mirror}");
                Log($"HOME_TICK_ISOLATION home={local} replica={mirror}");
                Log($"HOME_CLOCK_KEEP rate={clock.TickRateMultiplier} delta={clock.TicksGame - homeTick}");
                Policy("pause");
                Expect(Viewer.SwitchToHomeMap() && Find.CurrentMap == originalHome &&
                    !clock.Paused && clock.CurTimeSpeed == TimeSpeed.Fast, "return did not restore selected speed");
                homeTick = clock.TicksGame;
                break;
            case 4:
                Expect(clock.TicksGame > homeTick, "home remained frozen after return");
                Log($"HOME_CLOCK_RETURN delta={clock.TicksGame - homeTick}");
                clock.CurTimeSpeed = TimeSpeed.Paused;
                Expect(Viewer.SwitchToReplicaMap(), "return to remote");
                Policy("normal");
                Expect(clock.Paused && clock.TickRateMultiplier == 0, "policy unpaused a manual pause");
                var letter = LetterMaker.MakeLetter("RSL-HomeDanger", "RSL-HomeDanger", LetterDefOf.ThreatBig);
                Find.LetterStack.ReceiveLetter(letter, playSound: false);
                Expect(Warning().Contains("RSL-HomeDanger") && Find.LetterStack.LettersListForReading.Contains(letter),
                    "missing local danger alert");
                Log("HOME_CLOCK_DANGER local letter retained");
                var map = originalHome!;
                var cell = map.AllCells.First(c => !c.Fogged(map) && c.Standable(map) && c.GetFirstThing(map, ThingDefOf.Fire) == null);
                map.areaManager.Home[cell] = true;
                GenSpawn.Spawn(ThingDefOf.Fire, cell, map);
                homeTick = clock.TicksGame;
                break;
            case 5:
                Expect(clock.TicksGame == homeTick && Warning().Contains("起火"), "home fire or manual pause");
                Expect(Viewer.SwitchToHomeMap() && clock.Paused && clock.CurTimeSpeed == TimeSpeed.Paused,
                    "return changed manual pause");
                Policy("pause");
                break;
            case 6:
                Expect(Warning().Length == 0 && Viewer.SwitchToReplicaMap(), "home warning not cleared");
                Log("HOME_CLOCK_FIRE returned and retained manual pause");
                return true;
        }
        homeStep++;
        homeWait = Now + (homeStep == 5 ? 1400 : 520);
        return false;
    }
}
