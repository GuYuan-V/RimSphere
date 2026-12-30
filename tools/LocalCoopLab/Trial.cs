using System.Diagnostics;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;

namespace LocalCoopLab;

// No game process or save is required. Only the map and pawn observations are synthetic.
internal static class Trial
{
    private const string Home = "lab";
    private const uint Snapshot = 7;
    private const int Width = 200, Duration = 9000;

    private sealed class Peer : IDisposable
    {
        public readonly RimSphereClientTransport Link = new();
        private readonly List<IPacket> _received = [];

        public Peer(int port, string name) => Link.Connect("127.0.0.1", port, new HelloPacket
        {
            DisplayName = name, GameVersion = "1.7.5041", RequestedMode = PlayMode.PureCoop,
            SupportsMotionPreview = true, SupportsWalkRoutes = true
        });

        public void Send(IPacket packet)
        {
            if (!Link.Send(packet)) throw new IOException($"发送失败 {packet.Type}");
        }

        public void Drain(Action<IPacket> accept) => Link.DrainEvents(e =>
        {
            if (e.Kind == ClientTransportEventKind.Disconnected || e.PacketData is RejectPacket)
                throw new IOException("测试连接已断开或登录被拒绝");
            if (e.PacketData != null) accept(e.PacketData);
        }, 48, recoverStale: true);

        public async Task<T> Wait<T>(CancellationToken token, Func<T, bool>? match = null) where T : class, IPacket
        {
            while (true)
            {
                Drain(_received.Add);
                var found = _received.OfType<T>().FirstOrDefault(x => match == null || match(x));
                if (found != null)
                {
                    _received.Remove(found);
                    return found;
                }
                await Task.Delay(5, token);
            }
        }

        public void Dispose() => Link.Dispose();
    }

    private static ReplicaViewportPacket Camera(bool expanded) => new()
    {
        SettlementKey = Home, SnapshotId = Snapshot, Active = true, MinX = 12, MaxX = 85,
        MinZ = 25, MaxZ = expanded ? (ushort)180 : (ushort)55
    };

    private static async Task<string> Join(Peer host, Peer guest, CancellationToken token)
    {
        await host.Wait<WelcomePacket>(token);
        host.Send(new SettlementRegisterPacket { SettlementKey = Home, SettlementName = "Lab", TileId = 2, CoopOpen = true });
        await host.Wait<SettlementListPacket>(token, p => p.Settlements.Any(s => s.SettlementKey == Home));
        string id = (await guest.Wait<WelcomePacket>(token)).AssignedPlayerId;
        guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = Home, SupportsCompactRoutes = true });
        await host.Wait<CoopJoinRequestPacket>(token, p => p.RequesterPlayerId == id);
        host.Send(new CoopJoinDecisionPacket { TargetSettlementKey = Home, RequesterPlayerId = id, Approved = true });
        await guest.Wait<CoopJoinDecisionPacket>(token, p => p.Approved);
        await host.Wait<ReplicaStreamStatePacket>(token, p => p.TargetViewerId == id && p.AllowRouteCadence);
        var map = new MapSnapshotData
        {
            SettlementKey = Home, SizeX = Width, SizeZ = Width, HostTimeSpeed = 1,
            TerrainGrid = new ushort[Width * Width], RoofGrid = new ushort[Width * Width], FogGrid = new byte[Width * Width]
        };
        var chunks = MapSnapshotData.SplitIntoChunks(Home, id, Snapshot, map.Encode());
        chunks[^1].SupportsViewport = true;
        foreach (var chunk in chunks) host.Send(chunk);
        using var bytes = new MemoryStream();
        for (int i = 0; i < chunks.Count; i++)
        {
            var part = await guest.Wait<ReplicaSnapshotChunkPacket>(token, p => p.ChunkIndex == i);
            bytes.Write(part.ChunkBytes);
            if (i == chunks.Count - 1 && !part.SupportsViewport) throw new IOException("未协商镜头缓冲");
        }
        if (MapSnapshotData.Decode(bytes.ToArray()).SizeX != Width) throw new IOException("初始地图还原失败");
        while (!guest.Link.MotionAvailable) await Task.Delay(10, token);
        guest.Send(Camera(false));
        return id;
    }

    // Compare a pawn with a known straight path to one using only coordinates.
    private sealed class Walker
    {
        private readonly ReplicaWalkPlayback _walk = new();
        private float _x = 20.5f;
        private double _hold;
        public double PeakHold;
        public bool Stopped;
        public float X => _x;

        public void Push(long stamp, float x, float z, uint route, bool moving)
        {
            _walk.Push(stamp, x, z, _x, z, route, Width, Width, moving);
            if (!moving)
            {
                _walk.ConfirmStop(stamp);
                Stopped = true;
            }
        }

        public void Step(double shared, double dt, bool measuring)
        {
            if (!_walk.Track.HasSamples) return;
            if (_walk.NeedsRecovery) _walk.Recover(true); // The artificial test lane is clear.
            float next = _walk.Advance(shared, dt, false).X;
            _hold = measuring && !Stopped && Math.Abs(next - _x) < .00001f ? _hold + dt : 0;
            PeakHold = Math.Max(PeakHold, _hold);
            _x = next;
        }
    }

    // Run both endpoints against the same network profile.
    public static async Task<TrialResult> Run(RimSphereServerHost server, LoopbackLink link, LinkProfile profile, CancellationToken token)
    {
        using var host = new Peer(server.BoundPort, "Owner");
        using var guest = new Peer(link.Port, "Friend");
        string id = await Join(host, guest, token);
        var views = new ReplicaViewportPolicy();
        views.Expect(id, Snapshot);
        views.Report(await host.Wait<ReplicaViewportPacket>(token, p => p.ViewerId == id), Width, Width, 0);
        var route = new ReplicaWalkPolicy();
        Walker[] pawns = [new(), new()];
        var inbox = new ReplicaInbox();
        var playback = new ReplicaPlaybackClock();
        int next = 0, nextCamera = 1000, nextOrder = 0, near = 0, far = 0, saved = 0, previews = 0;
        int[] orders = [1500, 3450, 7400];
        Dictionary<string, int> pending = new();
        List<int> responses = [];
        int lastFar = -1, lastInterval = 0;
        long newest = 0, arrival = 0, maxGap = 0;
        bool interrupted = false, zoomed = false, returned = false, stopSent = false;
        var timer = Stopwatch.StartNew();
        double previous = 0;

        void Receive(long stamp, long time)
        {
            if (stamp <= newest) return;
            if (arrival != 0) maxGap = Math.Max(maxGap, time - arrival);
            playback.Receive(stamp, time, false);
            newest = stamp;
            arrival = time;
        }
        void Apply(ReplicaDeltaBatchPacket batch)
        {
            Receive(batch.HostFrameMs, batch.ReceivedAtMs);
            foreach (var p in batch.PawnDeltas)
                if (p.ThingId is 1 or 2)
                    pawns[p.ThingId - 1].Push(batch.HostFrameMs, p.X, p.Z, p.WalkRoute, (p.Flags & 8) != 0);
        }

        while (timer.ElapsedMilliseconds < Duration + 1700)
        {
            token.ThrowIfCancellationRequested();
            double elapsed = timer.Elapsed.TotalMilliseconds;
            int ms = (int)elapsed;
            if (profile.PauseMs > 0 && !interrupted && ms >= 3200)
            {
                link.PauseDownstream(profile.PauseMs);
                interrupted = true;
            }
            if (ms >= nextCamera)
            {
                guest.Send(Camera(ms is >= 6000 and < 7000));
                nextCamera += 1000;
            }
            if (nextOrder < orders.Length && ms >= orders[nextOrder])
            {
                string request = "order" + nextOrder++;
                pending.Add(request, ms);
                guest.Send(new RemoteCommandPacket { Kind = RemoteCommandKind.GotoCell, RequestId = request,
                    SettlementKey = Home, PawnIds = [1], ClickX = 55, ClickZ = 40 });
            }
            host.Drain(packet =>
            {
                if (packet is ReplicaViewportPacket view && view.ViewerId == id)
                {
                    views.Report(view, Width, Width, ms);
                    if (view.MaxZ == 180) zoomed = true;
                    else if (zoomed) returned = true;
                }
                if (packet is RemoteCommandPacket cmd && cmd.SenderPlayerId == id && cmd.MayControlHostPawns &&
                    cmd.Kind == RemoteCommandKind.GotoCell && cmd.PawnIds.SequenceEqual([1]))
                    host.Send(new RemoteReplyPacket { SettlementKey = Home, RequestId = cmd.RequestId,
                        TargetPlayerId = id, Success = true });
            });
            if (ms >= next && !stopSent)
            {
                int t = Math.Min(Duration, next);
                stopSent = t == Duration;
                float x = MathF.Round((20.5f + t * .004f) * 64) / 64;
                var frame = new ReplicaDeltaBatchPacket { SettlementKey = Home, HostTimeSpeed = 1,
                    HostFrameMs = 10000 + t, HostTicksGame = t * 60 / 1000, Sequence = (uint)(t / 50 + 1) };
                var path = ReplicaWalkRoute.Start((int)(x + .5f) - (int)x, 0);
                for (int s = 0; s < 6; s++) path = ReplicaWalkRoute.Append(path, 1, 0);
                var action = route.Sample(frame.HostFrameMs, x, 40.5f, stopSent ? 0 : path, stopSent, 1, 1, 0);
                int interval = views.Ready(1, ms) && !stopSent ? views.IntervalMs((int)x, 130, 8) : 0;
                bool defer = lastFar >= 0 && ReplicaViewportPolicy.Defer(interval, lastInterval,
                    t - lastFar, (int)((t - lastFar) * .256), 0);
                if (!defer) (lastFar, lastInterval) = (t, interval);
                for (int i = 1; i <= 32; i++)
                {
                    if (i == 1 && !action.Send) continue;
                    if (i > 4 && defer) { saved++; continue; }
                    float z = i <= 4 ? 39.5f + i : 125.5f + i;
                    frame.PawnDeltas.Add(new CompactPawnDelta { ThingId = i, X = x, Z = z,
                        WalkRoute = i == 1 ? action.Route : 0, Flags = stopSent ? (byte)0 : (byte)8,
                        PathSignature = stopSent ? 0 : 1, HealthPercent = 100, DestX = 56.5f, DestZ = z });
                    if (i <= 4) near++; else far++;
                }
                host.Send(frame);
                next += 50;
            }
            guest.Drain(packet =>
            {
                if (packet is RemoteReplyPacket reply && reply.Success && pending.Remove(reply.RequestId, out int sent))
                    responses.Add(ms - sent);
                if (packet is not ReplicaDeltaBatchPacket batch) return;
                inbox.Observe(batch, Environment.TickCount64);
                inbox.Add(batch, Apply, inbox.QueueMs >= 300);
            });
            inbox.Flush(Apply);
            guest.Link.DrainPreviews(part =>
            {
                if (!part.Matches(Home, Snapshot)) return;
                previews++;
                Receive(part.HostMs, part.ReceivedMs);
                foreach (var p in part.Points)
                    if (p.Id is 1 or 2) pawns[p.Id - 1].Push(part.HostMs, p.X, p.Z, p.WalkRoute, true);
            });
            double dt = elapsed - previous;
            previous = elapsed;
            double shared = playback.Advance(dt);
            foreach (var pawn in pawns) pawn.Step(shared, dt, ms is >= 1000 and < Duration);
            await Task.Delay(8, token);
        }
        if (!zoomed || !returned || saved == 0 || previews == 0 || responses.Count != orders.Length ||
            pawns.Any(p => !p.Stopped || Math.Abs(p.X - 56.5f) > .02f) || !guest.Link.IsConnected ||
            (profile.PauseMs > 0 && maxGap < profile.PauseMs - 250))
            throw new IOException($"复核失败。镜头 {zoomed}/{returned}，省去 {saved}，快传 {previews}，指令 {responses.Count}，" +
                $"终点 {pawns[0].X}/{pawns[1].X}，最长间隔 {maxGap} ms");
        return new(profile, responses.Max(), guest.Link.PeakPingMs, maxGap, pawns[0].PeakHold, pawns[1].PeakHold,
            previews, link.UdpDropped, link.UdpForwarded, link.TcpBytes, near, far, saved, responses.Count, pawns[0].X);
    }
}
