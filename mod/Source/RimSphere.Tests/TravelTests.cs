using RimSphere.Protocol;
using RimSphere.Server;
using Xunit;
using Rights = RimSphere.Protocol.ColonyPermissionFlags;

namespace RimSphere.Tests;

public sealed partial class CoopPresenceTests
{
    private static TravelStatePacket Departure() => new()
    {
        SettlementKey = Home, DefTable = ["", "Colonist", "Human", "Jacket"],
        Groups = [new TravelGroupDto
        {
            Kind = TravelKind.Flight, Id = 42, Version = -115, Label = "穿梭机", TileId = 501,
            Destination = 106, LandingCell = RemoteCommandPacket.PackCell(99, 105), Progress = 64,
            Pawns = [new CompactPawnLook { ThingId = 107, DisplayName = "队员", FactionTag = 1,
                KindDefIdx = 1, RaceDefIdx = 2, ApparelDefIdxs = [3] }]
        }]
    };

    private static RemoteCommandPacket Trip(string action, string kind, int destination = -1) => new()
    {
        Kind = RemoteCommandKind.EditTravel, RequestId = Guid.NewGuid().ToString("N"),
        SettlementKey = Home, IntValue = destination, ClickedThingIds = [42],
        PackedCells = [0, -115, -1, 501, 0], DefName = kind, Label = action, MayControlHostPawns = true
    };

    [Fact]
    public void FlightAppearanceDestinationAndEmptyRosterRoundTrip()
    {
        static TravelStatePacket Copy(TravelStatePacket state) =>
            (TravelStatePacket)PacketRegistry.DeserializePayload(state.Type, PacketRegistry.SerializePayload(state));
        var source = Departure();
        var state = Copy(source);
        var flight = Assert.Single(state.Groups);
        var pawn = Assert.Single(flight.Pawns);
        Assert.Equal("队员", pawn.DisplayName);
        Assert.Equal("Jacket", state.DefTable[pawn.ApparelDefIdxs.Single()]);
        Assert.Equal(106, flight.Destination);
        Assert.Equal(64, flight.Progress);
        Assert.Equal(-115, flight.Version);
        Assert.Equal(RemoteCommandPacket.PackCell(99, 105), flight.LandingCell);
        source.Groups.Clear();
        Assert.Empty(Copy(source).Groups);
        source.Subscribe = true;
        Assert.True(Copy(source).Subscribe);
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("def")]
    [InlineData("progress")]
    [InlineData("kind")]
    [InlineData("enemy")]
    public void RejectMalformedTravelState(string mutation)
    {
        var packet = Departure();
        var flight = packet.Groups[0];
        switch (mutation)
        {
            case "duplicate": flight.Pawns.Add(flight.Pawns.Single()); break;
            case "def": flight.Pawns[0].HairDefIdx = 4; break;
            case "progress": flight.Progress = 101; break;
            case "kind": flight.Kind = (TravelKind)7; break;
            case "enemy": flight.Pawns[0].FactionTag = 3; break;
        }
        byte[] bytes = PacketRegistry.SerializePayload(packet);
        if (mutation == "extra") bytes = [.. bytes, 0];
        Assert.Throws<InvalidDataException>(() => PacketRegistry.DeserializePayload(packet.Type, bytes));
    }

    [Theory]
    [InlineData("LaunchFromMap", "Boarded", 1, true)]
    [InlineData("LaunchFromCaravan", "Caravan", 0, true)]
    [InlineData("RefuelFromCargo", "Caravan", -1, true)]
    [InlineData("Unload", "Boarded", -1, true)]
    [InlineData("Board", "Boarded", 91, true)]
    [InlineData("Board", "Boarded", -1, false)]
    [InlineData("Board", "Boarded", 0, false)]
    [InlineData("Board", "Caravan", 91, false)]
    [InlineData("Move", "Caravan", 351002, true)]
    [InlineData("Stop", "Caravan", -1, true)]
    [InlineData("Unload", "Caravan", -1, false)]
    [InlineData("Move", "Flight", 19, false)]
    [InlineData("RefuelFromCargo", "Boarded", 0, false)]
    [InlineData("LaunchFromMap", "Boarded", -1, false)]
    [InlineData("Teleport", "Caravan", 15, false)]
    public void ValidateOrderAtRelayAndOwner(string command, string source, int tile, bool expected)
    {
        var order = Trip(command, source, tile);
        var decoded = (RemoteCommandPacket)PacketRegistry.DeserializePayload(order.Type, PacketRegistry.SerializePayload(order));
        Assert.Equal(expected, TravelStatePacket.ValidOrder(decoded));
        decoded.PackedCells.RemoveAt(0);
        Assert.False(TravelStatePacket.ValidOrder(decoded));
    }

    [Fact]
    public async Task TravelNeedsOptInMembershipAndLivePermissionWithoutAnyPointer()
    {
        await using var server = new RimSphereServerHost(new ServerConfig
        {
            BindAddress = "127.0.0.1", Port = 0, DatabasePath = ":memory:",
            EnableLanDiscovery = false, EnableMotionPreview = false
        }, _ => { });
        server.Start();
        Peer Modern(string name) => new(server.BoundPort, new HelloPacket
        {
            GameVersion = "1.7.5041", DisplayName = name, SupportsRoomInfo = true, RequestedMode = PlayMode.PureCoop
        });
        using var host = Modern("Host");
        using var guest = Modern("Guest");
        using var stranger = Modern("Visitor");
        using var legacy = new Peer(server.BoundPort, "Old");
        foreach (var peer in new[] { host, guest, stranger })
        {
            Assert.True((await peer.Wait<WelcomePacket>()).SupportsTravel);
            peer.Send(new TravelStatePacket { Subscribe = true });
        }
        Assert.False((await legacy.Wait<WelcomePacket>()).SupportsTravel);
        host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Alpha", TileId = 10, CoopOpen = true });
        await host.Wait<SettlementListPacket>(p => p.Settlements.Any(s => s.SettlementKey == Home));
        await Join(host, guest, Rights.View);
        await Join(host, legacy, Rights.DefaultCoopMember);
        guest.Send(new TravelStatePacket { SettlementKey = Home, Subscribe = true });
        await host.Wait<TravelStatePacket>(p => p.Subscribe && p.SettlementKey == Home);
        guest.Send(Departure());
        await Flush(guest, host);
        Assert.DoesNotContain(host.Inbox.OfType<TravelStatePacket>(), p => !p.Subscribe);
        host.Send(Departure());
        await guest.Wait<TravelStatePacket>(p => p.Groups.Count == 1);
        await Flush(host, stranger);
        await Flush(host, legacy);
        Assert.Empty(stranger.Inbox.OfType<TravelStatePacket>());
        Assert.Empty(legacy.Inbox.OfType<TravelStatePacket>());
        async Task Refused(RemoteCommandPacket command)
        {
            guest.Send(command);
            Assert.False((await guest.Wait<RemoteReplyPacket>(p => p.RequestId == command.RequestId)).Success);
        }
        await Refused(Trip("LaunchFromCaravan", "Caravan", 90));
        host.Send(new PermissionUpdatePacket { SettlementKey = Home, TargetPlayerId = guest.Id, Permissions = Rights.DefaultCoopMember });
        await guest.Wait<PermissionUpdatePacket>(p => p.Permissions.HasFlag(Rights.ControlHostPawns));
        await Refused(Trip("Teleport", "Caravan", 90));
        var launch = Trip("LaunchFromCaravan", "Caravan", 90);
        launch.SenderPlayerId = host.Id;
        guest.Send(launch);
        var forwarded = await host.Wait<RemoteCommandPacket>(p => p.RequestId == launch.RequestId);
        Assert.True(forwarded.MayControlHostPawns);
        Assert.Equal(guest.Id, forwarded.SenderPlayerId);
        Assert.Single(host.Inbox.OfType<RemoteCommandPacket>());
        host.Send(new TravelStatePacket { SettlementKey = Home });
        await guest.Wait<TravelStatePacket>(p => p.Groups.Count == 0);
        host.Send(new PermissionUpdatePacket { SettlementKey = Home, TargetPlayerId = guest.Id, Permissions = Rights.View });
        await Flush(host, guest);
        await Refused(Trip("Stop", "Caravan"));
    }
}
