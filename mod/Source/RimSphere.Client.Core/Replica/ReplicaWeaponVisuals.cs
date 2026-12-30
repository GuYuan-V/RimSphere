using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// The puppet has no firing job. Use the host's visible shot, never a local verb,
/// stance, targeting query, random roll, or a spawned projectile/fleck.
/// </summary>
internal static class ReplicaWeaponVisuals
{
    private readonly record struct Endpoint(int Tick, float X, float Z);
    private readonly record struct Shot(int Tick, float Angle, ThingWithComps Weapon, bool Swing = false);
    private readonly record struct AimState(float Angle, IntVec3 TargetCell, int WarmupTicks, double StartedTick, double UpdatedTick);
    private static readonly Dictionary<int, Shot> Shots = [];
    private static readonly Dictionary<int, AimState> Aims = [];
    private static readonly HashSet<Endpoint> Ends = [];
    private static HashSet<CombatVisualEvent> _seen = [], _current = [];
    private static double _now;
    private const int AimTicks = 30;
    private const int AimExpireTicks = 180;

    public static void Clear()
    {
        _now = 0;
        Shots.Clear();
        Aims.Clear();
        Ends.Clear();
        _seen.Clear();
        _current.Clear();
    }

    // Advance weapon animation on the local display clock.
    public static void Advance(ReplicaCombatTimeline timeline)
    {
        var marks = timeline.Marks;
        if (marks.Count == 0 && Shots.Count == 0 && _seen.Count == 0)
        {
            _now = timeline.RenderTick;
            return;
        }
        var map = ReplicaClientManager.ActiveMap;
        if (!ReplicaClientManager.CurrentReplica(map) || map != Find.CurrentMap || !WorldRendererUtility.DrawingMap ||
            timeline.RenderTick < _now)
        {
            Clear();
            return;
        }
        _now = timeline.RenderTick;
        foreach (var (id, shot) in Shots)
            if (_now - shot.Tick > AimTicks) Shots.Remove(id);
        foreach (var (id, aim) in Aims)
            if (_now - aim.UpdatedTick > AimExpireTicks) Aims.Remove(id);

        // v6 segments have no shooter ID. A continuation beginning right on
        // another armed pawn must not animate that pawn. Index the previous
        // endpoints first because the timeline can reorder marks on expiry.
        Ends.Clear();
        for (int i = 0; i < marks.Count; i++)
        {
            var (fx, tick) = marks[i];
            if (fx.Kind == CombatVisualKind.ProjectileFlight)
                Ends.Add(new(tick, fx.TargetX, fx.TargetZ));
        }
        _current.Clear();
        for (int i = 0; i < marks.Count; i++)
        {
            var (fx, end) = marks[i];
            int start = end - fx.DurationTicks;
            if (_now < start || _now - start > CombatVisualEvent.MaxTailTicks ||
                (!fx.IsSegment && fx.Kind != CombatVisualKind.ProjectileLaunch) ||
                !_current.Add(fx) || _seen.Contains(fx)) continue;
            try
            {
                if (fx.StartLift != 0 || Ends.Contains(new(start, fx.StartX, fx.StartZ))) continue;
                var direction = new Vector3(fx.TargetX - fx.StartX, 0, fx.TargetZ - fx.StartZ);
                if (direction.sqrMagnitude < .001f) continue; // includes contacts clipped by fog
                var from = new IntVec3((int)fx.StartX, 0, (int)fx.StartZ);
                var to = new IntVec3((int)fx.TargetX, 0, (int)fx.TargetZ);
                if (!from.InBounds(map) || !to.InBounds(map) || from.Fogged(map) || to.Fogged(map)) continue;
                Pawn? pawn = null;
                var things = map!.thingGrid.ThingsListAtFast(from);
                for (int j = 0; j < things.Count; j++)
                {
                    if (things[j] is Building_Turret) { pawn = null; break; }
                    if (things[j] is not Pawn candidate) continue;
                    if (pawn != null) { pawn = null; break; } // ambiguous origin
                    pawn = candidate;
                }
                if (pawn == null || !pawn.Spawned || pawn.Map != map ||
                    !ReplicaClientManager.TryGetPuppetState(pawn, out var state) ||
                    pawn.equipment?.Primary is not { } weapon || !weapon.def.IsRangedWeapon ||
                    !CanHold(pawn, state, out bool attacking)) continue;
                var angle = direction.AngleFlat();
                if (!Matches(fx, state, start, angle, pawn.Rotation.AsAngle, attacking)) continue;
                int id = state.RemoteThingId;
                if (!Shots.TryGetValue(id, out var previous) || previous.Tick < start)
                    Shots[id] = new(start, angle, weapon);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 跳过无法匹配的武器动画：{ex.Message}", 515710);
            }
        }
        (_seen, _current) = (_current, _seen);
    }

    // Explicit shooter IDs cover leaning, overlapping pawns and melee. Keep the
    // segment heuristic above for older hosts and projectiles without a launcher.
    internal static void Attack(Pawn pawn, ReplicaClientManager.PuppetVisualState state, float angle, bool swing)
    {
        if (pawn.equipment?.Primary is not { } weapon || !CanHold(pawn, state, out _) ||
            !swing && !weapon.def.IsRangedWeapon) return;
        Shots[state.RemoteThingId] = new((int)_now, angle, weapon, swing);
    }

    internal static void SetAim(Pawn pawn, ReplicaClientManager.PuppetVisualState state, float angle, IntVec3 targetCell, int warmupTicks)
    {
        if (pawn.Dead || pawn.Downed) { Aims.Remove(state.RemoteThingId); return; }
        double started = _now;
        if (Aims.TryGetValue(state.RemoteThingId, out var prev) && prev.TargetCell == targetCell && prev.WarmupTicks > 0 && warmupTicks <= prev.WarmupTicks)
            started = prev.StartedTick;
        Aims[state.RemoteThingId] = new(angle, targetCell, warmupTicks, started, _now);
    }

    internal static void ClearAim(int remoteId) => Aims.Remove(remoteId);

    internal static void DrawAimOverlays(Map map)
    {
        if (Aims.Count == 0 || Find.Selector == null || !WorldRendererUtility.DrawingMap) return;
        var selected = Find.Selector.SelectedObjectsListForReading;
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is not Pawn pawn || !pawn.Spawned || pawn.Map != map || pawn.Dead || pawn.Downed) continue;
            if (!ReplicaClientManager.TryGetPuppetState(pawn, out var state)) continue;
            if (!Aims.TryGetValue(state.RemoteThingId, out var aim)) continue;
            if (!aim.TargetCell.InBounds(map) || aim.TargetCell.Fogged(map)) continue;
            GenDraw.DrawLineBetween(pawn.DrawPos, aim.TargetCell.ToVector3Shifted(), SimpleColor.Red, 0.08f);
            if (aim.WarmupTicks > 0)
            {
                int left = Math.Max(0, aim.WarmupTicks - (int)Math.Max(0, _now - aim.StartedTick));
                if (left > 0) GenDraw.DrawAimPie(pawn, new LocalTargetInfo(aim.TargetCell), left, 0.2f);
            }
        }
    }

    private static bool Matches(CombatVisualEvent fx, ReplicaClientManager.PuppetVisualState state,
        int start, float angle, float facing, bool attacking)
    {
        if (fx.SourceThingId != 0) return fx.SourceThingId == state.RemoteThingId;
        // Allow leaning and 1/64 quantization offsets while staying bound to the shooter's cell.
        if (start < 0 || (state.Flags & 8) != 0 || !attacking && (state.Flags & 0x11) == 0 ||
            Math.Abs(Mathf.DeltaAngle(facing, angle)) > 95f) return false;
        float dx = fx.StartX - state.CurrentDrawPos.x, dz = fx.StartZ - state.CurrentDrawPos.z;
        return dx * dx + dz * dz < .64f;
    }

    private static bool CanHold(Pawn pawn, ReplicaClientManager.PuppetVisualState state, out bool attacking)
    {
        attacking = false;
        if ((state.Flags & 6) != 0 || pawn.Dead || pawn.Downed || pawn.carryTracker?.CarriedThing != null) return false;
        if (ReplicaReadouts.TryGet(pawn, out var status))
        {
            if (status.Activity is ReplicaActivity.Sleeping or ReplicaActivity.MedicalRest) return false;
            attacking = status.Activity == ReplicaActivity.Attacking;
        }
        return true;
    }

    internal struct DrawRequest
    {
        public ThingWithComps? Weapon;
        public Vector3 Position;
        public float Angle, DistanceFactor, Flash;
        public bool Aiming, Drawn;
    }

    internal static DrawRequest Prepare(Pawn pawn, Vector3 drawPos, Rot4 facing, PawnRenderFlags flags)
    {
        const PawnRenderFlags hidden = PawnRenderFlags.Portrait | PawnRenderFlags.Cache | PawnRenderFlags.Invisible |
            PawnRenderFlags.NeverAimWeapon | PawnRenderFlags.StylingStation | PawnRenderFlags.Statue | PawnRenderFlags.NoBody;
        if ((flags & hidden) != 0 || !ReplicaClientManager.TryGetPuppetState(pawn, out var state) ||
            !pawn.Spawned || pawn.Map != Find.CurrentMap || !ReplicaClientManager.CurrentReplica(pawn.Map) ||
            !WorldRendererUtility.DrawingMap || pawn.Position.Fogged(pawn.Map) ||
            pawn.equipment?.Primary is not { } weapon || !CanHold(pawn, state, out bool attacking)) return default;
        bool shot = Shots.TryGetValue(state.RemoteThingId, out var fired) && fired.Weapon == weapon;
        bool hasAim = Aims.TryGetValue(state.RemoteThingId, out var aim) && (_now - aim.UpdatedTick <= AimExpireTicks || _now == 0);
        if (!shot && !hasAim && !attacking && (state.Flags & 0x11) == 0) return default;
        float distance = pawn.ageTracker?.CurLifeStage?.equipmentDrawDistanceFactor ?? 1f;
        var request = new DrawRequest { Weapon = weapon, DistanceFactor = distance, Position = drawPos };
        if (!shot && !hasAim && (!attacking || !weapon.def.IsRangedWeapon)) return request;
        request.Aiming = true;
        var def = weapon.def;
        float age = shot ? (float)(_now - fired.Tick) : float.PositiveInfinity;
        if (shot && fired.Swing)
        {
            float progress = Mathf.Clamp01(age / 17f);
            float lean = Mathf.Sin(Mathf.PI * progress);
            request.Angle = Mathf.Repeat(fired.Angle + (fired.Angle > 180f ? -1 : 1) *
                Mathf.Lerp(-55f, 28f, progress), 360f);
            request.Position += Vector3.forward.RotatedBy(request.Angle) * ((.32f + .19f * lean) * distance);
            return request;
        }
        float recoil = Kick(age, def.recoilPower, def.recoilRelaxation);
        float angle = shot ? fired.Angle : hasAim ? aim.Angle : facing.AsAngle;
        request.Angle = Mathf.Repeat(angle + (angle > 180 ? 1f : -1f) * recoil * 3f, 360f);
        request.Position += new Vector3(0, 0, (.4f + def.equippedDistanceOffset) * distance - .055f * recoil)
            .RotatedBy(angle);
        if (age < 6f)
        {
            foreach (var verb in def.Verbs)
            {
                if (verb.IsMeleeAttack) continue;
                request.Flash = Math.Clamp(verb.muzzleFlashScale, 0, 8f) * Mathf.Clamp01((6f - age) / 3f);
                if (verb.isPrimary) break;
            }
        }
        return request;
    }

    // A fast kick followed by a longer return. Time comes from the same buffered
    // host ticks as the projectile, including pauses, modded speeds and bursts.
    internal static float Kick(float age, float power, float relax)
    {
        if (!(age >= 0 && power > 0 && relax > 0) || !float.IsFinite(relax)) return 0;
        float t = age / Math.Min(AimTicks, relax);
        return t >= 1 ? 0 : Math.Min(4, power) * Math.Min(1f, t * 8f) * (1f - t) * (1f - t);
    }
}

// Both the cached renderer and PawnRenderNodeWorker_Carried enter this method.
// Let the original and third-party apparel renderers run. Supply a missing
// weapon only if the original did not already dispatch DrawEquipmentAiming.
[HarmonyPatch(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawEquipmentAndApparelExtras))]
internal static class Patch_ReplicaWeaponExtras
{
    [ThreadStatic] internal static ReplicaWeaponVisuals.DrawRequest Current;

    public static void Prefix(Pawn pawn, Vector3 drawPos, Rot4 facing, PawnRenderFlags flags,
        out ReplicaWeaponVisuals.DrawRequest __state)
    {
        __state = Current;
        Current = default;
        if (ReplicaClientManager.ActiveParent == null) return;
        try { Current = ReplicaWeaponVisuals.Prepare(pawn, drawPos, facing, flags); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 读取武器绘制参数失败：{ex.Message}", 515711); }
    }

    public static void Postfix(Rot4 facing, bool __runOriginal, ReplicaWeaponVisuals.DrawRequest __state)
    {
        var draw = Current;
        Current = __state;
        if (!__runOriginal || draw.Weapon == null) return;
        try
        {
            if (!draw.Drawn)
            {
                if (draw.Aiming) PawnRenderUtility.DrawEquipmentAiming(draw.Weapon, draw.Position, draw.Angle);
                else PawnRenderUtility.DrawCarriedWeapon(draw.Weapon, draw.Position, facing, draw.DistanceFactor);
            }
            if (draw.Flash > .01f) ReplicaShotRenderer.DrawFlash(draw.Position, draw.Angle, draw.Flash);
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 跳过无法显示的武器动画：{ex.Message}", 515712); }
    }

    public static void Finalizer(ReplicaWeaponVisuals.DrawRequest __state) => Current = __state;
}

[HarmonyPatch(typeof(PawnRenderUtility), nameof(PawnRenderUtility.DrawEquipmentAiming))]
internal static class Patch_ReplicaWeaponAim
{
    [HarmonyPriority(Priority.First)]
    public static void Prefix(Thing eq, ref Vector3 drawLoc, ref float aimAngle)
    {
        ref var request = ref Patch_ReplicaWeaponExtras.Current;
        if (request.Weapon == null || !ReferenceEquals(eq, request.Weapon)) return;
        request.Drawn = true;
        if (!request.Aiming) return;
        drawLoc = request.Position;
        aimAngle = request.Angle;
    }
}
