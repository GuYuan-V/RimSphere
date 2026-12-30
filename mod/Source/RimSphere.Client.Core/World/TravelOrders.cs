using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimSphere.Client.World;

// Only the live owner executes these orders. Never run a remotely supplied
// gizmo, menu callback or debug command on the owner's game.
internal static class TravelOrders
{
    private static string Changed => RimText.Get("队伍或穿梭机状态已变化，请重新选择。");
    private static readonly ConditionalWeakTable<Game, Queue<(string Sender, string Id)>> Recent = new();
    [ThreadStatic] private static bool _launching;

    internal static bool IsShuttleAction(string label) =>
        label is "Board" or "Unload" or "RefuelFromCargo" or "LaunchFromMap" or "LaunchFromCaravan";

    internal static bool HasTravelPermission(RemoteCommandPacket cmd)
    {
        bool shuttle = IsShuttleAction(cmd.Label);
        if (UI.CoopAccess.TryGetMemberPermissions(cmd.SenderPlayerId, cmd.SettlementKey, out var perms))
            return shuttle ? perms.CanUseShuttle() : perms.CanControlHostPawns();
        return cmd.MayControlHostPawns;
    }

    internal static string? Execute(Map map, RemoteCommandPacket cmd, TravelGroupDto group)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null || map.Disposed ||
            ReplicaClientManager.IsReplicaMap(map) || !HasTravelPermission(cmd) || group.Locked ||
            string.IsNullOrEmpty(cmd.SenderPlayerId) ||
            !string.Equals(ReplicaHostSampler.FriendlyStreamKey(map), cmd.SettlementKey, StringComparison.OrdinalIgnoreCase))
            return RimText.Get("没有权限操作这支队伍。");
        if (!TravelStatePacket.ValidOrder(cmd) || group.Kind == TravelKind.Flight ||
            cmd.DefName != group.Kind.ToString() || cmd.ClickedThingIds[0] != group.Id ||
            cmd.PackedCells[1] != group.Version || cmd.PackedCells[3] != group.TileId ||
            cmd.PackedCells[4] != group.LayerId || !SharedWorldSync.ValidTile(group.TileId, group.LayerId))
            return Changed;

        // A duplicate can still arrive on the same simulation tick, before a
        // new sample reports the effect of the first command.
        var recent = Recent.GetOrCreateValue(Current.Game);
        var key = (cmd.SenderPlayerId, cmd.RequestId);
        if (recent.Contains(key)) return RimText.Get("这条行程指令已处理。");
        if (recent.Count >= 256) recent.Dequeue();
        recent.Enqueue(key);

        using var remote = new UI.CoopAccess.RemoteScope();
        var origin = new PlanetTile(group.TileId, group.LayerId);
        Caravan? caravan = null;
        Building_PassengerShuttle? shuttle;
        if (group.Kind == TravelKind.Caravan)
        {
            caravan = Find.WorldObjects.Caravans.FirstOrDefault(c => c.ID == group.Id);
            if (caravan == null || !caravan.Spawned || !caravan.IsPlayerControlled || caravan.Tile != origin ||
                caravan.PawnsListForReading.Any(Restricted)) return Changed;
            if (cmd.Label == "Stop")
            {
                if (!caravan.pather.Moving) return RimText.Get("远行队已经停下。");
                caravan.pather.StopDead();
                return null;
            }
            if (cmd.Label == "Move") return Move(map, caravan, cmd);
            shuttle = caravan.Shuttle;
            if (shuttle == null || shuttle.Spawned || CaravanInventoryUtility.GetOwnerOf(caravan, shuttle) == null)
                return Changed;
        }
        else if (group.Kind == TravelKind.Boarded)
        {
            shuttle = map.listerThings.AllThings.OfType<Building_PassengerShuttle>()
                .FirstOrDefault(s => s.thingIDNumber == group.Id);
            if (shuttle == null || !shuttle.Spawned || shuttle.Map != map || map.Tile != origin ||
                shuttle.TransporterComp == null || shuttle.TransporterComp.innerContainer.OfType<Pawn>().Any(Restricted))
                return Changed;
        }
        else return Changed;

        if (!ModsConfig.OdysseyActive || shuttle.Destroyed || shuttle.Faction != Faction.OfPlayer ||
            shuttle.ShuttleComp?.IsPlayerShuttle != true || shuttle.TransporterComp == null ||
            shuttle.LaunchableComp == null || shuttle.RefuelableComp == null)
            return RimText.Get("只能操作本方的载人穿梭机。");
        if (cmd.Label == "RefuelFromCargo") return Refuel(shuttle, caravan, cmd.IntValue);
        // A caravan carries a despawned shuttle. Only the native caravan launch
        // check can validate it without a map or a loading group.
        if (caravan != null)
            return cmd.Label == "LaunchFromCaravan" ? Launch(map, shuttle, caravan, origin, cmd) : Changed;

        var transporter = shuttle.TransporterComp;
        if (transporter.LoadingInProgressOrReadyToLaunch)
        {
            // TryLaunch and CancelLoad affect the entire group. No unsampled
            // transporters or passengers may accompany this order.
            var pods = transporter.TransportersInGroup(map);
            if (pods is not { Count: 1 } || pods[0] != transporter) return Changed;
        }
        else if (cmd.Label != "Board") return RimText.Get("穿梭机尚未开始装载。");
        if (cmd.Label == "Board") return Board(map, shuttle, cmd.IntValue);
        // Direct EnterTransporter orders are not included in leftToLoad.
        if (map.mapPawns.AllPawnsSpawned.Any(p => Boarding(p, shuttle)))
            return RimText.Get("还有乘员正在登机，请等待或先停止他们的登机指令。");
        if (cmd.Label == "Unload")
        {
            if (!shuttle.ShuttleComp.ShowLoadingGizmos || shuttle.ShuttleComp.Autoload ||
                !transporter.innerContainer.Any) return RimText.Get("穿梭机当前无法卸载。");
            return transporter.CancelLoad() ? null : Changed;
        }
        if (cmd.Label != "LaunchFromMap") return Changed;
        if (transporter.AnyInGroupHasAnythingLeftToLoad)
            return RimText.Get("仍有乘员或货物未装载，请装载完毕后再发射。");
        return Launch(map, shuttle, null, origin, cmd);
    }

    private static bool Restricted(Pawn pawn) =>
        RemoteControlHost.IsPawnLockedToHost(pawn.thingIDNumber) ||
        Transfer.PawnTransferService.TryGetGuestOwner(pawn.thingIDNumber, out _) ||
        Combat.WarClientManager.TryGetInvader(pawn.thingIDNumber, out _);

    private static bool Boarding(Pawn pawn, Building_PassengerShuttle? shuttle)
    {
        bool Match(Job? job) => job?.def == JobDefOf.EnterTransporter &&
            (shuttle == null || job.targetA.Thing == shuttle);
        if (pawn.jobs == null) return false;
        if (Match(pawn.CurJob)) return true;
        foreach (var queued in pawn.jobs.jobQueue)
            if (Match(queued.job)) return true;
        return false;
    }

    private static string? Board(Map map, Building_PassengerShuttle shuttle, int pawnId)
    {
        var pawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.thingIDNumber == pawnId);
        if (pawn == null || !pawn.Spawned || pawn.Map != map || pawn.Faction != Faction.OfPlayer ||
            pawn.HostFaction != null || Restricted(pawn) || pawn.Dead || pawn.Downed || !pawn.CanTakeOrder ||
            !FloatMenuMakerMap.ShouldGenerateFloatMenuForPawn(pawn).Accepted)
            return RimText.Get("这名殖民者已离开地图、被房主锁定或暂时不能接受指令。");
        if (Boarding(pawn, null) || pawn.IsFormingCaravan() ||
            map.listerThings.ThingsInGroup(ThingRequestGroup.Transporter).Any(t =>
                t.TryGetComp<CompTransporter>() is { LoadingInProgressOrReadyToLaunch: true } other &&
                other.LeftToLoadContains(pawn)))
            return RimText.Get("这名殖民者已有登机或集结安排。");
        if (!shuttle.ShuttleComp.IsAllowedNow(pawn) || !pawn.CanReach(shuttle, PathEndMode.Touch, Danger.Deadly))
            return RimText.Get("这名殖民者无法到达或进入穿梭机。");

        var transporter = shuttle.TransporterComp;
        var passengers = new List<Thing> { pawn };
        foreach (var other in map.mapPawns.AllPawnsSpawned)
            if (Boarding(other, shuttle)) passengers.Add(other);
        float mass = CollectionsMassCalculator.MassUsage(passengers,
            IgnorePawnsInventoryMode.IgnoreIfAssignedToUnload, includePawnsMass: true);
        if (transporter.MassUsage + mass > transporter.MassCapacity) return RimText.Get("登机后将超过穿梭机的载重上限。");

        // Use the same job as CompShuttle's right-click menu. The job driver
        // moves the passenger into the hold only after actually reaching it.
        if (!pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.EnterTransporter, shuttle), JobTag.Misc))
            return RimText.Get("这名殖民者未接受登机指令。");
        if (!transporter.LoadingInProgressOrReadyToLaunch)
            TransporterUtility.InitiateLoading([transporter]);
        return null;
    }

    private static string? Move(Map home, Caravan caravan, RemoteCommandPacket cmd)
    {
        if (caravan.Shuttle != null) return RimText.Get("携带穿梭机的远行队需要发射才能移动。");
        if (!SharedWorldSync.ValidTile(cmd.IntValue, cmd.PackedCells[0]) ||
            cmd.PackedCells[0] != caravan.Tile.Layer.LayerID) return RimText.Get("远行队不能步行到该地块。");
        if (caravan.autoJoinable && CaravanExitMapUtility.AnyoneTryingToJoinCaravan(caravan))
            return RimText.Get("还有人正在加入远行队，请等待集结完成。");
        var destination = new PlanetTile(cmd.IntValue, cmd.PackedCells[0]);
        CaravanArrivalAction? arrival = null;
        if (destination == home.Tile && home.IsPlayerHome)
        {
            if (!CaravanArrivalAction_Enter.CanEnter(caravan, home.Parent)) return RimText.Get("暂时无法进入殖民地。");
            arrival = new CaravanArrivalAction_Enter(home.Parent);
        }
        else
        {
            // Match the normal world-map right click on open terrain.
            destination = CaravanUtility.BestGotoDestNear(destination, caravan);
        }
        if (!destination.Valid || !caravan.CanReach(destination) ||
            !caravan.pather.StartPath(destination, arrival, repathImmediately: true)) return RimText.Get("远行队无法抵达目的地。");
        if (caravan.Spawned) caravan.gotoMote.OrderedToTile(destination);
        return null;
    }

    private static string? Refuel(Building_PassengerShuttle shuttle, Caravan? caravan, int requested)
    {
        var refuelable = shuttle.RefuelableComp;
        float available = caravan != null ? CaravanShuttleUtility.FuelInCaravan(caravan) :
            shuttle.TransporterComp.innerContainer.Where(t => refuelable.Props.fuelFilter.Allows(t)).Sum(t => (float)t.stackCount);
        int limit = Mathf.FloorToInt(Mathf.Min(available, shuttle.MaxFuelLevel - shuttle.FuelLevel));
        int amount = requested == -1 ? limit : requested;
        if (amount <= 0 || amount > limit) return RimText.Get("燃料不足或油箱已满，请检查货物和剩余容量。");
        if (caravan != null)
            CaravanShuttleUtility.ConsumeFuelFromCaravanInventory(caravan, amount);
        else
        {
            // This is the private helper behind the map shuttle's native slider.
            var consume = AccessTools.Method(typeof(Building_PassengerShuttle), "ConsumeFuelFromInventory", [typeof(int)]);
            if (consume == null) return RimText.Get("此版本不支持从机舱补充燃料。");
            consume.Invoke(shuttle, [amount]);
        }
        refuelable.Refuel(amount);
        return null;
    }

    // Commit the chosen destination and payload.
    private static string? Launch(Map home, Building_PassengerShuttle shuttle, Caravan? caravan,
        PlanetTile origin, RemoteCommandPacket cmd)
    {
        var launch = shuttle.LaunchableComp;
        var ready = caravan == null ? launch.CanLaunch() : CaravanShuttleUtility.CanLaunchCaravanShuttle(caravan);
        if (!ready.Accepted) return string.IsNullOrEmpty(ready.Reason) ? RimText.Get("穿梭机尚未准备好。") : ready.Reason;
        if (!SharedWorldSync.ValidTile(cmd.IntValue, cmd.PackedCells[0])) return RimText.Get("目的地已失效。");
        var destination = new PlanetTile(cmd.IntValue, cmd.PackedCells[0]);
        if (destination == origin) return RimText.Get("请另选目的地。");
        if (destination.Layer != origin.Layer && !origin.Layer.HasConnectionPathTo(destination.Layer))
            return RimText.Get("穿梭机无法前往该星球图层。");
        int range = launch.MaxLaunchDistanceEver(destination.Layer);
        int distance = Find.WorldGrid.TraversalDistanceBetween(origin, destination, passImpassable: true,
            maxDist: range, canTraverseLayers: true);
        if (distance == int.MaxValue || distance > range)
            return RimText.Get("已超出穿梭机的最大航程。");
        float cost = Mathf.Max(1f, launch.FuelNeededToLaunchAtDist(distance, destination.Layer));
        if (distance > launch.MaxLaunchDistanceAtFuelLevel(shuttle.FuelLevel, destination.Layer) ||
            shuttle.FuelLevel < cost) return RimText.Get("燃料不足，无法抵达目的地。");

        IThingHolder[] pods = [shuttle.TransporterComp];
        TransportersArrivalAction arrival;
        if (destination == home.Tile)
        {
            if (!home.IsPlayerHome || home.Parent.Faction != Faction.OfPlayer || !home.Parent.def.validLaunchTarget ||
                home.Parent.RequiresSignalJammerToReach ||
                !TransportersArrivalAction_LandInSpecificCell.CanLandInSpecificCell(pods, home.Parent))
                return RimText.Get("穿梭机当前无法返回这处殖民地。");
            if (cmd.PackedCells[2] == -1) return RimText.Get("请先在殖民地选择降落点。");
            RemoteCommandPacket.UnpackCell(cmd.PackedCells[2], out int x, out int z);
            var cell = new IntVec3(x, 0, z);
            var rotation = shuttle.def.rotatable ? new Rot4(cmd.Rotation) : shuttle.def.defaultPlacingRot;
            if (!cell.InBounds(home)) return RimText.Get("降落点在地图外。");
            var landing = RoyalTitlePermitWorker_CallShuttle.ShuttleCanLandHere(cell, home, shuttle.def, rotation);
            if (!landing.Accepted) return landing.Reason ?? RimText.Get("此处不能降落。");
            arrival = new TransportersArrivalAction_LandInSpecificCell(home.Parent, cell, rotation, landInShuttle: true);
        }
        else
        {
            string mode = cmd.StuffDefName ?? "";
            if (mode.Length == 0)
            {
                if (cmd.PackedCells[2] != -1 || Find.WorldObjects.AnySettlementBaseAt(destination) ||
                    Find.WorldObjects.AnySiteAt(destination) || Find.WorldObjects.AllWorldObjects.Any(o => o.Tile == destination &&
                        (!o.def.validLaunchTarget || o.RequiresSignalJammerToReach)) ||
                    !TransportersArrivalAction_FormCaravan.CanFormCaravanAt(pods, destination))
                    return RimText.Get("无法在该地组成远行队。请改选可通行的空地。");
                if (!cmd.BoolFlag && shuttle.FuelLevel < 2f * cost)
                    return "单程燃料足够，但可能无法返航。仍要发射吗？";
                arrival = new TransportersArrivalAction_FormCaravan("MessageShuttleArrived");
            }
            else
            {
                if (!UI.CoopAccess.CanShuttleAttackOrVisit(cmd.SenderPlayerId, cmd.SettlementKey))
                    return RimText.Get("需要房主在「权限」中授予「穿梭机进攻与访问据点」权限。");
                if (cmd.PackedCells[2] != -1) return RimText.Get("目的地参数无效。");
                if (Find.WorldObjects.AllWorldObjects.Any(o => o.Tile == destination &&
                        (!o.def.validLaunchTarget || o.RequiresSignalJammerToReach)))
                    return RimText.Get("目标地点无法直接发射穿梭机抵达。");

                switch (mode)
                {
                    case "AttackEdge":
                    case "AttackCenter":
                    {
                        var targetSettlement = Find.WorldObjects.SettlementAt(destination);
                        if (targetSettlement == null || targetSettlement.Faction == Faction.OfPlayer)
                            return RimText.Get("目标地块没有可进攻的据点。");
                        var can = TransportersArrivalAction_AttackSettlement.CanAttack(pods, targetSettlement);
                        if (!can.Accepted) return string.IsNullOrEmpty(can.FailReason) ? (string.IsNullOrEmpty(can.FailMessage) ? RimText.Get("当前无法进攻该据点。") : can.FailMessage) : can.FailReason;
                        var arrivalModeDef = mode == "AttackCenter" ? PawnsArrivalModeDefOf.CenterDrop : PawnsArrivalModeDefOf.EdgeDrop;
                        arrival = new TransportersArrivalAction_AttackSettlement(targetSettlement, arrivalModeDef);
                        break;
                    }
                    case "VisitSettlement":
                    {
                        var targetSettlement = Find.WorldObjects.SettlementAt(destination);
                        if (targetSettlement == null || targetSettlement.Faction == Faction.OfPlayer)
                            return RimText.Get("目标地块没有可访问的据点。");
                        var can = TransportersArrivalAction_VisitSettlement.CanVisit(pods, targetSettlement);
                        if (!can.Accepted) return string.IsNullOrEmpty(can.FailReason) ? (string.IsNullOrEmpty(can.FailMessage) ? RimText.Get("当前无法访问该据点。") : can.FailMessage) : can.FailReason;
                        arrival = new TransportersArrivalAction_VisitSettlement(targetSettlement, "MessageShuttleArrived");
                        break;
                    }
                    case "TradeSettlement":
                    {
                        var targetSettlement = Find.WorldObjects.SettlementAt(destination);
                        if (targetSettlement == null || targetSettlement.Faction == Faction.OfPlayer)
                            return RimText.Get("目标地块没有可交易的据点。");
                        var can = TransportersArrivalAction_Trade.CanTradeWith(pods, targetSettlement);
                        if (!can.Accepted) return string.IsNullOrEmpty(can.FailReason) ? (string.IsNullOrEmpty(can.FailMessage) ? RimText.Get("当前无法与该据点交易。") : can.FailMessage) : can.FailReason;
                        arrival = new TransportersArrivalAction_Trade(targetSettlement, "MessageShuttleArrived");
                        break;
                    }
                    case "SiteEdge":
                    case "SiteCenter":
                    {
                        var targetSite = Find.WorldObjects.SiteAt(destination);
                        if (targetSite == null)
                            return RimText.Get("目标地块没有任务点。");
                        var can = TransportersArrivalAction_VisitSite.CanVisit(pods, targetSite);
                        if (!can.Accepted) return string.IsNullOrEmpty(can.FailReason) ? (string.IsNullOrEmpty(can.FailMessage) ? RimText.Get("当前无法前往该任务点。") : can.FailMessage) : can.FailReason;
                        var arrivalModeDef = mode == "SiteCenter" ? PawnsArrivalModeDefOf.CenterDrop : PawnsArrivalModeDefOf.EdgeDrop;
                        arrival = new TransportersArrivalAction_VisitSite(targetSite, arrivalModeDef);
                        break;
                    }
                    case "VisitSpace":
                    {
                        if (!ModsConfig.OdysseyActive) return RimText.Get("需要启用 Odyssey DLC 才能前往轨道地点。");
                        var mp = Find.WorldObjects.AllWorldObjects.OfType<MapParent>()
                            .FirstOrDefault(o => o.Tile == destination && o.Spawned && o.Faction != Faction.OfPlayer &&
                                o.def.validLaunchTarget);
                        if (mp == null) return RimText.Get("目标地块没有可降落的太空地点。");
                        if (!TransportersArrivalActionUtility.AnyNonDownedColonist(pods))
                            return RimText.Get("穿梭机内需要至少一名未倒地的殖民者。");
                        arrival = new TransportersArrivalAction_VisitSpace(mp);
                        break;
                    }
                    default:
                        return RimText.Get("未知的降落方式。");
                }
                if (!cmd.BoolFlag && shuttle.FuelLevel < 2f * cost)
                    return "单程燃料足够，但可能无法返航。仍要发射吗？";
            }
        }
        if (!arrival.StillValid(pods, destination)) return RimText.Get("降落条件已变化。");
        _launching = true;
        try
        {
            if (caravan == null)
            {
                launch.TryLaunch(destination, arrival);
                return shuttle.Spawned ? RimText.Get("穿梭机未能起飞。") : null;
            }
            CaravanShuttleUtility.LaunchShuttle(caravan, destination, arrival);
            return caravan.Spawned ? RimText.Get("远行队未能起飞。") : null;
        }
        finally { _launching = false; }
    }

    // Native launches normally end targeting and jump the local camera.
    // The remote player owns that interaction, not the host's active selection.
    [HarmonyPatch(typeof(WorldTargeter), nameof(WorldTargeter.StopTargeting))]
    private static class KeepTarget { private static bool Prefix() => !_launching; }

    [HarmonyPatch(typeof(CameraJumper), nameof(CameraJumper.TryHideWorld))]
    private static class KeepWorld { private static bool Prefix() => !_launching; }

    [HarmonyPatch(typeof(CameraJumper), nameof(CameraJumper.TryJump), typeof(GlobalTargetInfo), typeof(CameraJumper.MovementMode))]
    private static class KeepCamera { private static bool Prefix() => !_launching; }
}
