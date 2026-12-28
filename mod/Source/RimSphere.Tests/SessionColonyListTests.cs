using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class SessionColonyListTests
{
    private sealed class Peer : IDisposable
    {
        private readonly RimSphereClientTransport _link = new();
        private readonly List<IPacket> _received = [];

        internal Peer(int port, string name, AuthResult? owner = null) =>
            _link.Connect("127.0.0.1", port, new HelloPacket
            {
                GameVersion = "1.7.5041", DisplayName = name,
                PlayerId = owner?.PlayerId ?? "", AuthToken = owner?.IssuedToken ?? "",
                RequestedMode = owner == null ? PlayMode.PureCoop : PlayMode.Independent
            });

        internal void Send(IPacket packet) => Assert.True(_link.Send(packet));
        internal void Disconnect() => _link.Disconnect();
        internal async Task<T> Next<T>(Func<T, bool>? predicate = null) where T : class, IPacket
        {
            using var timeout = new CancellationTokenSource(5000);
            while (true)
            {
                _link.DrainEvents(e => { if (e.PacketData != null) _received.Add(e.PacketData); });
                var item = _received.OfType<T>().FirstOrDefault(p => predicate == null || predicate(p));
                if (item != null) { _received.Remove(item); return item; }
                await Task.Delay(5, timeout.Token);
            }
        }
        public void Dispose() => _link.Dispose();
    }

    private static SettlementRegisterPacket Register(string key) => new()
    {
        // This test switches between two distinct colonies, not two claims to a single tile.
        SettlementKey = key, SettlementName = key, TileId = key == "old" ? 17 : 18, CoopOpen = true
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyRegisteredHomeIsLiveAcrossLoginSwitchAndDisconnect(bool embedded)
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", EnforceModPolicy = false,
            EnableLanDiscovery = false, EnableMotionPreview = false
        }, _ => { }, sessionOnlySettlements: embedded);
        var db = server.Database;
        var identity = db.AuthenticateOrCreatePlayer("", "", "Owner", "", 0, new HashSet<string>());
        Assert.True(identity.Ok);
        db.UpsertSettlement(identity.PlayerId, "Owner", Register("old"), 0);
        Assert.True(db.UpdateSettlementHeartbeat(identity.PlayerId, new ColonyStatsHeartbeatPacket
            { SettlementKey = "old", UnderRaid = true, CoopOpen = true }, out _));
        server.Start();

        void Inactive(SettlementListPacket packet, int count)
        {
            Assert.Equal(embedded ? 0 : count, packet.Settlements.Count);
            Assert.All(packet.Settlements, row => Assert.False(row.CoopOpen || row.UnderRaid));
        }

        using var host = new Peer(server.BoundPort, "Owner", identity);
        Inactive(await host.Next<SettlementListPacket>(), 1);
        using var viewer = new Peer(server.BoundPort, "Visitor");
        string id = (await viewer.Next<WelcomePacket>()).AssignedPlayerId;
        Inactive(await viewer.Next<SettlementListPacket>(), 1);
        viewer.Send(new CoopJoinRequestPacket { TargetSettlementKey = "old" });
        Assert.False((await viewer.Next<CoopJoinDecisionPacket>()).Approved);
        viewer.Send(new ReplicaSubscribePacket { TargetSettlementKey = "old" });
        await viewer.Next<ServerNoticePacket>(p => p.Code == "HOST_OFFLINE");

        host.Send(Register("old"));
        var old = Assert.Single((await viewer.Next<SettlementListPacket>()).Settlements);
        Assert.True(old.CoopOpen);
        Assert.False(old.UnderRaid);
        host.Send(new ColonyStatsHeartbeatPacket { SettlementKey = "old", UnderRaid = true, CoopOpen = true });
        Assert.True(Assert.Single((await viewer.Next<SettlementListPacket>()).Settlements).UnderRaid);
        viewer.Send(new CoopJoinRequestPacket { TargetSettlementKey = "old" });
        await host.Next<CoopJoinRequestPacket>(p => p.RequesterPlayerId == id);
        host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = "old", RequesterPlayerId = id, Approved = true });
        Assert.True((await viewer.Next<CoopJoinDecisionPacket>()).Approved);
        await host.Next<ReplicaStreamStatePacket>(p => p.RequestSnapshot);
        Assert.True(server.ReplicaRouter.HasViewer("old", id));

        host.Send(Register("new"));
        await viewer.Next<ServerNoticePacket>(p => p.Code == "HOST_LEFT_COLONY");
        var switched = (await viewer.Next<SettlementListPacket>()).Settlements;
        Assert.Equal(embedded ? 1 : 2, switched.Count);
        Assert.Equal("new", Assert.Single(switched, row => row.CoopOpen).SettlementKey);
        Assert.DoesNotContain(switched, row => row.UnderRaid);
        Assert.False(server.ReplicaRouter.HasViewer("old", id));
        viewer.Send(new CoopJoinRequestPacket { TargetSettlementKey = "old" });
        Assert.False((await viewer.Next<CoopJoinDecisionPacket>()).Approved);
        viewer.Send(new ReplicaSubscribePacket { TargetSettlementKey = "old" });
        await viewer.Next<ServerNoticePacket>(p => p.Code == "HOST_OFFLINE");

        // A stale heartbeat must neither revive the old listing nor alter the
        // persisted save. The successful new heartbeat fences the earlier one.
        host.Send(new ColonyStatsHeartbeatPacket { SettlementKey = "old", UnderRaid = false, CoopOpen = false });
        host.Send(new ColonyStatsHeartbeatPacket { SettlementKey = "new", UnderRaid = true, CoopOpen = true });
        var current = await viewer.Next<SettlementListPacket>(p => p.Settlements.Any(s => s.UnderRaid));
        Assert.Equal("new", Assert.Single(current.Settlements, s => s.UnderRaid).SettlementKey);
        viewer.Send(new CoopJoinRequestPacket { TargetSettlementKey = "new" });
        await host.Next<CoopJoinRequestPacket>(p => p.RequesterPlayerId == id);
        host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = "new", RequesterPlayerId = id, Approved = true });
        Assert.True((await viewer.Next<CoopJoinDecisionPacket>()).Approved);
        await host.Next<ReplicaStreamStatePacket>(p => p.SettlementKey == "new" && p.RequestSnapshot);
        host.Disconnect();
        await viewer.Next<ServerNoticePacket>(p => p.Code == "HOST_LEFT_COLONY");
        Inactive(await viewer.Next<SettlementListPacket>(), 2);
        Assert.Equal(2, db.GetAllSettlements().Count);
        Assert.All(db.GetAllSettlements(), row => Assert.True(row.CoopOpen && row.UnderRaid));
    }
}
