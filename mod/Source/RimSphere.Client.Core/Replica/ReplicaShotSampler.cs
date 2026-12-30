using System.Reflection;
using HarmonyLib;
using RimSphere.Protocol;
using UnityEngine;
using Verse;
using static RimSphere.Protocol.CombatVisualKind;

namespace RimSphere.Client.Replica;

/// <summary>
/// Observe host shots between SpawnSetup and DeSpawn. In particular, CE's ProjectileCE
/// inherits ThingWithComps, has Launch/Throw/RayCast paths, and can land before detonation.
/// Never treat an intended target or a predicted destination as a hit.
/// </summary>
internal sealed class ReplicaShotSampler
{
    internal const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Public |
        BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private static readonly Type? CeProjectile = CeType("ProjectileCE");
    private static readonly PropertyInfo? CePosition = CeProjectile?.GetProperty("ExactPosition", Declared);
    private static readonly FieldInfo? CeOrigin = CeProjectile?.GetField("origin", Declared);
    private static readonly FieldInfo? CeLanded = CeProjectile?.GetField("landed", Declared);
    private static readonly AccessTools.FieldRef<Projectile, Vector3> Origin =
        AccessTools.FieldRefAccess<Projectile, Vector3>("origin");
    private static readonly AccessTools.FieldRef<Projectile, bool> Landed =
        AccessTools.FieldRefAccess<Projectile, bool>("landed");
    private static readonly Func<Projectile, float> Arc = typeof(Projectile)
        .GetProperty("ArcHeightFactor", Declared)!.GetMethod!.CreateDelegate<Func<Projectile, float>>();
    private static readonly Func<Projectile, float> Fraction = typeof(Projectile)
        .GetProperty("DistanceCoveredFractionArc", Declared)!.GetMethod!.CreateDelegate<Func<Projectile, float>>();

    internal static Type? CeType(string name)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (!assembly.IsDynamic && assembly.GetType("CombatExtended." + name, false) is { } type) return type;
        return null;
    }

    public static bool IsShot(Thing t) => t is Projectile || t.def?.category == ThingCategory.Projectile ||
        CeProjectile?.IsInstanceOfType(t) == true;

    private sealed class Flight(int tick, Vector3 start)
    {
        public int Tick = tick;
        public Vector3 Last = start;
        public long LastMs;
        public int HeldTick;
        public Vector3 Held;
        public int SecondTick;
        public Vector3 Second;
        public bool First = true;
        public bool Contact;
        public Thing? Hit;
    }

    private const int MaxTracked = 512;
    internal ReplicaCrowdCues? Crowd { get; set; }
    private bool CanGroup(Thing shot) =>
        shot is Projectile { Launcher: Pawn launcher } p && Crowd?.IsCrowdPawn(launcher.thingIDNumber) == true &&
        (p.intendedTarget.Thing is not Pawn target || Crowd.IsCrowdPawn(target.thingIDNumber));
    private const int ShotLimit = CombatVisualEvent.MaxPerBatch - 8;
    private readonly Dictionary<Thing, Flight> _active = new(ReferenceEqualityComparer.Instance);
    private readonly List<(int Tick, CombatVisualEvent Fx)> _pending = [];

    public void Track(Thing shot, int tick, bool existing = false)
    {
        if (_active.Count >= MaxTracked || !IsShot(shot)) return;
        var flight = new Flight(tick, shot.Position.ToVector3Shifted());
        if (existing)
        {
            if (!Observe(shot, flight, out var pos, out bool landed) || landed) return;
            flight.Last = pos;
            flight.First = false;
        }
        _active[shot] = flight;
    }

    public void Contact(Thing shot, Thing? target)
    {
        if (!_active.TryGetValue(shot, out var flight)) return;
        flight.Contact = true;
        flight.Hit ??= target; // A subclass can call base.Impact with a different argument.
    }

    public void Beam(Thing shot, Vector3 from, Vector3 to, int tick)
    {
        _active.Remove(shot); // CE also destroys this projectile after SpawnBeam.
        if (_pending.Count >= ShotLimit || !Finite(from) || !Finite(to)) return;
        // LaserBeamGraphicCE uses the actual map-plane endpoints. Its Y values describe
        // beam tilt, unlike the additional screen-space Z offset of a ballistic shell.
        _pending.Add((tick, Segment(InstantBeam, from.Yto0(), to.Yto0(), 0)));
    }

    public void Blast(Explosion blast, int tick)
    {
        if (_pending.Count >= CombatVisualEvent.MaxPerBatch || !float.IsFinite(blast.radius) || blast.radius <= 0) return;
        Vector3 p = blast.Position.ToVector3Shifted();
        _pending.Add((tick, new CombatVisualEvent
        {
            Kind = CombatVisualKind.Explosion, StartX = p.x, StartZ = p.z, TargetX = p.x, TargetZ = p.z,
            Value = blast.radius, DefName = blast.damType?.defName ?? ""
        }));
    }

    public void Damage(int victimId, IntVec3 cell, float amount, int tick)
    {
        if (_pending.Count >= CombatVisualEvent.MaxPerBatch || !float.IsFinite(amount) || amount < 0.5f) return;
        Vector3 p = cell.ToVector3Shifted();
        _pending.Add((tick, new CombatVisualEvent
        {
            Kind = DamagePulse,
            SourceThingId = victimId,
            StartX = p.x,
            StartZ = p.z,
            TargetX = p.x,
            TargetZ = p.z,
            Value = amount
        }));
    }

    public void Finish(Thing shot, int tick)
    {
        if (!_active.Remove(shot, out var flight) || _pending.Count >= ShotLimit) return;
        if (Observe(shot, flight, out var end, out bool landed))
            Emit(shot, flight, end, landed, tick, removed: true);
    }

    // x/z represent the physical point used for fog checks. y stores a draw offset only.
    private static bool Observe(Thing shot, Flight flight, out Vector3 point, out bool landed)
    {
        point = default;
        landed = false;
        try
        {
            if (shot is Projectile vanilla)
            {
                if (flight.First) flight.Last = Origin(vanilla).Yto0();
                landed = Landed(vanilla);
                point = vanilla.ExactPosition;
                // Interception can hit an object in an intermediate cell of a long tick.
                if (flight.Hit is { Spawned: true } hit && !hit.OccupiedRect().Contains(point.ToIntVec3()))
                    point = hit.Position.ToVector3Shifted();
                point.y = landed || flight.Contact ? 0 : Arc(vanilla) * GenMath.InverseParabola(Fraction(vanilla));
            }
            else if (CeProjectile?.IsInstanceOfType(shot) == true && CePosition?.GetValue(shot) is Vector3 exact)
            {
                if (flight.First && CeOrigin?.GetValue(shot) is Vector2 origin)
                    flight.Last = new Vector3(origin.x, 0, origin.y);
                landed = CeLanded?.GetValue(shot) is true;
                point = exact;
                point.y = landed || flight.Contact ? 0 : shot.DrawPos.z - exact.z;
            }
            else
            {
                // Third-party projectiles with no documented API still supply their own DrawPos.
                point = shot.DrawPos.Yto0();
            }
            return Finite(point) && Finite(flight.Last);
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 无法读取弹道 {shot.GetType().Name}：{e.GetBaseException().Message}", 508124);
            return false;
        }
    }

    private static bool Finite(Vector3 p) =>
        float.IsFinite(p.x) && float.IsFinite(p.y) && float.IsFinite(p.z);

    private static CombatVisualEvent Segment(CombatVisualKind kind, Vector3 a, Vector3 b, int ticks) => new()
    {
        Kind = kind, StartX = a.x, StartZ = a.z, StartLift = a.y,
        TargetX = b.x, TargetZ = b.z, TargetLift = b.y,
        DurationTicks = (byte)Math.Clamp(ticks, 0, 255)
    };

    // Record the projectile's start and destination.
    private void Emit(Thing shot, Flight f, Vector3 point, bool landed, int tick, bool removed,
        long frameMs = 0, bool crowded = false)
    {
        // Launch and sampling can occur before the first visible displacement.
        // Do not consume the one-shot recoil cue or reset the segment start yet.
        var delta = point - f.Last;
        if (f.First && !removed && !landed && !f.Contact &&
            delta.x * delta.x + delta.z * delta.z <= .00001f) return;
        if (f.First && shot is Projectile { Launcher: Pawn pawn } && pawn.Spawned)
            ReplicaEffectSampler.Attack(pawn, ReplicaCue.Fire, delta);
        var kind = f.Hit != null ? ProjectileImpact : landed || f.Contact ? ProjectileLanding :
            removed ? ProjectileEnd : ProjectileFlight;
        bool outside = kind == ProjectileFlight && crowded && f.HeldTick <= f.Tick &&
            !Crowd!.VisibleFlight(f.Last.x, f.Last.z + f.Last.y, point.x, point.z + point.y);
        if (f.HeldTick > f.Tick)
        {
            // Flush a real bend before the endpoint. Never reserve the last
            // available slot for a midpoint at the expense of an impact.
            static System.Numerics.Vector3 Pose(Vector3 v) => new(v.x, v.y, v.z);
            bool bend = !CanGroup(shot) || ReplicaCrowdVisuals.KeepMidpoint(Pose(f.Last),
                Pose(f.Held), Pose(point), f.HeldTick - f.Tick, tick - f.Tick);
            if (f.SecondTick == 0 && _active.Count >= 18 && tick > f.HeldTick &&
                ReplicaCrowdVisuals.HoldSecond(crowded, kind, !bend, tick - f.Tick, frameMs - f.LastMs))
            {
                f.SecondTick = tick;
                f.Second = point;
                return;
            }
            if (f.SecondTick > 0)
                bend |= ReplicaCrowdVisuals.KeepMidpoint(Pose(f.Last), Pose(f.Second),
                    Pose(point), f.SecondTick - f.Tick, tick - f.Tick);
            if (bend && _pending.Count + 1 < ShotLimit)
            {
                _pending.Add((f.HeldTick, Segment(ProjectileFlight, f.Last, f.Held, f.HeldTick - f.Tick)));
                f.Tick = f.HeldTick;
                f.Last = f.Held;
                if (f.SecondTick > f.Tick && _pending.Count + 1 < ShotLimit)
                {
                    _pending.Add((f.SecondTick, Segment(ProjectileFlight, f.Last, f.Second, f.SecondTick - f.Tick)));
                    f.Tick = f.SecondTick;
                    f.Last = f.Second;
                }
            }
            f.HeldTick = f.SecondTick = 0;
        }
        else if (!outside && ReplicaCrowdVisuals.HoldFlight(crowded, f.First, kind, tick - f.Tick, frameMs - f.LastMs))
        {
            // Keep the first midpoint for comparison. Launch, beam and contact cues
            // still travel immediately, including shots ending within a tick.
            f.HeldTick = tick;
            f.Held = point;
            return;
        }
        if (!outside && _pending.Count < ShotLimit && (kind != ProjectileFlight || (point - f.Last).sqrMagnitude > 0.00001f))
            _pending.Add((tick, Segment(kind, f.Last, point, tick - f.Tick)));
        f.Tick = tick;
        f.LastMs = frameMs;
        f.Last = point;
        f.First = false;
    }

    public void Flush(Map map, ReplicaDeltaBatchPacket batch)
    {
        int now = batch.HostTicksGame;
        bool crowded = batch.HostTimeSpeed is > 0 && _active.Count >= 6;
        foreach (var (shot, f) in _active)
        {
            if (f.Tick == now && !f.Contact) continue;
            bool groupShot = crowded && CanGroup(shot);
            if ((f.HeldTick == now || f.SecondTick == now) && groupShot && !f.Contact) continue;
            if (!shot.Spawned || shot.Map != map || !Observe(shot, f, out var point, out bool landed))
            {
                _active.Remove(shot);
                continue;
            }
            Emit(shot, f, point, landed, now, removed: false, batch.HostFrameMs, groupShot);
            if (landed || f.Contact) _active.Remove(shot);
        }
        foreach (var (tick, fx) in _pending)
        {
            if (fx.StartX < 0 || fx.StartZ < 0 || fx.TargetX < 0 || fx.TargetZ < 0 ||
                fx.StartX >= map.Size.x || fx.StartZ >= map.Size.z ||
                fx.TargetX >= map.Size.x || fx.TargetZ >= map.Size.z) continue;
            fx.AgeTicks = (byte)Math.Clamp(now - tick, 0, 255);
            batch.CombatVisuals.Add(fx);
        }
        _pending.Clear();
    }
}
