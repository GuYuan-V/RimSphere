using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed class Round29AntiSpamAndLaunchPermTests
{
    private sealed class Peer : IDisposable
    {
        public readonly RimSphereClientTransport Link = new();
        public readonly List<IPacket> Inbox = new();
        public WelcomePacket Welcome => Inbox.OfType<WelcomePacket>().Single();
        public string Id => Welcome.AssignedPlayerId;

        public Peer(int port, string name, WelcomePacket? old = null) =>
            Link.Connect("127.0.0.1", port, new HelloPacket
            {
                GameVersion = "1.7.5041",
                DisplayName = name,
                RequestedMode = PlayMode.PureCoop,
                PlayerId = old?.AssignedPlayerId ?? "",
                AuthToken = old?.IssuedAuthToken ?? ""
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

    private static RimSphereServerHost StartServer(int cooldownSeconds = 1)
    {
        var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1",
            Port = 0,
            DatabasePath = ":memory:",
            EnableLanDiscovery = false,
            EnableMotionPreview = false,
            EnforceModPolicy = false,
            CoopJoinRejectCooldownSeconds = cooldownSeconds
        }, _ => { }, sessionOnlySettlements: true);
        server.Start();
        return server;
    }

    [Fact]
    public async Task GravshipLaunchPermissionIsOptInAndToggleable()
    {
        await using var server = StartServer();
        using var host = new Peer(server.BoundPort, "Host");
        using var guest = new Peer(server.BoundPort, "Guest");
        await host.Wait<WelcomePacket>();
        await guest.Wait<WelcomePacket>();

        host.Send(new SettlementRegisterPacket { SettlementKey = "ship", SettlementName = "Gravship", TileId = 5, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "ship"));

        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "ship" });
        await host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == guest.Id);
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "ship",
            RequesterPlayerId = guest.Id,
            Approved = true,
            GrantedPermissions = Rights.DefaultCoopMember
        });
        var joinDec = await guest.Wait<CoopJoinDecisionPacket>(p => p.Approved);
        Assert.False(joinDec.GrantedPermissions.HasFlag(Rights.RequestGravshipLaunch));
        Assert.False(server.GetEffectivePermissions("ship", guest.Id).HasFlag(Rights.RequestGravshipLaunch));

        host.Send(new PermissionUpdatePacket
        {
            SettlementKey = "ship",
            TargetPlayerId = guest.Id,
            Permissions = Rights.DefaultCoopMember | Rights.RequestGravshipLaunch
        });
        var granted = await guest.Wait<PermissionUpdatePacket>(p => p.Permissions.HasFlag(Rights.RequestGravshipLaunch));
        Assert.True(granted.Permissions.HasFlag(Rights.RequestGravshipLaunch));
        Assert.True(server.GetEffectivePermissions("ship", guest.Id).HasFlag(Rights.RequestGravshipLaunch));

        host.Send(new PermissionUpdatePacket
        {
            SettlementKey = "ship",
            TargetPlayerId = guest.Id,
            Permissions = Rights.DefaultCoopMember
        });
        var revoked = await guest.Wait<PermissionUpdatePacket>(p => !p.Permissions.HasFlag(Rights.RequestGravshipLaunch));
        Assert.Equal(Rights.DefaultCoopMember, revoked.Permissions);
        Assert.False(server.GetEffectivePermissions("ship", guest.Id).HasFlag(Rights.RequestGravshipLaunch));
    }

    [Fact]
    public async Task CoopJoinAntiSpamEnforcesDuplicatePendingAndRejectCooldownWithoutBlockingValidRetries()
    {
        await using var server = StartServer(cooldownSeconds: 1);
        using var host = new Peer(server.BoundPort, "Host");
        using var guest = new Peer(server.BoundPort, "Guest");
        await host.Wait<WelcomePacket>();
        await guest.Wait<WelcomePacket>();

        // 1. Colony closed -> rejected without triggering cooldown once opened.
        host.Send(new SettlementRegisterPacket { SettlementKey = "base", SettlementName = "Base", TileId = 7, CoopOpen = false });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "base"));
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        var closedReply = await guest.Wait<CoopJoinDecisionPacket>(p => !p.Approved);
        Assert.Contains("未开放", closedReply.Reason);

        host.Send(new SettlementRegisterPacket { SettlementKey = "base", SettlementName = "Base", TileId = 7, CoopOpen = true });
        await guest.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "base" && s.CoopOpen));

        // 2. Immediately allowed after colony opens; duplicate pending request is suppressed.
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        await host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == guest.Id);
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        var dupReply = await guest.Wait<CoopJoinDecisionPacket>(p => p.Reason.Contains("请勿重复发送"));
        Assert.False(dupReply.Approved);
        await guest.Fence(host);
        Assert.Single(host.Inbox.OfType<CoopJoinRequestPacket>());

        // 3. Host rejects -> immediate retry hits cooldown (even across reconnect).
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "base",
            RequesterPlayerId = guest.Id,
            Approved = false,
            Reason = "暂时不收人"
        });
        await guest.Wait<CoopJoinDecisionPacket>(p => p.Reason == "暂时不收人");

        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        var cdReply1 = await guest.Wait<CoopJoinDecisionPacket>(p => p.Reason.Contains("冷却中"));
        Assert.False(cdReply1.Approved);

        var oldWelcome = guest.Welcome;
        using var reconnected = new Peer(server.BoundPort, "Guest", oldWelcome);
        await reconnected.Wait<WelcomePacket>();
        reconnected.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        var cdReply2 = await reconnected.Wait<CoopJoinDecisionPacket>(p => p.Reason.Contains("冷却中"));
        Assert.False(cdReply2.Approved);
        await reconnected.Fence(host);
        Assert.Single(host.Inbox.OfType<CoopJoinRequestPacket>());

        // 4. After cooldown expires -> request goes through and is approved.
        await Task.Delay(1150);
        reconnected.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        await host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == reconnected.Id, skip: 1);
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "base",
            RequesterPlayerId = reconnected.Id,
            Approved = true,
            GrantedPermissions = Rights.DefaultCoopMember
        });
        Assert.True((await reconnected.Wait<CoopJoinDecisionPacket>(p => p.Approved)).Approved);

        // 5. After HOST_MAP_CHANGED -> guest can re-apply immediately with no cooldown.
        host.Send(new SettlementRegisterPacket
        {
            SettlementKey = "base",
            SettlementName = "Base-Orbit",
            TileId = 7,
            CoopOpen = true,
            MapChanged = true
        });
        await reconnected.Wait<ServerNoticePacket>(p => p.Code == "HOST_MAP_CHANGED");
        reconnected.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        await host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == reconnected.Id, skip: 2);
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = "base",
            RequesterPlayerId = reconnected.Id,
            Approved = true,
            GrantedPermissions = Rights.DefaultCoopMember
        });
        Assert.True((await reconnected.Wait<CoopJoinDecisionPacket>(p => p.Approved, skip: 1)).Approved);
    }

    [Fact]
    public async Task HostRevokeMembershipKicksLiveGuestAppliesCooldownAndPreservesWireCompat()
    {
        // Legacy 8-bit wire-compat check (ext == 0 -> single trailing byte 1 for RevokeMembership)
        var legacyPkt = new PermissionUpdatePacket
        {
            SettlementKey = "base",
            TargetPlayerId = "p1",
            Permissions = Rights.View | Rights.ControlHostPawns | Rights.BuildAndPlan | Rights.ManageLogistics
        };
        byte[] legacyBaseBytes = PacketRegistry.SerializePayload(legacyPkt);
        var roundLegacyBase = Assert.IsType<PermissionUpdatePacket>(PacketRegistry.DeserializePayload(legacyPkt.Type, legacyBaseBytes));
        Assert.False(roundLegacyBase.RevokeMembership);

        legacyPkt.RevokeMembership = true;
        byte[] legacyRevokeBytes = PacketRegistry.SerializePayload(legacyPkt);
        Assert.Equal(legacyBaseBytes, legacyRevokeBytes[..^1]);
        Assert.Equal(1, legacyRevokeBytes[^1]);
        var roundLegacyRevoke = Assert.IsType<PermissionUpdatePacket>(PacketRegistry.DeserializePayload(legacyPkt.Type, legacyRevokeBytes));
        Assert.True(roundLegacyRevoke.RevokeMembership);

        // Granular DefaultCoopMember round-trip check
        var basePkt = new PermissionUpdatePacket
        {
            SettlementKey = "base",
            TargetPlayerId = "p1",
            Permissions = Rights.DefaultCoopMember
        };
        byte[] baseBytes = PacketRegistry.SerializePayload(basePkt);
        var roundBase = Assert.IsType<PermissionUpdatePacket>(PacketRegistry.DeserializePayload(basePkt.Type, baseBytes));
        Assert.False(roundBase.RevokeMembership);
        Assert.Equal(Rights.DefaultCoopMember, roundBase.Permissions);

        basePkt.RevokeMembership = true;
        byte[] revokeBytes = PacketRegistry.SerializePayload(basePkt);
        var roundRevoke = Assert.IsType<PermissionUpdatePacket>(PacketRegistry.DeserializePayload(basePkt.Type, revokeBytes));
        Assert.True(roundRevoke.RevokeMembership);
        Assert.Equal(Rights.DefaultCoopMember, roundRevoke.Permissions);

        await using var server = StartServer(cooldownSeconds: 30);
        using var host = new Peer(server.BoundPort, "Host");
        using var guest = new Peer(server.BoundPort, "Guest");
        await host.Wait<WelcomePacket>();
        await guest.Wait<WelcomePacket>();

        host.Send(new SettlementRegisterPacket { SettlementKey = "base", SettlementName = "Base", TileId = 7, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == "base"));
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
        Assert.True(server.ReplicaRouter.HasViewer("base", guest.Id));

        host.Send(new PermissionUpdatePacket
        {
            SettlementKey = "base",
            TargetPlayerId = guest.Id,
            RevokeMembership = true
        });
        var kicked = await guest.Wait<ServerNoticePacket>(p => p.Code == "COOP_KICKED");
        Assert.True(kicked.IsWarning);
        Assert.False(server.ReplicaRouter.HasViewer("base", guest.Id));
        Assert.Equal(Rights.None, server.GetEffectivePermissions("base", guest.Id));

        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "base" });
        var cdReply = await guest.Wait<CoopJoinDecisionPacket>(p => p.Reason.Contains("冷却中"));
        Assert.False(cdReply.Approved);
    }
}
