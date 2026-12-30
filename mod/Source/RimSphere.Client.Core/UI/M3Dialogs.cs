using RimSphere.Client.Combat;
using RimSphere.Client.Control;
using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

public sealed class Dialog_WarAttack : Window
{
    private readonly SettlementInfoDto _target;
    private readonly List<Pawn> _eligible = new();
    private readonly HashSet<Pawn> _selected = new();
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(520f, 440f);

    public Dialog_WarAttack(SettlementInfoDto target)
    {
        _target = target;
        doCloseX = true;
        absorbInputAroundWindow = true;

        Map? home = Find.Maps?.FirstOrDefault(m => m.IsPlayerHome && !ReplicaClientManager.IsReplicaMap(m));
        if (home != null)
        {
            foreach (Pawn p in home.mapPawns.FreeColonistsSpawned)
            {
                if (p.Dead || p.Downed || p.InMentalState) continue;
                if (PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _)) continue;
                _eligible.Add(p);
            }
        }
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        GUI.color = new Color(1f, 0.45f, 0.45f);
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 30f), string.Format(RimText.Get("发起在线实时进攻：{0}（{1}）"), _target.SettlementName, _target.OwnerName));
        GUI.color = Color.white;
        Text.Font = GameFont.Small;

        Widgets.Label(new Rect(inRect.x, inRect.y + 34f, inRect.width, 46f),
            RimText.Get("规则：对方必须在线、已宣战且满预警期、不在新手/战后保护期。\n开战后你仅可看到己方部队视线内的防守目标（真·战争迷雾），可随时撤离并带走背包战利品。"));

        Rect listRect = new Rect(inRect.x, inRect.y + 84f, inRect.width, inRect.height - 140f);
        Rect view = new Rect(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, _eligible.Count * 28f));
        Widgets.BeginScrollView(listRect, ref _scroll, view);
        float y = 0f;
        foreach (Pawn p in _eligible)
        {
            bool picked = _selected.Contains(p);
            string weapon = p.equipment?.Primary?.LabelCap ?? RimText.Get("徒手");
            Widgets.CheckboxLabeled(new Rect(4f, y, view.width - 8f, 26f), string.Format(RimText.Get("{0}（装备：{1}）"), p.LabelShortCap, weapon), ref picked);
            if (picked) _selected.Add(p); else _selected.Remove(p);
            y += 28f;
        }
        Widgets.EndScrollView();

        Rect footer = new Rect(inRect.x, inRect.yMax - 40f, inRect.width, 34f);
        if (Widgets.ButtonText(footer.LeftPart(0.65f), string.Format(RimText.Get("率军出征（{0} 人）"), _selected.Count)))
        {
            if (_selected.Count == 0)
            {
                Messages.Message(RimText.Get("请至少选择一名进攻士兵。"), MessageTypeDefOf.RejectInput, false);
                return;
            }
            if (WarClientManager.LaunchWarAttack(_target, _selected.ToList()))
                Close();
        }
        if (Widgets.ButtonText(footer.RightPart(0.32f), "Cancel".Translate()))
            Close();
    }
}

public sealed class Dialog_PrisonerRansoms : Window
{
    private Vector2 _scroll;
    public override Vector2 InitialSize => new(620f, 400f);

    public Dialog_PrisonerRansoms()
    {
        doCloseX = true;
        absorbInputAroundWindow = true;
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 30f), RimText.Get("战争俘虏赎回单"));
        Text.Font = GameFont.Small;

        var list = WarClientManager.OpenRansoms;
        Rect body = new Rect(inRect.x, inRect.y + 38f, inRect.width, inRect.height - 84f);
        if (list.Count == 0)
        {
            Widgets.Label(body, RimText.Get("当前没有与你相关的战争俘虏赎回单。"));
        }
        else
        {
            Rect view = new Rect(0f, 0f, body.width - 16f, Math.Max(body.height, list.Count * 34f));
            Widgets.BeginScrollView(body, ref _scroll, view);
            float y = 0f;
            foreach (var r in list)
            {
                bool iAmOwner = string.Equals(r.OwnerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
                Rect row = new Rect(0f, y, view.width, 30f);
                Widgets.Label(row.LeftPart(0.68f), string.Format(RimText.Get("• 俘虏：{0} ｜ 羁押方：{1} ｜ 赎金：{2} 白银"), r.PawnName, r.CaptorName, r.RansomSilver));
                if (iAmOwner)
                {
                    if (Widgets.ButtonText(row.RightPart(0.28f), string.Format(RimText.Get("支付 {0} 银赎回"), r.RansomSilver)))
                        WarClientManager.PayRansom(r);
                }
                else
                {
                    if (Widgets.ButtonText(row.RightPart(0.28f), RimText.Get("无偿释放归还")))
                        RimSphereRuntime.Transport.Send(new RansomActionPacket { Action = RansomActionKind.ReleaseFree, RansomId = r.RansomId });
                }
                y += 34f;
            }
            Widgets.EndScrollView();
        }

        if (Widgets.ButtonText(new Rect(inRect.xMax - 120f, inRect.yMax - 36f, 120f, 32f), "Close".Translate()))
            Close();
    }
}

public sealed class Dialog_RemoteWorkMatrix : Window
{
    private readonly string _settlementKey;
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(820f, 480f);

    public Dialog_RemoteWorkMatrix(string settlementKey)
    {
        _settlementKey = settlementKey;
        doCloseX = true;
        RemoteLogisticsService.RequestWorkMatrix(settlementKey);
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width - 120f, 30f), RimText.Get("远程共管 — 殖民地工作优先级矩阵（点击数字切换 1~4 / 0）"));
        Text.Font = GameFont.Small;

        if (Widgets.ButtonText(new Rect(inRect.xMax - 110f, inRect.y, 110f, 28f), RimText.Get("刷新数据")))
            RemoteLogisticsService.RequestWorkMatrix(_settlementKey);

        var snap = RemoteLogisticsService.LatestWorkSnapshot;
        Rect gridRect = new Rect(inRect.x, inRect.y + 38f, inRect.width, inRect.height - 44f);
        if (snap == null || !string.Equals(snap.SettlementKey, _settlementKey, StringComparison.OrdinalIgnoreCase))
        {
            Widgets.Label(gridRect, RimText.Get("正在从宿主机拉取最新工作优先级表..."));
            return;
        }

        const float nameCol = 110f;
        const float cellW = 46f;
        int colCount = snap.WorkTypeDefs.Count;
        float totalW = nameCol + colCount * cellW + 16f;
        float totalH = 30f + snap.WorkRows.Count * 28f + 16f;

        Rect view = new Rect(0f, 0f, Math.Max(gridRect.width - 16f, totalW), Math.Max(gridRect.height - 16f, totalH));
        Widgets.BeginScrollView(gridRect, ref _scroll, view);

        // Header row
        for (int c = 0; c < colCount; c++)
        {
            string lbl = snap.WorkTypeLabels[c];
            if (lbl.Length > 3) lbl = lbl[..3];
            Widgets.Label(new Rect(nameCol + c * cellW, 0f, cellW, 26f), lbl);
        }

        // Pawn rows
        for (int r = 0; r < snap.WorkRows.Count; r++)
        {
            float y = 30f + r * 28f;
            var row = snap.WorkRows[r];
            Widgets.Label(new Rect(0f, y, nameCol - 4f, 26f), row.PawnName);

            for (int c = 0; c < colCount && c < row.Priorities.Count; c++)
            {
                byte prio = row.Priorities[c];
                Rect cell = new Rect(nameCol + c * cellW, y, cellW - 4f, 24f);
                if (prio == 255)
                {
                    GUI.color = Color.gray;
                    Widgets.Label(cell, "×");
                    GUI.color = Color.white;
                }
                else
                {
                    string txt = prio == 0 ? "-" : prio.ToString();
                    if (Widgets.ButtonText(cell, txt))
                    {
                        int next = (prio + 1) % 5;
                        row.Priorities[c] = (byte)next;
                        RemoteLogisticsService.SendWorkPriorityChange(_settlementKey, row.PawnId, snap.WorkTypeDefs[c], next);
                    }
                }
            }
        }

        Widgets.EndScrollView();
    }
}
