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
            Messages.Message(string.Format(RimText.Get("已定位到「{0}」：请在基地装载空投舱或穿梭机后发射到此地块并选择「支援」。"), colonyName), MessageTypeDefOf.NeutralEvent, false);
            return true;
        }

        var dto = RimSphereRuntime.Settlements.FirstOrDefault(s =>
            string.Equals(s.SettlementKey, settlementKey, StringComparison.OrdinalIgnoreCase));
        if (dto != null && SharedWorldSync.ValidTile(dto.TileId, dto.LayerId))
        {
            CameraJumper.TryJump(new GlobalTargetInfo(new PlanetTile(dto.TileId, dto.LayerId)));
            Messages.Message(string.Format(RimText.Get("已定位到「{0}」：请在基地装载空投舱或穿梭机后发射到此地块并选择「支援」。"), colonyName), MessageTypeDefOf.NeutralEvent, false);
            return true;
        }

        Messages.Message(string.Format(RimText.Get("暂时无法在世界地图找到「{0}」的位置。"), colonyName), MessageTypeDefOf.RejectInput, false);
        return false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        GUI.color = new Color(1f, 0.55f, 0.45f);
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 30f), string.Format(RimText.Get("【紧急袭击呼救】{0} 请求支援！"), _alert.HostPlayerName));
        GUI.color = Color.white;
        Text.Font = GameFont.Small;

        string threatLine = _alert.ThreatPoints > 0f
            ? string.Format(RimText.Get("受袭殖民地：{0} · 敌人：{1}（威胁约 {2:0}）"), _alert.SettlementName, _alert.EnemyFactionLabel, _alert.ThreatPoints)
            : string.Format(RimText.Get("求援殖民地：{0} · {1}"), _alert.SettlementName, _alert.EnemyFactionLabel);
        Widgets.Label(new Rect(inRect.x, inRect.y + 38f, inRect.width, 96f),
            $"{threatLine}\n\n" +
            RimText.Get("支援方式：\n") +
            RimText.Get("1. 在你的基地建造并装载「运输舱（空投舱）」或「穿梭机」；\n") +
            RimText.Get("2. 在世界地图选择发射至对方殖民地；\n") +
            RimText.Get("3. 右键菜单选择「仅我方操控」或「允许对方共同操控」。"));

        Rect footer = new Rect(inRect.x, inRect.yMax - 38f, inRect.width, 34f);
        if (Widgets.ButtonText(new Rect(footer.x, footer.y, footer.width * 0.42f, footer.height), RimText.Get("在世界地图定位")))
        {
            TryLocateSettlementOnWorld(_alert.SettlementKey, _alert.SettlementName);
            Close();
        }
        if (Widgets.ButtonText(new Rect(footer.x + footer.width * 0.44f, footer.y, footer.width * 0.28f, footer.height), RimText.Get("观战查看")))
        {
            ReplicaClientManager.SubscribeToColony(_alert.SettlementKey, requestControl: false);
            Close();
        }
        if (Widgets.ButtonText(new Rect(footer.x + footer.width * 0.74f, footer.y, footer.width * 0.26f, footer.height), RimText.Get("暂不支援")))
            Close();
    }
}

public sealed class Dialog_PostExchangeOffer : Window
{
    private readonly Map? _home = Find.CurrentMap;
    private readonly HashSet<Thing> _selected = new();
    private string _target = "", _recipient = RimText.Get("公开出售"), _priceBuffer = "500";
    private bool _pawnMode;
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(644f, 530f);

    public Dialog_PostExchangeOffer()
    {
        doCloseX = true;
        absorbInputAroundWindow = true;
        forcePause = true;
    }

    private void Recipients()
    {
        var targets = RimSphereRuntime.Settlements.Where(s => s.ColonistCount >= 0 &&
                !string.IsNullOrEmpty(s.OwnerPlayerId) &&
                !string.Equals(s.OwnerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            .GroupBy(s => s.OwnerPlayerId, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderBy(s => s.OwnerName);
        List<FloatMenuOption> options =
        [
            new(RimText.Get("公开出售"), () => { _target = ""; _recipient = RimText.Get("公开出售"); })
        ];
        foreach (var target in targets)
        {
            string label = $"{target.OwnerName} · {target.SettlementName} ({target.OwnerPlayerId})";
            options.Add(new FloatMenuOption(label, () => { _target = target.OwnerPlayerId; _recipient = label; }));
        }
        if (options.Count == 1) options.Add(new FloatMenuOption(RimText.Get("暂无其他已登记家园的玩家"), null));
        Find.WindowStack.Add(new FloatMenu(options));
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0f, 0f, inRect.width - 32f, 34f), RimText.Get("全服交易所 · 发布挂单"));
        Text.Font = GameFont.Small;
        if (_home == null || _home != Find.CurrentMap || !ExchangeLedger.LocalMap(_home))
        {
            Widgets.Label(new Rect(0f, 48f, inRect.width, 48f), RimText.Get("请回到自己的基地重新打开挂单。"));
            return;
        }
        Rect kind = new(0f, 43f, inRect.width, 32f);
        for (int i = 0; i < 2; i++)
        {
            Rect box = new(i * (kind.width + 6f) / 2f, kind.y, (kind.width - 6f) / 2f, kind.height);
            bool selected = _pawnMode == (i == 1);
            if (Widgets.ButtonText(box, (selected ? "✓ " : "") + (i == 0 ? RimText.Get("物资") : RimText.Get("人员与动物"))) && !selected)
            {
                _pawnMode = i == 1;
                _scroll = Vector2.zero;
                _selected.Clear();
            }
        }
        Widgets.Label(new Rect(0f, 82f, inRect.width, 46f), _pawnMode
            ? RimText.Get("每单永久转让一名角色，随身装备和背包一并转交。任务访客、支援人员、在战斗或搬运中及最后一名自由殖民者不可选。")
            : RimText.Get("可选择本基地通电轨道交易信标覆盖的地面物资，按整堆打包。指定一位玩家后，设为 0 银即可赠送。"));

        var entries = _pawnMode
            ? _home.mapPawns.AllPawnsSpawned.Where(p => ExchangeLedger.CanOffer(p, _home)).Cast<Thing>().ToList()
            : ExchangeLedger.BeaconItems(_home).ToList();
        _selected.RemoveWhere(t => !entries.Contains(t));
        Rect listRect = new(0f, 132f, inRect.width, inRect.height - 285f);
        Widgets.DrawMenuSection(listRect);
        var inner = listRect.ContractedBy(6f);
        Rect view = new(0f, 0f, inner.width - 16f, Math.Max(inner.height, entries.Count * 32f));
        Widgets.BeginScrollView(inner, ref _scroll, view);
        if (entries.Count == 0) Widgets.Label(view, _pawnMode ? RimText.Get("当前没有可转让的人员或动物。") : RimText.Get("信标范围内没有可上架的地面物资。"));
        for (int i = 0; i < entries.Count; ++i)
        {
            var thing = entries[i];
            Rect row = new(0f, i * 32f, view.width, 30f);
            if (i % 2 == 0) Widgets.DrawLightHighlight(row);
            string name = thing is Pawn pawn
                ? string.Format(RimText.Get("【{0}】{1} · {2} · {3} 岁"), ScribeTransferPacker.RoleLabel(pawn), pawn.LabelShortCap, pawn.kindDef.label, pawn.ageTracker.AgeBiologicalYears)
                : thing.LabelCap.ToString();
            string desc = string.Format(RimText.Get("{0}    估值 {1} 银"), name, ScribeTransferPacker.ExchangeValue(thing));
            bool picked = _selected.Contains(thing);
            Widgets.CheckboxLabeled(row, desc.Truncate(row.width - 40f), ref picked);
            TooltipHandler.TipRegion(row, desc);
            if (picked && !_selected.Contains(thing))
            {
                if (_pawnMode) _selected.Clear();
                _selected.Add(thing);
            }
            else if (!picked) _selected.Remove(thing);
        }
        Widgets.EndScrollView();
        float top = listRect.yMax + 9f;
        Rect to = new(116f, top, inRect.width - 116f, 30f);
        Widgets.Label(new Rect(0f, top + 3f, 110f, 26f), RimText.Get("交易对象"));
        if (Widgets.ButtonText(to, _recipient.Truncate(to.width - 30f))) Recipients();
        TooltipHandler.TipRegion(to, _recipient);
        Widgets.Label(new Rect(0f, top + 41f, 110f, 26f), RimText.Get("总价（银）"));
        _priceBuffer = Widgets.TextField(new Rect(116f, top + 38f, 126f, 30f), _priceBuffer);
        Widgets.Label(new Rect(255f, top + 41f, inRect.width - 255f, 28f),
            _target.Length == 0 ? RimText.Get("公开出售至少 1 银") : RimText.Get("填 0 免费赠送，对方需主动领取"));
        Rect bottom = new(0f, inRect.yMax - 39f, inRect.width, 39f);
        if (Widgets.ButtonText(bottom.LeftPart(.64f), string.Format(RimText.Get("核对挂单（已选 {0} 项）"), _selected.Count)))
        {
            if (_selected.Count == 0 || !int.TryParse(_priceBuffer, out int amount) ||
                amount is < 0 or > 10000000 || (amount == 0 && _target.Length == 0))
            {
                Messages.Message(RimText.Get("请选择挂单内容及有效价格，免费赠送请先指定玩家。"), MessageTypeDefOf.RejectInput, false);
                return;
            }

            List<Thing> items = _selected.ToList();
            string lines = string.Join("、", items.Take(5).Select(t => t.LabelCap.ToString()));
            if (items.Count > 5) lines += string.Format(RimText.Get(" 等 {0} 项"), items.Count);
            string note = _pawnMode
                ? RimText.Get("成交后角色及随身物品将永久转让，不能召回。原家园的关系、任务和派系记录不会一同迁移。")
                : RimText.Get("送达后物资由对方所有。");
            string confirmation = string.Format(RimText.Get("{0}\n{1}\n{2}\n\n上架后由服务器保管，成交前可撤回。{3}"), _recipient, lines, (amount == 0 ? RimText.Get("免费赠送") : string.Format(RimText.Get("合计 {0} 银"), amount)), note);
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(confirmation, () =>
            {
                if (_home == Find.CurrentMap && PawnTransferService.PostExchangeOfferFromBeacon(items, amount, _target))
                    Close();
            }, destructive: _pawnMode));
        }
        if (Widgets.ButtonText(bottom.RightPart(.33f), "Cancel".Translate())) Close();
    }
}
