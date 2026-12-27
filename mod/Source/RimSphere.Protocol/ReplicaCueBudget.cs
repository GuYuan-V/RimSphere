namespace RimSphere.Protocol;

// Only presentation cues fit here. No job, verb or sound file is sent over the wire.
public enum ReplicaCue : byte { Sound, Loop, Swing, Hit, Animation, StopAnimation, Fire, Aim, StopAim }

public sealed class ReplicaCueBudget
{
    public const int PerWindow = 12;
    public const int EffectPerWindow = 48;
    public const int WindowMs = 150;
    public const int MaxDelayMs = 600;
    public const int EffectMaxDelayMs = 1500;
    private readonly Dictionary<(byte, int, string, ushort, ushort), long> _recent = [];
    private long _start;
    private int _soundCount;
    private int _effectCount;

    public static bool IsCue(MapDeltaEventKind kind) =>
        kind is MapDeltaEventKind.SoundCue or MapDeltaEventKind.PawnEffect;

    // Cap both directions with separate budgets so audio never starves combat visuals.
    public bool Accept(MapDeltaEvent ev, long now, int hostTick)
    {
        bool isSound = ev.Kind == MapDeltaEventKind.SoundCue;
        uint maxAgeTicks = isSound ? 60u : 240u;
        if ((uint)(hostTick - ev.IntValue) > maxAgeTicks || ev.DefName.Length > 128) return false;
        bool valid = (ReplicaCue)ev.Flags switch
        {
            ReplicaCue.Sound or ReplicaCue.Loop => isSound && ev.DefName.Length != 0,
            ReplicaCue.Animation => ev.Kind == MapDeltaEventKind.PawnEffect && ev.ThingId > 0 && ev.DefName.Length != 0,
            ReplicaCue.Swing or ReplicaCue.Hit or ReplicaCue.Fire or ReplicaCue.StopAnimation
                or ReplicaCue.Aim or ReplicaCue.StopAim =>
                ev.Kind == MapDeltaEventKind.PawnEffect && ev.ThingId > 0 && ev.DefName.Length == 0,
            _ => false
        };
        if (!valid) return false;
        if (now - _start >= WindowMs || now < _start)
        {
            _start = now;
            _soundCount = 0;
            _effectCount = 0;
            foreach (var (id, stamp) in _recent)
                if (now - stamp >= 45 || now < stamp) _recent.Remove(id);
        }
        if (isSound)
        {
            if (_soundCount >= PerWindow) return false;
        }
        else if (_effectCount >= EffectPerWindow)
        {
            return false;
        }
        var key = (ev.Flags, ev.ThingId, ev.DefName, ev.CellX, ev.CellZ);
        if (_recent.TryGetValue(key, out var prior) && now - prior < 45) return false;
        _recent[key] = now;
        if (isSound) _soundCount++;
        else _effectCount++;
        return true;
    }
}
