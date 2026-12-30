namespace RimSphere.Protocol;

/// <summary>One map has one shared stream. A pawn gets the fastest rate requested
/// by any viewer. A missing camera must never leave that viewer on a slow stream.</summary>
public sealed class ReplicaViewportPolicy
{
    // The sampler compares against what it sent, not the previous observation.
    public readonly record struct PawnSignature(ushort QX, ushort QZ, byte Rot, byte Hp,
        byte MoodBucket, byte Flags, int PathSig, uint WalkRoute)
    {
        public bool SameState(PawnSignature last) => Rot == last.Rot && Hp == last.Hp &&
            MoodBucket == last.MoodBucket && Flags == last.Flags && PathSig == last.PathSig;
    }

    private readonly record struct View(uint Snapshot, long Stamp = 0, bool Active = false,
        int Left = 0, int Bottom = 0, int Right = 0, int Top = 0);

    private readonly Dictionary<string, View> _views = new(StringComparer.OrdinalIgnoreCase);
    private bool _enabled = true;
    private int _bandSlot;
    public bool UsingViews { get; private set; }
    public bool FullRefreshPending { get; private set; }

    public void SetBandSlot(int bandSlot) => _bandSlot = bandSlot > 0 ? bandSlot : 0;

    private int VerticalDistance(int z, int bottom, int top)
    {
        if (_bandSlot > 0)
        {
            int viewBand = bottom / _bandSlot;
            int cellBand = z / _bandSlot;
            if (cellBand <= viewBand)
            {
                int localZ = z % _bandSlot;
                int localBottom = bottom % _bandSlot;
                int localTop = top % _bandSlot;
                return Math.Max(localBottom - localZ, localZ - localTop);
            }
        }
        return Math.Max(bottom - z, z - top);
    }

    // Keep snapshot identities across a local toggle, but never reuse bounds
    // from before the toggle. Existing viewers can resume without reconnecting.
    public bool BeginSample(bool enabled, int viewers, long now)
    {
        if (_enabled != enabled)
        {
            _enabled = enabled;
            foreach (var (id, view) in _views.ToArray()) _views[id] = new(view.Snapshot);
        }
        if (!Ready(viewers, now)) Release();
        else UsingViews = true;
        return UsingViews;
    }

    private void Release()
    {
        // Even if the viewer immediately re-enables the setting, deliver one
        // authoritative position for every pawn before deferring movement again.
        FullRefreshPending |= UsingViews;
        UsingViews = false;
    }

    public void ConfirmFullRefresh() => FullRefreshPending = false;

    public void Expect(string viewer, uint snapshot) => _views[viewer] = new(snapshot);
    public void Remove(string viewer) => _views.Remove(viewer);

    public void Report(ReplicaViewportPacket packet, int width, int height, long now)
    {
        if (!_enabled || !_views.TryGetValue(packet.ViewerId, out var old) || old.Snapshot != packet.SnapshotId)
            return;
        bool valid = packet.Active && packet.MinX <= packet.MaxX && packet.MinZ <= packet.MaxZ &&
            packet.MaxX < width && packet.MaxZ < height;
        _views[packet.ViewerId] = new(old.Snapshot, now, valid,
            packet.MinX, packet.MinZ, packet.MaxX, packet.MaxZ);
        if (!valid) Release();
    }

    // Once per sample, not once per pawn. Guests refresh even a still camera every second.
    public bool Ready(int viewers, long now)
    {
        if (!_enabled || FullRefreshPending || viewers <= 0 || _views.Count != viewers) return false;
        foreach (var view in _views.Values)
            if (!view.Active || now - view.Stamp is < 0 or >= 3000) return false;
        return true;
    }

    public bool IsNearAnyView(int x, int z, int pad = 16)
    {
        if (!_enabled || !UsingViews || _views.Count == 0) return true;
        foreach (var view in _views.Values)
        {
            if (!view.Active) return true;
            if (x >= view.Left - pad && x <= view.Right + pad &&
                VerticalDistance(z, view.Bottom, view.Top) <= pad)
                return true;
        }
        return false;
    }

    // Bounds are inclusive. Use rectangular rings so zooming out protects the corners too.
    public int IntervalMs(int x, int z, byte flags)
    {
        // Only ordinary walking. Drafted, downed, dead and hostile actors stay at full rate.
        if (!_enabled || FullRefreshPending || (flags & 0x1f) != 8 || _views.Count == 0) return 0;
        int distance = int.MaxValue;
        foreach (var view in _views.Values)
        {
            if (!view.Active) return 0;
            int dx = Math.Max(view.Left - x, x - view.Right);
            int dz = VerticalDistance(z, view.Bottom, view.Top);
            distance = Math.Min(distance, Math.Max(dx, dz));
            if (distance <= 12) return 0;
        }
        // Nominal 50 ms samples, with room for timing jitter. Keep even the
        // farthest interval below the client's 400 ms network recovery trigger.
        return distance <= 28 ? 185 : distance <= 52 ? 235 : 330;
    }

    public static bool Defer(int interval, int previousInterval, long elapsed, int dx64, int dz64)
    {
        // Promote immediately on camera jumps and when crossing into a faster ring.
        // Also bound the unseen displacement at high game speeds or after teleports.
        return previousInterval > 0 && interval >= previousInterval && elapsed >= 0 && elapsed < interval &&
            Math.Abs(dx64) < 160 && Math.Abs(dz64) < 160;
    }
}
