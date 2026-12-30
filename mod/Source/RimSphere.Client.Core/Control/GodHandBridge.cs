using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Control;

// Optional PA_GodHands integration. One release = one order, never transmit a
// mouse stream. The owner's mod is responsible for progression and costs.
internal static class GodHandBridge
{
    private static readonly Type? Tool = AccessTools.TypeByName("GodHandMod.Designator_GodHand");
    private static readonly Type? Controller = AccessTools.TypeByName("GodHandMod.GodHandController");
    private static readonly Type? HandInput = AccessTools.TypeByName("GodHandMod.GodHandInput");
    private static Thing? _dragged;
    private static object? _tool;

    [HarmonyPatch]
    private static class Drag
    {
        private static bool Prepare() => Tool?.GetMethod("HandleInput", BindingFlags.Instance | BindingFlags.NonPublic) != null;
        private static MethodBase TargetMethod() => AccessTools.Method(Tool, "HandleInput");
        private static bool Prefix(object __instance)
        {
            Map map = Find.CurrentMap;
            if (!ReplicaClientManager.IsReplicaMap(map)) return true;
            var cell = Verse.UI.MouseCell();
            if (Input.GetMouseButtonDown(0))
            {
                _dragged = null;
                if (!cell.InBounds(map)) return false;
                if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
                {
                    DeveloperOrders.Reject(RimText.Get("共管神之手目前只支持单个小人或物品。"));
                    return false;
                }
                bool item = AccessTools.Field(Tool, "currentMode").GetValue(__instance)?.ToString() == "Item";
                _dragged = AccessTools.Method(Tool, item ? "FindThingUnderMouse" : "FindPawnUnderMouse")
                    .Invoke(__instance, null) as Thing;
                _tool = __instance;
            }
            if (_dragged == null || _tool != __instance) return false;
            if (_dragged.Map != map || !cell.InBounds(map) || Input.GetMouseButton(1))
            {
                _dragged = null;
                return false;
            }
            if (Input.GetMouseButton(0))
            {
                GenDraw.DrawLineBetween(_dragged.DrawPos, cell.ToVector3Shifted(), SimpleColor.White);
                return false;
            }
            var target = _dragged;
            _dragged = null;
            if (Input.GetMouseButtonUp(0) && cell != target.Position &&
                ReplicaClientManager.TryGetRemoteId(target, out int id))
                DeveloperOrders.Send(new RemoteCommandPacket
                {
                    Kind = RemoteCommandKind.GodHandMove, DefName = target.def.defName,
                    ClickedThingIds = [id], PackedCells = [RemoteCommandPacket.PackCell(cell.x, cell.z)]
                });
            return false;
        }
    }

    internal static string? Move(Map map, Thing thing, string expected, IntVec3 to)
    {
        if (Controller == null || HandInput == null) return RimText.Get("房主没有启用兼容的神之手。");
        if (thing.def.defName != expected || (thing is not Pawn && thing.def.category != ThingCategory.Item) ||
            !to.InBounds(map) || to.Fogged(map) || !to.Standable(map) || thing.Position == to ||
            thing.Position.Fogged(map) || thing is Pawn { Dead: true })
            return RimText.Get("神之手目标或落点不可用。");
        if (AccessTools.Property(HandInput, "IsVirtual")?.GetValue(null) is not false)
            return RimText.Get("房主的神之手正忙。");
        var controller = Activator.CreateInstance(Controller);
        var release = AccessTools.Method(Controller, "ForceReleaseGrab");
        var end = AccessTools.Method(HandInput, "EndVirtual");
        if (controller == null || release == null || end == null) return RimText.Get("神之手版本不兼容。");
        IntVec3 from = thing.Position;
        try
        {
            AccessTools.Method(HandInput, "BeginVirtual").Invoke(null, [from.ToVector3Shifted()]);
            AccessTools.Method(Controller, thing is Pawn ? "TryStartGrab" : "TryStartGrabItem")
                .Invoke(controller, [map, thing, from]);
            AccessTools.Method(HandInput, "SetVirtualPosition").Invoke(null, [to.ToVector3Shifted()]);
            AccessTools.Method(Controller, "UpdateDragged").Invoke(controller, [map, to, Time.time]);
            AccessTools.Method(Controller, "ReleaseGrab").Invoke(controller, [map, to, Time.time]);
        }
        finally
        {
            try { release.Invoke(controller, null); }
            finally { end.Invoke(null, null); }
        }
        return thing.Destroyed || (thing.Spawned && thing.Position != from)
            ? null : RimText.Get("神之手未移动目标，请检查房主的解锁、暂停及消耗条件。");
    }
}
