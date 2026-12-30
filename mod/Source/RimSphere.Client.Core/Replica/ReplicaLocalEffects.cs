using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;
using State = RimSphere.Client.Replica.ReplicaClientManager.PuppetVisualState;

namespace RimSphere.Client.Replica;

// All state below belongs to the disposable viewer. Never tick a verb, pawn,
// job, weather event or map component to recreate a cosmetic effect.
internal static class ReplicaLocalEffects
{
    private static readonly Queue<(MapDeltaEvent Cue, double Frame, long Expires)> pending = [];
    private static readonly Dictionary<(SoundDef Def, IntVec3 Cell), (Sustainer Sound, long Expires)> loops = [];
    private static readonly Dictionary<State, (Vector3 Vector, double Start)> kicks = [];
    private static readonly Dictionary<Pawn, (AnimationDef Def, double Start, long Expires)> animations = [];
    private static ReplicaCueBudget limit = new();
    private static long nextWeather;
    private static WeatherManager? weather;

    private static class Ambience
    {
        // WeatherManagerUpdate only adjusts volumes. Normally WeatherManagerTick
        // starts rain loops, but it would also roll lightning and apply damage.
        internal static readonly Action<WeatherManager> Start = AccessTools.MethodDelegate<Action<WeatherManager>>(
            AccessTools.Method(typeof(WeatherManager), "AmbientSoundsTick"));
    }

    internal static void Receive(MapDeltaEvent ev, int tick, double frame, double arrival)
    {
        long now = Environment.TickCount64;
        int maxDelay = ev.Kind == MapDeltaEventKind.PawnEffect
            ? ReplicaCueBudget.EffectMaxDelayMs : ReplicaCueBudget.MaxDelayMs;
        if (now - arrival > maxDelay ||
            pending.Count >= (ReplicaCueBudget.PerWindow + ReplicaCueBudget.EffectPerWindow) * 4 ||
            !limit.Accept(ev, now, tick)) return;
        pending.Enqueue((ev, frame, now + maxDelay));
    }

    private static void End(Sustainer s)
    {
        try { if (!s.Ended) s.End(); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 结束地图音效失败 {ex.Message}", 515722); }
    }

    private static void StopSounds()
    {
        foreach (var entry in loops.Values) End(entry.Sound);
        loops.Clear();
        if (weather == null) return;
        try { weather.EndAllSustainers(); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 结束天气音效失败 {ex.Message}", 515723); }
        weather = null;
        nextWeather = 0;
    }

    internal static void Clear()
    {
        StopSounds();
        pending.Clear();
        foreach (var s in kicks.Keys) s.ActionOffset = default;
        kicks.Clear();
        animations.Clear();
        limit = new();
    }

    // Advance temporary effects on the replica clock.
    internal static void Update(double frame)
    {
        if (!ReplicaClientManager.HasActiveReplica) return;
        var map = ReplicaClientManager.ActiveMap;
        if (map == null || !ReplicaClientManager.CurrentReplica(map)) return;
        long now = Environment.TickCount64;
        bool viewing = map == Find.CurrentMap && WorldRendererUtility.DrawingMap;
        bool running = ReplicaClientManager.HostSpeed is not (null or TimeSpeed.Paused);
        if (!viewing) StopSounds();
        else if (now >= nextWeather)
        {
            nextWeather = now + 500;
            try
            {
                if (map.weatherManager != null && Find.SoundRoot != null)
                {
                    weather = map.weatherManager;
                    Ambience.Start(weather);
                }
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 天气音效不可用 {ex.Message}", 515724); }
        }
        foreach (var (key, value) in loops)
            if (!running || value.Expires <= now || value.Sound.Ended || key.Cell.Fogged(map))
            {
                End(value.Sound);
                loops.Remove(key);
            }
        while (pending.TryPeek(out var entry))
        {
            if (entry.Expires > now && entry.Frame > frame && running) break;
            pending.Dequeue();
            if (entry.Expires <= now) continue;
            try { Play(entry.Cue, map, now, viewing && running); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 忽略无法播放的地图效果 {ex.Message}", 515725); }
        }
        double phase = ReplicaClientManager.VisualTicks;
        foreach (var (state, kick) in kicks)
        {
            float remaining = kick.Vector.magnitude - .018f * (float)(phase - kick.Start);
            if (remaining <= 0 || state.LocalPawn.Map != map || phase < kick.Start)
            {
                kicks.Remove(state);
                state.ActionOffset = default;
            }
            else state.ActionOffset = kick.Vector.normalized * remaining;
        }
        foreach (var (pawn, animation) in animations)
        {
            if (!pawn.Spawned || pawn.Map != map || pawn.Drawer.renderer.CurAnimation != animation.Def)
            {
                animations.Remove(pawn);
                continue;
            }
            var renderer = pawn.Drawer.renderer;
            renderer.renderTree.animationStartTick = Find.TickManager.TicksGame - (int)Math.Max(0, phase - animation.Start);
            if (renderer.renderTree.AnimationFinished || running && now >= animation.Expires)
            {
                animations.Remove(pawn);
                renderer.SetAnimation(null);
            }
        }
    }

    private static void Play(MapDeltaEvent ev, Map map, long now, bool audible)
    {
        var cell = new IntVec3(ev.CellX, 0, ev.CellZ);
        if (!cell.InBounds(map) || cell.Fogged(map)) return;
        var cue = (ReplicaCue)ev.Flags;
        if (ev.Kind == MapDeltaEventKind.SoundCue)
        {
            if (!audible || Find.SoundRoot == null) return;
            var def = DefDatabase<SoundDef>.GetNamedSilentFail(ev.DefName);
            if (def == null || !ReplicaEffectSampler.Allowed(def, cue == ReplicaCue.Loop)) return;
            var info = SoundInfo.InMap(new TargetInfo(cell, map));
            if (cue == ReplicaCue.Sound)
            {
                // Ending the native loop plays its own tail. If the host sent
                // that one-shot, release the loop now instead of playing twice.
                foreach (var (active, value) in loops)
                {
                    if (active.Cell != cell || (active.Def.sustainStopSound != def &&
                        active.Def.sustainFadeoutStartSound != def)) continue;
                    loops.Remove(active);
                    End(value.Sound);
                    return;
                }
                def.PlayOneShot(info);
                return;
            }
            var key = (def, cell);
            if (loops.TryGetValue(key, out var existing) && !existing.Sound.Ended)
                loops[key] = (existing.Sound, now + 1350);
            else if (loops.Count < 16 && !Find.SoundRoot.sustainerManager.AllSustainers.Exists(
                s => !s.Ended && s.def == def && !s.info.IsOnCamera && s.info.Maker.Map == map && s.info.Maker.Cell == cell))
            {
                // The host already sent any separate start sound.
                loops[key] = (new Sustainer(def, info), now + 1350);
            }
            return;
        }
        if (!ReplicaClientManager.TryResolveRemoteThing(ev.ThingId, out var thing) ||
            thing is not Pawn { Spawned: true, Dead: false } pawn || pawn.Map != map || pawn.Position.Fogged(map) ||
            !ReplicaClientManager.TryGetPuppetState(pawn, out var state)) return;
        if (cue == ReplicaCue.Animation)
        {
            if (DefDatabase<AnimationDef>.GetNamedSilentFail(ev.DefName) is not { } animation) return;
            if (animations.TryGetValue(pawn, out var current) && current.Def == animation && pawn.Drawer.renderer.CurAnimation == animation)
                animations[pawn] = (animation, current.Start, now + 5000);
            else
            {
                pawn.Drawer.renderer.SetAnimation(animation);
                animations[pawn] = (animation, ReplicaClientManager.VisualTicks, now + 5000);
            }
            return;
        }
        if (cue == ReplicaCue.StopAnimation)
        {
            if (animations.Remove(pawn, out var old) && pawn.Drawer.renderer.CurAnimation == old.Def)
                pawn.Drawer.renderer.SetAnimation(null);
            return;
        }
        float angle = ev.Rotation * (360f / 256f);
        if (cue == ReplicaCue.Aim)
        {
            int warmup = int.TryParse(ev.Label, out int w) ? Math.Clamp(w, 0, 600) : 0;
            ReplicaWeaponVisuals.SetAim(pawn, state, angle, cell, warmup);
            return;
        }
        if (cue == ReplicaCue.StopAim)
        {
            ReplicaWeaponVisuals.ClearAim(state.RemoteThingId);
            return;
        }
        if (cue is ReplicaCue.Fire or ReplicaCue.Swing)
            ReplicaWeaponVisuals.Attack(pawn, state, angle, cue == ReplicaCue.Swing);
        if (cue is ReplicaCue.Swing or ReplicaCue.Hit)
            kicks[state] = (Vector3.forward.RotatedBy(angle) * (cue == ReplicaCue.Swing ? .35f : .17f),
                ReplicaClientManager.VisualTicks);
    }
}
