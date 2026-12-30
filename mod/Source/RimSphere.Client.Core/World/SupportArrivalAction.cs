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
            return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("请先在独立殖民地模式下连接服务器。"));

        if (string.IsNullOrEmpty(TargetPlayerId) ||
            string.Equals(TargetPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("不能向自己的殖民地发起跨服行动。"));

        InspectPayload(pods, out int colonistCount, out int itemCount);
        bool pvpAllowed = RimSphereRuntime.ServerAllowPvpWar;

        if (IsAttack)
        {
            if (!pvpAllowed)
                return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("当前服务器处于和平模式，禁止玩家间进攻。"));
            if (!IsTargetOnline(SettlementKey, TargetPlayerId))
                return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("对方当前不在线，无法发起进攻。"));
            if (colonistCount <= 0)
                return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("舱内没有可出征的本方殖民者。"));
            return true;
        }

        if (colonistCount <= 0 && itemCount <= 0)
            return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("舱内没有可派遣的本方殖民者或支援物资。"));

        if (colonistCount > 0)
        {
            if (SettlementKey.StartsWith("#home/", StringComparison.Ordinal))
                return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("附属据点仅支持运送物资。"));
            if (!IsTargetOnline(SettlementKey, TargetPlayerId))
                return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("对方当前不在线，无法派遣支援小人。"));
            if (!IsSupportRequested(SettlementKey))
                return FloatMenuAcceptanceReport.WithFailReason(RimText.Get("对方未发起支援请求，暂时无法派兵支援。"));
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
                        if (IsEligiblePlayerPawn(p))
                        {
                            container.Remove(p);
                            pawns.Add(p);
                        }
                        else
                        {
                            // Keep non-eligible pawns (e.g. guests/other factions) safe and refund them home.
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
                : (stl?.SettlementName ?? string.Format(RimText.Get("{0}的殖民地"), TargetPlayerId));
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
                    Messages.Message(string.Format(RimText.Get("进攻「{0}」未能发起，部队与物资已退回本基地。"), displayLabel), MessageTypeDefOf.RejectInput, false);
                }
                else if (realCargo.Count > 0 || refundOnlyPawns.Count > 0)
                {
                    RefundToHome(realCargo.Concat(refundOnlyPawns.Cast<Thing>()).ToList());
                    Messages.Message(RimText.Get("进攻部队已出击，随舱非出战人员/物资已退回本基地。"), MessageTypeDefOf.NeutralEvent, false);
                }
                return;
            }

            string primary = SettlementKey.StartsWith("#home/", StringComparison.Ordinal)
                ? SettlementKey.Split('/', 5).Last() : SettlementKey;
            string address = DeliveryLedger.Address(primary, tile.Layer.LayerID, tile.tileId);
            bool ok = (pawns.Count > 0 || realCargo.Count > 0) &&
                PawnTransferService.DispatchLoadedSupport(
                    TargetPlayerId,
                    SettlementKey,
                    displayLabel,
                    pawns,
                    realCargo,
                    kind,
                    HostCanControl,
                    autoOpenReplica: pawns.Count > 0, cargoAddress: address);

            if (!ok)
            {
                RefundToHome(pawns.Cast<Thing>().Concat(realCargo).Concat(refundOnlyPawns.Cast<Thing>()).ToList());
                Messages.Message(string.Format(RimText.Get("支援未能送达「{0}」，人员与物资已退回本基地。"), displayLabel), MessageTypeDefOf.RejectInput, false);
            }
            else if (refundOnlyPawns.Count > 0)
            {
                RefundToHome(refundOnlyPawns.Cast<Thing>().ToList());
                Messages.Message(RimText.Get("非本方人员/动物无法随行，已自动退回本基地。"), MessageTypeDefOf.NeutralEvent, false);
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
            string targetText = string.IsNullOrEmpty(colonyLabel) ? RimText.Get("目标殖民地") : $"「{colonyLabel}」";
            string missionTag = isAttack ? RimText.Get("进攻部队") : RimText.Get("支援部队");
            Messages.Message(string.Format(RimText.Get("穿梭机已将{0}送抵{1}，空机已自动返航降落本基地。"), missionTag, targetText), MessageTypeDefOf.PositiveEvent, false);
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("SUPPORT", $"空穿梭机返航降落失败，改为直接空投归还：{ex.Message}");
            RefundToHome(new List<Thing> { shuttle });
        }
    }

    // Dedicated servers may list historic saves. An owner in the lobby or
    // playing a different save cannot receive pawns or defend this one.
    internal static bool IsTargetOnline(string settlementKey, string ownerPlayerId) =>
        RimSphereRuntime.Players.Any(p => p.Online &&
            string.Equals(p.PlayerId, ownerPlayerId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.HostedHomeKey, settlementKey, StringComparison.OrdinalIgnoreCase)) &&
        RimSphereRuntime.Settlements.Any(s => s.ColonistCount >= 0 &&
            string.Equals(s.OwnerPlayerId, ownerPlayerId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase));

    private static bool IsEligiblePlayerPawn(Pawn p) =>
        p != null && !p.Dead && p.Faction == Faction.OfPlayer &&
        (p.RaceProps.Humanlike || p.RaceProps.Animal) &&
        !PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _);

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
                    if (IsEligiblePlayerPawn(p))
                        colonistCount++;
                }
                else
                {
                    itemCount++;
                }
            }
        }
    }

    // Build the actions available at the selected destination.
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

        string label = string.IsNullOrEmpty(colonyLabel) ? RimText.Get("对方殖民地") : colonyLabel;
        bool pvpAllowed = RimSphereRuntime.ServerAllowPvpWar;
        bool online = IsTargetOnline(settlementKey, ownerPlayerId);
        bool helpRequested = IsSupportRequested(settlementKey);
        InspectPayload(pods, out int colonistCount, out int itemCount);
        string prefix = isShuttle ? RimText.Get("穿梭机") : RimText.Get("空投");

        if (colonistCount > 0)
        {
            if (settlementKey.StartsWith("#home/", StringComparison.Ordinal))
            {
                yield return new FloatMenuOption(RimText.Get("附属据点只接收物资，人员或动物请派往主据点"), null);
                yield break;
            }
            if (!online)
            {
                yield return new FloatMenuOption(
                    pvpAllowed ? string.Format(RimText.Get("无法进攻或支援「{0}」（对方离线）"), label) : string.Format(RimText.Get("无法支援「{0}」（对方离线）"), label),
                    null);
                yield break;
            }

            if (helpRequested)
            {
                string exclusiveLabel = string.Format(RimText.Get("{0}支援「{1}」（仅我方操控）"), prefix, label);
                foreach (var opt in TransportersArrivalActionUtility.GetFloatMenuOptions(
                             () => true,
                             () => new TransportersArrivalAction_RimSphereSupport(settlementKey, ownerPlayerId, label, hostCanControl: false, isShuttle),
                             exclusiveLabel,
                             launchAction,
                             tile))
                    yield return opt;

                string sharedLabel = string.Format(RimText.Get("{0}支援「{1}」（允许对方共同操控）"), prefix, label);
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
                string attackLabel = string.Format(RimText.Get("{0}进攻「{1}」"), prefix, label);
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
                yield return new FloatMenuOption(string.Format(RimText.Get("无法支援「{0}」（对方未发起支援请求，且当前服务器为和平模式）"), label), null);
            }
        }
        else if (itemCount > 0)
        {
            string cargoLabel = string.Format(RimText.Get("{0}运送物资支援「{1}」"), prefix, label) +
                (settlementKey.StartsWith("#home/", StringComparison.Ordinal) ? RimText.Get("（附属据点）") : online ? "" : RimText.Get("（离线可寄存）"));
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
            yield return new FloatMenuOption(string.Format(RimText.Get("{0}前往「{1}」（舱内无本方人员或物资）"), prefix, label), null);
        }
    }
}
