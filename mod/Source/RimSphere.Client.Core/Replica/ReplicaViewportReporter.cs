using RimSphere.Protocol;
using RimWorld.Planet;
using Verse;

namespace RimSphere.Client.Replica;

// One instance per approved snapshot. Report map cells, never pixels or camera input.
internal sealed class ReplicaViewportReporter(string key, uint snapshot)
{
    private CellRect _sent = CellRect.Empty;
    private long _nextAttempt, _refresh;
    private bool _warned;
    private bool _enabled = true;
    internal string Status => !_enabled
        ? (_sent.IsEmpty ? RimText.Get("已关闭，使用全图") : RimText.Get("正在请求全图更新"))
        : _sent.IsEmpty ? RimText.Get("已开启，暂未上报视野") :
            string.Format(RimText.Get("已上报 {0} × {1} 格，房主按队友视野合并更新"), _sent.Width, _sent.Height);

    // Report the visible region when the camera changes.
    internal void Tick(bool ready)
    {
        long now = Environment.TickCount64;
        if (_enabled != RimSphereMod.Settings.EnableViewportCache)
        {
            _enabled = RimSphereMod.Settings.EnableViewportCache;
            // Do not throttle an explicit opt-out or reuse the last camera
            // when re-enabled. Keep _sent until the release is actually sent.
            _nextAttempt = _refresh = 0;
        }
        if (!_enabled && _sent.IsEmpty) return;
        if (now < _nextAttempt) return;
        CellRect view = CellRect.Empty;
        try
        {
            if (_enabled && ready && RimSphereRuntime.ActiveMode == PlayMode.PureCoop &&
                string.Equals(ReplicaClientManager.ActiveSettlementKey, key, StringComparison.OrdinalIgnoreCase) &&
                Find.CurrentMap is { } map && ReplicaClientManager.CurrentReplica(map) &&
                (!WorldRendererUtility.WorldRendered || WorldRendererUtility.WorldBackgroundNow) &&
                Find.CameraDriver is { } camera)
                view = Clip(camera.CurrentViewRect, map.Size);
        }
        catch (Exception ex)
        {
            // A camera mod may be between views. Release any prior restriction and retry later.
            _nextAttempt = now + 500;
            if (!_warned)
            {
                _warned = true;
                RimSphereLog.Warn("REPLICA", $"暂时无法读取镜头范围，恢复全图移动更新（{ex.GetType().Name}）。");
            }
        }

        if (view.IsEmpty ? _sent.IsEmpty : !_sent.IsEmpty && now < _refresh && Near(view, _sent))
            return;

        _nextAttempt = Math.Max(_nextAttempt, now + 80);
        var update = new ReplicaViewportPacket { SettlementKey = key, SnapshotId = snapshot, Active = !view.IsEmpty };
        if (update.Active)
        {
            update.MinX = (ushort)view.minX;
            update.MinZ = (ushort)view.minZ;
            update.MaxX = (ushort)view.maxX;
            update.MaxZ = (ushort)view.maxZ;
        }
        try
        {
            if (!RimSphereRuntime.Transport.Send(update)) return;
        }
        catch (Exception ex)
        {
            // Leave the last accepted bounds untouched. The host also expires stale reports.
            _nextAttempt = now + 500;
            if (!_warned)
            {
                _warned = true;
                RimSphereLog.Warn("REPLICA", $"镜头范围暂时无法发送，稍后重试（{ex.GetType().Name}）。");
            }
            return;
        }
        _sent = view;
        _refresh = now + 1000;
    }

    private static CellRect Clip(CellRect view, IntVec3 size)
    {
        if (size.x is <= 0 or > 65536 || size.z is <= 0 or > 65536) return CellRect.Empty;
        view.minX = Math.Max(0, view.minX);
        view.minZ = Math.Max(0, view.minZ);
        view.maxX = Math.Min(size.x - 1, view.maxX);
        view.maxZ = Math.Min(size.z - 1, view.maxZ);
        return view;
    }

    // Compare to the last successful send so that one-cell pans accumulate.
    private static bool Near(CellRect a, CellRect b) =>
        Math.Abs(a.minX - b.minX) < 2 && Math.Abs(a.maxX - b.maxX) < 2 &&
        Math.Abs(a.minZ - b.minZ) < 2 && Math.Abs(a.maxZ - b.maxZ) < 2;
}
