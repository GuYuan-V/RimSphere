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
    public string BackupPayloadBase64 = string.Empty;

    public void ExposeData()
    {
        Scribe_Values.Look(ref PawnUid, "uid", string.Empty);
        Scribe_Values.Look(ref DisplayName, "name", string.Empty);
        Scribe_Values.Look(ref TargetPlayerId, "targetPlayerId", string.Empty);
        Scribe_Values.Look(ref TargetSettlementKey, "targetStl", string.Empty);
        Scribe_Values.Look(ref TargetColonyName, "targetName", string.Empty);
        Scribe_Values.Look(ref BackupPayloadBase64, "backup", string.Empty);
    }
}

public sealed class HostedGuestRecord : IExposable
{
    public string PawnUid = string.Empty;
    public string OwnerPlayerId = string.Empty;
    public string OwnerName = string.Empty;
    public int LocalThingId;

    public void ExposeData()
    {
        Scribe_Values.Look(ref PawnUid, "uid", string.Empty);
        Scribe_Values.Look(ref OwnerPlayerId, "ownerId", string.Empty);
        Scribe_Values.Look(ref OwnerName, "ownerName", string.Empty);
        Scribe_Values.Look(ref LocalThingId, "localId", 0);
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

    public static bool DispatchPawns(
        string targetPlayerId,
        string targetSettlementKey,
        string targetColonyName,
        List<Pawn> pawns,
        TransferKind kind,
        bool autoOpenReplica = true)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected || pawns.Count == 0) return false;
        Map? homeMap = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (homeMap == null) return false;

        try
        {
            var pawnUids = pawns.Select(p => $"{RimSphereRuntime.LocalPlayerId}_p_{p.thingIDNumber}").ToList();
            byte[] packed = ScribeTransferPacker.PackPawns(pawns, out int mv, out string summary);
            string nonce = Guid.NewGuid().ToString("N");
            string backupB64 = Convert.ToBase64String(packed);

            // Despawn cleanly from local home map and record in AwayPawns (backed up for emergency offline recall).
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
                    BackupPayloadBase64 = backupB64
                });
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
            }

            PendingOutbounds[nonce] = new PendingOutbound(nonce, kind, pawnUids, packed);
            RimSphereRuntime.Transport.Send(new TransferPreparePacket
            {
                ClientNonce = nonce,
                Kind = kind,
                TargetPlayerId = targetPlayerId,
                TargetSettlementKey = targetSettlementKey,
                PawnUids = pawnUids,
                DeclaredMarketValue = mv,
                Summary = summary,
                PayloadBlob = packed
            });

            Messages.Message($"已派遣 {summary} 前往「{targetColonyName}」！（携带完整装备与 Mod 能力）", MessageTypeDefOf.PositiveEvent, false);
            if (autoOpenReplica)
                ReplicaClientManager.SubscribeToColony(targetSettlementKey, requestControl: true);

            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.Transfer] DispatchPawns failed: {ex}");
            Messages.Message($"派遣小人失败：{ex.Message}", MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    public static void RequestRecallAwayPawns(string targetSettlementKey, bool emergencyOffline = false)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected) return;
        var away = GetAwayPawns().Where(a => string.Equals(a.TargetSettlementKey, targetSettlementKey, StringComparison.OrdinalIgnoreCase)).ToList();
        if (away.Count == 0) return;

        RimSphereRuntime.Transport.Send(new PawnReturnRequestPacket
        {
            SettlementKey = targetSettlementKey,
            OwnerPlayerId = RimSphereRuntime.LocalPlayerId,
            PawnUids = away.Select(a => a.PawnUid).ToList(),
            IsEmergencyOfflineRecall = emergencyOffline
        });

        if (emergencyOffline)
        {
            // Restore from departure backup locally while server queues remote revocation on offline host.
            Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
            if (home != null && !string.IsNullOrEmpty(away[0].BackupPayloadBase64))
            {
                try
                {
                    byte[] blob = Convert.FromBase64String(away[0].BackupPayloadBase64);
                    var restored = ScribeTransferPacker.UnpackPawns(blob, Faction.OfPlayer);
                    IntVec3 dropSpot = DropCellFinder.TradeDropSpot(home);
                    DropPodUtility.DropThingsNear(dropSpot, home, restored.Cast<Thing>(), openDelay: 60, leaveSlag: false, canRoofPunch: false, forbid: false);
                    GetAwayPawns().RemoveAll(a => string.Equals(a.TargetSettlementKey, targetSettlementKey, StringComparison.OrdinalIgnoreCase));
                    Messages.Message("已执行离线紧急召回：小人按出发快照返回，对方上线后旧副本将自动销毁。", MessageTypeDefOf.NeutralEvent, false);
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimSphere.Transfer] Emergency recall unpack failed: {ex.Message}");
                }
            }
        }
        else
        {
            Messages.Message("已向宿主机发送归队请求，对方将打包你小人的最新伤势、经验与战利品送回。", MessageTypeDefOf.NeutralEvent, false);
        }
    }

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
            if (p != null && !p.Dead)
            {
                livingPawns.Add(p);
                returningUids.Add(rec.PawnUid);
            }
        }

        if (livingPawns.Count == 0)
        {
            GetHostedGuests().RemoveAll(g => guests.Contains(g));
            Messages.Message("该玩家的客人已不在场或已阵亡，已清理访客记录。", MessageTypeDefOf.NeutralEvent, false);
            return;
        }

        try
        {
            byte[] packed = ScribeTransferPacker.PackPawns(livingPawns, out int mv, out string summary);
            foreach (var p in livingPawns)
            {
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
            }
            GetHostedGuests().RemoveAll(g => returningUids.Contains(g.PawnUid));

            RimSphereRuntime.Transport.Send(new TransferPreparePacket
            {
                ClientNonce = Guid.NewGuid().ToString("N"),
                Kind = TransferKind.PawnReturn,
                TargetPlayerId = ownerPlayerId,
                TargetSettlementKey = string.Empty,
                PawnUids = returningUids,
                DeclaredMarketValue = mv,
                Summary = summary,
                PayloadBlob = packed
            });
            Messages.Message($"已将 {summary}（含最新伤势、经验与背包战利品）打包送回主人家。", MessageTypeDefOf.PositiveEvent, false);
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
        if (!PendingOutbounds.Remove(res.ClientNonce, out var pending)) return;
        if (res.State == TransferState.Locked) return;

        // Server rejected the transfer -> safely drop items/pawns back home so player never loses anything.
        Messages.Message($"跨图流转被服务器拒绝（{res.Reason}），已自动退回本基地。", MessageTypeDefOf.RejectInput, false);
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return;

        try
        {
            IntVec3 dropSpot = DropCellFinder.TradeDropSpot(home);
            if (pending.Kind is TransferKind.VisitSupportPawns or TransferKind.RaidReinforcePawns or TransferKind.WarAttackPawns)
            {
                var restored = ScribeTransferPacker.UnpackPawns(pending.BackupPayload, Faction.OfPlayer);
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

    public static void OnTransferDeliver(TransferDeliverPacket pkt)
    {
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return;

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
                DropPodUtility.DropThingsNear(dropSpot, home, guests.Cast<Thing>(), openDelay: 45, leaveSlag: false, canRoofPunch: false, forbid: false);

                var hostList = GetHostedGuests();
                for (int i = 0; i < guests.Count; i++)
                {
                    string uid = i < pkt.PawnUids.Count ? pkt.PawnUids[i] : $"{pkt.FromPlayerId}_guest_{guests[i].thingIDNumber}";
                    hostList.Add(new HostedGuestRecord
                    {
                        PawnUid = uid,
                        OwnerPlayerId = pkt.FromPlayerId,
                        OwnerName = pkt.FromPlayerName,
                        LocalThingId = guests[i].thingIDNumber
                    });
                }

                RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = true });
                Find.LetterStack.ReceiveLetter(
                    pkt.Kind == TransferKind.RaidReinforcePawns ? $"{pkt.FromPlayerName} 的空投增援已抵达！" : $"{pkt.FromPlayerName} 的支援小人抵达",
                    $"{pkt.FromPlayerName} 派来的 {pkt.Summary} 已空投降落在你的殖民地！对方可在实时画面中直接指挥自己的小人与你并肩作战。",
                    LetterDefOf.PositiveEvent,
                    new LookTargets(guests));
                return;
            }

            if (pkt.Kind == TransferKind.PawnReturn)
            {
                List<Pawn> returned = ScribeTransferPacker.UnpackPawns(pkt.PayloadBlob, Faction.OfPlayer);
                DropPodUtility.DropThingsNear(dropSpot, home, returned.Cast<Thing>(), openDelay: 45, leaveSlag: false, canRoofPunch: false, forbid: false);
                GetAwayPawns().RemoveAll(a => pkt.PawnUids.Contains(a.PawnUid));

                RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = true });
                Find.LetterStack.ReceiveLetter(
                    "外派小人凯旋归来",
                    $"{pkt.Summary} 已从 {pkt.FromPlayerName} 的殖民地归来，外派期间的伤势、技能经验、装备与战利品均已完整带回。",
                    LetterDefOf.PositiveEvent,
                    new LookTargets(returned));
                return;
            }

            // Gifts, Exchange Purchases, Silver Payouts, Cancelled Offer Returns
            List<Thing> items = ScribeTransferPacker.UnpackItems(pkt.PayloadBlob);
            if (items.Count > 0)
            {
                DropPodUtility.DropThingsNear(dropSpot, home, items, openDelay: 60, leaveSlag: false, canRoofPunch: false, forbid: false);
                RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = true });
                Find.LetterStack.ReceiveLetter(
                    pkt.Kind == TransferKind.ExchangeLot ? "全服交易所空投送达" : $"收到来自 {pkt.FromPlayerName} 的空投",
                    $"{pkt.Summary}\n\n物品已通过空投舱降落至殖民地。",
                    LetterDefOf.PositiveEvent,
                    new LookTargets(items));
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.Transfer] Unpack delivery {pkt.TransferId} failed: {ex}");
            RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = false, Detail = ex.Message });
        }
    }

    public static void OnPawnReturnRequest(PawnReturnRequestPacket req)
    {
        SendGuestsBackToOwner(req.OwnerPlayerId, req.PawnUids);
    }

    public static void OnPawnRevoked(PawnRevokedPacket pkt)
    {
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        var guests = GetHostedGuests();
        var toRemove = guests.Where(g => pkt.PawnUids.Contains(g.PawnUid)).ToList();
        int vanished = 0;

        foreach (var rec in toRemove)
        {
            Pawn? p = home?.mapPawns?.AllPawnsSpawned?.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId);
            if (p != null && !p.Destroyed)
            {
                p.Destroy(DestroyMode.Vanish);
                vanished++;
            }
            guests.Remove(rec);
        }

        if (vanished > 0)
            Messages.Message($"[防复制清理] 已移除 {vanished} 名已被原主人离线强制召回的访客副本。", MessageTypeDefOf.NeutralEvent, false);
    }

    public static bool PostExchangeOfferFromBeacon(List<Thing> selectedThings, int priceSilver)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected || selectedThings.Count == 0) return false;
        try
        {
            byte[] packed = ScribeTransferPacker.PackItems(selectedThings, out int mv, out string summary);
            foreach (var t in selectedThings)
            {
                if (t.Spawned) t.DeSpawn(DestroyMode.Vanish);
            }

            RimSphereRuntime.Transport.Send(new ExchangePostPacket
            {
                ClientNonce = Guid.NewGuid().ToString("N"),
                Summary = summary,
                PriceSilver = priceSilver,
                MarketValue = mv,
                PayloadBlob = packed
            });
            Messages.Message($"正在挂单出售：{summary}（{priceSilver} 白银）", MessageTypeDefOf.NeutralEvent, false);
            return true;
        }
        catch (Exception ex)
        {
            Messages.Message($"挂单打包失败：{ex.Message}", MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    public static bool BuyExchangeOffer(ExchangeOfferDto offer)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected) return false;
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return false;

        int availableSilver = TradeUtility.AllLaunchableThingsForTrade(home)
            .Where(t => t.def == ThingDefOf.Silver)
            .Sum(t => t.stackCount);

        if (availableSilver < offer.PriceSilver)
        {
            Messages.Message($"轨道交易信标范围内白银不足（需要 {offer.PriceSilver}，当前 {availableSilver}）。", MessageTypeDefOf.RejectInput, false);
            return false;
        }

        if (offer.PriceSilver > 0)
            TradeUtility.LaunchSilver(home, offer.PriceSilver);

        RimSphereRuntime.Transport.Send(new ExchangeBuyPacket
        {
            ClientNonce = Guid.NewGuid().ToString("N"),
            OfferId = offer.OfferId
        });
        return true;
    }

    public static void OnExchangeResult(ExchangeActionResultPacket res)
    {
        Messages.Message(res.Message, res.Success ? MessageTypeDefOf.PositiveEvent : MessageTypeDefOf.RejectInput, false);
        if (!res.Success && res.RefundSilver > 0)
        {
            Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
            if (home != null)
            {
                var silver = ScribeTransferPacker.MakeSilverStacks(res.RefundSilver);
                DropPodUtility.DropThingsNear(DropCellFinder.TradeDropSpot(home), home, silver, openDelay: 40, leaveSlag: false, canRoofPunch: false, forbid: false);
            }
        }
    }

    public static bool SendGiftItems(string targetPlayerId, List<Thing> items)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected || items.Count == 0) return false;
        try
        {
            byte[] packed = ScribeTransferPacker.PackItems(items, out int mv, out string summary);
            string nonce = Guid.NewGuid().ToString("N");
            foreach (var t in items)
            {
                if (t.Spawned) t.DeSpawn(DestroyMode.Vanish);
            }

            PendingOutbounds[nonce] = new PendingOutbound(nonce, TransferKind.GiftItems, new List<string>(), packed);
            RimSphereRuntime.Transport.Send(new TransferPreparePacket
            {
                ClientNonce = nonce,
                Kind = TransferKind.GiftItems,
                TargetPlayerId = targetPlayerId,
                DeclaredMarketValue = mv,
                Summary = summary,
                PayloadBlob = packed
            });
            Messages.Message($"已通过星环空投发送礼物：{summary}（对方离线将由服务器安全寄存）", MessageTypeDefOf.PositiveEvent, false);
            return true;
        }
        catch (Exception ex)
        {
            Messages.Message($"发送礼物失败：{ex.Message}", MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }
}
