using RimSphere.Protocol;
using Verse;
using RimWorld;
using R = RimSphere.Client.RimSphereRuntime;
using View = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphere.Client.Replica;

// A frozen replica belongs to the same visit, never a save or an offline command queue.
internal static class CoopRecovery
{
    private static string _key = "", _owner = "", _user = "", _visit = "";
    private static long _deadline;
    private static bool _requested, _approved, _awaitingRoster;
    internal static bool Waiting => _deadline != 0;
    internal static bool Approved => _approved;
    internal static string Status => !R.IsConnected ? RimText.Get("网络中断，正在重连服务器") :
        _approved ? RimText.Get("已恢复共管，正在同步新快照") : _requested ? RimText.Get("正在核对原共管权限") : RimText.Get("正在等待房主重新上线");
    internal static int Seconds => (int)Math.Max(0, (_deadline - Environment.TickCount64 + 999) / 1000);

    internal static string StartVisit(string key)
    {
        _key = key;
        _owner = R.Settlements.FirstOrDefault(s => s.SettlementKey == key)?.OwnerPlayerId ?? "";
        _user = R.LocalPlayerId;
        _visit = Guid.NewGuid().ToString("N");
        return CoopContinuity.Start + _visit;
    }

    internal static bool Hold(bool hostLeft)
    {
        if (!Waiting)
        {
            if (!RimSphereMod.Settings.AutoReconnectOnLoad || R.ActiveMode != PlayMode.PureCoop ||
                !View.HasActiveReplica || View.IsSilentInspecting || View.ActiveSettlementKey != _key ||
                _owner.Length == 0 || !UI.CoopAccess.IsManagingColony(_key)) return false;
            _deadline = Environment.TickCount64 + CoopContinuity.GraceMs;
            R.Transport.HoldReplicaCommands = true;
            RimSphereLog.Info("COOP", "暂时保留共管地图，30 秒内等待重新连接。");
        }
        _awaitingRoster = hostLeft;
        _requested = _approved = false;
        UI.CoopAccess.Left();
        View.FreezeForReconnect();
        return true;
    }

    // HOST_LEFT precedes the new roster. Don't immediately apply to the stale row.
    internal static void RosterChanged()
    {
        if (Waiting && !R.Players.Any(p => p.HostsColony(_owner, _key)))
            _awaitingRoster = false;
    }

    internal static void Tick()
    {
        if (!Waiting || LongEventHandler.AnyEventNowOrWaiting) return;
        if (Seconds == 0 || !RimSphereMod.Settings.AutoReconnectOnLoad)
        {
            Cancel(RimText.Get("共管恢复已结束，请重新申请加入。"));
            return;
        }
        if (!R.IsConnected || _requested || _awaitingRoster) return;
        if (R.LocalPlayerId != _user)
        {
            Cancel(RimText.Get("登录身份已变化，请重新申请共管。"));
            return;
        }
        if (!R.Players.Any(p => p.HostsColony(_owner, _key)) ||
            !R.Settlements.Any(s => s.SettlementKey == _key && s.OwnerPlayerId == _owner && s.CoopOpen)) return;
        _requested = R.Transport.Send(new CoopJoinRequestPacket
        {
            TargetSettlementKey = _key, SupportsCompactRoutes = true, SupportsModAlignList = true, Message = CoopContinuity.Resume + _visit
        });
    }

    internal static bool Accept(CoopJoinDecisionPacket decision)
    {
        if (!Waiting) return true;
        if (!_requested || decision.TargetSettlementKey != _key || decision.RequesterPlayerId != _user)
            return false;
        if (!decision.Approved || Seconds == 0)
        {
            Cancel(RimText.Get("共管未恢复，请重新申请。") + decision.Reason);
            if (!decision.Approved && (decision.HostRequiredMods.Count > 0 || decision.BlockedModIds.Count > 0))
            {
                R.RememberHostModMismatch(decision.Reason, decision.HostRequiredMods, decision.BlockedModIds);
                Find.WindowStack?.Add(new UI.Dialog_ModMismatch(
                    decision.Reason, decision.HostRequiredMods, decision.BlockedModIds, targetLabel: RimText.Get("房主")));
            }
            return false;
        }
        return _approved = true;
    }

    internal static void Synced(string key)
    {
        if (!Waiting || !_approved || key != _key) return;
        Reset(keepVisit: true);
        RimSphereLog.Info("COOP", "共管已恢复，已用房主新快照替换断线前的画面。");
    }

    internal static void Cancel(string reason)
    {
        if (R.IsConnected && _requested)
            R.Transport.Send(new ReplicaUnsubscribePacket { TargetSettlementKey = _key });
        if (!R.IsConnected)
        {
            R.Disconnect(reason);
            Messages.Message(reason, MessageTypeDefOf.NeutralEvent, false);
        }
        else View.OnHostColonyClosed(reason, reopenJoinMenu: true);
    }

    internal static void Reset(bool keepVisit = false)
    {
        _deadline = 0;
        _requested = _approved = _awaitingRoster = false;
        R.Transport.HoldReplicaCommands = false;
        if (!keepVisit) _key = _owner = _user = _visit = "";
    }
}
