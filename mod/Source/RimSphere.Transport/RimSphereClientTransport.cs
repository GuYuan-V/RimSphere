using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Channels;
using RimSphere.Protocol;

namespace RimSphere.Transport;

/// <summary>
/// Background-threaded client suitable for RimWorld's main thread.
/// Never blocks the Unity/Waylith render loop; incoming packets are drained on main thread via DrainEvents().
/// </summary>
public sealed class RimSphereClientTransport : IDisposable
{
    // A late socket completion, welcome, UDP callback or teardown can only
    // publish into its own session. This also isolates reconnects to the same IP.
    private sealed class Session(string endpoint, CancellationTokenSource? stop = null)
    {
        public volatile string Endpoint = endpoint;
        public volatile string Route = "";
        public volatile string MotionRoute = "未启用";
        public volatile string ResolvedEndpoint = string.Empty;
        public readonly CancellationTokenSource? Stop = stop;
        public readonly ConcurrentQueue<ClientTransportEvent> Events = new();
        public volatile RimSphereConnection? Connection;
        public volatile ReplicaDatagramClient? Motion;
        public volatile Channel<ReplicaMotionPreview>? Previews;
        public volatile int PingMs, PeakPingMs;

        public void Retire()
        {
            if (Stop == null) return;
            try { Stop.Cancel(); } catch (AggregateException) { }
            Stop.Dispose();
            Connection?.Close();
        }
    }

    private readonly object _sessionGate = new();
    private volatile Session _session = new(string.Empty);
    private readonly GameDiscovery _discovery;
    private readonly Func<SocketsHttpHandler>? _webHandler;
    public RimSphereClientTransport() : this(new GameDiscovery()) { }
    internal RimSphereClientTransport(GameDiscovery discovery, Func<SocketsHttpHandler>? webHandler = null)
    {
        _discovery = discovery;
        _webHandler = webHandler;
    }

    public string Route => _session.Route;
    public string MotionRoute => _session.MotionRoute;
    public bool MotionAvailable => _session.Motion?.IsActive == true;
    public void DrainPreviews(Action<ReplicaMotionPreview> apply)
    {
        var session = _session;
        if (session.Previews is not { } link) return;
        long now = Environment.TickCount64;
        for (int i = 0; i < 12 && link.Reader.TryRead(out var update); i++)
        {
            if (session != _session) break;
            if (now - update.ReceivedMs < 650) apply(update);
        }
    }

    public bool IsConnected => _session.Connection?.IsConnected == true;
    public int PingMs => _session.PingMs;
    public int LastPingMs => PingMs;
    public int PeakPingMs => _session.PeakPingMs;
    public string Endpoint => _session.Endpoint;
    public string ResolvedEndpoint => _session.ResolvedEndpoint;
    public BandwidthSnapshot Telemetry => _session.Connection?.Telemetry.GetSnapshot() ?? default;

    public static string CanonicalIpEndpoint(System.Net.IPEndPoint? ep)
    {
        if (ep == null) return string.Empty;
        var ip = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
        return ServerAccounts.Address(ip.ToString(), ep.Port);
    }

    public void Connect(
        string host,
        int port,
        HelloPacket hello,
        bool requirePublicAddress = false,
        Func<string, (string PlayerId, string AuthToken)>? fallbackAccountLookup = null,
        bool secure = false)
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var input = new GameAddress(host, port, secure);
        var next = new Session(input.Key, cts);
        lock (_sessionGate)
        {
            var previous = _session;
            _session = next;
            previous.Retire();
        }
        _ = Task.Run(() => RunSessionAsync(next, input, hello, token, requirePublicAddress, fallbackAccountLookup));
    }

    public bool HoldReplicaCommands { get; set; }
    public bool Send(IPacket packet)
    {
        if (HoldReplicaCommands && packet is not (CoopJoinRequestPacket or ReplicaUnsubscribePacket))
            return false;
        return _session.Connection?.TryEnqueue(packet) == true;
    }

    public void DrainEvents(Action<ClientTransportEvent> handler, int maxPerTick = 64, bool recoverStale = false)
    {
        // Permit a larger batch of old deltas after a blocked game frame.
        // The inbox compacts them, but real actions still obey the regular budget.
        long start = Stopwatch.GetTimestamp();
        long cutoff = Environment.TickCount64 - 300;
        var session = _session;
        int processed = 0;
        while (processed < 1024)
        {
            if (processed >= maxPerTick && (!recoverStale || !session.Events.TryPeek(out var peek) ||
                peek.PacketData is not ReplicaDeltaBatchPacket { ReceivedAtMs: > 0 } d ||
                d.ReceivedAtMs > cutoff || d.HasRightPanelSync || d.CustomDeltaBlob.Length != 0)) break;
            if (!session.Events.TryDequeue(out var ev) || session != _session) break;
            handler(ev);
            processed++;
            if (recoverStale && (processed & 3) == 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 4) break;
        }
    }

    public void Disconnect(string reason = "Client disconnected")
    {
        lock (_sessionGate)
        {
            var previous = _session;
            if (previous.Stop == null) return;
            var idle = new Session(previous.Endpoint);
            idle.Events.Enqueue(ClientTransportEvent.Disconnected(reason));
            _session = idle;
            previous.Retire();
        }
    }

    // Keep a connection's send and receive loops in the same lifetime.
    private async Task RunSessionAsync(
        Session session,
        GameAddress input,
        HelloPacket hello,
        CancellationToken ct,
        bool requirePublicAddress,
        Func<string, (string PlayerId, string AuthToken)>? fallbackAccountLookup)
    {
        var (host, port, _) = input;
        TcpClient? tcp = null;
        RimSphereConnection? conn = null;
        using var motionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? setupMotion = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));

            var route = await _discovery.DiscoverAsync(input, requirePublicAddress,
                connectCts.Token).ConfigureAwait(false);
            var addresses = await _discovery.ResolveAsync(route.DialHost, requirePublicAddress, connectCts.Token).ConfigureAwait(false);
            route = await _discovery.SelectTransportAsync(route, addresses, connectCts.Token).ConfigureAwait(false);
            session.Route = route.Label;
            session.Endpoint = route.Service.Key;
            if (route.Service.Secure)
            {
                conn = await GameWebSocket.ConnectAsync(host, route.DialPort, addresses, connectCts.Token, _webHandler?.Invoke()).ConfigureAwait(false);
                // A discovered TLS endpoint never shares credentials with plain TCP or the proxy IP.
                if (!input.Secure)
                {
                    var account = fallbackAccountLookup?.Invoke(session.Endpoint);
                    if (!string.IsNullOrEmpty(account?.PlayerId)) hello.PlayerId = account.Value.PlayerId;
                    hello.AuthToken = account?.AuthToken ?? "";
                }
            }
            else
            {
                tcp = new TcpClient();
                await tcp.ConnectAsync(addresses, route.DialPort, connectCts.Token).ConfigureAwait(false);
                conn = new RimSphereConnection(tcp);
                tcp = null;
            }
            bool usedFakeIp = PublicRoomListing.IsFakeIp(conn.RemoteAddress.Address);
            if (!usedFakeIp && !route.ViaSrv && !route.Service.Secure)
            {
                string resolved = CanonicalIpEndpoint(conn.RemoteAddress);
                session.ResolvedEndpoint = resolved;
                if (string.IsNullOrEmpty(hello.AuthToken) && fallbackAccountLookup != null && !string.IsNullOrEmpty(resolved))
                {
                    var fallback = fallbackAccountLookup(resolved);
                    if (!string.IsNullOrEmpty(fallback.AuthToken) &&
                        (string.IsNullOrEmpty(hello.PlayerId) ||
                         string.Equals(fallback.PlayerId, hello.PlayerId, StringComparison.OrdinalIgnoreCase)))
                    {
                        hello.PlayerId = fallback.PlayerId;
                        hello.AuthToken = fallback.AuthToken;
                    }
                }
            }
            lock (_sessionGate)
            {
                if (session != _session || ct.IsCancellationRequested) return;
                session.Connection = conn;
                session.Events.Enqueue(ClientTransportEvent.Connected(session.Endpoint));
            }
            conn.TryEnqueue(hello);
            bool heartbeatStarted = false;
            bool receivedAnyPacket = false;

            while (!ct.IsCancellationRequested && conn.IsConnected)
            {
                IPacket? packet = await conn.ReadNextPacketAsync(ct).ConfigureAwait(false);
                if (packet == null || ct.IsCancellationRequested)
                    break;
                receivedAnyPacket = true;

                if (packet is PongPacket pong)
                {
                    // Report the actual round trip including any send wait, without
                    // averaging away network stalls or waiting for a Unity update.
                    int rtt = (int)Math.Clamp(MonotonicMs() - pong.EchoTimestampMs, 0, int.MaxValue);
                    session.PingMs = rtt;
                    if (rtt > session.PeakPingMs) session.PeakPingMs = rtt;
                    continue;
                }

                if (packet is PingPacket ping)
                {
                    conn.TryEnqueue(new PongPacket { EchoTimestampMs = ping.TimestampMs });
                    continue;
                }

                if (packet is ReplicaDeltaBatchPacket delta)
                    delta.ReceivedAtMs = Environment.TickCount64;
                else if (packet is WelcomePacket welcome && !heartbeatStarted)
                {
                    heartbeatStarted = true;
                    _ = HeartbeatLoopAsync(session, conn, ct);
                    if (hello.SupportsMotionPreview && welcome.MotionTicket.Length > 0)
                    {
                        setupMotion = StartMotionAsync(session, route, conn, welcome.MotionTicket, requirePublicAddress, motionCts.Token);
                        welcome.MotionTicket = [];
                    }
                    else if (hello.SupportsMotionPreview) session.MotionRoute = "服务器未启用";
                }
                session.Events.Enqueue(ClientTransportEvent.Packet(packet));
            }

            if (!ct.IsCancellationRequested)
            {
                if (!receivedAnyPacket && usedFakeIp)
                {
                    session.Events.Enqueue(ClientTransportEvent.Disconnected(
                        $"握手未完成。检测到 {host} 使用 Fake-IP，请检查代理分流。橙云入口可填 wss://{host}。"));
                }
                else if (!receivedAnyPacket)
                {
                    session.Events.Enqueue(ClientTransportEvent.Disconnected(
                        "握手未完成。请检查游戏端口，使用橙云时请确认已配置 /rimsphere 的 WebSocket 转发。"));
                }
                else
                {
                    session.Events.Enqueue(ClientTransportEvent.Disconnected("连接已由服务器关闭。"));
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
            {
                session.Events.Enqueue(ClientTransportEvent.Disconnected(
                    $"连接 {session.Endpoint} 超时。请检查游戏端口、SRV 或 WSS 反向代理配置。"));
            }
        }
        catch (System.Net.WebSockets.WebSocketException ex) when (conn == null)
        {
            if (!ct.IsCancellationRequested)
                session.Events.Enqueue(ClientTransportEvent.Disconnected(
                    $"WSS 连接失败（{session.Route}）。请检查证书及 /rimsphere 到游戏端口的 WebSocket 转发。未降级为明文连接。" +
                    (ex.InnerException?.Message ?? ex.Message)));
        }
        catch (SocketException sockEx)
        {
            if (!ct.IsCancellationRequested)
            {
                string reason = sockEx.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => $"连接被拒绝：目标未开启服务端或端口 {port} 未监听",
                    SocketError.TimedOut => "连接超时：目标主机无响应",
                    SocketError.HostUnreachable or SocketError.NetworkUnreachable => "目标网络不可达，请检查局域网或 EasyTier/VPN 连接",
                    SocketError.HostNotFound => "无法解析主机地址",
                    _ => sockEx.Message
                };
                session.Events.Enqueue(ClientTransportEvent.Disconnected($"{reason} ({sockEx.SocketErrorCode})"));
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                session.Events.Enqueue(ClientTransportEvent.Disconnected(ex.Message));
        }
        finally
        {
            tcp?.Dispose();
            session.Connection = null;
            motionCts.Cancel();
            if (setupMotion != null) await setupMotion.ConfigureAwait(false);
            if (session.Motion is { } motion) await motion.DisposeAsync().ConfigureAwait(false);
            session.Motion = null;
            session.Previews = null;
            if (conn != null)
                await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    // A slow or missing UDP DNS record must never hold up Hello, chat or snapshots.
    private async Task StartMotionAsync(Session session, GameRoute route, RimSphereConnection conn,
        byte[] ticket, bool publicOnly, CancellationToken ct)
    {
        session.MotionRoute = "查找中";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var (destination, viaSrv) = await route.MotionEndpointAsync(conn.RemoteAddress, _discovery,
                publicOnly, timeout.Token).ConfigureAwait(false);
            if (destination == null)
            {
                session.MotionRoute = "无 UDP 入口";
                return;
            }
            ct.ThrowIfCancellationRequested();
            var previews = Channel.CreateBounded<ReplicaMotionPreview>(new BoundedChannelOptions(12)
            {
                SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
            });
            session.Motion = new ReplicaDatagramClient(conn, ticket, bytes =>
            {
                if (ReplicaMotionPreview.Decode(bytes, Environment.TickCount64) is { } sample)
                    previews.Writer.TryWrite(sample);
            }, destination);
            session.Previews = previews;
            session.MotionRoute = viaSrv ? $"SRV · {destination.Port}" : $"直连 · {destination.Port}";
        }
        catch (Exception) { session.MotionRoute = "UDP 不可用"; }
    }

    private static long MonotonicMs() => (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;

    private static async Task HeartbeatLoopAsync(Session session, RimSphereConnection conn, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && conn.IsConnected)
            {
                conn.TryEnqueue(new PingPacket
                {
                    TimestampMs = MonotonicMs(),
                    ReportedPingMs = Math.Min(9999, session.PingMs)
                });
                await Task.Delay(ProtocolConstants.HeartbeatIntervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose() => Disconnect("Disposed");
}

public enum ClientTransportEventKind : byte
{
    Connected,
    Packet,
    Disconnected
}

public readonly record struct ClientTransportEvent(
    ClientTransportEventKind Kind,
    IPacket? PacketData,
    string Message)
{
    public static ClientTransportEvent Connected(string endpoint) => new(ClientTransportEventKind.Connected, null, endpoint);
    public static ClientTransportEvent Packet(IPacket packet) => new(ClientTransportEventKind.Packet, packet, string.Empty);
    public static ClientTransportEvent Disconnected(string reason) => new(ClientTransportEventKind.Disconnected, null, reason);
}
