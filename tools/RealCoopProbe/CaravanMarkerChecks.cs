using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private sealed class MarkerTrace
    {
        public long OverlayAt = -1;
        public long RenderAt = -1;
    }

    // Key by instance so returning to a recreated replica cannot reuse an old draw.
    private static readonly ConditionalWeakTable<Pawn, MarkerTrace> markerTraces = new();
    private static bool markerProbeInstalled;

    private static void InstallMarkerProbe()
    {
        if (markerProbeInstalled) return;
        var patch = new Harmony("rimsphere.localprobe.marker");
        patch.Patch(AccessTools.Method(typeof(PawnUIOverlay), nameof(PawnUIOverlay.DrawPawnGUIOverlay)),
            postfix: new HarmonyMethod(typeof(Trial), nameof(ObservePawnOverlay)));
        patch.Patch(AccessTools.Method(typeof(OverlayDrawer), "RenderQuestionMarkOverlay", [typeof(Thing)]),
            postfix: new HarmonyMethod(typeof(Trial), nameof(ObserveMarkerRender)));
        markerProbeInstalled = true;
    }

    private static void ObservePawnOverlay(Pawn ___pawn, bool __runOriginal)
    {
        if (__runOriginal && ___pawn.Spawned && ___pawn.Map == Find.CurrentMap && !___pawn.Position.Fogged(___pawn.Map))
            markerTraces.GetOrCreateValue(___pawn).OverlayAt = Now;
    }

    // DrawOverlay only enqueues a request. Observe the native rendering method itself.
    private static void ObserveMarkerRender(Thing __0, bool __runOriginal)
    {
        if (__runOriginal && __0 is Pawn pawn && pawn.Spawned && pawn.Map == Find.CurrentMap)
            markerTraces.GetOrCreateValue(pawn).RenderAt = Now;
    }

    private static bool CheckMarkerProbe(Pawn pawn, bool expected, out string detail)
    {
        var trace = markerTraces.GetOrCreateValue(pawn);
        long now = Now;
        long overlayMs = trace.OverlayAt < 0 ? -1 : now - trace.OverlayAt;
        long renderMs = trace.RenderAt < 0 ? -1 : now - trace.RenderAt;
        bool visible = pawn.Spawned && pawn.Map == Find.CurrentMap && !pawn.Position.Fogged(pawn.Map);
        bool should = visible && pawn.ShouldShowQuestionMark();
        bool rendered = renderMs is >= 0 and <= 500;
        detail = $"pawn={pawn.thingIDNumber} visible={visible} expected={expected} should={should} rendered={rendered} overlayMs={overlayMs} renderMs={renderMs}";
        return visible && should == expected && rendered == expected && overlayMs is >= 0 and <= 500;
    }
}
