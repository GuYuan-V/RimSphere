using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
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
    [ThreadStatic] private static bool _applyingFromHost;
    private static float _lastDeniedToastAt;

    private static bool Prefix(CompForbiddable __instance, bool __0, out bool __state)
    {
        __state = __instance.Forbidden;
        if (_applyingFromHost || __instance.parent is not { Spawned: true } thing ||
            !ReplicaClientManager.IsReplicaMap(thing.Map))
            return true;

        if (__0 == __state) return false;
        if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(thing.Map))
            return false;
        if (!ReplicaClientManager.CurrentPermissions.CanManageBillsAndForbid())
        {
            if (Time.realtimeSinceStartup - _lastDeniedToastAt > 1.5f)
            {
                _lastDeniedToastAt = Time.realtimeSinceStartup;
                Messages.Message(RimText.Get("房主未授权账单与物品允许/禁止权限。"), MessageTypeDefOf.RejectInput, false);
            }
            return false;
        }
        if (!ReplicaClientManager.TryGetRemoteId(thing, out int remoteId))
            return false;
        RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            RequestId = Guid.NewGuid().ToString("N")[..10],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            Kind = RemoteCommandKind.ToggleForbid,
            ClickedThingIds = [remoteId],
            BoolFlag = __0
        });
        return false;
    }

    private static void Postfix(CompForbiddable __instance, bool __state)
    {
        if (ReplicaHostSampler.IsSamplingAny && __state != __instance.Forbidden &&
            __instance.parent is { Spawned: true } thing)
            ReplicaHostSampler.NotifyItemChanged(thing);
    }

    internal static bool Read(Thing thing) =>
        thing is ThingWithComps item && item.GetComp<CompForbiddable>()?.Forbidden == true;

    internal static void Apply(Thing thing, bool forbidden)
    {
        if (thing is not ThingWithComps item || item.GetComp<CompForbiddable>() is not { } comp) return;
        bool prev = _applyingFromHost;
        _applyingFromHost = true;
        try
        {
            if (comp.Forbidden != forbidden) comp.Forbidden = forbidden;
        }
        finally { _applyingFromHost = prev; }
        if (!thing.Spawned || thing.Map?.overlayDrawer is not { } drawer) return;
        var handle = drawer.GetOverlaysHandle(thing);
        if (handle == null) return;
        bool visible = (handle.OverlayTypes & (OverlayTypes.Forbidden | OverlayTypes.ForbiddenBig)) != 0;
        if (visible != forbidden) Refresh(comp);
    }
}
