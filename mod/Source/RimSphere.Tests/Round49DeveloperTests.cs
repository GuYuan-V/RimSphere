using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    private static RimSphereServerHost StartDevHost(bool blocked)
    {
        var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:", BlockDevMode = blocked,
            EnableWebPanel = false, EnableLanDiscovery = false, EnableMotionPreview = false, EnforceModPolicy = false
        }, _ => { });
        server.Start();
        return server;
    }

    [Fact]
    public async Task FirstAdminWithDevEnabledAndSavedAdminRejoinWhileBlocked()
    {
        await using var server = StartDevHost(true);
        var hello = new HelloPacket { GameVersion = "1.7.5041", DisplayName = "First", DevModeEnabled = true };
        using var owner = new Peer(server.BoundPort, hello);
        Assert.Equal(PlayerRole.SuperAdmin, (await owner.Wait<WelcomePacket>()).Role);
        const string digits = "76561198000000321";
        var user = new HelloPacket { GameVersion = "1.7.5041", DisplayName = "Second", PlayerId = "steam_" + digits };
        using (var second = new Peer(server.BoundPort, user))
        {
            var welcome = await second.Wait<WelcomePacket>();
            user.AuthToken = welcome.IssuedAuthToken;
            Assert.True(server.SetPlayerAdminRole(digits, true, "GUI").Ok);
            await second.Wait<PlayerListPacket>(p => p.Players.Any(x => x.PlayerId == user.PlayerId && x.Role >= PlayerRole.Admin));
            Assert.Equal("Second", server.GetAdministratorNames()[digits]);
        }
        user.DevModeEnabled = true;
        using var back = new Peer(server.BoundPort, user);
        Assert.Equal(PlayerRole.SuperAdmin, (await back.Wait<WelcomePacket>()).Role);
        Assert.True(server.SetPlayerAdminRole(digits, false, "GUI").Ok);
        Assert.Equal(PlayerRole.Player, server.Database.GetPlayerRole(user.PlayerId));
        Assert.DoesNotContain(digits, server.GetAdministratorNames().Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeveloperEditsRequireLiveGrantAndFollowRoleAndPolicy(bool blocked)
    {
        await using var server = StartDevHost(blocked);
        using var host = new Peer(server.BoundPort, "Host");
        await host.Wait<WelcomePacket>();
        using var guest = new Peer(server.BoundPort, "Guest");
        await guest.Wait<WelcomePacket>();
        host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "A", TileId = 2, CoopOpen = true });
        await guest.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));
        await Join(host, guest, Rights.View);
        var order = new RemoteCommandPacket { Kind = RemoteCommandKind.DeveloperSpawn, SettlementKey = Home,
            PackedCells = [12], DefName = "Steel", IntValue = 25, RequestId = "before" };
        guest.Send(order);
        Assert.False((await guest.Wait<RemoteReplyPacket>(p => p.RequestId == "before")).Success);
        if (blocked)
        {
            Assert.True(server.Admin.Execute(PlayerRole.SuperAdmin, "CLI", "/role " + guest.Id + " admin").Ok);
            await guest.Wait<PlayerListPacket>(p => p.Players.Any(x => x.PlayerId == guest.Id && x.Role == PlayerRole.Admin));
            Assert.Contains("Guest", server.Admin.Execute(PlayerRole.SuperAdmin, "CLI", "/admins").Output);
        }
        host.Send(new PermissionUpdatePacket { SettlementKey = Home, TargetPlayerId = guest.Id,
            Permissions = Rights.View | Rights.DeveloperTools });
        await guest.Wait<PermissionUpdatePacket>(p => p.Permissions.HasFlag(Rights.DeveloperTools));
        order.RequestId = "valid";
        guest.Send(order);
        Assert.Equal(guest.Id, (await host.Wait<RemoteCommandPacket>(p => p.RequestId == "valid")).SenderPlayerId);
        order.Kind = RemoteCommandKind.DeveloperNeed;
        order.DefName = "Food";
        order.IntValue = -1;
        order.ClickedThingIds = [31];
        order.PackedCells.Clear();
        order.RequestId = "need";
        guest.Send(order);
        await host.Wait<RemoteCommandPacket>(p => p.RequestId == "need");
        order.IntValue = 999;
        order.RequestId = "bounds";
        guest.Send(order);
        Assert.False((await guest.Wait<RemoteReplyPacket>(p => p.RequestId == "bounds")).Success);
        if (blocked)
            Assert.True(server.Admin.Execute(PlayerRole.SuperAdmin, "CLI", "/role " + guest.Id + " player").Ok);
        else
            Assert.True(server.Admin.Execute(PlayerRole.SuperAdmin, "CLI", "/devmode off").Ok);
        await guest.Wait<PermissionUpdatePacket>(p => !p.Permissions.HasFlag(Rights.DeveloperTools));
        Assert.False(server.GetEffectivePermissions(Home, guest.Id).HasFlag(Rights.DeveloperTools));
        order.IntValue = 1;
        order.RequestId = "after";
        guest.Send(order);
        Assert.False((await guest.Wait<RemoteReplyPacket>(p => p.RequestId == "after")).Success);
    }

    [Fact]
    public void JoinScreenFiltersOldClosedAndDuplicateRowsButKeepsDistinctHomes()
    {
        PlayerInfoDto[] online = [new() { PlayerId = "a", ActiveColonyKey = "a1", Online = true },
            new() { PlayerId = "b", ActiveColonyKey = "b1", Online = true },
            new() { PlayerId = "c", ActiveColonyKey = "c1", Online = true }];
        SettlementInfoDto HomeRow(string id, string key, bool open = true) =>
            new() { OwnerPlayerId = id, SettlementKey = key, SettlementName = "Home", CoopOpen = open };
        SettlementInfoDto[] homes = [HomeRow("a", "old"), HomeRow("a", "a1"), HomeRow("a", "a1"),
            HomeRow("b", "b1"), HomeRow("c", "c1", false), HomeRow("gone", "gone")];
        Assert.Equal(2, SettlementInfoDto.ActiveHomes(homes, online, "guest", true).Count);
        Assert.Single(SettlementInfoDto.ActiveHomes(homes, online, "a", true));
        Assert.Equal(3, SettlementInfoDto.ActiveHomes(homes, online, "a", false).Count);
    }
}
