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
    public static bool IsLocalHelpActive { get; private set; }
    private static string _activeHelpSettlementKey = string.Empty;
    private static float _nextManualAlertAt;

    public static bool IsLocalHelpActiveFor(string settlementKey) =>
        IsLocalHelpActive &&
        !string.IsNullOrEmpty(_activeHelpSettlementKey) &&
        string.Equals(_activeHelpSettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase);

    public static void ResetLocalHelp()
    {
        IsLocalHelpActive = false;
        _activeHelpSettlementKey = string.Empty;
        LatestIncomingAlert = null;
    }

    // Associate visiting helpers with their home colony.
    public static bool SetLocalHelpActive(bool active, string? enemyLabel = null, float threatPoints = 0f, bool ignoreCooldown = false)
    {
        if (!RimSphereRuntime.IsConnected || Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica)
        {
            if (active)
                Messages.Message(RimText.Get("请先在独立殖民地模式下连接服务器。"), MessageTypeDefOf.RejectInput, false);
            return false;
        }
        Map? home = Replica.ReplicaClientManager.GetLocalHomeMap();
        if (home == null)
        {
            if (active)
                Messages.Message(RimText.Get("当前没有可用的本地殖民地地图。"), MessageTypeDefOf.RejectInput, false);
            return false;
        }

        if (active && !ignoreCooldown && UnityEngine.Time.realtimeSinceStartup < _nextManualAlertAt)
        {
            int waitSec = (int)Math.Ceiling(_nextManualAlertAt - UnityEngine.Time.realtimeSinceStartup);
            Messages.Message(string.Format(RimText.Get("求援冷却中，请 {0} 秒后再试。"), waitSec), MessageTypeDefOf.RejectInput, false);
            return false;
        }

        var comp = Current.Game?.GetComponent<RimSphereGameComponent>();
        string settlementKey = comp?.EnsureSettlementKey(home.Tile.tileId) ?? $"stl_{RimSphereRuntime.LocalPlayerId}_{home.Tile.tileId}";
        string settlementName = UI.ColonyName.Read(home);

        if (active)
        {
            IsLocalHelpActive = true;
            _activeHelpSettlementKey = settlementKey;
            _nextManualAlertAt = UnityEngine.Time.realtimeSinceStartup + 20f;
            RimSphereRuntime.Transport.Send(new RaidHelpAlertPacket
            {
                AlertId = Guid.NewGuid().ToString("N")[..10],
                SettlementKey = settlementKey,
                SettlementName = settlementName,
                EnemyFactionLabel = string.IsNullOrWhiteSpace(enemyLabel) ? RimText.Get("请求盟友通过空投舱或穿梭机增援") : enemyLabel,
                ThreatPoints = threatPoints,
                AllowDropPodAid = true
            });
            Messages.Message(RimText.Get("已开启求援！在线玩家现可通过空投舱或穿梭机派兵支援你。"), MessageTypeDefOf.PositiveEvent, false);
        }
        else
        {
            IsLocalHelpActive = false;
            _activeHelpSettlementKey = string.Empty;
            RimSphereRuntime.Transport.Send(new RaidHelpAlertPacket
            {
                AlertId = Guid.NewGuid().ToString("N")[..10],
                SettlementKey = settlementKey,
                SettlementName = settlementName,
                EnemyFactionLabel = string.Empty,
                ThreatPoints = 0f,
                AllowDropPodAid = false
            });
            Messages.Message(RimText.Get("已取消求援，其他玩家无法再向你派遣支援小人。"), MessageTypeDefOf.NeutralEvent, false);
        }
        return true;
    }

    public static bool TrySendManualHelpAlert() => SetLocalHelpActive(true);

    public static void OnLocalRaidExecuted(Map map, IncidentParms parms)
    {
        if (!RimSphereRuntime.IsConnected || map == null || !map.IsPlayerHome || Replica.ReplicaClientManager.IsReplicaMap(map))
            return;

        string factionLabel = parms.faction?.Name ?? RimText.Get("敌方袭击");
        float points = parms.points;

        Find.WindowStack.Add(new Dialog_MessageBox(
            string.Format(RimText.Get("侦测到「{0}」正在袭击你的殖民地（威胁点数约 {1:0}）！\n\n是否立即向全服在线玩家开启求援？开启后，对方可通过空投舱或穿梭机向你的殖民地发射增援。"), factionLabel, points),
            RimText.Get("立即求援！"),
            () => SetLocalHelpActive(true, factionLabel, points, ignoreCooldown: true),
            RimText.Get("自行应对"),
            null,
            title: RimText.Get("星环共境 — 袭击应急呼救")));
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
