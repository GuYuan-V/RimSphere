using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Client.UI;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

internal static class ReplicaTradeClient
{
    // RimWorld can still dispatch a queued IMGUI pass after Escape removed
    // the window. Do not let the old window draw using a closed or replaced
    // global TradeSession. Check before entering vanilla and modded callbacks.
    internal sealed class ReplicaDialog : Dialog_Trade
    {
        private bool _drawing;

        internal ReplicaDialog(Pawn negotiator, ReplicaProxyTrader trader) : base(negotiator, trader) { }

        public override void PostOpen() => Recache(this);

        public override void DoWindowContents(Rect inRect)
        {
            if (!IsActiveDialog(this)) return;
            _drawing = true;
            try
            {
                base.DoWindowContents(inRect);
                if (IsActiveDialog(this)) DrawStatusBadge(inRect);
            }
            finally
            {
                // Vanilla's Cancel button calls Close before accessing the
                // trader again for the gift controls. Keep it until this pass
                // (including third-party postfixes) has returned.
                _drawing = false;
                if (!IsOpen) OnDialogClosed(this);
            }
        }

        public override void Notify_CommonSearchChanged()
        {
            if (IsActiveDialog(this)) base.Notify_CommonSearchChanged();
        }

        public override void Close(bool doCloseSound = true)
        {
            // A stale vanilla Close could grant a quest from an unrelated local
            // trader. Only use it while this proxy still owns TradeSession.
            if (ReferenceEquals(this, _dialog) && OwnsSession) base.Close(doCloseSound);
            else Find.WindowStack?.TryRemove(this, doCloseSound);
        }

        public override void PostClose()
        {
            base.PostClose();
            // The short-funds confirmation captures this dialog but executes
            // *the current global deal*. Retire only our own confirmation so
            // accepting it later cannot trade with the next (or local) trader.
            if (Find.WindowStack is { } stack)
            {
                for (int i = stack.Count - 1; i >= 0; i--)
                {
                    if (stack[i] is not Dialog_MessageBox box || !ReferenceEquals(box.buttonAAction?.Target, this))
                        continue;
                    box.buttonAAction = box.acceptAction = null;
                    stack.TryRemove(box, false);
                }
            }
            // WindowStack.TryRemove (including replacement by another window)
            // is also a close, even though it bypasses Dialog_Trade.Close.
            if (!_drawing) OnDialogClosed(this);
        }
    }

    internal sealed class ReplicaProxyTrader : ITrader
    {
        private TradePanel _panel;
        internal ReplicaProxyTrader(TradePanel panel) => _panel = panel;
        internal void Update(TradePanel panel) => _panel = panel;

        public TraderKindDef TraderKind =>
            (string.IsNullOrEmpty(_panel.TraderKindDef) ? null : DefDatabase<TraderKindDef>.GetNamedSilentFail(_panel.TraderKindDef))
            ?? DefDatabase<TraderKindDef>.AllDefsListForReading.First();
        public IEnumerable<Thing> Goods => Enumerable.Empty<Thing>();
        public int RandomPriceFactorSeed => 1;
        public string TraderName => _panel.Trader;
        public bool CanTradeNow => true;
        public float TradePriceImprovementOffsetForPlayer => 0f;
        public Faction? Faction => _panel.CanGift || _panel.TraderFactionDef.Length > 0
            ? ReplicaHostility.GetShadowFaction(_panel.TraderFactionDef, _panel.TraderFactionName,
                (FactionRelationKind)Math.Min((int)_panel.TraderFactionRelation, 2))
            : null;
        public TradeCurrency TradeCurrency => _panel.IsFavorCurrency ? TradeCurrency.Favor : TradeCurrency.Silver;
        public IEnumerable<Thing> ColonyThingsWillingToBuy(Pawn playerNegotiator) => Enumerable.Empty<Thing>();
        public void GiveSoldThingToTrader(Thing toGive, int countToGive, Pawn playerNegotiator) { }
        public void GiveSoldThingToPlayer(Thing toGive, int countToGive, Pawn playerNegotiator) { }
    }

    internal sealed class ReplicaTradeable : Tradeable
    {
        internal readonly int Index;
        internal readonly TradeLine Row;
        private readonly Thing _display;
        private readonly ThingDef? _def;
        internal readonly bool OwnsDisplayThing;

        internal ReplicaTradeable(int index, TradeLine row, Thing display, bool owned)
        {
            Index = index;
            Row = row;
            _display = display;
            _def = string.IsNullOrEmpty(row.Def) ? display.def : DefDatabase<ThingDef>.GetNamedSilentFail(row.Def) ?? display.def;
            OwnsDisplayThing = owned;
            PriceBuyField(this) = row.Buy > 0f ? row.Buy : 0.01f;
            PriceSellField(this) = row.Sell > 0f ? row.Sell : 0.01f;
        }

        public override bool HasAnyThing => true;
        public override Thing AnyThing => _display;
        public override ThingDef ThingDef => _def ?? _display.def;
        public override string Label => Row.Label;
        public override float BaseMarketValue => Row.MarketValue > 0f ? Row.MarketValue : base.BaseMarketValue;
        public override bool IsCurrency => Row.Currency;
        public override bool IsFavor => Row.IsFavor;
        public override bool TraderWillTrade => Row.WillTrade;
        public override bool Interactive => Row.Editable && Editable && !Busy;
        public override int CountHeldBy(Transactor trans) => trans == Transactor.Colony ? Row.Colony : Row.Trader;
        public override int GetMinimumToTransfer() => Row.Min;
        public override int GetMaximumToTransfer() => Row.Max;
        public override float GetPriceFor(TradeAction action) => action == TradeAction.PlayerBuys ? Row.Buy : Row.Sell;
        public override Window NewInfoDialog => new Dialog_InfoCard(_display);
        // Match the response to the active trader.
        public override void ResolveTrade() { }
    }

    private static readonly AccessTools.FieldRef<Tradeable, float> PriceBuyField =
        AccessTools.FieldRefAccess<Tradeable, float>("pricePlayerBuy");
    private static readonly AccessTools.FieldRef<Tradeable, float> PriceSellField =
        AccessTools.FieldRefAccess<Tradeable, float>("pricePlayerSell");
    private static readonly AccessTools.FieldRef<TradeDeal, List<Tradeable>> DealTradeables =
        AccessTools.FieldRefAccess<TradeDeal, List<Tradeable>>("tradeables");
    private static readonly AccessTools.FieldRef<Dialog_Trade, bool> DialogGiftsOnly =
        AccessTools.FieldRefAccess<Dialog_Trade, bool>("giftsOnly");
    private static readonly Action<Dialog_Trade> Recache = AccessTools.MethodDelegate<Action<Dialog_Trade>>(
        AccessTools.Method(typeof(Dialog_Trade), "CacheTradeables"));
    private static readonly Action<Dialog_Trade> Changed = AccessTools.MethodDelegate<Action<Dialog_Trade>>(
        AccessTools.Method(typeof(Dialog_Trade), "CountToTransferChanged"));

    private static string _key = "", _pending = "";
    private static int _next, _total;
    private static long _until;
    private static MemoryStream? _parts;
    private static TradePanel? _panel;
    private static ReplicaDialog? _dialog;
    private static ReplicaProxyTrader? _proxyTrader;
    // Trade helpers can retain a deal reference after its window has gone.
    // Remember its origin without retaining the deal or its display things.
    private static readonly ConditionalWeakTable<TradeDeal, object> ReplicaDeals = new();
    private static ReplicaTradeable[] _tradeables = [];
    private static readonly List<Thing> OwnedDisplayThings = [];
    private static Pawn? _ownedNegotiator;
    private static bool _buildingSession;
    private static bool _suppressCountNotify;
    private static bool _hiddenByUser;

    internal static bool Busy => _pending.Length > 0;
    internal static bool Editable => TradePanel.CanEdit(ReplicaClientManager.CurrentPermissions);
    internal static bool BuildingSession => _buildingSession;
    internal static bool IsReplicaSession => TradeSession.Active && TradeSession.trader is ReplicaProxyTrader;
    internal static bool IsReplicaDeal(TradeDeal deal) => ReplicaDeals.TryGetValue(deal, out _);
    internal static bool IsActiveDeal(TradeDeal deal) => ReferenceEquals(TradeSession.deal, deal) && IsActiveDialog(_dialog);
    private static bool OwnsSession => _proxyTrader != null && ReferenceEquals(TradeSession.trader, _proxyTrader);
    private static bool Viewing(string key) => ReplicaClientManager.IsViewingReplicaMap &&
        ReplicaClientManager.ActiveSettlementKey == key && CoopAccess.IsManagingColony(key);
    internal static bool IsActiveDialog(Dialog_Trade? dialog) => dialog != null && ReferenceEquals(dialog, _dialog) &&
        OwnsSession && dialog.IsOpen && Viewing(_key);
    internal static TradePanel? CurrentPanel => _panel;

    internal static void Clear()
    {
        _key = "";
        _hiddenByUser = false;
        Close();
    }

    private static void DisposeDisplayThings()
    {
        for (int i = 0; i < OwnedDisplayThings.Count; i++)
        {
            var t = OwnedDisplayThings[i];
            if (t == null || t.Destroyed) continue;
            try { t.Destroy(DestroyMode.Vanish); }
            catch { }
        }
        OwnedDisplayThings.Clear();
    }

    private static void DisposeOwnedNegotiator()
    {
        if (_ownedNegotiator == null) return;
        try { if (!_ownedNegotiator.Destroyed) _ownedNegotiator.Destroy(DestroyMode.Vanish); }
        catch { }
        _ownedNegotiator = null;
    }

    private static void Close()
    {
        _panel = null;
        _pending = "";
        _hiddenByUser = false;
        _parts?.Dispose();
        _parts = null;
        if (_dialog is { } old)
        {
            try { old.Close(false); }
            catch { }
        }
        ReleaseSession();
    }

    private static void OnDialogClosed(Dialog_Trade dialog)
    {
        if (!ReferenceEquals(dialog, _dialog)) return;
        if (_panel != null) _hiddenByUser = true;
        ReleaseSession();
    }

    private static void ReleaseSession()
    {
        _dialog = null;
        _tradeables = [];
        if (OwnsSession) TradeSession.Close();
        _proxyTrader = null;
        DisposeDisplayThings();
        DisposeOwnedNegotiator();
    }

    internal static void Tick()
    {
        string key = ReplicaClientManager.ActiveSettlementKey;
        if (!Viewing(key))
        {
            if (_key.Length != 0) Clear();
            return;
        }
        if (_key != key)
        {
            Clear();
            _key = key;
            if (!Request("view")) _key = "";
        }
        if (_dialog != null && !_dialog.IsOpen) OnDialogClosed(_dialog);
        else if (_dialog != null && !IsActiveDialog(_dialog)) _dialog.Close(false);
        if (_panel != null && _dialog == null && !_hiddenByUser) Show();
        if ((Busy || _parts != null) && Environment.TickCount64 >= _until)
        {
            _pending = "";
            _parts?.Dispose();
            _parts = null;
            Request("view");
        }
    }

    internal static bool Request(string action, int index = -1, int count = 0)
    {
        if (!Viewing(_key)) return false;
        if (action != "view" && (_panel == null || Busy || !Editable)) return false;
        var cmd = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.RefreshColonyPanels, SettlementKey = _key, DefName = TradePanel.Name,
            Label = action, RequestId = "trade-" + Guid.NewGuid().ToString("N"),
            StuffDefName = _panel?.Id ?? "", IntValue = _panel?.Revision ?? 0,
            PackedCells = action == "count" ? [index, count] : []
        };
        if (!RimSphereRuntime.Transport.Send(cmd)) return false;
        if (action != "view")
        {
            _pending = cmd.RequestId;
            _until = Environment.TickCount64 + 6000;
        }
        return true;
    }

    // Update the viewer's trade session from the host reply.
    internal static bool Receive(RemoteReplyPacket reply)
    {
        if (reply.FloatMenuTitle != TradePanel.Name)
        {
            if (Busy && reply.RequestId == _pending)
            {
                _pending = "";
                if (!reply.Success && _panel != null) RefreshDialog(_panel);
            }
            return false;
        }
        if (_key.Length == 0 || reply.SettlementKey != _key || !Viewing(_key) ||
            reply.TargetPlayerId != RimSphereRuntime.LocalPlayerId) return true;
        if (reply.ComponentText.Length == 0) { Close(); return true; }
        try
        {
            var pos = reply.RequestId.Split('/');
            if (pos.Length != 2 || !int.TryParse(pos[0], out int index) || !int.TryParse(pos[1], out int total)
                || total < 1 || total > TradePanel.MaxChunks) throw new InvalidDataException();
            if (index == 0)
            {
                _parts?.Dispose();
                _parts = new();
                _next = 0;
                _total = total;
                _until = Environment.TickCount64 + 6000;
            }
            if (_parts == null || total != _total || index != _next++) throw new InvalidDataException();
            var bytes = Convert.FromBase64String(reply.ComponentText);
            if (bytes.Length > TradePanel.ChunkSize || _parts.Length + bytes.Length > TradePanel.MaxBytes)
                throw new InvalidDataException();
            _parts.Write(bytes);
            if (_next < total) return true;
            var panel = TradePanel.Decode(_parts.ToArray(), _panel);
            _parts.Dispose();
            _parts = null;
            bool isNewSession = _panel == null || _panel.Id != panel.Id;
            if (isNewSession && _panel != null) Close();
            _panel = panel;
            if (isNewSession)
            {
                _hiddenByUser = false;
                Show();
            }
            else if (_dialog != null)
            {
                RefreshDialog(panel);
            }
            else if (!_hiddenByUser)
            {
                Show();
            }
        }
        catch (Exception e)
        {
            Close();
            Log.WarningOnce($"[RimSphere] 交易列表读取失败：{e.Message}", 812403);
        }
        return true;
    }

    private static Thing CreateDisplayThing(TradeLine row, out bool owned)
    {
        if (row.SampleThingId > 0 && ReplicaClientManager.TryResolveRemoteThing(row.SampleThingId, out var existing) &&
            existing != null && !existing.Destroyed)
        {
            owned = false;
            return existing;
        }
        owned = true;
        try
        {
            ThingDef? def = string.IsNullOrEmpty(row.Def) ? null : DefDatabase<ThingDef>.GetNamedSilentFail(row.Def);
            if (def?.race != null)
            {
                PawnKindDef? kind = string.IsNullOrEmpty(row.KindDef) ? null : DefDatabase<PawnKindDef>.GetNamedSilentFail(row.KindDef);
                kind ??= def.race.AnyPawnKind;
                kind ??= PawnKindDefOf.Colonist;
                var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, null,
                    PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, allowDead: false,
                    allowDowned: true, canGeneratePawnRelations: false,
                    fixedGender: row.Gender is 1 or 2 ? (Gender)row.Gender : null));
                // Display-only pawns never visit SpawnSetup before the window destroys them.
                if (pawn == null) return ThingMaker.MakeThing(ThingDefOf.Silver);
                ReplicaWorldIsolation.Mark(pawn);
                return pawn;
            }
            if (def != null)
            {
                ThingDef? stuff = null;
                if (def.MadeFromStuff)
                {
                    stuff = string.IsNullOrEmpty(row.Stuff) ? null : DefDatabase<ThingDef>.GetNamedSilentFail(row.Stuff);
                    stuff ??= GenStuff.DefaultStuffFor(def);
                }
                Thing t = ReplicaItemSync.MakeDisplayThing(def, stuff);
                ReplicaItemSync.ApplyDisplayQuality(t, row.Quality);
                if (row.HitPoints > 0 && def.useHitPoints)
                    t.HitPoints = Math.Clamp(row.HitPoints, 1, t.MaxHitPoints);
                return t;
            }
        }
        catch { }
        return ThingMaker.MakeThing(ThingDefOf.Silver);
    }

    private static ReplicaTradeable[] BuildTradeables(TradePanel panel)
    {
        DisposeDisplayThings();
        var list = new ReplicaTradeable[panel.Rows.Count];
        for (int i = 0; i < panel.Rows.Count; i++)
        {
            var row = panel.Rows[i];
            var display = CreateDisplayThing(row, out bool owned);
            if (owned) OwnedDisplayThings.Add(display);
            list[i] = new ReplicaTradeable(i, row, display, owned);
        }
        return list;
    }

    private static Pawn ResolveNegotiator(TradePanel panel)
    {
        if (panel.NegotiatorThingId > 0 &&
            ReplicaClientManager.TryResolveRemoteThing(panel.NegotiatorThingId, out var t) && t is Pawn p && !p.Destroyed)
            return p;
        if (ReplicaClientManager.ActiveMap?.mapPawns?.FreeColonistsSpawned?.FirstOrDefault() is { } fallback)
            return fallback;
        DisposeOwnedNegotiator();
        _ownedNegotiator = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist,
            Faction.OfPlayer, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true,
            canGeneratePawnRelations: false));
        ReplicaWorldIsolation.Mark(_ownedNegotiator);
        return _ownedNegotiator;
    }

    private static void ApplyHostCounts(TradePanel panel)
    {
        _suppressCountNotify = true;
        try
        {
            for (int i = 0; i < _tradeables.Length && i < panel.Counts.Length; i++)
            {
                if (_tradeables[i].CountToTransfer != panel.Counts[i])
                    _tradeables[i].ForceTo(panel.Counts[i]);
            }
        }
        finally { _suppressCountNotify = false; }
    }

    private static void Show()
    {
        // Never overwrite a real local trader merely because this player
        // is also subscribed to another colony.
        if (_panel == null || !Viewing(_key) || Find.WindowStack == null ||
            _dialog != null || Find.WindowStack.WindowOfType<Dialog_Trade>() != null) return;
        try
        {
            Pawn negotiator = ResolveNegotiator(_panel);
            _proxyTrader = new ReplicaProxyTrader(_panel);
            _buildingSession = true;
            var dialog = new ReplicaDialog(negotiator, _proxyTrader);
            ReplicaDeals.Add(TradeSession.deal, new object());
            TradeSession.giftMode = _panel.Gifts;
            DialogGiftsOnly(dialog) = false;
            dialog.forcePause = false;
            _tradeables = BuildTradeables(_panel);
            var list = DealTradeables(TradeSession.deal);
            list.Clear();
            list.AddRange(_tradeables);
            _dialog = dialog;
            ApplyHostCounts(_panel);
            Find.WindowStack.Add(dialog);
        }
        catch (Exception ex)
        {
            Close();
            Log.Error($"[RimSphere] 打开共管交易窗口失败：{ex}");
        }
        finally { _buildingSession = false; }
    }

    private static void RefreshDialog(TradePanel panel)
    {
        bool rebuild = _tradeables.Length != panel.Rows.Count ||
            (TradeSession.Active && TradeSession.giftMode != panel.Gifts) ||
            (_tradeables.Length > 0 && !ReferenceEquals(_tradeables[0].Row, panel.Rows[0]));
        _panel = panel;
        _proxyTrader?.Update(panel);
        if (_dialog == null || !IsActiveDialog(_dialog)) return;
        if (rebuild)
        {
            TradeSession.giftMode = panel.Gifts;
            _tradeables = BuildTradeables(panel);
            var list = DealTradeables(TradeSession.deal);
            list.Clear();
            list.AddRange(_tradeables);
            ApplyHostCounts(panel);
            Recache(_dialog);
            Changed(_dialog);
            return;
        }
        ApplyHostCounts(panel);
        Changed(_dialog);
    }

    internal static void HandleLocalCountChanged()
    {
        if (_suppressCountNotify || _panel == null || !IsReplicaSession) return;
        if (!Editable || Busy)
        {
            ApplyHostCounts(_panel);
            return;
        }
        for (int i = 0; i < _tradeables.Length && i < _panel.Counts.Length; i++)
        {
            int cur = _tradeables[i].CountToTransfer;
            if (cur == _panel.Counts[i]) continue;
            if (!Request("count", i, cur)) ApplyHostCounts(_panel);
            return;
        }
    }

    internal static void HandleLocalReset()
    {
        if (_panel == null || !IsReplicaSession) return;
        if (TradeSession.giftMode != _panel.Gifts)
        {
            TradeSession.giftMode = _panel.Gifts;
            if (!Request("gift")) RefreshDialog(_panel);
            return;
        }
        Request("reset");
    }

    internal static void HandleLocalAccept()
    {
        if (_panel == null || !IsReplicaSession) return;
        if (_panel.Gifts)
        {
            Messages.Message(RimText.Get("赠礼由房主最终确认。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        if (!Editable)
        {
            Messages.Message(RimText.Get("只读 · 需要房主开放小人控制和清单管理权限。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        Request("accept");
    }

    internal static void DrawReopen()
    {
        if (_panel == null || !Viewing(_key) || _dialog != null) return;
        if (Widgets.ButtonText(new Rect(Verse.UI.screenWidth - 164, 150, 154, 32), RimText.Get("返回共管交易")))
        {
            _hiddenByUser = false;
            Show();
        }
    }

    internal static void DrawStatusBadge(Rect inRect)
    {
        if (Editable && !Busy) return;
        string text = Busy ? RimText.Get("同步中…") : RimText.Get("共管只读");
        var oldFont = Text.Font;
        var oldAnchor = Text.Anchor;
        var oldColor = GUI.color;
        try
        {
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Busy ? new Color(1f, 0.9f, 0.45f) : new Color(0.95f, 0.65f, 0.45f);
            Widgets.Label(new Rect(inRect.width * 0.5f - 60f, 2f, 120f, 18f), text);
        }
        finally
        {
            Text.Font = oldFont;
            Text.Anchor = oldAnchor;
            GUI.color = oldColor;
        }
    }
}

[HarmonyPatch(typeof(Dialog_Trade), "CountToTransferChanged")]
internal static class Patch_ReplicaTradeDialog_CountChanged
{
    public static void Postfix(Dialog_Trade __instance)
    {
        if (ReplicaTradeClient.IsActiveDialog(__instance))
            ReplicaTradeClient.HandleLocalCountChanged();
    }
}

[HarmonyPatch(typeof(TradeDeal), nameof(TradeDeal.Reset))]
internal static class Patch_ReplicaTradeDeal_Reset
{
    private static readonly AccessTools.FieldRef<TradeDeal, List<Tradeable>> DealTradeables =
        AccessTools.FieldRefAccess<TradeDeal, List<Tradeable>>("tradeables");

    public static bool Prefix(TradeDeal __instance)
    {
        if (!ReplicaTradeClient.IsReplicaSession) return !ReplicaTradeClient.IsReplicaDeal(__instance);
        if (ReplicaTradeClient.BuildingSession)
        {
            DealTradeables(__instance).Clear();
            return false;
        }
        if (ReplicaTradeClient.IsActiveDeal(__instance)) ReplicaTradeClient.HandleLocalReset();
        return false;
    }
}

[HarmonyPatch(typeof(TradeDeal), nameof(TradeDeal.TryExecute))]
internal static class Patch_ReplicaTradeDeal_TryExecute
{
    public static bool Prefix(TradeDeal __instance, out bool actuallyTraded)
    {
        actuallyTraded = false;
        if (!ReplicaTradeClient.IsReplicaSession) return !ReplicaTradeClient.IsReplicaDeal(__instance);
        if (ReplicaTradeClient.IsActiveDeal(__instance)) ReplicaTradeClient.HandleLocalAccept();
        return false;
    }
}

[HarmonyPatch(typeof(TradeDeal), nameof(TradeDeal.UpdateCurrencyCount))]
internal static class Patch_ReplicaTradeDeal_UpdateCurrency
{
    public static bool Prefix(TradeDeal __instance) =>
        !ReplicaTradeClient.IsReplicaSession && !ReplicaTradeClient.IsReplicaDeal(__instance);
}

[HarmonyPatch(typeof(FactionGiftUtility), nameof(FactionGiftUtility.GetGoodwillChange), new[] { typeof(List<Tradeable>), typeof(Faction) })]
internal static class Patch_ReplicaTradeGiftGoodwill
{
    public static bool Prefix(ref int __result)
    {
        if (!ReplicaTradeClient.IsReplicaSession || ReplicaTradeClient.CurrentPanel is not { } p) return true;
        __result = p.Goodwill;
        return false;
    }
}

[HarmonyPatch(typeof(Tradeable), nameof(Tradeable.PriceTypeFor))]
internal static class Patch_ReplicaTradeablePriceType
{
    public static bool Prefix(Tradeable __instance, TradeAction action, ref PriceType __result)
    {
        if (__instance is not ReplicaTradeClient.ReplicaTradeable rt) return true;
        __result = (PriceType)(action == TradeAction.PlayerBuys ? rt.Row.PriceTypeBuy : rt.Row.PriceTypeSell);
        return false;
    }
}
