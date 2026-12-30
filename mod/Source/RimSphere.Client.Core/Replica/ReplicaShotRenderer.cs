using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>Display only. No spawning, simulated damage, local RNG, jobs or explosions.</summary>
internal static class ReplicaShotRenderer
{
    private static readonly Dictionary<string, ThingDef?> ProjectileDefs = new(StringComparer.Ordinal);

    private static ThingDef? ResolveProjectileDef(string defName)
    {
        if (string.IsNullOrEmpty(defName)) return null;
        if (ProjectileDefs.TryGetValue(defName, out var cached)) return cached;
        var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
        ProjectileDefs[defName] = def;
        return def;
    }

    // Submit native particles on the buffered impact timeline. No spawned
    // entities, emitter ticks, explosion logic or random state changes.
    internal static void DrawBursts(Map map, DrawBatch batch, ReplicaCombatTimeline timeline)
    {
        if (timeline.Marks.Count == 0 || !WorldRendererUtility.DrawingMap) return;
        var visible = Find.CameraDriver.CurrentViewRect.ExpandedBy(2);
        int budget = 48;
        foreach (var mark in timeline.Marks)
        {
            var fx = mark.Fx;
            bool blast = fx.Kind == CombatVisualKind.Explosion;
            float age = (float)(timeline.RenderTick - mark.EndTick) / 60f;
            if ((!blast && !fx.IsContact) || age < 0f) continue;
            var cell = new IntVec3((int)fx.TargetX, 0, (int)fx.TargetZ);
            if (!visible.Contains(cell) || !cell.InBounds(map) || cell.Fogged(map)) continue;
            var def = blast ? FleckDefOf.ExplosionFlash : FleckDefOf.ShotHit_Dirt;
            if (def?.graphicData is not { } data || age >= def.Lifetime ||
                data.graphicClass != typeof(Graphic_Fleck) || data.Graphic is not Graphic_Fleck graphic) continue;
            float size = blast ? Math.Clamp(fx.Value * 1.5f, .6f, 18f) : .5f;
            var fade = new FleckStatic { def = def, ageSecs = age, solidTimeOverride = -1f };
            graphic.DrawFleck(new FleckDrawData
            {
                pos = new(fx.TargetX, def.altitudeLayer.AltitudeFor(def.altitudeLayerIncOffset), fx.TargetZ + fx.TargetLift),
                scale = new(size, 1, size), alpha = fade.Alpha, ageSecs = age,
                color = Color.white, id = mark.EndTick
            }, batch);
            if (--budget == 0) break;
        }
    }

    // Draw the installed flash material directly.
    public static void DrawFlash(Vector3 weapon, float angle, float scale)
    {
        if (FleckDefOf.ShotFlash?.graphicData is not { } data || !float.IsFinite(scale)) return;
        var center = weapon + new Vector3(0, 0, .32f).RotatedBy(angle);
        center.y = FleckDefOf.ShotFlash.altitudeLayer.AltitudeFor();
        var matrix = Matrix4x4.TRS(center, Quaternion.AngleAxis(angle, Vector3.up),
            new Vector3(data.drawSize.x * scale, 1f, data.drawSize.y * scale));
        Graphics.DrawMesh(MeshPool.plane10, matrix, data.Graphic.MatSingle, 0, camera: null);
    }

    // Render shots using the shared combat timeline.
    public static void Draw(Map map, ReplicaCombatTimeline timeline)
    {
        var marks = timeline.Marks;
        if (marks.Count == 0 || !WorldRendererUtility.DrawingMap) return;
        var visible = Find.CameraDriver.CurrentViewRect.ExpandedBy(3);
        float y = AltitudeLayer.Projectile.AltitudeFor();
        for (int i = 0; i < marks.Count; i++)
        {
            var (fx, endTick) = marks[i];
            float age = (float)(timeline.RenderTick - endTick);
            if (age < -fx.DurationTicks ||
                !ReplicaCrowdVisuals.InView(fx, visible.minX, visible.maxX, visible.minZ, visible.maxZ)) continue;
            var cell = new IntVec3((int)fx.TargetX, 0, (int)fx.TargetZ);
            if (!cell.InBounds(map) || cell.Fogged(map)) continue;
            var end = new Vector3(fx.TargetX, y, fx.TargetZ + fx.TargetLift);
            if (fx.Kind == CombatVisualKind.Explosion)
            {
                if (age >= 0 && age <= CombatVisualEvent.MaxTailTicks)
                    GenDraw.DrawCircleOutline(end, Math.Clamp(fx.Value, .3f, 64f) *
                        Mathf.Lerp(.18f, 1, age / 9f), SimpleColor.Orange);
                continue;
            }
            bool beam = fx.Kind is CombatVisualKind.InstantBeam or CombatVisualKind.ProjectileLaunch;
            if (!beam && !fx.IsSegment) continue;
            if (fx.IsContact && age is >= 0 and <= 8)
            {
                float r = .12f + .055f * age;
                var color = fx.Kind == CombatVisualKind.ProjectileImpact ? SimpleColor.Orange : SimpleColor.White;
                var a = new Vector3(r, 0, r);
                var b = new Vector3(r, 0, -r);
                GenDraw.DrawLineBetween(end - a, end + a, color, .075f);
                GenDraw.DrawLineBetween(end - b, end + b, color, .075f);
            }
            if (age > (beam ? 7 : fx.Kind == CombatVisualKind.ProjectileFlight ? 2 : 5)) continue;
            var origin = new IntVec3((int)fx.StartX, 0, (int)fx.StartZ);
            if (!origin.InBounds(map) || origin.Fogged(map)) continue;
            var start = new Vector3(fx.StartX, y, fx.StartZ + fx.StartLift);
            if ((end - start).sqrMagnitude < .00001f) continue;
            if (beam || fx.DurationTicks == 0)
            {
                GenDraw.DrawLineBetween(start, end, beam ? SimpleColor.Cyan : SimpleColor.Yellow, .095f);
                continue;
            }
            float fraction = Mathf.Clamp01(1f + age / fx.DurationTicks);
            Vector3 head = Vector3.Lerp(start, end, fraction);
            ThingDef? projDef = ResolveProjectileDef(fx.DefName);
            if (projDef?.graphicData != null && projDef.graphic?.MatSingle is { } mat)
            {
                Vector3 flatDir = (end - start).Yto0();
                if (flatDir.sqrMagnitude > 0.00001f)
                {
                    Quaternion rot = Quaternion.LookRotation(flatDir);
                    if (projDef.projectile is { spinRate: not 0f } sp)
                    {
                        float period = 60f / sp.spinRate;
                        rot = Quaternion.AngleAxis((float)(timeline.RenderTick % period) / period * 360f, Vector3.up);
                    }
                    Vector3 drawPos = head;
                    if (projDef.projectile is { arcHeightFactor: > 0f } arcProp)
                        drawPos += new Vector3(0f, 0f, 1f) * (arcProp.arcHeightFactor * GenMath.InverseParabola(fraction));
                    drawPos.y = projDef.altitudeLayer.AltitudeFor();
                    var matrix = Matrix4x4.TRS(drawPos, rot,
                        new Vector3(projDef.graphicData.drawSize.x, 1f, projDef.graphicData.drawSize.y));
                    Graphics.DrawMesh(MeshPool.plane10, matrix, mat, 0, camera: null);
                    continue;
                }
            }
            Vector3 tail = Vector3.MoveTowards(head, start, Math.Clamp((end - start).magnitude / fx.DurationTicks, .22f, 4f));
            if ((head - tail).sqrMagnitude > .00001f)
                GenDraw.DrawLineBetween(tail, head, SimpleColor.White, .095f);
        }
    }
}
