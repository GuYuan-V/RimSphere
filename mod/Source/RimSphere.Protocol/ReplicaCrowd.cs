namespace RimSphere.Protocol;

// Per-map admission of visitor details. A single simultaneous arrival can be
// larger than the profile event limit. Never acknowledge an unsent row.
// Movement, HP, despawn and faction-at-spawn travel independently.
public sealed class ReplicaCrowd
{
    private readonly Dictionary<int, (ulong Signature, int Faction, long Sent)> _sent = new();
    private long _prior = -1;
    private double _credit;
    private int _remaining;
    // Charge the variable-size contents too. Otherwise every bleeding pawn
    // bypasses the row limit and blocks movement on the reliable stream.
    private const int DetailBytesPerSecond = 16 * 1024;
    private double _bytes;

    public long LastSent(int id) => _sent.TryGetValue(id, out var value) ? value.Sent : long.MinValue;

    public void Begin(long now, int count, int remainingProfileBytes)
    {
        // Frame rate and damage frequency must not raise the background rate.
        var elapsed = _prior < 0 ? 300 : Math.Clamp(now - _prior, 0, 1000);
        _credit = Math.Min(48, _credit + elapsed * Math.Clamp(count / 7000d, .016, .048));
        _bytes = Math.Min(DetailBytesPerSecond, _bytes + elapsed * (DetailBytesPerSecond / 1000d));
        _prior = now;
        _remaining = remainingProfileBytes;
    }

    public bool ShouldSend(int id, ulong signature, int faction, bool urgent, bool focused = false)
    {
        if (_remaining < ReplicaPawns.MaxProfileBytes) return false;
        if (focused) return !_sent.TryGetValue(id, out var focus) || focus.Signature != signature ||
            faction != focus.Faction || _prior - focus.Sent >= 1000;
        if (_bytes <= 0) return false;
        if (!_sent.TryGetValue(id, out var last)) return urgent || _credit >= 1;
        if (signature != last.Signature || last.Faction != faction) return true;
        return _credit >= 1 && _prior - last.Sent >= 8000;
    }

    public void Commit(int id, ulong signature, int faction, int profileBytes, int held = 0, int conditions = 0)
    {
        _sent[id] = (signature, faction, _prior);
        _remaining -= profileBytes;
        _bytes -= 24 + (profileBytes * 4 + 2) / 3 + 28 * held + 36 * conditions;
        _credit = Math.Max(0, _credit - 1);
    }

    public void Prune(HashSet<int> live)
    {
        foreach (var id in _sent.Keys)
            if (!live.Contains(id)) _sent.Remove(id);
    }
}
