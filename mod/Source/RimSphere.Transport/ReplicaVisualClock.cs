namespace RimSphere.Transport;

/// <summary>
/// A local animation phase and a separate, bounded display of host game time.
/// Neither advances TickLists. Phase has no gameplay meaning and need not agree
/// between machines. A late TCP burst must never replay seconds of animation.
/// </summary>
public sealed class ReplicaVisualClock
{
    private int _latest, _baseline;
    private long _baselineMs;
    private byte _speed;
    private double _display, _silentMs, _rate;
    public bool Initialized { get; private set; }
    public int DisplayTick => (int)_display;
    public double VisualTicks { get; private set; }
    public double VisualDeltaTicks { get; private set; }

    private static double Nominal(byte speed) => speed switch
    {
        1 => .060, 2 => .180, 3 => .360, 4 => .900, _ => 0
    };

    public void Start(int tick, byte speed, long hostMs = 0)
    {
        Initialized = true;
        _latest = _baseline = tick;
        _baselineMs = hostMs;
        _speed = speed;
        _rate = Nominal(speed);
        VisualTicks = _display = tick;
        VisualDeltaTicks = _silentMs = 0;
    }

    public void Receive(int tick, byte speed, long hostMs)
    {
        if (!Initialized || tick < _latest || hostMs < _baselineMs)
        {
            Start(tick, speed, hostMs);
            return;
        }
        _silentMs = 0;
        _latest = tick;
        // Measure TPS on the sender's timeline, even if many packets arrived in
        // one client frame. This also handles forced slowdowns and speed mods.
        long span = hostMs - _baselineMs;
        if (speed != _speed || _baselineMs <= 0 || span > 2500)
        {
            _rate = Nominal(speed);
            _baseline = tick;
            _baselineMs = hostMs;
        }
        else if (span >= 200 && speed != 0)
        {
            double observed = Math.Clamp((tick - (double)_baseline) / span, 0, 2);
            _rate += (observed - _rate) * .45;
            _baseline = tick;
            _baselineMs = hostMs;
        }
        if (speed == 0 || _speed == 0)
        {
            _display = tick;
            VisualDeltaTicks = 0;
        }
        _speed = speed;
    }

    public void Advance(double elapsedMs)
    {
        VisualDeltaTicks = 0;
        if (!Initialized || _speed == 0 || elapsedMs <= 0 || !double.IsFinite(elapsedMs)) return;
        _silentMs += elapsedMs;
        if (_silentMs > 3000) return;
        VisualDeltaTicks = Math.Min(80, elapsedMs) * _rate;
        VisualTicks += VisualDeltaTicks;
        // Native date and inspection readouts cannot lead the last host stamp.
        // Skip stale time after a stall, allowing normal frames to interpolate.
        double lag = _latest - _display;
        if (lag > Math.Max(12, _rate * 250)) _display = _latest - Math.Min(lag, _rate * 60);
        _display = Math.Min(_latest, _display + VisualDeltaTicks);
    }
}
