using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace RimSphere.Transport;

/// <summary>Optional one-way movement delivery. Authentication and ticket issuance stay on the TCP session.</summary>
public sealed class ReplicaDatagramServer : IAsyncDisposable
{
    public const int MaxPayload = 1080;
    private readonly object _gate = new();
    private readonly Dictionary<RimSphereConnection, DatagramPeer> _connections = new();
    private readonly Dictionary<ulong, DatagramPeer> _tickets = new();
    private Socket? _socket;
    private readonly Task _reader = Task.CompletedTask;

    public ReplicaDatagramServer(IPEndPoint tcpAddress)
    {
        if (tcpAddress.Port == 0 || !AesGcm.IsSupported) return;
        _socket = DatagramPeer.Bind(tcpAddress);
        if (_socket is { } socket)
            _reader = Task.Run(() => DatagramPeer.ReadLoop(socket, AcceptProbe));
    }

    // Only called after the normal authenticated login. A reconnect gets a fresh secret.
    public byte[] Register(RimSphereConnection connection)
    {
        lock (_gate)
        {
            if (_socket == null || !connection.IsConnected) return [];
            Unregister(connection);
            try
            {
                byte[] ticket;
                do { ticket = DatagramPeer.NewTicket(); }
                while (_tickets.ContainsKey(DatagramPeer.Id(ticket)));
                var peer = new DatagramPeer(connection, _socket, ticket, server: true);
                _connections.Add(connection, peer);
                _tickets.Add(peer.TicketId, peer);
                return ticket;
            }
            catch (Exception ex) when (ex is CryptographicException or NotSupportedException) { return []; }
        }
    }

    public void Unregister(RimSphereConnection connection)
    {
        lock (_gate)
        {
            if (!_connections.Remove(connection, out var peer)) return;
            _tickets.Remove(peer.TicketId);
            peer.Dispose();
        }
    }

    private void AcceptProbe(IPEndPoint endpoint, ReadOnlyMemory<byte> packet)
    {
        if (packet.Length != DatagramPeer.ProbeSize) return;
        DatagramPeer? peer;
        lock (_gate) _tickets.TryGetValue(DatagramPeer.Id(packet.Span), out peer);
        peer?.Receive(endpoint, packet.Span);
    }

    public bool IsActive(RimSphereConnection connection)
    {
        lock (_gate) return _connections.TryGetValue(connection, out var peer) && peer.IsActive;
    }

    public bool TrySend(RimSphereConnection connection, byte[] payload)
    {
        if (payload is not { Length: > 0 and <= MaxPayload }) return false;
        DatagramPeer? peer;
        lock (_gate) _connections.TryGetValue(connection, out peer);
        return peer?.TrySend(payload) == true;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            foreach (var peer in _connections.Values) peer.Dispose();
            _tickets.Clear();
            _connections.Clear();
            _socket?.Dispose();
            _socket = null;
        }
        return new ValueTask(_reader);
    }
}

/// <summary>UDP is opt-in per TCP login. No bind, receipt or disposal here can disconnect TCP.</summary>
public sealed class ReplicaDatagramClient : IAsyncDisposable
{
    private readonly DatagramPeer? _peer;
    private readonly Socket? _socket;
    private readonly PeriodicTimer? _timer;
    private readonly Task _workers = Task.CompletedTask;
    public bool IsActive => _peer?.IsActive == true;

    public ReplicaDatagramClient(RimSphereConnection connection, byte[] ticket, Action<byte[]> receive,
        IPEndPoint? destination = null)
    {
        if (!connection.IsConnected || !DatagramPeer.Valid(ticket) || !AesGcm.IsSupported) return;
        var address = DatagramPeer.Normalized((destination ?? connection.RemoteAddress).Address);
        _socket = DatagramPeer.Bind(new IPEndPoint(address.AddressFamily == AddressFamily.InterNetwork
            ? IPAddress.Any : IPAddress.IPv6Any, 0));
        if (_socket == null) return;
        try { _peer = new DatagramPeer(connection, _socket, ticket, server: false, destination); }
        catch (Exception ex) when (ex is CryptographicException or NotSupportedException)
        {
            _socket.Dispose();
            return;
        }
        _timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        _workers = Task.WhenAll(Task.Run(async () =>
        {
            do { _peer.Probe(); }
            while (await _timer.WaitForNextTickAsync().ConfigureAwait(false) && connection.IsConnected);
        }), Task.Run(() => DatagramPeer.ReadLoop(_socket, (from, packet) =>
        {
            if (_peer.Receive(from, packet.Span) is { } body)
                try { receive(body); }
                catch (Exception) { /* A bad optional movement payload cannot terminate the session. */ }
        })));
    }

    public ValueTask DisposeAsync()
    {
        _timer?.Dispose();
        _peer?.Dispose();
        _socket?.Dispose();
        return new ValueTask(_workers);
    }
}

internal sealed class DatagramPeer : IDisposable
{
    // Packet: kind | ticket ID | sequence | encrypted body | 16-byte tag.
    // The authenticated header is never used to change state before tag verification.
    private const byte ProbeKind = 1, Challenge = 2, Confirmed = 3, Motion = 4;
    private const int Header = 17, Tag = 16, Overhead = Header + Tag;
    private const int MaxWire = ReplicaDatagramServer.MaxPayload + Overhead;
    internal const int ProbeSize = Overhead + 16;
    private const int ExpiryMs = 1600;
    private readonly record struct ChallengeEntry(ulong Token, IPEndPoint Endpoint, long Expires);
    private readonly ChallengeEntry[] _pending = new ChallengeEntry[8];
    private readonly object _gate = new();
    private readonly AesGcm _cipher;
    private readonly RimSphereConnection _tcp;
    private readonly Socket _socket;
    private readonly bool _server;
    private readonly IPEndPoint _remote;
    private IPEndPoint? _verified;
    private long _validUntil;
    private ulong _sent, _received, _echo;
    private int _cursor;
    private bool _disposed;
    internal ulong TicketId { get; }

    internal static byte[] NewTicket()
    {
        var ticket = RandomNumberGenerator.GetBytes(41);
        ticket[0] = 1;
        return ticket;
    }

    internal static bool Valid(byte[] ticket) => ticket is { Length: 41 } && ticket[0] == 1;
    internal static ulong Id(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[1..]);
    internal static IPAddress Normalized(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    internal DatagramPeer(RimSphereConnection tcp, Socket socket, byte[] ticket, bool server,
        IPEndPoint? destination = null)
    {
        _tcp = tcp;
        _socket = socket;
        destination ??= tcp.RemoteAddress;
        _remote = new IPEndPoint(Normalized(destination.Address), destination.Port);
        _server = server;
        TicketId = Id(ticket);
        _cipher = new AesGcm(ticket.AsSpan(9), Tag);
    }

    internal static Socket? Bind(IPEndPoint local)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
                { Blocking = false, ExclusiveAddressUse = true };
            if (local.Address.Equals(IPAddress.IPv6Any) && Socket.OSSupportsIPv4) socket.DualMode = true;
            socket.Bind(local);
            return socket;
        }
        catch (Exception ex) when (ex is SocketException or NotSupportedException or InvalidOperationException)
        {
            socket?.Dispose();
            return null;
        }
    }

    internal static async Task ReadLoop(Socket socket, Action<IPEndPoint, ReadOnlyMemory<byte>> handler)
    {
        var buffer = new byte[MaxWire + 1];
        EndPoint any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetwork
            ? IPAddress.Any : IPAddress.IPv6Any, 0);
        while (true)
        {
            try
            {
                var result = await socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any).ConfigureAwait(false);
                if (result.ReceivedBytes is > Overhead and <= MaxWire)
                    handler((IPEndPoint)result.RemoteEndPoint, buffer.AsMemory(0, result.ReceivedBytes));
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted) { return; }
            // Some platforms report ICMP (UDP disabled) on a subsequent receive.
            catch (SocketException) { await Task.Delay(50).ConfigureAwait(false); }
        }
    }

    // Both directions use a distinct fixed 32-bit prefix, then a nonwrapping
    // counter shared by control and data. A fresh TCP login replaces the key.
    private static void Nonce(Span<byte> nonce, bool fromServer, ulong sequence)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(nonce, fromServer ? 1u : 2u);
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], sequence);
    }

    private bool Send(IPEndPoint target, byte kind, ReadOnlySpan<byte> data)
    {
        if (_sent == ulong.MaxValue) return false;
        Span<byte> msg = stackalloc byte[Overhead + data.Length];
        Span<byte> nonce = stackalloc byte[12];
        msg[0] = kind;
        BinaryPrimitives.WriteUInt64LittleEndian(msg[1..], TicketId);
        BinaryPrimitives.WriteUInt64LittleEndian(msg[9..], ++_sent);
        Nonce(nonce, _server, _sent);
        try
        {
            _cipher.Encrypt(nonce, data, msg.Slice(Header, data.Length), msg[^Tag..], msg[..Header]);
            if (_socket.SendTo(msg, SocketFlags.None, target) != msg.Length) return false;
            _tcp.Telemetry.RecordSent(msg.Length, data.Length);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or CryptographicException) { return false; }
    }

    // Both sides echo a fresh random challenge. A packet must prove receipt
    // from this exact IP:port; repeating a previous echo cannot extend the lease.
    private void SendChallenge(IPEndPoint target, byte kind, ulong echo)
    {
        Span<byte> body = stackalloc byte[16];
        do { RandomNumberGenerator.Fill(body[..8]); }
        while (BinaryPrimitives.ReadUInt64LittleEndian(body) == 0);
        BinaryPrimitives.WriteUInt64LittleEndian(body[8..], echo);
        if (Send(target, kind, body))
            _pending[_cursor++ & 7] = new(BinaryPrimitives.ReadUInt64LittleEndian(body), target,
                Environment.TickCount64 + ExpiryMs);
    }

    private bool ConsumeEcho(ulong echo, IPEndPoint source, long now)
    {
        if (echo == 0) return false;
        for (int i = 0; i < _pending.Length; i++)
        {
            var c = _pending[i];
            if (c.Token != echo || c.Expires <= now || !c.Endpoint.Equals(source)) continue;
            _pending[i] = default;
            return true;
        }
        return false;
    }

    private bool Live => !_disposed && _tcp.IsConnected;
    private bool Verified => Live && _verified != null && Environment.TickCount64 < _validUntil;
    internal bool IsActive { get { lock (_gate) return Verified; } }

    internal void Probe()
    {
        lock (_gate)
            if (Live) SendChallenge(_remote, ProbeKind, _echo);
    }

    internal bool TrySend(byte[] payload)
    {
        lock (_gate)
        {
            if (!Verified) return false;
            if (Send(_verified!, Motion, payload)) return true;
            _validUntil = 0;
            return false;
        }
    }

    internal byte[]? Receive(IPEndPoint from, ReadOnlySpan<byte> packet)
    {
        // The reverse proxy and the UDP relay need not share an IP. The ticket
        // and endpoint-bound challenge below still gate every payload.
        if (((!_server || !_tcp.IsWebSocket) && !Normalized(from.Address).Equals(_remote.Address)) ||
            (!_server && from.Port != _remote.Port) ||
            Id(packet) != TicketId) return null;
        byte kind = packet[0];
        if (_server ? kind != ProbeKind : kind is not (Motion or Challenge or Confirmed)) return null;
        if (kind != Motion && packet.Length != ProbeSize) return null;
        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(packet[9..]);
        lock (_gate)
        {
            if (!Live || sequence <= _received || (kind == Motion && !Verified)) return null;
            int length = packet.Length - Overhead;
            Span<byte> body = stackalloc byte[length];
            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, !_server, sequence);
            try { _cipher.Decrypt(nonce, packet.Slice(Header, length), packet[^Tag..], body, packet[..Header]); }
            catch (CryptographicException) { return null; }
            _received = sequence;
            _tcp.Telemetry.RecordReceived(packet.Length, length);
            if (kind == Motion) return body.ToArray();
            long now = Environment.TickCount64;
            bool confirmed = ConsumeEcho(BinaryPrimitives.ReadUInt64LittleEndian(body[8..]), from, now);
            ulong token = BinaryPrimitives.ReadUInt64LittleEndian(body);
            if (_server)
            {
                if (confirmed)
                {
                    _verified = from;
                    _validUntil = now + ExpiryMs;
                }
                SendChallenge(from, Verified && from.Equals(_verified) ? Confirmed : Challenge, token);
            }
            else if (confirmed)
            {
                _echo = token;
                if (kind == Confirmed)
                {
                    _verified = _remote;
                    _validUntil = now + ExpiryMs;
                }
                else SendChallenge(_remote, ProbeKind, _echo);
            }
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _verified = null;
            _cipher.Dispose();
        }
    }
}
