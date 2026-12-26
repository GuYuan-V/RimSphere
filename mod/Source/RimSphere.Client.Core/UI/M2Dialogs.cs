using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

/// <summary>
/// 1-click Ally Raid Reinforcement dialog: pick combat colonists, drop-pod straight onto victim's map,
/// and jump right into the Live Replica battle view.
/// </summary>
public sealed class Dialog_RaidReinforce : Window
{
    private readonly RaidHelpAlertPacket _alert;
    private readonly List<Pawn> _eligiblePawns = new();
    private readonly HashSet<Pawn> _selected = new();
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(520f, 440f);

    public Dialog_RaidReinforce(RaidHelpAlertPacket alert)
    {
        _alert = alert;
        doCloseX = true;
        absorbInputAroundWindow = true;

        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home != null)
        {
            foreach (Pawn p in home.mapPawns.FreeColonistsSpawned)
            {
                if (p.Dead || p.Downed || p.InMentalState) continue;
                if (PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _)) continue;
                _eligiblePawns.Add(p);
            }
        }
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        GUI.color = new Color(1f, 0.55f, 0.45f);
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 30f), $"【紧急袭击呼救】{_alert.HostPlayerName} 请求空投增援！");
        GUI.color = Color.white;
        Text.Font = GameFont.Small;

        Widgets.Label(new Rect(inRect.x, inRect.y + 34f, inRect.width, 44f),
            $"受袭殖民地：{_alert.SettlementName} · 敌人：{_alert.EnemyFactionLabel}（威胁约 {_alert.ThreatPoints:0}）\n" +
            $"选择参战殖民者，将携带完整装备与 Mod 技能直接空投至对方战场并打开实时操控界面：");

        Rect listRect = new Rect(inRect.x, inRect.y + 84f, inRect.width, inRect.height - 140f);
        Rect view = new Rect(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, _eligiblePawns.Count * 28f));
        Widgets.BeginScrollView(listRect, ref _scroll, view);
        float y = 0f;
        foreach (Pawn p in _eligiblePawns)
        {
            bool picked = _selected.Contains(p);
            string weapon = p.equipment?.Primary?.LabelCap ?? "徒手";
            Rect row = new Rect(4f, y, view.width - 8f, 26f);
            Widgets.CheckboxLabeled(row, $"{p.LabelShortCap}（装备：{weapon}）", ref picked);
            if (picked) _selected.Add(p); else _selected.Remove(p);
            y += 28f;
        }
        Widgets.EndScrollView();

        Rect footer = new Rect(inRect.x, inRect.yMax - 42f, inRect.width, 36f);
        if (Widgets.ButtonText(footer.LeftPart(0.28f), "全选战斗员"))
        {
            _selected.Clear();
            foreach (var p in _eligiblePawns)
                if (!p.WorkTagIsDisabled(WorkTags.Violent)) _selected.Add(p);
        }

        if (Widgets.ButtonText(new Rect(footer.x + footer.width * 0.30f, footer.y, footer.width * 0.46f, footer.height), $"空投增援（{_selected.Count} 人）"))
        {
            if (_selected.Count == 0)
            {
                Messages.Message("请至少选择一名殖民者出击。", MessageTypeDefOf.RejectInput, false);
                return;
            }
            if (PawnTransferService.DispatchPawns(_alert.HostPlayerId, _alert.SettlementKey, _alert.SettlementName, _selected.ToList(), TransferKind.RaidReinforcePawns, autoOpenReplica: true))
                Close();
        }

        if (Widgets.ButtonText(footer.RightPart(0.22f), "暂不支援"))
            Close();
    }
}

public sealed class Dialog_SendSupportPawns : Window
{
    private readonly SettlementInfoDto _target;
    private readonly List<Pawn> _eligiblePawns = new();
    private readonly HashSet<Pawn> _selected = new();
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(480f, 420f);

    public Dialog_SendSupportPawns(SettlementInfoDto target)
    {
        _target = target;
        doCloseX = true;
        absorbInputAroundWindow = true;

        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home != null)
        {
            foreach (Pawn p in home.mapPawns.FreeColonistsSpawned)
            {
                if (p.Dead || p.Downed) continue;
                if (PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _)) continue;
                _eligiblePawns.Add(p);
            }
        }
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 30f), $"派遣小人支援 / 住入「{_target.SettlementName}」");
        Text.Font = GameFont.Small;
        Widgets.Label(new Rect(inRect.x, inRect.y + 34f, inRect.width, 36f), "小人将完整保留装备、伤势与 Mod 基因/技能空降对方殖民地，归队时带回全部变化与战利品。");

        Rect listRect = new Rect(inRect.x, inRect.y + 76f, inRect.width, inRect.height - 130f);
        Rect view = new Rect(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, _eligiblePawns.Count * 26f));
        Widgets.BeginScrollView(listRect, ref _scroll, view);
        float y = 0f;
        foreach (Pawn p in _eligiblePawns)
        {
            bool picked = _selected.Contains(p);
            Widgets.CheckboxLabeled(new Rect(4f, y, view.width - 8f, 24f), $"{p.LabelShortCap}（市值 {(int)p.MarketValue}）", ref picked);
            if (picked) _selected.Add(p); else _selected.Remove(p);
            y += 26f;
        }
        Widgets.EndScrollView();

        Rect footer = new Rect(inRect.x, inRect.yMax - 40f, inRect.width, 34f);
        if (Widgets.ButtonText(footer.LeftPart(0.65f), $"派遣出发（{_selected.Count} 人）并进入实时画面"))
        {
            if (_selected.Count > 0 &&
                PawnTransferService.DispatchPawns(_target.OwnerPlayerId, _target.SettlementKey, _target.SettlementName, _selected.ToList(), TransferKind.VisitSupportPawns, autoOpenReplica: true))
                Close();
        }
        if (Widgets.ButtonText(footer.RightPart(0.32f), "Cancel".Translate()))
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
