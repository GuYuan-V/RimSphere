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
    private static readonly Dictionary<string, float> _launchCooldownUntil = new(StringComparer.OrdinalIgnoreCase);
    private static float _lastClientRequestAt;

    internal static void Clear()
    {
        _pendingConfirmation = false;
        _launchCooldownUntil.Clear();
        _lastClientRequestAt = 0f;
    }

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

    // Route launch requests through the owning colony.
    internal static bool TryHandleDirectLaunchRequest(Map map, RemoteCommandPacket cmd)
    {
        if (cmd.DefName != "GravshipLaunchRequest") return false;
        if (!ModsConfig.OdysseyActive)
        {
            RimSphereRuntime.Transport.Send(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = cmd.SenderPlayerId,
                Success = false,
                Message = RimText.Get("房主未启用 Odyssey DLC，无法发射逆重飞船。")
            });
            return true;
        }
        int consoleId = cmd.ClickedThingIds.Count == 1 ? cmd.ClickedThingIds[0] : 0;
        var console = consoleId > 0
            ? map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == consoleId && t.TryGetComp<CompPilotConsole>() != null)
            : null;
        if (console == null || !console.Spawned)
        {
            RimSphereRuntime.Transport.Send(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = cmd.SenderPlayerId,
                Success = false,
                Message = RimText.Get("飞船控制台已不可用。")
            });
            return true;
        }
        int requestedPawn = cmd.PawnIds.Count == 1 ? cmd.PawnIds[0] : 0;
        var pawns = map.mapPawns.FreeColonistsSpawned
            .Where(p => p.thingIDNumber == requestedPawn && !p.Dead && !p.Downed &&
                        !Control.RemoteControlHost.IsPawnLockedToHost(p.thingIDNumber))
            .ToList();
        if (pawns.Count == 0)
        {
            pawns = map.mapPawns.FreeColonistsSpawned
                .Where(p => !p.Dead && !p.Downed &&
                            !Control.RemoteControlHost.IsPawnLockedToHost(p.thingIDNumber) &&
                            p.skills?.GetSkill(SkillDefOf.Intellectual)?.TotallyDisabled != true)
                .Take(1)
                .ToList();
        }
        if (pawns.Count == 0)
        {
            RimSphereRuntime.Transport.Send(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = cmd.SenderPlayerId,
                Success = false,
                Message = RimText.Get("没有可用于操作控制台的未锁定殖民者。")
            });
            return true;
        }
        var synthetic = new FloatMenuOption("PilotGravship".Translate().ToString(), () => { });
        return TryInterceptHostPilotOrder(map, pawns, console.Position.ToVector3Shifted(), console.thingIDNumber, synthetic, cmd);
    }

    // Check the pilot's launch order against the active session.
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

        if (!UI.CoopAccess.CanRequestGravshipLaunch(cmd.SenderPlayerId, cmd.SettlementKey))
        {
            RimSphereRuntime.Transport.Send(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = cmd.SenderPlayerId,
                Success = false,
                Message = RimText.Get("你没有「申请发射逆重飞船」权限，请联系房主在玩家列表点「权限」开启。")
            });
            return true;
        }

        if (_launchCooldownUntil.TryGetValue(cmd.SenderPlayerId, out float cooldownUntil) &&
            cooldownUntil > Time.realtimeSinceStartup)
        {
            int remain = Math.Max(1, Mathf.CeilToInt(cooldownUntil - Time.realtimeSinceStartup));
            RimSphereRuntime.Transport.Send(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = cmd.SenderPlayerId,
                Success = false,
                Message = string.Format(RimText.Get("逆重飞船发射申请冷却中，请 {0} 秒后再试。"), remain)
            });
            return true;
        }

        AcceptanceReport canUse = comp.CanUseNow();
        if (!canUse.Accepted)
        {
            RimSphereRuntime.Transport.Send(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = cmd.SenderPlayerId,
                Success = false,
                Message = string.IsNullOrEmpty(canUse.Reason) ? RimText.Get("逆重飞船当前无法发射。") : canUse.Reason
            });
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
                Message = RimText.Get("已有待房主确认的逆重飞船发射申请，请稍候。")
            });
            return true;
        }

        Pawn? leadPawn = pawns.FirstOrDefault(p => p.Spawned && !p.Dead && !p.Downed &&
                p.skills?.GetSkill(SkillDefOf.Intellectual)?.TotallyDisabled != true)
            ?? pawns.FirstOrDefault();
        string pawnName = leadPawn?.LabelShortCap ?? RimText.Get("殖民者");

        RimSphereRuntime.Transport.Send(new RemoteReplyPacket
        {
            RequestId = cmd.RequestId,
            SettlementKey = cmd.SettlementKey,
            TargetPlayerId = cmd.SenderPlayerId,
            Success = true,
            Message = RimText.Get("已向房主发送逆重飞船发射申请，等待房主确认...")
        });

        _pendingConfirmation = true;
        bool decided = false;
        var text = string.Format(RimText.Get("共管成员「{0}」请求发射逆重飞船（由 {1} 操作飞船控制台）。\n\n"), cmd.SenderName, pawnName) +
                   RimText.Get("发射仪式界面和落点选择将由房主操作；若当前地图未建造逆重锚，起飞后原地图将被永久放弃。\n\n") +
                   RimText.Get("是否同意立即打开逆重飞船发射界面？");
        var dialog = new LaunchApprovalWindow(text, () =>
        {
            decided = true;
            _pendingConfirmation = false;
            _launchCooldownUntil[cmd.SenderPlayerId] = Time.realtimeSinceStartup + 10f;
            if (console.Destroyed || !console.Spawned || console.Map != map || map.Disposed)
            {
                SendFollowUp(cmd, false, RimText.Get("飞船控制台已不可用，发射已取消。"));
                return;
            }
            var report = comp.CanUseNow();
            if (!report.Accepted)
            {
                SendFollowUp(cmd, false, string.IsNullOrEmpty(report.Reason) ? RimText.Get("逆重飞船当前无法发射。") : report.Reason);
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
            SendFollowUp(cmd, true, RimText.Get("房主已同意发射逆重飞船，正在准备起飞..."));
        }, () =>
        {
            if (decided) return;
            decided = true;
            _pendingConfirmation = false;
            _launchCooldownUntil[cmd.SenderPlayerId] = Time.realtimeSinceStartup + 30f;
            SendFollowUp(cmd, false, RimText.Get("房主拒绝了本次逆重飞船发射申请（30 秒内无法重复申请）。"));
        }, () =>
        {
            if (decided) return;
            decided = true;
            _pendingConfirmation = false;
            _launchCooldownUntil[cmd.SenderPlayerId] = Time.realtimeSinceStartup + 30f;
            UI.CoopAccess.RevokeGravshipLaunchPermission(cmd.SenderPlayerId, cmd.SettlementKey);
            SendFollowUp(cmd, false, RimText.Get("房主拒绝了本次发射申请并收回了你的逆重飞船发射申请权限。"));
        });
        Find.WindowStack?.Add(dialog);
        return true;
    }

    private sealed class LaunchApprovalWindow : Window
    {
        private readonly string _text;
        private readonly Action _onAccept;
        private readonly Action _onReject;
        private readonly Action _onRejectAndRevoke;
        private bool _handled;

        public override Vector2 InitialSize => new(500f, 260f);

        public LaunchApprovalWindow(string text, Action onAccept, Action onReject, Action onRejectAndRevoke)
        {
            _text = text;
            _onAccept = onAccept;
            _onReject = onReject;
            _onRejectAndRevoke = onRejectAndRevoke;
            doCloseX = true;
            absorbInputAroundWindow = true;
        }

        public override void OnAcceptKeyPressed() => Event.current?.Use();

        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0, 0, rect.width, 32f), RimText.Get("逆重飞船发射申请"));
            Text.Font = GameFont.Small;
            Widgets.Label(new Rect(0, 38f, rect.width, rect.height - 86f), _text);

            if (Widgets.ButtonText(new Rect(0, rect.yMax - 36f, 92f, 36f), RimText.Get("拒绝")))
            {
                _handled = true;
                _onReject();
                Close();
                return;
            }
            GUI.color = new Color(1f, 0.72f, 0.72f);
            if (Widgets.ButtonText(new Rect(100f, rect.yMax - 36f, 150f, 36f), RimText.Get("拒绝并收回权限")))
            {
                GUI.color = Color.white;
                _handled = true;
                _onRejectAndRevoke();
                Close();
                return;
            }
            GUI.color = Color.white;
            if (Widgets.ButtonText(new Rect(rect.xMax - 148f, rect.yMax - 36f, 148f, 36f), RimText.Get("同意并打开发射")))
            {
                _handled = true;
                _onAccept();
                Close();
            }
        }

        public override void PostClose()
        {
            if (!_handled)
            {
                _handled = true;
                _onReject();
            }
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
            __result = BuildReplicaGizmos(__instance, __result);
        }

        private static IEnumerable<Gizmo> BuildReplicaGizmos(CompPilotConsole console, IEnumerable<Gizmo> existing)
        {
            // Keep safe read-only inspection gizmos (e.g. substructure/range previews) and replace only launch commands.
            if (existing != null)
            {
                string launchLabel = "PilotGravship".Translate().ToString();
                foreach (var g in existing)
                {
                    if (g is Command c &&
                        (string.Equals(c.defaultLabel, launchLabel, StringComparison.Ordinal) ||
                         c.icon == CompLaunchable.LaunchCommandTex))
                        continue;
                    if (g is Command_Action ca)
                    {
                        string text = (ca.defaultLabel ?? string.Empty) + " " + (ca.defaultDesc ?? string.Empty);
                        if (text.Contains("发射") || text.Contains("起飞") || text.Contains("Launch", StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    yield return g;
                }
            }

            var button = new Command_Action
            {
                defaultLabel = RimText.Get("申请发射逆重飞船"),
                defaultDesc = RimText.Get("向房主发送逆重飞船发射申请；房主同意并起飞着陆后，共管地图会自动跟随切换并同步。"),
                icon = CompLaunchable.LaunchCommandTex,
                action = () =>
                {
                    if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(console.parent.Map))
                        return;
                    if (Time.realtimeSinceStartup - _lastClientRequestAt < 5f)
                    {
                        Messages.Message(RimText.Get("已发送逆重飞船发射申请，请稍候..."), MessageTypeDefOf.NeutralEvent, false);
                        return;
                    }
                    if (!ReplicaClientManager.TryGetRemoteId(console.parent, out int consoleRemoteId))
                    {
                        Messages.Message(RimText.Get("飞船控制台尚未同步完成，请稍候。"), MessageTypeDefOf.RejectInput, false);
                        return;
                    }
                    int pilotRemoteId = ReplicaClientManager.FindEligiblePlayerPilotRemoteId();
                    if (pilotRemoteId == 0)
                    {
                        Messages.Message(RimText.Get("没有可操控的智识技能殖民者来申请发射逆重飞船。"), MessageTypeDefOf.RejectInput, false);
                        return;
                    }
                    _lastClientRequestAt = Time.realtimeSinceStartup;
                    RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                    {
                        RequestId = Guid.NewGuid().ToString("N")[..10],
                        SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                        Kind = RemoteCommandKind.FloatMenuInvoke,
                        DefName = "GravshipLaunchRequest",
                        PawnIds = [pilotRemoteId],
                        ClickedThingIds = [consoleRemoteId],
                        ClickX = console.parent.Position.x + 0.5f,
                        ClickZ = console.parent.Position.z + 0.5f,
                        Label = "PilotGravship".Translate().ToString()
                    });
                }
            };
            if (!ReplicaClientManager.CurrentPermissions.CanRequestGravshipLaunch())
                button.Disable(RimText.Get("需要房主授予「申请发射逆重飞船」权限（玩家列表 → 权限）"));
            yield return button;
        }
    }
}
