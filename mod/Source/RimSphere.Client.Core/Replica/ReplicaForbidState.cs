using HarmonyLib;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

// Read the same switch as the native "Allow" button and the red cross. An
// AI query (IsForbidden for a faction) can be overridden by a work/hauling mod.
[HarmonyPatch(typeof(CompForbiddable), nameof(CompForbiddable.Forbidden), MethodType.Setter)]
internal static class ReplicaForbidState
{
    private static readonly Action<CompForbiddable> Refresh =
        AccessTools.MethodDelegate<Action<CompForbiddable>>(
            AccessTools.Method(typeof(CompForbiddable), "UpdateOverlayHandle"));

    private static void Prefix(CompForbiddable __instance, out bool __state) => __state = __instance.Forbidden;

    private static void Postfix(CompForbiddable __instance, bool __state)
    {
        if (ReplicaHostSampler.IsSamplingAny && __state != __instance.Forbidden &&
            __instance.parent is { Spawned: true } thing)
            ReplicaHostSampler.NotifyForbidChanged(thing);
    }

    internal static bool Read(Thing thing) =>
        thing is ThingWithComps item && item.GetComp<CompForbiddable>()?.Forbidden == true;

    internal static void Apply(Thing thing, bool forbidden)
    {
        if (thing is not ThingWithComps item || item.GetComp<CompForbiddable>() is not { } comp) return;
        if (comp.Forbidden != forbidden) comp.Forbidden = forbidden;
        if (!thing.Spawned || thing.Map?.overlayDrawer is not { } drawer) return;
        var handle = drawer.GetOverlaysHandle(thing);
        if (handle == null) return;
        bool visible = (handle.OverlayTypes & (OverlayTypes.Forbidden | OverlayTypes.ForbiddenBig)) != 0;
        if (visible != forbidden) Refresh(comp);
    }
}
