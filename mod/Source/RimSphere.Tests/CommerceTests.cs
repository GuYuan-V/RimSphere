using System.Text;
using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;
using static RimSphere.Protocol.ManagedSavePacket;

namespace RimSphere.Tests;

public sealed class CommerceTests
{
    private static ExchangePostPacket Lot(string id, string uid = "", string recipient = "", int price = 420) => new()
    {
        ClientNonce = id, Summary = "测试货物", PriceSilver = price, MarketValue = 500,
        PawnUid = uid, TargetPlayerId = recipient, PayloadBlob = [42, 66, 97]
    };

    private static string Player(ServerDatabase db, string name) =>
        db.AuthenticateOrCreatePlayer("", "", name, "", 0, new HashSet<string>()).PlayerId;

    [Fact]
    public void TargetedPawnGiftRequiresReceiverAndChangesOwnershipOnlyOnce()
    {
        using var db = new ServerDatabase(":memory:");
        string owner = Player(db, "Owner"), recipient = Player(db, "Receiver"), other = Player(db, "Observer");
        const string uid = "game.pawn.1";
        Assert.False(db.TryPostExchangeOffer(owner, "Owner", Lot("zero", uid, price: 0), 5, 5000).Ok);
        Assert.False(db.TryPostExchangeOffer(owner, "Owner", Lot("self", uid, owner, 0), 5, 5000).Ok);
        Assert.False(db.TryPostExchangeOffer(owner, "Owner", Lot("unknown", uid, "nonexistent", 0), 5, 5000).Ok);
        var gift = Lot("gift", uid, recipient, 0);
        var initial = db.TryPostExchangeOffer(owner, "Owner", gift, 5, 5000);
        Assert.True(initial.Ok);
        Assert.Equal(initial, db.TryPostExchangeOffer(owner, "Owner", gift, 5, 5000));
        Assert.False(db.TryPostExchangeOffer(owner, "Owner", Lot("dupe", uid), 5, 5000).Ok);
        Assert.Equal(PawnLocationState.InTransit, db.GetPawnLocation(uid));
        Assert.Empty(db.GetOpenExchangeOffers(other));
        Assert.Empty(db.GetOpenExchangeOffers());
        Assert.Equal(uid, Assert.Single(db.GetOpenExchangeOffers(recipient)).PawnUid);
        Assert.Equal(recipient, Assert.Single(db.GetOpenExchangeOffers(owner)).TargetPlayerId);
        Assert.False(db.TryBuyExchangeOffer(other, "Observer", initial.OfferId, "private", 0).Success);
        var sale = db.TryBuyExchangeOffer(recipient, "Receiver", initial.OfferId, "buy", 0);
        Assert.True(sale.Success);
        Assert.Empty(db.GetOpenExchangeOffers(owner));
        Assert.False(db.TryCancelExchangeOffer(owner, initial.OfferId).Ok);
        var delivery = Assert.Single(db.GetPendingDeliveriesFor(recipient));
        Assert.Equal(TransferKind.ExchangePawn, delivery.Kind);
        Assert.Equal(uid, Assert.Single(delivery.PawnUids));
        Assert.Equal(gift.PayloadBlob, delivery.PayloadBlob);
        Assert.False(db.AckTransfer(delivery.TransferId, other, true));
        Assert.False(db.TryPostExchangeOffer(recipient, "Receiver", Lot("early", uid), 5, 5000).Ok);
        Assert.True(db.AckTransfer(delivery.TransferId, recipient, true));
        Assert.False(db.AckTransfer(delivery.TransferId, recipient, false));
        Assert.Equal(PawnLocationState.Home, db.GetPawnLocation(uid));
        Assert.Empty(db.GetPendingDeliveriesFor(owner));
        Assert.True(db.TryBuyExchangeOffer(recipient, "Receiver", initial.OfferId, "buy", 0).Success);
        Assert.Equal(initial, db.TryPostExchangeOffer(owner, "Owner", gift, 5, 5000));
        Assert.Empty(db.GetPendingDeliveriesFor(recipient));
        Assert.False(db.TryPostExchangeOffer(owner, "Owner", Lot("old", uid), 5, 5000).Ok);
        Assert.False(db.TryPostExchangeOffer(recipient, "Receiver", Lot("early", uid), 5, 5000).Ok);
        Assert.True(db.TryPostExchangeOffer(recipient, "Receiver", Lot("resale", uid), 5, 5000).Ok);
    }

    [Theory]
    [InlineData("")]
    [InlineData("animal")]
    public void BuyerDeclineRefundsEachSideOnceAndKeepsRejectedReturnsInMailbox(string uid)
    {
        using var db = new ServerDatabase(":memory:");
        var lot = Lot("post", uid);
        var offer = db.TryPostExchangeOffer("seller", "Seller", lot, 5, 5000);
        Assert.True(offer.Ok);
        Assert.False(db.TryBuyExchangeOffer("buyer", "Buyer", offer.OfferId, "wrong", 1).Success);
        var result = db.TryBuyExchangeOffer("buyer", "Buyer", offer.OfferId, "paid", lot.PriceSilver);
        Assert.True(result.Success);
        var delivery = Assert.Single(db.GetPendingDeliveriesFor("buyer"));
        Assert.Empty(db.GetPendingDeliveriesFor("seller"));
        Assert.True(db.AckTransfer(delivery.TransferId, "buyer", false));
        Assert.False(db.AckTransfer(delivery.TransferId, "buyer", false));
        Assert.False(db.AckTransfer(delivery.TransferId, "buyer", true));
        var refund = Assert.Single(db.GetPendingDeliveriesFor("buyer"));
        Assert.Equal("SILVER:420", Encoding.UTF8.GetString(refund.PayloadBlob));
        var returned = Assert.Single(db.GetPendingDeliveriesFor("seller"));
        Assert.Equal(lot.PayloadBlob, returned.PayloadBlob);
        Assert.Equal(uid == "" ? TransferKind.ExchangeLot : TransferKind.ExchangePawn, returned.Kind);
        Assert.False(db.AckTransfer(refund.TransferId, "buyer", false));
        Assert.False(db.AckTransfer(returned.TransferId, "seller", false));
        Assert.Single(db.GetPendingDeliveriesFor("buyer"));
        Assert.Single(db.GetPendingDeliveriesFor("seller"));
        if (uid != "") Assert.Equal(PawnLocationState.InTransit, db.GetPawnLocation(uid));
        Assert.True(db.AckTransfer(refund.TransferId, "buyer", true));
        Assert.True(db.AckTransfer(returned.TransferId, "seller", true));
        Assert.Empty(db.GetPendingDeliveriesFor("seller"));
        Assert.Empty(db.GetPendingDeliveriesFor("buyer"));
        Assert.True(db.TryPostExchangeOffer("seller", "Seller", Lot("again", uid), 5, 5000).Ok);
    }

    [Fact]
    public void CancelledPawnRemainsReservedUntilReturnedAndGroupFailureRollsBack()
    {
        using var db = new ServerDatabase(":memory:");
        var offer = db.TryPostExchangeOffer("owner", "Owner", Lot("lot", "p1"), 5, 5000);
        Assert.False(db.TryCancelExchangeOffer("other", offer.OfferId).Ok);
        Assert.True(db.TryCancelExchangeOffer("owner", offer.OfferId).Ok);
        Assert.False(db.TryCancelExchangeOffer("owner", offer.OfferId).Ok);
        Assert.False(db.TryBuyExchangeOffer("other", "Other", offer.OfferId, "buy").Success);
        var ret = Assert.Single(db.GetPendingDeliveriesFor("owner"));
        Assert.Equal("p1", Assert.Single(ret.PawnUids));
        Assert.Equal(PawnLocationState.InTransit, db.GetPawnLocation("p1"));
        var group = new TransferPreparePacket
        {
            Kind = TransferKind.VisitSupportPawns, TargetPlayerId = "other", TargetSettlementKey = "base",
            ClientNonce = "support", PawnUids = ["p2","p1"], PayloadBlob = [2]
        };
        Assert.False(db.TryPrepareTransfer("owner", "Owner", group, 500).Ok);
        Assert.Equal(PawnLocationState.Home, db.GetPawnLocation("p2"));
        Assert.True(db.AckTransfer(ret.TransferId, "owner", true));
        Assert.True(db.TryPrepareTransfer("owner", "Owner", group, 500).Ok);
    }

    [Fact]
    public void InFlightPurchaseSurvivesRestartCannotBeRevokedAndIsPaidOnlyOnce()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "isolated-tests", $"commerce-{Guid.NewGuid():N}.db");
        var lot = Lot("original", "guest.33");
        string offer, deliveryId;
        using (var db = new ServerDatabase(path))
        {
            offer = db.TryPostExchangeOffer("seller", "Seller", lot, 5, 5000).OfferId;
            var bought = db.TryBuyExchangeOffer("buyer", "Buyer", offer, "debit", 420);
            Assert.True(bought.Success);
            deliveryId = bought.BuyerDelivery!.TransferId;
            Assert.Null(db.ResolveDelivery(deliveryId, "buyer", true, requireDispatched: true));
            Assert.False(db.BeginDelivery(deliveryId, "other"));
            Assert.True(db.BeginDelivery(deliveryId, "buyer"));
            Assert.False(db.BeginDelivery(deliveryId, "buyer"));
            Assert.False(db.AbortTransferByAdmin(deliveryId, "already dispatched"));
        }
        using (var db = new ServerDatabase(path))
        {
            Assert.Equal(offer, db.TryPostExchangeOffer("seller", "Seller", lot, 5, 5000).OfferId);
            Assert.True(db.TryBuyExchangeOffer("buyer", "Buyer", offer, "debit", 420).Success);
            Assert.True(db.BeginDelivery(deliveryId, "buyer", resume: true));
            Assert.Equal(deliveryId, Assert.Single(db.GetPendingDeliveriesFor("buyer")).TransferId);
            Assert.Empty(db.GetPendingDeliveriesFor("seller"));
            Assert.NotNull(db.ResolveDelivery(deliveryId, "buyer", true, requireDispatched: true));
        }
        using (var db = new ServerDatabase(path))
        {
            Assert.False(db.BeginDelivery(deliveryId, "buyer", resume: true));
            Assert.False(db.AckTransfer(deliveryId, "buyer", false));
            Assert.False(db.AckTransfer(deliveryId, "buyer", true));
            Assert.True(db.TryBuyExchangeOffer("buyer", "Buyer", offer, "debit", 420).Success);
            var silver = Assert.Single(db.GetPendingDeliveriesFor("seller"));
            Assert.Equal("SILVER:420", Encoding.UTF8.GetString(silver.PayloadBlob));
            Assert.False(db.AbortTransferByAdmin(silver.TransferId, "final payment"));
            Assert.True(db.AckTransfer(silver.TransferId, "seller", true));
            Assert.Empty(db.GetPendingDeliveriesFor("buyer"));
            Assert.Empty(db.GetPendingDeliveriesFor("seller"));
        }
    }

    [Fact]
    public void GroupSupportRefusalSendsEveryPawnBackAndRetainsUidUntilHomeSigns()
    {
        using var db = new ServerDatabase(":memory:");
        var prep = new TransferPreparePacket
        {
            Kind = TransferKind.RaidReinforcePawns, ClientNonce = "support", TargetPlayerId = "defender",
            TargetSettlementKey = "fort", PawnUids = ["p1", "p2"], PayloadBlob = [9, 4]
        };
        var sent = db.TryPrepareTransfer("owner", "Owner", prep, 5000);
        Assert.True(sent.Ok);
        Assert.True(db.BeginDelivery(sent.TransferId, "defender"));
        Assert.Empty(db.EmergencyRecallAndQueueRevocations("owner", "defender", "fort", prep.PawnUids, "in transit"));
        Assert.Equal(0, db.ReleaseSettledWarPawns("owner", prep.PawnUids));
        Assert.True(db.AckTransfer(sent.TransferId, "defender", false));
        Assert.False(db.AckTransfer(sent.TransferId, "defender", true));
        Assert.Equal(TransferState.Aborted, db.ExistingTransfer("owner", prep)!.State);
        var home = Assert.Single(db.GetPendingDeliveriesFor("owner"));
        Assert.Equal(TransferKind.PawnReturn, home.Kind);
        Assert.Equal(prep.PawnUids, home.PawnUids);
        Assert.Equal(prep.PayloadBlob, home.PayloadBlob);
        Assert.False(db.AckTransfer(home.TransferId, "owner", false));
        Assert.Equal(PawnLocationState.Returning, db.GetPawnLocation("p2"));
        Assert.False(db.TryPostExchangeOffer("owner", "Owner", Lot("early", "p1"), 5, 5000).Ok);
        Assert.True(db.AckTransfer(home.TransferId, "owner", true));
        Assert.All(prep.PawnUids, id => Assert.Equal(PawnLocationState.Home, db.GetPawnLocation(id)));
        Assert.True(db.TryPostExchangeOffer("owner", "Owner", Lot("ok", "p1"), 5, 5000).Ok);
        Assert.False(db.CreatePrisonerRansom("defender", "Defender", "owner", "p1", "Pawn", 10, [1], 100, 1).Ok);
        Assert.Empty(db.EmergencyRecallAndQueueRevocations("owner", "defender", "", ["p1"], "in escrow"));
        Assert.Equal(0, db.ReleaseSettledWarPawns("owner", ["p1"]));
        Assert.Equal(PawnLocationState.InTransit, db.GetPawnLocation("p1"));
    }

    [Fact]
    public void OnlyCurrentHostCanSendBackPawnAndOfflineReturnCannotBeResoldBeforeAck()
    {
        using var db = new ServerDatabase(":memory:");
        var prep = new TransferPreparePacket
        {
            Kind = TransferKind.VisitSupportPawns, ClientNonce = "outbound", TargetPlayerId = "host",
            TargetSettlementKey = "other", PawnUids = ["alice"], PayloadBlob = [9]
        };
        var outgoing = db.TryPrepareTransfer("owner", "Owner", prep, 5000);
        Assert.True(db.AckTransfer(outgoing.TransferId, "host", true));
        Assert.Empty(db.EmergencyRecallAndQueueRevocations("owner", "third", "other", ["alice"], "wrong host"));
        Assert.Empty(db.EmergencyRecallAndQueueRevocations("owner", "host", "stale", ["alice"], "wrong colony"));
        prep.Kind = TransferKind.PawnReturn;
        prep.TargetPlayerId = "owner";
        prep.TargetSettlementKey = "";
        prep.ClientNonce = "home";
        Assert.False(db.TryPrepareTransfer("third", "Third", prep, 5000).Ok);
        var returning = db.TryPrepareTransfer("host", "Host", prep, 5000);
        Assert.True(returning.Ok);
        Assert.Equal(returning.TransferId, db.ExistingTransfer("host", prep)!.TransferId);
        Assert.False(db.TryPostExchangeOffer("owner", "Owner", Lot("early", "alice"), 5, 5000).Ok);
        Assert.True(db.AckTransfer(returning.TransferId, "owner", true));
        Assert.Equal(TransferState.Committed, db.ExistingTransfer("host", prep)!.State);
        Assert.True(db.TryPostExchangeOffer("owner", "Owner", Lot("later", "alice"), 5, 5000).Ok);
    }

    [Fact]
    public void AdminCancelsOnlyUndispatchedGoodsWithOneNonCancellableReturn()
    {
        using var db = new ServerDatabase(":memory:");
        var prep = new TransferPreparePacket
        {
            Kind = TransferKind.GiftItems, ClientNonce = "offline", TargetPlayerId = "target", PayloadBlob = [1, 2, 3]
        };
        var queued = db.TryPrepareTransfer("seller", "Seller", prep, 500);
        Assert.True(db.AbortTransferByAdmin(queued.TransferId, "address invalid"));
        Assert.False(db.AbortTransferByAdmin(queued.TransferId, "again"));
        Assert.False(db.BeginDelivery(queued.TransferId, "target", resume: true));
        Assert.False(db.AckTransfer(queued.TransferId, "target", true));
        Assert.Equal(TransferState.Aborted, db.ExistingTransfer("seller", prep)!.State);
        var refund = Assert.Single(db.GetPendingDeliveriesFor("seller"));
        Assert.Equal(prep.PayloadBlob, refund.PayloadBlob);
        Assert.False(db.AbortTransferByAdmin(refund.TransferId, "must retry"));
        Assert.True(db.AckTransfer(refund.TransferId, "seller", true));
        Assert.Empty(db.GetPendingDeliveriesFor("target"));
    }

    [Fact]
    public void OrdinaryCargoRejectsReservedKindsAndMintedSilver()
    {
        using var db = new ServerDatabase(":memory:");
        var gift = new TransferPreparePacket
        {
            Kind = TransferKind.GiftItems, ClientNonce = "gift", TargetPlayerId = "bob",
            PayloadBlob = "SILVER:800"u8.ToArray()
        };
        Assert.False(db.TryPrepareTransfer("alice", "Alice", gift, 5000).Ok);
        var lot = Lot("post");
        lot.PayloadBlob = gift.PayloadBlob;
        Assert.False(db.TryPostExchangeOffer("alice", "Alice", lot, 5, 5000).Ok);
        gift.PayloadBlob = [14];
        gift.Kind = TransferKind.ExchangePawn;
        Assert.False(db.TryPrepareTransfer("alice", "Alice", gift, 5000).Ok);
        gift.Kind = TransferKind.ExchangeLot;
        Assert.False(db.TryPrepareTransfer("alice", "Alice", gift, 5000).Ok);
        gift.Kind = TransferKind.GiftItems;
        gift.PawnUids = ["uid"];
        Assert.False(db.TryPrepareTransfer("alice", "Alice", gift, 5000).Ok);
        gift.PawnUids.Clear();
        gift.PayloadBlob = new byte[ProtocolConstants.MaxBulkPayloadBytes - 32];
        Assert.False(db.TryPrepareTransfer("alice", "Alice", gift, 5000).Ok);
        gift.PayloadBlob = [1];
        gift.Summary = new string('x', ProtocolConstants.MaxStringLength);
        Assert.False(db.TryPrepareTransfer("alice", "Alice", gift, 5000).Ok);
        Assert.Empty(db.GetPendingDeliveriesFor("bob"));
    }

    [Fact]
    public void OnlyLatestThirtyHistoryRecordsVisibleAndDispatchKeepsAuxiliaryAddress()
    {
        using var db = new ServerDatabase(":memory:");
        var order = new TransferPreparePacket
        {
            Kind = TransferKind.GiftItems, TargetPlayerId = "buyer", TargetSettlementKey = "site|1|902|settlement",
            PayloadBlob = [98, 10]
        };
        for (int i = 0; i < 35; i++)
        {
            order.ClientNonce = "cargo-" + i;
            order.Summary = "cargo " + i;
            var placed = db.TryPrepareTransfer("seller", "Seller", order, 100);
            Assert.True(placed.Ok);
            Assert.Equal(order.TargetSettlementKey, Assert.Single(db.GetPendingDeliveriesFor("buyer")).TargetSettlementKey);
            Assert.True(db.AckTransfer(placed.TransferId, "buyer", true));
            var replay = db.TryPrepareTransfer("seller", "Seller", order, 100);
            Assert.False(replay.Ok);
            Assert.Equal(TransferState.Committed, replay.State);
            Assert.Equal(placed.TransferId, replay.TransferId);
        }
        var seller = db.GetLogisticsHistory("seller").Rows;
        Assert.Equal(30, seller.Count);
        Assert.Equal("cargo 34", seller.First().Summary);
        Assert.Equal("cargo 5", seller.Last().Summary);
        Assert.All(seller, row => Assert.True(row.Outgoing));
        Assert.All(db.GetLogisticsHistory("buyer").Rows, row => Assert.False(row.Outgoing));
        Assert.Empty(db.GetLogisticsHistory("other").Rows);
    }
}

public sealed partial class CoopPresenceTests
{
    private static Peer CommercePlayer(int port, string name, WelcomePacket? previous = null) =>
        new(port, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = name, RequestedMode = PlayMode.Independent,
            PlayerId = previous?.AssignedPlayerId ?? "", AuthToken = previous?.IssuedAuthToken ?? ""
        });

    [Fact]
    public async Task CommerceOffersArePrivateAcrossJoinAndOnlyPayOnceAfterReceiverSigns()
    {
        var config = ManagedConfig();
        config.StrictSaves = false;
        await using var server = new RimSphereServerHost(config, _ => { });
        server.Start();
        using var owner = CommercePlayer(server.BoundPort, "Seller");
        using var buyer = CommercePlayer(server.BoundPort, "Buyer");
        await owner.Wait<WelcomePacket>();
        await buyer.Wait<WelcomePacket>();
        var sale = new ExchangePostPacket
        {
            ClientNonce = "original", PriceSilver = 500, PayloadBlob = [4, 2, 3], PawnUid = "sale.p1",
            Summary = "驯养动物", TargetPlayerId = buyer.Id
        };
        owner.Send(sale);
        var posted = await owner.Wait<ExchangeActionResultPacket>();
        Assert.True(posted.Success);
        Assert.Equal(sale.ClientNonce, posted.ClientNonce);
        var listing = Assert.Single((await buyer.Wait<ExchangeListPacket>(m => m.Offers.Count > 0)).Offers);
        Assert.Equal(sale.PawnUid, listing.PawnUid);
        Assert.Equal(buyer.Id, listing.TargetPlayerId);
        using var outsider = CommercePlayer(server.BoundPort, "Observer");
        await outsider.Wait<WelcomePacket>();
        Assert.Empty((await outsider.Wait<ExchangeListPacket>()).Offers);
        outsider.Send(new ExchangeBuyPacket { ClientNonce = "other", OfferId = posted.OfferId, PriceSilver = 500 });
        Assert.False((await outsider.Wait<ExchangeActionResultPacket>()).Success);
        var purchase = new ExchangeBuyPacket { ClientNonce = "paid", OfferId = posted.OfferId, PriceSilver = 500 };
        buyer.Send(purchase);
        var bought = await buyer.Wait<ExchangeActionResultPacket>();
        Assert.True(bought.Success);
        Assert.Equal(purchase.ClientNonce, bought.ClientNonce);
        var goods = await buyer.Wait<TransferDeliverPacket>();
        Assert.Equal(sale.PawnUid, Assert.Single(goods.PawnUids));
        Assert.Equal(TransferKind.ExchangePawn, goods.Kind);
        Assert.Empty(server.Database.GetPendingDeliveriesFor(owner.Id));
        buyer.Send(new TransferAckPacket { TransferId = goods.TransferId, Accepted = true });
        var payment = await owner.Wait<TransferDeliverPacket>();
        Assert.Equal("SILVER:500", Encoding.UTF8.GetString(payment.PayloadBlob));
        buyer.Inbox.Remove(bought);
        buyer.Send(purchase);
        Assert.True((await buyer.Wait<ExchangeActionResultPacket>()).Success);
        buyer.Send(new TransferAckPacket { TransferId = goods.TransferId, Accepted = true });
        await Flush(buyer, owner);
        Assert.Single(owner.Inbox.OfType<TransferDeliverPacket>());
        Assert.Single(server.Database.GetPendingDeliveriesFor(owner.Id));
        Assert.Empty(server.Database.GetPendingDeliveriesFor(buyer.Id));
        await Flush(buyer, outsider);
        Assert.All(outsider.Inbox.OfType<LogisticsHistoryPacket>(), p => Assert.Empty(p.Rows));
        Assert.All(outsider.Inbox.OfType<ExchangeListPacket>(), p => Assert.Empty(p.Offers));
    }

    [Fact]
    public async Task CommerceSupportRetryUsesSameTransferAndFreeModeWaitsForHomeOnReconnect()
    {
        var config = ManagedConfig();
        config.StrictSaves = false;
        await using var server = new RimSphereServerHost(config, _ => { });
        server.Start();
        using var owner = CommercePlayer(server.BoundPort, "Owner");
        using var host = CommercePlayer(server.BoundPort, "Host");
        var ownerLogin = await owner.Wait<WelcomePacket>();
        await host.Wait<WelcomePacket>();
        host.Send(new SettlementRegisterPacket { SettlementKey = "fort", SettlementName = "Fort", TileId = 200 });
        await owner.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "fort"));
        var outbound = new TransferPreparePacket
        {
            Kind = TransferKind.VisitSupportPawns, ClientNonce = "outbound", TargetPlayerId = host.Id,
            TargetSettlementKey = "fort", PawnUids = ["p1", "p2"], HostCanControl = true, PayloadBlob = [1, 2]
        };
        owner.Send(outbound);
        var goods = await host.Wait<TransferDeliverPacket>();
        Assert.True(goods.HostCanControl);
        owner.Send(outbound);
        var retry = await owner.Wait<TransferResultPacket>(p => p.State == TransferState.Delivered);
        Assert.Equal(goods.TransferId, retry.TransferId);
        await Flush(owner, host);
        Assert.Single(host.Inbox.OfType<TransferDeliverPacket>());
        host.Send(new TransferAckPacket { TransferId = goods.TransferId, Accepted = true });
        await owner.Wait<TransferResultPacket>(p => p.State == TransferState.Committed);
        owner.Link.Disconnect();
        long deadline = Environment.TickCount64 + 3000;
        while (server.GetOnlinePlayersSnapshot().Any(p => p.PlayerId == owner.Id) && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        Assert.DoesNotContain(server.GetOnlinePlayersSnapshot(), p => p.PlayerId == owner.Id);
        var returning = new TransferPreparePacket
        {
            Kind = TransferKind.PawnReturn, ClientNonce = "returning", TargetPlayerId = owner.Id,
            PawnUids = goods.PawnUids, PayloadBlob = [3, 4]
        };
        host.Send(returning);
        var locked = await host.Wait<TransferResultPacket>(p => p.State == TransferState.Locked);
        var hello = ManagedHello("Owner", ownerLogin);
        hello.SaveGuid = "";
        using var rejoined = new Peer(server.BoundPort, hello);
        await rejoined.Wait<WelcomePacket>();
        await rejoined.Wait<LogisticsHistoryPacket>(p => p.Rows.Any(r => r.TransferId == locked.TransferId));
        rejoined.Send(new TransferAckPacket { TransferId = locked.TransferId, Accepted = true });
        await Flush(rejoined, host);
        Assert.Equal(PawnLocationState.Returning, server.Database.GetPawnLocation("p1"));
        rejoined.Drain();
        Assert.Empty(rejoined.Inbox.OfType<TransferDeliverPacket>());
        rejoined.Send(new SettlementRegisterPacket { SettlementKey = "base", SettlementName = "Base", TileId = 202 });
        var landing = await rejoined.Wait<TransferDeliverPacket>();
        Assert.Equal(locked.TransferId, landing.TransferId);
        Assert.Equal(TransferKind.PawnReturn, landing.Kind);
        Assert.Equal(returning.PayloadBlob, landing.PayloadBlob);
        rejoined.Send(new TransferAckPacket { TransferId = landing.TransferId, Accepted = true });
        await host.Wait<LogisticsHistoryPacket>(p => p.Rows.Any(r => r.TransferId == landing.TransferId && r.State == TransferState.Committed));
        host.Send(returning);
        var prior = await host.Wait<TransferResultPacket>(p => p.State == TransferState.Committed);
        Assert.Equal(landing.TransferId, prior.TransferId);
        await Flush(host, rejoined);
        Assert.Single(rejoined.Inbox.OfType<TransferDeliverPacket>());
        Assert.Empty(server.Database.GetPendingDeliveriesFor(owner.Id));
        Assert.All(goods.PawnUids, id => Assert.Equal(PawnLocationState.Home, server.Database.GetPawnLocation(id)));
    }

    [Fact]
    public async Task CommerceOfflineRecallUsesRegisteredOwnerAndOnlyReplaysStillValidAuthorizations()
    {
        var config = ManagedConfig();
        config.StrictSaves = false;
        await using var server = new RimSphereServerHost(config, _ => { });
        server.Start();
        using var owner = CommercePlayer(server.BoundPort, "Owner");
        using var other = CommercePlayer(server.BoundPort, "Other");
        await owner.Wait<WelcomePacket>();
        await other.Wait<WelcomePacket>();

        // Intentionally register *after* startup with no in-memory session or cached owner.
        var db = server.Database;
        var host = db.AuthenticateOrCreatePlayer("", "", "Host", "", 0, new HashSet<string>());
        var registration = new SettlementRegisterPacket { SettlementKey = "fort", SettlementName = "Fort", TileId = 200 };
        db.UpsertSettlement(host.PlayerId, "Host", registration, 0);
        var outgoing = new TransferPreparePacket
        {
            Kind = TransferKind.VisitSupportPawns, ClientNonce = "send", TargetPlayerId = host.PlayerId,
            TargetSettlementKey = "fort", PawnUids = ["alice", "bob"], PayloadBlob = [1]
        };
        var sent = db.TryPrepareTransfer(owner.Id, "Owner", outgoing, 5000);
        Assert.True(db.AckTransfer(sent.TransferId, host.PlayerId, true));
        var request = new PawnReturnRequestPacket
        {
            SettlementKey = "fort", OwnerPlayerId = owner.Id, PawnUids = ["alice", "unknown", "alice"],
            IsEmergencyOfflineRecall = true
        };
        other.Send(request);
        await other.Wait<ServerNoticePacket>(p => p.Code == "RECALL_ERR");
        Assert.Empty(other.Inbox.OfType<PawnReturnRequestPacket>());
        Assert.Equal(PawnLocationState.AtRemoteHost, db.GetPawnLocation("alice"));
        request.OwnerPlayerId = other.Id;
        owner.Send(request);
        var authorized = await owner.Wait<PawnReturnRequestPacket>();
        Assert.True(authorized.IsEmergencyOfflineRecall);
        Assert.Equal("fort", authorized.SettlementKey);
        Assert.Equal(owner.Id, authorized.OwnerPlayerId);
        Assert.Equal("alice", Assert.Single(authorized.PawnUids));
        Assert.Equal(PawnLocationState.Home, db.GetPawnLocation("alice"));
        Assert.Equal(PawnLocationState.AtRemoteHost, db.GetPawnLocation("bob"));
        owner.Inbox.Remove(authorized);
        owner.Send(request);
        Assert.Equal("alice", Assert.Single((await owner.Wait<PawnReturnRequestPacket>()).PawnUids));
        Assert.Single(db.PendingRevocations(host.PlayerId));
        var login = new WelcomePacket { AssignedPlayerId = host.PlayerId, IssuedAuthToken = host.IssuedToken };
        using var pure = new Peer(server.BoundPort, login);
        await pure.Wait<WelcomePacket>();
        await Flush(owner, pure);
        Assert.Empty(pure.Inbox.OfType<PawnRevokedPacket>());
        var hello = ManagedHello("Host", login);
        hello.SaveGuid = "";
        using var back = new Peer(server.BoundPort, hello);
        await back.Wait<WelcomePacket>();
        await Flush(owner, back);
        Assert.Empty(back.Inbox.OfType<PawnRevokedPacket>());
        back.Send(registration);
        Assert.Equal("alice", Assert.Single((await back.Wait<PawnRevokedPacket>()).PawnUids));
        owner.Inbox.RemoveAll(p => p is PawnReturnRequestPacket);
        request.PawnUids.Add("bob");
        owner.Send(request);
        Assert.Equal("alice", Assert.Single((await owner.Wait<PawnReturnRequestPacket>()).PawnUids));
        var forwarded = await back.Wait<PawnReturnRequestPacket>();
        Assert.False(forwarded.IsEmergencyOfflineRecall);
        Assert.Equal(owner.Id, forwarded.OwnerPlayerId);
        Assert.Equal("bob", Assert.Single(forwarded.PawnUids));
        Assert.Equal(PawnLocationState.AtRemoteHost, db.GetPawnLocation("bob"));

        var sale = db.TryPostExchangeOffer(owner.Id, "Owner", new ExchangePostPacket
        {
            PawnUid = "alice", PriceSilver = 50, ClientNonce = "sell", PayloadBlob = [5]
        }, 5, 5000);
        Assert.True(sale.Ok);
        var cancel = db.TryCancelExchangeOffer(owner.Id, sale.OfferId);
        Assert.True(db.AckTransfer(cancel.ReturnDelivery!.TransferId, owner.Id, true));
        request.PawnUids = ["alice"];
        owner.Inbox.RemoveAll(p => p is PawnReturnRequestPacket);
        owner.Send(request);
        await owner.Wait<ServerNoticePacket>(p => p.Code == "RECALL_ERR");
        Assert.Empty(owner.Inbox.OfType<PawnReturnRequestPacket>());
        outgoing.ClientNonce = "resend";
        outgoing.PawnUids = ["alice"];
        owner.Send(outgoing);
        await back.Wait<TransferDeliverPacket>();
        Assert.Empty(db.PendingRevocations(host.PlayerId));
        Assert.Empty(db.AuthorizeReturn(owner.Id, host.PlayerId, request, true).Released);
    }

    [Fact]
    public async Task CommerceGiftRejectedAtAuxiliarySiteReturnsToSenderAndLogsBothSides()
    {
        var config = ManagedConfig();
        config.StrictSaves = false;
        await using var server = new RimSphereServerHost(config, _ => { });
        server.Start();
        using var owner = CommercePlayer(server.BoundPort, "Seller");
        using var buyer = CommercePlayer(server.BoundPort, "Recipient");
        await owner.Wait<WelcomePacket>();
        await buyer.Wait<WelcomePacket>();
        var cargo = new TransferPreparePacket
        {
            Kind = TransferKind.GiftItems, ClientNonce = "aux", TargetPlayerId = buyer.Id, Summary = "零部件",
            TargetSettlementKey = "site|1|33|settlement", PayloadBlob = [6, 4, 9]
        };
        owner.Send(cargo);
        var packet = await buyer.Wait<TransferDeliverPacket>();
        Assert.Equal(cargo.TargetSettlementKey, packet.TargetSettlementKey);
        var pending = await owner.Wait<LogisticsHistoryPacket>(p => p.Rows.Any(r => r.State == TransferState.Delivered));
        Assert.False(server.Database.AbortTransferByAdmin(packet.TransferId, "awaiting receipt"));
        Assert.Equal("Recipient", Assert.Single(pending.Rows).Peer);
        var declined = new TransferAckPacket { TransferId = packet.TransferId, Accepted = false, Detail = "基地已废弃" };
        buyer.Send(declined);
        var denial = await owner.Wait<TransferResultPacket>(p => p.State == TransferState.Aborted);
        Assert.Equal(cargo.ClientNonce, denial.ClientNonce);
        Assert.Equal(packet.TransferId, denial.TransferId);
        var refund = await owner.Wait<TransferDeliverPacket>();
        Assert.NotEqual(packet.TransferId, refund.TransferId);
        Assert.Equal(cargo.PayloadBlob, refund.PayloadBlob);
        Assert.Empty(refund.TargetSettlementKey);
        buyer.Send(declined);
        await Flush(buyer, owner);
        Assert.Single(owner.Inbox.OfType<TransferDeliverPacket>());
        owner.Send(new TransferAckPacket { TransferId = refund.TransferId, Accepted = true });
        var history = await owner.Wait<LogisticsHistoryPacket>(p =>
            p.Rows.Any(r => r.TransferId == refund.TransferId && r.State == TransferState.Committed));
        Assert.Contains(history.Rows, r => r.TransferId == packet.TransferId && r.Outgoing && r.State == TransferState.Aborted);
        Assert.Empty(server.Database.GetPendingDeliveriesFor(owner.Id));
    }

    [Fact]
    public async Task CommerceStrictMailRequiresApprovedSaveAndDefersOfflineGiftUntilLoaded()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        using var owner = new Peer(server.BoundPort, ManagedHello("Sender"));
        await owner.Wait<WelcomePacket>();
        await Expect(owner, SaveOp.Empty);
        var source = Archive(7000);
        await Upload(owner, source, 0, SaveOp.Pending);
        var version = Assert.Single(server.Database.SaveVersions(owner.Id));
        Assert.True(server.ManageSave(owner.Id, version.Version, "approve", 0, "admin").Ok);
        await Restore(owner, await Expect(owner, SaveOp.Available), source);

        var target = Archive(4900, "mapB");
        WelcomePacket previous;
        long targetVersion;
        using (var receiver = new Peer(server.BoundPort, ManagedHello("Receiver")))
        {
            previous = await receiver.Wait<WelcomePacket>();
            await Expect(receiver, SaveOp.Empty);
            await Upload(receiver, target, 0, SaveOp.Pending);
            targetVersion = Assert.Single(server.Database.SaveVersions(receiver.Id)).Version;
        }
        var gift = new TransferPreparePacket
        {
            ClientNonce = "pending", TargetPlayerId = previous.AssignedPlayerId,
            TargetSettlementKey = "site|1|17|destination", Kind = TransferKind.GiftItems, PayloadBlob = [6]
        };
        owner.Send(gift);
        Assert.Equal(TransferState.Rejected, (await owner.Wait<TransferResultPacket>(p => p.ClientNonce == "pending")).State);
        Assert.True(server.ManageSave(previous.AssignedPlayerId, targetVersion, "approve", 0, "admin").Ok);
        owner.Inbox.RemoveAll(p => p is TransferResultPacket);
        owner.Send(gift);
        Assert.Equal(TransferState.Rejected, (await owner.Wait<TransferResultPacket>(p => p.ClientNonce == "pending")).State);
        Assert.Empty(server.Database.GetPendingDeliveriesFor(previous.AssignedPlayerId));
        gift.ClientNonce = "approved";
        owner.Send(gift);
        var held = await owner.Wait<TransferResultPacket>(p => p.ClientNonce == "approved");
        Assert.Equal(TransferState.Locked, held.State);
        using var recipient = new Peer(server.BoundPort, ManagedHello("Receiver", previous));
        await recipient.Wait<WelcomePacket>();
        var info = await Expect(recipient, SaveOp.Available);
        Assert.Empty(recipient.Inbox.OfType<TransferDeliverPacket>());
        var history = await recipient.Wait<LogisticsHistoryPacket>();
        Assert.Equal(held.TransferId, Assert.Single(history.Rows).TransferId);
        await Restore(recipient, info, target);
        var got = await recipient.Wait<TransferDeliverPacket>();
        Assert.Equal(gift.TargetSettlementKey, got.TargetSettlementKey);
        recipient.Send(new TransferAckPacket { TransferId = got.TransferId, Accepted = true });
        var signed = await owner.Wait<TransferResultPacket>(p => p.State == TransferState.Committed);
        Assert.Equal(held.TransferId, signed.TransferId);
        Assert.Empty(server.Database.GetPendingDeliveriesFor(recipient.Id));
        recipient.Link.Disconnect();
        long deadline = Environment.TickCount64 + 3000;
        while (server.GetOnlinePlayersSnapshot().Any(p => p.PlayerId == recipient.Id) && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        Assert.True(server.ManageSave(recipient.Id, targetVersion, "hold", 0, "admin").Ok);
        owner.Inbox.Remove(signed);
        owner.Send(gift);
        Assert.Equal(held.TransferId, (await owner.Wait<TransferResultPacket>(p => p.State == TransferState.Committed)).TransferId);
        gift.ClientNonce = "held";
        owner.Send(gift);
        Assert.Equal(TransferState.Rejected, (await owner.Wait<TransferResultPacket>(p => p.ClientNonce == "held")).State);
        Assert.Empty(server.Database.GetPendingDeliveriesFor(recipient.Id));
    }
}
