using RimSphere.Protocol;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    [Theory]
    [InlineData(ModTarget.Map, 0, "Map", 1)]
    [InlineData(ModTarget.Building, 18, "Cooler", 5)]
    [InlineData(ModTarget.Item, 19, "Steel", 0)]
    [InlineData(ModTarget.Pawn, 20, "Dog", 0)]
    [InlineData(ModTarget.Plant, 21, "Plant_Grass", 65535)]
    public void ModStateRoundTripsAndCannotLeakToAttackers(ModTarget kind, int id, string def, int slot)
    {
        string value = new string('字', 341) + "a";
        var state = ModSync.State(kind, id, def, slot, "rs2:channel_01", value);
        var packet = new ReplicaDeltaBatchPacket { CustomDeltaBlob = MapDeltaEvent.EncodeList([state]) };
        var copy = Assert.Single(MapDeltaEvent.DecodeList(packet.CustomDeltaBlob));
        Assert.True(ModSync.Valid(copy));
        Assert.Equal((byte)kind, copy.Rotation);
        Assert.Equal(id, copy.ThingId);
        Assert.Equal(def, copy.DefName);
        Assert.Equal(slot, copy.IntValue);
        Assert.Equal(value, copy.Label);
        var clipped = FogOfWarFilter.ClipDeltaBatch(packet, new HashSet<int> { id }, []);
        Assert.Empty(MapDeltaEvent.DecodeList(clipped.CustomDeltaBlob));
        copy.Label += "!";
        Assert.False(ModSync.Valid(copy));
        Assert.True(ModSync.Valid(state));
    }

    [Fact]
    public void ModSyncRejectsInvalidAddressesAndOversizedValues()
    {
        var cmd = ModSync.Command(Home, ModTarget.Map, 0, "Map", 0, "rs2:map", "true");
        Assert.True(ModSync.Valid(cmd));
        cmd.ClickedThingIds = [1];
        Assert.False(ModSync.Valid(cmd));
        cmd.ClickedThingIds = [0];
        foreach (string key in new[] { "", "test\n", "a/b", new string('a', 129) })
        {
            cmd.StuffDefName = key;
            Assert.False(ModSync.Valid(cmd));
        }
        cmd.StuffDefName = "a";
        foreach (var invalid in new[] { new string('字', 342), new string('x', 1025), "\ud800" })
        {
            cmd.Label = invalid;
            Assert.False(ModSync.Valid(cmd));
        }
        cmd.Label = "1";
        cmd.IntValue = -1;
        Assert.False(ModSync.Valid(cmd));
        cmd.IntValue = 0;
        cmd.Rotation = 255;
        Assert.False(ModSync.Valid(cmd));
        cmd.Rotation = (byte)ModTarget.Pawn;
        Assert.False(ModSync.Valid(cmd));
    }

    [Fact]
    public async Task ModRequestsRelayOnlyWithCurrentTargetSpecificPermissions()
    {
        await using var server = InteractionServer();
        using var host = new Peer(server.BoundPort, "Owner");
        using var guest = new Peer(server.BoundPort, "Guest");
        await InteractionHome(host);
        await guest.Wait<WelcomePacket>();
        const Rights view = Rights.View | Rights.Granular;
        await Join(host, guest, view | Rights.BuildAndPlan);
        async Task Grant(Rights rights)
        {
            host.Send(new PermissionUpdatePacket { TargetPlayerId = guest.Id, SettlementKey = Home, Permissions = rights });
            await guest.Wait<PermissionUpdatePacket>(p => p.Permissions == rights);
        }
        async Task Check(ModTarget kind, bool allow, bool batch = false)
        {
            var packet = ModSync.Command(Home, kind, kind == ModTarget.Map ? 0 : 123, kind.ToString(), 3,
                "rs2:notes", "\"测试\"");
            packet.SenderPlayerId = host.Id;
            if (batch) packet.ClickedThingIds.Add(1);
            guest.Send(packet);
            if (!allow) {
                Assert.False((await guest.Wait<RemoteReplyPacket>(p => p.RequestId == packet.RequestId)).Success);
                return;
            }
            var relayed = await host.Wait<RemoteCommandPacket>(p => p.RequestId == packet.RequestId);
            Assert.Equal(guest.Id, relayed.SenderPlayerId);
            Assert.True(ModSync.Valid(relayed));
            Assert.Equal(packet.Label, relayed.Label);
            Assert.Equal(packet.StuffDefName, relayed.StuffDefName);
            Assert.Equal(packet.Rotation, relayed.Rotation);
        }
        await Check(ModTarget.Pawn, false);
        await Grant(view | Rights.ControlHostPawns);
        await Check(ModTarget.Pawn, true);
        await Check(ModTarget.Map, false);
        await Check(ModTarget.Building, false);
        await Grant(view | Rights.ManageBillsAndForbid);
        await Check(ModTarget.Item, true);
        await Check(ModTarget.Plant, true);
        await Check(ModTarget.Pawn, false);
        await Grant(view | Rights.ManageTurretsAndComponents);
        await Check(ModTarget.Building, true);
        await Check(ModTarget.Item, false);
        await Grant(view | Rights.ManageBillsAndForbid | Rights.ControlHostPawns | Rights.ManageTurretsAndComponents);
        await Check(ModTarget.Map, true);
        await Check(ModTarget.Map, false, batch: true);
        await Grant(Rights.View);
        await Check(ModTarget.Map, false);
        await Flush(guest, host);
        Assert.Equal(5, host.Inbox.OfType<RemoteCommandPacket>().Count());
    }
}
