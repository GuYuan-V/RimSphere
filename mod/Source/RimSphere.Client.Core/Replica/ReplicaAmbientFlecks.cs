using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// The shell still runs FleckManagerUpdate (real time), but never runs
// FleckManagerTick. Advance only the game's three known game-time lists.
internal static class ReplicaAmbientFlecks
{
    private sealed class Frame
    {
        internal double LastTick = -1;
        internal readonly List<Vector3> Steps = new();
    }

    private sealed class Track
    {
        internal double LastTick = -1;
        internal Vector3 LastPos;
    }

    private static readonly ConditionalWeakTable<FleckManager, Frame> Frames = new();
    private static readonly ConditionalWeakTable<Pawn, Track> Tracks = new();

    private static bool Active(Map? map) => ReplicaClientManager.ShouldIsolatePureCoopReplica &&
        map != null && !map.Disposed && map == Find.CurrentMap && ReplicaClientManager.IsReplicaMap(map) &&
        map.Parent == ReplicaClientManager.ActiveParent;

    private static class Data<T> where T : struct, IFleck
    {
        internal static readonly AccessTools.FieldRef<FleckSystemBase<T>, List<T>> Game =
            AccessTools.FieldRefAccess<FleckSystemBase<T>, List<T>>("dataGametime");
    }

    private delegate bool Step<T>(ref T value, Map map, float seconds);

    private static void Advance<T>(FleckSystemBase<T> system, Map map, float seconds, Step<T> step)
        where T : struct, IFleck
    {
        var list = Data<T>.Game(system);
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var value = list[i];
            try
            {
                if (!step(ref value, map, seconds))
                {
                    list[i] = value;
                    continue;
                }
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 已跳过无效的镜像粒子：{ex.Message}", 509415);
            }
            list[i] = list[^1];
            list.RemoveAt(list.Count - 1);
        }
    }

    private static bool Stationary(ref FleckStatic value, Map map, float seconds)
    {
        if (value.TimeInterval(seconds, map) || value.EndOfLife) return true;
        value.ageTicks = (int)(value.ageSecs * 60f);
        return false;
    }

    private static bool Thrown(ref FleckThrown value, Map map, float seconds)
    {
        var def = value.baseData.def;
        // Native TimeInterval may roll a random speed change or play a landing
        // sound. These particles still fade and drift without either side effect.
        if (def.speedPerTime != FloatRange.Zero || def.landSound != null)
        {
            if (Stationary(ref value.baseData, map, seconds)) return true;
            value.baseData.position.worldPosition += value.velocity * seconds;
            value.baseData.exactRotation += value.rotationRate * seconds;
            return false;
        }
        if (value.TimeInterval(seconds, map) || value.baseData.EndOfLife) return true;
        value.baseData.ageTicks = (int)(value.baseData.ageSecs * 60f);
        return false;
    }

    private static bool Splash(ref FleckSplash value, Map map, float seconds) =>
        map.waterInfo == null || !value.GetPosition().ToIntVec3().InBounds(map) ||
        value.TimeInterval(seconds, map) || value.EndOfLife;

    [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.FleckManagerDraw))]
    private static class Draw
    {
        public static void Prefix(FleckManager __instance, Map ___parent, DrawBatch ___drawBatch)
        {
            if (!Active(___parent) || ___parent.flecks != __instance) return;
            try { ReplicaShotRenderer.DrawBursts(___parent, ___drawBatch, ReplicaClientManager.CombatTimeline); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 跳过无法绘制的冲击效果 {ex.Message}", 515726); }
            var frame = Frames.GetOrCreateValue(__instance);
            double tick = ReplicaClientManager.VisualTicks;
            if (tick == frame.LastTick) return;
            frame.LastTick = tick;
            float seconds = (float)(ReplicaClientManager.VisualDeltaTicks / 60d);
            if (seconds > 0)
            {
                foreach (var system in __instance.Systems)
                {
                    var type = system.GetType();
                    if (type == typeof(FleckSystemStatic)) Advance((FleckSystemStatic)system, ___parent, seconds, Stationary);
                    else if (type == typeof(FleckSystemThrown)) Advance((FleckSystemThrown)system, ___parent, seconds, Thrown);
                    else if (type == typeof(FleckSystemSplash))
                    {
                        var water = (FleckSystemSplash)system;
                        Advance(water, ___parent, seconds, Splash);
                        if (frame.Steps.Count > 0) AddSteps(water, frame);
                    }
                }
            }
            frame.Steps.Clear();
        }
    }

    // Sample visible replica pawns only. Use the splash struct directly since
    // the usual thrown ripple calls Rand in its constructor.
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.DynamicDrawPhaseAt))]
    private static class Footsteps
    {
        public static void Postfix(Pawn __instance, DrawPhase __0, Vector3 __1)
        {
            if (__0 != DrawPhase.Draw || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
                !ReplicaClientManager.TryGetPuppetState(__instance, out var state)) return;
            ReplicaClientManager.ObserveDrawing(state, __1);
            if (ReplicaClientManager.VisualDeltaTicks <= 0) return;
            Map map = __instance.Map;
            if (!Active(map) || map.flecks == null || map.waterInfo == null || map.terrainGrid == null) return;
            var track = Tracks.GetOrCreateValue(__instance);
            double tick = ReplicaClientManager.VisualTicks;
            double elapsed = tick - track.LastTick;
            if (track.LastTick >= 0 && elapsed < 25) return;
            var pos = state.CurrentDrawPos;
            float distance = (pos - track.LastPos).sqrMagnitude;
            bool moving = track.LastTick >= 0 && elapsed < 90 && distance is > 0.01f and < 16f;
            track.LastTick = tick;
            track.LastPos = pos;
            var cell = pos.ToIntVec3();
            if (!moving || !cell.InBounds(map) || cell.Fogged(map) || map.terrainGrid.TerrainAt(cell)?.IsWater != true ||
                __instance.Flying || __instance.Downed || __instance.Dead) return;
            var frame = Frames.GetOrCreateValue(map.flecks);
            if (frame.LastTick != tick && frame.Steps.Count < 12) frame.Steps.Add(pos);
        }
    }

    private static void AddSteps(FleckSystemSplash water, Frame frame)
    {
        var def = FleckDefOf.WaterSplash;
        if (def == null || def.realTime || def.fleckSystemClass != typeof(FleckSystemSplash) ||
            def.graphicData?.graphicClass != typeof(Graphic_FleckSplash)) return;
        var list = Data<FleckSplash>.Game(water);
        foreach (var pos in frame.Steps)
        {
            if (list.Count >= 96) break;
            var splash = new FleckSplash();
            splash.Setup(new FleckCreationData
            {
                def = def, spawnPosition = pos, velocitySpeed = FleckSplash.VelocityFootstep,
                targetSize = FleckSplash.SizeFootstep, ageTicksOverride = -1
            });
            // A zero-size splash has an undefined shader shockwave span.
            if (!Splash(ref splash, water.parent.parent, 1f / 60f)) list.Add(splash);
        }
    }
}
