using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Transfer;

// Delivery identities belong to a save. Never infer a destination from the camera.
public sealed class DeliveryLedger : GameComponent
{
    private HashSet<string> _received = new();
    private Dictionary<string,string> _pending = new();
    private long _nextSend;
    public DeliveryLedger(Game game) { }
    private static DeliveryLedger? Active => Current.Game?.GetComponent<DeliveryLedger>();
    private static string Scope => RimSphereRuntime.ConnectionAddress + "/" + RimSphereRuntime.LocalPlayerId + "/";
    public override void ExposeData()
    {
        Scribe_Collections.Look(ref _received, "rsReceivedDeliveries", LookMode.Value);
        Scribe_Collections.Look(ref _pending, "rsPendingCargo", LookMode.Value, LookMode.Value);
        _received ??= new();
        _pending ??= new();
    }

    internal static bool Received(string id) => Active?._received.Contains(Scope + id) == true;
    internal static void Confirm(string id)
    {
        if (Active?._received.Add(Scope + id) == true) RimSphereRuntime.OnlineSave?.MarkTransfer();
        RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = id, Accepted = true });
    }

    internal static string Address(string key, int layer, int tile) =>
        $"site|{layer}|{tile}|{key}";

    internal static Map? Target(TransferDeliverPacket p)
    {
        var homes = Find.Maps.Where(m => !m.Disposed && m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (p.Kind != TransferKind.GiftItems || !p.TargetSettlementKey.StartsWith("site|", StringComparison.Ordinal))
            return homes.FirstOrDefault();
        var parts = p.TargetSettlementKey.Split('|', 4);
        if (parts.Length != 4 || !int.TryParse(parts[1], out var layer) || !int.TryParse(parts[2], out var tile) ||
            !string.Equals(Current.Game.GetComponent<RimSphereGameComponent>().SettlementKey, parts[3], StringComparison.OrdinalIgnoreCase))
            return null;
        return homes.FirstOrDefault(m => m.Tile.Valid && m.Tile.Layer.LayerID == layer && m.Tile.tileId == tile);
    }

    internal static void Queue(TransferPreparePacket packet)
    {
        var book = Active ?? throw new InvalidOperationException(RimText.Get("无法登记空投。"));
        using var writer = new BinaryPackWriter();
        packet.Write(writer);
        if (writer.Length > ProtocolConstants.MaxControlPayloadBytes)
            throw new InvalidDataException(RimText.Get("物资数据过大，请分批空投。"));
        book._pending.Add(Scope + packet.ClientNonce, Convert.ToBase64String(writer.WrittenSpan));
        book._nextSend = 0;
        RimSphereRuntime.OnlineSave?.MarkTransfer();
    }

    private static TransferPreparePacket Read(string data)
    {
        var reader = new BinaryPackReader(Convert.FromBase64String(data));
        return TransferPreparePacket.Read(ref reader);
    }

    public override void GameComponentUpdate()
    {
        if (_pending.Count == 0 || Environment.TickCount64 < _nextSend || !RimSphereRuntime.IsConnected ||
            RimSphereRuntime.WaitingForSave || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            RimSphereRuntime.ActiveMode != PlayMode.Independent) return;
        _nextSend = Environment.TickCount64 + 10000;
        foreach (var pair in _pending.ToArray())
        {
            if (!pair.Key.StartsWith(Scope, StringComparison.Ordinal)) continue;
            try { RimSphereRuntime.Transport.Send(Read(pair.Value)); }
            catch (Exception e) { RimSphereLog.Warn("TRANSFER", "待确认空投重试失败 " + e.Message); }
        }
    }

    // Reconcile the transfer receipt with the pending shipment.
    internal static bool Result(TransferResultPacket result)
    {
        var book = Active;
        string key = Scope + result.ClientNonce;
        if (book == null || !book._pending.TryGetValue(key, out string? bytes)) return false;
        if (result.State == TransferState.Rejected)
        {
            var map = ReplicaClientManager.GetLocalHomeMap();
            if (map == null) return true;
            try
            {
                var request = Read(bytes);
                bool isReturn = request.Kind == TransferKind.PawnReturn;
                bool personnel = isReturn || request.Kind is TransferKind.VisitSupportPawns or TransferKind.RaidReinforcePawns;
                var items = personnel
                    ? ScribeTransferPacker.UnpackPawns(request.PayloadBlob, Faction.OfPlayer).Cast<Thing>().ToList()
                    : ScribeTransferPacker.UnpackItems(request.PayloadBlob);
                if (personnel && request.PawnUids.Count != items.Count) return true;
                if (items.Count == 0) return true;
                DropPodUtility.DropThingsNear(DropCellFinder.TradeDropSpot(map), map, items,
                    openDelay: 40, leaveSlag: false, canRoofPunch: false, forbid: false);
                if (personnel)
                {
                    for (int i = 0; i < items.Count; ++i)
                    {
                        var p = (Pawn)items[i];
                        var uid = request.PawnUids[i];
                        if (!isReturn) ExchangeLedger.Bind(p, uid);
                        else PawnTransferService.GetHostedGuests().Add(new HostedGuestRecord
                        {
                            PawnUid = uid, LocalThingId = p.thingIDNumber, OwnerPlayerId = request.TargetPlayerId,
                            OwnerName = RimSphereRuntime.Players.FirstOrDefault(a => a.PlayerId == request.TargetPlayerId)?.DisplayName
                                ?? request.TargetPlayerId, HostCanControl = request.HostCanControl
                        });
                    }
                    if (!isReturn) PawnTransferService.GetAwayPawns().RemoveAll(a => request.PawnUids.Contains(a.PawnUid));
                }
            }
            catch (Exception e)
            {
                RimSphereLog.Warn("TRANSFER", "已保留未退回的货物 " + e.Message);
                return true;
            }
        }
        book._pending.Remove(key);
        RimSphereRuntime.OnlineSave?.MarkTransfer();
        string status = result.State switch
        {
            TransferState.Rejected => string.Format(RimText.Get("此次派送未获受理，已退回本基地。{0}"), RimText.Received(result.Reason)),
            TransferState.Aborted => RimText.Get("投递未成功，服务器已安排退回。"),
            TransferState.Committed => RimText.Get("对方已签收空投。"),
            _ => RimText.Get("服务器已接收空投，等待收件。可在交易所查看物流记录。")
        };
        Messages.Message(status, result.State is TransferState.Rejected or TransferState.Aborted
            ? MessageTypeDefOf.RejectInput : MessageTypeDefOf.NeutralEvent, false);
        return true;
    }
}
