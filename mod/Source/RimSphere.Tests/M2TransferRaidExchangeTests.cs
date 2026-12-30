using System.Text;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class M2TransferRaidExchangeTests
{
    [Fact]
    public void ScribeXmlScrubber_PreservesMultiModData_WhileStrippingStaleWorldRefs()
    {
        const string sampleModPawnXml = """
            <RimSphereTransfer>
              <items>
                <li Class="Pawn">
                  <def>Human</def>
                  <kindDef>Colonist</kindDef>
                  <map>Map_0</map>
                  <pos>(120, 0, 88)</pos>
                  <faction>Faction_12</faction>
                  <lord>Lord_4</lord>
                  <ownership><ownedBed>Thing_Bed99</ownedBed></ownership>
                  <relations><directRelations><li><otherPawn>Thing_Human7</otherPawn></li></directRelations></relations>
                  <modTempCache>transient_state</modTempCache>
                  <genes>
                    <xenotype>Bloodline_SanguophageMod</xenotype>
                    <endogenes><li>Gene_Deathless</li><li>Gene_CustomBloodMagic</li></endogenes>
                  </genes>
                  <healthTracker>
                    <hediffSet>
                      <hediffs>
                        <li>
                          <def>Mod_CyberneticEye</def>
                          <sourceFaction>Faction_88</sourceFaction>
                        </li>
                      </hediffs>
                    </hediffSet>
                  </healthTracker>
                  <abilities>
                    <abilities><li><def>VPE_Fireball</def></li></abilities>
                  </abilities>
                  <equipment>
                    <innerList>
                      <li>
                        <def>Mod_PlasmaRifle</def>
                        <quality>Masterwork</quality>
                        <comps><li Class="CE_AmmoComp"><magCount>30</magCount></li></comps>
                      </li>
                    </innerList>
                  </equipment>
                </li>
              </items>
            </RimSphereTransfer>
            """;

        string scrubbed = ScribeXmlScrubber.Scrub(sampleModPawnXml, isPawnPayload: true, new[] { "modTempCache" });

        // Multi-mod gameplay data MUST survive 100% intact.
        Assert.Contains("Bloodline_SanguophageMod", scrubbed);
        Assert.Contains("Gene_CustomBloodMagic", scrubbed);
        Assert.Contains("Mod_CyberneticEye", scrubbed);
        Assert.Contains("VPE_Fireball", scrubbed);
        Assert.Contains("Mod_PlasmaRifle", scrubbed);
        Assert.Contains("CE_AmmoComp", scrubbed);

        // Stale cross-save pointers & custom compat scrub nodes MUST be stripped/nullified.
        Assert.DoesNotContain("Map_0", scrubbed);
        Assert.DoesNotContain("Faction_12", scrubbed);
        Assert.DoesNotContain("Lord_4", scrubbed);
        Assert.DoesNotContain("<ownership>", scrubbed);
        Assert.DoesNotContain("<relations>", scrubbed);
        Assert.DoesNotContain("modTempCache", scrubbed);
        Assert.DoesNotContain("Faction_88", scrubbed);
        Assert.Contains("<sourceFaction>null</sourceFaction>", scrubbed);
    }

    [Fact]
    public void Diplomacy_StateMachine_RespectsProtectionWarPrepAndTruce()
    {
        using var db = new ServerDatabase(":memory:");
        var admins = new HashSet<string>();
        var a = db.AuthenticateOrCreatePlayer("", "", "Alpha", "sA", 100, admins);
        var b = db.AuthenticateOrCreatePlayer("", "", "Beta", "sB", 100, admins);

        // Register protected settlement for Beta (24h protection).
        db.UpsertSettlement(b.PlayerId, "Beta", new SettlementRegisterPacket { SettlementKey = "stl_b", SettlementName = "BetaBase", TileId = 200 }, protectionHours: 24);

        // War against new-colony-protected target is blocked!
        var warBlocked = db.ApplyDiplomacyAction(a.PlayerId, b.PlayerId, DiplomacyActionKind.DeclareWar, warPrepMinutes: 15, truceHours: 12);
        Assert.False(warBlocked.Success);
        Assert.Contains("protection", warBlocked.Message, StringComparison.OrdinalIgnoreCase);

        // Alliance flow: Propose -> Accept -> Break.
        Assert.True(db.ApplyDiplomacyAction(a.PlayerId, b.PlayerId, DiplomacyActionKind.ProposeAlliance, 15, 12).Success);
        Assert.False(db.ApplyDiplomacyAction(a.PlayerId, b.PlayerId, DiplomacyActionKind.AcceptAlliance, 15, 12).Success); // cannot self-accept
        Assert.True(db.ApplyDiplomacyAction(b.PlayerId, a.PlayerId, DiplomacyActionKind.AcceptAlliance, 15, 12).Success);
        Assert.Equal(DiplomacyRelation.Ally, db.GetRelationBetween(a.PlayerId, b.PlayerId));

        Assert.True(db.ApplyDiplomacyAction(a.PlayerId, b.PlayerId, DiplomacyActionKind.BreakAlliance, 15, 12).Success);
        Assert.Equal(DiplomacyRelation.Neutral, db.GetRelationBetween(a.PlayerId, b.PlayerId));

        // Unprotected target: DeclareWar -> WarReadyAt set -> Peace -> Truce blocks immediate re-war!
        var c = db.AuthenticateOrCreatePlayer("", "", "Gamma", "sC", 100, admins);
        var warOk = db.ApplyDiplomacyAction(a.PlayerId, c.PlayerId, DiplomacyActionKind.DeclareWar, warPrepMinutes: 15, truceHours: 12);
        Assert.True(warOk.Success);
        Assert.Equal(DiplomacyRelation.Hostile, warOk.Pair!.Relation);
        Assert.True(warOk.Pair.WarReadyAtUnix > DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        Assert.True(db.ApplyDiplomacyAction(a.PlayerId, c.PlayerId, DiplomacyActionKind.ProposePeace, 15, 12).Success);
        var peaceOk = db.ApplyDiplomacyAction(c.PlayerId, a.PlayerId, DiplomacyActionKind.AcceptPeace, 15, 12);
        Assert.True(peaceOk.Success);
        Assert.Equal(DiplomacyRelation.Neutral, peaceOk.Pair!.Relation);

        // Immediate re-declaration blocked by Truce!
        var truceBlock = db.ApplyDiplomacyAction(a.PlayerId, c.PlayerId, DiplomacyActionKind.DeclareWar, 15, 12);
        Assert.False(truceBlock.Success);
        Assert.Contains("truce", truceBlock.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExchangeMarket_ConcurrentBuyers_StrictlyOneWins_OfflineSellerGetsSilverOnReconnect()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Exchange Concurrency Server",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var seller = new RimSphereClientTransport();
        using var buyer1 = new RimSphereClientTransport();
        using var buyer2 = new RimSphereClientTransport();

        WelcomePacket? wSeller = null, wB1 = null, wB2 = null;
        ExchangeActionResultPacket? sellerPostRes = null, b1Res = null, b2Res = null;
        TransferDeliverPacket? b1Delivery = null, b2Delivery = null;

        void Drain()
        {
            seller.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wSeller = w;
                else if (ev.PacketData is ExchangeActionResultPacket r) sellerPostRes = r;
            });
            buyer1.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wB1 = w;
                else if (ev.PacketData is ExchangeActionResultPacket r) b1Res = r;
                else if (ev.PacketData is TransferDeliverPacket d) b1Delivery = d;
            });
            buyer2.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wB2 = w;
                else if (ev.PacketData is ExchangeActionResultPacket r) b2Res = r;
                else if (ev.PacketData is TransferDeliverPacket d) b2Delivery = d;
            });
        }

        seller.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Merchant" });
        buyer1.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Buyer1" });
        buyer2.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Buyer2" });

        await WaitUntilAsync(() => { Drain(); return wSeller != null && wB1 != null && wB2 != null; }, 4000);

        seller.Send(new ExchangePostPacket
        {
            ClientNonce = "ex_nonce_1",
            Summary = "Archotech Eye x1",
            PriceSilver = 1500,
            MarketValue = 2800,
            PayloadBlob = new byte[] { 9, 8, 7, 6 }
        });

        await WaitUntilAsync(() => { Drain(); return sellerPostRes != null; }, 3000);
        Assert.True(sellerPostRes!.Success);
        string offerId = sellerPostRes.OfferId;

        // Seller goes OFFLINE before sale completes!
        seller.Disconnect();
        await Task.Delay(120);

        // Buyer1 and Buyer2 race to buy the exact same offer simultaneously!
        buyer1.Send(new ExchangeBuyPacket { ClientNonce = "buy_n1", OfferId = offerId, PriceSilver = 1500 });
        buyer2.Send(new ExchangeBuyPacket { ClientNonce = "buy_n2", OfferId = offerId, PriceSilver = 1500 });

        await WaitUntilAsync(() => { Drain(); return b1Res != null && b2Res != null; }, 4000);

        // Strictly ONE buyer wins and gets the item; the other gets RefundSilver = 1500!
        Assert.NotEqual(b1Res!.Success, b2Res!.Success);
        var loser = b1Res.Success ? b2Res : b1Res;
        Assert.Equal(1500, loser.RefundSilver);

        await WaitUntilAsync(() => { Drain(); return (b1Res.Success ? b1Delivery : b2Delivery) != null; }, 3000);
        var winDelivery = b1Res.Success ? b1Delivery : b2Delivery;
        Assert.Equal(TransferKind.ExchangeLot, winDelivery!.Kind);
        Assert.Empty(server.Database.GetPendingDeliveriesFor(wSeller!.AssignedPlayerId));
        (b1Res.Success ? buyer1 : buyer2).Send(new TransferAckPacket { TransferId = winDelivery.TransferId, Accepted = true });
        await WaitUntilAsync(() => server.Database.GetPendingDeliveriesFor(wSeller.AssignedPlayerId).Count == 1, 3000);

        // Seller reconnects later and immediately receives queued offline silver payout!
        using var sellerBack = new RimSphereClientTransport();
        TransferDeliverPacket? silverPayout = null;
        sellerBack.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            PlayerId = wSeller!.AssignedPlayerId,
            AuthToken = wSeller.IssuedAuthToken,
            DisplayName = "Merchant"
        });

        await WaitUntilAsync(() =>
        {
            sellerBack.DrainEvents(ev =>
            {
                if (ev.PacketData is TransferDeliverPacket d) silverPayout = d;
            });
            return silverPayout != null;
        }, 4000);

        Assert.NotNull(silverPayout);
        Assert.Equal("SILVER:1500", Encoding.UTF8.GetString(silverPayout!.PayloadBlob));
    }

    [Fact]
    public async Task RaidReinforcement_AutoGrantsGuestControl_AndOfflineRecallQueuesRevocation()
    {
        var cfg = new ServerConfig
        {
            ServerName = "Raid & Recall Server",
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnforceModPolicy = false
        };

        await using var server = new RimSphereServerHost(cfg, _ => { });
        server.Start();

        using var victim = new RimSphereClientTransport();
        using var ally = new RimSphereClientTransport();

        WelcomePacket? wVictim = null, wAlly = null;
        TransferDeliverPacket? victimGotReinforce = null;
        RemoteCommandPacket? victimGotMoveCmd = null;
        ServerNoticePacket? allyRecallNotice = null;

        void Drain()
        {
            victim.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wVictim = w;
                else if (ev.PacketData is TransferDeliverPacket d) victimGotReinforce = d;
                else if (ev.PacketData is RemoteCommandPacket rc) victimGotMoveCmd = rc;
            });
            ally.DrainEvents(ev =>
            {
                if (ev.PacketData is WelcomePacket w) wAlly = w;
                else if (ev.PacketData is ServerNoticePacket n && n.Code == "EMERGENCY_RECALL_OK") allyRecallNotice = n;
            });
        }

        victim.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Victim" });
        ally.Connect("127.0.0.1", server.BoundPort, new HelloPacket { GameVersion = "1.7.5041", DisplayName = "AllyHero" });

        await WaitUntilAsync(() => { Drain(); return wVictim != null && wAlly != null; }, 4000);

        victim.Send(new SettlementRegisterPacket { SettlementKey = "stl_victim", SettlementName = "Fortress", TileId = 500, CoopOpen = false });
        await WaitUntilAsync(() => server.Database.GetAllSettlements().Any(s => s.SettlementKey == "stl_victim"), 3000);

        // Ally dispatches reinforcement pawn to victim.
        string pawnUid = $"{wAlly!.AssignedPlayerId}_p_99";
        ally.Send(new TransferPreparePacket
        {
            ClientNonce = "reinforce_1",
            Kind = TransferKind.RaidReinforcePawns,
            TargetPlayerId = wVictim!.AssignedPlayerId,
            TargetSettlementKey = "stl_victim",
            PawnUids = new List<string> { pawnUid },
            DeclaredMarketValue = 4000,
            Summary = "Hero1",
            PayloadBlob = new byte[] { 1, 2, 3 }
        });

        await WaitUntilAsync(() => { Drain(); return victimGotReinforce != null; }, 3000);
        victim.Send(new TransferAckPacket { TransferId = victimGotReinforce!.TransferId, Accepted = true });
        await WaitUntilAsync(() => server.Database.GetPawnLocation(pawnUid) == PawnLocationState.AtRemoteHost, 3000);

        // Even with CoopOpen=false, Ally now automatically has permission to command their own reinforcing pawn!
        ally.Send(new RemoteCommandPacket
        {
            RequestId = "move_hero",
            SettlementKey = "stl_victim",
            Kind = RemoteCommandKind.GotoCell,
            PawnIds = new List<int> { 99 },
            ClickX = 120f,
            ClickZ = 80f
        });
        await WaitUntilAsync(() => { Drain(); return victimGotMoveCmd != null; }, 3000);
        Assert.Equal("move_hero", victimGotMoveCmd!.RequestId);

        // Victim disconnects; Ally uses Emergency Offline Recall -> pawn unlocked + revocation queued for Victim!
        victim.Disconnect();
        await Task.Delay(150);

        ally.Send(new PawnReturnRequestPacket
        {
            SettlementKey = "stl_victim",
            PawnUids = new List<string> { pawnUid },
            IsEmergencyOfflineRecall = true
        });
        await WaitUntilAsync(() => { Drain(); return allyRecallNotice != null; }, 3000);
        Assert.Equal(PawnLocationState.Home, server.Database.GetPawnLocation(pawnUid));

        // Victim comes back online -> immediately receives PawnRevokedPacket so remote duplicate is destroyed!
        using var victimBack = new RimSphereClientTransport();
        PawnRevokedPacket? revokedPkt = null;
        victimBack.Connect("127.0.0.1", server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041",
            PlayerId = wVictim.AssignedPlayerId,
            AuthToken = wVictim.IssuedAuthToken,
            DisplayName = "Victim"
        });
        await WaitUntilAsync(() =>
        {
            victimBack.DrainEvents(ev =>
            {
                if (ev.PacketData is PawnRevokedPacket r) revokedPkt = r;
            });
            return revokedPkt != null;
        }, 4000);

        Assert.NotNull(revokedPkt);
        Assert.Contains(pawnUid, revokedPkt!.PawnUids);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
    }
}
