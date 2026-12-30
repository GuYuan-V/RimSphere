using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Transfer;

public sealed class AwayPawnRecord : IExposable
{
    public string PawnUid = string.Empty;
    public string DisplayName = string.Empty;
    public string TargetPlayerId = string.Empty;
    public string TargetSettlementKey = string.Empty;
    public string TargetColonyName = string.Empty;
    public int BackupIndex = -1;
    public string BackupPayloadBase64 = string.Empty;
    public bool HostCanControl;

    public void ExposeData()
    {
        Scribe_Values.Look(ref PawnUid, "uid", string.Empty);
        Scribe_Values.Look(ref DisplayName, "name", string.Empty);
        Scribe_Values.Look(ref TargetPlayerId, "targetPlayerId", string.Empty);
        Scribe_Values.Look(ref TargetSettlementKey, "targetStl", string.Empty);
        Scribe_Values.Look(ref TargetColonyName, "targetName", string.Empty);
        Scribe_Values.Look(ref BackupIndex, "backupIndex", -1);
        Scribe_Values.Look(ref BackupPayloadBase64, "backup", string.Empty);
        Scribe_Values.Look(ref HostCanControl, "hostCtrl", false);
    }
}

public sealed class HostedGuestRecord : IExposable
{
    public string PawnUid = string.Empty;
    public string OwnerPlayerId = string.Empty;
    public string OwnerName = string.Empty;
    public int LocalThingId;
    public bool HostCanControl;

    public void ExposeData()
    {
        Scribe_Values.Look(ref PawnUid, "uid", string.Empty);
        Scribe_Values.Look(ref OwnerPlayerId, "ownerId", string.Empty);
        Scribe_Values.Look(ref OwnerName, "ownerName", string.Empty);
        Scribe_Values.Look(ref LocalThingId, "localId", 0);
        Scribe_Values.Look(ref HostCanControl, "hostCtrl", false);
    }
}

/// <summary>
/// Manages cross-colony pawn transfers (Visit/Cohabit/Raid Reinforcement/Return),
/// offline revocation cleanup, gifts, and asynchronous exchange market execution.
/// </summary>
public static class PawnTransferService
{
    private sealed record PendingOutbound(string ClientNonce, TransferKind Kind, List<string> PawnUids, byte[] BackupPayload);

    private static readonly Dictionary<string, PendingOutbound> PendingOutbounds = new();

    public static List<AwayPawnRecord> GetAwayPawns() =>
        Current.Game?.GetComponent<RimSphereGameComponent>()?.AwayPawns ?? new List<AwayPawnRecord>();

    public static List<HostedGuestRecord> GetHostedGuests() =>
        Current.Game?.GetComponent<RimSphereGameComponent>()?.HostedGuests ?? new List<HostedGuestRecord>();

    public static bool TryGetGuestOwner(int localPawnThingId, out HostedGuestRecord record)
    {
        foreach (var g in GetHostedGuests())
        {
            if (g.LocalThingId == localPawnThingId)
            {
                record = g;
                return true;
            }
        }
        record = null!;
        return false;
    }

    public static bool HasAwayPawnsAt(string settlementKey) =>
        !string.IsNullOrEmpty(settlementKey) &&
        GetAwayPawns().Any(a => string.Equals(a.TargetSettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase));

    public static bool GetAwayHostCanControl(string settlementKey) =>
        GetAwayPawns().Any(a => string.Equals(a.TargetSettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase) && a.HostCanControl);

    public static void SetAwayHostCanControl(string targetSettlementKey, bool hostCanControl)
    {
        if (!RimSphereRuntime.IsConnected || string.IsNullOrEmpty(targetSettlementKey)) return;
        var away = GetAwayPawns()
            .Where(a => string.Equals(a.TargetSettlementKey, targetSettlementKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (away.Count == 0) return;

        foreach (var rec in away)
            rec.HostCanControl = hostCanControl;

        RimSphereRuntime.Transport.Send(new SupportControlPacket
        {
            TargetSettlementKey = targetSettlementKey,
            OwnerPlayerId = RimSphereRuntime.LocalPlayerId,
            PawnUids = away.Select(a => a.PawnUid).ToList(),
            HostCanControl = hostCanControl
        });
        Messages.Message(
            hostCanControl
                ? RimText.Get("已允许对方共同操控你派出的支援小人（你仍可同时操控）。")
                : RimText.Get("已收回对方操控权，支援小人当前仅由我方操控。"),
            MessageTypeDefOf.NeutralEvent, false);
    }

    public static void OnSupportControlUpdated(SupportControlPacket pkt)
    {
        if (string.IsNullOrEmpty(pkt.OwnerPlayerId)) return;
        var guests = GetHostedGuests();
        int changed = 0;
        string ownerName = pkt.OwnerPlayerId;
        foreach (var g in guests)
        {
            if (!string.Equals(g.OwnerPlayerId, pkt.OwnerPlayerId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (pkt.PawnUids.Count > 0 && !pkt.PawnUids.Contains(g.PawnUid))
                continue;
            g.HostCanControl = pkt.HostCanControl;
            ownerName = string.IsNullOrEmpty(g.OwnerName) ? ownerName : g.OwnerName;
            changed++;
        }
        if (changed > 0)
        {
            Messages.Message(
                pkt.HostCanControl
                    ? string.Format(RimText.Get("{0} 已允许你共同操控其 {1} 名支援小人。"), ownerName, changed)
                    : string.Format(RimText.Get("{0} 已关闭共同操控，其 {1} 名支援小人当前仅由原主人操控。"), ownerName, changed),
                MessageTypeDefOf.NeutralEvent, false);
        }
    }

    // Package loaded support units for the destination colony.
    public static bool DispatchLoadedSupport(
        string targetPlayerId,
        string targetSettlementKey,
        string targetColonyName,
        List<Pawn> pawns,
        List<Thing> cargoItems,
        TransferKind pawnKind,
        bool hostCanControl,
        bool autoOpenReplica = true, string? cargoAddress = null)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected) return false;
        if (pawns.Count == 0 && cargoItems.Count == 0) return false;
        if (RimSphereRuntime.ActiveMode != PlayMode.Independent || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            pawns.Distinct().Count() != pawns.Count || pawns.Any(p => p.Dead || p.Faction != Faction.OfPlayer ||
                TryGetGuestOwner(p.thingIDNumber, out _) || p.Spawned && !ExchangeLedger.LocalMap(p.Map)) ||
            pawns.Count > 0 && pawnKind is not (TransferKind.VisitSupportPawns or TransferKind.RaidReinforcePawns)) return false;

        bool sentAny = false;
        TransferPreparePacket? cargo = null;
        try
        {
            if (cargoItems.Count > 0)
            {
                if (cargoItems.Distinct().Count() != cargoItems.Count || cargoItems.Any(t => t is Pawn || t.Destroyed || t.Spawned)) return false;
                var payload = ScribeTransferPacker.PackItems(cargoItems, out int value, out string contents);
                if (payload.Length > ProtocolConstants.MaxControlPayloadBytes - 8192) return false;
                cargo = new TransferPreparePacket
                {
                    ClientNonce = Guid.NewGuid().ToString("N"), Kind = TransferKind.GiftItems,
                    TargetPlayerId = targetPlayerId, TargetSettlementKey = cargoAddress ?? targetSettlementKey,
                    DeclaredMarketValue = value, Summary = contents, PayloadBlob = payload
                };
            }
            if (pawns.Count > 0)
            {
                var pawnUids = pawns.Select(ExchangeLedger.PawnUid).ToList();
                byte[] packed = ScribeTransferPacker.PackPawns(pawns, out int mv, out string summary);
                string nonce = Guid.NewGuid().ToString("N");
                string backupB64 = Convert.ToBase64String(packed);

                DeliveryLedger.Queue(new TransferPreparePacket
                {
                    ClientNonce = nonce,
                    Kind = pawnKind,
                    TargetPlayerId = targetPlayerId,
                    TargetSettlementKey = targetSettlementKey,
                    PawnUids = pawnUids,
                    DeclaredMarketValue = mv,
                    Summary = summary,
                    PayloadBlob = packed,
                    HostCanControl = hostCanControl
                });
                var comp = Current.Game.GetComponent<RimSphereGameComponent>();
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    comp.AwayPawns.Add(new AwayPawnRecord
                    {
                        PawnUid = pawnUids[i],
                        DisplayName = p.LabelShortCap ?? "Colonist",
                        TargetPlayerId = targetPlayerId,
                        TargetSettlementKey = targetSettlementKey,
                        TargetColonyName = targetColonyName,
                        BackupIndex = i, BackupPayloadBase64 = backupB64,
                        HostCanControl = hostCanControl
                    });
                    if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
                    if (Find.WorldPawns != null && Find.WorldPawns.Contains(p))
                        Find.WorldPawns.RemovePawn(p);
                }

                sentAny = true;
                string modeHint = hostCanControl ? RimText.Get("允许对方共同操控") : RimText.Get("仅我方操控");
                Messages.Message(string.Format(RimText.Get("已派出 {0} 前往「{1}」（{2}）。"), summary, targetColonyName, modeHint), MessageTypeDefOf.PositiveEvent, false);
            }

            if (cargo != null)
            {
                DeliveryLedger.Queue(cargo);
                cargo = null;
                sentAny = true;
                Messages.Message(string.Format(RimText.Get("发往「{0}」的物资正在等待服务器确认。"), targetColonyName), MessageTypeDefOf.NeutralEvent, false);
            }

            Find.ColonistBar?.MarkColonistsDirty();
            if (autoOpenReplica && pawns.Count > 0)
            {
                Current.Game.GetComponent<DeliveryLedger>().GameComponentUpdate();
                if (ReplicaClientManager.HasActiveReplica &&
                    string.Equals(ReplicaClientManager.ActiveSettlementKey, targetSettlementKey, StringComparison.OrdinalIgnoreCase))
                    ReplicaClientManager.SwitchToReplicaMap();
                else
                    ReplicaClientManager.SubscribeToColony(targetSettlementKey, requestControl: true);
            }

            return sentAny;
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.Transfer] DispatchLoadedSupport failed: {ex}");
            Messages.Message(string.Format(RimText.Get("载具支援发送失败：{0}"), ex.Message), MessageTypeDefOf.RejectInput, false);
            if (sentAny && cargo != null && ReplicaClientManager.GetLocalHomeMap() is { } origin)
                DropPodUtility.DropThingsNear(DropCellFinder.TradeDropSpot(origin), origin, cargoItems, forbid: false);
            return sentAny;
        }
    }

    public static bool DispatchPawns(
        string targetPlayerId,
        string targetSettlementKey,
        string targetColonyName,
        List<Pawn> pawns,
        TransferKind kind,
        bool autoOpenReplica = true,
        bool hostCanControl = false)
    {
        if (pawns.Count == 0 || pawns.Any(p => !p.Spawned || !ExchangeLedger.LocalMap(p.Map))) return false;
        return DispatchLoadedSupport(targetPlayerId, targetSettlementKey, targetColonyName,
            pawns, [], kind, hostCanControl, autoOpenReplica);
    }

    public static bool RestoreAwayPawnsFromBackupLocally(string targetSettlementKey, string message,
        IReadOnlyCollection<string>? approved = null)
    {
        var home = ReplicaClientManager.GetLocalHomeMap();
        if (home == null || string.IsNullOrEmpty(targetSettlementKey)) return false;
        var groups = GetAwayPawns().Where(a => string.Equals(a.TargetSettlementKey, targetSettlementKey,
            StringComparison.OrdinalIgnoreCase)).GroupBy(a => a.BackupPayloadBase64).ToList();
        bool any = false;
        foreach (var group in groups)
        {
            var records = group.ToList();
            if (approved != null && !records.Any(a => approved.Contains(a.PawnUid))) continue;
            try
            {
                var unpacked = ScribeTransferPacker.UnpackPawns(Convert.FromBase64String(group.Key), Faction.OfPlayer);
                var returning = new List<Thing>();
                var restored = new List<AwayPawnRecord>();
                for (int i = 0; i < records.Count; i++)
                {
                    var record = records[i];
                    if (approved != null && !approved.Contains(record.PawnUid)) continue;
                    // Legacy groups without indexes are recoverable only while still complete.
                    int index = record.BackupIndex < 0 && records.Count == unpacked.Count ? i : record.BackupIndex;
                    if (index < 0 || index >= unpacked.Count || returning.Contains(unpacked[index]))
                        throw new InvalidDataException(RimText.Get("无法核对出发人员，已保留原备份。"));
                    var pawn = unpacked[index];
                    ExchangeLedger.Bind(pawn, record.PawnUid);
                    returning.Add(pawn);
                    restored.Add(record);
                }
                if (returning.Count == 0) continue;
                DropPodUtility.DropThingsNear(DropCellFinder.TradeDropSpot(home), home, returning, openDelay: 60,
                    leaveSlag: false, canRoofPunch: false, forbid: false);
                foreach (var record in restored) GetAwayPawns().Remove(record);
                any = true;
            }
            catch (Exception ex)
            {
                RimSphereLog.Warn("TRANSFER", "召回失败，已保留出发备份 " + ex.Message);
                Messages.Message(RimText.Get("召回无法完成，已保留出发备份。"), MessageTypeDefOf.RejectInput, false);
            }
        }
        if (!any) return false;
        RimSphereRuntime.OnlineSave?.MarkTransfer();
        Find.ColonistBar?.MarkColonistsDirty();
        if (!string.IsNullOrEmpty(message)) Messages.Message(message, MessageTypeDefOf.NeutralEvent, false);
        return true;
    }

    public static void RequestRecallAwayPawns(string targetSettlementKey, bool emergencyOffline = false)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected) return;
        var away = GetAwayPawns().Where(a => string.Equals(a.TargetSettlementKey, targetSettlementKey, StringComparison.OrdinalIgnoreCase)).ToList();
        if (away.Count == 0) return;

        if (!RimSphereRuntime.Transport.Send(new PawnReturnRequestPacket
        {
            SettlementKey = targetSettlementKey,
            OwnerPlayerId = RimSphereRuntime.LocalPlayerId,
            PawnUids = away.Select(a => a.PawnUid).ToList(),
            IsEmergencyOfflineRecall = emergencyOffline
        }))
        {
            Messages.Message(RimText.Get("连接暂时不可用，召回未发出。"), MessageTypeDefOf.RejectInput, false);
            return;
        }

        if (emergencyOffline)
        {
            Messages.Message(RimText.Get("已请求紧急召回，等待服务器核对人物归属。"), MessageTypeDefOf.NeutralEvent, false);
        }
        else
        {
            Messages.Message(RimText.Get("已向宿主机发送归队请求，对方将打包你小人的最新伤势、经验与战利品送回。"), MessageTypeDefOf.NeutralEvent, false);
        }
    }

    // Route visiting units back to their original colony.
    public static void SendGuestsBackToOwner(string ownerPlayerId, List<string>? filterUids = null)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected) return;
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return;

        var guests = GetHostedGuests()
            .Where(g => string.Equals(g.OwnerPlayerId, ownerPlayerId, StringComparison.OrdinalIgnoreCase)
                        && (filterUids == null || filterUids.Count == 0 || filterUids.Contains(g.PawnUid)))
            .ToList();

        if (guests.Count == 0) return;

        var livingPawns = new List<Pawn>();
        var returningUids = new List<string>();
        foreach (var rec in guests)
        {
            Pawn? p = home.mapPawns.AllPawnsSpawned.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId);
            if (p == null)
            {
                p = home.mapPawns.AllPawns.FirstOrDefault(x =>
                    x.thingIDNumber == rec.LocalThingId &&
                    x.ParentHolder is Pawn_CarryTracker carrier &&
                    carrier.pawn?.Map == home);
                if (p?.ParentHolder is Pawn_CarryTracker ct)
                    ct.TryDropCarriedThing(ct.pawn.Position, ThingPlaceMode.Near, out _);
            }
            if (p != null && !p.Dead)
            {
                livingPawns.Add(p);
                returningUids.Add(rec.PawnUid);
            }
        }

        if (livingPawns.Count == 0)
        {
            // A guest may still be inside a landing pod or on another map.
            Messages.Message(RimText.Get("暂时找不到可返程的访客，请等空投舱开启或访客回到基地。"), MessageTypeDefOf.NeutralEvent, false);
            return;
        }

        try
        {
            byte[] packed = ScribeTransferPacker.PackPawns(livingPawns, out int mv, out string summary);
            DeliveryLedger.Queue(new TransferPreparePacket
            {
                ClientNonce = Guid.NewGuid().ToString("N"),
                Kind = TransferKind.PawnReturn,
                TargetPlayerId = ownerPlayerId,
                TargetSettlementKey = string.Empty,
                PawnUids = returningUids,
                HostCanControl = guests.All(g => g.HostCanControl),
                DeclaredMarketValue = mv,
                Summary = summary,
                PayloadBlob = packed
            });
            foreach (var p in livingPawns)
            {
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
            }
            Find.ColonistBar?.MarkColonistsDirty();
            GetHostedGuests().RemoveAll(g => returningUids.Contains(g.PawnUid));

            Messages.Message(string.Format(RimText.Get("已将 {0}（含最新伤势、经验与背包战利品）打包送回主人家。"), summary), MessageTypeDefOf.PositiveEvent, false);
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.Transfer] SendGuestsBackToOwner failed: {ex}");
        }
    }

    public static void TrackPendingOutbound(string nonce, TransferKind kind, List<string> pawnUids, byte[] backupPayload)
    {
        PendingOutbounds[nonce] = new PendingOutbound(nonce, kind, pawnUids, backupPayload);
    }

    public static void OnTransferResult(TransferResultPacket res)
    {
        if (DeliveryLedger.Result(res)) return;
        if (!PendingOutbounds.Remove(res.ClientNonce, out var pending)) return;
        if (res.State != TransferState.Rejected) return;

        // Server rejected the transfer -> safely drop items/pawns back home so player never loses anything.
        Messages.Message(string.Format(RimText.Get("跨图流转被服务器拒绝（{0}），已自动退回本基地。"), res.Reason), MessageTypeDefOf.RejectInput, false);
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return;

        try
        {
            IntVec3 dropSpot = DropCellFinder.TradeDropSpot(home);
            if (pending.Kind is TransferKind.VisitSupportPawns or TransferKind.RaidReinforcePawns or TransferKind.WarAttackPawns)
            {
                var restored = ScribeTransferPacker.UnpackPawns(pending.BackupPayload, Faction.OfPlayer);
                for (int i=0; i<Math.Min(restored.Count,pending.PawnUids.Count); ++i)
                    ExchangeLedger.Bind(restored[i], pending.PawnUids[i]);
                DropPodUtility.DropThingsNear(dropSpot, home, restored.Cast<Thing>(), openDelay: 40, leaveSlag: false, canRoofPunch: false, forbid: false);
                GetAwayPawns().RemoveAll(a => pending.PawnUids.Contains(a.PawnUid));
            }
            else if (pending.Kind == TransferKind.GiftItems)
            {
                var items = ScribeTransferPacker.UnpackItems(pending.BackupPayload);
                DropPodUtility.DropThingsNear(dropSpot, home, items, openDelay: 40, leaveSlag: false, canRoofPunch: false, forbid: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.Transfer] Refund unpack error: {ex}");
        }
    }

    // Resolve ownership and arrival for an incoming transfer.
    public static void OnTransferDeliver(TransferDeliverPacket pkt)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null ||
            RimSphereRuntime.ActiveMode != PlayMode.Independent || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            string.IsNullOrEmpty(pkt.TransferId)) return;
        if (DeliveryLedger.Received(pkt.TransferId)) { DeliveryLedger.Confirm(pkt.TransferId); return; }
        Map? home = DeliveryLedger.Target(pkt);
        if (home == null)
        {
            if (pkt.TargetSettlementKey.StartsWith("site|", StringComparison.Ordinal))
                RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = false, Detail = RimText.Get("收件存档或指定据点不匹配，退回发件人。") });
            return;
        }
        try
        {
            if (pkt.Kind == TransferKind.WarAttackPawns)
            {
                Combat.WarClientManager.OnInvadersDelivered(pkt);
                return;
            }

            IntVec3 dropSpot = DropCellFinder.TradeDropSpot(home);

            if (pkt.Kind is TransferKind.VisitSupportPawns or TransferKind.RaidReinforcePawns)
            {
                List<Pawn> guests = ScribeTransferPacker.UnpackPawns(pkt.PayloadBlob, Faction.OfPlayer);
                if (guests.Count == 0 || guests.Count != pkt.PawnUids.Count) throw new InvalidDataException(RimText.Get("支援人数不匹配。"));
                var hostList = GetHostedGuests();
                var addedRecords = new List<HostedGuestRecord>(guests.Count);
                for (int i = 0; i < guests.Count; i++)
                {
                    string uid = i < pkt.PawnUids.Count ? pkt.PawnUids[i] : $"{pkt.FromPlayerId}_guest_{guests[i].thingIDNumber}";
                    var rec = new HostedGuestRecord
                    {
                        PawnUid = uid,
                        OwnerPlayerId = pkt.FromPlayerId,
                        OwnerName = pkt.FromPlayerName,
                        LocalThingId = guests[i].thingIDNumber,
                        HostCanControl = pkt.HostCanControl
                    };
                    hostList.Add(rec);
                    addedRecords.Add(rec);
                }

                try
                {
                    DropPodUtility.DropThingsNear(dropSpot, home, guests.Cast<Thing>(), openDelay: 45, leaveSlag: false, canRoofPunch: false, forbid: false);
                }
                catch
                {
                    hostList.RemoveAll(r => addedRecords.Contains(r));
                    throw;
                }
                Find.ColonistBar?.MarkColonistsDirty();

                string controlDesc = pkt.HostCanControl
                    ? RimText.Get("对方已授权你共同操控这些支援小人（对方仍可同时远程操控）。")
                    : RimText.Get("当前仅由原主人操控这些支援小人（如需归还可点击「送回」）。");
                DeliveryLedger.Confirm(pkt.TransferId);
                Find.LetterStack.ReceiveLetter(
                    pkt.Kind == TransferKind.RaidReinforcePawns ? string.Format(RimText.Get("{0} 的空投增援已抵达！"), pkt.FromPlayerName) : string.Format(RimText.Get("{0} 的支援小人抵达"), pkt.FromPlayerName),
                    string.Format(RimText.Get("{0} 派来的 {1} 已降落在你的殖民地！\n\n{2}"), pkt.FromPlayerName, pkt.Summary, controlDesc),
                    LetterDefOf.PositiveEvent,
                    new LookTargets(dropSpot, home));
                return;
            }

            if (pkt.Kind == TransferKind.PawnReturn)
            {
                List<Pawn> returned = ScribeTransferPacker.UnpackPawns(pkt.PayloadBlob, Faction.OfPlayer);
                if (returned.Count == 0 || returned.Count != pkt.PawnUids.Count) throw new InvalidDataException(RimText.Get("归队人数不匹配。"));
                for (int i=0; i<returned.Count; ++i) ExchangeLedger.Bind(returned[i], pkt.PawnUids[i]);
                DropPodUtility.DropThingsNear(dropSpot, home, returned.Cast<Thing>(), openDelay: 45, leaveSlag: false, canRoofPunch: false, forbid: false);
                GetAwayPawns().RemoveAll(a => pkt.PawnUids.Contains(a.PawnUid));
                Find.ColonistBar?.MarkColonistsDirty();

                DeliveryLedger.Confirm(pkt.TransferId);
                Find.LetterStack.ReceiveLetter(
                    RimText.Get("外派小人凯旋归来"),
                    string.Format(RimText.Get("{0} 已从 {1} 的殖民地归来，外派期间的伤势、技能经验、装备与战利品均已完整带回。"), pkt.Summary, pkt.FromPlayerName),
                    LetterDefOf.PositiveEvent,
                    new LookTargets(dropSpot, home));
                return;
            }

            // Gifts, Exchange Purchases, Silver Payouts, Cancelled Offer Returns
            bool live = pkt.Kind == TransferKind.ExchangePawn;
            List<Thing> items = live
                ? [ExchangeLedger.ReceivePawn(pkt)]
                : ScribeTransferPacker.UnpackItems(pkt.PayloadBlob);
            if (items.Count == 0 || items.Any(i => i == null || i.Destroyed || !live && i is Pawn))
                throw new InvalidDataException(RimText.Get("投递内容无效。"));
            if (items.Count > 0)
            {
                DropPodUtility.DropThingsNear(dropSpot, home, items, openDelay: 60, leaveSlag: false, canRoofPunch: false, forbid: false);
                if (live) ExchangeLedger.CompleteReturn(pkt);
                DeliveryLedger.Confirm(pkt.TransferId);
                Find.LetterStack.ReceiveLetter(
                    pkt.Kind is TransferKind.ExchangeLot or TransferKind.ExchangePawn ? RimText.Get("全服交易所空投送达") : string.Format(RimText.Get("收到来自 {0} 的空投"), pkt.FromPlayerName),
                    string.Format(RimText.Get("{0}\n\n物品已通过空投舱降落至殖民地。"), pkt.Summary),
                    LetterDefOf.PositiveEvent,
                    new LookTargets(dropSpot, home));
            }
        }
        catch (Exception ex)
        {
            if (DeliveryLedger.Received(pkt.TransferId)) return;
            RimSphereLog.Warn("TRANSFER", $"收件失败 {pkt.TransferId}：{ex.Message}");
            RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = false, Detail = ex.Message });
        }
    }

    public static void OnPawnReturnRequest(PawnReturnRequestPacket req)
    {
        if (req.IsEmergencyOfflineRecall)
        {
            if (req.OwnerPlayerId == RimSphereRuntime.LocalPlayerId && req.PawnUids.Count > 0)
                RestoreAwayPawnsFromBackupLocally(req.SettlementKey,
                    RimText.Get("服务器已确认紧急召回，获准的人员按出发快照归队。"), req.PawnUids);
            return;
        }
        SendGuestsBackToOwner(req.OwnerPlayerId, req.PawnUids);
    }

    public static void OnPawnRevoked(PawnRevokedPacket pkt)
    {
        var guests = GetHostedGuests();
        var toRemove = guests.Where(g => pkt.PawnUids.Contains(g.PawnUid)).ToList();
        int vanished = 0;
        foreach (var map in Find.Maps.Where(m => !m.Disposed && !ReplicaClientManager.IsReplicaMap(m)))
        {
            if (toRemove.Count == 0) break;
            var all = new List<Pawn>();
            ThingOwnerUtility.GetAllThingsRecursively(map, ThingRequest.ForGroup(ThingRequestGroup.Pawn), all);
            foreach (var rec in toRemove.ToArray())
            {
                var pawn = all.FirstOrDefault(p => p.thingIDNumber == rec.LocalThingId);
                if (pawn == null) continue;
                pawn.holdingOwner?.Remove(pawn);
                if (!pawn.Destroyed) pawn.Destroy(DestroyMode.Vanish);
                guests.Remove(rec);
                toRemove.Remove(rec);
                vanished++;
            }
        }
        int revokedInvaders = Combat.WarClientManager.RevokeInvaders(pkt.PawnUids);
        int totalRemoved = vanished + revokedInvaders;
        if (totalRemoved > 0) RimSphereRuntime.OnlineSave?.MarkTransfer();
        if (totalRemoved > 0)
            Messages.Message(string.Format(RimText.Get("[防复制清理] 已移除 {0} 名已被原主人召回或判负释放的远程副本。"), totalRemoved), MessageTypeDefOf.NeutralEvent, false);
    }

    public static bool PostExchangeOfferFromBeacon(List<Thing> selectedThings, int priceSilver, string targetPlayerId = "") =>
        ExchangeLedger.Post(selectedThings, priceSilver, targetPlayerId);

    public static bool BuyExchangeOffer(ExchangeOfferDto offer) => ExchangeLedger.Buy(offer);

    public static void OnExchangeResult(ExchangeActionResultPacket res) => ExchangeLedger.Handle(res);

    public static bool SendGiftItems(string targetPlayerId, List<Thing> items)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected || items.Count == 0 ||
            items.Distinct().Count() != items.Count || items.Any(t => t is Pawn || t.Destroyed || !t.Spawned ||
                !ExchangeLedger.LocalMap(t.Map) || t.def.category != ThingCategory.Item)) return false;
        try
        {
            byte[] packed = ScribeTransferPacker.PackItems(items, out int mv, out string summary);
            string nonce = Guid.NewGuid().ToString("N");
            DeliveryLedger.Queue(new TransferPreparePacket
            {
                ClientNonce = nonce,
                Kind = TransferKind.GiftItems,
                TargetPlayerId = targetPlayerId,
                DeclaredMarketValue = mv,
                Summary = summary,
                PayloadBlob = packed
            });
            foreach (var t in items) t.DeSpawn(DestroyMode.Vanish);
            Messages.Message(string.Format(RimText.Get("{0} 正在等待空投确认。"), summary), MessageTypeDefOf.PositiveEvent, false);
            return true;
        }
        catch (Exception ex)
        {
            Messages.Message(string.Format(RimText.Get("发送礼物失败：{0}"), ex.Message), MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }
}
