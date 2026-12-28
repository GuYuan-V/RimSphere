using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    private const string Home = "base-alpha";

    private sealed class Peer : IDisposable
    {
        public readonly RimSphereClientTransport Link = new();
        public readonly List<IPacket> Inbox = new();
        public string Id => Inbox.OfType<WelcomePacket>().Single().AssignedPlayerId;
        public Peer(int port, HelloPacket hello) => Link.Connect("127.0.0.1", port, hello);
        public Peer(int port, string name, params ModDescriptor[] mods) : this(port, name, false, mods) { }
        public Peer(int port, string name, bool motion, params ModDescriptor[] mods) => Link.Connect("127.0.0.1", port,
            new HelloPacket { GameVersion = "1.7.5041", DisplayName = name, RequestedMode = PlayMode.PureCoop,
                SupportsMotionPreview = motion, ActiveMods = [.. mods] });
        public Peer(int port, WelcomePacket prior) => Link.Connect("127.0.0.1", port,
            new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Returning", RequestedMode = PlayMode.PureCoop,
                PlayerId = prior.AssignedPlayerId, AuthToken = prior.IssuedAuthToken });
        public void Send(IPacket packet) => Assert.True(Link.Send(packet));
        public void Drain() => Link.DrainEvents(ev =>
        {
            if (ev.PacketData is { } packet) Inbox.Add(packet);
        });
        public async Task<T> Wait<T>(Func<T, bool>? where = null) where T : class, IPacket
        {
            long end = Environment.TickCount64 + 5000;
            do
            {
                Drain();
                var packet = Inbox.OfType<T>().FirstOrDefault(p => where == null || where(p));
                if (packet != null) return packet;
                await Task.Delay(10);
            } while (Environment.TickCount64 < end);
            throw new TimeoutException("No matching " + typeof(T).Name);
        }
        public void Dispose() => Link.Dispose();
    }

    private static async Task Join(Peer host, Peer guest, ColonyPermissionFlags perms)
    {
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = Home });
        await host.Wait<CoopJoinRequestPacket>(p => p.RequesterPlayerId == guest.Id);
        host.Send(new CoopJoinDecisionPacket
        {
            TargetSettlementKey = Home, RequesterPlayerId = guest.Id, Approved = true, GrantedPermissions = perms
        });
        await guest.Wait<CoopJoinDecisionPacket>(p => p.Approved);
    }

    private static async Task Flush(Peer source, Peer target)
    {
        string marker = Guid.NewGuid().ToString();
        source.Send(new ChatSendPacket { Text = marker });
        await target.Wait<ChatBroadcastPacket>(p => p.Text == marker);
    }

    [Fact]
    public async Task StoppingServerDrainsActiveMembersBeforeReleasingStorage()
    {
        var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnableLanDiscovery = false, EnableMotionPreview = false
        }, _ => { });
        server.Start();
        using var host = new Peer(server.BoundPort, "Owner");
        using var guest = new Peer(server.BoundPort, "Member");
        try
        {
            await host.Wait<WelcomePacket>();
            await guest.Wait<WelcomePacket>();
            host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Alpha", TileId = 10, CoopOpen = true });
            await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));
            await Join(host, guest, Rights.DefaultCoopMember);
            guest.Send(new ChatSendPacket { Text = "last message" });
            host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Alpha", TileId = 10 });
        }
        finally
        {
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Empty(server.GetOnlinePlayersSnapshot());
        Assert.False(server.ReplicaRouter.HasViewer(Home, guest.Id));
    }

    [Fact]
    public async Task WorldPointersCrossColoniesOnlyForOptedInPeersAndClearAfterBurstOrDisconnect()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnableLanDiscovery = false, EnableMotionPreview = false
        }, _ => { });
        server.Start();
        Peer Modern(string name) => new(server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = name, SupportsRoomInfo = true
        });
        using var first = Modern("First");
        using var second = Modern("Second");
        using var roomOnly = Modern("RoomOnly");
        using var legacy = new Peer(server.BoundPort, "Legacy");
        foreach (var peer in new[] { first, second, roomOnly })
            Assert.True((await peer.Wait<WelcomePacket>()).SupportsWorldPointer);
        Assert.False((await legacy.Wait<WelcomePacket>()).SupportsWorldPointer);
        first.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Alpha", TileId = 10 });
        second.Send(new SettlementRegisterPacket { SettlementKey = "beta", SettlementName = "Beta", TileId = 11 });
        await first.Wait<SettlementListPacket>(p => p.Settlements.Count == 2);
        first.Send(new WorldPointerPacket { TileId = -1 });
        second.Send(new WorldPointerPacket { TileId = -1 });
        await Flush(second, first);

        legacy.Send(new WorldPointerPacket { TileId = 10 });
        await Flush(legacy, second);
        first.Send(new WorldPointerPacket { TileId = -2 });
        first.Send(new WorldPointerPacket { TileId = int.MaxValue });
        first.Send(new WorldPointerPacket { TileId = 20, LayerId = -1 });
        first.Send(new WorldPointerPacket { TileId = 20, LayerId = int.MaxValue });
        await Flush(first, second);
        Assert.Empty(second.Inbox.OfType<WorldPointerPacket>());

        for (int i = 0; i < 50; i++)
            first.Send(new WorldPointerPacket { SenderId = "forged", TileId = 100 + i, LayerId = 2 });
        first.Send(new WorldPointerPacket { TileId = -1 });
        first.Send(new WorldPointerPacket { TileId = -1 });
        await Flush(first, second);
        var moves = second.Inbox.OfType<WorldPointerPacket>().ToList();
        Assert.InRange(moves.Count, 2, 50);
        Assert.Equal((100, 2), (moves[0].TileId, moves[0].LayerId));
        Assert.Equal(-1, moves[^1].TileId);
        Assert.Single(moves, p => p.TileId == -1);
        Assert.All(moves, p => Assert.Equal(first.Id, p.SenderId));
        foreach (var peer in new[] { legacy, roomOnly, first })
        {
            await Flush(first, peer);
            Assert.Empty(peer.Inbox.OfType<WorldPointerPacket>());
        }

        second.Send(new WorldPointerPacket { TileId = 0 });
        Assert.Equal(second.Id, (await first.Wait<WorldPointerPacket>(p => p.TileId == 0)).SenderId);
        Assert.True(server.KickPlayer(second.Id, "end test"));
        Assert.Equal(second.Id, (await first.Wait<WorldPointerPacket>(p => p.TileId == -1)).SenderId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyCurrentOwnerMayGrantDeveloperToolsToALiveMember(bool blocked)
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", BlockDevMode = blocked,
            EnableLanDiscovery = false, EnableMotionPreview = false
        }, _ => { });
        server.Start();
        using var host = new Peer(server.BoundPort, "Owner");
        // A fresh database promotes the first authenticated peer. Establish the owner before racing other connections.
        Assert.Equal(PlayerRole.SuperAdmin, (await host.Wait<WelcomePacket>()).Role);
        using var guest = new Peer(server.BoundPort, "Guest");
        using var other = new Peer(server.BoundPort, "Other");
        Assert.Equal(PlayerRole.Player, (await guest.Wait<WelcomePacket>()).Role);
        Assert.Equal(PlayerRole.Player, (await other.Wait<WelcomePacket>()).Role);
        host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Alpha", TileId = 10, CoopOpen = true });
        other.Send(new SettlementRegisterPacket { SettlementKey = "beta", SettlementName = "Beta", TileId = 11, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Count == 2);

        PermissionUpdatePacket Grant(string key, string id) => new()
        {
            SettlementKey = key, TargetPlayerId = id, Permissions = Rights.DeveloperTools | Rights.BuildAndPlan | Rights.RequestGravshipLaunch
        };
        Rights Current() => server.GetEffectivePermissions(Home, guest.Id);

        // Direct grants and unsolicited approvals cannot create membership.
        host.Send(Grant(Home, guest.Id));
        host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = Home, RequesterPlayerId = guest.Id,
            Approved = true, GrantedPermissions = Rights.DefaultCoopMember });
        await Flush(host, guest);
        Assert.Equal(Rights.None, Current());
        Assert.Empty(guest.Inbox.OfType<PermissionUpdatePacket>());
        Assert.Empty(guest.Inbox.OfType<CoopJoinDecisionPacket>());

        Assert.False(Rights.DefaultCoopMember.HasFlag(Rights.DeveloperTools));
        Assert.False(Rights.DefaultCoopMember.HasFlag(Rights.RequestGravshipLaunch));
        await Join(host, guest, Rights.ControlHostPawns | Rights.DeveloperTools | Rights.RequestGravshipLaunch);
        var initial = await host.Wait<PermissionUpdatePacket>(p => p.TargetPlayerId == guest.Id);
        Assert.Equal(Home, initial.SettlementKey);
        Assert.Equal(Rights.View | Rights.ControlHostPawns | Rights.RequestGravshipLaunch, initial.Permissions);
        Assert.Equal(initial.Permissions, (await guest.Wait<CoopJoinDecisionPacket>()).GrantedPermissions);

        // Neither the member, an unrelated owner nor a wildcard may change this grant.
        guest.Send(Grant(Home, guest.Id));
        await Flush(guest, host);
        other.Send(Grant("beta", guest.Id));
        other.Send(Grant(Home, guest.Id));
        await Flush(other, guest);
        host.Send(Grant(Home, "*"));
        host.Send(Grant(Home, ""));
        await Flush(host, guest);
        Assert.Equal(initial.Permissions, Current());
        Assert.Empty(guest.Inbox.OfType<PermissionUpdatePacket>());

        host.Send(Grant(Home, guest.Id));
        var expected = Rights.View | Rights.BuildAndPlan | Rights.RequestGravshipLaunch | (blocked ? Rights.None : Rights.DeveloperTools);
        var effective = await guest.Wait<PermissionUpdatePacket>();
        Assert.Equal(guest.Id, effective.TargetPlayerId);
        Assert.Equal(Home, effective.SettlementKey);
        Assert.Equal(expected, effective.Permissions);
        Assert.Equal(expected, (await host.Wait<PermissionUpdatePacket>(p => p.Permissions != initial.Permissions)).Permissions);
        Assert.Equal(expected, Current());

        // Replacing the transport must not restore either the membership or a targeted grant.
        using var back = new Peer(server.BoundPort, await guest.Wait<WelcomePacket>());
        Assert.Equal(guest.Id, (await back.Wait<WelcomePacket>()).AssignedPlayerId);
        host.Send(Grant(Home, back.Id));
        await Flush(host, back);
        Assert.Equal(Rights.None, Current());
        Assert.Empty(back.Inbox.OfType<PermissionUpdatePacket>());
        host.Inbox.RemoveAll(p => p is CoopJoinRequestPacket);
        await Join(host, back, Rights.View);
        Assert.Equal(Rights.View, Current());
        host.Send(new SettlementRegisterPacket { SettlementKey = "new", SettlementName = "New", TileId = 12, CoopOpen = true });
        host.Send(Grant(Home, back.Id));
        await Flush(host, back);
        Assert.Equal(Rights.None, Current());
        Assert.Equal(Rights.None, server.GetEffectivePermissions("new", back.Id));
        Assert.Empty(back.Inbox.OfType<PermissionUpdatePacket>());
    }

    [Fact]
    public async Task OnlyApprovedViewerOfCurrentSnapshotGetsMotionAndTcpRetainsTheStop()
    {
        using var free = ReplicaDatagramTests.SharedPort(false);
        int port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = port, DatabasePath = ":memory:", EnableLanDiscovery = false, EnforceModPolicy = false
        }, _ => { });
        server.Start();
        using var host = new Peer(server.BoundPort, "Owner");
        using var viewer = new Peer(server.BoundPort, "Guest", true);
        using var visitor = new Peer(server.BoundPort, "Visitor", true);
        using var legacy = new Peer(server.BoundPort, "Legacy");
        foreach (var p in new[] { host, viewer, visitor, legacy }) await p.Wait<WelcomePacket>();
        host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Alpha", TileId = 10, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));
        await Join(host, viewer, ColonyPermissionFlags.DefaultCoopMember);
        await Join(host, legacy, ColonyPermissionFlags.DefaultCoopMember);
        visitor.Send(new ReplicaSubscribePacket { TargetSettlementKey = Home });
        await host.Wait<ReplicaStreamStatePacket>(p => p.ViewerCount == 3);
        foreach (var p in new[] { viewer, visitor, legacy })
        {
            host.Send(new ReplicaSnapshotChunkPacket { SettlementKey = Home, SnapshotId = 21, TotalChunks = 1, TargetViewerId = p.Id });
            await p.Wait<ReplicaSnapshotChunkPacket>();
        }
        using var timeout = new CancellationTokenSource(5500);
        while (!viewer.Link.MotionAvailable || !visitor.Link.MotionAvailable) await Task.Delay(20, timeout.Token);
        for (uint i = 1; i <= 8; i++)
            host.Send(new ReplicaDeltaBatchPacket
            {
                SettlementKey = Home, Sequence = i, HostFrameMs = 5000 + 50 * i, HostTimeSpeed = 1,
                PawnDeltas = [new() { ThingId = 123, X = i, Z = 3, Flags = (byte)(i == 8 ? 0 : 8) }]
            });
        foreach (var p in new[] { viewer, visitor, legacy }) await p.Wait<ReplicaDeltaBatchPacket>(d => d.Sequence == 8);
        var seen = new List<ReplicaMotionPreview>();
        while (seen.All(p => p.HostMs != 5400))
        {
            viewer.Link.DrainPreviews(seen.Add);
            await Task.Delay(5, timeout.Token);
        }
        Assert.All(seen, p => Assert.True(p.Matches(Home, 21)));
        Assert.Equal(8, seen.Last().Points.Single().X);
        visitor.Link.DrainPreviews(_ => Assert.Fail("Simple visitor received a movement preview"));
        Assert.Equal(8, legacy.Inbox.OfType<ReplicaDeltaBatchPacket>().Count());
        Assert.Equal(8, visitor.Inbox.OfType<ReplicaDeltaBatchPacket>().Count());
        Assert.Equal(new uint[] { 1, 5, 8 }, viewer.Inbox.OfType<ReplicaDeltaBatchPacket>().Select(d => d.Sequence));
        Assert.Equal(0, viewer.Inbox.OfType<ReplicaDeltaBatchPacket>().Last().PawnDeltas.Single().Flags);
    }

    [Fact]
    public async Task DifferentContentEvenWithSameWorkshopNameGetsActionableReply()
    {
        var required = new ModDescriptor { PackageId = "CETeam.CombatExtended", Name = "Combat Extended", ContentId = "AAA" };
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            ServerName = "Compat", BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            RequiredMods = [required], EnforceModPolicy = true,
            ModPolicy = new ModPolicyConfig
            {
                ClientOptionalAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "rimsphere.multiplayer",
                    "jaxe.rimhud"
                }
            }
        }, _ => { });
        server.Start();
        using var ok = new Peer(server.BoundPort, "Same", required, new ModDescriptor { PackageId = "jaxe.rimhud" });
        Assert.Equal("AAA", Assert.Single((await ok.Wait<WelcomePacket>()).ServerRequiredMods).ContentId);
        using var other = new Peer(server.BoundPort, "Different", new ModDescriptor { PackageId = required.PackageId, ContentId = "BBB" });
        var rejection = await other.Wait<RejectPacket>();
        Assert.Equal(RejectReason.ModMismatch, rejection.Reason);
        Assert.Equal("AAA", Assert.Single(rejection.ServerRequiredMods).ContentId);
    }

    [Fact]
    public async Task SelectionAndZoneChangesAreScopedToApprovedMembersAndClearOnLeave()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            ServerName = "Local test", BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", EnforceModPolicy = false
        }, _ => { });
        server.Start();
        using var host = new Peer(server.BoundPort, "Colony");
        using var guest = new Peer(server.BoundPort, "Builder");
        using var observer = new Peer(server.BoundPort, "Reader");
        using var other = new Peer(server.BoundPort, "Visitor");
        foreach (var peer in new[] { host, guest, observer, other }) await peer.Wait<WelcomePacket>();
        host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Alpha", TileId = 10, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));
        await Join(host, guest, ColonyPermissionFlags.DefaultCoopMember);
        await Join(host, observer, ColonyPermissionFlags.View);
        other.Send(new ReplicaSubscribePacket { TargetSettlementKey = Home });
        await host.Wait<ReplicaStreamStatePacket>(p => p.ViewerCount == 3);

        var selection = new CoopSelectionPacket { SettlementKey = Home, SenderId = "fake", SenderName = "fake" };
        selection.Targets.Add(new(SelectionKind.Thing, 480, 61, 28));
        selection.Targets.Add(new(SelectionKind.Zone, 0, 115, 99));
        selection.Targets.Add(new(SelectionKind.Plan, 0, 41, 40));
        other.Send(selection);
        guest.Send(selection);
        var received = await host.Wait<CoopSelectionPacket>();
        Assert.Equal("Builder", received.SenderName);
        Assert.Equal(guest.Id, received.SenderId);
        Assert.Equal(selection.Targets, received.Targets);
        Assert.Equal(guest.Id, (await observer.Wait<CoopSelectionPacket>()).SenderId);
        host.Send(selection);
        Assert.Equal(host.Id, (await guest.Wait<CoopSelectionPacket>()).SenderId);

        var changes = new RemoteCommandPacket
        {
            SettlementKey = Home, RequestId = "crop", Kind = RemoteCommandKind.EditZone,
            ZoneEdit = new() { ZoneId = 71, Plant = "Plant_Rice", AllowCut = true, AllowSow = false }
        };
        observer.Send(changes);
        Assert.False((await observer.Wait<RemoteReplyPacket>(r => r.RequestId == "crop")).Success);
        guest.Send(changes);
        var crop = await host.Wait<RemoteCommandPacket>(p => p.RequestId == "crop");
        Assert.Equal(guest.Id, crop.SenderPlayerId);
        Assert.Equal("Plant_Rice", crop.ZoneEdit!.Plant);
        Assert.False(crop.ZoneEdit.AllowSow);
        Assert.True(crop.ZoneEdit.AllowCut);
        changes.RequestId = "store";
        changes.ZoneEdit = new() { ZoneId = 13, Priority = 5, Allow = ["Steel"], Disallow = ["WoodLog"],
            DisallowSpecial = ["AllowRotten"], HitPoints = new(0.5f, 1f), Quality = new(1, 5) };
        guest.Send(changes);
        var store = (await host.Wait<RemoteCommandPacket>(p => p.RequestId == "store")).ZoneEdit!;
        Assert.Equal("Steel", Assert.Single(store.Allow));
        Assert.Equal("WoodLog", Assert.Single(store.Disallow));
        Assert.Equal("AllowRotten", Assert.Single(store.DisallowSpecial));
        Assert.Equal((byte)5, store.Priority);
        Assert.Equal(changes.ZoneEdit.HitPoints, store.HitPoints);
        Assert.Equal(changes.ZoneEdit.Quality, store.Quality);
        var forbid = new RemoteCommandPacket
        {
            SettlementKey = Home, RequestId = "forbid", Kind = RemoteCommandKind.ToggleForbid,
            ClickedThingIds = [26, 28], BoolFlag = true
        };
        observer.Send(forbid);
        Assert.False((await observer.Wait<RemoteReplyPacket>(r => r.RequestId == "forbid")).Success);
        guest.Send(forbid);
        var receivedForbid = await host.Wait<RemoteCommandPacket>(p => p.RequestId == "forbid");
        Assert.Equal(guest.Id, receivedForbid.SenderPlayerId);
        Assert.True(receivedForbid.BoolFlag);
        Assert.Equal(forbid.ClickedThingIds, receivedForbid.ClickedThingIds);
        forbid.RequestId = "allow";
        forbid.BoolFlag = false;
        guest.Send(forbid);
        Assert.False((await host.Wait<RemoteCommandPacket>(p => p.RequestId == "allow")).BoolFlag);
        var filter = new ReplicaStorageFilter(["Steel"], ["AllowRotten"], new(0.5f, 1f), new(1, 5));
        var layer = new ReplicaZones.Layer(32, 32, [], [], [],
            [new(13, "仓库", 0, false, false, "", false, false, 5, [41, 42], filter),
             new(71, "稻田", 0, false, true, "Plant_Rice", false, true, 0, [51, 52])]);
        var status = new ReplicaColonyStatus { Zones = ReplicaZones.Pack(layer), Sleep = new(),
            Items = ReplicaItems.Pack(1, 1, [new(26, "Steel", "", 10, 4, 0, 75, 95, 0)]), FogMask = new byte[128] };
        status.FogMask[127] = 128;
        status.Sleep.Beds.Add(new(7, 0, false, [new(42, "Sleeper")]));
        status.Sleep.Sleepers.Add(new(42, 7, 0, 1, 1, true, false));
        status.Colonists.Add(new(42, 80, 50, 70, ReplicaActivity.Sleeping, "睡眠",
            new ReplicaBadges(ReplicaBadgeFlags.Inspired, "RoleLeader", "Sun", "", 0xeebbaa)));
        host.Send(new ReplicaDeltaBatchPacket { SettlementKey = Home, HostTimeSpeed = 0, ColonyStatus = status });
        foreach (var peer in new[] { guest, observer })
        {
            var state = (await peer.Wait<ReplicaDeltaBatchPacket>()).ColonyStatus!;
            var zones = state.Zones!.Unpack().Zones;
            Assert.Equal(status.Colonists, state.Colonists);
            Assert.Equal(status.FogMask, state.FogMask);
            Assert.Equal(42, Assert.Single(Assert.Single(state.Sleep!.Beds).Owners).PawnId);
            Assert.Equal(status.Sleep.Sleepers, state.Sleep.Sleepers);
            Assert.Equal(75, Assert.Single(state.Items!.Unpack()).Count);
            Assert.Equal("Steel", Assert.Single(zones[0].Filter!.Allowed));
            Assert.Equal("Plant_Rice", zones[1].Plant);
        }
        guest.Send(new CoopSelectionPacket { SettlementKey = Home });
        await host.Wait<CoopSelectionPacket>(p => p.SenderId == guest.Id && p.Targets.Count == 0);
        guest.Send(selection);
        guest.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = Home });
        changes.RequestId = "after-leave";
        guest.Send(changes);
        Assert.False((await guest.Wait<RemoteReplyPacket>(r => r.RequestId == "after-leave")).Success);
        forbid.RequestId = "forbid-after-leave";
        guest.Send(forbid);
        Assert.False((await guest.Wait<RemoteReplyPacket>(r => r.RequestId == "forbid-after-leave")).Success);
        guest.Send(selection);
        guest.Send(new ChatSendPacket { ChatChannel = ChatChannel.Private, Text = "missing recipient" });
        guest.Send(new ChatSendPacket { ChatChannel = ChatChannel.Alliance, Text = "allied only" });
        guest.Send(new ChatSendPacket { ChatChannel = ChatChannel.Private, TargetPlayerId = host.Id, Text = "direct" });
        guest.Send(new ChatSendPacket { Text = "public" });
        foreach (var peer in new[] { host, observer, other }) await peer.Wait<ChatBroadcastPacket>(m => m.Text == "public");
        Assert.Equal(["direct", "public"], host.Inbox.OfType<ChatBroadcastPacket>().Select(p => p.Text));
        Assert.Single(other.Inbox.OfType<ChatBroadcastPacket>());
        Assert.Single(observer.Inbox.OfType<ChatBroadcastPacket>());
        Assert.Empty(other.Inbox.OfType<CoopSelectionPacket>());
        Assert.Equal([3, 0, 3, 0], host.Inbox.OfType<CoopSelectionPacket>().Select(p => p.Targets.Count));
    }

    [Fact]
    public async Task ColonyActionsRequireTheRightActiveRoleAndReturnStateEvenWhenPaused()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            ServerName = "Actions", BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", EnforceModPolicy = false
        }, _ => { });
        server.Start();
        using var host = new Peer(server.BoundPort, "Owner");
        using var guest = new Peer(server.BoundPort, "Manager");
        using var observer = new Peer(server.BoundPort, "Observer");
        using var logistics = new Peer(server.BoundPort, "Logistics");
        using var builder = new Peer(server.BoundPort, "Builder");
        using var controller = new Peer(server.BoundPort, "Controller");
        foreach (var peer in new[] { host, guest, observer, logistics, builder, controller }) await peer.Wait<WelcomePacket>();
        host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Fields", TileId = 11, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));
        await Join(host, guest, ColonyPermissionFlags.DefaultCoopMember);
        await Join(host, observer, ColonyPermissionFlags.View);
        await Join(host, logistics, ColonyPermissionFlags.View | ColonyPermissionFlags.ManageLogistics);
        await Join(host, builder, Rights.BuildAndPlan);
        await Join(host, controller, Rights.ControlHostPawns);
        int request = 0;
        async Task TryCommand(Peer peer, RemoteCommandPacket packet, bool accepted)
        {
            string id = $"action-{++request}";
            packet.SettlementKey = Home;
            packet.RequestId = id;
            packet.SenderPlayerId = "wrong";
            packet.MayControlHostPawns = peer != guest;
            peer.Send(packet);
            if (!accepted)
            {
                var denial = await peer.Wait<RemoteReplyPacket>(p => p.RequestId == id);
                Assert.False(denial.Success);
                return;
            }
            var command = await host.Wait<RemoteCommandPacket>(p => p.RequestId == id);
            Assert.Equal(peer.Id, command.SenderPlayerId);
            Assert.Equal(peer == guest || peer == controller, command.MayControlHostPawns);
            Assert.Equal(packet.ClickedThingIds, command.ClickedThingIds);
            Assert.Equal(packet.PawnIds, command.PawnIds);
            Assert.Equal(packet.IntValue, command.IntValue);
            Assert.Equal(packet.BoolFlag, command.BoolFlag);
            Assert.Equal(packet.ZoneEdit?.PawnId, command.ZoneEdit?.PawnId);
            Assert.Equal(packet.Kind, command.Kind);
            Assert.Equal(packet.PawnEdit?.Action, command.PawnEdit?.Action);
            Assert.Equal(packet.ZoneEdit?.Cells, command.ZoneEdit?.Cells);
            Assert.Equal(packet.BillEdit?.BaseRevision, command.BillEdit?.BaseRevision);
        }
        var bill = new RemoteCommandPacket { Kind = RemoteCommandKind.EditBill,
            BillEdit = new() { ThingId = 17, BaseRevision = 45, Data = [0] } };
        var medical = new RemoteCommandPacket { Kind = RemoteCommandKind.EditPawn, PawnIds = [91],
            PawnEdit = new() { Action = ReplicaPawnAction.SetCare, Value = 2 } };
        var bed = new RemoteCommandPacket { Kind = RemoteCommandKind.EditBed, Label = "Assign", PawnIds = [91], ClickedThingIds = [55] };
        var growing = new RemoteCommandPacket { Kind = RemoteCommandKind.EditZone,
            ZoneEdit = new() { Action = ZoneAction.CreateGrowing, Cells = [1,2,3] } };
        var trough = new RemoteCommandPacket { Kind = RemoteCommandKind.EditGrower, Label = "Crop",
            DefName = "Plant_Rice", ClickedThingIds = [21] };
        var area = new RemoteCommandPacket { Kind = RemoteCommandKind.EditZone, PawnIds = [91],
            ZoneEdit = new() { Action = ZoneAction.AssignPawn, ZoneId = 1, PawnId = 91 } };
        var order = new RemoteCommandPacket { Kind = RemoteCommandKind.DesignateOrder, DefName = "HarvestPlant" };
        var turret = new RemoteCommandPacket { Kind = RemoteCommandKind.EditTurret, Label = "target",
            DefName = "Turret", ClickedThingIds = [41, 42] };
        var toggle = new RemoteCommandPacket { Kind = RemoteCommandKind.EditComponent, Label = "toggle:1:refill",
            DefName = "Tank", ClickedThingIds = [51], BoolFlag = true };
        var query = new RemoteCommandPacket { Kind = RemoteCommandKind.QueryComponents, DefName = "Tank", ClickedThingIds = [51] };
        RemoteCommandPacket[] actions = [bill, medical, bed, growing, trough, area, order, turret, toggle];
        foreach (var command in actions)
        {
            await TryCommand(observer, command, false);
            await TryCommand(guest, command, true);
        }
        await TryCommand(logistics, growing, false);
        await TryCommand(logistics, medical, false);
        await TryCommand(logistics, bed, false);
        await TryCommand(logistics, bill, true);
        await TryCommand(logistics, area, false);
        await TryCommand(logistics, turret, false);
        await TryCommand(logistics, toggle, false);
        var work = new RemoteCommandPacket { Kind = RemoteCommandKind.SetWorkPriority, PawnIds = [91], DefName = "Mining" };
        var forbid = new RemoteCommandPacket { Kind = RemoteCommandKind.ToggleForbid, ClickedThingIds = [10] };
        var settings = new RemoteCommandPacket { Kind = RemoteCommandKind.EditZone,
            ZoneEdit = new() { ZoneId = 4, Action = ZoneAction.Settings, AllowSow = true } };
        var research = new RemoteCommandPacket { Kind = RemoteCommandKind.SetResearchProject, DefName = "Electricity" };
        var reload = new RemoteCommandPacket { Kind = RemoteCommandKind.EditTurret, Label = "reload", ClickedThingIds = [41] };
        foreach (var command in new[] { work, forbid, settings, bill, trough })
        {
            await TryCommand(controller, command, false);
            await TryCommand(builder, command, false);
            await TryCommand(logistics, command, true);
        }
        foreach (var command in new[] { research, growing, order, turret, toggle })
        {
            await TryCommand(controller, command, false);
            await TryCommand(builder, command, true);
            await TryCommand(logistics, command, false);
        }
        await TryCommand(builder, reload, false);
        await TryCommand(controller, reload, false);
        await TryCommand(guest, reload, true);
        await TryCommand(controller, medical, true);
        await TryCommand(controller, area, true);
        await TryCommand(controller, bed, false);
        await TryCommand(observer, query, true);
        await TryCommand(guest, new() { Kind = RemoteCommandKind.EditComponent, DefName = "Tank", ClickedThingIds = [51, 52] }, false);
        await TryCommand(guest, new() { Kind = RemoteCommandKind.EditTurret, ClickedThingIds = [41, 42, 43] }, false);
        observer.Send(new RemoteReplyPacket { SettlementKey = Home, TargetPlayerId = guest.Id,
            RequestId = "component-trust", ComponentText = "untrusted" });
        await TryCommand(observer, query, true);
        host.Send(new RemoteReplyPacket { SettlementKey = Home, TargetPlayerId = guest.Id, RequestId = "component-trust",
            ComponentText = "储量 65 / 100", Success = true });
        Assert.Equal("储量 65 / 100", (await guest.Wait<RemoteReplyPacket>(r => r.RequestId == "component-trust")).ComponentText);
        area.PawnIds = [92];
        await TryCommand(guest, area, false);
        area.PawnIds = [91];
        var options = new RemoteReplyPacket { SettlementKey = Home, TargetPlayerId = guest.Id, Success = true,
            RequestId = "equip", MenuOptions = [new() { Label = "装备", TargetId = 322 }, new() { Label = "装备", TargetId = 323 }] };
        host.Send(options);
        var menu = await guest.Wait<RemoteReplyPacket>(p => p.RequestId == "equip");
        Assert.Equal([322, 323], menu.MenuOptions.Select(o => o.TargetId));
        await TryCommand(guest, new RemoteCommandPacket { Kind = RemoteCommandKind.FloatMenuInvoke, PawnIds = [91],
            ClickedThingIds = [menu.MenuOptions[1].TargetId], Label = menu.MenuOptions[1].Label }, true);
        var groupClick = new RemoteCommandPacket { Kind = RemoteCommandKind.FloatMenuQuery,
            PawnIds = [93, 91, 92], ClickX = 14.5f, ClickZ = 29.5f, IntValue = 1, BoolFlag = true };
        await TryCommand(observer, groupClick, false);
        await TryCommand(logistics, groupClick, false);
        await TryCommand(guest, groupClick, true);
        var gizmos = new RemoteCommandPacket { Kind = RemoteCommandKind.QueryGizmos, PawnIds = [91] };
        await TryCommand(controller, groupClick, true);
        await TryCommand(controller, gizmos, true);
        host.Send(new PermissionUpdatePacket { SettlementKey = Home, TargetPlayerId = controller.Id, Permissions = Rights.None });
        Assert.Equal(Rights.View, (await controller.Wait<PermissionUpdatePacket>()).Permissions);
        // Older menus cannot be invoked after a downgrade, even with a forged sender and control flag.
        foreach (var kind in new[] { RemoteCommandKind.FloatMenuQuery, RemoteCommandKind.FloatMenuInvoke,
                     RemoteCommandKind.QueryGizmos, RemoteCommandKind.TriggerGizmo, RemoteCommandKind.DraftToggle,
                     RemoteCommandKind.FireAtWillToggle, RemoteCommandKind.GotoCell })
            await TryCommand(controller, new() { Kind = kind, PawnIds = [91], ClickedThingIds = [322], Label = "装备" }, false);
        await TryCommand(controller, work, false);
        await TryCommand(controller, research, false);
        await TryCommand(guest, new() { Kind = (RemoteCommandKind)255, PawnIds = [91] }, false);
        var state = new ReplicaColonyStatus { Fields = new(), Bills = new(), Pawns = new() };
        state.Pawns.Rows.Add(new() { PawnId = 91, Downed = true, Care = 2 });
        state.Bills.Tables.Add(new(17, 46, "ok", [0]));
        state.Fields.Crops.Add(new(21, 0.68f, 5678, 95, true));
        state.Fields.Buildings.Add(new(56, 188, 16, 25f, ""));
        state.Fields.Components.Add(new(51, 0, 1, -10991, [1, BitConverter.SingleToInt32Bits(65.5f)]));
        host.Send(new ReplicaDeltaBatchPacket { SettlementKey = Home, HostTimeSpeed = 0, ColonyStatus = state,
            Suppression = new() { Revision = 128, Rows = { new(91, 800, 300, ReplicaSuppression.State.Suppressed) } },
            Turrets = new() { Full = true, Rows = { new(41, "Turret", 1800, 0, 30, 0, new(42, 4), default, ReplicaTurrets.Status.Active) } } });
        foreach (var peer in new[] { guest, observer, logistics })
        {
            var packet = await peer.Wait<ReplicaDeltaBatchPacket>(p => p.ColonyStatus?.Fields != null);
            Assert.Equal((byte?)0, packet.HostTimeSpeed);
            Assert.Equal(state.Fields.Crops, packet.ColonyStatus!.Fields!.Crops);
            Assert.Equal(1800, Assert.Single(packet.Turrets!.Rows).Angle);
            Assert.True(Assert.Single(packet.Suppression!.Rows).Suppressed);
            Assert.Equal(65.5f, BitConverter.Int32BitsToSingle(Assert.Single(packet.ColonyStatus.Fields.Components).Values[1]));
            Assert.Equal(state.Fields.Buildings, packet.ColonyStatus.Fields.Buildings);
            Assert.True(Assert.Single(packet.ColonyStatus.Pawns!.Rows).Downed);
            Assert.Equal(46, Assert.Single(packet.ColonyStatus.Bills!.Tables).Revision);
        }
        guest.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = Home });
        foreach (var command in actions) await TryCommand(guest, command, false);
        await TryCommand(guest, query, false);
    }

    [Fact]
    public void RejectsTooManyOrInvalidSelectedObjects()
    {
        var selection = new CoopSelectionPacket { SettlementKey = Home };
        selection.Targets.Add(new(SelectionKind.Thing, 0, 0, 0));
        Assert.Throws<InvalidDataException>(() => PacketRegistry.DeserializePayload(selection.Type, PacketRegistry.SerializePayload(selection)));
        for (int i = 0; i < CoopSelectionPacket.MaxTargets; i++) selection.Targets.Add(new(SelectionKind.Thing, i + 1, 0, 0));
        Assert.Throws<InvalidDataException>(() => PacketRegistry.SerializePayload(selection));
    }
}
