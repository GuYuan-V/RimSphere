using System.Numerics;

namespace RimSphere.Protocol;

// Presentation only. No change to the combat clock, damage or impact resolution.
public static class ReplicaCrowdVisuals
{
    public static bool HoldFlight(bool crowded, bool first, CombatVisualKind kind, int ticks, long ms) =>
        crowded && !first && kind == CombatVisualKind.ProjectileFlight &&
        ticks is > 0 and < 6 && ms is > 0 and < 90;

    // At high projectile density a second collinear midpoint still fits the
    // short playback buffer. A kink or any end event must flush immediately.
    public static bool HoldSecond(bool crowded, CombatVisualKind kind, bool straight, int ticks, long ms) =>
        crowded && straight && kind == CombatVisualKind.ProjectileFlight &&
        ticks is > 0 and <= 7 && ms is > 0 and <= 110;

    // Only replace a pair of observed segments if drawing the combined segment
    // at the original middle tick would put it within 1/16 cell of that point.
    public static bool KeepMidpoint(Vector3 from, Vector3 middle, Vector3 to, int firstTicks, int ticks) =>
        firstTicks <= 0 || firstTicks >= ticks ||
        Vector3.DistanceSquared(middle, Vector3.Lerp(from, to, (float)firstTicks / ticks)) > 1f / 256f;

    public static bool ChangeAim(bool crowded, int dx, int dz, byte previous, byte current,
        int previousWarmup, int warmup)
    {
        int difference = Math.Abs(current - previous);
        int angle = Math.Min(difference, 256 - difference);
        if (warmup > previousWarmup) return true;
        // Only selected pawns display a line to the exact cell. Distant NPCs
        // can keep the same weapon facing through a small target adjustment.
        return crowded ? angle >= 7 || Math.Abs(dx) > 2 || Math.Abs(dz) > 2 :
            angle >= 4 || dx != 0 || dz != 0;
    }

    public static bool InView(CombatVisualEvent fx, int left, int right, int bottom, int top)
    {
        // Include the full segment, not just endpoints. A beam can cross a
        // viewport with both endpoints outside it. Account for ballistic lift.
        float z1 = fx.StartZ + fx.StartLift, z2 = fx.TargetZ + fx.TargetLift;
        float radius = fx.Kind == CombatVisualKind.Explosion ? Math.Clamp(fx.Value, .3f, 64f) : 0;
        return Math.Max(fx.StartX, fx.TargetX) + radius >= left &&
               Math.Min(fx.StartX, fx.TargetX) - radius <= right + 1 &&
               Math.Max(z1, z2) + radius >= bottom && Math.Min(z1, z2) - radius <= top + 1;
    }
}

// Per host map. The eligible set is rebuilt with the movement sampler's
// current selection and ownership checks. No viewer-side guessing by faction.
public sealed class ReplicaCrowdCues
{
    private readonly HashSet<int> actors = [];
    private readonly HashSet<(int, int)> crowdCells = [], priorityCells = [];
    private readonly List<(string Name, int X, int Z, long Ms)> sounds = [];
    private readonly Dictionary<(int, ReplicaCue), (long Ms, byte Rotation)> kicks = [];
    private ReplicaViewportPolicy? views;
    private long pruneAt;

    public void Begin(ReplicaViewportPolicy? activeViews = null)
    {
        views = activeViews;
        actors.Clear();
        priorityCells.Clear();
        crowdCells.Clear();
    }

    public void Track(int id, int x, int z, bool eligible)
    {
        if (eligible)
        {
            actors.Add(id);
            crowdCells.Add((x, z));
        }
        else priorityCells.Add((x, z));
    }

    public bool IsCrowdPawn(int id) => actors.Contains(id);

    public bool VisibleFlight(float x1, float z1, float x2, float z2)
    {
        if (views == null) return true;
        // Enclose the entire drawn segment and a margin for camera motion.
        // A fast bullet may cross the whole screen between two samples.
        float radius = Math.Max(Math.Abs(x2 - x1), Math.Abs(z2 - z1)) * .5f;
        return views.IsNearAnyView((int)((x1 + x2) * .5f), (int)((z1 + z2) * .5f), 17 + (int)Math.Ceiling(radius));
    }

    public void Reset()
    {
        Begin();
        sounds.Clear();
        kicks.Clear();
        pruneAt = 0;
    }

    public bool Accept(MapDeltaEvent ev, long now)
    {
        if (actors.Count == 0) return true;
        var kind = (ReplicaCue)ev.Flags;
        if (ev.Kind == MapDeltaEventKind.SoundCue && kind == ReplicaCue.Sound)
        {
            // Do not combine UI sounds, loops, other sources or a protected
            // pawn firing from a shared cell. Keep spatially distinct salvos.
            var cell = ((int)ev.CellX, (int)ev.CellZ);
            if (!crowdCells.Contains(cell) || priorityCells.Contains(cell)) return true;
            if (views?.IsNearAnyView(ev.CellX, ev.CellZ, 32) == false) return false;
            for (int i = sounds.Count - 1; i >= 0; i--)
            {
                var s = sounds[i];
                if (now < s.Ms || now - s.Ms >= 145)
                {
                    sounds.RemoveAt(i);
                    continue;
                }
                int dx = s.X - ev.CellX, dz = s.Z - ev.CellZ;
                if (ev.DefName == s.Name && dx * dx + dz * dz <= 144) return false;
            }
            if (sounds.Count < ReplicaCueBudget.PerWindow * 2)
                sounds.Add((ev.DefName, ev.CellX, ev.CellZ, now));
        }
        else if (ev.Kind == MapDeltaEventKind.PawnEffect && kind is ReplicaCue.Fire or ReplicaCue.Swing or ReplicaCue.Hit &&
            actors.Contains(ev.ThingId))
        {
            if (views?.IsNearAnyView(ev.CellX, ev.CellZ) == false) return false;
            // A rapid burst retriggers the same short recoil animation.
            // Keep the first, a change of direction and the next distinct kick.
            if (now >= pruneAt)
            {
                pruneAt = now + 250;
                foreach (var (id, entry) in kicks)
                    if (now < entry.Ms || now - entry.Ms >= 125) kicks.Remove(id);
            }
            var key = (ev.ThingId, kind);
            if (kicks.TryGetValue(key, out var prev) && now >= prev.Ms && now - prev.Ms < 125)
            {
                int d = Math.Abs(ev.Rotation - prev.Rotation);
                if (Math.Min(d, 256 - d) < 8) return false;
            }
            kicks[key] = (now, ev.Rotation);
        }
        return true;
    }
}
