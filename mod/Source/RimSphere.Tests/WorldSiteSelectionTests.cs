using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiHomeClaimsSurviveSaveSwitchAndDisconnectAndRejectAttacks(bool sessionOnly)
    {
        await using var server = LandServer(sessionOnly);
        server.Config.AllowPvpWar = true;
        server.Config.NewColonyProtectionHours = 0;
        server.Start();
        using var owner = new Peer(server.BoundPort, LandHello("Owner"));
        await SubscribeLand(owner);
        using var viewer = new Peer(server.BoundPort, LandHello("Viewer"));
        await SubscribeLand(viewer);
        owner.Send(new LandPacket
        {
            Op = LandOp.Register, Registration = RegisterSite(Home, 70),
            Claims = [new(new(0, 71), "Second")]
        });
        await viewer.Wait<LandPacket>(p => p.Claims.Count == 2);
        owner.Send(RegisterSite("different-save", 72));
        await viewer.Wait<PlayerListPacket>(p => p.Players.Any(v =>
            v.PlayerId == owner.Id && v.ActiveColonyKey == "different-save"));

        async Task RejectAttack(string nonce)
        {
            viewer.Send(new WarAttackRequestPacket
            {
                ClientNonce = nonce, TargetPlayerId = owner.Id, TargetSettlementKey = Home,
                PawnUids = [$"{viewer.Id}_p_1"], PayloadBlob = [1]
            });
            var result = await viewer.Wait<TransferResultPacket>(p => p.ClientNonce == nonce);
            Assert.Equal(TransferState.Rejected, result.State);
            Assert.Contains("offline", result.Reason);
        }
        await RejectAttack("wrong-save");
        owner.Link.Disconnect();
        await viewer.Wait<PlayerListPacket>(p => p.Players.All(v => v.PlayerId != owner.Id));
        await RejectAttack("disconnected");
        using var arriving = new Peer(server.BoundPort, LandHello("Arriving"));
        await SubscribeLand(arriving);
        var directory = arriving.Inbox.OfType<LandPacket>().Single(p => p.Op == LandOp.Directory);
        foreach (int tile in new[] { 70, 71 })
        {
            var site = new HomeTile(0, tile);
            Assert.Contains(directory.Claims, c => c.Site == site && c.Key == Home && c.Player == owner.Id);
            arriving.Send(new LandPacket { Op = LandOp.Reserve, Site = site, Request = tile });
            await arriving.Wait<LandPacket>(p => p.Op == LandOp.Denied && p.Site == site);
            arriving.Send(RegisterSite("occupied", tile));
            var rejection = await arriving.Wait<ServerNoticePacket>(p => p.Code == "LAND_CONFLICT");
            arriving.Inbox.Remove(rejection);
            Assert.Equal(owner.Id, server.Database.GetLand(site)?.Player);
        }
    }

    [Fact]
    public async Task StrictFirstSitePointersNeedLandSubscriptionAndCannotActivateOrOverwriteAHome()
    {
        await using var server = new RimSphereServerHost(ManagedConfig(), _ => { });
        server.Start();
        using var first = new Peer(server.BoundPort, ManagedHello("Choosing"));
        using var other = new Peer(server.BoundPort, ManagedHello("Watching"));
        await Expect(first, SaveOp.Empty);
        await SubscribeLand(other);
        await Expect(other, SaveOp.Empty);
        other.Send(new WorldPointerPacket());
        await Flush(other, first);

        first.Send(new WorldPointerPacket { TileId = 60 });
        await Flush(first, other);
        Assert.Empty(other.Inbox.OfType<WorldPointerPacket>());

        await SubscribeLand(first);
        first.Send(new WorldPointerPacket { TileId = 61, SenderId = "spoof" });
        Assert.Equal(first.Id, (await other.Wait<WorldPointerPacket>(p => p.TileId == 61)).SenderId);
        other.Send(new WorldPointerPacket { TileId = 62 });
        Assert.Equal(other.Id, (await first.Wait<WorldPointerPacket>(p => p.TileId == 62)).SenderId);
        first.Send(new WorldPointerPacket());
        await other.Wait<WorldPointerPacket>(p => p.TileId == -1 && p.SenderId == first.Id);

        var site = new HomeTile(0, 61);
        first.Send(new LandPacket { Op = LandOp.Reserve, Request = 1, Site = site });
        await first.Wait<LandPacket>(p => p.Op == LandOp.Granted && p.Site == site);
        other.Send(new LandPacket { Op = LandOp.Reserve, Request = 2, Site = site });
        await other.Wait<LandPacket>(p => p.Op == LandOp.Denied && p.Site == site);
        first.Send(RegisterSite("premature", 61));
        await first.Wait<ServerNoticePacket>(p => p.Code == "SAVE_REQUIRED");
        Assert.Empty(server.Database.GetLandClaims());
        await Upload(first, Archive(12000), 0, SaveOp.Pending);
        first.Send(new WorldPointerPacket { TileId = 63 });
        await Flush(first, other);
        Assert.DoesNotContain(other.Inbox.OfType<WorldPointerPacket>(), p => p.TileId == 63);
    }
}
