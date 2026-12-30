using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Generic low-bandwidth read-only visual projection for Mote (including MoteDualAttached beams),
/// Skyfaller, CompOrbitalBeam, and visual ThingCategory.Ethereal things across vanilla and all
/// third-party mods. Never spawns ticking entities on replica maps and sends zero bytes when idle.
/// </summary>
internal static class ReplicaModVisualThingSync
{
    private static readonly HashSet<string> NoisyVanillaMotes = new(StringComparer.Ordinal)
    {
        "Mote_ProgressBar", "Mote_Text", "Mote_Thought", "Mote_Speech",
        "Mote_ColonistAttacking", "Mote_ColonistFleeing", "Mote_Drunken",
        "Mote_IncapIcon", "Mote_Stun", "Mote_ClearSnow", "Mote_TempRoof",
        "Mote_LineToTarget"
    };

    private static readonly MethodInfo? UpdateDualAttachedMethod =
        AccessTools.Method(typeof(MoteDualAttached), "UpdatePositionAndRotation");

    private static readonly AccessTools.FieldRef<CompOrbitalBeam, int> BeamStartTickRef =
        AccessTools.FieldRefAccess<CompOrbitalBeam, int>("startTick");
    private static readonly AccessTools.FieldRef<CompOrbitalBeam, int> BeamTotalDurationRef =
        AccessTools.FieldRefAccess<CompOrbitalBeam, int>("totalDuration");
    private static readonly AccessTools.FieldRef<CompOrbitalBeam, int> BeamFadeOutDurationRef =
        AccessTools.FieldRefAccess<CompOrbitalBeam, int>("fadeOutDuration");
    private static readonly AccessTools.FieldRef<CompOrbitalBeam, float> BeamAngleRef =
        AccessTools.FieldRefAccess<CompOrbitalBeam, float>("angle");

    private readonly record struct QuantizedVisual(
        string DefName,
        ushort QX,
        ushort QZ,
        ushort QW,
        ushort QH,
        byte QRot,
        byte Alpha,
        uint Rgb,
        ReplicaVisualThingFlags Flags);

    private sealed class HostState
    {
        public readonly Dictionary<int, QuantizedVisual> Sent = new();
        public float NextCheckAt;
    }

    private sealed class ProjectedOverlay
    {
        public int ThingId;
        public string DefName = string.Empty;
        public ReplicaVisualThingFlags Flags;
        public float CurX, CurZ, CurW, CurH, CurRot, CurAlpha;
        public float TargetX, TargetZ, TargetW, TargetH, TargetRot, TargetAlpha;
        public Color Tint = Color.white;
        public long LastUpdatedSeq;
    }

    private const int MaxOverlays = 96;
    private const float ActiveCheckIntervalSec = 0.20f;
    private const float IdleCheckIntervalSec = 0.35f;

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();
    private static readonly HashSet<int> ScratchSeen = new();
    private static readonly List<int> ScratchRemoved = new();

    private static readonly Dictionary<int, ProjectedOverlay> Overlays = new();
    private static readonly Dictionary<string, (ThingDef? Def, Material? Mat)> DefCache = new(StringComparer.Ordinal);
    private static readonly MaterialPropertyBlock PropBlock = new();
    private static long _updateSeq;

    private static Material? _beamMat;
    private static Material? _beamEndMat;
    private static bool _beamMatsResolved;

    private sealed class SyntheticId(int id)
    {
        public readonly int Id = id;
    }

    private static readonly ConditionalWeakTable<Thing, SyntheticId> SyntheticIds = new();
    private static int _nextSyntheticId;

    internal static int ResolveVisualId(Thing t)
    {
        if (t.thingIDNumber > 0)
            return t.thingIDNumber;
        return SyntheticIds.GetValue(t, static _ =>
            new SyntheticId(-100 - System.Threading.Interlocked.Increment(ref _nextSyntheticId))).Id;
    }

    internal static int ActiveCount => Overlays.Count;

    internal static bool HasOverlay(string defName)
    {
        foreach (var o in Overlays.Values)
            if (string.Equals(o.DefName, defName, StringComparison.Ordinal))
                return true;
        return false;
    }

    internal static void Clear()
    {
        Overlays.Clear();
    }

    internal static void ResetHostMap(Map? map)
    {
        if (map != null)
            HostStates.Remove(map);
    }

    internal static bool IsDue(Map map, float now)
    {
        if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map) || map.dynamicDrawManager == null)
            return false;
        var state = HostStates.GetValue(map, static _ => new HostState());
        return now >= state.NextCheckAt;
    }

    // Collect visual objects for the current view.
    internal static (List<ReplicaVisualThing>? Upserts, List<int>? RemovedIds, bool Full) Capture(
        Map map, bool initial, float now, ReplicaViewportPolicy? views)
    {
        if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map) || map.dynamicDrawManager == null)
            return (null, null, false);

        var state = HostStates.GetValue(map, static _ => new HostState());
        state.NextCheckAt = now + (state.Sent.Count > 0 ? ActiveCheckIntervalSec : IdleCheckIntervalSec);

        var drawThings = map.dynamicDrawManager.DrawThings;
        ScratchSeen.Clear();
        ScratchRemoved.Clear();

        List<ReplicaVisualThing>? upserts = null;
        int nowTick = Find.TickManager?.TicksGame ?? 0;

        if (initial)
            state.Sent.Clear();

        for (int i = 0; i < drawThings.Count; i++)
        {
            Thing? t = drawThings[i];
            if (t == null || t.Destroyed || !t.Spawned || t.def == null)
                continue;
            if (t is Blueprint or Frame or Projectile or Explosion or MoteText or MoteBubble
                or MoteProgressBar or MoteLeaf or MoteDualAttached_Cards or PawnFlyer)
                continue;
            if (ReplicaShotSampler.IsShot(t))
                continue;

            string? defName = null;
            Vector3 pos = default;
            float w = 0f, h = 0f, rot = 0f, alpha = 0f;
            Color tint = Color.white;
            ReplicaVisualThingFlags flags = ReplicaVisualThingFlags.None;

            try
            {
                if (t is Mote m)
                {
                    if (m.paused) continue;
                    if (m.def.graphicData == null && m.def.graphic == null) continue;
                    if (m.def.modContentPack == null || m.def.modContentPack.IsOfficialMod)
                    {
                        string dn = m.def.defName;
                        if (string.IsNullOrEmpty(dn) || dn.StartsWith("Mote_Feedback", StringComparison.Ordinal) ||
                            NoisyVanillaMotes.Contains(dn))
                            continue;
                    }
                    bool isMoteGraphic = m.def.graphic is Graphic_Mote ||
                        (m.def.graphicData?.graphicClass != null && typeof(Graphic_Mote).IsAssignableFrom(m.def.graphicData.graphicClass));
                    Vector2 drawSize = m.def.graphicData?.drawSize ?? m.def.graphic?.drawSize ?? Vector2.one;
                    if (isMoteGraphic)
                    {
                        float mAlpha = m.Alpha;
                        if (mAlpha <= 0.02f) continue;
                        if (m is MoteDualAttached && m.exactPosition == Vector3.zero && UpdateDualAttachedMethod != null)
                        {
                            try { UpdateDualAttachedMethod.Invoke(m, null); }
                            catch { }
                        }
                        Vector3 ex = m.ExactScale;
                        w = Math.Max(0.05f, MathF.Abs(ex.x * drawSize.x));
                        h = Math.Max(0.05f, MathF.Abs(ex.z * drawSize.y));
                        rot = m.exactRotation;
                        tint = m.instanceColor;
                        alpha = Math.Clamp(tint.a * mAlpha, 0f, 1f);
                    }
                    else
                    {
                        // Non-Graphic_Mote (e.g. Graphic_Single/Graphic_Multi): RimWorld's Graphic.DrawWorker
                        // draws MeshPool.GridPlane(drawSize) directly and ignores Mote.ExactScale/exactRotation/Alpha.
                        w = Math.Max(0.05f, MathF.Abs(drawSize.x));
                        h = Math.Max(0.05f, MathF.Abs(drawSize.y));
                        rot = m.Rotation.AsAngle;
                        tint = m.instanceColor;
                        alpha = Math.Clamp(tint.a, 0f, 1f);
                        if (alpha <= 0.02f) continue;
                    }
                    pos = m.DrawPos;
                    defName = m.def.defName;
                }
                else if (t is Skyfaller sf)
                {
                    ThingDef? visualDef = sf.def.graphicData != null
                        ? sf.def
                        : (sf.innerContainer is { Any: true } ? sf.innerContainer[0]?.def : null);
                    if (visualDef?.graphicData == null) continue;
                    pos = sf.DrawPos;
                    w = visualDef.graphicData.drawSize.x;
                    h = visualDef.graphicData.drawSize.y;
                    rot = sf.def.skyfaller?.rotateGraphicTowardsDirection == true ? sf.angle : sf.Rotation.AsAngle;
                    tint = sf.DrawColor;
                    alpha = Math.Clamp(tint.a, 0f, 1f);
                    defName = visualDef.defName;
                    flags = ReplicaVisualThingFlags.Skyfaller;
                }
                else if (t is ThingWithComps twc && twc.GetComp<CompOrbitalBeam>() is { } beam)
                {
                    int startTick = BeamStartTickRef(beam);
                    int totalDur = BeamTotalDurationRef(beam);
                    int fadeOut = BeamFadeOutDurationRef(beam);
                    int ticksPassed = nowTick - startTick;
                    int ticksLeft = totalDur - ticksPassed;
                    if (ticksLeft <= 0) continue;
                    float beamAlpha = fadeOut > 0 && ticksLeft < fadeOut
                        ? Math.Clamp((float)ticksLeft / fadeOut, 0f, 1f)
                        : 1f;
                    pos = twc.DrawPos;
                    w = Math.Max(0.5f, beam.Props.width);
                    h = Math.Max(1f, (map.Size.z - pos.z) * 1.4142135f);
                    rot = BeamAngleRef(beam);
                    tint = beam.Props.color;
                    alpha = Math.Clamp(tint.a * beamAlpha, 0f, 1f);
                    defName = twc.def.defName;
                    flags = ReplicaVisualThingFlags.OrbitalBeam;
                }
                else if (t.def.category == ThingCategory.Ethereal &&
                         t.def.drawerType != DrawerType.None &&
                         t.def.graphicData != null)
                {
                    pos = t.DrawPos;
                    w = t.def.graphicData.drawSize.x;
                    h = t.def.graphicData.drawSize.y;
                    rot = t.Rotation.AsAngle;
                    tint = t.DrawColor;
                    alpha = Math.Clamp(tint.a, 0f, 1f);
                    defName = t.def.defName;
                }
                else
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrEmpty(defName) || defName.Length > ReplicaEnvironment.MaxDefNameLength)
                continue;
            if (!float.IsFinite(pos.x) || !float.IsFinite(pos.z) || !float.IsFinite(w) || !float.IsFinite(h) || alpha <= 0.01f)
                continue;

            var cell = new IntVec3((int)pos.x, 0, (int)pos.z);
            if (!t.def.seeThroughFog && cell.InBounds(map) && cell.Fogged(map))
                continue;
            if (views != null && !views.IsNearAnyView(cell.x, cell.z, 16))
                continue;

            int id = ResolveVisualId(t);
            ScratchSeen.Add(id);

            ushort qx = (ushort)Math.Clamp((int)MathF.Round(pos.x * 64f), 0, 65535);
            ushort qz = (ushort)Math.Clamp((int)MathF.Round(pos.z * 64f), 0, 65535);
            ushort qw = (ushort)Math.Clamp((int)MathF.Round(Math.Max(0f, w) * 64f), 0, 65535);
            ushort qh = (ushort)Math.Clamp((int)MathF.Round(Math.Max(0f, h) * 64f), 0, 65535);
            byte qRot = (byte)Math.Clamp((int)MathF.Round((((rot % 360f) + 360f) % 360f) * (256f / 360f)), 0, 255);
            byte r = (byte)Math.Clamp((int)MathF.Round(tint.r * 255f), 0, 255);
            byte g = (byte)Math.Clamp((int)MathF.Round(tint.g * 255f), 0, 255);
            byte b = (byte)Math.Clamp((int)MathF.Round(tint.b * 255f), 0, 255);
            byte a = (byte)Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255);
            uint rgb = ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8);

            if (!initial && state.Sent.TryGetValue(id, out var prev))
            {
                if (string.Equals(defName, prev.DefName, StringComparison.Ordinal) &&
                    flags == prev.Flags &&
                    rgb == prev.Rgb &&
                    Math.Abs(qx - prev.QX) <= 1 &&
                    Math.Abs(qz - prev.QZ) <= 1 &&
                    Math.Abs(qw - prev.QW) <= 1 &&
                    Math.Abs(qh - prev.QH) <= 1 &&
                    AngleDelta(qRot, prev.QRot) <= 1 &&
                    Math.Abs(a - prev.Alpha) <= 4)
                {
                    continue;
                }
            }

            if ((upserts?.Count ?? 0) >= ReplicaEnvironment.MaxVisualThings)
                continue;

            var wireFlags = flags & ~ReplicaVisualThingFlags.HasColor;
            if (r != 255 || g != 255 || b != 255)
                wireFlags |= ReplicaVisualThingFlags.HasColor;

            state.Sent[id] = new QuantizedVisual(defName, qx, qz, qw, qh, qRot, a, rgb, flags);
            upserts ??= new List<ReplicaVisualThing>(Math.Min(16, ReplicaEnvironment.MaxVisualThings));
            upserts.Add(new ReplicaVisualThing(id, defName, pos.x, pos.z, w, h, rot, rgb | a, wireFlags));
        }

        List<int>? removedIds = null;
        if (!initial && state.Sent.Count > 0)
        {
            foreach (var id in state.Sent.Keys)
            {
                if (!ScratchSeen.Contains(id))
                    ScratchRemoved.Add(id);
            }
            if (ScratchRemoved.Count > 0)
            {
                removedIds = new List<int>(Math.Min(ScratchRemoved.Count, ReplicaEnvironment.MaxVisualRemovals));
                for (int i = 0; i < ScratchRemoved.Count; i++)
                {
                    int id = ScratchRemoved[i];
                    state.Sent.Remove(id);
                    if (removedIds.Count < ReplicaEnvironment.MaxVisualRemovals)
                        removedIds.Add(id);
                }
            }
        }

        state.NextCheckAt = now + (state.Sent.Count > 0 ? ActiveCheckIntervalSec : IdleCheckIntervalSec);
        return (upserts, removedIds, initial);
    }

    private static int AngleDelta(byte a, byte b)
    {
        int d = Math.Abs(a - b);
        return d > 128 ? 256 - d : d;
    }

    // Reconcile objects using the host IDs.
    internal static void Apply(Map map, List<ReplicaVisualThing>? upserts, List<int>? removedIds, bool full)
    {
        if (map == null || map.Disposed || !ReplicaClientManager.IsReplicaMap(map))
            return;

        if (full)
            Overlays.Clear();

        if (removedIds is { Count: > 0 })
        {
            for (int i = 0; i < removedIds.Count; i++)
                Overlays.Remove(removedIds[i]);
        }

        if (upserts is { Count: > 0 })
        {
            long seq = ++_updateSeq;
            for (int i = 0; i < upserts.Count; i++)
            {
                var vt = upserts[i];
                Color tint = new(
                    ((vt.ColorRgba >> 24) & 0xFFu) / 255f,
                    ((vt.ColorRgba >> 16) & 0xFFu) / 255f,
                    ((vt.ColorRgba >> 8) & 0xFFu) / 255f,
                    1f);
                float alpha = (vt.ColorRgba & 0xFFu) / 255f;

                if (Overlays.TryGetValue(vt.ThingId, out var existing) &&
                    string.Equals(existing.DefName, vt.DefName, StringComparison.Ordinal) &&
                    existing.Flags == vt.Flags &&
                    MathF.Abs(existing.CurX - vt.X) <= 12f &&
                    MathF.Abs(existing.CurZ - vt.Z) <= 12f)
                {
                    existing.TargetX = vt.X;
                    existing.TargetZ = vt.Z;
                    existing.TargetW = vt.Width;
                    existing.TargetH = vt.Height;
                    existing.TargetRot = vt.Rotation;
                    existing.TargetAlpha = alpha;
                    existing.Tint = tint;
                    existing.LastUpdatedSeq = seq;
                }
                else
                {
                    if (!Overlays.ContainsKey(vt.ThingId) && Overlays.Count >= MaxOverlays)
                        EvictOldest();
                    Overlays[vt.ThingId] = new ProjectedOverlay
                    {
                        ThingId = vt.ThingId,
                        DefName = vt.DefName,
                        Flags = vt.Flags,
                        CurX = vt.X,
                        CurZ = vt.Z,
                        CurW = vt.Width,
                        CurH = vt.Height,
                        CurRot = vt.Rotation,
                        CurAlpha = alpha,
                        TargetX = vt.X,
                        TargetZ = vt.Z,
                        TargetW = vt.Width,
                        TargetH = vt.Height,
                        TargetRot = vt.Rotation,
                        TargetAlpha = alpha,
                        Tint = tint,
                        LastUpdatedSeq = seq
                    };
                }
            }
        }
    }

    private static void EvictOldest()
    {
        int oldestId = 0;
        long oldestSeq = long.MaxValue;
        bool found = false;
        foreach (var kv in Overlays)
        {
            if (kv.Value.LastUpdatedSeq < oldestSeq)
            {
                oldestSeq = kv.Value.LastUpdatedSeq;
                oldestId = kv.Key;
                found = true;
            }
        }
        if (found)
            Overlays.Remove(oldestId);
    }

    // Draw the mirrored objects in the active map.
    internal static void Draw(Map map)
    {
        if (Overlays.Count == 0 || !WorldRendererUtility.DrawingMap || map == null || map.Disposed ||
            !ReplicaClientManager.IsReplicaMap(map))
            return;

        CellRect viewRect = Find.CameraDriver.CurrentViewRect.ExpandedBy(8);
        float lerp = Math.Clamp(Time.deltaTime * 12f, 0f, 1f);

        foreach (var o in Overlays.Values)
        {
            o.CurX = Mathf.Lerp(o.CurX, o.TargetX, lerp);
            o.CurZ = Mathf.Lerp(o.CurZ, o.TargetZ, lerp);
            o.CurW = Mathf.Lerp(o.CurW, o.TargetW, lerp);
            o.CurH = Mathf.Lerp(o.CurH, o.TargetH, lerp);
            o.CurRot = Mathf.LerpAngle(o.CurRot, o.TargetRot, lerp);
            o.CurAlpha = Mathf.Lerp(o.CurAlpha, o.TargetAlpha, lerp);

            if (o.CurAlpha <= 0.01f)
                continue;

            try
            {
                if ((o.Flags & ReplicaVisualThingFlags.OrbitalBeam) != 0)
                {
                    DrawOrbitalBeam(o, viewRect);
                    continue;
                }

                int pad = Math.Clamp((int)MathF.Ceiling(Math.Max(o.CurW, o.CurH) * 0.5f), 0, 32);
                var bounds = new CellRect((int)o.CurX - pad, (int)o.CurZ - pad, pad * 2 + 1, pad * 2 + 1);
                if (!viewRect.Overlaps(bounds))
                    continue;

                var (def, mat) = ResolveDefMaterial(o.DefName);
                if (def == null || mat == null)
                    continue;

                float y = ((o.Flags & ReplicaVisualThingFlags.Skyfaller) != 0
                    ? AltitudeLayer.Skyfaller.AltitudeFor()
                    : def.altitudeLayer.AltitudeFor()) + (Math.Abs(o.ThingId % 97) * 0.0002f);

                Color baseColor = mat.HasProperty(ShaderPropertyIDs.Color) ? mat.color : Color.white;
                Color finalColor = new(
                    baseColor.r * o.Tint.r,
                    baseColor.g * o.Tint.g,
                    baseColor.b * o.Tint.b,
                    baseColor.a * o.CurAlpha);

                PropBlock.Clear();
                PropBlock.SetColor(ShaderPropertyIDs.Color, finalColor);
                var matrix = Matrix4x4.TRS(
                    new Vector3(o.CurX, y, o.CurZ),
                    Quaternion.AngleAxis(o.CurRot, Vector3.up),
                    new Vector3(Math.Max(0.05f, o.CurW), 1f, Math.Max(0.05f, o.CurH)));
                Graphics.DrawMesh(MeshPool.plane10, matrix, mat, 0, null, 0, PropBlock,
                    UnityEngine.Rendering.ShadowCastingMode.Off, false, null,
                    UnityEngine.Rendering.LightProbeUsage.Off, null);
            }
            catch
            {
                // Ignore broken third-party shaders so rendering remains uninterrupted.
            }
        }
    }

    private static void DrawOrbitalBeam(ProjectedOverlay o, CellRect viewRect)
    {
        if (!_beamMatsResolved)
        {
            _beamMatsResolved = true;
            try
            {
                _beamMat = MaterialPool.MatFrom("Other/OrbitalBeam", ShaderDatabase.MoteGlow, MapMaterialRenderQueues.OrbitalBeam);
                _beamEndMat = MaterialPool.MatFrom("Other/OrbitalBeamEnd", ShaderDatabase.MoteGlow, MapMaterialRenderQueues.OrbitalBeam);
            }
            catch
            {
                _beamMat = null;
                _beamEndMat = null;
            }
        }
        if (_beamMat == null || _beamEndMat == null)
            return;

        int pad = Math.Clamp((int)MathF.Ceiling(o.CurW * 2f), 4, 32);
        var centerCell = new IntVec3((int)o.CurX, 0, (int)o.CurZ);
        if (!viewRect.ExpandedBy(pad).Contains(centerCell) && o.CurZ > viewRect.maxZ)
            return;

        float width = Math.Max(0.5f, o.CurW);
        float len = Math.Max(1f, o.CurH);
        float beamEndHeight = width * 0.5f;
        float y = AltitudeLayer.MetaOverlays.AltitudeFor();
        Vector3 drawPos = new(o.CurX, y, o.CurZ);
        Vector3 dir = Vector3Utility.FromAngleFlat(o.CurRot - 90f);
        Vector3 beamCenter = drawPos + dir * (len * 0.5f + beamEndHeight * 0.5f);
        beamCenter.y = y;

        Color color = new(o.Tint.r, o.Tint.g, o.Tint.b, o.CurAlpha);
        PropBlock.Clear();
        PropBlock.SetColor(ShaderPropertyIDs.Color, color);

        Quaternion q = Quaternion.Euler(0f, o.CurRot, 0f);
        var beamMatrix = Matrix4x4.TRS(beamCenter, q, new Vector3(width, 1f, len));
        Graphics.DrawMesh(MeshPool.plane10, beamMatrix, _beamMat, 0, null, 0, PropBlock,
            UnityEngine.Rendering.ShadowCastingMode.Off, false, null,
            UnityEngine.Rendering.LightProbeUsage.Off, null);

        var endMatrix = Matrix4x4.TRS(drawPos, q, new Vector3(width, 1f, beamEndHeight));
        Graphics.DrawMesh(MeshPool.plane10, endMatrix, _beamEndMat, 0, null, 0, PropBlock,
            UnityEngine.Rendering.ShadowCastingMode.Off, false, null,
            UnityEngine.Rendering.LightProbeUsage.Off, null);
    }

    private static (ThingDef? Def, Material? Mat) ResolveDefMaterial(string defName)
    {
        if (DefCache.TryGetValue(defName, out var cached))
            return cached;

        ThingDef? def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
        Material? mat = null;
        if (def != null)
        {
            try
            {
                mat = def.graphic?.MatSingle ?? def.graphicData?.Graphic?.MatSingle;
            }
            catch
            {
                mat = null;
            }
        }
        var entry = (def, mat);
        DefCache[defName] = entry;
        return entry;
    }
}
