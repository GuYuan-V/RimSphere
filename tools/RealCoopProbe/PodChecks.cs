using RimSphere.Client.Transfer;
using RimSphere.Client.World;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Client = RimSphere.Client.RimSphereRuntime;

namespace RimSphereLab;

internal static partial class Trial
{
    private static int podStock = -1, outpostStock;
    private static Map? outpost;
    private static string supportUid = "";
    private static Pawn? revokedVisitor;
    private static int beforeSupport;
    private static string recallPeer = "", recallHome = "";
    private static long recallStarted, recallReturned;

    private static Map AddOutpost(Map home)
    {
        if (!GenWorldClosest.TryFindClosestTile(home.Tile, t =>
                Find.WorldGrid.ApproxDistanceInTiles(home.Tile, t) is >= 7f and <= 13f &&
                !Find.World.Impassable(t) && t.LayerDef.canFormCaravans &&
                !Find.WorldObjects.AllWorldObjects.Any(o => o.Tile == t), out var tile, 2048))
            throw new InvalidOperationException("no outpost tile");
        var parent = (Settlement)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
        parent.Tile = tile;
        parent.SetFaction(Faction.OfPlayer);
        parent.Name = "RSL-Second";
        Find.WorldObjects.Add(parent);
        var second = GetOrGenerateMapUtility.GetOrGenerateMap(tile, new IntVec3(90, 1, 90), WorldObjectDefOf.Settlement);
        Current.Game.CurrentMap = home;
        if (!second.IsPlayerHome || second == home) throw new InvalidOperationException("invalid second home");
        return second;
    }
    // Check pod payloads at the transfer boundary.
    private static void CheckPods(Map map, long elapsed)
    {
        if (elapsed > 75000) { Finish("pod timeout " + stage); return; }
        Resume();
        int Count(Map destination) => destination.listerThings.ThingsOfDef(ThingDefOf.Gold).Sum(t => t.stackCount);
        if (podStock < 0) { podStock = Count(map); Advance(owner ? "source" : "destination"); }
        var remote = Client.Settlements.First(s => s.OwnerPlayerId != Client.LocalPlayerId);
        void Launch(int amount, int tile, bool extra)
        {
            var item = ThingMaker.MakeThing(ThingDefOf.Gold);
            item.stackCount = amount;
            var pod = new ActiveTransporterInfo();
            if (!pod.innerContainer.TryAdd(item)) throw new Exception("load");
            string key = (extra ? $"#home/0/{tile}/" : "") + remote.SettlementKey;
            TransportersArrivalAction? action = null;
            var destination = new PlanetTile(tile);
            var option = TransportersArrivalAction_RimSphereSupport.BuildFloatMenuOptions(
                key, remote.OwnerPlayerId, remote.SettlementName, destination, [pod],
                (target, selected) => { if (target == destination) action = selected; }, false)
                .Single(o => o.Label.Contains("运送物资"));
            if (option.Disabled || extra && !option.Label.Contains("附属据点")) throw new Exception("cargo option unavailable");
            option.action();
            if (action == null || !action.StillValid([pod], destination)) throw new Exception("wrong cargo destination");
            action.Arrived([pod], destination);
            Log($"POD_DISPATCH amount={amount} tile={tile}");
        }
        if (owner && stage == 1 && Seen("destination"))
        {
            Launch(17, remote.TileId, false);
            Advance("sent");
        }
        if (!owner && stage == 1 && Count(map) == podStock + 17)
        {
            Log("POD_OPENED");
            Advance("received");
        }
        if (owner && stage == 2 && Seen("received") && Client.Shipments.Any(s => s.Outgoing && s.State == TransferState.Committed))
        {
            Log("POD_ACK");
            Advance("acked");
        }
        if (!owner && stage == 2 && Seen("acked") && Client.Shipments.Any(s => !s.Outgoing && s.State == TransferState.Committed))
        {
            var id = Client.Shipments.First(s => !s.Outgoing && s.State == TransferState.Committed).TransferId;
            var seed = ThingMaker.MakeThing(ThingDefOf.Gold);
            seed.stackCount = 17;
            PawnTransferService.OnTransferDeliver(new TransferDeliverPacket { TransferId = id,
                Kind = TransferKind.GiftItems, PayloadBlob = ScribeTransferPacker.PackItems([seed], out _, out _) });
            outpost = AddOutpost(map);
            outpostStock = Count(outpost);
            File.WriteAllText(FileFor("tile"), outpost.Tile.tileId.ToString());
            Advance("outpost");
        }
        if (owner && stage == 3 && Seen("outpost"))
        {
            Launch(23, int.Parse(File.ReadAllText(FileFor("tile"))), true);
            Advance("sent2");
        }
        if (!owner && stage == 3 && Count(outpost!) == outpostStock + 23 && Count(map) == podStock + 17)
        {
            Log("POD_SECOND_HOME main=17 extra=23");
            Advance("received2");
        }
        if (owner && stage == 4 && Seen("received2") && Client.Shipments.Count(s => s.Outgoing && s.State == TransferState.Committed) == 2)
        {
            Launch(31, int.Parse(File.ReadAllText(FileFor("tile"))) + 1, true);
            Advance("invalid");
        }
        if (owner && stage == 5 && Count(map) == podStock + 31 &&
            Client.Shipments.Any(s => s.Outgoing && s.State == TransferState.Aborted) &&
            Client.Shipments.Any(s => !s.Outgoing && s.State == TransferState.Committed))
        {
            Log("POD_BAD_TILE_REFUNDED amount=31");
            Advance("refund");
        }
        if (!owner && stage == 4 && Seen("refund") && Count(outpost!) == outpostStock + 23 && Count(map) == podStock + 17)
        {
            Log("POD_NO_DUPLICATION");
            Advance("ready-support");
        }
        if (owner && stage == 6 && Seen("ready-support"))
        {
            beforeSupport = map.mapPawns.FreeColonistsSpawned.Count;
            var person = map.mapPawns.FreeColonistsSpawned.First(p => !p.Downed);
            supportUid = ExchangeLedger.PawnUid(person);
            if (!PawnTransferService.DispatchPawns(remote.OwnerPlayerId, remote.SettlementKey, remote.SettlementName,
                    [person], TransferKind.VisitSupportPawns, false, true) || person.Spawned)
                throw new InvalidOperationException("support send");
            Advance("support");
        }
        if (!owner && stage == 5 && Seen("support") &&
            PawnTransferService.GetHostedGuests().SingleOrDefault() is { } guest &&
            map.mapPawns.AllPawnsSpawned.SingleOrDefault(p => p.thingIDNumber == guest.LocalThingId) is { } visitor)
        {
            if (!guest.HostCanControl || guest.OwnerPlayerId != remote.OwnerPlayerId)
                throw new InvalidOperationException("wrong guest owner");
            visitor.skills.GetSkill(SkillDefOf.Construction).Level = 17;
            PawnTransferService.SendGuestsBackToOwner(remote.OwnerPlayerId);
            if (visitor.Spawned || PawnTransferService.GetHostedGuests().Count != 0)
                throw new InvalidOperationException("guest not sent back");
            Advance("visitor-left");
        }
        if (owner && stage == 7 && Seen("visitor-left") &&
            map.mapPawns.FreeColonistsSpawned.SingleOrDefault(p => ExchangeLedger.PawnUid(p) == supportUid) is { } returned &&
            returned.skills.GetSkill(SkillDefOf.Construction).Level == 17 &&
            map.mapPawns.FreeColonistsSpawned.Count == beforeSupport && PawnTransferService.GetAwayPawns().Count == 0)
        {
            Log("POD_RETURN_UID_SKILL");
            if (!PawnTransferService.DispatchPawns(remote.OwnerPlayerId, "no-such-home", remote.SettlementName,
                [returned], TransferKind.VisitSupportPawns, false)) throw new InvalidOperationException("test missing recipient");
            Advance("visitor-again");
        }
        if (owner && stage == 8 && map.mapPawns.FreeColonistsSpawned.Count == beforeSupport &&
            map.mapPawns.FreeColonistsSpawned.Count(p => ExchangeLedger.PawnUid(p) == supportUid) == 1 &&
            PawnTransferService.GetAwayPawns().Count == 0)
        {
            Log("POD_SUPPORT_REJECTED_RESTORED");
            Advance("visitor-refunded");
        }
        if (!owner && stage == 6 && Seen("visitor-refunded") && PawnTransferService.GetHostedGuests().Count == 0)
        {
            Log("POD_SUPPORT_DONE");
            Advance("recall-ready");
        }
        if (owner && stage == 9 && Seen("recall-ready"))
        {
            var person = map.mapPawns.FreeColonistsSpawned.Single(p => ExchangeLedger.PawnUid(p) == supportUid);
            recallPeer = remote.OwnerPlayerId;
            recallHome = remote.SettlementKey;
            if (!PawnTransferService.DispatchPawns(recallPeer, recallHome, remote.SettlementName,
                [person], TransferKind.VisitSupportPawns, false, true) || person.Spawned)
                throw new InvalidOperationException("emergency dispatch failed");
            File.WriteAllText(FileFor("recall-uid"), supportUid);
            recallStarted = Now;
            Advance("recall-dispatched");
        }
        if (!owner && stage == 7 && Seen("recall-dispatched") &&
            PawnTransferService.GetHostedGuests().SingleOrDefault() is { } arrived &&
            map.mapPawns.AllPawnsSpawned.SingleOrDefault(p => p.thingIDNumber == arrived.LocalThingId) is { } hosted)
        {
            if (!arrived.HostCanControl || arrived.OwnerPlayerId != remote.OwnerPlayerId ||
                arrived.PawnUid != File.ReadAllText(FileFor("recall-uid")) ||
                hosted.skills.GetSkill(SkillDefOf.Construction).Level != 17)
                throw new InvalidOperationException("wrong emergency visitor");
            Log("POD_EMERGENCY_GUEST_LANDED");
            revokedVisitor = hosted;
            recallStarted = Now;
            Advance("recall-arrived");
            Client.Disconnect("probe: emergency recall recipient offline");
        }
    }

    // This phase deliberately runs with only one player connected. The receiver
    // must stay disconnected until the sender has verified the actual home map.
    private static bool TickOfflineRecall(Map? map, long now)
    {
        if (recallStarted == 0) return false;
        if (now - recallStarted > 45000) { Finish("emergency recall timeout " + stage); return true; }
        if (!owner)
        {
            if (stage == 10)
            {
                if (!Client.IsConnected || !revokedVisitor!.Destroyed || PawnTransferService.GetHostedGuests().Count != 0)
                    return true;
                Log("POD_RECONNECTED_COPY_REMOVED");
                Advance("revoked");
            }
            if (stage == 11)
            {
                if (Seen("attack-denied")) Finish("completed");
                return true;
            }
            if (Client.IsConnected || Client.IsConnecting || Client.Transport.IsConnected) return true;
            if (stage == 8) Advance("recipient-offline");
            if (Seen("recall-verified"))
            {
                Log("POD_OFFLINE_RECALL_DONE");
                Advance("receiver-rejoins");
                Client.Connect(endpoint, "Guest", "", PlayMode.Independent);
            }
            return true;
        }
        if (!Client.IsConnected) return false;
        if (map == null) return true;
        Resume(); // The emergency return pod still needs game ticks to open.
        var people = map.mapPawns.FreeColonistsSpawned;
        int Matches() => people.Count(p => ExchangeLedger.PawnUid(p) == supportUid);
        var away = PawnTransferService.GetAwayPawns();
        if (stage == 10 && Seen("recipient-offline") && !Client.Players.Any(p => p.Online && p.PlayerId == recallPeer))
        {
            if (people.Count != beforeSupport - 1 || Matches() != 0 || away.Count != 1 ||
                away[0].PawnUid != supportUid || away[0].TargetPlayerId != recallPeer || away[0].TargetSettlementKey != recallHome)
                throw new InvalidOperationException("missing or wrong away record before recall");
            // A rapid repeated click must not restore the same person twice.
            PawnTransferService.RequestRecallAwayPawns(recallHome, true);
            PawnTransferService.RequestRecallAwayPawns(recallHome, true);
            Advance("emergency-requested");
        }
        if (stage == 11 && away.Count == 0 && people.Count >= beforeSupport)
        {
            recallReturned = now;
            Advance("emergency-returned");
        }
        if (stage == 12 && now - recallReturned >= 2000)
        {
            if (people.Count != beforeSupport || Matches() != 1 || away.Count != 0 ||
                people.Single(p => ExchangeLedger.PawnUid(p) == supportUid).skills.GetSkill(SkillDefOf.Construction).Level != 17)
                throw new InvalidOperationException("emergency return duplicated or lost identity");
            Log($"POD_EMERGENCY_RETURN_UID_ONCE colonists={people.Count} away={away.Count}");
            Advance("recall-verified");
        }
        if (stage == 13 && Seen("revoked"))
        {
            var person = people.Single(p => ExchangeLedger.PawnUid(p) == supportUid);
            if (!RimSphere.Client.Combat.WarClientManager.LaunchWarAttack(new SettlementInfoDto
                { OwnerPlayerId = recallPeer, SettlementKey = "absent", SettlementName = "absent" }, [person]) || person.Spawned)
                throw new InvalidOperationException("attack fixture did not send");
            Advance("attack-submitted");
        }
        if (stage == 14 && Matches() == 1 && people.Count == beforeSupport && away.Count == 0)
        {
            Log("POD_ATTACK_DENIED_RESTORED");
            Advance("attack-denied");
        }
        return true;
    }
}
