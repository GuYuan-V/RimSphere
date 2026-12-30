using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    // A third connection checks the directory that an uninvolved player actually receives.
    private sealed class VisitSession : IAsyncDisposable
    {
        public const string Own = "base-bravo";
        public readonly RimSphereServerHost Server = new(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnableLanDiscovery = false, EnableMotionPreview = false, EnforceModPolicy = false,
            AllowPvpWar = true, NewColonyProtectionHours = 0, WarPrepMinutes = 0
        }, _ => { });
        public readonly Peer Host, Visitor, Observer;

        public VisitSession()
        {
            Server.Start();
            Host = Connect("Alpha");
            Visitor = Connect("Bravo");
            Observer = Connect("Charlie");
        }

        public Peer Connect(string name) => new(Server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = name, RequestedMode = PlayMode.Independent
        });

        public async ValueTask DisposeAsync()
        {
            Observer.Dispose();
            Visitor.Dispose();
            Host.Dispose();
            await Server.DisposeAsync();
        }

        public async Task RegisterBoth()
        {
            await Task.WhenAll(Host.Wait<WelcomePacket>(), Visitor.Wait<WelcomePacket>(), Observer.Wait<WelcomePacket>());
            Host.Send(new SettlementRegisterPacket
            {
                SettlementKey = Home, SettlementName = "Alpha", TileId = 34, CoopOpen = true
            });
            await Observer.Wait<SettlementListPacket>(l => l.Settlements.Any(s => s.SettlementKey == Home && s.CoopOpen));
            RegisterOwner();
            await ExpectDirectory(managing: false, atHome: true);
        }

        public void RegisterOwner() => Visitor.Send(new SettlementRegisterPacket
        {
            SettlementKey = Own, SettlementName = "Bravo", TileId = 65, CoopOpen = true
        });

        public async Task Visit()
        {
            await Join(Host, Visitor, Rights.DefaultCoopMember);
            await ExpectDirectory(managing: true, atHome: false);
            Assert.True(Server.ReplicaRouter.HasViewer(Home, Visitor.Id));
        }

        public void Report(bool atHome, int count, string visiting = Home, bool raid = false) =>
            Visitor.Send(new ColonyStatsHeartbeatPacket
            {
                SettlementKey = Own, VisitingKey = visiting, AtHome = atHome, ColonistCount = count,
                CoopOpen = true, UnderRaid = raid, SaveTicksGame = 1000 + count
            });

        public async Task ExpectDirectory(bool managing, bool atHome, int? count = null, bool raid = false)
        {
            string active = managing ? Home : Own;
            string hosted = atHome ? Own : "";
            var people = await Observer.Wait<PlayerListPacket>(l => l.Players.Any(p =>
                p.PlayerId == Visitor.Id && p.ActiveColonyKey == active && p.HostedHomeKey == hosted));
            var owner = Assert.Single(people.Players, p => p.PlayerId == Visitor.Id);
            Assert.True(owner.Online);
            Assert.Equal(PlayMode.Independent, owner.Mode);
            Assert.Equal(atHome, owner.HostsColony(Visitor.Id, Own));
            Assert.False(owner.HostsColony(Host.Id, Home));
            var rows = await Observer.Wait<SettlementListPacket>(l => l.Settlements.Any(s =>
                s.SettlementKey == Own && s.CoopOpen == atHome && (count == null || s.ColonistCount == count)));
            var home = Assert.Single(rows.Settlements, s => s.SettlementKey == Own);
            Assert.Equal(Visitor.Id, home.OwnerPlayerId);
            Assert.Equal(65, home.TileId);
            Assert.Equal(raid, home.UnderRaid);
            var joinable = SettlementInfoDto.ActiveHomes(rows.Settlements, people.Players, Observer.Id, joinOnly: true);
            Assert.Equal(atHome, joinable.Any(s => s.SettlementKey == Own));
            // Wait<T> searches the entire inbox. Don't accept an earlier visit on the next transition.
            Observer.Inbox.RemoveAll(p => p is PlayerListPacket or SettlementListPacket);
        }

        public void Attack(string nonce, string target = Own) => Observer.Send(new WarAttackRequestPacket
        {
            ClientNonce = nonce, TargetPlayerId = Visitor.Id, TargetSettlementKey = target,
            PawnUids = [Observer.Id + "_p1"], DeclaredMarketValue = 1000, PayloadBlob = [1, 2]
        });
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("revoke")]
    [InlineData("disconnect")]
    public async Task IndependentVisitRestoresOwnHomeAfterMembershipEnds(string reason)
    {
        await using var world = new VisitSession();
        await world.RegisterBoth();
        await world.Visit();
        switch (reason)
        {
            case "exit":
                world.Visitor.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = Home });
                break;
            case "revoke":
                world.Host.Send(new PermissionUpdatePacket
                {
                    SettlementKey = Home, TargetPlayerId = world.Visitor.Id, RevokeMembership = true
                });
                await world.Visitor.Wait<ServerNoticePacket>(p => p.Code == "COOP_KICKED");
                break;
            case "disconnect":
                world.Host.Link.Disconnect();
                await world.Visitor.Wait<ServerNoticePacket>(p => p.Code == "HOST_LEFT_COLONY");
                break;
        }
        await world.ExpectDirectory(managing: false, atHome: true);
        await Flush(world.Visitor, world.Observer);
        Assert.False(world.Server.ReplicaRouter.HasViewer(Home, world.Visitor.Id));
        // A final heartbeat still in flight must not hide the restored colony.
        world.Report(false, 10);
        await world.Observer.Wait<SettlementListPacket>(l => l.Settlements.Any(s =>
            s.SettlementKey == VisitSession.Own && s.ColonistCount == 10 && s.CoopOpen));
    }

    [Fact]
    public async Task IndependentVisitSwitchesBothWaysWithoutLosingGrantOrReopeningFromStaleReports()
    {
        await using var world = new VisitSession();
        await world.RegisterBoth();
        await world.Visit();
        world.RegisterOwner();
        world.Report(true, 11, visiting: "", raid: true);
        world.Report(true, 12, visiting: "old-visit", raid: true);
        foreach (int count in new[] { 11, 12 })
        {
            var rows = await world.Observer.Wait<SettlementListPacket>(l => l.Settlements.Any(s =>
                s.SettlementKey == VisitSession.Own && s.ColonistCount == count));
            var home = Assert.Single(rows.Settlements, s => s.SettlementKey == VisitSession.Own);
            Assert.False(home.CoopOpen || home.UnderRaid);
        }
        Assert.Contains(world.Server.GetOnlinePlayersSnapshot(), p =>
            p.PlayerId == world.Visitor.Id && p.ActiveColonyKey == Home && p.HostedHomeKey == "");
        world.Report(true, 13, raid: true);
        await world.ExpectDirectory(managing: true, atHome: true, count: 13, raid: true);
        Assert.True(world.Server.ReplicaRouter.HasViewer(Home, world.Visitor.Id));
        world.Report(false, 14, raid: true);
        await world.ExpectDirectory(managing: true, atHome: false, count: 14);
        Assert.True(world.Server.ReplicaRouter.HasViewer(Home, world.Visitor.Id));
        world.Visitor.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = Home });
        await world.ExpectDirectory(managing: false, atHome: true, count: 14, raid: true);
    }

    [Fact]
    public async Task IndependentVisitClosesCurrentAndPendingHomeGuestsAndKeepsLandReserved()
    {
        await using var world = new VisitSession();
        await world.RegisterBoth();
        using var pending = world.Connect("Delta");
        await pending.Wait<WelcomePacket>();
        world.Observer.Send(new CoopJoinRequestPacket { TargetSettlementKey = VisitSession.Own });
        await world.Visitor.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == world.Observer.Id);
        world.Visitor.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = VisitSession.Own, RequesterPlayerId = world.Observer.Id, Approved = true,
            GrantedPermissions = Rights.DefaultCoopMember
        });
        await world.Observer.Wait<CoopJoinDecisionPacket>(p => p.Approved);
        pending.Send(new CoopJoinRequestPacket { TargetSettlementKey = VisitSession.Own });
        await world.Visitor.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == pending.Id);
        Assert.True(world.Server.ReplicaRouter.HasViewer(VisitSession.Own, world.Observer.Id));

        await world.Visit();
        await world.Observer.Wait<ServerNoticePacket>(p => p.Code == "HOST_LEFT_COLONY");
        await pending.Wait<CoopJoinDecisionPacket>(p => !p.Approved && p.TargetSettlementKey == VisitSession.Own);
        world.Observer.Send(new CoopJoinRequestPacket { TargetSettlementKey = VisitSession.Own });
        await world.Observer.Wait<CoopJoinDecisionPacket>(p => !p.Approved && p.TargetSettlementKey == VisitSession.Own);
        world.Observer.Send(new ReplicaSubscribePacket { TargetSettlementKey = VisitSession.Own });
        await world.Observer.Wait<ServerNoticePacket>(p => p.Code == "HOST_OFFLINE");
        Assert.False(world.Server.ReplicaRouter.HasViewer(VisitSession.Own, world.Observer.Id));
        pending.Send(new SettlementRegisterPacket { SettlementKey = "delta", SettlementName = "Delta", TileId = 65 });
        await pending.Wait<ServerNoticePacket>(p => p.Code == "LAND_CONFLICT");

        world.Report(true, 17);
        await world.ExpectDirectory(managing: true, atHome: true, count: 17);
        // Approving the invalidated request after coming back must not grant access.
        world.Visitor.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = VisitSession.Own, RequesterPlayerId = pending.Id, Approved = true
        });
        await Flush(world.Visitor, pending);
        Assert.False(world.Server.ReplicaRouter.HasViewer(VisitSession.Own, pending.Id));
        Assert.DoesNotContain(pending.Inbox.OfType<CoopJoinDecisionPacket>(), p => p.Approved);
    }

    [Fact]
    public async Task IndependentVisitDisconnectAndReconnectRequiresReloadBeforeHosting()
    {
        await using var world = new VisitSession();
        await world.RegisterBoth();
        await world.Visit();
        var identity = Assert.Single(world.Visitor.Inbox.OfType<WelcomePacket>());
        world.Visitor.Link.Disconnect();
        await world.Observer.Wait<PlayerListPacket>(l => l.Players.All(p => p.PlayerId != world.Visitor.Id));
        Assert.False(world.Server.ReplicaRouter.HasViewer(Home, world.Visitor.Id));

        using var back = new Peer(world.Server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = "Bravo", RequestedMode = PlayMode.Independent,
            PlayerId = identity.AssignedPlayerId, AuthToken = identity.IssuedAuthToken
        });
        await back.Wait<WelcomePacket>();
        Assert.Equal(world.Visitor.Id, back.Id);
        await world.Observer.Wait<PlayerListPacket>(l => l.Players.Any(p =>
            p.PlayerId == back.Id && p.Online && p.HostedHomeKey == "" && p.ActiveColonyKey == ""));
        world.Attack("before_reload");
        var denied = await world.Observer.Wait<TransferResultPacket>(p => p.ClientNonce == "before_reload");
        Assert.Equal(TransferState.Rejected, denied.State);
        Assert.Contains("offline", denied.Reason, StringComparison.OrdinalIgnoreCase);
        back.Send(new SettlementRegisterPacket
        {
            SettlementKey = VisitSession.Own, SettlementName = "Bravo", TileId = 65, CoopOpen = true
        });
        await world.ExpectDirectory(managing: false, atHome: true);
        Assert.False(world.Server.ReplicaRouter.HasViewer(Home, back.Id));
    }

    [Theory]
    [InlineData(VisitSession.Own)]
    [InlineData("BASE-Bravo")]
    public async Task IndependentVisitRejectsAttackWhileAwayThenLocksDefenderAtHomeDuringBattle(string target)
    {
        await using var world = new VisitSession();
        await world.RegisterBoth();
        await world.Visit();
        world.Attack("while_away", target);
        var denied = await world.Observer.Wait<TransferResultPacket>(p => p.ClientNonce == "while_away");
        Assert.Equal(TransferState.Rejected, denied.State);
        Assert.Contains("offline", denied.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(world.Server.ReplicaRouter.HasViewer(VisitSession.Own, world.Observer.Id));
        world.Report(true, 15);
        await world.ExpectDirectory(managing: true, atHome: true, count: 15);
        world.Attack("after_return", target);
        var battle = await world.Observer.Wait<WarBattleStatusPacket>(p => p.Phase == WarBattlePhase.Active);
        Assert.Equal(VisitSession.Own, battle.TargetSettlementKey);
        await world.Visitor.Wait<TransferDeliverPacket>(p => p.Kind == TransferKind.WarAttackPawns);
        world.Report(false, 16);
        await world.Visitor.Wait<ServerNoticePacket>(p => p.Code == "DEFEND_HOME");
        Assert.Contains(world.Server.GetOnlinePlayersSnapshot(), p => p.PlayerId == world.Visitor.Id &&
            p.Online && p.HostedHomeKey == VisitSession.Own);
        Assert.True(world.Server.ReplicaRouter.HasViewer(VisitSession.Own, world.Observer.Id));
    }

    [Fact]
    public async Task IndependentVisitConcurrentAttackAndApprovalHaveExactlyOneWinner()
    {
        await using var world = new VisitSession();
        await world.RegisterBoth();
        world.Visitor.Send(new CoopJoinRequestPacket { TargetSettlementKey = Home });
        await world.Host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == world.Visitor.Id);
        // Requests arrive on separate connections. Both orderings are valid, but never both grants.
        await Task.WhenAll(
            Task.Run(() => world.Attack("race_grant")),
            Task.Run(() => world.Host.Send(new CoopJoinDecisionPacket
            {
                TargetSettlementKey = Home, RequesterPlayerId = world.Visitor.Id, Approved = true,
                GrantedPermissions = Rights.DefaultCoopMember
            })));
        var decision = await world.Visitor.Wait<CoopJoinDecisionPacket>(p => p.TargetSettlementKey == Home);
        var result = await world.Observer.Wait<TransferResultPacket>(p => p.ClientNonce == "race_grant");
        if (decision.Approved)
        {
            Assert.Equal(TransferState.Rejected, result.State);
            Assert.Contains("offline", result.Reason, StringComparison.OrdinalIgnoreCase);
            await world.ExpectDirectory(managing: true, atHome: false);
            Assert.False(world.Server.ReplicaRouter.HasViewer(VisitSession.Own, world.Observer.Id));
        }
        else
        {
            Assert.Contains("防守", decision.Reason);
            await world.Observer.Wait<WarBattleStatusPacket>(p => p.Phase == WarBattlePhase.Active);
            Assert.False(world.Server.ReplicaRouter.HasViewer(Home, world.Visitor.Id));
        }
    }

    [Fact]
    public async Task IndependentVisitCannotAcceptPendingApprovalDuringDefense()
    {
        await using var world = new VisitSession();
        await world.RegisterBoth();
        world.Visitor.Send(new CoopJoinRequestPacket { TargetSettlementKey = Home });
        await world.Host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == world.Visitor.Id);
        world.Attack("before_grant");
        await world.Observer.Wait<WarBattleStatusPacket>(p => p.Phase == WarBattlePhase.Active);
        world.Host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = Home, RequesterPlayerId = world.Visitor.Id, Approved = true,
            GrantedPermissions = Rights.DefaultCoopMember
        });
        var denied = await world.Visitor.Wait<CoopJoinDecisionPacket>(p => p.TargetSettlementKey == Home);
        Assert.False(denied.Approved);
        Assert.Contains("防守", denied.Reason);
        Assert.False(world.Server.ReplicaRouter.HasViewer(Home, world.Visitor.Id));
        Assert.True(world.Server.ReplicaRouter.HasViewer(VisitSession.Own, world.Observer.Id));
    }
}
