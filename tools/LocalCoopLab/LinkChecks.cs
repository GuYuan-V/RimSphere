using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RimSphere.Protocol;
using RimSphere.Transport;

namespace LocalCoopLab;

// Test live configuration changes over one loopback connection without launching the game.
internal static class LinkChecks
{
    public static async Task Run(CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = (IPEndPoint)listener.LocalEndpoint;
        await using var udp = new ReplicaDatagramServer(address);
        await using var link = new LoopbackLink(address.Port, 0, 0, 0, 64);
        using var guest = new TcpClient();
        await guest.ConnectAsync(IPAddress.Loopback, link.Port, ct);
        using var host = await listener.AcceptTcpClientAsync(ct);

        await CheckRates(link, guest.GetStream(), host.GetStream(), true, ct);
        await CheckRates(link, guest.GetStream(), host.GetStream(), false, ct);

        // Exercise the game's actual fast-path registration, expiry and renewal.
        await using var server = new RimSphereConnection(host);
        await using var client = new RimSphereConnection(guest);
        var ticket = udp.Register(server);
        if (ticket.Length == 0) throw new IOException("无法在临时端口启动快传，请重试。");
        var motion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Configure(new(25, 10, 0, 0));
        await using var preview = new ReplicaDatagramClient(client, ticket, bytes => motion.TrySetResult(bytes));
        while (!preview.IsActive) await Task.Delay(20, ct);
        long dropped = link.UdpDropped;
        link.Configure(link.Settings with { LossPercent = 100 });
        while (preview.IsActive || link.UdpDropped == dropped) await Task.Delay(20, ct);
        if (!client.TryEnqueue(new PingPacket { TimestampMs = 42 }) ||
            await server.ReadNextPacketAsync(ct) is not PingPacket { TimestampMs: 42 })
            throw new IOException("快传全部丢包时，主连接未能送达心跳。");
        Console.WriteLine("快传丢包设为 100% 后快传失效，原主连接仍可收发。");

        link.Configure(link.Settings with { LossPercent = 0 });
        while (!preview.IsActive) await Task.Delay(20, ct);
        byte[] payload = [7, 21, 42];
        if (!udp.TrySend(server, payload) || !(await motion.Task.WaitAsync(ct)).SequenceEqual(payload))
            throw new IOException("恢复快传后移动数据未能完整送达。");
        Console.WriteLine("丢包调回 0% 后同一连接恢复快传，数据核对通过。");
    }

    private static async Task CheckRates(LoopbackLink link, NetworkStream guest, NetworkStream host,
        bool releaseUpload, CancellationToken ct)
    {
        const int size = 16384;
        async Task<long> Transfer(NetworkStream source, NetworkStream target, int seed)
        {
            byte[] data = new byte[size], result = new byte[size];
            new Random(seed).NextBytes(data);
            var clock = Stopwatch.StartNew();
            await source.WriteAsync(data, ct);
            await target.ReadExactlyAsync(result, ct);
            if (!data.SequenceEqual(result)) throw new IOException("切换限速后数据不完整或顺序有误。");
            return clock.ElapsedMilliseconds;
        }

        long up = link.UploadBytes, down = link.DownloadBytes;
        link.Configure(new(0, 0, 0, 64));
        var upload = Transfer(guest, host, 1);
        var download = Transfer(host, guest, 2);
        // Wait for actual progress in both directions, then release only one side.
        while (link.UploadBytes == up || link.DownloadBytes == down) await Task.Delay(10, ct);
        link.Configure(releaseUpload ? new(0, 0, 0, 0, 64) : new(0, 0, 0, 64, 0));
        var ms = await Task.WhenAll(upload, download);
        while (link.UploadBytes < up + size || link.DownloadBytes < down + size) await Task.Delay(10, ct);
        if (!link.GuestConnected || link.UploadBytes != up + size || link.DownloadBytes != down + size ||
            link.TcpBytes != link.UploadBytes + link.DownloadBytes)
            throw new IOException("主连接或双向字节统计异常。");
        int slow = releaseUpload ? 1 : 0;
        // 16 KiB at 64 kbit/s takes ~2 s. Allow substantial scheduling jitter.
        if (ms[slow] < 1000 || ms[slow] <= ms[1 - slow] + 250)
            throw new IOException($"独立限速未按预期生效。上传 {ms[0]} ms，下载 {ms[1]} ms。");
        Console.WriteLine($"传输中取消{(releaseUpload ? "上传" : "下载")}限速，上传 {ms[0]} ms，下载 {ms[1]} ms，双向数据完整。");
    }
}
