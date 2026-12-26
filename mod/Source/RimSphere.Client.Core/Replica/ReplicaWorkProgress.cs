using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Reads the host's real work bars. A replica has no running jobs and must not run
/// toil callbacks or spawn local effects to reconstruct progress.
/// </summary>
internal static class ReplicaWorkProgress
{
    private static readonly AccessTools.FieldRef<MoteDualAttached, MoteAttachLink> SecondLink =
        AccessTools.FieldRefAccess<MoteDualAttached, MoteAttachLink>("link2");
    private static readonly List<ReplicaWorkProgressDto> Empty = new();
    private static List<ReplicaWorkProgressDto> _displayed = Empty;

    public static List<ReplicaWorkProgressDto> Capture(Map map)
    {
        List<ReplicaWorkProgressDto>? bars = null;
        // Most motes are excluded from ListerThings. This short live effect list includes
        // mining, recipe work, delays and mod jobs that use ToilEffects.WithProgressBar.
        var effects = RealTime.moteList.allMotes;
        for (int i = 0; i < effects.Count; i++)
        {
            if (effects[i] is not MoteProgressBar bar || !bar.Spawned || bar.Map != map) continue;
            try
            {
                if (!float.IsFinite(bar.progress)) continue;
                Vector3 center = Center(bar);
                if (!float.IsFinite(center.x) || !float.IsFinite(center.z) || !center.ToIntVec3().InBounds(map)) continue;
                float offset = bar.offsetZ;
                if (!float.IsFinite(offset)) continue;
                if (offset is >= -0.8f and <= -0.3f && HasQualityOverlay(map, center)) offset += 0.25f;
                bars ??= new();
                bars.Add(ReplicaWorkProgressDto.Create(center.x, center.z + offset, bar.progress,
                    bar.alwaysShow || bar is MoteProgressBarAlwaysVisible));
                if (bars.Count == ReplicaWorkProgressDto.MaxBars) return bars;
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法读取工作进度条：{ex.Message}", 4926101);
            }
        }

        // Vanilla construction updates Frame.workDone directly, without a progress mote.
        // Limit the lookup to active player builders, including construction mechs.
        var workers = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer);
        for (int i = 0; i < workers.Count; i++)
        {
            Pawn worker = workers[i];
            if (worker.jobs?.curDriver is not JobDriver_ConstructFinishFrame ||
                worker.pather?.Moving == true || worker.CurJob?.targetA.Thing is not Frame frame ||
                !frame.Spawned || frame.Map != map || frame.workDone <= 0f) continue;
            try
            {
                float progress = frame.PercentComplete;
                if (!float.IsFinite(progress)) continue;
                Vector3 center = frame.DrawPos;
                var item = ReplicaWorkProgressDto.Create(center.x, center.z - 0.5f, progress, false);
                bars ??= new();
                if (!bars.Contains(item)) bars.Add(item);
                if (bars.Count == ReplicaWorkProgressDto.MaxBars) break;
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法读取施工进度：{ex.Message}", 4926102);
            }
        }
        return bars ?? Empty;
    }

    private static Vector3 Center(MoteProgressBar bar)
    {
        // exactPosition may still be the spawn cell when the host camera is elsewhere.
        // Refresh copies of both links without mutating the host's rendering state.
        var first = bar.link1;
        if (!first.Linked) return bar.exactPosition;
        if (!first.Target.ThingDestroyed) first.UpdateDrawPos();
        MoteAttachLink second = SecondLink(bar);
        if (!second.Linked) return first.LastDrawPos + bar.def.mote.attachedDrawOffset;
        if (!second.Target.ThingDestroyed) second.UpdateDrawPos();
        return (first.LastDrawPos + second.LastDrawPos) * 0.5f;
    }

    private static bool HasQualityOverlay(Map map, Vector3 center)
    {
        foreach (Thing thing in center.ToIntVec3().GetThingList(map))
            if (thing.TryGetComp<CompQuality>() != null && (thing.DrawPos - center).MagnitudeHorizontalSquared() < 0.0001f)
                return true;
        return false;
    }

    public static List<ReplicaWorkProgressDto>? CaptureChanged(Map map, ref List<ReplicaWorkProgressDto>? last, bool refresh)
    {
        var next = Capture(map);
        if (!refresh && last != null && (ReferenceEquals(last, next) || last.SequenceEqual(next))) return null;
        last = next;
        return next;
    }

    public static void Apply(List<ReplicaWorkProgressDto>? bars)
    {
        if (bars != null) _displayed = bars;
    }

    public static void Clear() => _displayed = Empty;

    [StaticConstructorOnStartup]
    private static class BarMaterials
    {
        public static readonly Material Filled = SolidColorMaterials.NewSolidColorMaterial(
            new Color(0.9f, 0.85f, 0.2f, 0.65f), ShaderDatabase.MetaOverlay);
        public static readonly Material EmptyBar = SolidColorMaterials.NewSolidColorMaterial(
            new Color(0.3f, 0.3f, 0.3f, 0.65f), ShaderDatabase.MetaOverlay);
    }

    public static void Draw(Map map)
    {
        if (!RimSphereMod.Settings.ShowWorkProgress) return;
        if (_displayed.Count == 0 || map != Find.CurrentMap || map != ReplicaClientManager.ActiveMap ||
            Find.ScreenshotModeHandler.Active || Find.CameraDriver == null) return;
        bool closest = Find.CameraDriver.CurrentZoom == CameraZoomRange.Closest;
        CellRect visible = Find.CameraDriver.CurrentViewRect.ExpandedBy(1);
        foreach (var bar in _displayed)
        {
            if (!closest && !bar.AlwaysShow) continue;
            var center = new Vector3(bar.X, AltitudeLayer.MetaOverlays.AltitudeFor(), bar.Z);
            var cell = center.ToIntVec3();
            if (!cell.InBounds(map) || !visible.Contains(cell)) continue;
            GenDraw.DrawFillableBar(new GenDraw.FillableBarRequest
            {
                center = center,
                size = new Vector2(0.68f, 0.12f),
                fillPercent = bar.Progress,
                filledMat = BarMaterials.Filled,
                unfilledMat = BarMaterials.EmptyBar,
                margin = 0.12f
            });
        }
    }
}
