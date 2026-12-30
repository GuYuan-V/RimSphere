using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using RimSphere.Client;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;
using Client = RimSphere.Client.RimSphereRuntime;

namespace RimSphereLab;

internal static partial class Trial
{
    private static Thing? tradeStock;
    private static Tradeable? hostLine;
    private static Dialog_Trade? hostDialog;
    private static int colonySilver, colonyMeds, expectedPayment;
    private static long cartSubmitted;
    private static Map? beforeDrop;
    private static string beforeDropKey = "";
    private static long dropStarted;
    private static bool sawFreeze;
    private static int Silver(Map map) => map.listerThings.ThingsOfDef(ThingDefOf.Silver).Sum(t => t.stackCount);
    private static int Medicine(Map map) => map.listerThings.ThingsOfDef(ThingDefOf.MedicineIndustrial).Sum(t => t.stackCount);

    private static void CheckItemPage(Map map, ReplicaItems page)
    {
        if (opsStage is < 30 or > 40) return;
        var rows = page.Unpack();
        var applied = AccessTools.Field(WorkType("ReplicaItemSync"), "_lastApplied").GetValue(null);
        var cash = rows.Where(row => row.Def is "Silver" or "MedicineIndustrial");
        Log($"OPS_CASH_PAGE {page.Revision}/{applied} [{page.FirstId},{page.LastId}] invalid={rows.Count(r => r.X>=map.Size.x || r.Z>=map.Size.z)} " +
            string.Join(" ", cash.Select(row =>
            $"{row.Def}{row.Id}={row.Count}/{OpsResolve(row.Id)?.stackCount}/held={OpsResolve(row.Id)?.holdingOwner != null}")) +
            $" map={Silver(map)}/{Medicine(map)} active={map == Viewer.ActiveMap}");
    }

    // Only the isolated quicktest owns the stock. Both peers use the native trade dialog.
    private static void OpenTestMarket(Map map)
    {
        var buyer = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Downed &&
            !p.WorkTagIsDisabled(WorkTags.Social) &&
            p.health.capacities.GetLevel(PawnCapacityDefOf.Talking) >= .95f &&
            p.health.capacities.GetLevel(PawnCapacityDefOf.Hearing) >= .95f) ?? opsColonist!;
        // A quicktest can start with the scenario intro or a name prompt still up.
        foreach (var window in Find.WindowStack.Windows.Where(w => w.layer == WindowLayer.Dialog && w.absorbInputAroundWindow).ToArray())
        {
            Log("OPS_FIXTURE_DISMISS " + window.GetType().Name);
            window.Close(false);
        }
        var faction = Find.FactionManager.AllFactionsListForReading.First(f => f != Faction.OfPlayer &&
            f.def.humanlikeFaction && !f.def.hidden && !f.HostileTo(Faction.OfPlayer));
        var trader = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, faction);
        GenSpawn.Spawn(trader, CellFinder.RandomClosewalkCellNear(buyer.Position, map, 4), map);
        trader.mindState.wantsToTradeWithColony = true;
        trader.trader ??= new Pawn_TraderTracker(trader);
        trader.trader.traderKind = DefDatabase<TraderKindDef>.AllDefs.First(k => !k.orbital &&
            k.WillTrade(ThingDefOf.MedicineIndustrial) && k.tradeCurrency == TradeCurrency.Silver);
        tradeStock = ThingMaker.MakeThing(ThingDefOf.MedicineIndustrial);
        tradeStock.stackCount = 7;
        trader.inventory.innerContainer.TryAdd(tradeStock, false);
        var silver = ThingMaker.MakeThing(ThingDefOf.Silver);
        silver.stackCount = 300;
        trader.inventory.innerContainer.TryAdd(silver, false);
        Log($"OPS_MARKET ready={trader.trader.CanTradeNow} dead={buyer.Dead}");
        if (!trader.trader.CanTradeNow || buyer.Dead) { Finish("bad market fixture"); return; }
        hostDialog = new Dialog_Trade(buyer, trader);
        Find.WindowStack.Add(hostDialog);
        foreach (var warning in Find.WindowStack.Windows.OfType<Dialog_MessageBox>().ToArray())
        {
            Log("OPS_FIXTURE_TRADE_WARNING");
            warning.Close(false);
        }
        var money = ThingMaker.MakeThing(ThingDefOf.Silver);
        money.stackCount = 450;
        GenSpawn.Spawn(money, buyer.Position, map);
        TradeSession.deal.CurrencyTradeable.AddThing(money, Transactor.Colony);
        colonySilver = Silver(map);
        colonyMeds = Medicine(map);
        hostLine = TradeSession.deal.AllTradeables.Single(t => t.thingsTrader.Contains(tradeStock));
        OpsMark("host-trade-open");
    }

    // Verify the host and guest trade results.
    private static void CheckTradeLoop(Map map)
    {
        if (owner)
        {
            switch (opsStage)
            {
                case 30 when OpsSeen("guest-ready-trade"):
                    OpenTestMarket(map);
                    opsStage++;
                    break;
                case 31 when OpsSeen("guest-trade-open"):
                    hostLine!.AdjustTo(1);
                    TradeSession.deal.UpdateCurrencyCount();
                    AccessTools.Method(typeof(Dialog_Trade), "CountToTransferChanged").Invoke(hostDialog, null);
                    opsStage++;
                    break;
                case 32 when hostLine!.CountToTransfer == 2:
                    expectedPayment = -TradeSession.deal.CurrencyTradeable.CountToTransfer;
                    if (expectedPayment <= 0) { Finish("missing payment"); return; }
                    OpsMark("host-trade-edited");
                    opsStage++;
                    break;
                case 33 when !Find.WindowStack.Windows.Contains(hostDialog):
                    Log($"OPS_HOST_TRADE_STOCK 7->{tradeStock!.stackCount} silver={colonySilver}->{Silver(map)} expected={expectedPayment}");
                    if (tradeStock.stackCount != 5 || colonySilver - Silver(map) != expectedPayment || Medicine(map) != colonyMeds + 2)
                    { Finish("incorrect trade balance"); return; }
                    File.WriteAllLines(OpsFile("market-balance"), [Silver(map).ToString(), Medicine(map).ToString()]);
                    OpsMark("host-trade-settled");
                    opsStage++;
                    break;
                case 34 when OpsSeen("guest-stock-ok"):
                    var landed = map.listerThings.ThingsOfDef(ThingDefOf.MedicineIndustrial)
                        .First(x => x.stackCount < x.def.stackLimit);
                    var extra = ThingMaker.MakeThing(ThingDefOf.MedicineIndustrial);
                    if (!landed.TryAbsorbStack(extra, true)) { Finish("fixture failed to merge"); return; }
                    OpsMark("host-merged");
                    opsStage = 36;
                    break;
                case 36 when OpsSeen("guest-merged"):
                    // Simulate a mod writing stackCount directly, bypassing split and merge signals.
                    var changed = map.listerThings.ThingsOfDef(ThingDefOf.MedicineIndustrial).First(x => x.stackCount > 1);
                    changed.stackCount--;
                    OpsMark("host-raw-count");
                    opsStage = 37;
                    break;
                case 37 when OpsSeen("guest-frozen"):
                    ChoosePolicies(opsRaider!, 1);
                    OpsMark("host-edited-during-drop");
                    opsStage = 35;
                    break;
                case 35 when OpsSeen("guest-resumed") && HasPolicies(opsRaider!, 0):
                    OpsMark("host-confirmed-after-resume");
                    opsStage++;
                    break;
            }
            return;
        }
        if (opsStage == 35)
        {
            if (OpsSeen("host-confirmed-after-resume"))
            {
                Log("OPS_RECONNECTED_COMMAND");
                Finish("completed");
            }
            return;
        }
        if (!OpsSeen("host-trade-open")) return;
        if (opsStage is 36 or 37)
        {
            if (Now - cartSubmitted > 20000) { Finish($"inventory timeout {opsStage}: {Medicine(map)} wanted {colonyMeds}"); return; }
            if (opsStage == 36 && OpsSeen("host-merged") && Medicine(map) == colonyMeds + 1)
            {
                OpsMark("guest-merged");
                opsStage = 37;
            }
            else if (opsStage == 37 && OpsSeen("host-raw-count") && Medicine(map) == colonyMeds)
            {
                Log("OPS_STACK_RECONCILED");
                beforeDrop = map;
                beforeDropKey = Viewer.ActiveSettlementKey;
                dropStarted = Now;
                opsStage = 34;
                RimSphereMod.Settings.AutoReconnectOnLoad = true;
                Client.Transport.Disconnect("isolated transport interruption");
            }
            return;
        }
        var client = WorkType("ReplicaTradeClient");
        var panel = AccessTools.Property(client, "CurrentPanel").GetValue(null) as TradePanel;
        var dialog = Find.WindowStack.Windows.OfType<Dialog_Trade>().FirstOrDefault();
        if (opsStage == 33)
        {
            if (OpsSeen("host-trade-settled") && dialog == null && panel == null)
            {
                var balance = File.ReadAllLines(OpsFile("market-balance"));
                if (Silver(map) != int.Parse(balance[0]) || Medicine(map) != int.Parse(balance[1]))
                {
                    if (Now - cartSubmitted > 15000)
                        Finish($"settlement mismatch guest silver={Silver(map)}/{balance[0]} medicine={Medicine(map)}/{balance[1]}");
                    return;
                }
                Log($"OPS_TRADE_INVENTORY silver={Silver(map)} medicine={Medicine(map)}");
                Log("OPS_TRADE_SETTLED");
                colonyMeds = Medicine(map);
                cartSubmitted = Now;
                OpsMark("guest-stock-ok");
                opsStage = 36;
            }
            return;
        }
        if (panel == null || dialog == null || AccessTools.Property(client, "Busy").GetValue(null) is true) return;
        int index = panel.Rows.FindIndex(x => x.Def == ThingDefOf.MedicineIndustrial.defName && x.Trader == 7);
        if (index < 0) { Finish("guest trade stock missing"); return; }
        var rows = (Tradeable[])AccessTools.Field(client, "_tradeables").GetValue(null)!;
        var line = rows[index];
        switch (opsStage)
        {
            case 30:
                OpsMark("guest-trade-open");
                opsStage++;
                break;
            case 31 when panel.Counts[index] == 1 && line.CountToTransfer == 1:
                line.AdjustTo(2);
                AccessTools.Method(typeof(Dialog_Trade), "CountToTransferChanged").Invoke(dialog, null);
                OpsMark("guest-trade-edited");
                opsStage++;
                break;
            case 32 when OpsSeen("host-trade-edited") && panel.Counts[index] == 2 && line.CountToTransfer == 2:
                TradeSession.deal.TryExecute(out bool tradedLocally);
                if (tradedLocally) { Finish("traded on replica"); return; }
                OpsMark("guest-trade-accept");
                cartSubmitted = Now;
                opsStage++;
                break;
        }
    }

    private static void CheckReconnect(Map? map)
    {
        if (Now - dropStarted > CoopContinuity.GraceMs + 2000)
        { Finish("recovery timed out " + Client.LastStatusMessage); return; }
        if (Client.Transport.HoldReplicaCommands)
        {
            if (sawFreeze) return;
            if (map == null || map != beforeDrop || Viewer.CurrentPermissions != ColonyPermissionFlags.View ||
                Client.Transport.Send(new RemoteCommandPacket { Label = "offline-noop" }))
            { Finish("missing read-only hold"); return; }
            sawFreeze = true;
            OpsMark("guest-frozen");
            return;
        }
        if (!sawFreeze || !Client.IsConnected || map == null || !OpsSeen("host-edited-during-drop") ||
            Viewer.ActiveSettlementKey != beforeDropKey || !Viewer.CurrentPermissions.CanControlHostPawns() ||
            OpsResolve(opsRaiderId) is not Pawn restored || !HasPolicies(restored, 1)) return;
        Log($"OPS_RECONNECTED_SNAPSHOT {Now - dropStarted} ms");
        ChoosePolicies(restored, 0);
        OpsMark("guest-resumed");
        opsStage = 35;
    }
}
