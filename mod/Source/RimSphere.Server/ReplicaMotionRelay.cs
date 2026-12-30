using RimSphere.Protocol;

namespace RimSphere.Server;

// State belongs to one authorized viewer of one snapshot. The ordinary stream
// still carries every change except redundant in-between walking coordinates.
public sealed class ReplicaMotionRelay
{
    private readonly record struct Pose(byte Flags, byte Rotation, byte Health, byte Mood,
        int Path, float DestX, float DestZ, bool HasRoute);
    private readonly Dictionary<int, (long Time, Pose State)> _recent = new();
    // The reliable checkpoint cache is invalidated by custom deltas, often
    // every frame during gunfire. It cannot double as a measure of load.
    private readonly HashSet<int> _windowActors = [];
    private long _windowStart, _lastSample, _crowdAt;
    private byte? _speed;
    private long _lastPreview;
    private string _key = "";
    public uint Snapshot { get; private set; }

    public void Reset(string key = "", uint snapshot = 0)
    {
        _recent.Clear();
        ResetPreview();
        _speed = null;
        _key = key;
        Snapshot = snapshot;
    }

    public bool Matches(string key) =>
        Snapshot != 0 && StringComparer.OrdinalIgnoreCase.Equals(_key, key);

    private void ResetPreview()
    {
        _windowActors.Clear();
        _windowStart = _lastSample = _crowdAt = _lastPreview = 0;
    }

    // Both paths share the viewer's downlink. During a large battle a reliable
    // frame is usually required anyway (hits, projectiles, starts and stops).
    // Space only the optional duplicates. The caller still processes every
    // skipped preview through the ordinary reliable lane.
    public bool AllowPreview(ReplicaDeltaBatchPacket frame)
    {
        long now = frame.HostFrameMs;
        if (frame.HostTimeSpeed is not (> 0 and <= 4) || now <= 0)
        {
            ResetPreview();
            return false;
        }
        if (frame.PawnDeltas.Count == 0) return false;
        if (now < _lastSample) ResetPreview();
        _lastSample = now;
        if (_windowStart == 0 || now - _windowStart >= 400)
        {
            _windowStart = now;
            _windowActors.Clear();
        }
        // Staggered groups occupy several consecutive frames. Count unique
        // actors, not samples of the same few colonists. Keep storage bounded.
        bool dense = frame.PawnDeltas.Count >= ReplicaCrowdMotion.MinimumGroup;
        if (!dense)
            foreach (var p in frame.PawnDeltas)
                if (_windowActors.Add(p.ThingId) && _windowActors.Count >= ReplicaCrowdMotion.MinimumGroup)
                {
                    dense = true;
                    break;
                }
        if (dense)
        {
            _crowdAt = now;
            _windowActors.Clear();
            _windowStart = now;
        }
        int interval = frame.CombatVisuals.Count != 0 ? 250 : 160;
        if (_crowdAt > 0 && now - _crowdAt < 1000 && _lastPreview > 0 && now - _lastPreview < interval)
            return false;
        _lastPreview = now;
        return true;
    }

    // A positive result means that this sample is already on its way and
    // contains only expendable movement. Never thin a stop or a changed path.
    public bool CanSkipDuplicate(ReplicaDeltaBatchPacket frame, bool previewSent)
    {
        if (!Matches(frame.SettlementKey) || frame.TargetViewerId.Length != 0) return false;
        if (frame.CustomDeltaBlob.Length != 0 || _recent.Count > 4096) _recent.Clear();
        bool thin = previewSent && frame.HostFrameMs > 0 && frame.HostTimeSpeed is > 0 &&
            _speed == frame.HostTimeSpeed && frame.PawnDeltas.Count != 0 &&
            !frame.HasEnvSync && !frame.HasRightPanelSync && frame.ColonyStatus == null &&
            frame.Suppression == null && frame.Turrets == null && frame.WorkProgress == null &&
            frame.CustomDeltaBlob.Length == 0 && frame.CombatVisuals.Count == 0;
        _speed = frame.HostTimeSpeed;
        if (thin)
        {
            foreach (var p in frame.PawnDeltas)
            {
                if ((p.Flags & 8) == 0 || !_recent.TryGetValue(p.ThingId, out var prev) ||
                    frame.HostFrameMs - prev.Time is <= 0 or >= 180 || prev.State != Of(p))
                {
                    thin = false;
                    break;
                }
            }
        }
        if (!thin)
        {
            foreach (var p in frame.PawnDeltas)
                if ((p.Flags & 8) == 0) _recent.Remove(p.ThingId);
                else if (_recent.Count < 4096) _recent[p.ThingId] = (frame.HostFrameMs, Of(p));
        }
        return thin;
    }

    private static Pose Of(CompactPawnDelta p) =>
        new(p.Flags, p.Rotation, p.HealthPercent, p.MoodPercent, p.PathSignature, p.DestX, p.DestZ, p.WalkRoute != 0);
}
