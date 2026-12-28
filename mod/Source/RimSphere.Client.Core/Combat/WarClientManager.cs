using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Combat;

public sealed class ActiveInvaderRecord
{
    public required string PawnUid { get; init; }
    public required string AttackerPlayerId { get; init; }
    public required string AttackerName { get; init; }
    public required string PawnName { get; init; }
    public required int LocalThingId { get; init; }
}

/// <summary>
/// Manages Online Real-Time Mirror PvP battles on both Attacker and Defender clients:
/// - Invader edge spawning &amp; attacker-owned remote command authorization
/// - Providing attacker LOS observer positions to ReplicaHostSampler (Anti-MapHack)
/// - Edge extraction, loot carry-home, combat-log forfeit recovery, and Prisoner Ransoms
/// </summary>
public static class WarClientManager
{
    private static readonly Dictionary<int, ActiveInvaderRecord> InvadersByThingId = new();

    public static WarBattleStatusPacket? ActiveBattle { get; private set; }
    public static List<RansomOfferDto> OpenRansoms { get; set; } = new();

    public static bool TryGetInvader(int localThingId, out ActiveInvaderRecord record) =>
        InvadersByThingId.TryGetValue(localThingId, out record!);

    public static (HashSet<int> OwnedThingIds, List<FogOfWarFilter.ObserverPos> Observers) GetInvaderObservers(Map map, string attackerPlayerId)
    {
        var ids = new HashSet<int>();
        var obs = new List<FogOfWarFilter.ObserverPos>();

        foreach (var rec in InvadersByThingId.Values)
        {
            if (!string.Equals(rec.AttackerPlayerId, attackerPlayerId, StringComparison.OrdinalIgnoreCase))
                continue;

            ids.Add(rec.LocalThingId);
            Pawn? p = map.mapPawns?.AllPawnsSpawned?.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId);
            if (p != null && p.Spawned && !p.Dead)
            {
                var pos = p.DrawPos;
                obs.Add(new FogOfWarFilter.ObserverPos(pos.x, pos.z));
            }
        }

        return (ids, obs);
    }

    public static bool LaunchWarAttack(SettlementInfoDto target, List<Pawn> squad)
    {
        if (!RimSphereRuntime.IsConnected || squad.Count == 0) return false;
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return false;

        try
        {
            var pawnUids = squad.Select(p => $"{RimSphereRuntime.LocalPlayerId}_p_{p.thingIDNumber}").ToList();
            byte[] packed = ScribeTransferPacker.PackPawns(squad, out int mv, out string summary);
            string nonce = Guid.NewGuid().ToString("N");
            string backupB64 = Convert.ToBase64String(packed);

            var comp = Current.Game.GetComponent<RimSphereGameComponent>();
            for (int i = 0; i < squad.Count; i++)
            {
                Pawn p = squad[i];
                comp.AwayPawns.Add(new AwayPawnRecord
                {
                    PawnUid = pawnUids[i],
                    DisplayName = p.LabelShortCap ?? "Raider",
                    TargetPlayerId = target.OwnerPlayerId,
                    TargetSettlementKey = target.SettlementKey,
                    TargetColonyName = target.SettlementName,
                    BackupPayloadBase64 = backupB64
                });
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
            }

            PawnTransferService.TrackPendingOutbound(nonce, TransferKind.WarAttackPawns, pawnUids, packed);
            RimSphereRuntime.Transport.Send(new WarAttackRequestPacket
            {
                ClientNonce = nonce,
                TargetPlayerId = target.OwnerPlayerId,
                TargetSettlementKey = target.SettlementKey,
                PawnUids = pawnUids,
                DeclaredMarketValue = mv,
                Summary = summary,
                PayloadBlob = packed
            });

            Messages.Message($"正在向「{target.SettlementName}」发起在线实时进攻（{summary}）...", MessageTypeDefOf.ThreatBig, false);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.War] LaunchWarAttack failed: {ex}");
            Messages.Message($"发起进攻失败：{ex.Message}", MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    public static bool LaunchLoadedWarAttack(string targetPlayerId, string targetSettlementKey, string targetColonyName, List<Pawn> squad)
    {
        if (!RimSphereRuntime.IsConnected || squad.Count == 0) return false;
        try
        {
            var pawnUids = squad.Select(p => $"{RimSphereRuntime.LocalPlayerId}_p_{p.thingIDNumber}").ToList();
            byte[] packed = ScribeTransferPacker.PackPawns(squad, out int mv, out string summary);
            string nonce = Guid.NewGuid().ToString("N");
            string backupB64 = Convert.ToBase64String(packed);

            var comp = Current.Game.GetComponent<RimSphereGameComponent>();
            for (int i = 0; i < squad.Count; i++)
            {
                Pawn p = squad[i];
                comp.AwayPawns.Add(new AwayPawnRecord
                {
                    PawnUid = pawnUids[i],
                    DisplayName = p.LabelShortCap ?? "Raider",
                    TargetPlayerId = targetPlayerId,
                    TargetSettlementKey = targetSettlementKey,
                    TargetColonyName = targetColonyName,
                    BackupPayloadBase64 = backupB64
                });
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
                if (Find.WorldPawns != null && Find.WorldPawns.Contains(p))
                    Find.WorldPawns.RemovePawn(p);
            }

            PawnTransferService.TrackPendingOutbound(nonce, TransferKind.WarAttackPawns, pawnUids, packed);
            RimSphereRuntime.Transport.Send(new WarAttackRequestPacket
            {
                ClientNonce = nonce,
                TargetPlayerId = targetPlayerId,
                TargetSettlementKey = targetSettlementKey,
                PawnUids = pawnUids,
                DeclaredMarketValue = mv,
                Summary = summary,
                PayloadBlob = packed
            });

            Find.ColonistBar?.MarkColonistsDirty();
            Messages.Message($"已向「{targetColonyName}」发射进攻部队（{summary}）！", MessageTypeDefOf.ThreatBig, false);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.War] LaunchLoadedWarAttack failed: {ex}");
            Messages.Message($"发射进攻失败：{ex.Message}", MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    public static void OnInvadersDelivered(TransferDeliverPacket pkt)
    {
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return;

        try
        {
            Faction enemyFaction = Find.FactionManager.FirstFactionOfDef(FactionDefOf.Pirate)
                ?? Find.FactionManager.RandomEnemyFaction()
                ?? Faction.OfMechanoids;

            List<Pawn> invaders = ScribeTransferPacker.UnpackPawns(pkt.PayloadBlob, enemyFaction);

            if (!CellFinder.TryFindRandomEdgeCellWith(c => c.Standable(home) && !c.Fogged(home), home, CellFinder.EdgeRoadChance_Hostile, out IntVec3 entry))
                entry = CellFinder.RandomEdgeCell(home);

            for (int i = 0; i < invaders.Count; i++)
            {
                Pawn inv = invaders[i];
                IntVec3 spawnCell = CellFinder.RandomClosewalkCellNear(entry, home, 6);
                GenSpawn.Spawn(inv, spawnCell, home, WipeMode.Vanish);

                string uid = i < pkt.PawnUids.Count ? pkt.PawnUids[i] : $"{pkt.FromPlayerId}_war_{inv.thingIDNumber}";
                InvadersByThingId[inv.thingIDNumber] = new ActiveInvaderRecord
                {
                    PawnUid = uid,
                    AttackerPlayerId = pkt.FromPlayerId,
                    AttackerName = pkt.FromPlayerName,
                    PawnName = inv.LabelShortCap ?? "Raider",
                    LocalThingId = inv.thingIDNumber
                };
            }

            RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = true });
            Find.LetterStack.ReceiveLetter(
                $"【玩家进攻】{pkt.FromPlayerName} 攻打你的殖民地！",
                $"敌对玩家 {pkt.FromPlayerName} 率领 {pkt.Summary} 已从地图边缘突入你的殖民地！\n对方处于战争迷雾视野限制中，请立即组织防御。",
                LetterDefOf.ThreatBig,
                new LookTargets(invaders));
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.War] OnInvadersDelivered failed: {ex}");
            RimSphereRuntime.Transport.Send(new TransferAckPacket { TransferId = pkt.TransferId, Accepted = false, Detail = ex.Message });
        }
    }

    public static void RequestRetreatFromActiveBattle()
    {
        if (ActiveBattle == null || !RimSphereRuntime.IsConnected) return;
        if (!string.Equals(ActiveBattle.AttackerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase)) return;

        var myAway = PawnTransferService.GetAwayPawns()
            .Where(a => string.Equals(a.TargetSettlementKey, ActiveBattle.TargetSettlementKey, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.PawnUid)
            .ToList();

        RimSphereRuntime.Transport.Send(new WarRetreatRequestPacket
        {
            BattleId = ActiveBattle.BattleId,
            PawnUids = myAway
        });
        Messages.Message("已发出战场撤离指令：存活且未倒地的出征小人将携带背包战利品撤回本基地。", MessageTypeDefOf.NeutralEvent, false);
    }

    public static void OnWarRetreatRequest(WarRetreatRequestPacket req)
    {
        if (ActiveBattle == null || !string.Equals(ActiveBattle.BattleId, req.BattleId, StringComparison.OrdinalIgnoreCase))
            return;

        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return;

        var extractedPawns = new List<Pawn>();
        var extractedUids = new List<string>();
        var deadUids = new List<string>();
        var capturedUids = new List<string>();

        var matching = InvadersByThingId.Values
            .Where(r => string.Equals(r.AttackerPlayerId, ActiveBattle.AttackerPlayerId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var rec in matching)
        {
            Pawn? p = home.mapPawns.AllPawnsSpawned.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId);
            if (p == null || p.Dead)
            {
                deadUids.Add(rec.PawnUid);
                InvadersByThingId.Remove(rec.LocalThingId);
                continue;
            }

            if (p.Downed || p.IsPrisoner)
            {
                // Captured/downed invader stays for Prisoner Ransom!
                capturedUids.Add(rec.PawnUid);
                continue;
            }

            extractedPawns.Add(p);
            extractedUids.Add(rec.PawnUid);
            InvadersByThingId.Remove(rec.LocalThingId);
        }

        if (extractedPawns.Count > 0)
        {
            byte[] packed = ScribeTransferPacker.PackPawns(extractedPawns, out int mv, out string summary);
            foreach (var p in extractedPawns)
            {
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
            }

            RimSphereRuntime.Transport.Send(new TransferPreparePacket
            {
                ClientNonce = Guid.NewGuid().ToString("N"),
                Kind = TransferKind.PawnReturn,
                TargetPlayerId = ActiveBattle.AttackerPlayerId,
                PawnUids = extractedUids,
                DeclaredMarketValue = mv,
                Summary = $"战后撤回：{summary}",
                PayloadBlob = packed
            });
        }

        RimSphereRuntime.Transport.Send(new WarSettlementReportPacket
        {
            BattleId = ActiveBattle.BattleId,
            FinalPhase = extractedPawns.Count > 0 ? WarBattlePhase.EndedAttackerRetreated : WarBattlePhase.EndedAttackerDefeated,
            ExtractedPawnUids = extractedUids,
            DeadPawnUids = deadUids,
            CapturedPawnUids = capturedUids,
            Summary = $"战报：撤离 {extractedUids.Count} 人 · 阵亡 {deadUids.Count} 人 · 俘虏/倒地 {capturedUids.Count} 人（防守方已开启战后休战保护期）"
        });
    }

    public static bool OfferPrisonerForRansom(Pawn capturedInvader, int silver)
    {
        if (!RimSphereRuntime.IsConnected || !TryGetInvader(capturedInvader.thingIDNumber, out var rec))
            return false;

        try
        {
            byte[] blob = ScribeTransferPacker.PackPawns(new List<Pawn> { capturedInvader }, out _, out _);
            if (capturedInvader.Spawned) capturedInvader.DeSpawn(DestroyMode.Vanish);
            InvadersByThingId.Remove(rec.LocalThingId);

            RimSphereRuntime.Transport.Send(new RansomActionPacket
            {
                Action = RansomActionKind.Create,
                OwnerPlayerId = rec.AttackerPlayerId,
                PawnUid = rec.PawnUid,
                PawnName = rec.PawnName,
                RansomSilver = silver,
                PawnPayloadBlob = blob
            });
            return true;
        }
        catch (Exception ex)
        {
            Messages.Message($"生成俘虏赎回单失败：{ex.Message}", MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    public static bool PayRansom(RansomOfferDto offer)
    {
        if (!RimSphereRuntime.IsConnected) return false;
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return false;

        int silver = TradeUtility.AllLaunchableThingsForTrade(home)
            .Where(t => t.def == ThingDefOf.Silver)
            .Sum(t => t.stackCount);
        if (silver < offer.RansomSilver)
        {
            Messages.Message($"信标范围内白银不足（需 {offer.RansomSilver}，当前 {silver}）。", MessageTypeDefOf.RejectInput, false);
            return false;
        }

        if (offer.RansomSilver > 0) TradeUtility.LaunchSilver(home, offer.RansomSilver);
        RimSphereRuntime.Transport.Send(new RansomActionPacket
        {
            Action = RansomActionKind.Pay,
            RansomId = offer.RansomId
        });
        return true;
    }

    public static void OnWarBattleStatus(WarBattleStatusPacket status)
    {
        Messages.Message($"【星环战报】{status.Summary}", MessageTypeDefOf.ThreatBig, false);

        if (status.Phase is WarBattlePhase.Active or WarBattlePhase.DefenderDisconnectedGrace or WarBattlePhase.AttackerDisconnectedGrace)
        {
            ActiveBattle = status;
            return;
        }

        // Battle concluded!
        bool iAmAttacker = string.Equals(status.AttackerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
        if (iAmAttacker && status.Phase == WarBattlePhase.EndedDefenderForfeitCombatLog)
        {
            // Defender combat-logged -> restore attacker's squad cleanly from departure backup!
            PawnTransferService.RequestRecallAwayPawns(status.TargetSettlementKey, emergencyOffline: true);
        }

        if (iAmAttacker && ReplicaClientManager.HasActiveReplica &&
            string.Equals(ReplicaClientManager.ActiveSettlementKey, status.TargetSettlementKey, StringComparison.OrdinalIgnoreCase))
        {
            ReplicaClientManager.CloseReplica(notifyServer: false);
        }

        ActiveBattle = null;
    }
}
