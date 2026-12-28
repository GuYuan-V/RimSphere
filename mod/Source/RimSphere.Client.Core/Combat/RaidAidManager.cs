using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Combat;

/// <summary>
/// Detects incoming raids on the player's home colony and coordinates 1-click distress alerts
/// and ally drop-pod reinforcements.
/// </summary>
public static class RaidAidManager
{
    public static RaidHelpAlertPacket? LatestIncomingAlert { get; private set; }
    private static float _nextManualAlertAt;

    public static bool TrySendManualHelpAlert()
    {
        if (!RimSphereRuntime.IsConnected || Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica)
        {
            Messages.Message("请先在独立殖民地模式下连接服务器。", MessageTypeDefOf.RejectInput, false);
            return false;
        }
        if (UnityEngine.Time.realtimeSinceStartup < _nextManualAlertAt)
        {
            int waitSec = (int)Math.Ceiling(_nextManualAlertAt - UnityEngine.Time.realtimeSinceStartup);
            Messages.Message($"求援冷却中，请 {waitSec} 秒后再试。", MessageTypeDefOf.RejectInput, false);
            return false;
        }
        Map? home = Replica.ReplicaClientManager.GetLocalHomeMap();
        if (home == null)
        {
            Messages.Message("当前没有可用的本地殖民地地图。", MessageTypeDefOf.RejectInput, false);
            return false;
        }

        var comp = Current.Game?.GetComponent<RimSphereGameComponent>();
        string settlementKey = comp?.EnsureSettlementKey(home.Tile.tileId) ?? $"stl_{RimSphereRuntime.LocalPlayerId}_{home.Tile.tileId}";
        string settlementName = home.Parent?.LabelCap ?? "我的殖民地";
        RimSphereRuntime.Transport.Send(new RaidHelpAlertPacket
        {
            AlertId = Guid.NewGuid().ToString("N")[..10],
            SettlementKey = settlementKey,
            SettlementName = settlementName,
            EnemyFactionLabel = "请求盟友通过空投舱或穿梭机增援",
            ThreatPoints = 0f,
            AllowDropPodAid = true
        });
        _nextManualAlertAt = UnityEngine.Time.realtimeSinceStartup + 60f;
        Messages.Message("已向在线盟友发送支援请求！对方可使用空投舱或穿梭机发射增援。", MessageTypeDefOf.PositiveEvent, false);
        return true;
    }

    public static void OnLocalRaidExecuted(Map map, IncidentParms parms)
    {
        if (!RimSphereRuntime.IsConnected || map == null || !map.IsPlayerHome || Replica.ReplicaClientManager.IsReplicaMap(map))
            return;

        string factionLabel = parms.faction?.Name ?? "敌方袭击";
        float points = parms.points;
        var comp = Current.Game?.GetComponent<RimSphereGameComponent>();
        string settlementKey = comp?.EnsureSettlementKey(map.Tile.tileId) ?? $"stl_{RimSphereRuntime.LocalPlayerId}_{map.Tile.tileId}";
        string settlementName = map.Parent?.LabelCap ?? "我的殖民地";

        Find.WindowStack.Add(new Dialog_MessageBox(
            $"侦测到「{factionLabel}」正在袭击你的殖民地（威胁点数约 {points:0}）！\n\n是否立即向全服在线盟友发送求援？盟友收到呼救后，可通过空投舱或穿梭机向你的殖民地发射增援。",
            "立即呼救！",
            () =>
            {
                RimSphereRuntime.Transport.Send(new RaidHelpAlertPacket
                {
                    AlertId = Guid.NewGuid().ToString("N")[..10],
                    SettlementKey = settlementKey,
                    SettlementName = settlementName,
                    EnemyFactionLabel = factionLabel,
                    ThreatPoints = points,
                    AllowDropPodAid = true
                });
                Messages.Message("已向在线盟友发送求援信号！盟友可通过空投舱或穿梭机发射增援。", MessageTypeDefOf.ThreatBig, false);
            },
            "自行应对",
            null,
            title: "星环共境 — 袭击应急呼救"));
    }

    public static void OnIncomingRaidAlert(RaidHelpAlertPacket alert)
    {
        LatestIncomingAlert = alert;
        if (Current.ProgramState == ProgramState.Playing)
        {
            Find.WindowStack.Add(new UI.Dialog_RaidReinforce(alert));
        }
    }
}
