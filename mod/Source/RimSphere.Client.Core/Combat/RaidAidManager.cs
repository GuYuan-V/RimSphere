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
            $"侦测到「{factionLabel}」正在袭击你的殖民地（威胁点数约 {points:0}）！\n\n是否立即向全服在线盟友发送空投增援呼救？盟友可直接派小人空降到你家同图并肩作战。",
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
                Messages.Message("已向在线盟友发送紧急空投增援呼救！", MessageTypeDefOf.ThreatBig, false);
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
