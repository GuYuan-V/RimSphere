using System.Net;
using System.Net.Sockets;
using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class ClientSessionIsolationTests
{
    private static async Task<TcpClient> Open(TcpListener listener, RimSphereClientTransport client,
        CancellationToken ct, bool motion = false)
    {
        client.Connect("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
            new HelloPacket { SupportsMotionPreview = motion });
        var peer = await listener.AcceptTcpClientAsync(ct);
        var hello = await FrameCodec.ReadPacketAsync(peer.GetStream(), ct);
        Assert.IsType<HelloPacket>(hello?.Packet);
        return peer;
    }

    private static async Task QueueLogin(RimSphereClientTransport client, TcpClient peer, string name,
        CancellationToken ct)
    {
        // A pong processed after these packets proves they have been queued on
        // the background thread, without draining a single main-thread event.
        Assert.Equal(0, client.PeakPingMs);
        IPacket[] frames =
        [
            new WelcomePacket { ServerName = name },
            new ReplicaSnapshotChunkPacket { SettlementKey = name, TotalChunks = 1, SnapshotId = 1 },
            new PongPacket { EchoTimestampMs = 1 }
        ];
        foreach (var frame in frames)
            await peer.GetStream().WriteAsync(FrameCodec.Encode(frame).Buffer, ct);
        while (client.PeakPingMs == 0) await Task.Delay(5, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectSameAddressDropsOldWelcomeSnapshotAndDisconnect(bool remoteClosed)
    {
        using var timeout = new CancellationTokenSource(8000);
        using var endpoint = ReplicaDatagramTests.SharedPort(false);
        using var client = new RimSphereClientTransport();
        using var first = await Open(endpoint, client, timeout.Token);
        await QueueLogin(client, first, "old", timeout.Token);
        if (remoteClosed)
        {
            first.Close();
            while (client.IsConnected) await Task.Delay(5, timeout.Token);
        }
        using var next = await Open(endpoint, client, timeout.Token);
        await QueueLogin(client, next, "new", timeout.Token);
        var events = new List<ClientTransportEvent>();
        client.DrainEvents(events.Add, recoverStale: true);
        Assert.Collection(events,
            e => Assert.Equal(ClientTransportEventKind.Connected, e.Kind),
            e => Assert.Equal("new", Assert.IsType<WelcomePacket>(e.PacketData).ServerName),
            e => Assert.Equal("new", Assert.IsType<ReplicaSnapshotChunkPacket>(e.PacketData).SettlementKey));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task DisconnectDuringDrainDropsRemainingCallbacksAndReportsOneManualClose()
    {
        using var timeout = new CancellationTokenSource(8000);
        using var endpoint = ReplicaDatagramTests.SharedPort(false);
        using var client = new RimSphereClientTransport();
        using var first = await Open(endpoint, client, timeout.Token);
        await QueueLogin(client, first, "old", timeout.Token);
        var events = new List<ClientTransportEvent>();
        client.DrainEvents(e =>
        {
            events.Add(e);
            client.Disconnect("leave");
        });
        Assert.Equal(ClientTransportEventKind.Connected, Assert.Single(events).Kind);
        client.Disconnect();
        client.DrainEvents(events.Add);
        Assert.Equal(new[] { ClientTransportEventKind.Connected, ClientTransportEventKind.Disconnected },
            events.Select(e => e.Kind));
        Assert.Equal("leave", events[1].Message);
        Assert.False(client.IsConnected);
        Assert.False(client.Send(new PingPacket()));
        Assert.Equal(0, client.PingMs);
    }

    [Fact]
    public async Task CancelPendingWelcomeThenConnectElsewhereKeepsTheNewSocket()
    {
        using var timeout = new CancellationTokenSource(8000);
        using var pending = ReplicaDatagramTests.SharedPort(false);
        using var destination = ReplicaDatagramTests.SharedPort(false);
        using var client = new RimSphereClientTransport();
        using var first = await Open(pending, client, timeout.Token);
        client.Disconnect();
        using var next = await Open(destination, client, timeout.Token);
        Assert.Equal(destination.LocalEndpoint.ToString(), client.Endpoint);
        Assert.True(client.Send(new PingPacket { TimestampMs = 121 }));
        var received = await FrameCodec.ReadPacketAsync(next.GetStream(), timeout.Token);
        Assert.Equal(121, Assert.IsType<PingPacket>(received?.Packet).TimestampMs);
        var events = new List<ClientTransportEvent>();
        client.DrainEvents(events.Add);
        Assert.Equal(ClientTransportEvent.Connected(client.Endpoint), Assert.Single(events));
    }

    [Fact]
    public async Task DisconnectDuringUdpDrainStopsOldPreviewsBeforeNextLogin()
    {
        using var timeout = new CancellationTokenSource(8000);
        using var endpoint = ReplicaDatagramTests.SharedPort(false);
        using var client = new RimSphereClientTransport();
        using var first = await Open(endpoint, client, timeout.Token, motion: true);
        await using var connection = new RimSphereConnection(first);
        await using var udp = new ReplicaDatagramServer((IPEndPoint)endpoint.LocalEndpoint);
        byte[] ticket = udp.Register(connection);
        Assert.NotEmpty(ticket);
        Assert.True(connection.TryEnqueue(new WelcomePacket { MotionTicket = ticket }));
        while (!client.MotionAvailable) await Task.Delay(5, timeout.Token);
        var bytes = ReplicaMotionPreview.Encode(new ReplicaDeltaBatchPacket
        {
            SettlementKey = "old", HostFrameMs = 1000, HostTimeSpeed = 1,
            PawnDeltas = Enumerable.Range(1, 90).Select(id => new CompactPawnDelta { ThingId = id }).ToList()
        }, 1)!;
        long start = client.Telemetry.TotalWireReceived;
        for (int i = 0; i < 3; i++) Assert.True(udp.TrySend(connection, bytes));
        while (client.Telemetry.TotalWireReceived < start + bytes.Length * 3) await Task.Delay(5, timeout.Token);
        int count = 0;
        client.DrainPreviews(_ => { count++; client.Disconnect(); });
        Assert.Equal(1, count);
        using var next = await Open(endpoint, client, timeout.Token);
        await QueueLogin(client, next, "new", timeout.Token);
        Assert.False(client.MotionAvailable);
        client.DrainPreviews(_ => Assert.Fail("Preview leaked across reconnect."));
    }
}
