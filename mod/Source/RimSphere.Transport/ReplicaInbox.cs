using RimSphere.Protocol;

namespace RimSphere.Transport;

/// <summary>
/// Reduce a burst within one game frame, before applying expensive pawn UI
/// updates. Keep the three most recent motion points for interpolation.
/// </summary>
public sealed class ReplicaInbox
{
    private readonly List<ReplicaDeltaBatchPacket> _waiting = new(48);
    private readonly List<ReplicaDeltaBatchPacket> _stale = new(128);
    private ReplicaItems? _items;
    private ReplicaCargo? _cargo;
    private bool _hasTables;
    public long Retired { get; private set; }
    private uint _last;
    public long Coalesced { get; private set; }
    public long SequenceGaps { get; private set; }
    public long QueueMs { get; private set; }
    public long PeakQueueMs { get; private set; }
    public long PeakIntervalMs { get; private set; }
    private long _received;

    public void Observe(ReplicaDeltaBatchPacket batch, long now)
    {
        long arrival = batch.ReceivedAtMs > 0 ? batch.ReceivedAtMs : now;
        QueueMs = Math.Max(0, now - arrival);
        PeakQueueMs = Math.Max(PeakQueueMs, QueueMs);
        if (_received > 0) PeakIntervalMs = Math.Max(PeakIntervalMs, arrival - _received);
        _received = arrival;
        int gap = unchecked((int)(batch.Sequence - _last));
        // Host and server can legitimately combine stale motion or filter
        // away an entire hostile update. This is not a TCP packet loss count.
        if (_last != 0 && gap > 1 && batch.TargetViewerId.Length == 0) SequenceGaps += gap - 1;
        _last = batch.Sequence;
    }

    public void ResetPeaks() => PeakQueueMs = PeakIntervalMs = 0;

    public void Add(ReplicaDeltaBatchPacket next, Action<ReplicaDeltaBatchPacket> apply, bool delayed = false)
    {
        // After a suspension, fold consecutive obsolete *state* updates before
        // touching the map. Never absorb object events, letters, or a new view.
        bool canRetire = delayed && !next.HasRightPanelSync && next.CustomDeltaBlob.Length == 0 &&
            next.ColonyStatus?.Bills?.Tables.Exists(static t => t.AcceptedRequest.Length > 0) != true;
        if (_stale.Count > 0)
        {
            var previous = _stale[^1];
            var page = next.ColonyStatus;
            if (!canRetire || _stale.Count >= 128 || next.SettlementKey != previous.SettlementKey ||
                next.TargetViewerId != previous.TargetViewerId || next.HostTimeSpeed != previous.HostTimeSpeed ||
                next.HostFrameMs < previous.HostFrameMs || _hasTables && page?.Bills?.Tables.Count > 0 ||
                (_items != null && page?.Items is { } items &&
                    (items.FirstId != _items.FirstId || items.LastId != _items.LastId)) ||
                (_cargo != null && page?.Cargo is { } cargo &&
                    (cargo.First != _cargo.First || cargo.Last != _cargo.Last)))
                FlushStale(apply);
        }
        if (canRetire)
        {
            if (_waiting.Count > 0) Flush(apply);
            _items ??= next.ColonyStatus?.Items;
            _cargo ??= next.ColonyStatus?.Cargo;
            _hasTables |= next.ColonyStatus?.Bills?.Tables.Count > 0;
            _stale.Add(next);
            return;
        }
        bool motion = next.PawnDeltas.Count > 0 && next.CustomDeltaBlob.Length == 0 &&
            !next.HasRightPanelSync && !next.HasEnvSync && next.ColonyStatus == null &&
            next.CombatVisuals.Count == 0 && next.Turrets == null && next.Suppression == null;
        if (_waiting.Count > 0)
        {
            var prior = _waiting[^1];
            if (!motion || _waiting.Count >= 48 || next.SettlementKey != prior.SettlementKey ||
                next.TargetViewerId != prior.TargetViewerId || next.HostTimeSpeed != prior.HostTimeSpeed ||
                next.HostFrameMs < prior.HostFrameMs)
                Flush(apply);
        }
        if (motion) _waiting.Add(next);
        else apply(next);
    }

    private void FlushStale(Action<ReplicaDeltaBatchPacket> apply)
    {
        if (_stale.Count == 0) return;
        try
        {
            Retired += _stale.Count - 1;
            apply(_stale.Count == 1 ? _stale[0] : ReplicaCatchUp.MergeForPlayback(_stale));
        }
        finally
        {
            _stale.Clear();
            _items = null;
            _cargo = null;
            _hasTables = false;
        }
    }

    public void Flush(Action<ReplicaDeltaBatchPacket> apply)
    {
        FlushStale(apply);
        if (_waiting.Count == 0) return;
        try
        {
            int keepFrom = _waiting.Count >= 6 ? _waiting.Count - 3 : 0;
            if (keepFrom > 0)
            {
                Coalesced += keepFrom - 1;
                apply(ReplicaCatchUp.MergeForPlayback(_waiting.Take(keepFrom)));
            }
            for (int i = keepFrom; i < _waiting.Count; i++) apply(_waiting[i]);
        }
        finally { _waiting.Clear(); }
    }
}
