namespace RimSphere.Protocol;

// Only presentation cues fit here. No job, verb or sound file is sent over the wire.
public enum ReplicaCue : byte { Sound, Loop, Swing, Hit, Animation, StopAnimation, Fire }

public sealed class ReplicaCueBudget
{
    public const int PerWindow = 12;
    public const int WindowMs = 150;
    public const int MaxDelayMs = 600;
    private readonly Dictionary<(byte, int, string, ushort, ushort), long> _recent = [];
    private long _start;
    private int _count;

    public static bool IsCue(MapDeltaEventKind kind) =>
        kind is MapDeltaEventKind.SoundCue or MapDeltaEventKind.PawnEffect;

    // Cap both directions. A single burst can contain many identical pellets
    // or several Harmony notifications for the same impact.
    public bool Accept(MapDeltaEvent ev, long now, int hostTick)
    {
        if ((uint)(hostTick - ev.IntValue) > 60 || ev.DefName.Length > 128) return false;
        bool valid = (ReplicaCue)ev.Flags switch
        {
            ReplicaCue.Sound or ReplicaCue.Loop => ev.Kind == MapDeltaEventKind.SoundCue && ev.DefName.Length != 0,
            ReplicaCue.Animation => ev.Kind == MapDeltaEventKind.PawnEffect && ev.ThingId > 0 && ev.DefName.Length != 0,
            ReplicaCue.Swing or ReplicaCue.Hit or ReplicaCue.Fire or ReplicaCue.StopAnimation =>
                ev.Kind == MapDeltaEventKind.PawnEffect && ev.ThingId > 0 && ev.DefName.Length == 0,
            _ => false
        };
        if (!valid) return false;
        if (now - _start >= WindowMs || now < _start)
        {
            _start = now;
            _count = 0;
            foreach (var (id, stamp) in _recent)
                if (now - stamp >= 45 || now < stamp) _recent.Remove(id);
        }
        if (_count >= PerWindow) return false;
        var key = (ev.Flags, ev.ThingId, ev.DefName, ev.CellX, ev.CellZ);
        if (_recent.TryGetValue(key, out var prior) && now - prior < 45) return false;
        _recent[key] = now;
        _count++;
        return true;
    }
}
