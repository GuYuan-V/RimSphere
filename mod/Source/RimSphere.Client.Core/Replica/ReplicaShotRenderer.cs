using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>Display only. No spawning, simulated damage, local RNG, jobs or explosions.</summary>
internal static class ReplicaShotRenderer
{
    // Draw the installed flash material directly. The map's fleck manager is
    // not ticked on the replica, so spawning a fleck would leave it frozen.
    public static void DrawFlash(Vector3 weapon, float angle, float scale)
    {
        if (FleckDefOf.ShotFlash?.graphicData is not { } data || !float.IsFinite(scale)) return;
        var center = weapon + new Vector3(0, 0, .32f).RotatedBy(angle);
        center.y = FleckDefOf.ShotFlash.altitudeLayer.AltitudeFor();
        var matrix = Matrix4x4.TRS(center, Quaternion.AngleAxis(angle, Vector3.up),
            new Vector3(data.drawSize.x * scale, 1f, data.drawSize.y * scale));
        Graphics.DrawMesh(MeshPool.plane10, matrix, data.Graphic.MatSingle, 0, camera: null);
    }

    public static void Draw(Map map, ReplicaCombatTimeline timeline)
    {
        var marks = timeline.Marks;
        if (marks.Count == 0 || !WorldRendererUtility.DrawingMap) return;
        float y = AltitudeLayer.Projectile.AltitudeFor();
        for (int i = 0; i < marks.Count; i++)
        {
            var (fx, endTick) = marks[i];
            float age = (float)(timeline.RenderTick - endTick);
            if (age < -fx.DurationTicks) continue;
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
            if (fx.IsContact && age is >= 0 and <= 5)
            {
                float r = .10f + .055f * age;
                var color = fx.Kind == CombatVisualKind.ProjectileImpact ? SimpleColor.Orange : SimpleColor.White;
                var a = new Vector3(r, 0, r);
                var b = new Vector3(r, 0, -r);
                GenDraw.DrawLineBetween(end - a, end + a, color, .055f);
                GenDraw.DrawLineBetween(end - b, end + b, color, .055f);
            }
            if (age > (beam ? 4 : fx.Kind == CombatVisualKind.ProjectileFlight ? 0 : 2)) continue;
            var origin = new IntVec3((int)fx.StartX, 0, (int)fx.StartZ);
            if (!origin.InBounds(map) || origin.Fogged(map)) continue;
            var start = new Vector3(fx.StartX, y, fx.StartZ + fx.StartLift);
            if ((end - start).sqrMagnitude < .00001f) continue;
            if (beam || fx.DurationTicks == 0)
            {
                GenDraw.DrawLineBetween(start, end, beam ? SimpleColor.Cyan : SimpleColor.Yellow, .075f);
                continue;
            }
            float fraction = Mathf.Clamp01(1f + age / fx.DurationTicks);
            Vector3 head = Vector3.Lerp(start, end, fraction);
            Vector3 tail = Vector3.MoveTowards(head, start, Math.Clamp((end - start).magnitude / fx.DurationTicks, .18f, 4f));
            if ((head - tail).sqrMagnitude > .00001f)
                GenDraw.DrawLineBetween(tail, head, SimpleColor.Yellow, .085f);
        }
    }
}
