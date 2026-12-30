namespace RimSphere.Protocol;

/// <summary>
/// Interpolate the actual tick stamps at the same buffered host times as pawn playback.
/// Includes time-speed mods and slow hosts without assuming fixed ticks per frame.
/// </summary>
public sealed class ReplicaCombatTimeline
{
    public const int MaxActive = CombatVisualEvent.MaxPerBatch * 5;
    public readonly record struct Mark(CombatVisualEvent Fx, int EndTick);
    private readonly Queue<(double Ms, int Tick)> _frames = new();
    private readonly List<Mark> _marks = new();
    private uint _sequence;
    private int _tick;
    private int _pauseFloor;
    private double _ms;
    private double _rate = .06;
    private bool _paused;
    public IReadOnlyList<Mark> Marks => _marks;
    public double RenderTick { get; private set; }

    public void Receive(ReplicaDeltaBatchPacket batch, double hostMs) => TryReceive(batch, hostMs);

    // Immediate cues and buffered flight must agree on which frames are new.
    public bool TryReceive(ReplicaDeltaBatchPacket batch, double hostMs)
    {
        if (_frames.Count > 0 && unchecked((int)(batch.Sequence - _sequence)) <= 0) return false;
        _sequence = batch.Sequence;
        int tick = batch.HostTicksGame;
        if (_frames.Count > 0 && (hostMs < _ms || tick < _tick))
        {
            _frames.Clear();
            _marks.Clear();
            _pauseFloor = 0;
        }
        if (!_paused && hostMs > _ms && tick > _tick && _frames.Count > 0)
            _rate = Math.Clamp((tick - _tick) / (hostMs - _ms), .001, 2.0);
        _ms = hostMs;
        _tick = tick;
        _paused = batch.HostTimeSpeed == 0;
        if (_paused)
        {
            _frames.Clear();
            RenderTick = _pauseFloor = tick;
        }
        if (_frames.Count == 24) _frames.Dequeue();
        _frames.Enqueue((hostMs, tick));
        int buffered = batch.CombatVisuals.Count(fx => fx.Kind != CombatVisualKind.DamagePulse);
        int free = MaxActive - Math.Min(buffered, CombatVisualEvent.MaxPerBatch);
        if (_marks.Count > free) _marks.RemoveRange(0, _marks.Count - free);
        foreach (var fx in batch.CombatVisuals)
        {
            if (_marks.Count == MaxActive) break;
            if (fx.Kind == CombatVisualKind.DamagePulse) continue;
            _marks.Add(new(fx, tick - fx.AgeTicks));
        }
        return true;
    }

    public void Advance(double hostMs, double elapsedMs)
    {
        if (_frames.Count == 0) return;
        if (_paused) RenderTick = _tick;
        else if (hostMs >= _ms)
        {
            // While the connection is quiet, expire the last impact. Never extrapolate
            // projectile positions past the last position received from the host.
            RenderTick = RenderTick < _tick ? _tick :
                Math.Min(_tick + CombatVisualEvent.MaxTailTicks + 1.0, RenderTick + elapsedMs * _rate);
        }
        else
        {
            var left = _frames.Peek();
            RenderTick = left.Tick - Math.Max(0, left.Ms - hostMs) * _rate;
            foreach (var right in _frames)
            {
                if (hostMs < left.Ms) break;
                if (right.Ms >= hostMs && right.Ms > left.Ms)
                {
                    double fraction = Math.Clamp((hostMs - left.Ms) / (right.Ms - left.Ms), 0, 1);
                    RenderTick = left.Tick + (right.Tick - left.Tick) * fraction;
                    break;
                }
                left = right;
            }
            RenderTick = Math.Max(RenderTick, _pauseFloor);
        }
        for (int i = _marks.Count - 1; i >= 0; i--)
            if (RenderTick - _marks[i].EndTick > CombatVisualEvent.MaxTailTicks)
            {
                _marks[i] = _marks[^1];
                _marks.RemoveAt(_marks.Count - 1);
            }
    }
}
