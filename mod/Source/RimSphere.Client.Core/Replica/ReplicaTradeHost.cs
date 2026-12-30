using HarmonyLib;
using RimSphere.Client.UI;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.Sound;

namespace RimSphere.Client.Replica;

// Only the running colony owns TradeSession and any Thing participating in a deal.
internal static class ReplicaTradeHost
{
    private static readonly HashSet<string> Readers = [];
    private static readonly HashSet<string> NeedCatalog = [];
    private static readonly Action<Dialog_Trade> Recache = AccessTools.MethodDelegate<Action<Dialog_Trade>>(
        AccessTools.Method(typeof(Dialog_Trade), "CacheTradeables"));
    private static readonly Action<Dialog_Trade> Changed = AccessTools.MethodDelegate<Action<Dialog_Trade>>(
        AccessTools.Method(typeof(Dialog_Trade), "CountToTransferChanged"));
    private static Dialog_Trade? _dialog;
    private static TradeDeal? _deal;
    private static Tradeable[] _stock = [];
    private static Tradeable[] _lines = [];
    private static TradePanel? _panel;
    private static string _key = "";
    private static long _next;

    internal static void Clear()
    {
        Readers.Clear();
        NeedCatalog.Clear();
        _key = "";
        _next = 0;
        Forget();
    }

    private static void Forget()
    {
        _dialog = null;
        _deal = null;
        _panel = null;
        _stock = _lines = [];
    }

    private static bool Send(string id, byte[]? bytes)
    {
        int total = bytes == null ? 1 : (bytes.Length + TradePanel.ChunkSize - 1) / TradePanel.ChunkSize;
        for (int i = 0; i < total; i++)
        {
            int offset = i * TradePanel.ChunkSize;
            if (!RimSphereRuntime.Transport.Send(new RemoteReplyPacket
            {
                SettlementKey = _key, TargetPlayerId = id, Success = true, FloatMenuTitle = TradePanel.Name,
                RequestId = $"{i}/{total}", ComponentText = bytes == null ? "" :
                    Convert.ToBase64String(bytes, offset, Math.Min(TradePanel.ChunkSize, bytes.Length - offset))
            })) return false;
        }
        return true;
    }

    private static float SafeMarketValue(Tradeable t)
    {
        try
        {
            float v = t.BaseMarketValue;
            return float.IsFinite(v) && v >= 0f ? v : 0f;
        }
        catch { return 0f; }
    }

    private static TradeLine Describe(Tradeable t)
    {
        int colony = t.CountHeldBy(Transactor.Colony), trader = t.CountHeldBy(Transactor.Trader);
        bool willing = t.TraderWillTrade || t.IsCurrency;
        bool canEdit = willing && t.Interactive && (!ModsConfig.IdeologyActive ||
            !TransferableUIUtility.TradeIsPlayerSellingToSlavery(t, TradeSession.trader.Faction) ||
            new HistoryEvent(HistoryEventDefOf.SoldSlave, TradeSession.playerNegotiator.Named(HistoryEventArgsNames.Doer)).DoerWillingToDo());
        bool prices = willing && !t.IsCurrency && !TradeSession.giftMode;
        Thing? sample = t.FirstThingColony ?? t.FirstThingTrader;
        byte quality = sample != null && sample.TryGetQuality(out var qc) ? (byte)qc : byte.MaxValue;
        int hp = sample != null && sample.def.useHitPoints ? sample.HitPoints : -1;
        string stuff = sample?.Stuff?.defName ?? "";
        string kindDef = sample is Pawn sp ? sp.kindDef?.defName ?? "" : "";
        byte gender = sample is Pawn gp ? (byte)gp.gender : (byte)0;
        byte priceTypeBuy = prices ? (byte)t.PriceTypeFor(TradeAction.PlayerBuys) : (byte)PriceType.Normal;
        byte priceTypeSell = prices ? (byte)t.PriceTypeFor(TradeAction.PlayerSells) : (byte)PriceType.Normal;
        return new TradeLine(t.ThingDef?.defName ?? "", t.Label, colony, trader, t.GetMinimumToTransfer(),
            t.GetMaximumToTransfer(), prices && trader > 0 ? t.GetPriceFor(TradeAction.PlayerBuys) : 0,
            prices && colony > 0 ? t.GetPriceFor(TradeAction.PlayerSells) : 0, willing, canEdit, t.IsCurrency,
            stuff, quality, hp, SafeMarketValue(t), priceTypeBuy, priceTypeSell,
            sample?.thingIDNumber ?? 0, kindDef, gender, t.IsFavor);
    }

    private static void Capture(Dialog_Trade dialog)
    {
        _dialog = dialog;
        _deal = TradeSession.deal;
        _stock = _deal.AllTradeables.ToArray();
        var trader = TradeSession.trader;
        var pawn = TradeSession.playerNegotiator;
        var faction = trader.Faction;
        _lines = _stock.Where(t => t.IsCurrency ? t == _deal.CurrencyTradeable :
            t.TraderWillTrade || !trader.TraderKind.hideThingsNotWillingToTrade)
            .OrderByDescending(t => t.IsCurrency).ThenByDescending(t => t.TraderWillTrade).ToArray();
        _panel = new TradePanel
        {
            Id = Guid.NewGuid().ToString("N"), Settlement = Faction.OfPlayer.Name,
            Trader = trader.TraderName, Kind = trader.TraderKind.LabelCap.ToString(),
            TraderKindDef = trader.TraderKind?.defName ?? "",
            TraderFactionDef = faction?.def?.defName ?? "",
            TraderFactionName = faction != null && faction.HasName ? faction.Name : "",
            TraderFactionRelation = faction != null ? (byte)Math.Min((int)faction.PlayerRelationKind, 2) : (byte)1,
            CanGift = faction != null && !faction.def.permanentEnemy && trader.TradeCurrency != TradeCurrency.Favor,
            IsFavorCurrency = trader.TradeCurrency == TradeCurrency.Favor,
            NegotiatorThingId = pawn.thingIDNumber,
            Negotiator = "NegotiatorTradeDialogInfo".Translate(pawn.Name.ToStringFull,
                pawn.GetStatValue(StatDefOf.TradePriceImprovement).ToStringPercent()).ToString(),
            Gifts = TradeSession.giftMode, Rows = _lines.Select(Describe).ToList(),
            Counts = new int[_lines.Length]
        };
    }

    internal static void Tick()
    {
        if (Readers.Count == 0 || Environment.TickCount64 < _next) return;
        _next = Environment.TickCount64 + 100;
        Readers.RemoveWhere(id => !CoopAccess.TryGetMemberPermissions(id, _key, out var grant) ||
            !grant.HasFlag(ColonyPermissionFlags.View));
        NeedCatalog.IntersectWith(Readers);
        if (Readers.Count == 0) { Clear(); return; }
        try { Publish(); }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 交易同步失败：{e.GetBaseException().Message}", 812402);
            Close();
            _next = Environment.TickCount64 + 2000;
        }
    }

    private static void Close()
    {
        if (_dialog != null)
        {
            foreach (string id in Readers) Send(id, null);
            if (ReplicaHostSampler.ResolveHostedMap(_key) is { } map) ReplicaHostSampler.RequestPanelRefresh(map);
        }
        Forget();
    }

    private static void Publish()
    {
        var window = Find.WindowStack?.WindowOfType<Dialog_Trade>();
        // An independent player can host their own colony while viewing a
        // different one. Never relay a mirrored trade to their own visitors.
        if (window == null || window is ReplicaTradeClient.ReplicaDialog || ReplicaTradeClient.IsReplicaSession ||
            !TradeSession.Active || TradeSession.deal == null ||
            ReplicaHostSampler.ResolveHostedMap(_key) is not { } map ||
            ReplicaHostSampler.FriendlyStreamKey(map) != _key ||
            (TradeSession.playerNegotiator.Map is { } other && other != map))
        {
            Close();
            return;
        }

        var deal = TradeSession.deal;
        bool catalog = window != _dialog || deal != _deal || _panel == null ||
            TradeSession.giftMode != _panel.Gifts || !_stock.SequenceEqual(deal.AllTradeables);
        if (catalog) Capture(window);
        var panel = _panel!;
        bool changed = catalog;
        for (int i = 0; i < _lines.Length; i++)
            if (panel.Counts[i] != _lines[i].CountToTransfer) { changed = true; break; }
        if (!changed && NeedCatalog.Count == 0) return;
        if (changed)
        {
            deal.UpdateCurrencyCount();
            for (int i = 0; i < _lines.Length; i++) panel.Counts[i] = _lines[i].CountToTransfer;
            panel.Goodwill = panel.Gifts ? FactionGiftUtility.GetGoodwillChange(_stock.ToList(), TradeSession.trader.Faction) : 0;
            panel.Revision++;
        }
        byte[]? full = null, counts = null;
        foreach (string id in Readers)
        {
            bool all = catalog || NeedCatalog.Contains(id);
            if (!all && !changed) continue;
            if (Send(id, all ? full ??= panel.Encode(true) : counts ??= panel.Encode(false)))
                NeedCatalog.Remove(id);
            else NeedCatalog.Add(id);
        }
    }

    // Process trade requests against the host's stock.
    internal static string? Handle(Map map, RemoteCommandPacket cmd)
    {
        if (ReplicaHostSampler.FriendlyStreamKey(map) != cmd.SettlementKey ||
            !CoopAccess.TryGetMemberPermissions(cmd.SenderPlayerId, cmd.SettlementKey, out var grant) ||
            !grant.HasFlag(ColonyPermissionFlags.View)) return RimText.Get("当前没有共管交易权限。");
        if (cmd.Label == "view")
        {
            if (cmd.SettlementKey != _key) Clear();
            _key = cmd.SettlementKey;
            Readers.Add(cmd.SenderPlayerId);
            NeedCatalog.Add(cmd.SenderPlayerId);
            _next = 0;
            return null;
        }
        if (!cmd.MayControlHostPawns || !TradePanel.CanEdit(grant) || cmd.SettlementKey != _key ||
            !Readers.Contains(cmd.SenderPlayerId)) return RimText.Get("需要房主开放小人控制和生产清单与禁用权限。");

        // Publish a pending local change before testing the peer's revision, even while paused.
        Publish();
        if (_panel == null || _dialog == null || _deal == null || !_panel.Matches(cmd))
        {
            if (_panel == null) Send(cmd.SenderPlayerId, null);
            else NeedCatalog.Add(cmd.SenderPlayerId);
            return RimText.Get("交易内容已变化，请核对最新数量。");
        }
        if (!TradeSession.trader.CanTradeNow || TradeSession.playerNegotiator.Dead ||
            Find.WindowStack.Windows.Any(w => w != _dialog && w.layer == WindowLayer.Dialog &&
                w.absorbInputAroundWindow)) return RimText.Get("交易暂不可操作，请先让房主处理其他对话框。");

        if (cmd.Label == "count")
        {
            int i = cmd.PackedCells[0], count = cmd.PackedCells[1];
            var row = _lines[i];
            if (Describe(row) != _panel.Rows[i] || !row.CanAdjustTo(count).Accepted)
                return RimText.Get("该商品已经变化，请重新核对。");
            row.AdjustTo(count);
            _deal.UpdateCurrencyCount();
            Changed(_dialog);
        }
        else if (cmd.Label == "reset")
        {
            _deal.Reset();
            Recache(_dialog);
            Changed(_dialog);
            _stock = [];
        }
        else if (cmd.Label == "gift")
        {
            var faction = TradeSession.trader.Faction;
            if (faction == null || faction.def.permanentEnemy || TradeSession.trader.TradeCurrency == TradeCurrency.Favor)
                return RimText.Get("当前商人不支持切换赠礼模式。");
            TradeSession.giftMode = !TradeSession.giftMode;
            _deal.Reset();
            Recache(_dialog);
            Changed(_dialog);
            _stock = [];
        }
        else
        {
            if (_panel.Gifts || !_deal.DoesTraderHaveEnoughSilver())
                return RimText.Get("赠礼或商人白银不足时，请房主确认。");
            for (int i = 0; i < _lines.Length; i++)
                if (_lines[i].CountToTransfer != 0 && Describe(_lines[i]) != _panel.Rows[i])
                    return RimText.Get("库存或价格已变化，请房主核对。");
            if (!_deal.TryExecute(out bool traded)) return RimText.Get("交易未完成，请检查白银和交易条件。");
            if (traded)
            {
                SoundDefOf.ExecuteTrade.PlayOneShotOnCamera();
                TradeSession.playerNegotiator.GetCaravan()?.RecacheInventory();
            }
            _dialog.Close(!traded);
            Close();
            return null;
        }
        Publish();
        return null;
    }
}
