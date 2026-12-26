using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class ViewportRelayTests
{
    private const string Key = "viewport-map";
    private static ReplicaSnapshotChunkPacket Chunk(string target, uint id, ushort index = 0, ushort count = 1) => new()
    {
        SettlementKey = Key, TargetViewerId = target, SnapshotId = id, ChunkIndex = index,
        TotalChunks = count, ChunkBytes = [0, 1, 2], SupportsViewport = true
    };

    private static ReplicaViewportPacket View(uint id, string key = Key, bool active = true) => new()
    {
        SettlementKey = key, ViewerId = "forged", SnapshotId = id, Active = active,
        MinX = 12, MinZ = 4, MaxX = 65, MaxZ = 55
    };

    [Fact]
    public void SnapshotExtensionIsOptionalAndUnknownVersionsDefaultToFullMap()
    {
        var chunk = Chunk("member", 7);
        byte[] current = PacketRegistry.SerializePayload(chunk);
        chunk.SupportsViewport = false;
        byte[] legacy = PacketRegistry.SerializePayload(chunk);
        Assert.Equal(legacy, current[..^1]);
        Assert.Equal(1, current[^1]);
        ReplicaSnapshotChunkPacket Read(byte[] data) =>
            Assert.IsType<ReplicaSnapshotChunkPacket>(PacketRegistry.DeserializePayload(chunk.Type, data));
        Assert.True(Read(current).SupportsViewport);
        Assert.False(Read(legacy).SupportsViewport);
        Assert.False(Read([..legacy, 2]).SupportsViewport);
        Assert.False(Read([..current, 1]).SupportsViewport);
        Assert.Equal(chunk.ChunkBytes, Read(current).ChunkBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ViewportPayloadRoundTripsAndRejectsExcessData(bool active)
    {
        var view = View(uint.MaxValue, active: active);
        byte[] bytes = PacketRegistry.SerializePayload(view);
        var result = Assert.IsType<ReplicaViewportPacket>(PacketRegistry.DeserializePayload(view.Type, bytes));
        Assert.Equal(view.SettlementKey, result.SettlementKey);
        Assert.Equal(view.ViewerId, result.ViewerId);
        Assert.Equal(view.SnapshotId, result.SnapshotId);
        Assert.Equal(active, result.Active);
        Assert.Equal(active ? (12, 4, 65, 55) : (0, 0, 0, 0),
            ((int)result.MinX, (int)result.MinZ, (int)result.MaxX, (int)result.MaxZ));
        Assert.Throws<InvalidDataException>(() => PacketRegistry.DeserializePayload(view.Type, [..bytes, 0]));
    }

    private sealed class Peer : IDisposable
    {
        private readonly RimSphereClientTransport _link = new();
        private readonly List<IPacket> _inbox = [];
        public WelcomePacket Welcome => _inbox.OfType<WelcomePacket>().Single();
        public string Id => Welcome.AssignedPlayerId;
        public IEnumerable<ReplicaViewportPacket> Reports => _inbox.OfType<ReplicaViewportPacket>();

        public Peer(int port, string name, bool routes = true, WelcomePacket? old = null) =>
            _link.Connect("127.0.0.1", port, new HelloPacket
            {
                RequestedMode = PlayMode.PureCoop, DisplayName = name, GameVersion = "1.7.5041",
                SupportsMotionPreview = true, SupportsWalkRoutes = routes,
                PlayerId = old?.AssignedPlayerId ?? "", AuthToken = old?.IssuedAuthToken ?? ""
            });

        public void Send(IPacket packet) => Assert.True(_link.Send(packet));
        public async Task<T> Wait<T>(Func<T, bool>? predicate = null, int occurrence = 1) where T : class, IPacket
        {
            using var timeout = new CancellationTokenSource(5000);
            while (true)
            {
                _link.DrainEvents(e => { if (e.PacketData != null) _inbox.Add(e.PacketData); });
                var item = _inbox.OfType<T>().Where(p => predicate == null || predicate(p)).Skip(occurrence - 1).FirstOrDefault();
                if (item != null) return item;
                await Task.Delay(5, timeout.Token);
            }
        }

        // A reliable frame after the attempted reports lets us test absence without sleeps.
        public async Task Fence(Peer recipient)
        {
            string text = Guid.NewGuid().ToString();
            Send(new ChatSendPacket { Text = text });
            await recipient.Wait<ChatBroadcastPacket>(p => p.Text == text);
        }
        public void Dispose() => _link.Dispose();
    }

    private static RimSphereServerHost Start()
    {
        var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", EnforceModPolicy = false,
            EnableLanDiscovery = false, EnableMotionPreview = false, NewColonyProtectionHours = 0, WarPrepMinutes = 0
        }, _ => { });
        server.Start();
        return server;
    }

    private static async Task Register(Peer host)
    {
        await host.Wait<WelcomePacket>();
        host.Send(new SettlementRegisterPacket { SettlementKey = Key, SettlementName = "Home", TileId = 8, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Key));
    }

    private static async Task Join(Peer host, Peer guest, int occurrence = 1)
    {
        await guest.Wait<WelcomePacket>();
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = Key });
        await host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == guest.Id, occurrence);
        host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = Key, RequesterPlayerId = guest.Id, Approved = true });
        await guest.Wait<CoopJoinDecisionPacket>(p => p.Approved);
    }

    [Fact]
    public async Task OnlyOwnerGetsAuthenticatedReportsAfterCompleteSnapshotEvenWithoutUdp()
    {
        await using var server = Start();
        using var host = new Peer(server.BoundPort, "Owner");
        using var guest = new Peer(server.BoundPort, "Member");
        using var old = new Peer(server.BoundPort, "Legacy", routes: false);
        using var visitor = new Peer(server.BoundPort, "Visitor");
        await Register(host);
        await Join(host, guest);
        await Join(host, old);
        await visitor.Wait<WelcomePacket>();
        visitor.Send(new ReplicaSubscribePacket { TargetSettlementKey = Key });
        await host.Wait<ReplicaStreamStatePacket>(p => p.ViewerCount == 3);
        foreach (var peer in new[] { old, visitor })
        {
            host.Send(Chunk(peer.Id, 1));
            Assert.False((await peer.Wait<ReplicaSnapshotChunkPacket>()).SupportsViewport);
            peer.Send(View(1));
            await peer.Fence(host);
        }
        host.Send(Chunk(guest.Id, 2, 0, 2));
        Assert.False((await guest.Wait<ReplicaSnapshotChunkPacket>()).SupportsViewport);
        guest.Send(View(2));
        await guest.Fence(host);
        Assert.Empty(host.Reports);
        host.Send(Chunk(guest.Id, 2, 1, 2));
        Assert.True((await guest.Wait<ReplicaSnapshotChunkPacket>(p => p.ChunkIndex == 1)).SupportsViewport);
        guest.Send(View(1));
        guest.Send(View(2, "other"));
        var inverted = View(2);
        inverted.MinX = 100;
        guest.Send(inverted);
        guest.Send(View(2));
        guest.Send(View(2, active: false));
        await guest.Fence(host);
        await guest.Fence(old);
        await guest.Fence(visitor);
        Assert.Equal([true, false], host.Reports.Select(p => p.Active));
        Assert.All(host.Reports, p => Assert.Equal(guest.Id, p.ViewerId));
        Assert.Empty(old.Reports);
        Assert.Empty(visitor.Reports);
    }

    [Fact]
    public async Task ReadOnlyReportsRequireCurrentSubscriptionAndStopOnDisconnectOrBattle()
    {
        await using var server = Start();
        using var host = new Peer(server.BoundPort, "Owner");
        using var guest = new Peer(server.BoundPort, "Member");
        await Register(host);
        await Join(host, guest);
        host.Send(Chunk(guest.Id, 10));
        Assert.True((await guest.Wait<ReplicaSnapshotChunkPacket>()).SupportsViewport);
        guest.Send(View(10));
        await host.Wait<ReplicaViewportPacket>();
        guest.Send(new ReplicaSubscribePacket { TargetSettlementKey = Key });
        guest.Send(View(10));
        await guest.Fence(host);
        host.Send(Chunk(guest.Id, 11));
        Assert.True((await guest.Wait<ReplicaSnapshotChunkPacket>(p => p.SnapshotId == 11)).SupportsViewport);
        guest.Send(View(10));
        guest.Send(View(11));
        await guest.Fence(host);
        host.Send(new PermissionUpdatePacket { SettlementKey = Key, TargetPlayerId = guest.Id, Permissions = ColonyPermissionFlags.None });
        // A permissions downgrade retains View until the member actually leaves.
        Assert.Equal(ColonyPermissionFlags.View, (await guest.Wait<PermissionUpdatePacket>()).Permissions);
        guest.Send(View(11));
        guest.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = Key });
        guest.Send(View(11));
        await guest.Fence(host);

        using var back = new Peer(server.BoundPort, "Member", old: guest.Welcome);
        // The owner has retained the previous transport's join request in its inbox.
        await Join(host, back, occurrence: 2);
        back.Send(View(11));
        await back.Fence(host);
        host.Send(Chunk(back.Id, 12));
        Assert.True((await back.Wait<ReplicaSnapshotChunkPacket>()).SupportsViewport);
        back.Send(View(12));
        back.Send(new DiplomacyActionPacket { TargetPlayerId = host.Id, Action = DiplomacyActionKind.DeclareWar });
        back.Send(View(12));
        back.Send(new WarAttackRequestPacket
        {
            ClientNonce = "battle", TargetPlayerId = host.Id, TargetSettlementKey = Key,
            PawnUids = [back.Id + "_attacker"], DeclaredMarketValue = 2000, PayloadBlob = [4, 8, 9]
        });
        await host.Wait<ReplicaStreamStatePacket>(p => p.IsHostileFoggedViewer);
        var fog = Chunk(back.Id, 13);
        fog.IsHostileFoggedViewer = true;
        host.Send(fog);
        Assert.False((await back.Wait<ReplicaSnapshotChunkPacket>(p => p.SnapshotId == 13)).SupportsViewport);
        back.Send(View(13));
        await back.Fence(host);
        Assert.Equal(new uint[] { 10, 11, 11, 12 }, host.Reports.Select(p => p.SnapshotId));
    }
}
