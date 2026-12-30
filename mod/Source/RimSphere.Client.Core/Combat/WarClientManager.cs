using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI;

namespace RimSphere.Client.Combat;

public sealed class ActiveInvaderRecord : IExposable
{
    public string PawnUid = string.Empty;
    public string AttackerPlayerId = string.Empty;
    public string AttackerName = string.Empty;
    public string PawnName = string.Empty;
    public int LocalThingId;
    public bool Drafted = true;
    public bool FireAtWill = true;

    public void ExposeData()
    {
        Scribe_Values.Look(ref PawnUid, "uid", string.Empty);
        Scribe_Values.Look(ref AttackerPlayerId, "atkId", string.Empty);
        Scribe_Values.Look(ref AttackerName, "atkName", string.Empty);
        Scribe_Values.Look(ref PawnName, "name", string.Empty);
        Scribe_Values.Look(ref LocalThingId, "localId", 0);
        Scribe_Values.Look(ref Drafted, "drafted", true);
        Scribe_Values.Look(ref FireAtWill, "fireAtWill", true);
    }
}

/// <summary>
/// Manages Online Real-Time Mirror PvP battles on both Attacker and Defender clients:
/// - Invader edge spawning &amp; attacker-owned remote command authorization
/// - Providing attacker LOS observer positions to ReplicaHostSampler (Anti-MapHack)
/// - Edge extraction, loot carry-home, combat-log forfeit recovery, and Prisoner Ransoms
/// </summary>
public static class WarClientManager
{
    public static WarBattleStatusPacket? ActiveBattle { get; private set; }
    public static List<RansomOfferDto> OpenRansoms { get; set; } = new();

    public static List<ActiveInvaderRecord> GetHostedInvaders() =>
        Current.Game?.GetComponent<RimSphereGameComponent>()?.HostedInvaders ?? new List<ActiveInvaderRecord>();

    public static bool IsLocalDefenderInActiveBattle =>
        RimSphereRuntime.IsConnected &&
        ActiveBattle is { Phase: WarBattlePhase.Active } b &&
        string.Equals(b.DefenderPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);

    public static void EnsureDefenderUnpaused()
    {
        if (!IsLocalDefenderInActiveBattle || Find.TickManager == null) return;
        if (Find.TickManager.CurTimeSpeed == TimeSpeed.Paused)
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
    }

    public static bool TryGetInvader(int localThingId, out ActiveInvaderRecord record)
    {
        foreach (var rec in GetHostedInvaders())
        {
            if (rec.LocalThingId == localThingId)
            {
                record = rec;
                return true;
            }
        }
        record = null!;
        return false;
    }

    // Captured invaders keep their record for ransom. The record alone must
    // never grant control, sight or a combat AI after capture or recruitment.
    internal static bool IsDeployedInvader(Pawn pawn) =>
        pawn.Spawned && !pawn.Dead && !pawn.IsPrisoner && !pawn.IsSlaveOfColony && pawn.Faction != Faction.OfPlayer;

    internal static bool TryGetDeployedInvader(Pawn pawn, out ActiveInvaderRecord record) =>
        TryGetInvader(pawn.thingIDNumber, out record) && IsDeployedInvader(pawn);

    internal static bool CanCommandInvader(Pawn pawn) =>
        IsDeployedInvader(pawn) && !pawn.Downed && !pawn.InMentalState;

    public static bool SetInvaderDrafted(Pawn pawn, bool drafted)
    {
        if (pawn == null || !CanCommandInvader(pawn) || !TryGetInvader(pawn.thingIDNumber, out var rec))
            return false;
        if (rec.Drafted == drafted) return true;
        rec.Drafted = drafted;
        if (pawn.drafter != null)
            pawn.drafter.FireAtWill = rec.FireAtWill;
        pawn.jobs?.StopAll(ifLayingKeepLaying: false);
        return true;
    }

    public static bool SetInvaderFireAtWill(Pawn pawn, bool fireAtWill)
    {
        if (pawn == null || !CanCommandInvader(pawn) || !TryGetInvader(pawn.thingIDNumber, out var rec))
            return false;
        if (rec.FireAtWill == fireAtWill) return true;
        rec.FireAtWill = fireAtWill;
        if (pawn.drafter != null)
            pawn.drafter.FireAtWill = fireAtWill;
        if (rec.Drafted && pawn.jobs?.curJob is { playerForced: false, def: var jd } &&
            (jd == JobDefOf.Wait || jd == JobDefOf.Wait_Combat))
            pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
        return true;
    }

    public static (HashSet<int> OwnedThingIds, List<FogOfWarFilter.ObserverPos> Observers) GetInvaderObservers(Map map, string attackerPlayerId)
    {
        var ids = new HashSet<int>();
        var obs = new List<FogOfWarFilter.ObserverPos>();

        foreach (var rec in GetHostedInvaders())
        {
            if (!string.Equals(rec.AttackerPlayerId, attackerPlayerId, StringComparison.OrdinalIgnoreCase))
                continue;

            Pawn? p = map.mapPawns?.AllPawnsSpawned?.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId);
            if (p != null && IsDeployedInvader(p))
            {
                ids.Add(rec.LocalThingId);
                var pos = p.DrawPos;
                obs.Add(new FogOfWarFilter.ObserverPos(pos.x, pos.z));
            }
        }

        return (ids, obs);
    }

    public static bool LaunchWarAttack(SettlementInfoDto target, List<Pawn> squad) =>
        squad.All(p => p.Spawned && ExchangeLedger.LocalMap(p.Map)) &&
        LaunchLoadedWarAttack(target.OwnerPlayerId, target.SettlementKey, target.SettlementName, squad);

    public static bool LaunchLoadedWarAttack(string targetPlayerId, string targetSettlementKey, string targetColonyName, List<Pawn> squad)
    {
        if (!RimSphereRuntime.IsConnected || squad.Count == 0) return false;
        try
        {
            if (RimSphereRuntime.WaitingForSave || RimSphereRuntime.ActiveMode != PlayMode.Independent ||
                ReplicaClientManager.ShouldIsolatePureCoopReplica || squad.Distinct().Count() != squad.Count ||
                squad.Any(p => p.Dead || p.Faction != Faction.OfPlayer || PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _)))
                return false;
            var pawnUids = squad.Select(ExchangeLedger.PawnUid).ToList();
            byte[] packed = ScribeTransferPacker.PackPawns(squad, out int mv, out string summary);
            string nonce = Guid.NewGuid().ToString("N");
            string backupB64 = Convert.ToBase64String(packed);

            if (packed.Length > ProtocolConstants.MaxControlPayloadBytes - 8192) return false;
            if (!RimSphereRuntime.Transport.Send(new WarAttackRequestPacket
            {
                ClientNonce = nonce,
                TargetPlayerId = targetPlayerId,
                TargetSettlementKey = targetSettlementKey,
                PawnUids = pawnUids,
                DeclaredMarketValue = mv,
                Summary = summary,
                PayloadBlob = packed
            })) return false;

            PawnTransferService.TrackPendingOutbound(nonce, TransferKind.WarAttackPawns, pawnUids, packed);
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
                    BackupIndex = i, BackupPayloadBase64 = backupB64
                });
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
                if (Find.WorldPawns != null && Find.WorldPawns.Contains(p))
                    Find.WorldPawns.RemovePawn(p);
            }

            Find.ColonistBar?.MarkColonistsDirty();
            Messages.Message(string.Format(RimText.Get("已向「{0}」发射进攻部队（{1}）！"), targetColonyName, summary), MessageTypeDefOf.ThreatBig, false);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[RimSphere.War] LaunchLoadedWarAttack failed: {ex}");
            Messages.Message(string.Format(RimText.Get("发射进攻失败：{0}"), ex.Message), MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    // Bind arriving attackers to the live battle.
    public static void OnInvadersDelivered(TransferDeliverPacket pkt)
    {
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home == null) return;

        try
        {
            Faction enemyFaction = Find.FactionManager.AllFactions
                    .FirstOrDefault(f => !f.IsPlayer && !f.Hidden && !f.defeated &&
                                         f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction)
                ?? Find.FactionManager.FirstFactionOfDef(FactionDefOf.Pirate)
                ?? Find.FactionManager.RandomEnemyFaction()
                ?? Faction.OfMechanoids;

            List<Pawn> invaders = ScribeTransferPacker.UnpackPawns(pkt.PayloadBlob, enemyFaction);

            if (!CellFinder.TryFindRandomEdgeCellWith(c => c.Standable(home) && !c.Fogged(home), home, CellFinder.EdgeRoadChance_Hostile, out IntVec3 entry))
                entry = CellFinder.RandomEdgeCell(home);

            var hosted = GetHostedInvaders();
            var spawned = new List<Pawn>(invaders.Count);
            for (int i = 0; i < invaders.Count; i++)
            {
                Pawn inv = invaders[i];
                IntVec3 spawnCell = CellFinder.RandomClosewalkCellNear(entry, home, 6);
                if (!spawnCell.Standable(home) || spawnCell.Fogged(home))
                    spawnCell = entry;

                string uid = i < pkt.PawnUids.Count ? pkt.PawnUids[i] : $"{pkt.FromPlayerId}_war_{inv.thingIDNumber}";
                hosted.RemoveAll(r => r.LocalThingId == inv.thingIDNumber || string.Equals(r.PawnUid, uid, StringComparison.OrdinalIgnoreCase));
                hosted.Add(new ActiveInvaderRecord
                {
                    PawnUid = uid,
                    AttackerPlayerId = pkt.FromPlayerId,
                    AttackerName = pkt.FromPlayerName,
                    PawnName = inv.LabelShortCap ?? "Raider",
                    LocalThingId = inv.thingIDNumber,
                    Drafted = true,
                    FireAtWill = true
                });
                GenSpawn.Spawn(inv, spawnCell, home, WipeMode.Vanish);
                if (inv.drafter != null)
                    inv.drafter.FireAtWill = true;
                bool canAutoAttack = !inv.WorkTagIsDisabled(WorkTags.Violent) &&
                                     (!inv.RaceProps.Animal || !inv.RaceProps.packAnimal);
                Job holdJob = JobMaker.MakeJob(canAutoAttack ? JobDefOf.Wait_Combat : JobDefOf.Wait);
                holdJob.expiryInterval = 180;
                inv.jobs?.StartJob(holdJob, JobCondition.InterruptForced);
                spawned.Add(inv);
            }

            if (Find.TickManager?.CurTimeSpeed == TimeSpeed.Paused)
                Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;

            ReplicaHostSampler.RefreshHostileSnapshotFor(pkt.FromPlayerId);

            DeliveryLedger.Confirm(pkt.TransferId);
            Find.LetterStack.ReceiveLetter(
                string.Format(RimText.Get("【玩家进攻】{0} 攻打你的殖民地！"), pkt.FromPlayerName),
                string.Format(RimText.Get("敌对玩家 {0} 率领 {1} 已从地图边缘突入你的殖民地！\n交战期间无法暂停游戏，请立即组织防御。"), pkt.FromPlayerName, pkt.Summary),
                LetterDefOf.ThreatBig,
                new LookTargets(entry, home));
        }
        catch (Exception ex)
        {
            if (DeliveryLedger.Received(pkt.TransferId)) return;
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
        Messages.Message(RimText.Get("已发出战场撤离指令：存活且未倒地的出征人员与随行动物将携带背包战利品撤回本基地。"), MessageTypeDefOf.NeutralEvent, false);
    }

    // Resolve retreat for the current encounter.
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

        var hosted = GetHostedInvaders();
        var matching = hosted
            .Where(r => string.Equals(r.AttackerPlayerId, ActiveBattle.AttackerPlayerId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var rec in matching)
        {
            Pawn? p = home.mapPawns.AllPawnsSpawned.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId)
                ?? home.mapPawns.AllPawns.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId);
            if (p == null || p.Dead)
            {
                deadUids.Add(rec.PawnUid);
                hosted.Remove(rec);
                continue;
            }

            if (p.Downed || p.IsPrisoner || p.IsSlaveOfColony || p.Faction == Faction.OfPlayer)
            {
                // Captured/downed invader stays for Prisoner Ransom!
                capturedUids.Add(rec.PawnUid);
                continue;
            }

            extractedPawns.Add(p);
            extractedUids.Add(rec.PawnUid);
        }

        if (extractedPawns.Count > 0)
        {
            byte[] packed = ScribeTransferPacker.PackPawns(extractedPawns, out int mv, out string summary);
            if (packed.Length > ProtocolConstants.MaxControlPayloadBytes - 8192 ||
                !RimSphereRuntime.Transport.Send(new TransferPreparePacket
            {
                ClientNonce = Guid.NewGuid().ToString("N"),
                Kind = TransferKind.PawnReturn,
                TargetPlayerId = ActiveBattle.AttackerPlayerId,
                TargetSettlementKey = ActiveBattle.TargetSettlementKey,
                PawnUids = extractedUids,
                DeclaredMarketValue = mv,
                Summary = string.Format(RimText.Get("战后撤回：{0}"), summary),
                PayloadBlob = packed
            }))
            {
                Messages.Message(RimText.Get("返程申请无法发出，请恢复连接后重试。"), MessageTypeDefOf.RejectInput, false);
                return;
            }
            hosted.RemoveAll(h => extractedUids.Contains(h.PawnUid));
            foreach (var p in extractedPawns)
            {
                try { Verse.AI.Group.LordUtility.GetLord(p)?.RemovePawn(p); } catch { }
                if (p.Spawned) p.DeSpawn(DestroyMode.Vanish);
            }
        }

        RimSphereRuntime.Transport.Send(new WarSettlementReportPacket
        {
            BattleId = ActiveBattle.BattleId,
            FinalPhase = extractedPawns.Count > 0 ? WarBattlePhase.EndedAttackerRetreated : WarBattlePhase.EndedAttackerDefeated,
            ExtractedPawnUids = extractedUids,
            DeadPawnUids = deadUids,
            CapturedPawnUids = capturedUids,
            Summary = string.Format(RimText.Get("战报：成功撤回 {0} 个单位 · 倒地/被俘无法撤离 {1} 个单位 · 阵亡 {2} 个单位"), extractedUids.Count, capturedUids.Count, deadUids.Count)
        });
    }

    public static int RevokeInvaders(IEnumerable<string> pawnUids)
    {
        var uidSet = new HashSet<string>(pawnUids ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        if (uidSet.Count == 0) return 0;
        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        var hosted = GetHostedInvaders();
        var toRemove = hosted.Where(r => uidSet.Contains(r.PawnUid)).ToList();
        int removed = 0;

        foreach (var rec in toRemove)
        {
            Pawn? p = home?.mapPawns?.AllPawnsSpawned?.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId)
                ?? home?.mapPawns?.AllPawns?.FirstOrDefault(x => x.thingIDNumber == rec.LocalThingId);
            if (p != null)
            {
                try
                {
                    if (p.ParentHolder is Pawn_CarryTracker ct)
                        ct.TryDropCarriedThing(ct.pawn.Position, ThingPlaceMode.Near, out _);
                    try { Verse.AI.Group.LordUtility.GetLord(p)?.RemovePawn(p); } catch { }
                    if (!p.Destroyed) p.Destroy(DestroyMode.Vanish);
                    removed++;
                }
                catch { }
            }
            hosted.Remove(rec);
        }
        return removed;
    }

    public static bool OfferPrisonerForRansom(Pawn capturedInvader, int silver)
    {
        if (!RimSphereRuntime.IsConnected || !TryGetInvader(capturedInvader.thingIDNumber, out var rec))
            return false;

        try
        {
            byte[] blob = ScribeTransferPacker.PackPawns(new List<Pawn> { capturedInvader }, out _, out _);
            if (capturedInvader.Spawned) capturedInvader.DeSpawn(DestroyMode.Vanish);
            GetHostedInvaders().Remove(rec);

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
            Messages.Message(string.Format(RimText.Get("生成俘虏赎回单失败：{0}"), ex.Message), MessageTypeDefOf.RejectInput, false);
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
            Messages.Message(string.Format(RimText.Get("信标范围内白银不足（需 {0}，当前 {1}）。"), offer.RansomSilver, silver), MessageTypeDefOf.RejectInput, false);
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
        Messages.Message(string.Format(RimText.Get("【星环战报】{0}"), status.Summary), MessageTypeDefOf.ThreatBig, false);

        if (status.Phase is WarBattlePhase.Active or WarBattlePhase.DefenderDisconnectedGrace or WarBattlePhase.AttackerDisconnectedGrace)
        {
            ActiveBattle = status;
            if (status.Phase == WarBattlePhase.Active)
                EnsureDefenderUnpaused();
            return;
        }

        // Battle concluded!
        bool iAmAttacker = string.Equals(status.AttackerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
        if (iAmAttacker && status.Phase == WarBattlePhase.EndedDefenderForfeitCombatLog)
        {
            // Defender combat-logged -> restore attacker's squad cleanly from departure backup!
            PawnTransferService.RestoreAwayPawnsFromBackupLocally(
                status.TargetSettlementKey,
                RimText.Get("防守方战斗中断线判负，出征小人已按出发快照安全归队。"));
        }
        else if (iAmAttacker && status.DeadPawnUids.Count > 0)
        {
            var deadSet = new HashSet<string>(status.DeadPawnUids, StringComparer.OrdinalIgnoreCase);
            PawnTransferService.GetAwayPawns().RemoveAll(a => deadSet.Contains(a.PawnUid));
            Find.ColonistBar?.MarkColonistsDirty();
        }

        if (iAmAttacker && ReplicaClientManager.HasActiveReplica &&
            string.Equals(ReplicaClientManager.ActiveSettlementKey, status.TargetSettlementKey, StringComparison.OrdinalIgnoreCase))
        {
            ReplicaClientManager.CloseReplica(notifyServer: false);
        }

        ActiveBattle = null;
    }
}
