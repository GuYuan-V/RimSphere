using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Generic Fleck particle burst relay (zero idle cost, ambient-noise filtered, viewport-filtered).
/// Captures mod flecks and impactful combat/psycast/lightning flecks on the host and replays
/// them cleanly on the replica map without triggering local simulation ticks.
/// </summary>
internal static class ReplicaModFleckSync
{
    private static readonly HashSet<string> NoisyVanillaFlecks = new(StringComparer.Ordinal)
    {
        "AirPuff", "Breath", "Footprint", "WaterSplash", "DustPuff", "DustPuffThick",
        "MicroSparks", "MicroSparksFast", "Smoke", "FireGlow", "SleepZ",
        "HealingCross", "Heart", "SpeechBubble", "ThoughtBubble", "SandPuff", "SnowPuff"
    };

    private sealed class MapBuffer
    {
        public readonly List<ReplicaFleckEvent> Pending = new(24);
    }

    private static readonly ConditionalWeakTable<Map, MapBuffer> Buffers = new();
    [ThreadStatic] private static bool _replaying;

    internal static void ResetHostMap(Map? map)
    {
        if (map != null && Buffers.TryGetValue(map, out var buf))
            buf.Pending.Clear();
    }

    internal static bool ShouldCaptureFleck(FleckDef? def)
    {
        if (def == null || string.IsNullOrEmpty(def.defName))
            return false;
        // Always capture third-party mod flecks (non-official content packs).
        if (def.modContentPack != null && !def.modContentPack.IsOfficialMod)
            return true;
        return !NoisyVanillaFlecks.Contains(def.defName);
    }

    internal static void Enqueue(Map map, FleckCreationData data)
    {
        if (_replaying || map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map))
            return;
        if (!ShouldCaptureFleck(data.def))
            return;

        var buf = Buffers.GetOrCreateValue(map);
        if (buf.Pending.Count >= 24)
            return;

        Color c = data.instanceColor ?? Color.white;
        uint rgba =
            ((uint)Math.Clamp((int)MathF.Round(c.r * 255f), 0, 255) << 24) |
            ((uint)Math.Clamp((int)MathF.Round(c.g * 255f), 0, 255) << 16) |
            ((uint)Math.Clamp((int)MathF.Round(c.b * 255f), 0, 255) << 8) |
            (uint)Math.Clamp((int)MathF.Round(c.a * 255f), 0, 255);

        float scale = data.exactScale.HasValue ? data.exactScale.Value.x : data.scale;
        buf.Pending.Add(new ReplicaFleckEvent(
            data.def.defName,
            data.spawnPosition.x,
            data.spawnPosition.z,
            scale,
            data.rotation,
            data.velocityAngle,
            data.velocitySpeed,
            rgba));
    }

    internal static List<ReplicaFleckEvent>? Drain(Map map, ReplicaViewportPolicy? views)
    {
        if (map == null || !Buffers.TryGetValue(map, out var buf) || buf.Pending.Count == 0)
            return null;

        List<ReplicaFleckEvent>? result = null;
        for (int i = 0; i < buf.Pending.Count; i++)
        {
            var ev = buf.Pending[i];
            if (views != null && !views.IsNearAnyView((int)ev.X, (int)ev.Z, 16))
                continue;
            result ??= new List<ReplicaFleckEvent>(Math.Min(buf.Pending.Count, ReplicaEnvironment.MaxFlecks));
            result.Add(ev);
            if (result.Count >= ReplicaEnvironment.MaxFlecks)
                break;
        }
        buf.Pending.Clear();
        return result;
    }

    internal static void Apply(Map map, List<ReplicaFleckEvent>? flecks)
    {
        if (flecks == null || flecks.Count == 0 || map == null || map.Disposed ||
            !ReplicaClientManager.IsReplicaMap(map) || map.flecks == null)
            return;

        _replaying = true;
        try
        {
            for (int i = 0; i < flecks.Count; i++)
            {
                var ev = flecks[i];
                var def = DefDatabase<FleckDef>.GetNamedSilentFail(ev.DefName);
                if (def == null) continue;
                try
                {
                    var data = FleckMaker.GetDataStatic(new Vector3(ev.X, 0f, ev.Z), map, def, ev.Scale <= 0f ? 1f : ev.Scale);
                    data.rotation = ev.Rotation;
                    data.velocityAngle = ev.VelocityAngle;
                    data.velocitySpeed = ev.VelocitySpeed;
                    if (ev.ColorRgba != 0xFFFFFFFFu)
                    {
                        data.instanceColor = new Color(
                            ((ev.ColorRgba >> 24) & 0xFF) / 255f,
                            ((ev.ColorRgba >> 16) & 0xFF) / 255f,
                            ((ev.ColorRgba >> 8) & 0xFF) / 255f,
                            (ev.ColorRgba & 0xFF) / 255f);
                    }
                    map.flecks.CreateFleck(data);
                }
                catch
                {
                }
            }
        }
        finally
        {
            _replaying = false;
        }
    }

    [HarmonyPatch(typeof(FleckManager), nameof(FleckManager.CreateFleck))]
    private static class Patch_CreateFleck
    {
        public static void Postfix(Map ___parent, FleckCreationData fleckData)
        {
            if (!ReplicaHostSampler.IsSamplingAny || !UnityData.IsInMainThread || _replaying)
                return;
            if (___parent == null || ___parent.Disposed || ReplicaClientManager.IsReplicaMap(___parent))
                return;
            if (ReplicaHostSampler.PresentationFor(___parent) == null)
                return;
            try { Enqueue(___parent, fleckData); }
            catch { }
        }
    }
}
