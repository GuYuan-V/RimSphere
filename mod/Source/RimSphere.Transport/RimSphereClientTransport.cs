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
        public readonly string Endpoint = endpoint;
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
        Func<string, (string PlayerId, string AuthToken)>? fallbackAccountLookup = null)
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var next = new Session(ServerAccounts.Address(host, port), cts);
        lock (_sessionGate)
        {
            var previous = _session;
            _session = next;
            previous.Retire();
        }
        _ = Task.Run(() => RunSessionAsync(next, host, port, hello, token, requirePublicAddress, fallbackAccountLookup));
    }

    public bool Send(IPacket packet) => _session.Connection?.TryEnqueue(packet) == true;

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

    private async Task RunSessionAsync(
        Session session,
        string host,
        int port,
        HelloPacket hello,
        CancellationToken ct,
        bool requirePublicAddress,
        Func<string, (string PlayerId, string AuthToken)>? fallbackAccountLookup)
    {
        TcpClient? tcp = null;
        RimSphereConnection? conn = null;
        ReplicaDatagramClient? motion = null;
        Channel<ReplicaMotionPreview>? previews = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));

            tcp = new TcpClient();
            if (requirePublicAddress)
            {
                if (!PublicRoomListing.TryEndpoint(ServerAccounts.Address(host, port), out host, out _))
                    throw new InvalidOperationException("这个公开房间的地址无效。");
                var addresses = await System.Net.Dns.GetHostAddressesAsync(host, connectCts.Token).ConfigureAwait(false);
                var targets = addresses.Where(PublicRoomListing.IsPublic).ToArray();
                if (targets.Length == 0)
                {
                    if (addresses.Any(PublicRoomListing.IsFakeIp))
                        throw new InvalidOperationException($"检测到域名 {host} 被本机代理软件（TUN Fake-IP）接管。请在代理软件中将 {host} 设为直连，或暂时关闭代理后重试。");
                    throw new InvalidOperationException("该房间没有可连接的公网地址。");
                }
                await tcp.ConnectAsync(targets, port, connectCts.Token).ConfigureAwait(false);
            }
            else await tcp.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);

            conn = new RimSphereConnection(tcp);
            tcp = null; // Ownership transferred to RimSphereConnection.
            bool usedFakeIp = conn.RemoteAddress != null && PublicRoomListing.IsFakeIp(conn.RemoteAddress.Address);
            string fakeIpText = usedFakeIp ? conn.RemoteAddress!.Address.MapToIPv4().ToString() : string.Empty;
            if (!usedFakeIp)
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
                        try
                        {
                            previews = Channel.CreateBounded<ReplicaMotionPreview>(new BoundedChannelOptions(12)
                            {
                                SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
                            });
                            motion = new ReplicaDatagramClient(conn, welcome.MotionTicket, bytes =>
                            {
                                if (ReplicaMotionPreview.Decode(bytes, Environment.TickCount64) is { } sample)
                                    previews.Writer.TryWrite(sample);
                            });
                            if (!ct.IsCancellationRequested)
                            {
                                session.Previews = previews;
                                session.Motion = motion;
                            }
                        }
                        catch (Exception) { /* No datagram route: ordinary TCP remains complete. */ }
                        welcome.MotionTicket = [];
                    }
                }
                session.Events.Enqueue(ClientTransportEvent.Packet(packet));
            }

            if (!ct.IsCancellationRequested)
            {
                if (!receivedAnyPacket && usedFakeIp)
                {
                    session.Events.Enqueue(ClientTransportEvent.Disconnected(
                        $"握手未完成即断开：检测到域名 {host} 被本机代理软件（TUN Fake-IP {fakeIpText}）接管，请将该域名设为直连或暂时关闭代理后重试。"));
                }
                else if (!receivedAnyPacket)
                {
                    session.Events.Enqueue(ClientTransportEvent.Disconnected(
                        "握手未完成，连接已由服务器关闭（请检查端口是否正确；若使用 Cloudflare，游戏域名请关闭橙云代理并改为仅 DNS）。"));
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
                    $"连接 {host}:{port} 超时（10秒无响应）。请确认：1) 双方 EasyTier/局域网能互相 ping 通；2) 若开了 Clash/代理 TUN 模式，请将 {host} 网段设为直连/绕过；3) 房主防火墙已放行 TCP {port}。"));
            }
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
            session.Motion = null;
            session.Previews = null;
            if (motion != null)
                await motion.DisposeAsync().ConfigureAwait(false);
            if (conn != null)
                await conn.DisposeAsync().ConfigureAwait(false);
        }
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
