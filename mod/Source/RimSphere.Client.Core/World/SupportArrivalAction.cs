using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimSphere.Client.World;

/// <summary>
/// World-map arrival action for real player-launched Transport Pods or Passenger Shuttles
/// reinforcing or supplying another player's independent colony.
/// Consumes actual built pods/chemfuel; Odyssey shuttles automatically drop passengers
/// and return empty to the supporter's home base.
/// </summary>
public sealed class TransportersArrivalAction_RimSphereSupport : TransportersArrivalAction
{
    public string SettlementKey = string.Empty;
    public string TargetPlayerId = string.Empty;
    public string ColonyLabel = string.Empty;
    public bool HostCanControl;
    public bool IsShuttle;
    public bool IsAttack;

    public TransportersArrivalAction_RimSphereSupport() { }

    public TransportersArrivalAction_RimSphereSupport(
        string settlementKey,
        string targetPlayerId,
        string colonyLabel,
        bool hostCanControl,
        bool isShuttle,
        bool isAttack = false)
    {
        SettlementKey = settlementKey ?? string.Empty;
        TargetPlayerId = targetPlayerId ?? string.Empty;
        ColonyLabel = colonyLabel ?? string.Empty;
        HostCanControl = hostCanControl;
        IsShuttle = isShuttle;
        IsAttack = isAttack;
    }

    public override bool GeneratesMap => false;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref SettlementKey, "rs_stl", string.Empty);
        Scribe_Values.Look(ref TargetPlayerId, "rs_targetId", string.Empty);
        Scribe_Values.Look(ref ColonyLabel, "rs_label", string.Empty);
        Scribe_Values.Look(ref HostCanControl, "rs_hostCtrl", false);
        Scribe_Values.Look(ref IsShuttle, "rs_isShuttle", false);
        Scribe_Values.Look(ref IsAttack, "rs_isAtk", false);
    }

    private static bool IsSupportRequested(string settlementKey) =>
        RimSphereRuntime.Settlements.Any(s =>
            string.Equals(s.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase) && s.UnderRaid);

    public override FloatMenuAcceptanceReport StillValid(IEnumerable<IThingHolder> pods, PlanetTile destinationTile)
    {
        if (!RimSphereRuntime.IsConnected || ReplicaClientManager.ShouldIsolatePureCoopReplica)
            return FloatMenuAcceptanceReport.WithFailReason("请先在独立殖民地模式下连接服务器。");

        if (string.IsNullOrEmpty(TargetPlayerId) ||
            string.Equals(TargetPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            return FloatMenuAcceptanceReport.WithFailReason("不能向自己的殖民地发起跨服行动。");

        InspectPayload(pods, out int colonistCount, out int itemCount);
        bool pvpAllowed = RimSphereRuntime.ServerAllowPvpWar;

        if (IsAttack)
        {
            if (!pvpAllowed)
                return FloatMenuAcceptanceReport.WithFailReason("当前服务器处于和平模式，禁止玩家间进攻。");
            if (!IsTargetOnline(SettlementKey, TargetPlayerId))
                return FloatMenuAcceptanceReport.WithFailReason("对方当前不在线，无法发起进攻。");
            if (colonistCount <= 0)
                return FloatMenuAcceptanceReport.WithFailReason("舱内没有可出征的本方殖民者。");
            return true;
        }

        if (colonistCount <= 0 && itemCount <= 0)
            return FloatMenuAcceptanceReport.WithFailReason("舱内没有可派遣的本方殖民者或支援物资。");

        if (colonistCount > 0)
        {
            if (!IsTargetOnline(SettlementKey, TargetPlayerId))
                return FloatMenuAcceptanceReport.WithFailReason("对方当前不在线，无法派遣支援小人。");
            if (!IsSupportRequested(SettlementKey))
                return FloatMenuAcceptanceReport.WithFailReason("对方未发起支援请求，暂时无法派兵支援。");
        }

        return true;
    }

    public override void Arrived(List<ActiveTransporterInfo> transporters, PlanetTile tile)
    {
        var pawns = new List<Pawn>();
        var cargoItems = new List<Thing>();
        Thing? shuttle = null;

        try
        {
            foreach (var info in transporters)
            {
                if (info == null) continue;

                if (IsShuttle && shuttle == null)
                    shuttle = info.RemoveShuttle();

                var container = info.innerContainer;
                if (container == null) continue;

                var contents = container.ToList();
                foreach (var thing in contents)
                {
                    if (thing == null) continue;
                    if (shuttle != null && ReferenceEquals(thing, shuttle))
                        continue;

                    if (thing is Pawn p)
                    {
                        if (!p.Dead && p.Faction == Faction.OfPlayer && p.RaceProps.Humanlike &&
                            !PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _))
                        {
                            container.Remove(p);
                            pawns.Add(p);
                        }
                        else
                        {
                            // Keep non-eligible pawns (e.g. animals/guests) safe and refund them home.
                            container.Remove(p);
                            cargoItems.Add(p);
                        }
                    }
                    else
                    {
                        container.Remove(thing);
                        cargoItems.Add(thing);
                    }
                }
            }

            // Separate genuine non-pawn cargo from any non-eligible pawns.
            var realCargo = new List<Thing>(cargoItems.Count);
            var refundOnlyPawns = new List<Pawn>();
            foreach (var item in cargoItems)
            {
                if (item is Pawn nonEligiblePawn)
                    refundOnlyPawns.Add(nonEligiblePawn);
                else
                    realCargo.Add(item);
            }

            var stl = RimSphereRuntime.Settlements.FirstOrDefault(s =>
                string.Equals(s.SettlementKey, SettlementKey, StringComparison.OrdinalIgnoreCase));
            string displayLabel = !string.IsNullOrEmpty(ColonyLabel)
                ? ColonyLabel
                : (stl?.SettlementName ?? $"{TargetPlayerId}的殖民地");
            TransferKind kind = stl?.UnderRaid == true
                ? TransferKind.RaidReinforcePawns
                : TransferKind.VisitSupportPawns;

            if (IsAttack)
            {
                bool atkOk = pawns.Count > 0 &&
                    Combat.WarClientManager.LaunchLoadedWarAttack(TargetPlayerId, SettlementKey, displayLabel, pawns);
                if (!atkOk)
                {
                    RefundToHome(pawns.Cast<Thing>().Concat(realCargo).Concat(refundOnlyPawns.Cast<Thing>()).ToList());
                    Messages.Message($"进攻「{displayLabel}」未能发起，部队与物资已退回本基地。", MessageTypeDefOf.RejectInput, false);
                }
                else if (realCargo.Count > 0 || refundOnlyPawns.Count > 0)
                {
                    RefundToHome(realCargo.Concat(refundOnlyPawns.Cast<Thing>()).ToList());
                    Messages.Message("进攻部队已出击，随舱非出战人员/物资已退回本基地。", MessageTypeDefOf.NeutralEvent, false);
                }
                return;
            }

            bool ok = (pawns.Count > 0 || realCargo.Count > 0) &&
                PawnTransferService.DispatchLoadedSupport(
                    TargetPlayerId,
                    SettlementKey,
                    displayLabel,
                    pawns,
                    realCargo,
                    kind,
                    HostCanControl,
                    autoOpenReplica: pawns.Count > 0);

            if (!ok)
            {
                RefundToHome(pawns.Cast<Thing>().Concat(realCargo).Concat(refundOnlyPawns.Cast<Thing>()).ToList());
                Messages.Message($"支援未能送达「{displayLabel}」，人员与物资已退回本基地。", MessageTypeDefOf.RejectInput, false);
            }
            else if (refundOnlyPawns.Count > 0)
            {
                RefundToHome(refundOnlyPawns.Cast<Thing>().ToList());
                Messages.Message("非本方殖民者无法随支援派遣，已自动退回本基地。", MessageTypeDefOf.NeutralEvent, false);
            }
        }
        catch (Exception ex)
        {
            RimSphereLog.Error("SUPPORT", "载具支援抵达处理异常", ex);
            RefundToHome(pawns.Cast<Thing>().Concat(cargoItems).ToList());
        }
        finally
        {
            if (shuttle != null)
                ReturnEmptyShuttleHome(shuttle, ColonyLabel, IsAttack);
        }
    }

    private static void RefundToHome(List<Thing> things)
    {
        if (things.Count == 0) return;
        Map? home = ReplicaClientManager.GetLocalHomeMap();
        if (home == null) return;
        IntVec3 spot = DropCellFinder.TradeDropSpot(home);
        DropPodUtility.DropThingsNear(spot, home, things, openDelay: 45, leaveSlag: false, canRoofPunch: false, forbid: false);
    }

    private static IntVec3 FindSafeShuttleLandingCell(Map home, ThingDef shuttleDef, Rot4 rot)
    {
        int maxDim = Math.Max(shuttleDef.size.x, shuttleDef.size.z);
        int pad = Math.Max(6, maxDim + 2);
        CellRect safeBounds = CellRect.WholeMap(home).ContractedBy(pad);
        if (safeBounds.IsEmpty)
            return home.Center;

        bool FitsBounds(IntVec3 c) =>
            safeBounds.Contains(c) &&
            GenAdj.OccupiedRect(c, rot, shuttleDef.size).FullyContainedWithin(CellRect.WholeMap(home)) &&
            GenAdj.OccupiedRect(c, Rot4.North, new IntVec2(maxDim, maxDim)).FullyContainedWithin(CellRect.WholeMap(home));

        bool AreaClear(IntVec3 c, bool requireUnroofed, bool requireNoEdifice)
        {
            if (!FitsBounds(c)) return false;
            var rect = GenAdj.OccupiedRect(c, rot, shuttleDef.size);
            foreach (IntVec3 cell in rect)
            {
                if (!cell.InBounds(home) || cell.Fogged(home) || !cell.Standable(home))
                    return false;
                if (requireUnroofed && cell.Roofed(home))
                    return false;
                if (requireNoEdifice && cell.GetEdifice(home) != null)
                    return false;
            }
            return true;
        }

        IntVec3 ClampToSafe(IntVec3 c) =>
            new IntVec3(
                Math.Clamp(c.x, safeBounds.minX, safeBounds.maxX),
                0,
                Math.Clamp(c.z, safeBounds.minZ, safeBounds.maxZ));

        IntVec3 tradeSpot = ClampToSafe(DropCellFinder.TradeDropSpot(home));
        IntVec3 center = ClampToSafe(home.Center);

        if (CellFinder.TryFindRandomCellNear(tradeSpot, home, 45, c => AreaClear(c, requireUnroofed: true, requireNoEdifice: true), out var found))
            return found;
        if (CellFinder.TryFindRandomCellNear(center, home, 65, c => AreaClear(c, requireUnroofed: true, requireNoEdifice: true), out found))
            return found;
        if (CellFinder.TryFindRandomCellNear(tradeSpot, home, 45, c => AreaClear(c, requireUnroofed: false, requireNoEdifice: true), out found))
            return found;
        if (CellFinder.TryFindRandomCellNear(center, home, 65, c => AreaClear(c, requireUnroofed: false, requireNoEdifice: true), out found))
            return found;
        if (CellFinder.TryFindRandomCellNear(tradeSpot, home, 45, c => AreaClear(c, requireUnroofed: false, requireNoEdifice: false), out found))
            return found;
        if (CellFinder.TryFindRandomCellNear(center, home, 65, c => AreaClear(c, requireUnroofed: false, requireNoEdifice: false), out found))
            return found;

        return center;
    }

    private static void ReturnEmptyShuttleHome(Thing shuttle, string colonyLabel, bool isAttack)
    {
        Map? home = ReplicaClientManager.GetLocalHomeMap();
        if (home == null || shuttle.Destroyed)
            return;

        try
        {
            Rot4 rot = shuttle.def.defaultPlacingRot;
            IntVec3 landing = FindSafeShuttleLandingCell(home, shuttle.def, rot);

            var emptyPod = new ActiveTransporterInfo();
            emptyPod.SetShuttle(shuttle);
            emptyPod.openDelay = 60;
            emptyPod.leaveSlag = false;
            TransportersArrivalActionUtility.DropShuttle(emptyPod, home, landing, rot, Faction.OfPlayer);
            string targetText = string.IsNullOrEmpty(colonyLabel) ? "目标殖民地" : $"「{colonyLabel}」";
            string missionTag = isAttack ? "进攻部队" : "支援部队";
            Messages.Message($"穿梭机已将{missionTag}送抵{targetText}，空机已自动返航降落本基地。", MessageTypeDefOf.PositiveEvent, false);
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("SUPPORT", $"空穿梭机返航降落失败，改为直接空投归还：{ex.Message}");
            RefundToHome(new List<Thing> { shuttle });
        }
    }

    private static bool IsTargetOnline(string settlementKey, string ownerPlayerId)
    {
        if (RimSphereRuntime.Settlements.Any(s =>
                string.Equals(s.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase) &&
                s.ColonistCount >= 0))
            return true;
        return RimSphereRuntime.Players.Any(p =>
            string.Equals(p.PlayerId, ownerPlayerId, StringComparison.OrdinalIgnoreCase));
    }

    private static void InspectPayload(IEnumerable<IThingHolder> pods, out int colonistCount, out int itemCount)
    {
        colonistCount = 0;
        itemCount = 0;
        if (pods == null) return;
        foreach (var holder in pods)
        {
            var inner = holder?.GetDirectlyHeldThings();
            if (inner == null) continue;
            for (int i = 0; i < inner.Count; i++)
            {
                Thing t = inner[i];
                if (t == null) continue;
                if (t is Pawn p)
                {
                    if (!p.Dead && p.Faction == Faction.OfPlayer && p.RaceProps.Humanlike &&
                        !PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _))
                        colonistCount++;
                }
                else
                {
                    itemCount++;
                }
            }
        }
    }

    public static IEnumerable<FloatMenuOption> BuildFloatMenuOptions(
        string settlementKey,
        string ownerPlayerId,
        string colonyLabel,
        PlanetTile tile,
        IEnumerable<IThingHolder> pods,
        Action<PlanetTile, TransportersArrivalAction> launchAction,
        bool isShuttle)
    {
        if (!RimSphereRuntime.IsConnected || ReplicaClientManager.ShouldIsolatePureCoopReplica)
            yield break;

        if (string.IsNullOrEmpty(ownerPlayerId) ||
            string.Equals(ownerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            yield break;

        string label = string.IsNullOrEmpty(colonyLabel) ? "对方殖民地" : colonyLabel;
        bool pvpAllowed = RimSphereRuntime.ServerAllowPvpWar;
        bool online = IsTargetOnline(settlementKey, ownerPlayerId);
        bool helpRequested = IsSupportRequested(settlementKey);
        InspectPayload(pods, out int colonistCount, out int itemCount);
        string prefix = isShuttle ? "穿梭机" : "空投";

        if (colonistCount > 0)
        {
            if (!online)
            {
                yield return new FloatMenuOption(
                    pvpAllowed ? $"无法进攻或支援「{label}」（对方离线）" : $"无法支援「{label}」（对方离线）",
                    null);
                yield break;
            }

            if (helpRequested)
            {
                string exclusiveLabel = $"{prefix}支援「{label}」（仅我方操控）";
                foreach (var opt in TransportersArrivalActionUtility.GetFloatMenuOptions(
                             () => true,
                             () => new TransportersArrivalAction_RimSphereSupport(settlementKey, ownerPlayerId, label, hostCanControl: false, isShuttle),
                             exclusiveLabel,
                             launchAction,
                             tile))
                    yield return opt;

                string sharedLabel = $"{prefix}支援「{label}」（允许对方共同操控）";
                foreach (var opt in TransportersArrivalActionUtility.GetFloatMenuOptions(
                             () => true,
                             () => new TransportersArrivalAction_RimSphereSupport(settlementKey, ownerPlayerId, label, hostCanControl: true, isShuttle),
                             sharedLabel,
                             launchAction,
                             tile))
                    yield return opt;
            }

            if (pvpAllowed)
            {
                string attackLabel = $"{prefix}进攻「{label}」";
                foreach (var opt in TransportersArrivalActionUtility.GetFloatMenuOptions(
                             () => true,
                             () => new TransportersArrivalAction_RimSphereSupport(settlementKey, ownerPlayerId, label, hostCanControl: false, isShuttle, isAttack: true),
                             attackLabel,
                             launchAction,
                             tile))
                    yield return opt;
            }

            if (!helpRequested && !pvpAllowed)
            {
                yield return new FloatMenuOption($"无法支援「{label}」（对方未发起支援请求，且当前服务器为和平模式）", null);
            }
        }
        else if (itemCount > 0)
        {
            string cargoLabel = $"{prefix}运送物资支援「{label}」" + (online ? string.Empty : "（对方离线，上线后自动送达）");
            foreach (var opt in TransportersArrivalActionUtility.GetFloatMenuOptions(
                         () => true,
                         () => new TransportersArrivalAction_RimSphereSupport(settlementKey, ownerPlayerId, label, hostCanControl: false, isShuttle),
                         cargoLabel,
                         launchAction,
                         tile))
                yield return opt;
        }
        else
        {
            yield return new FloatMenuOption($"{prefix}前往「{label}」（舱内无本方人员或物资）", null);
        }
    }
}
