using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace LocalCoopLab;

internal sealed record LinkSettings(int DelayMs, int JitterMs, int LossPercent, int Kbps,
    int? DownloadKbps = null)
{
    // Existing profiles use one limit for both directions. An explicit zero
    // disables throttling for the selected direction, even when the other is slow.
    internal int Rate(bool downstream) => downstream ? DownloadKbps ?? Kbps : Kbps;

    internal LinkSettings Validate()
    {
        if (DelayMs is < 0 or > 2000) throw new ArgumentOutOfRangeException(nameof(DelayMs));
        if (JitterMs is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(JitterMs));
        if (LossPercent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(LossPercent));
        static bool Invalid(int value) => value != 0 && value is < 64 or > 100000;
        if (Invalid(Kbps)) throw new ArgumentOutOfRangeException(nameof(Kbps));
        if (DownloadKbps is int download && Invalid(download))
            throw new ArgumentOutOfRangeException(nameof(DownloadKbps));
        return this;
    }
}

// One guest at a time. Both protocols use the same front port and a fixed
// loopback destination. The relay neither reads nor rewrites game messages.
internal sealed class LoopbackLink : IAsyncDisposable
{
    // Keep the random draw, not a fixed deadline. A slider change can affect a
    // block already waiting for delivery without rerolling jitter on each poll.
    private readonly record struct Block(ReadOnlyMemory<byte> Bytes, long Received, double Noise,
        IPEndPoint? DatagramTo = null, int LossDraw = 100);
    private readonly TcpListener _listener;
    private readonly UdpClient _udp;
    private readonly IPEndPoint _server;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private Task? _dispose;
    private readonly int _seed;
    private LinkSettings _settings;
    private long _resumeAt, _dropped, _forwarded, _tcpBytes;
    private long _upload, _download;
    private bool _connected;

    public int Port { get; }
    public long UdpDropped => Interlocked.Read(ref _dropped);
    public long UdpForwarded => Interlocked.Read(ref _forwarded);
    public long TcpBytes => Interlocked.Read(ref _tcpBytes);
    public long UploadBytes => Interlocked.Read(ref _upload);
    public long DownloadBytes => Interlocked.Read(ref _download);
    public bool GuestConnected => Volatile.Read(ref _connected);
    public LinkSettings Settings => Volatile.Read(ref _settings);
    private static long Now => (long)(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));

    public void Configure(LinkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Volatile.Write(ref _settings, settings.Validate());
    }

    // Rates are decimal kbit/s per direction; zero means unlimited.
    public LoopbackLink(int serverPort, int oneWayMs, int jitterMs, int udpLossPercent,
        int kilobitsPerSecond, int seed = 7, int listenPort = 0)
    {
        if (serverPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(serverPort));
        if (listenPort is < 0 or > 65535 || listenPort == serverPort) throw new ArgumentOutOfRangeException(nameof(listenPort));
        _settings = new LinkSettings(oneWayMs, jitterMs, udpLossPercent, kilobitsPerSecond).Validate();
        _seed = seed;
        _server = new(IPAddress.Loopback, serverPort);
        // The ephemeral TCP port allocator doesn't check UDP reservations.
        for (int attempt = 0; ; attempt++)
        {
            _listener = new(IPAddress.Loopback, listenPort) { ExclusiveAddressUse = true };
            _udp = new(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
            try
            {
                _listener.Start(1);
                var front = (IPEndPoint)_listener.LocalEndpoint;
                Port = front.Port;
                if (Port == serverPort) throw new SocketException((int)SocketError.AddressAlreadyInUse);
                _udp.Client.Bind(front);
                break;
            }
            catch (SocketException)
            {
                _udp.Dispose();
                _listener.Stop();
                if (listenPort != 0 || attempt >= 15) throw;
            }
        }
        // A GUI may create us from its UI thread. Painting and dragging sliders
        // must not serialize the packet pumps onto the window's message loop.
        _worker = Task.Run(() => Run(_stop.Token));
    }

    public void PauseDownstream(int ms)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ms);
        Volatile.Write(ref _resumeAt, Now + ms);
    }

    private async Task Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var client = await _listener.AcceptTcpClientAsync(stop);
            using var server = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
            try
            {
                client.NoDelay = true;
                await server.ConnectAsync(_server, stop);
                Volatile.Write(ref _connected, true);
                var ct = session.Token;
                var up = Channel.CreateBounded<Block>(64);
                var down = Channel.CreateBounded<Block>(64);
                var fromClient = ReadTcp(client.GetStream(), up.Writer, false, new(_seed), ct);
                var fromServer = ReadTcp(server.GetStream(), down.Writer, true, new(_seed + 1), ct);
                var datagrams = ReadUdp(up.Writer, down.Writer, ct);
                var toServer = Write(server.GetStream(), up.Reader, false, ct);
                var toClient = Write(client.GetStream(), down.Reader, true, ct);
                // An EOF completes the corresponding queue. Drain it before closing.
                await Task.WhenAny(toServer, toClient, datagrams);
                session.Cancel();
                await Task.WhenAll(fromClient, fromServer, datagrams, toServer, toClient);
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
                // Allow the guest to reconnect to the same local test address.
            }
            finally { Volatile.Write(ref _connected, false); }
        }
    }

    private async Task ReadTcp(NetworkStream source, ChannelWriter<Block> queue, bool downstream,
        Random rng, CancellationToken ct)
    {
        // Keep queueing delay bounded even at low rates. A full queue slows
        // the TCP reader; UDP cannot apply backpressure and drops instead.
        static int Size(int kbps) => kbps == 0 ? 8192 : Math.Clamp(kbps * 6, 256, 8192);
        try
        {
            while (true)
            {
                byte[] bytes = new byte[Size(Settings.Rate(downstream))];
                int n = await source.ReadAsync(bytes, ct);
                if (n == 0) break;
                // The speed may have changed while the socket was idle.
                int size = Size(Settings.Rate(downstream));
                long received = Now;
                for (int i = 0; i < n; i += size)
                    await queue.WriteAsync(new(bytes.AsMemory(i, Math.Min(n - i, size)), received,
                        rng.NextDouble() * 2 - 1), ct);
            }
        }
        finally { queue.TryComplete(); }
    }

    private async Task ReadUdp(ChannelWriter<Block> up, ChannelWriter<Block> down, CancellationToken ct)
    {
        var rng = new Random(_seed + 2);
        IPEndPoint? guest = null;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try { packet = await _udp.ReceiveAsync(ct); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { continue; }
            if (!packet.RemoteEndPoint.Address.Equals(IPAddress.Loopback)) continue;
            bool downstream = packet.RemoteEndPoint.Equals(_server);
            if (!downstream) guest ??= packet.RemoteEndPoint;
            if (guest == null || (!downstream && !guest.Equals(packet.RemoteEndPoint))) continue;
            int roll = rng.Next(100);
            if ((downstream && Now < Volatile.Read(ref _resumeAt)) || roll < Settings.LossPercent ||
                !(downstream ? down : up).TryWrite(new(packet.Buffer, Now, rng.NextDouble() * 2 - 1,
                    downstream ? guest : _server, roll)))
                Interlocked.Increment(ref _dropped);
        }
    }

    private async Task Write(NetworkStream stream, ChannelReader<Block> queue, bool downstream, CancellationToken ct)
    {
        double next = 0;
        await foreach (var block in queue.ReadAllAsync(ct))
        {
            // Propagation is pipelined. Only serialization time accumulates, with
            // TCP and UDP sharing one bandwidth budget in each direction.
            double available = Math.Max(next, Now - 16);
            while (true)
            {
                var settings = Settings;
                long now = Now;
                long resume = downstream ? Volatile.Read(ref _resumeAt) : 0;
                // Discard stale UDP behind a stalled TCP block as well. It may
                // already be in our queue when the simulated outage starts.
                if (block.DatagramTo != null && (block.Received < resume || block.LossDraw < settings.LossPercent))
                {
                    Interlocked.Increment(ref _dropped);
                    break;
                }
                double due = block.Received + Math.Max(0, settings.DelayMs + block.Noise * settings.JitterMs);
                int kbps = settings.Rate(downstream);
                double cost = kbps == 0 ? 0 : block.Bytes.Length * 8d / kbps;
                double deadline = Math.Max(Math.Max(available, due), resume) + cost;
                if (deadline > now)
                {
                    // Re-evaluate even a multi-second wait when the GUI changes.
                    await Task.Delay((int)Math.Min(Math.Ceiling(deadline - now), 25), ct);
                    continue;
                }
                next = deadline;
                if (block.DatagramTo == null)
                {
                    await stream.WriteAsync(block.Bytes, ct);
                    Interlocked.Add(ref _tcpBytes, block.Bytes.Length);
                }
                else
                {
                    try
                    {
                        await _udp.SendAsync(block.Bytes, block.DatagramTo, ct);
                        Interlocked.Increment(ref _forwarded);
                    }
                    catch (SocketException)
                    {
                        Interlocked.Increment(ref _dropped);
                        break;
                    }
                }
                if (downstream) Interlocked.Add(ref _download, block.Bytes.Length);
                else Interlocked.Add(ref _upload, block.Bytes.Length);
                break;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_stop) return new(_dispose ??= DisposeCore());
    }

    private async Task DisposeCore()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try { await _worker.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            _listener.Stop();
            _udp.Dispose();
            _stop.Dispose();
        }
    }
}
