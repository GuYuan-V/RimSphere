using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using RimSphere.Protocol;
using RimSphere.Transport;
using Xunit;

namespace RimSphere.Tests;

public sealed class ReplicaDatagramTests
{
    private sealed record Pair(RimSphereConnection Server, RimSphereConnection Client, IPEndPoint Address)
        : IAsyncDisposable
    {
        internal static async Task<Pair> Create(bool dual = false)
        {
            // TCP's ephemeral port allocator does not know which UDP ports the
            // other concurrent tests (or other programs) have already occupied.
            using var tcp = SharedPort(dual);
            var address = (IPEndPoint)tcp.LocalEndpoint;
            var client = new TcpClient(AddressFamily.InterNetwork) { ReceiveBufferSize = 32768 };
            await client.ConnectAsync(IPAddress.Loopback, address.Port);
            var server = await tcp.AcceptTcpClientAsync();
            server.SendBufferSize = 16384;
            return new(new(server), new(client), address);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    internal static TcpListener SharedPort(bool dual)
    {
        for (int i = 0; i < 24; i++)
        {
            var tcp = new TcpListener(dual ? IPAddress.IPv6Any : IPAddress.Loopback, 0);
            if (dual) tcp.Server.DualMode = true;
            tcp.Start();
            try
            {
                using var udp = new Socket(tcp.LocalEndpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
                    { ExclusiveAddressUse = true };
                if (dual) udp.DualMode = true;
                udp.Bind(tcp.LocalEndpoint);
                return tcp;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                tcp.Dispose();
            }
        }
        throw new InvalidOperationException("No shared UDP and TCP loopback test port available.");
    }

    private static async Task Wait(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, deadline.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveAfterRoundTrip_OnlyBoundPeerReceives_AndCountsBothWays(bool dual)
    {
        if (dual && !Socket.OSSupportsIPv6) return;
        await using var pair = await Pair.Create(dual);
        await using var server = new ReplicaDatagramServer(pair.Address);
        byte[] ticket = server.Register(pair.Server);
        Assert.Equal(41, ticket.Length);
        byte[] moved = new byte[ReplicaDatagramServer.MaxPayload];
        new Random(565).NextBytes(moved);
        Assert.False(server.TrySend(pair.Server, moved));
        var inbox = new ConcurrentQueue<byte[]>();
        await using var client = new ReplicaDatagramClient(pair.Client, ticket, inbox.Enqueue);
        await Wait(() => client.IsActive);
        Assert.False(server.TrySend(pair.Client, moved));
        Assert.False(server.TrySend(pair.Server, []));
        Assert.False(server.TrySend(pair.Server, new byte[moved.Length + 1]));
        Assert.True(server.TrySend(pair.Server, moved));
        await Wait(() => !inbox.IsEmpty);
        Assert.Equal(moved, Assert.Single(inbox));
        Assert.True(pair.Client.Telemetry.GetSnapshot().TotalWireReceived > moved.Length);
        Assert.True(pair.Server.Telemetry.GetSnapshot().TotalWireSent > moved.Length);
        Assert.True(pair.Server.Telemetry.GetSnapshot().TotalWireReceived > 0);
        Assert.True(pair.Client.Telemetry.GetSnapshot().TotalWireSent > 0);
        server.Unregister(pair.Server);
        Assert.False(server.TrySend(pair.Server, moved));
        Assert.NotEqual(ticket, server.Register(pair.Server));
        Assert.False(server.TrySend(pair.Server, moved));
        await client.DisposeAsync();
        Assert.False(client.IsActive);
        await server.DisposeAsync();
        Assert.Empty(server.Register(pair.Server));
        Assert.True(pair.Client.IsConnected && pair.Server.IsConnected);
    }

    [Fact]
    public async Task UdpPortUnavailable_TcpRemainsAvailable()
    {
        await using var pair = await Pair.Create();
        using var occupied = new UdpClient(pair.Address);
        await using var server = new ReplicaDatagramServer(pair.Address);
        Assert.Empty(server.Register(pair.Server));
        await using var client = new ReplicaDatagramClient(pair.Client, [], _ => throw new Exception());
        Assert.False(client.IsActive);
        Assert.False(server.TrySend(pair.Server, [1]));
        Assert.True(pair.Server.TryEnqueue(new PingPacket { TimestampMs = 25 }));
        using var timeout = new CancellationTokenSource(3000);
        var ping = await pair.Client.ReadNextPacketAsync(timeout.Token);
        Assert.Equal(25L, Assert.IsType<PingPacket>(ping).TimestampMs);
    }

    [Fact]
    public async Task DifferentTicket_NeverActivatesOrConsumesTheGoodTicket()
    {
        await using var pair = await Pair.Create();
        await using var server = new ReplicaDatagramServer(pair.Address);
        byte[] ticket = server.Register(pair.Server);
        byte[] wrong = ticket.ToArray();
        wrong[^1] ^= 1;
        await using var bad = new ReplicaDatagramClient(pair.Client, wrong, _ => throw new Exception());
        await Wait(() => pair.Client.Telemetry.GetSnapshot().TotalPacketsSent >= 2);
        Assert.False(bad.IsActive);
        Assert.False(server.TrySend(pair.Server, [9]));
        Assert.Equal(0L, pair.Server.Telemetry.GetSnapshot().TotalPacketsReceived);
        await using var good = new ReplicaDatagramClient(pair.Client, ticket, _ => { });
        await Wait(() => good.IsActive);
        Assert.False(bad.IsActive);
    }

    [Fact]
    public async Task MovementContinuesWhileTcpSendIsBlocked()
    {
        await using var pair = await Pair.Create();
        await using var server = new ReplicaDatagramServer(pair.Address);
        var inbox = new ConcurrentQueue<byte[]>();
        await using var client = new ReplicaDatagramClient(pair.Client, server.Register(pair.Server), inbox.Enqueue);
        await Wait(() => client.IsActive);

        // Do not drain the TCP socket: wait until an individual write is demonstrably pending.
        var block = new byte[64 * 1024];
        new Random(786).NextBytes(block);
        var frame = FrameCodec.Encode(new ReplicaSnapshotChunkPacket { ChunkBytes = block, TotalChunks = 1 });
        for (int i = 0; i < 32; i++) Assert.True(pair.Server.TryEnqueueEncoded(frame));
        await Wait(() => pair.Server.ReadSendPeaks().PendingMs >= 125);
        Assert.True(server.TrySend(pair.Server, [8, 3]));
        await Wait(() => !inbox.IsEmpty);
        Assert.Equal(new byte[] { 8, 3 }, Assert.Single(inbox));
        Assert.True(pair.Server.ReadSendPeaks().PendingMs >= 125);
        pair.Client.Close();
        Assert.False(client.IsActive);
    }

    [Fact]
    public async Task ProbeFromAnotherAddressCannotBind()
    {
        if (!Socket.OSSupportsIPv6) return;
        await using var pair = await Pair.Create();
        await using var second = await Pair.Create(dual: true);
        using var relay = new UdpClient(pair.Address);
        using var other = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        await using var server = new ReplicaDatagramServer(second.Address);
        var ticket = server.Register(pair.Server);
        await using var client = new ReplicaDatagramClient(pair.Client, ticket, _ => { });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var probe = await relay.ReceiveAsync(deadline.Token);
        await other.SendAsync(probe.Buffer, new IPEndPoint(IPAddress.IPv6Loopback, second.Address.Port), deadline.Token);
        await Task.Delay(150, deadline.Token);
        Assert.Equal(0L, pair.Server.Telemetry.GetSnapshot().TotalPacketsReceived);
        Assert.False(server.TrySend(pair.Server, [1]));
        // The same authenticated packet is still fresh from the correct TCP peer IP.
        await relay.SendAsync(probe.Buffer, new IPEndPoint(IPAddress.Loopback, second.Address.Port), deadline.Token);
        await Wait(() => pair.Server.Telemetry.GetSnapshot().TotalPacketsReceived == 1);
        Assert.False(server.TrySend(pair.Server, [1]));
    }

    [Fact]
    public async Task ReturnPathRequired_ReplaysDoNotDeliverOrKeepSessionAlive()
    {
        await using var pair = await Pair.Create();
        // Loopback relay on the TCP port lets the test withhold and replay packets.
        using var relay = new UdpClient(pair.Address);
        await using var secondPair = await Pair.Create();
        await using var server = new ReplicaDatagramServer(secondPair.Address);
        byte[] ticket = server.Register(pair.Server);
        var inbox = new ConcurrentQueue<byte[]>();
        await using var client = new ReplicaDatagramClient(pair.Client, ticket, inbox.Enqueue);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = timeout.Token;
        async Task<UdpReceiveResult> From(IPEndPoint? ep)
        {
            while (true)
            {
                var msg = await relay.ReceiveAsync(ct);
                if (ep == null || ep.Equals(msg.RemoteEndPoint)) return msg;
            }
        }
        var first = await From(null);
        var guest = first.RemoteEndPoint;
        var host = secondPair.Address;
        await relay.SendAsync(first.Buffer, host, ct);
        var response = await From(host);
        Assert.False(client.IsActive);
        Assert.False(server.TrySend(pair.Server, [42]));
        await relay.SendAsync(response.Buffer, guest, ct);
        var confirmation = await From(guest);
        await relay.SendAsync(confirmation.Buffer, host, ct);
        var reply = await From(host);
        await relay.SendAsync(reply.Buffer, guest, ct);
        await Wait(() => client.IsActive);
        Assert.True(server.TrySend(pair.Server, [4, 2]));
        var movement = await From(host);
        var corrupted = movement.Buffer.ToArray();
        corrupted[^1] ^= 16;
        await relay.SendAsync(corrupted, guest, ct);
        await relay.SendAsync(movement.Buffer, guest, ct);
        await relay.SendAsync(movement.Buffer, guest, ct);
        await Wait(() => !inbox.IsEmpty);
        await Task.Delay(850, ct);
        await relay.SendAsync(confirmation.Buffer, host, ct);
        await relay.SendAsync(reply.Buffer, guest, ct);
        await Task.Delay(950, ct);
        Assert.Equal(new byte[] { 4, 2 }, Assert.Single(inbox));
        Assert.False(server.TrySend(pair.Server, [43]));
        Assert.False(client.IsActive);
        Assert.True(pair.Client.IsConnected && pair.Server.IsConnected);
    }
}
