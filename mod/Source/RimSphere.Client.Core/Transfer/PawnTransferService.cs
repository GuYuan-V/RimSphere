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
    public bool HostCanControl;

    public void ExposeData()
    {
        Scribe_Values.Look(ref PawnUid, "uid", string.Empty);
        Scribe_Values.Look(ref DisplayName, "name", string.Empty);
        Scribe_Values.Look(ref TargetPlayerId, "targetPlayerId", string.Empty);
        Scribe_Values.Look(ref TargetSettlementKey, "targetStl", string.Empty);
        Scribe_Values.Look(ref TargetColonyName, "targetName", string.Empty);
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
                ? "已允许对方共同操控你派出的支援小人（你仍可同时操控）。"
                : "已收回对方操控权，支援小人当前仅由我方操控。",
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
                    ? $"{ownerName} 已允许你共同操控其 {changed} 名支援小人。"
                    : $"{ownerName} 已关闭共同操控，其 {changed} 名支援小人当前仅由原主人操控。",
                MessageTypeDefOf.NeutralEvent, false);
        }
    }

    public static bool DispatchLoadedSupport(
        string targetPlayerId,
        string targetSettlementKey,
        string targetColonyName,
        List<Pawn> pawns,
        List<Thing> cargoItems,
        TransferKind pawnKind,
        bool hostCanControl,
        bool autoOpenReplica = true)
    {
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected) return false;
        if (pawns.Count == 0 && cargoItems.Count == 0) return false;

        try
        {
            bool sentAny = false;
            if (pawns.Count > 0)
            {
                var pawnUids = pawns.Select(p => $"{RimSphereRuntime.LocalPlayerId}_p_{p.thingIDNumber}").ToList();
                byte[] packed = ScribeTransferPacker.PackPawns(pawns, out int mv, out string summary);
                string nonce = Guid.NewGuid().ToString("N");
                string backupB64 = Convert.ToBase64String(packed);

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
                        BackupPayloadBase64 = backupB64,
                        HostCanControl = hostCanControl
                    });
                    if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
                    if (Find.WorldPawns != null && Find.WorldPawns.Contains(p))
                        Find.WorldPawns.RemovePawn(p);
                }

                PendingOutbounds[nonce] = new PendingOutbound(nonce, pawnKind, pawnUids, packed);
                RimSphereRuntime.Transport.Send(new TransferPreparePacket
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
                sentAny = true;
                string modeHint = hostCanControl ? "允许对方共同操控" : "仅我方操控";
                Messages.Message($"已将 {summary} 送抵「{targetColonyName}」（{modeHint}）。", MessageTypeDefOf.PositiveEvent, false);
            }

            if (cargoItems.Count > 0)
            {
                byte[] cargoPacked = ScribeTransferPacker.PackItems(cargoItems, out int cargoMv, out string cargoSummary);
                string cargoNonce = Guid.NewGuid().ToString("N");
                foreach (var t in cargoItems)
                {
                    if (t.Spawned) t.DeSpawn(DestroyMode.Vanish);
                }

                PendingOutbounds[cargoNonce] = new PendingOutbound(cargoNonce, TransferKind.GiftItems, new List<string>(), cargoPacked);
                RimSphereRuntime.Transport.Send(new TransferPreparePacket
                {
                    ClientNonce = cargoNonce,
                    Kind = TransferKind.GiftItems,
                    TargetPlayerId = targetPlayerId,
                    TargetSettlementKey = targetSettlementKey,
                    DeclaredMarketValue = cargoMv,
                    Summary = cargoSummary,
                    PayloadBlob = cargoPacked
                });
                sentAny = true;
                Messages.Message($"已将支援物资 {cargoSummary} 送抵「{targetColonyName}」。", MessageTypeDefOf.PositiveEvent, false);
            }

            Find.ColonistBar?.MarkColonistsDirty();
            if (autoOpenReplica && pawns.Count > 0)
            {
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
            Messages.Message($"载具支援发送失败：{ex.Message}", MessageTypeDefOf.RejectInput, false);
            return false;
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
        if (RimSphereRuntime.WaitingForSave || !RimSphereRuntime.IsConnected || pawns.Count == 0) return false;
        Map? homeMap = ReplicaClientManager.GetLocalHomeMap();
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
                    BackupPayloadBase64 = backupB64,
                    HostCanControl = hostCanControl
                });
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
            }
            Find.ColonistBar?.MarkColonistsDirty();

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
                PayloadBlob = packed,
                HostCanControl = hostCanControl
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

    public static bool RestoreAwayPawnsFromBackupLocally(string targetSettlementKey, string message)
    {
        var away = GetAwayPawns()
            .Where(a => string.Equals(a.TargetSettlementKey, targetSettlementKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (away.Count == 0) return false;

        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return false;

        var uniqueBlobs = away
            .Select(a => a.BackupPayloadBase64)
            .Where(b => !string.IsNullOrEmpty(b))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var restoredThings = new List<Thing>();
        foreach (string b64 in uniqueBlobs)
        {
            try
            {
                byte[] blob = Convert.FromBase64String(b64);
                var unpacked = ScribeTransferPacker.UnpackPawns(blob, Faction.OfPlayer);
                restoredThings.AddRange(unpacked.Cast<Thing>());
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimSphere.Transfer] Backup unpack failed: {ex.Message}");
            }
        }
        if (restoredThings.Count > 0)
        {
            IntVec3 dropSpot = DropCellFinder.TradeDropSpot(home);
            DropPodUtility.DropThingsNear(dropSpot, home, restoredThings, openDelay: 60, leaveSlag: false, canRoofPunch: false, forbid: false);
        }
        GetAwayPawns().RemoveAll(a => string.Equals(a.TargetSettlementKey, targetSettlementKey, StringComparison.OrdinalIgnoreCase));
        Find.ColonistBar?.MarkColonistsDirty();
        if (!string.IsNullOrEmpty(message))
            Messages.Message(message, MessageTypeDefOf.NeutralEvent, false);
        return restoredThings.Count > 0;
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
            RestoreAwayPawnsFromBackupLocally(
                targetSettlementKey,
                "已执行离线紧急召回：小人按出发快照返回，对方上线后旧副本将自动销毁。");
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
            Find.ColonistBar?.MarkColonistsDirty();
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
                    ? "对方已授权你共同操控这些支援小人（对方仍可同时远程操控）。"
                    : "当前仅由原主人操控这些支援小人（如需归还可点击「送回」）。";
                RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = true });
                Find.LetterStack.ReceiveLetter(
                    pkt.Kind == TransferKind.RaidReinforcePawns ? $"{pkt.FromPlayerName} 的空投增援已抵达！" : $"{pkt.FromPlayerName} 的支援小人抵达",
                    $"{pkt.FromPlayerName} 派来的 {pkt.Summary} 已降落在你的殖民地！\n\n{controlDesc}",
                    LetterDefOf.PositiveEvent,
                    new LookTargets(guests));
                return;
            }

            if (pkt.Kind == TransferKind.PawnReturn)
            {
                List<Pawn> returned = ScribeTransferPacker.UnpackPawns(pkt.PayloadBlob, Faction.OfPlayer);
                DropPodUtility.DropThingsNear(dropSpot, home, returned.Cast<Thing>(), openDelay: 45, leaveSlag: false, canRoofPunch: false, forbid: false);
                GetAwayPawns().RemoveAll(a => pkt.PawnUids.Contains(a.PawnUid));
                Find.ColonistBar?.MarkColonistsDirty();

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

        int revokedInvaders = Combat.WarClientManager.RevokeInvaders(pkt.PawnUids);
        int totalRemoved = vanished + revokedInvaders;
        if (totalRemoved > 0)
            Messages.Message($"[防复制清理] 已移除 {totalRemoved} 名已被原主人召回或判负释放的远程副本。", MessageTypeDefOf.NeutralEvent, false);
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
