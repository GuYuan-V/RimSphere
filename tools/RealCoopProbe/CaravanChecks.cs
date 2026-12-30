using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private const string Personal = "RSL-Private", Live = "RSL-Incoming", Away = "RSL-Away";
    private static bool checkCaravan, caravanReady;
    private static bool liveCaravan, bundleStress;
    private const string RepeatedMail = "RSL-Batch";
    private static Pawn? caravanTrader;
    private static long caravanReport, caravanWait;
    private static string arrival = "";
    private static Map? beforeRefresh;
    private static bool closedAway, switchedInTrade, backInTrade;
    private static Dialog_Trade? priorTrade;
    private static long tradeOpenedAt;
    private static readonly Dictionary<Letter, long> drawnMail = new();
    private static void OnLetterDraw(Letter __instance, bool __runOriginal)
    {
        if (__runOriginal && Event.current?.type == EventType.Repaint) drawnMail[__instance] = Now;
    }

    private static IEnumerable<(Letter letter, Action open)> DisplayedLetters()
    {
        foreach (var pair in drawnMail)
        {
            if (Now - pair.Value > 600) continue;
            if (pair.Key is not BundleLetter bundle)
            {
                yield return (pair.Key, pair.Key.OpenLetter);
                continue;
            }
            // A visible bundle is only evidence for a given notification if its
            // real dropdown contains an enabled entry for that exact letter.
            var members = (List<Letter>)AccessTools.Field(typeof(BundleLetter), "bundledLetters").GetValue(bundle)!;
            var options = (List<FloatMenuOption>)AccessTools.Field(typeof(BundleLetter), "floatMenuOptions").GetValue(bundle)!;
            if (members.Count != options.Count) throw new Exception("missing bundled mail options");
            for (int i = 0; i < members.Count; ++i)
            {
                var option = options[i];
                if (option.Disabled || option.action == null) continue;
                yield return (members[i], () =>
                {
                    Log("CARAVAN_BUNDLE_OPEN " + option.Label);
                    option.action();
                });
            }
        }
    }

    private static Letter[] VisibleMail(string label) => DisplayedLetters().Select(p => p.letter)
        .Where(l => l.Label.Resolve() == label).Distinct().ToArray();

    private static Letter DeliverCaravanMail(string id)
    {
        var letter = LetterMaker.MakeLetter(id, id + "-body", LetterDefOf.NeutralEvent);
        Find.LetterStack.ReceiveLetter(letter, playSound: false);
        return letter;
    }

    private static void PrepareCaravan(Map map)
    {
        Resume();
        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        InstallMarkerProbe();
        new Harmony("rimSphere.lab.letters").Patch(AccessTools.Method(typeof(Letter), nameof(Letter.DrawButtonAt)),
            postfix: new HarmonyMethod(typeof(Trial), nameof(OnLetterDraw)));
        caravanReady = true;
        liveCaravan = File.Exists(Path.Combine(run, "live-caravan.flag"));
        bundleStress = liveCaravan || LoadedModManager.RunningModsListForReading.Count > 30;
        PrepareWeather(map);
        if (!owner)
        {
            InstallClockProbe();
            localOnly = DeliverCaravanMail(Personal);
            return;
        }
        Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + 16000);
        if (!liveCaravan) SpawnCaravan(map);
    }

    private static void SpawnCaravan(Map map)
    {
        var incident = DefDatabase<IncidentDef>.GetNamed("TraderCaravanArrival");
        var parms = StorytellerUtility.DefaultParmsNow(incident.category, map);
        parms.traderKind = DefDatabase<TraderKindDef>.GetNamed("Caravan_Outlander_BulkGoods");
        parms.faction = Find.FactionManager.AllFactionsListForReading.First(f => !f.IsPlayer &&
            f.def.caravanTraderKinds.Contains(parms.traderKind) && !f.HostileTo(Faction.OfPlayer));
        var before = Find.LetterStack.LettersListForReading.ToArray();
        if (!incident.Worker.TryExecute(parms)) throw new Exception("caravan incident failed");
        caravanTrader = map.mapPawns.AllPawnsSpawned.Single(p => p.TraderKind == parms.traderKind);
        var letter = Find.LetterStack.LettersListForReading.Except(before).Last(l => l.def == LetterDefOf.PositiveEvent);
        hostFirst = letter;
        arrival = letter.Label.Resolve();
        File.WriteAllText(FileFor("target"), letter.lookTargets.PrimaryTarget.Thing.thingIDNumber.ToString());
        caravanTrader.Position = CellFinder.RandomClosewalkCellNear(map.mapPawns.FreeColonistsSpawned.First().Position, map, 4);
        caravanTrader.Notify_Teleported();
        caravanTrader.mindState.wantsToTradeWithColony = true;
        Find.CameraDriver.JumpToCurrentMapLoc(caravanTrader.Position);
        File.WriteAllLines(FileFor("caravan"), [caravanTrader.thingIDNumber.ToString(), arrival, ((ChoiceLetter)letter).Text.Resolve()]);
        Log($"CARAVAN_INCIDENT {arrival} trader={caravanTrader.thingIDNumber} trade={caravanTrader.trader.CanTradeNow} t={Find.TickManager.TicksAbs}");
    }

    // Compare the caravan with the host's reported state.
    private static void CheckCaravan(Map map, long elapsed)
    {
        if (elapsed > (owner ? 155000 : 85000)) { Finish("caravan timeout stage=" + stage); return; }
        if (elapsed < 750 || Now < caravanWait) return;
        if (owner)
        {
            if (liveCaravan && caravanTrader == null)
            {
                if (!Seen("caravan-joined")) return;
                Log("CARAVAN_AFTER_ENTRY");
                SpawnCaravan(map);
                return;
            }
            var merchant = caravanTrader!;
            if (stage == 0 && VisibleMail(arrival).Length == 1 && CheckMarkerProbe(merchant,true,out var proof))
            {
                Log($"CARAVAN_HOST {proof}");
                Advance("host-visible");
            }
            if (stage == 1 && Seen("arrival"))
            {
                merchant.mindState.wantsToTradeWithColony = false;
                AdvanceWeather(map);
                Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + 6000);
                File.WriteAllText(FileFor("later"), Find.TickManager.TicksGame.ToString());
                Advance("off");
            }
            if (stage == 2 && Seen("mark-off"))
            {
                merchant.mindState.wantsToTradeWithColony = true;
                // Cross the 12-letter transport batch boundary and deliberately
                // push the old caravan letter into the native overflow menu.
                if (bundleStress)
                    for (int i = 0; i < 14; ++i) DeliverCaravanMail(RepeatedMail);
                DeliverCaravanMail(Live);
                Advance("on");
            }
            if (stage == 3 && Seen("home"))
            {
                DeliverCaravanMail(Away);
                var sessions = (System.Collections.IDictionary)AccessTools.Field(typeof(RimSphere.Client.Replica.ReplicaHostSampler), "SessionsByMap").GetValue(null)!;
                AccessTools.Method(typeof(RimSphere.Client.Replica.ReplicaHostSampler), "SendInitialSnapshot")
                    .Invoke(null, [sessions[map], string.Empty, false]);
                Advance("away");
            }
            if (stage == 4 && Seen("returned"))
            {
                var buyer = map.mapPawns.FreeColonistsSpawned.First(p => !p.WorkTagIsDisabled(WorkTags.Social));
                hostDialog = new Dialog_Trade(buyer, merchant);
                Find.WindowStack.Add(hostDialog);
                foreach (var warning in Find.WindowStack.Windows.OfType<Dialog_MessageBox>().ToArray()) warning.Close(false);
                Advance("market");
            }
            if (stage == 5 && Seen("traded"))
            {
                hostDialog!.Close(false);
                if (!Find.LetterStack.LettersListForReading.Contains(hostFirst!)) throw new Exception("guest dismissed owner's letter");
                Advance("closed");
            }
            return;
        }
        if (liveCaravan && !Seen("host-visible"))
        {
            if (!Seen("caravan-joined") && elapsed > 5500 && Viewer.CurrentPermissions.HasFlag(ColonyPermissionFlags.View) &&
                Find.CurrentMap == map && map.mapPawns.FreeColonistsCount >= 3 && CheckClockProbe(false, out _))
                File.WriteAllText(FileFor("caravan-joined"), "1");
            return;
        }
        var fixture = File.ReadAllLines(FileFor("caravan"));
        arrival = fixture[1];
        if (caravanTrader == null || caravanTrader.Map != map)
        {
            if (OpsResolve(int.Parse(fixture[0])) is not Pawn trader || !trader.Spawned) return;
            caravanTrader = trader;
            if (Find.CurrentMap == map) Find.CameraDriver.JumpToCurrentMapLoc(trader.Position);
            caravanWait = Now + 1000;
            return;
        }
        var personal = Find.LetterStack.LettersListForReading;
        if (!personal.Contains(localOnly!) || personal.Any(l => l.Label.Resolve() == arrival || l.Label.Resolve() is Live or Away or RepeatedMail))
            throw new Exception("mail leaked into local save");
        bool home = Find.CurrentMap == originalHome;
        bool clock = CheckClockProbe(home, out var clockDetail);
        bool weather = CheckWeather(Find.CurrentMap, home, out var weatherDetail);
        bool marker = CheckMarkerProbe(caravanTrader!, stage != 1, out var markerDetail);
        var mail = VisibleMail(arrival);
        bool local = VisibleMail(Personal).Length == 1;
        string detail = $"stage={stage} arrival={mail.Length} personal={local} {markerDetail} {clockDetail} {weatherDetail} clockOK={clock} weatherOK={weather}";
        if (Now > caravanReport)
        {
            var inbox = AccessTools.Field(typeof(Viewer), "inboxStack").GetValue(null) as LetterStack;
            string visible = string.Join(",", drawnMail.Where(p => Now - p.Value <= 600).Select(p => p.Key.Label.Resolve()));
            Log($"CARAVAN_SAMPLE {detail} received={inbox?.LettersListForReading.Count} drawn=[{visible}]");
            caravanReport = Now + 3500;
        }
        if (!clock || !weather || (home != local)) return;
        switch (stage)
        {
            case 0 when !home && marker && Seen("host-visible") && mail.Length == 1:
                if (mail[0].def != LetterDefOf.PositiveEvent || ((ChoiceLetter)mail[0]).Text.Resolve().ReplaceLineEndings("\n") != string.Join("\n",fixture.Skip(2)))
                    throw new Exception("incorrect arrival body");
                guestFirst = mail[0];
                Log("CARAVAN_ARRIVAL " + detail);
                Advance("arrival");
                break;
            case 1 when marker && Seen("off") && Viewer.SyncedHostTicksGame >= int.Parse(File.ReadAllText(FileFor("later"))):
                Log("CARAVAN_MARK_OFF " + detail);
                Advance("mark-off");
                break;
            case 2 when marker && Seen("on") && VisibleMail(Live).Length == 1 && mail.Length == 1:
                if (bundleStress)
                {
                    var batch = VisibleMail(RepeatedMail);
                    if (batch.Length != 14 || batch.Select(l => l.ID).Distinct().Count() != 14) return;
                    Log("CARAVAN_BATCH 14 unique letters across multiple deliveries");
                }
                Log("CARAVAN_LIVE " + detail);
                beforeRefresh = map;
                if (!Viewer.SwitchToHomeMap()) throw new Exception("home switch");
                caravanWait = Now + 1200;
                Advance("home");
                break;
            case 3 when home && map != beforeRefresh && Seen("away") && mail.Length == 0 && VisibleMail(Away).Length == 0 && VisibleMail(Live).Length == 0:
                Log("CARAVAN_HOME " + detail);
                if (!Viewer.SwitchToReplicaMap()) throw new Exception("return switch");
                Find.CameraDriver.JumpToCurrentMapLoc(caravanTrader!.Position);
                caravanWait = Now + 1200;
                Advance("back");
                break;
            // At small resolutions vanilla can bundle the oldest letters. Close the
            // newest one using the native option, then require the original to draw.
            case 4 when !home && !closedAway && VisibleMail(Away).Length == 1:
                ((ChoiceLetter)VisibleMail(Away).Single()).Choices.First().action();
                closedAway = true;
                caravanWait = Now + 900;
                Log("CARAVAN_AWAY delivered and dismissed");
                break;
            case 4 when !home && closedAway && marker && VisibleMail(Away).Length == 0 && VisibleMail(Live).Length == 1 && mail.SingleOrDefault() == guestFirst:
                Log("CARAVAN_RETURN " + detail);
                Advance("returned");
                break;
            case 5 when switchedInTrade && !backInTrade && home:
                if (Find.WindowStack.Windows.OfType<Dialog_Trade>().Any() ||
                    AccessTools.Property(WorkType("ReplicaTradeClient"),"CurrentPanel").GetValue(null) != null)
                    throw new Exception("remote market persisted at home");
                priorTrade!.DoWindowContents(default);
                if (!Viewer.SwitchToReplicaMap()) throw new Exception("market return");
                backInTrade = true;
                caravanWait = Now + 800;
                break;
            case 5 when Seen("market") && Find.WindowStack.Windows.OfType<Dialog_Trade>().FirstOrDefault() is { } dialog:
                if (!switchedInTrade)
                {
                    // Give the actual vanilla and third-party UI several paint passes.
                    if (tradeOpenedAt == 0) tradeOpenedAt = Now;
                    if (Now - tradeOpenedAt < 1200) return;
                    priorTrade = dialog;
                    if (!Viewer.SwitchToHomeMap()) throw new Exception("market home");
                    switchedInTrade = true;
                    caravanWait = Now + 1000;
                    return;
                }
                if (!backInTrade || dialog == priorTrade) throw new Exception("market did not refresh");
                Log("CARAVAN_MARKET_RETURN new session");
                var oldDeal = TradeSession.deal;
                dialog.Close(false);
                dialog.DoWindowContents(default);
                oldDeal.UpdateCurrencyCount();
                oldDeal.Reset();
                var client = WorkType("ReplicaTradeClient");
                AccessTools.Method(client,"Show").Invoke(null,null);
                var newer = Find.WindowStack.Windows.OfType<Dialog_Trade>().Single();
                dialog.Close(false);
                dialog.DoWindowContents(default);
                oldDeal.UpdateCurrencyCount();
                oldDeal.Reset();
                if (oldDeal.TryExecute(out var done) || done) throw new Exception("stale deal executed");
                if (newer == dialog || TradeSession.trader == null || TradeSession.deal == null || !Find.WindowStack.Windows.Contains(newer))
                    throw new Exception("closed dialogue invalidated current market");
                Find.WindowStack.TryRemove(newer, false);
                newer.DoWindowContents(default);
                Log("CARAVAN_TRADE close, redraw, reopen, stale close, remove");
                Advance("traded");
                break;
            case 6 when Seen("closed") && mail.Length == 1:
                if (bundleStress && VisibleMail(RepeatedMail).Length != 14) throw new Exception("mail count after snapshot");
                var options = ((ChoiceLetter)guestFirst!).Choices.ToList();
                if (options.Count < 2) return;
                var target = OpsResolve(int.Parse(File.ReadAllText(FileFor("target"))));
                if (target == null || !target.Spawned || target.Map != map) return;
                DisplayedLetters().First(item => item.letter == guestFirst).open();
                var window = Find.WindowStack.Windows.OfType<Dialog_NodeTreeWithFactionInfo>().Single();
                options[1].action();
                if (!Find.Selector.IsSelected(target)) throw new Exception("letter selected wrong pawn");
                window.Close(false);
                Log("CARAVAN_JUMP target=" + target.thingIDNumber);
                caravanWait = Now + 1000;
                Advance("dismissed");
                break;
            case 7 when mail.Length == 0 && VisibleMail(Live).Length == 1:
                Log("CARAVAN_DISMISS " + detail);
                if (!Viewer.SwitchToHomeMap()) throw new Exception("second home switch");
                caravanWait = Now + 900;
                Advance("again");
                break;
            case 8 when home && mail.Length == 0:
                if (!Viewer.SwitchToReplicaMap()) throw new Exception("second return switch");
                Find.CameraDriver.JumpToCurrentMapLoc(caravanTrader!.Position);
                caravanWait = Now + 1200;
                Advance("reentry");
                break;
            case 9 when !home && marker && mail.Length == 0 && VisibleMail(Live).Length == 1 && VisibleMail(Away).Length == 0:
                Log("CARAVAN_REENTER " + detail);
                Finish("completed");
                break;
        }
    }
}
