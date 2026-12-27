using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimSphere.Client.World;

/// <summary>
/// Permission-gated Odyssey gravship launch request &amp; host confirmation flow.
/// Co-op guests can request a launch from the replica pilot console; only the host
/// approves and configures the launch ritual / landing destination.
/// </summary>
internal static class GravshipCoopGuard
{
    private static bool _pendingConfirmation;

    private static void SendFollowUp(RemoteCommandPacket cmd, bool success, string message)
    {
        RimSphereRuntime.Transport.Send(new RemoteReplyPacket
        {
            RequestId = "grav-" + Guid.NewGuid().ToString("N")[..8],
            SettlementKey = cmd.SettlementKey,
            TargetPlayerId = cmd.SenderPlayerId,
            Success = success,
            Message = message
        });
    }

    internal static bool TryInterceptHostPilotOrder(
        Map map,
        List<Pawn> pawns,
        Vector3 pos,
        int targetId,
        FloatMenuOption chosen,
        RemoteCommandPacket cmd)
    {
        if (!ModsConfig.OdysseyActive) return false;
        string pilotLabel = "PilotGravship".Translate().ToString();
        if (!string.Equals(chosen.Label, pilotLabel, StringComparison.Ordinal)) return false;

        Thing? console = null;
        if (targetId > 0)
            console = map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == targetId && t.TryGetComp<CompPilotConsole>() != null);
        if (console == null && pos.ToIntVec3().InBounds(map))
            console = pos.ToIntVec3().GetThingList(map).FirstOrDefault(t => t.TryGetComp<CompPilotConsole>() != null);
        if (console == null || !console.TryGetComp<CompPilotConsole>(out var comp))
            return false;

        AcceptanceReport canUse = comp.CanUseNow();
        if (!canUse.Accepted)
        {
            SendFollowUp(cmd, false, string.IsNullOrEmpty(canUse.Reason) ? "逆重飞船当前无法发射。" : canUse.Reason);
            return true;
        }

        if (_pendingConfirmation)
        {
            RimSphereRuntime.Transport.Send(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = cmd.SenderPlayerId,
                Success = false,
                Message = "已有待房主确认的逆重飞船发射申请，请稍候。"
            });
            return true;
        }

        Pawn? leadPawn = pawns.FirstOrDefault(p => p.Spawned && !p.Dead && !p.Downed &&
                p.skills?.GetSkill(SkillDefOf.Intellectual)?.TotallyDisabled != true)
            ?? pawns.FirstOrDefault();
        string pawnName = leadPawn?.LabelShortCap ?? "殖民者";

        RimSphereRuntime.Transport.Send(new RemoteReplyPacket
        {
            RequestId = cmd.RequestId,
            SettlementKey = cmd.SettlementKey,
            TargetPlayerId = cmd.SenderPlayerId,
            Success = true,
            Message = "已向房主发送逆重飞船发射申请，等待房主确认..."
        });

        _pendingConfirmation = true;
        bool decided = false;
        var text = $"共管成员「{cmd.SenderName}」请求发射逆重飞船（由 {pawnName} 操作飞船控制台）。\n\n" +
                   "发射仪式界面和落点选择将由房主操作；若当前地图未建造逆重锚，起飞后原地图将被永久放弃。\n\n" +
                   "是否同意立即打开逆重飞船发射界面？";
        var dialog = new LaunchApprovalDialog(text, () =>
        {
            decided = true;
            _pendingConfirmation = false;
            if (console.Destroyed || !console.Spawned || console.Map != map || map.Disposed)
            {
                SendFollowUp(cmd, false, "飞船控制台已不可用，发射已取消。");
                return;
            }
            var report = comp.CanUseNow();
            if (!report.Accepted)
            {
                SendFollowUp(cmd, false, string.IsNullOrEmpty(report.Reason) ? "逆重飞船当前无法发射。" : report.Reason);
                return;
            }
            Pawn? pilot = pawns.FirstOrDefault(p => p.Spawned && !p.Dead && !p.Downed && p.Map == map &&
                    p.skills?.GetSkill(SkillDefOf.Intellectual)?.TotallyDisabled != true)
                ?? map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => !p.Dead && !p.Downed &&
                    p.skills?.GetSkill(SkillDefOf.Intellectual)?.TotallyDisabled != true);
            if ((pilot?.Ideo?.GetPrecept(PreceptDefOf.GravshipLaunch)
                ?? Faction.OfPlayer.ideos?.PrimaryIdeo?.GetPrecept(PreceptDefOf.GravshipLaunch)) is Precept_Ritual ritual)
            {
                ritual.ShowRitualBeginWindow(console, null, pilot);
            }
            else if (pilot != null)
            {
                pilot.jobs?.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.PilotConsole, console), JobTag.Misc);
            }
            SendFollowUp(cmd, true, "房主已同意发射逆重飞船，正在准备起飞...");
        }, () =>
        {
            if (decided) return;
            decided = true;
            _pendingConfirmation = false;
            SendFollowUp(cmd, false, "房主拒绝了本次逆重飞船发射申请。");
        });
        Find.WindowStack?.Add(dialog);
        return true;
    }

    private sealed class LaunchApprovalDialog : Dialog_MessageBox
    {
        private readonly Action _onClosed;

        public LaunchApprovalDialog(string text, Action onAccept, Action onReject)
            : base(text, "同意并打开发射", onAccept, "拒绝", onReject, "逆重飞船发射申请", buttonADestructive: false, acceptAction: onAccept, cancelAction: onReject)
        {
            _onClosed = onReject;
            doCloseX = true;
        }

        public override void PostClose()
        {
            _onClosed();
            base.PostClose();
        }
    }

    [HarmonyPatch(typeof(CompPilotConsole), nameof(CompPilotConsole.CompGetGizmosExtra))]
    private static class ReplicaPilotConsoleGizmo
    {
        private static bool Prepare() => AccessTools.TypeByName("RimWorld.CompPilotConsole") != null;

        private static void Postfix(CompPilotConsole __instance, ref IEnumerable<Gizmo> __result)
        {
            if (!ModsConfig.OdysseyActive || !ReplicaClientManager.IsReplicaMap(__instance.parent?.Map))
                return;
            __result = BuildReplicaGizmos(__instance);
        }

        private static IEnumerable<Gizmo> BuildReplicaGizmos(CompPilotConsole console)
        {
            var button = new Command_Action
            {
                defaultLabel = "申请发射逆重飞船",
                defaultDesc = "向房主发送逆重飞船发射申请；房主同意后将由房主选择起飞参数与目的地，起飞后共管画面会自动同步到新地图。",
                icon = CompLaunchable.LaunchCommandTex,
                action = () =>
                {
                    if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(console.parent.Map))
                        return;
                    if (!ReplicaClientManager.TryGetRemoteId(console.parent, out int consoleRemoteId))
                    {
                        Messages.Message("飞船控制台尚未同步完成，请稍候。", MessageTypeDefOf.RejectInput, false);
                        return;
                    }
                    int pilotRemoteId = ReplicaClientManager.FindEligiblePlayerPilotRemoteId();
                    if (pilotRemoteId == 0)
                    {
                        Messages.Message("没有可操控的智识技能殖民者来申请发射逆重飞船。", MessageTypeDefOf.RejectInput, false);
                        return;
                    }
                    RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                    {
                        RequestId = Guid.NewGuid().ToString("N")[..10],
                        SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                        Kind = RemoteCommandKind.FloatMenuInvoke,
                        PawnIds = [pilotRemoteId],
                        ClickedThingIds = [consoleRemoteId],
                        ClickX = console.parent.Position.x + 0.5f,
                        ClickZ = console.parent.Position.z + 0.5f,
                        Label = "PilotGravship".Translate().ToString()
                    });
                }
            };
            if (!ReplicaClientManager.CurrentPermissions.HasFlag(ColonyPermissionFlags.ControlHostPawns))
                button.Disable("需要房主授予小人控制权限");
            yield return button;
        }
    }
}
