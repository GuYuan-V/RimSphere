using HarmonyLib;
using RimSphere.Protocol;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimSphere.Client.Replica;

// Only send starts and periodic leases. The viewer owns the audio mixer,
// animation clock, particles, volume and camera attenuation.
internal sealed class ReplicaEffectSampler
{
    private static readonly AccessTools.FieldRef<Pawn, Pawn_DrawTracker> Drawer =
        AccessTools.FieldRefAccess<Pawn, Pawn_DrawTracker>("drawer");
    private readonly List<MapDeltaEvent> pending = [];
    private readonly ReplicaCueBudget limit = new();
    private long nextLoops, nextAnimations;

    internal static bool Allowed(SoundDef? def, bool loop)
    {
        if (def == null || def.isUndefined || def.sustain != loop || def.context != SoundContext.MapOnly ||
            !string.IsNullOrEmpty(def.slot) || !def.HasSubSoundsInWorld ||
            def.defName is not { Length: > 0 and <= 128 } name) return false;
        // Camera-only UI, music and notifications are always local. Limit loops
        // to common work and fires. Never spawn ambient machinery twice.
        if (!loop) return !name.StartsWith("UI_", StringComparison.Ordinal);
        return name == "FireBurning" || name.StartsWith("Interact_", StringComparison.Ordinal) ||
            name.StartsWith("Harvest_", StringComparison.Ordinal) || name.StartsWith("Recipe_", StringComparison.Ordinal);
    }

    private void Add(MapDeltaEvent ev)
    {
        if (pending.Count >= (ReplicaCueBudget.PerWindow + ReplicaCueBudget.EffectPerWindow) * 2) return;
        ev.IntValue = Find.TickManager.TicksGame;
        if (limit.Accept(ev, Environment.TickCount64, ev.IntValue)) pending.Add(ev);
    }

    private static void Sound(SoundDef def, SoundInfo info, bool loop)
    {
        if (info.IsOnCamera || info.forcedPlayOnCamera || info.testPlay || info.volumeFactor <= 0 ||
            !info.Maker.IsValid || !Allowed(def, loop)) return;
        Map map = info.Maker.Map;
        if (ReplicaHostSampler.PresentationFor(map) is not { } sampler) return;
        var cell = info.Maker.Cell;
        if (!cell.InBounds(map) || cell.Fogged(map)) return;
        sampler.Add(new()
        {
            Kind = MapDeltaEventKind.SoundCue, DefName = def.defName,
            CellX = (ushort)cell.x, CellZ = (ushort)cell.z,
            Flags = (byte)(loop ? ReplicaCue.Loop : ReplicaCue.Sound)
        });
    }

    [HarmonyPatch(typeof(SoundStarter), nameof(SoundStarter.PlayOneShot))]
    private static class MapSound
    {
        public static void Prefix(SoundDef __0, SoundInfo __1)
        {
            if (!ReplicaHostSampler.IsSamplingAny || !UnityData.IsInMainThread) return;
            try { Sound(__0, __1, false); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 忽略无法定位的地图音效 {ex.Message}", 515720); }
        }
    }

    internal static void Attack(Pawn pawn, ReplicaCue cue, Vector3 direction)
    {
        if (direction.x * direction.x + direction.z * direction.z < .00001f) return;
        Emit(pawn, cue, direction.AngleFlat());
    }

    internal static void EmitAim(Map map, Pawn pawn, IntVec3 targetCell, float angle, int warmupTicks)
    {
        if (!ReplicaHostSampler.IsSamplingAny || !float.IsFinite(angle) || !pawn.Spawned ||
            !targetCell.InBounds(map) || ReplicaHostSampler.PresentationFor(map) is not { } sampler) return;
        sampler.Add(new()
        {
            Kind = MapDeltaEventKind.PawnEffect, Flags = (byte)ReplicaCue.Aim, ThingId = pawn.thingIDNumber,
            CellX = (ushort)targetCell.x, CellZ = (ushort)targetCell.z,
            Rotation = (byte)(Mathf.RoundToInt(Mathf.Repeat(angle, 360) * (256f / 360f)) & 255),
            Label = warmupTicks > 0 ? warmupTicks.ToString() : string.Empty
        });
    }

    internal static void EmitStopAim(Map map, Pawn pawn)
    {
        if (!ReplicaHostSampler.IsSamplingAny || ReplicaHostSampler.PresentationFor(map) is not { } sampler) return;
        var pos = pawn.Position;
        if (!pos.InBounds(map)) return;
        sampler.Add(new()
        {
            Kind = MapDeltaEventKind.PawnEffect, Flags = (byte)ReplicaCue.StopAim, ThingId = pawn.thingIDNumber,
            CellX = (ushort)pos.x, CellZ = (ushort)pos.z
        });
    }

    private static void Emit(Pawn pawn, ReplicaCue cue, float angle = 0, string animation = "")
    {
        if (!ReplicaHostSampler.IsSamplingAny || !UnityData.IsInMainThread || !float.IsFinite(angle) ||
            !pawn.Spawned || ReplicaHostSampler.PresentationFor(pawn.Map) is not { } sampler) return;
        sampler.Add(new()
        {
            Kind = MapDeltaEventKind.PawnEffect, Flags = (byte)cue, ThingId = pawn.thingIDNumber,
            DefName = animation, CellX = (ushort)pawn.Position.x, CellZ = (ushort)pawn.Position.z,
            Rotation = (byte)(Mathf.RoundToInt(Mathf.Repeat(angle, 360) * (256f / 360f)) & 255)
        });
    }

    [HarmonyPatch(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.Notify_MeleeAttackOn))]
    private static class Swing
    {
        public static void Postfix(Pawn ___pawn, Thing __0)
        {
            if (ReplicaHostSampler.IsSamplingAny && __0?.Spawned == true && ___pawn.Map == __0.Map)
                Attack(___pawn, ReplicaCue.Swing, (__0.Position - ___pawn.Position).ToVector3());
        }
    }

    [HarmonyPatch(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.Notify_DamageApplied))]
    private static class Hit
    {
        public static void Postfix(Pawn ___pawn, DamageInfo __0)
        {
            if (ReplicaHostSampler.IsSamplingAny && __0.Def?.hasForcefulImpact == true)
                Emit(___pawn, ReplicaCue.Hit, __0.Angle);
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.PostApplyDamage))]
    private static class DamageNumberHook
    {
        public static void Postfix(Pawn __instance, float __1)
        {
            if (ReplicaHostSampler.IsSamplingAny && __1 >= 0.5f && __instance != null &&
                __instance.Spawned && __instance.Map != null && !ReplicaClientManager.IsReplicaMap(__instance.Map))
                ReplicaHostSampler.NotifyPawnDamage(__instance, __1);
        }
    }

    [HarmonyPatch(typeof(PawnRenderer), nameof(PawnRenderer.SetAnimation))]
    private static class Animation
    {
        public static void Postfix(Pawn ___pawn, AnimationDef? __0)
        {
            if (ReplicaHostSampler.IsSamplingAny)
                Emit(___pawn, __0 == null ? ReplicaCue.StopAnimation : ReplicaCue.Animation, animation: __0?.defName ?? "");
        }
    }

    internal void Reset()
    {
        pending.Clear();
        nextLoops = nextAnimations = 0;
    }

    internal void Flush(Map map, List<MapDeltaEvent> output, ReplicaDeltaBatchPacket frame)
    {
        try
        {
            if (frame.HostTimeSpeed != 0 && frame.HostFrameMs >= nextLoops)
            {
                nextLoops = frame.HostFrameMs + 500;
                if (Find.SoundRoot?.sustainerManager?.AllSustainers is { } sounds)
                    for (int i = 0; i < sounds.Count; i++)
                    {
                        var s = sounds[i];
                        if (!s.Ended && !s.info.IsOnCamera && s.info.Maker.Map == map) Sound(s.def, s.info, true);
                    }
            }
            if (frame.HostFrameMs >= nextAnimations)
            {
                nextAnimations = frame.HostFrameMs + 2000;
                // Refresh active animations for late joiners. Do not restart them.
                foreach (var p in map.mapPawns.AllPawnsSpawned)
                    if (Drawer(p)?.renderer?.CurAnimation is { } a)
                        Emit(p, ReplicaCue.Animation, animation: a.defName);
            }
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 部分持续音效或动作暂不可用 {ex.Message}", 515721); }
        output.AddRange(pending);
        pending.Clear();
    }
}
