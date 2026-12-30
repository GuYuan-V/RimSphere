using RimSphere.Client.Combat;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace RimSphere.Client.Transfer;

// One outstanding operation per colony. Keep the debit and the serialized
// original request together so a reconnect retries the same nonce, not a
// second sale or a second payment. Skipping a response must never mint silver.
public sealed class ExchangeLedger : GameComponent
{
    private Dictionary<int, string> _uids = new();
    private string _request = "", _endpoint = "", _owner = "";
    private int _homeId = -1;
    private long _nextRetry;
    private List<Thing>? _originals;
    // A linked pawn can be referenced from a colonist's social tracker even
    // after settlement. Keep the local identity out of world simulation and
    // encounter selection, but reachable by Scribe. Never send this graph.
    private Dictionary<string, Pawn> _linkedPawns = new();

    public ExchangeLedger(Game game) { }

    private static ExchangeLedger? Active => Current.Game?.GetComponent<ExchangeLedger>();
    private bool IsPending => _request.Length > 0;
    private bool IsSameAccount => _owner == RimSphereRuntime.LocalPlayerId &&
        string.Equals(_endpoint, RimSphereRuntime.ConnectionAddress, StringComparison.OrdinalIgnoreCase);

    public override void ExposeData()
    {
        Scribe_Collections.Look(ref _uids, "pawnUids", LookMode.Value, LookMode.Value);
        _uids ??= new();
        Scribe_Values.Look(ref _request, "pending", "");
        Scribe_Values.Look(ref _homeId, "home", -1);
        Scribe_Values.Look(ref _owner, "owner", "");
        Scribe_Values.Look(ref _endpoint, "endpoint", "");
        Scribe_Collections.Look(ref _linkedPawns, "linkedExchangePawns", LookMode.Value, LookMode.Deep);
        _linkedPawns ??= new();
    }

    private static string LocalKey(string uid, byte[] payload) =>
        RimSphereRuntime.ConnectionAddress + "/" + RimSphereRuntime.LocalPlayerId + "/" + uid + "/" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));

    private Pawn? LinkedPawn(string uid, byte[] payload)
    {
        if (!_linkedPawns.TryGetValue(LocalKey(uid, payload), out var pawn) || pawn == null) return null;
        if (pawn.Destroyed || pawn.Spawned || pawn.holdingOwner != null || Find.WorldPawns.Contains(pawn))
            throw new InvalidOperationException(RimText.Get("挂单角色已在其他位置，不能再次空投。"));
        return pawn;
    }

    // Only a cancellation or rejected delivery carries the original payload
    // back from the exchange. A later purchase must use the seller's new state.
    internal static Pawn ReceivePawn(TransferDeliverPacket delivery)
    {
        string uid = delivery.PawnUids.Single();
        if (delivery.FromPlayerId == "EXCHANGE" && Active?.LinkedPawn(uid, delivery.PayloadBlob) is Pawn pawn)
            return pawn;
        return ScribeTransferPacker.UnpackExchangePawn(delivery.PayloadBlob, uid);
    }

    internal static void CompleteReturn(TransferDeliverPacket delivery)
    {
        if (delivery.FromPlayerId == "EXCHANGE")
            Active?._linkedPawns.Remove(LocalKey(delivery.PawnUids.Single(), delivery.PayloadBlob));
    }

    public static string PawnUid(Pawn pawn) =>
        Active?._uids.TryGetValue(pawn.thingIDNumber, out string? uid) == true ? uid :
            $"{RimSphereRuntime.LocalPlayerId}_p_{pawn.thingIDNumber}";

    public static void Bind(Pawn pawn, string uid)
    {
        if (Active is not { } ledger || string.IsNullOrWhiteSpace(uid)) return;
        ledger._uids[pawn.thingIDNumber] = uid;
    }

    internal static string PendingHint =>
        Active is not { IsPending: true } ledger ? "" : ledger.IsSameAccount
            ? RimText.Get("正在核对上次交易，请等待服务器确认。")
            : RimText.Get("有未完成的交易，请用原账号连接原服务器核对。");

    internal static bool LocalMap(Map? home) =>
        home is { IsPlayerHome: true, Disposed: false } && !ReplicaClientManager.IsReplicaMap(home) &&
        !ReplicaClientManager.ShouldIsolatePureCoopReplica &&
        RimSphereRuntime.ActiveMode == PlayMode.Independent;

    private static bool Ready => Current.ProgramState == ProgramState.Playing && !RimSphereRuntime.WaitingForSave &&
        Scribe.mode == LoadSaveMode.Inactive && RimSphereRuntime.IsConnected &&
        !ReplicaClientManager.ShouldIsolatePureCoopReplica && RimSphereRuntime.ActiveMode == PlayMode.Independent;

    public static bool CanOffer(Pawn p, Map map)
    {
        if (!LocalMap(map) || !p.Spawned || p.Map != map || p.Dead || p.Downed || p.InMentalState ||
            p.Drafted || p.CarriedBy != null || p.carryTracker?.CarriedThing != null || p.GetLord() != null ||
            p.IsQuestLodger() || p.questTags?.Count > 0 ||
            PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _) ||
            WarClientManager.TryGetInvader(p.thingIDNumber, out _)) return false;
        if (p.RaceProps.Animal) return p.IsColonyAnimal;
        if (!p.RaceProps.Humanlike) return false;
        if (p.IsSlaveOfColony || p.IsPrisonerOfColony) return true;
        return p.IsFreeNonSlaveColonist && p.IsColonistPlayerControlled &&
            map.mapPawns.FreeColonistsSpawned.Any(other => other != p && other.IsFreeNonSlaveColonist &&
                !other.IsQuestLodger() && !PawnTransferService.TryGetGuestOwner(other.thingIDNumber, out _));
    }

    internal static IEnumerable<Thing> BeaconItems(Map map) => TradeUtility.AllLaunchableThingsForTrade(map)
        .Where(t => t is not null and not Pawn && t.Spawned && t.Map == map && t.def != ThingDefOf.Silver);

    private static bool Reject(string message)
    {
        Messages.Message(message, MessageTypeDefOf.RejectInput, false);
        return false;
    }

    // Reserve goods before submitting an offer.
    internal static bool Post(List<Thing> selected, int price, string recipient)
    {
        if (Active is not { } ledger || !Ready || !LocalMap(Find.CurrentMap))
            return Reject(RimText.Get("请先在自己的基地打开交易所。"));
        if (ledger.IsPending) return Reject(PendingHint);
        if (selected.Count == 0 || selected.Distinct().Count() != selected.Count)
            return Reject(RimText.Get("请选择有效的挂单内容。"));
        if (price is < 0 or > 10000000 || (price == 0 && string.IsNullOrEmpty(recipient)) ||
            string.Equals(recipient, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            return Reject(RimText.Get("公开交易需定价 1 到 1000 万银。赠送时请指定其他玩家。"));

        Map home = Find.CurrentMap;
        var post = new ExchangePostPacket
        {
            ClientNonce = Guid.NewGuid().ToString("N"), TargetPlayerId = recipient, PriceSilver = price
        };
        try
        {
            int marketValue;
            string summary;
            if (selected.Count == 1 && selected[0] is Pawn p)
            {
                if (!CanOffer(p, home)) return Reject(RimText.Get("角色状态已改变或不符合转让条件，请重新选择。"));
                post.PawnUid = PawnUid(p);
                post.PayloadBlob = ScribeTransferPacker.PackExchangePawn(p, out marketValue, out summary);
            }
            else
            {
                var available = BeaconItems(home).ToHashSet();
                if (!selected.All(available.Contains)) return Reject(RimText.Get("物资已移动、被使用或不在信标范围内，请重新选择。"));
                post.PayloadBlob = ScribeTransferPacker.PackItems(selected, out marketValue, out summary);
            }
            post.MarketValue = marketValue;
            post.Summary = summary;
            ledger.Begin(post, home);
            ledger._originals = selected.ToList();
            foreach (var thing in selected)
            {
                if (thing is Pawn pawn)
                {
                    pawn.jobs?.StopAll();
                    pawn.ownership?.UnclaimAll();
                }
                thing.DeSpawn();
                if (thing is Pawn former && Find.WorldPawns.Contains(former)) Find.WorldPawns.RemovePawn(former);
                if (thing is Pawn linked && linked.relations?.RelatedToAnyoneOrAnyoneRelatedToMe == true)
                    ledger._linkedPawns.Add(LocalKey(post.PawnUid, post.PayloadBlob), linked);
            }
        }
        catch (Exception e)
        {
            if (ledger.IsPending) ledger.Reverse(home, post);
            return Reject(RimText.Get("无法挂单。") + e.Message);
        }
        ledger.Send(post);
        return true;
    }

    internal static bool Buy(ExchangeOfferDto offer)
    {
        if (Active is not { } ledger || !Ready || !LocalMap(Find.CurrentMap))
            return Reject(RimText.Get("请先回到自己的基地领取或购买。"));
        if (ledger.IsPending) return Reject(PendingHint);
        var buyer = RimSphereRuntime.LocalPlayerId;
        if (offer.PriceSilver is < 0 or > 10000000 ||
            !RimSphereRuntime.ExchangeOffers.Any(o => o.OfferId == offer.OfferId && o.PriceSilver == offer.PriceSilver) ||
            string.Equals(offer.SellerPlayerId, buyer, StringComparison.OrdinalIgnoreCase) ||
            (offer.TargetPlayerId.Length != 0 && !string.Equals(offer.TargetPlayerId, buyer, StringComparison.OrdinalIgnoreCase)))
            return Reject(RimText.Get("该挂单已失效或仅限指定买家接收。"));

        Map home = Find.CurrentMap;
        if (offer.PriceSilver > 0 && !TradeUtility.ColonyHasEnoughSilver(home, offer.PriceSilver))
            return Reject(string.Format(RimText.Get("交易信标范围内白银不足，需要 {0} 银。"), offer.PriceSilver));

        var buy = new ExchangeBuyPacket
        {
            ClientNonce = Guid.NewGuid().ToString("N"), OfferId = offer.OfferId, PriceSilver = offer.PriceSilver
        };
        try
        {
            ledger.Begin(buy, home);
            if (offer.PriceSilver > 0) TradeUtility.LaunchSilver(home, offer.PriceSilver);
        }
        catch (Exception ex)
        {
            ledger.Clear();
            return Reject(RimText.Get("交易扣款失败。") + ex.Message);
        }
        ledger.Send(buy);
        return true;
    }

    private void Begin(IPacket packet, Map map)
    {
        using var writer = new BinaryPackWriter();
        writer.WriteBool(packet is ExchangePostPacket);
        packet.Write(writer);
        if (writer.Length > ProtocolConstants.MaxControlPayloadBytes)
            throw new InvalidDataException(RimText.Get("本次交易内容过多，请分批提交。"));
        _request = Convert.ToBase64String(writer.WrittenSpan);
        _endpoint = RimSphereRuntime.ConnectionAddress;
        _owner = RimSphereRuntime.LocalPlayerId;
        _homeId = map.uniqueID;
        RimSphereRuntime.OnlineSave?.MarkTransfer();
    }

    private void Send(IPacket packet)
    {
        _nextRetry = Environment.TickCount64 + 10000;
        try
        {
            if (RimSphereRuntime.Transport.Send(packet)) return;
        }
        catch (Exception e) { RimSphereLog.Warn("EXCHANGE", e.Message); }
        Messages.Message(RimText.Get("交易等待服务器确认，重新连接后将重试原请求。"), MessageTypeDefOf.NeutralEvent, false);
    }

    private IPacket ReadRequest()
    {
        var reader = new BinaryPackReader(Convert.FromBase64String(_request));
        return reader.ReadBool() ? ExchangePostPacket.Read(ref reader) : ExchangeBuyPacket.Read(ref reader);
    }

    public override void GameComponentUpdate()
    {
        if (!IsPending || Environment.TickCount64 < _nextRetry || !Ready || !IsSameAccount) return;
        _nextRetry = Environment.TickCount64 + 10000;
        try { Send(ReadRequest()); }
        catch (Exception ex) { RimSphereLog.Warn("EXCHANGE", "未决挂单读取失败。" + ex.Message); }
    }

    private void Clear()
    {
        _request = _owner = _endpoint = "";
        _homeId = -1;
        _originals = null;
        RimSphereRuntime.OnlineSave?.MarkTransfer();
    }

    // Restore only the exact local debit and only for the matching failed request.
    // The server separately delivers refunds if a successful purchase later fails.
    private void Reverse(Map home, IPacket packet)
    {
        List<Thing> goods = packet switch
        {
            ExchangeBuyPacket buy => ScribeTransferPacker.MakeSilverStacks(buy.PriceSilver),
            _ when _originals != null => _originals.Where(t => !t.Spawned && !t.Destroyed).ToList(),
            ExchangePostPacket { PawnUid.Length: > 0 } post =>
                [LinkedPawn(post.PawnUid, post.PayloadBlob) ??
                    ScribeTransferPacker.UnpackExchangePawn(post.PayloadBlob, post.PawnUid)],
            ExchangePostPacket post => ScribeTransferPacker.UnpackItems(post.PayloadBlob),
            _ => throw new InvalidOperationException()
        };
        if (goods.Count > 0)
            DropPodUtility.DropThingsNear(DropCellFinder.TradeDropSpot(home), home, goods, openDelay: 40,
                leaveSlag: false, canRoofPunch: false, forbid: false);
        if (packet is ExchangePostPacket { PawnUid.Length: > 0 } undone &&
            _linkedPawns.TryGetValue(LocalKey(undone.PawnUid, undone.PayloadBlob), out var original) &&
            goods.Contains(original))
            _linkedPawns.Remove(LocalKey(undone.PawnUid, undone.PayloadBlob));
        Clear();
    }

    internal static void Handle(ExchangeActionResultPacket result)
    {
        if (result.ClientNonce.Length != 0)
        {
            if (Active is not { IsPending: true } ledger || !ledger.IsSameAccount) return;
            try
            {
                var request = ledger.ReadRequest();
                if (result.ClientNonce != (request is ExchangePostPacket post ? post.ClientNonce :
                        ((ExchangeBuyPacket)request).ClientNonce)) return;
                if (result.Success) ledger.Clear();
                else
                {
                    var home = Find.Maps.FirstOrDefault(m => m.uniqueID == ledger._homeId && LocalMap(m))
                        ?? Find.Maps.FirstOrDefault(LocalMap);
                    if (home == null) return;
                    ledger.Reverse(home, request);
                }
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("EXCHANGE", "交易恢复未完成，将重试。" + ex);
                return;
            }
        }
        Messages.Message(RimText.Received(result.Message), result.Success ? MessageTypeDefOf.PositiveEvent :
            MessageTypeDefOf.RejectInput, false);
    }
}
