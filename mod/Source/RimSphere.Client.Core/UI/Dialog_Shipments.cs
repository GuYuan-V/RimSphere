using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

public sealed class Dialog_Shipments : Window
{
    public override Vector2 InitialSize => new(740, 530);
    private Vector2 _scroll;
    public Dialog_Shipments()
    {
        doCloseX = true;
        absorbInputAroundWindow = true;
    }

    // Show shipments by direction and delivery state.
    public override void DoWindowContents(Rect rect)
    {
        var rows = RimSphereRuntime.Shipments;
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0,0,rect.width,36), RimText.Get("物流记录"));
        Text.Font = GameFont.Small;
        Widgets.Label(new Rect(0,39,rect.width,30), RimText.Get("最近 30 笔收发记录 · 时间按本机时区显示"));
        var outer = new Rect(0, 78, rect.width, rect.height - 78);
        if (rows.Count == 0) { Widgets.Label(outer, RimText.Get("尚无收发记录。")); return; }
        var inner = new Rect(0,0,outer.width-18, rows.Count*64f);
        Widgets.BeginScrollView(outer, ref _scroll, inner);
        for (int i=0; i<rows.Count; i++)
        {
            var row = rows[i];
            var area = new Rect(0, i*64f, inner.width, 63);
            if (i%2 == 0) Widgets.DrawLightHighlight(area);
            string state = row.State switch
            {
                TransferState.Aborted => RimText.Get("已中止"),
                TransferState.Delivered => RimText.Get("已派送待签收"),
                TransferState.Locked => RimText.Get("等待派送"),
                TransferState.Committed => RimText.Get("已签收"),
                TransferState.Rejected => RimText.Get("已拒收"),
                _ => RimText.Get("待签收")
            };
            string label = row.Kind switch
            {
                TransferKind.ExchangePawn => RimText.Get("活体交易"),
                TransferKind.ExchangeLot => RimText.Get("交易货物"),
                TransferKind.GiftItems => RimText.Get("物资或款项"),
                TransferKind.PawnReturn => RimText.Get("返程"),
                TransferKind.WarAttackPawns => RimText.Get("作战"),
                _ => RimText.Get("支援")
            };
            var when = DateTimeOffset.FromUnixTimeSeconds(row.UpdatedAt).ToLocalTime();
            Widgets.Label(new Rect(8, area.y+4, area.width-140, 28),
                $"{when:MM-dd HH:mm}   {label}   {(row.Outgoing ? RimText.Get("发给") : RimText.Get("来自"))} {row.Peer}".Truncate(area.width-145));
            Widgets.Label(new Rect(area.xMax-125, area.y+4, 120, 28), state);
            Widgets.Label(new Rect(8,area.y+31,area.width-16,28), row.Summary.Truncate(area.width-16));
            TooltipHandler.TipRegion(area, row.Summary + RimText.Get("\n单号 ") + row.TransferId);
        }
        Widgets.EndScrollView();
    }
}
