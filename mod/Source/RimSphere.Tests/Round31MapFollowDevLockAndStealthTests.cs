using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed class Round31MapFollowDevLockAndStealthTests
{
    private sealed class Peer : IDisposable
    {
        public readonly RimSphereClientTransport Link = new();
        public readonly List<IPacket> Inbox = new();
        public WelcomePacket Welcome => Inbox.OfType<WelcomePacket>().Single();
        public string Id => Welcome.AssignedPlayerId;

        public Peer(int port, string name, string playerId = "", bool devMode = false, PlayMode mode = PlayMode.Independent) =>
            Link.Connect("127.0.0.1", port, new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = name,
                PlayerId = playerId,
                DevModeEnabled = devMode,
                RequestedMode = mode,
                SupportsRoomInfo = true
            });

        public void Send(IPacket packet) => Assert.True(Link.Send(packet));

        public async Task<T> Wait<T>(Func<T, bool>? where = null, int skip = 0) where T : class, IPacket
        {
            long end = Environment.TickCount64 + 5000;
            do
            {
                Link.DrainEvents(ev => { if (ev.PacketData is { } p) Inbox.Add(p); });
                var match = Inbox.OfType<T>().Where(p => where == null || where(p)).Skip(skip).FirstOrDefault();
                if (match != null) return match;
                await Task.Delay(10);
            } while (Environment.TickCount64 < end);
            throw new TimeoutException($"No matching {typeof(T).Name} (skip={skip})");
        }

        public async Task Fence(Peer target)
        {
            string marker = Guid.NewGuid().ToString("N");
            Send(new ChatSendPacket { Text = marker });
            await target.Wait<ChatBroadcastPacket>(p => p.Text == marker);
        }

        public void Dispose() => Link.Dispose();
    }

    private static RimSphereServerHost StartServer(bool blockDevMode = false, params string[] admins)
    {
        var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnableLanDiscovery = false,
            EnableMotionPreview = false,
            EnforceModPolicy = false,
            BlockDevMode = blockDevMode,
            AdminPlayerIds = new HashSet<string>(admins, StringComparer.OrdinalIgnoreCase)
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();
        return server;
    }

    [Fact]
    public async Task WelcomePacketServerBlockDevModeRoundTripsAndEnforcesNonAdminOnly()
    {
        var plainWelcome = new WelcomePacket { SupportsWorldPointer = true, SupportsTravel = true, ServerBlockDevMode = false };
        var plainBytes = PacketRegistry.SerializePayload(plainWelcome);
        var plainRound = Assert.IsType<WelcomePacket>(PacketRegistry.DeserializePayload(plainWelcome.Type, plainBytes));
        Assert.False(plainRound.ServerBlockDevMode);

        var lockedWelcome = new WelcomePacket { SupportsWorldPointer = true, SupportsTravel = true, ServerBlockDevMode = true };
        var lockedBytes = PacketRegistry.SerializePayload(lockedWelcome);
        var lockedRound = Assert.IsType<WelcomePacket>(PacketRegistry.DeserializePayload(lockedWelcome.Type, lockedBytes));
        Assert.True(lockedRound.ServerBlockDevMode);
        Assert.True(lockedRound.SupportsWorldPointer);
        Assert.True(lockedRound.SupportsTravel);

        await using var server = StartServer(blockDevMode: true, "steam_76561198000000001");

        // Regular player with dev mode enabled is rejected and creates no orphan DB row.
        using (var rejected = new Peer(server.BoundPort, "Cheater", "steam_76561198000000002", devMode: true))
        {
            var rej = await rejected.Wait<RejectPacket>();
            Assert.Equal(RejectReason.DevModeBlocked, rej.Reason);
        }
        Assert.Equal(PlayerRole.Player, server.Database.GetPlayerRole("steam_76561198000000002"));

        // Same player with dev mode disabled logs in cleanly and receives ServerBlockDevMode = true.
        using var regular = new Peer(server.BoundPort, "Regular", "steam_76561198000000002", devMode: false);
        var regWelcome = await regular.Wait<WelcomePacket>();
        Assert.True(regWelcome.ServerBlockDevMode);
        Assert.Equal(PlayerRole.Player, regWelcome.Role);

        // Configured Admin CAN log in with dev mode enabled.
        using var admin = new Peer(server.BoundPort, "Admin", "steam_76561198000000001", devMode: true);
        var adminWelcome = await admin.Wait<WelcomePacket>();
        Assert.Equal(PlayerRole.SuperAdmin, adminWelcome.Role);
        Assert.True(adminWelcome.ServerBlockDevMode);
    }

    [Fact]
    public async Task AdminSilentSpectateHidesViewerCountFromHostAndRejectsNonAdmin()
    {
        var subPlain = new ReplicaSubscribePacket { TargetSettlementKey = "base", RequestControl = false };
        var subPlainBytes = PacketRegistry.SerializePayload(subPlain);
        Assert.False(Assert.IsType<ReplicaSubscribePacket>(PacketRegistry.DeserializePayload(subPlain.Type, subPlainBytes)).SilentSpectate);

        subPlain.SilentSpectate = true;
        var subSilentBytes = PacketRegistry.SerializePayload(subPlain);
        Assert.Equal(subPlainBytes, subSilentBytes[..^1]);
        Assert.True(Assert.IsType<ReplicaSubscribePacket>(PacketRegistry.DeserializePayload(subPlain.Type, subSilentBytes)).SilentSpectate);

        var stPlain = new ReplicaStreamStatePacket { SettlementKey = "base", ViewerCount = 2, ShouldStream = true, PositionMode = ReplicaPositionMode.AdaptiveRoutes };
        var stPlainBytes = PacketRegistry.SerializePayload(stPlain);
        var stPlainRound = Assert.IsType<ReplicaStreamStatePacket>(PacketRegistry.DeserializePayload(stPlain.Type, stPlainBytes));
        Assert.Equal(0, stPlainRound.SilentViewerCount);
        Assert.Equal(ReplicaPositionMode.AdaptiveRoutes, stPlainRound.PositionMode);

        stPlain.SilentViewerCount = 1;
        var stSilentRound = Assert.IsType<ReplicaStreamStatePacket>(PacketRegistry.DeserializePayload(stPlain.Type, PacketRegistry.SerializePayload(stPlain)));
        Assert.Equal(1, stSilentRound.SilentViewerCount);
        Assert.Equal(ReplicaPositionMode.AdaptiveRoutes, stSilentRound.PositionMode);

        await using var server = StartServer(blockDevMode: false, "steam_admin");
        using var host = new Peer(server.BoundPort, "Host", "steam_host");
        using var regular = new Peer(server.BoundPort, "Regular", "steam_reg");
        using var admin = new Peer(server.BoundPort, "Admin", "steam_admin");
        await host.Wait<WelcomePacket>();
        await regular.Wait<WelcomePacket>();
        await admin.Wait<WelcomePacket>();

        host.Send(new SettlementRegisterPacket { SettlementKey = "base", SettlementName = "HostBase", TileId = 12, CoopOpen = false });
        await admin.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "base"));

        // Non-admin is denied silent inspection.
        regular.Send(new ReplicaSubscribePacket { TargetSettlementKey = "base", SilentSpectate = true });
        var denied = await regular.Wait<ServerNoticePacket>(p => p.Code == "PERM_DENIED");
        Assert.True(denied.IsWarning);

        // Even when hostile, Admin can silently inspect the base.
        admin.Send(new DiplomacyActionPacket { TargetPlayerId = host.Id, Action = DiplomacyActionKind.DeclareWar });
        await admin.Fence(host);

        admin.Send(new ReplicaSubscribePacket { TargetSettlementKey = "base", SilentSpectate = true });
        var streamStart = await host.Wait<ReplicaStreamStatePacket>(p => p.ShouldStream && p.RequestSnapshot);
        Assert.Equal(1, streamStart.ViewerCount);
        Assert.Equal(1, streamStart.SilentViewerCount);
        Assert.False(streamStart.IsHostileFoggedViewer);

        // Snapshot flows to Admin, and Admin's ActiveColonyKey never reveals the inspected base.
        host.Send(new ReplicaSnapshotChunkPacket { SettlementKey = "base", SnapshotId = 1, TotalChunks = 1, TargetViewerId = admin.Id, ChunkBytes = [1, 2, 3] });
        var gotSnap = await admin.Wait<ReplicaSnapshotChunkPacket>(p => p.SnapshotId == 1);
        Assert.False(gotSnap.IsHostileFoggedViewer);
        var plist = host.Inbox.OfType<PlayerListPacket>().Last();
        var adminRow = plist.Players.Single(p => p.PlayerId == admin.Id);
        Assert.NotEqual("base", adminRow.ActiveColonyKey);

        // Unsubscribing drops both counts back to 0.
        admin.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = "base" });
        var streamStop = await host.Wait<ReplicaStreamStatePacket>(p => !p.ShouldStream);
        Assert.Equal(0, streamStop.ViewerCount);
        Assert.Equal(0, streamStop.SilentViewerCount);
    }

    [Fact]
    public async Task HostSeamlessMapSwitchForwardsNewBroadcastSnapshotToLiveCoopGuest()
    {
        await using var server = StartServer();
        using var host = new Peer(server.BoundPort, "Host", "steam_host");
        using var guest = new Peer(server.BoundPort, "Guest", "steam_guest", mode: PlayMode.PureCoop);
        await host.Wait<WelcomePacket>();
        await guest.Wait<WelcomePacket>();

        host.Send(new SettlementRegisterPacket { SettlementKey = "base", SettlementName = "Home", TileId = 10, CoopOpen = true });
        await guest.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "base"));

        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        await host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == guest.Id);
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "base",
            RequesterPlayerId = guest.Id,
            Approved = true,
            GrantedPermissions = Rights.DefaultCoopMember
        });
        await guest.Wait<CoopJoinDecisionPacket>(p => p.Approved);

        host.Send(new ReplicaSnapshotChunkPacket { SettlementKey = "base", SnapshotId = 1, TotalChunks = 1, TargetViewerId = guest.Id, ChunkBytes = [1] });
        await guest.Wait<ReplicaSnapshotChunkPacket>(p => p.SnapshotId == 1);

        // Host switches to attack/new map and pushes a broadcast snapshot WITHOUT MapChanged.
        host.Send(new ReplicaSnapshotChunkPacket { SettlementKey = "base", SnapshotId = 2, TotalChunks = 1, TargetViewerId = "", ChunkBytes = [9, 8] });
        var swapped = await guest.Wait<ReplicaSnapshotChunkPacket>(p => p.SnapshotId == 2);
        Assert.Equal([9, 8], swapped.ChunkBytes);
        Assert.True(server.ReplicaRouter.HasViewer("base", guest.Id));
        Assert.DoesNotContain(guest.Inbox.OfType<ServerNoticePacket>(), n => n.Code == "HOST_MAP_CHANGED");
    }
}
