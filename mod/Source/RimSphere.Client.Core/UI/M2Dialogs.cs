using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Client.World;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

/// <summary>
/// Ally Raid Help Alert dialog: points the player to the requester's world-map settlement
/// so reinforcements are launched using real Transport Pods or Shuttles (no free teleport).
/// </summary>
public sealed class Dialog_RaidReinforce : Window
{
    private readonly RaidHelpAlertPacket _alert;

    public override Vector2 InitialSize => new(500f, 250f);

    public Dialog_RaidReinforce(RaidHelpAlertPacket alert)
    {
        _alert = alert;
        doCloseX = true;
        absorbInputAroundWindow = true;
    }

    public static bool TryLocateSettlementOnWorld(string settlementKey, string colonyName)
    {
        var marker = Find.WorldObjects?.AllWorldObjects
            .OfType<RemoteSettlement>()
            .FirstOrDefault(s => string.Equals(s.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase));
        if (marker != null)
        {
            CameraJumper.TryJump(new GlobalTargetInfo(marker));
            Messages.Message($"已定位到「{colonyName}」：请在基地装载空投舱或穿梭机后发射到此地块并选择「支援」。", MessageTypeDefOf.NeutralEvent, false);
            return true;
        }

        var dto = RimSphereRuntime.Settlements.FirstOrDefault(s =>
            string.Equals(s.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase));
        if (dto != null && SharedWorldSync.ValidTile(dto.TileId, dto.LayerId))
        {
            CameraJumper.TryJump(new GlobalTargetInfo(new PlanetTile(dto.TileId, dto.LayerId)));
            Messages.Message($"已定位到「{colonyName}」：请在基地装载空投舱或穿梭机后发射到此地块并选择「支援」。", MessageTypeDefOf.NeutralEvent, false);
            return true;
        }

        Messages.Message($"暂时无法在世界地图找到「{colonyName}」的位置。", MessageTypeDefOf.RejectInput, false);
        return false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        GUI.color = new Color(1f, 0.55f, 0.45f);
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 30f), $"【紧急袭击呼救】{_alert.HostPlayerName} 请求支援！");
        GUI.color = Color.white;
        Text.Font = GameFont.Small;

        string threatLine = _alert.ThreatPoints > 0f
            ? $"受袭殖民地：{_alert.SettlementName} · 敌人：{_alert.EnemyFactionLabel}（威胁约 {_alert.ThreatPoints:0}）"
            : $"求援殖民地：{_alert.SettlementName} · {_alert.EnemyFactionLabel}";
        Widgets.Label(new Rect(inRect.x, inRect.y + 38f, inRect.width, 96f),
            $"{threatLine}\n\n" +
            "支援方式：\n" +
            "1. 在你的基地建造并装载「运输舱（空投舱）」或「穿梭机」；\n" +
            "2. 在世界地图选择发射至对方殖民地；\n" +
            "3. 右键菜单选择「仅我方操控」或「允许对方共同操控」。");

        Rect footer = new Rect(inRect.x, inRect.yMax - 38f, inRect.width, 34f);
        if (Widgets.ButtonText(new Rect(footer.x, footer.y, footer.width * 0.42f, footer.height), "在世界地图定位"))
        {
            TryLocateSettlementOnWorld(_alert.SettlementKey, _alert.SettlementName);
            Close();
        }
        if (Widgets.ButtonText(new Rect(footer.x + footer.width * 0.44f, footer.y, footer.width * 0.28f, footer.height), "观战查看"))
        {
            ReplicaClientManager.SubscribeToColony(_alert.SettlementKey, requestControl: false);
            Close();
        }
        if (Widgets.ButtonText(new Rect(footer.x + footer.width * 0.74f, footer.y, footer.width * 0.26f, footer.height), "暂不支援"))
            Close();
    }
}

public sealed class Dialog_PostExchangeOffer : Window
{
    private readonly List<Thing> _beaconItems = new();
    private readonly HashSet<Thing> _selected = new();
    private string _priceBuffer = "500";
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(540f, 460f);

    public Dialog_PostExchangeOffer()
    {
        doCloseX = true;
        absorbInputAroundWindow = true;

        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home != null)
        {
            foreach (Thing t in TradeUtility.AllLaunchableThingsForTrade(home))
            {
                if (t == null || t.def == ThingDefOf.Silver || t is Pawn) continue;
                _beaconItems.Add(t);
            }
        }
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 30f), "全服交易所 — 挂单出售（通电轨道交易信标范围）");
        Text.Font = GameFont.Small;

        Rect listRect = new Rect(inRect.x, inRect.y + 38f, inRect.width, inRect.height - 120f);
        if (_beaconItems.Count == 0)
        {
            Widgets.Label(listRect, "通电轨道交易信标范围内没有可出售物品。");
        }
        else
        {
            Rect view = new Rect(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, _beaconItems.Count * 26f));
            Widgets.BeginScrollView(listRect, ref _scroll, view);
            float y = 0f;
            foreach (Thing t in _beaconItems)
            {
                bool picked = _selected.Contains(t);
                Widgets.CheckboxLabeled(new Rect(4f, y, view.width - 8f, 24f), $"{t.LabelCap}（市值 {(int)(t.MarketValue * t.stackCount)}）", ref picked);
                if (picked) _selected.Add(t); else _selected.Remove(t);
                y += 26f;
            }
            Widgets.EndScrollView();
        }

        Rect priceRow = new Rect(inRect.x, inRect.yMax - 76f, inRect.width, 28f);
        Widgets.Label(priceRow.LeftPart(0.35f), "定价（白银）：");
        _priceBuffer = Widgets.TextField(priceRow.RightPart(0.62f), _priceBuffer);

        Rect footer = new Rect(inRect.x, inRect.yMax - 40f, inRect.width, 34f);
        if (Widgets.ButtonText(footer.LeftPart(0.65f), $"确认上架（已选 {_selected.Count} 项）"))
        {
            if (_selected.Count == 0 || !int.TryParse(_priceBuffer, out int price) || price < 0)
            {
                Messages.Message("请选择物品并输入有效白银价格。", MessageTypeDefOf.RejectInput, false);
                return;
            }
            if (PawnTransferService.PostExchangeOfferFromBeacon(_selected.ToList(), price))
                Close();
        }
        if (Widgets.ButtonText(footer.RightPart(0.32f), "Cancel".Translate()))
            Close();
    }
}
