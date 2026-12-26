using RimSphere.Protocol;
using RimSphere.Transport;

namespace RimSphere.Server;

/// <summary>
/// Manages on-demand live-replica subscriptions so a host uploads ONE compressed delta stream
/// and the dedicated server fans it out to N viewers without multiplying host bandwidth.
/// </summary>
public sealed class ReplicaFanoutRouter
{
    private readonly object _lock = new();
    private readonly Dictionary<string, HashSet<string>> _viewersBySettlement = new(StringComparer.OrdinalIgnoreCase);

    public int Subscribe(string settlementKey, string viewerPlayerId, out bool becameActive)
    {
        lock (_lock)
        {
            if (!_viewersBySettlement.TryGetValue(settlementKey, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _viewersBySettlement[settlementKey] = set;
            }

            int before = set.Count;
            set.Add(viewerPlayerId);
            becameActive = before == 0 && set.Count > 0;
            return set.Count;
        }
    }

    public int Unsubscribe(string settlementKey, string viewerPlayerId, out bool becameInactive)
    {
        lock (_lock)
        {
            becameInactive = false;
            if (!_viewersBySettlement.TryGetValue(settlementKey, out var set))
                return 0;

            set.Remove(viewerPlayerId);
            if (set.Count == 0)
            {
                _viewersBySettlement.Remove(settlementKey);
                becameInactive = true;
                return 0;
            }
            return set.Count;
        }
    }

    public List<string> RemoveViewerEverywhere(string viewerPlayerId)
    {
        var becameEmpty = new List<string>();
        lock (_lock)
        {
            foreach (var kv in _viewersBySettlement.ToList())
            {
                if (kv.Value.Remove(viewerPlayerId) && kv.Value.Count == 0)
                {
                    _viewersBySettlement.Remove(kv.Key);
                    becameEmpty.Add(kv.Key);
                }
            }
        }
        return becameEmpty;
    }

    public List<string> GetViewers(string settlementKey)
    {
        lock (_lock)
        {
            return _viewersBySettlement.TryGetValue(settlementKey, out var set)
                ? set.ToList()
                : new List<string>();
        }
    }

    public bool HasViewer(string settlementKey, string viewerPlayerId)
    {
        lock (_lock)
            return _viewersBySettlement.TryGetValue(settlementKey, out var viewers) && viewers.Contains(viewerPlayerId);
    }

    /// <summary>Encodes &amp; compresses the delta batch ONCE and fans out identical bytes to all viewers.</summary>
    public int FanoutDelta(
        ReplicaDeltaBatchPacket delta,
        string senderPlayerId,
        Func<string, RimSphereConnection?> resolveConnection,
        Func<string, RimSphereConnection, bool>? previewOnly = null)
    {
        List<string> viewers = GetViewers(delta.SettlementKey);
        if (viewers.Count == 0) return 0;

        EncodedFrame preEncoded = FrameCodec.Encode(delta);
        int sent = 0;
        foreach (string viewerId in viewers)
        {
            if (string.Equals(viewerId, senderPlayerId, StringComparison.OrdinalIgnoreCase))
                continue;

            var conn = resolveConnection(viewerId);
            if (conn != null && (previewOnly?.Invoke(viewerId, conn) == true || conn.TryEnqueueEncoded(preEncoded)))
                sent++;
        }
        return sent;
    }
}
