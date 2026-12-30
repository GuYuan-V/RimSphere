using HarmonyLib;
using RimSphere.Client.Combat;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimSphere.Transport;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

/// <summary>
/// Clean, non-intrusive HUD overlays drawn on the game map:
/// 1) Top-center banner when inside a Live Replica map.
/// 2) Upper-right collapsible Online Players HUD when connected or hosting a local server.
/// </summary>
[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_BeforeMainTabs))]
public static class Patch_ReplicaHudBanner
{
    private static int _lastProgressFrame = -1;
    private static float _bannerSlide;
    private static float _bannerCollapseAt;

    public static void Postfix()
    {
        if (Find.ScreenshotModeHandler?.FiltersCurrentEvent == true) return;
        if (CoopRecovery.Waiting)
        {
            var box = new Rect((Verse.UI.screenWidth - 448f) / 2f, 92f, 448f, 48f);
            Widgets.DrawWindowBackground(box);
            Widgets.Label(new Rect(box.x + 12f, box.y + 12f, 346f, 28f),
                string.Format(RimText.Get("{0} · 只读 {1} 秒"), CoopRecovery.Status, CoopRecovery.Seconds));
            if (Widgets.ButtonText(new Rect(box.xMax - 86f, box.y + 8f, 76f, 32f), RimText.Get("退出")))
                CoopRecovery.Cancel(RimText.Get("已退出共管。"));
            return;
        }
        if (ReplicaClientManager.IsReplicaMap(Find.CurrentMap))
        {
            DrawReplicaBanner();
            ReplicaTradeClient.DrawReopen();
            ReplicaDamageNumbers.Draw();
        }

        DrawSnapshotProgressBar();
        DrawOnlinePlayersHud();
        DrawHiddenHudSwitchFallback();
        ChatAlerts.Draw();
    }

    private static void DrawHiddenHudSwitchFallback()
    {
        if (RimSphereMod.Settings.ShowOnlineHud) return;
        if (!RimSphereRuntime.IsConnected ||
            ReplicaClientManager.IsViewingReplicaMap ||
            ReplicaClientManager.ShouldIsolatePureCoopReplica)
            return;

        bool hasAway = Transfer.PawnTransferService.GetAwayPawns().Count > 0;
        if (!ReplicaClientManager.CanSwitchBetweenHomeAndReplica && !hasAway)
            return;

        const float width = 156f;
        const float height = 28f;
        float x = Mathf.Clamp(Verse.UI.screenWidth - width - 12f, 4f, Math.Max(4f, Verse.UI.screenWidth - width - 4f));
        float y = Mathf.Clamp(148f, 4f, Math.Max(4f, Verse.UI.screenHeight - height - 4f));
        Rect btn = new Rect(x, y, width, height);
        string label = hasAway ? RimText.Get("▶ 切到支援基地") : RimText.Get("▶ 切到共管基地");
        if (Widgets.ButtonText(btn, label))
        {
            if (ReplicaClientManager.CanSwitchBetweenHomeAndReplica)
                ReplicaClientManager.SwitchToReplicaMap();
            else if (Transfer.PawnTransferService.GetAwayPawns().FirstOrDefault() is { } away)
                ReplicaClientManager.SwitchToOrSubscribe(away.TargetSettlementKey, requestControl: true);
        }
    }

    internal static void DrawSnapshotProgressBar()
    {
        if (Find.ScreenshotModeHandler?.FiltersCurrentEvent == true || _lastProgressFrame == Time.frameCount) return;
        if (!ReplicaClientManager.TryGetSnapshotProgress(out var prog)) return;
        _lastProgressFrame = Time.frameCount;

        bool worldMode = (Find.World?.renderer?.wantedMode ?? RimWorld.Planet.WorldRenderMode.None) != RimWorld.Planet.WorldRenderMode.None;
        bool hasMapBanner = !worldMode && ReplicaClientManager.IsReplicaMap(Find.CurrentMap) &&
                            (RimSphereMod.Settings.PinReplicaBanner || _bannerSlide > 0.15f);
        float w = 440f;
        float h = 38f;
        float x = (Verse.UI.screenWidth - w) * 0.5f;
        float y = hasMapBanner ? 46f : 18f;
        Rect box = new Rect(x, y, w, h);

        Widgets.DrawBoxSolidWithOutline(box, new Color(0.06f, 0.12f, 0.20f, 0.92f), new Color(0.42f, 0.78f, 1f, 0.95f), 1);

        int pct = prog.TotalChunks > 0 ? Math.Clamp((int)MathF.Round(prog.ReceivedChunks * 100f / prog.TotalChunks), 0, 100) : 0;
        string title = prog.IsMapSwitch ? RimText.Get("房主已切换地图，正在同步快照") : RimText.Get("正在同步基地快照");
        string label = $"{title} {prog.ReceivedChunks}/{prog.TotalChunks} ({pct}%) · {prog.ElapsedSeconds:0.0}s";

        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;
        try
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = Color.white;
            Widgets.Label(new Rect(box.x + 10f, box.y + 2f, box.width - 20f, box.height - 10f), label);
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }

        Rect barBg = new Rect(box.x + 10f, box.yMax - 9f, box.width - 20f, 5f);
        Widgets.DrawBoxSolid(barBg, new Color(0.14f, 0.22f, 0.30f, 0.95f));
        float fillFrac = prog.TotalChunks > 0 ? Mathf.Clamp01((float)prog.ReceivedChunks / prog.TotalChunks) : 0f;
        Widgets.DrawBoxSolid(new Rect(barBg.x, barBg.y, barBg.width * fillFrac, barBg.height), new Color(0.35f, 0.80f, 1f, 1f));
    }

    // Display the current map's owner and co-op controls.
    private static void DrawReplicaBanner()
    {
        bool isBattle = WarClientManager.ActiveBattle != null &&
                        string.Equals(WarClientManager.ActiveBattle.TargetSettlementKey, ReplicaClientManager.ActiveSettlementKey, StringComparison.OrdinalIgnoreCase);
        bool isSilent = !isBattle && ReplicaClientManager.IsSilentInspecting;
        bool canSwitchHome = ReplicaClientManager.CanSwitchBetweenHomeAndReplica;
        bool hasAwayHere = !isBattle && !isSilent &&
                           Transfer.PawnTransferService.HasAwayPawnsAt(ReplicaClientManager.ActiveSettlementKey);

        float rightControlsWidth = 54f + 96f; // 固定/自动 + 退出镜像
        if (isBattle) rightControlsWidth += 100f;
        if (canSwitchHome) rightControlsWidth += 106f;
        if (hasAwayHere) rightControlsWidth += 96f + 86f;

        float width = Math.Max(680f, 360f + rightControlsWidth);
        width = Math.Min(width, Math.Max(420f, Verse.UI.screenWidth - 24f));
        float x = (Verse.UI.screenWidth - width) * 0.5f;

        bool pinned = RimSphereMod.Settings.PinReplicaBanner;
        float now = Time.realtimeSinceStartup;
        Vector2 mp = Event.current?.mousePosition ?? new Vector2(-1f, -1f);
        bool inTopTrigger = mp.x >= x - 40f && mp.x <= x + width + 40f && mp.y >= 0f && mp.y <= (_bannerSlide > 0.2f ? 54f : 20f);
        if (pinned || inTopTrigger)
            _bannerCollapseAt = now + 0.45f;

        bool wantOpen = pinned || now < _bannerCollapseAt;
        float step = Math.Clamp(Time.unscaledDeltaTime * 9f, 0.05f, 1f);
        _bannerSlide = Mathf.MoveTowards(_bannerSlide, wantOpen ? 1f : 0f, step);

        Color bg = isBattle
            ? new Color(0.32f, 0.08f, 0.08f, 0.92f)
            : isSilent
                ? new Color(0.18f, 0.10f, 0.28f, 0.92f)
                : new Color(0.08f, 0.16f, 0.24f, 0.92f);
        Color outline = isBattle
            ? new Color(1f, 0.4f, 0.35f)
            : isSilent
                ? new Color(0.75f, 0.55f, 1f)
                : new Color(0.45f, 0.8f, 1f);
        string modeTag = isBattle
            ? RimText.Get("实时战争迷雾攻防")
            : isSilent
                ? RimText.Get("管理员隐身巡查（对方无感知）")
                : RimText.Get("实时镜像共管");

        // Collapsed slim pull-tab tucked at the very top edge (above the colonist bar, zero overlap).
        if (_bannerSlide <= 0.02f)
        {
            const float tabW = 168f;
            const float tabH = 14f;
            Rect tab = new Rect((Verse.UI.screenWidth - tabW) * 0.5f, 0f, tabW, tabH);
            Widgets.DrawBoxSolidWithOutline(tab, bg, outline, 1);
            GameFont prevF = Text.Font;
            TextAnchor prevA = Text.Anchor;
            Color prevC = GUI.color;
            try
            {
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                GUI.color = new Color(0.86f, 0.95f, 1f);
                string tabLabel = isBattle ? RimText.Get("▾ 战争攻防 · 悬停展开") : isSilent ? RimText.Get("▾ 隐身巡查 · 悬停展开") : RimText.Get("▾ 实时镜像 · 悬停展开");
                Widgets.Label(tab, tabLabel);
            }
            finally
            {
                Text.Font = prevF;
                Text.Anchor = prevA;
                GUI.color = prevC;
            }
            return;
        }

        const float barH = 34f;
        float barY = Mathf.Lerp(-barH - 2f, 6f, _bannerSlide);
        Rect bar = new Rect(x, barY, width, barH);
        Widgets.DrawBoxSolidWithOutline(bar, bg, outline, 1);

        var stats = RimSphereRuntime.Transport.Telemetry;
        string colonyLabel = ReplicaClientManager.ActiveParent?.SettlementLabel ?? ReplicaClientManager.ActiveSettlementKey;
        string text = $"【{modeTag}】{colonyLabel} ｜ {RimSphereRuntime.Transport.PingMs}ms ｜ ↑{BandwidthTracker.FormatRate(stats.SentBytesPerSec)} ↓{BandwidthTracker.FormatRate(stats.RecvBytesPerSec)}";

        float labelWidth = Math.Max(80f, bar.width - rightControlsWidth - 22f);
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;
        try
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = Color.white;
            Widgets.Label(new Rect(bar.x + 10f, bar.y, labelWidth, bar.height), text.Truncate(labelWidth));
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }

        float bx = bar.xMax - 6f;
        bx -= 48f;
        if (Widgets.ButtonText(new Rect(bx, bar.y + 4f, 48f, 26f), pinned ? RimText.Get("自动") : RimText.Get("固定")))
        {
            RimSphereMod.Settings.PinReplicaBanner = !pinned;
            RimSphereMod.Settings.Write();
            if (!RimSphereMod.Settings.PinReplicaBanner)
                _bannerCollapseAt = now + 0.35f;
        }

        bx -= 96f;
        if (Widgets.ButtonText(new Rect(bx, bar.y + 4f, 90f, 26f), RimText.Get("退出镜像")))
            ReplicaClientManager.CloseReplica(notifyServer: true);

        if (canSwitchHome)
        {
            bx -= 106f;
            if (Widgets.ButtonText(new Rect(bx, bar.y + 4f, 100f, 26f), RimText.Get("切回自己基地")))
                ReplicaClientManager.SwitchToHomeMap();
        }

        if (hasAwayHere)
        {
            string key = ReplicaClientManager.ActiveSettlementKey;
            bool hostCanCtrl = Transfer.PawnTransferService.GetAwayHostCanControl(key);
            bx -= 86f;
            if (Widgets.ButtonText(new Rect(bx, bar.y + 4f, 80f, 26f), RimText.Get("召回小人")))
                Transfer.PawnTransferService.RequestRecallAwayPawns(key, emergencyOffline: false);

            bx -= 96f;
            Color oldBtn = GUI.color;
            GUI.color = hostCanCtrl ? new Color(0.72f, 1f, 0.78f) : Color.white;
            if (Widgets.ButtonText(new Rect(bx, bar.y + 4f, 90f, 26f), hostCanCtrl ? RimText.Get("共控：已开") : RimText.Get("共控：已关")))
                Transfer.PawnTransferService.SetAwayHostCanControl(key, !hostCanCtrl);
            GUI.color = oldBtn;
        }

        if (isBattle)
        {
            bx -= 100f;
            if (Widgets.ButtonText(new Rect(bx, bar.y + 4f, 94f, 26f), RimText.Get("撤离部队")))
                WarClientManager.RequestRetreatFromActiveBattle();
        }
    }

    private static bool _draggingHud;
    private static Vector2 _dragOffset;

    // Anchor the online roster to the active HUD.
    private static void DrawOnlinePlayersHud()
    {
        if (!RimSphereMod.Settings.ShowOnlineHud)
            return;
        if (!RimSphereRuntime.IsConnected && !RimSphereRuntime.LocalServerRunning)
            return;

        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;
        try
        {
            var players = RimSphereRuntime.Players;
            var settlements = RimSphereRuntime.Settlements;
            bool connected = RimSphereRuntime.IsConnected;
            int myPing = RimSphereRuntime.Transport.PingMs;

            const float width = 156f;
            const float headerH = 22f;
            const float rowH = 18f;
            const float trafficH = 22f;
            const float switchH = 26f;
            bool hasAwayPawns = Transfer.PawnTransferService.GetAwayPawns().Count > 0;
            bool canBackHome = connected &&
                               ReplicaClientManager.IsViewingReplicaMap &&
                               ReplicaClientManager.CanSwitchBetweenHomeAndReplica;
            bool canGoSupport = connected &&
                                !ReplicaClientManager.IsViewingReplicaMap &&
                                !ReplicaClientManager.ShouldIsolatePureCoopReplica &&
                                (ReplicaClientManager.CanSwitchBetweenHomeAndReplica || hasAwayPawns);
            bool showSwitchBtn = canBackHome || canGoSupport;
            int visibleCount = Math.Min(players.Count, 10);
            bool showMoreHint = players.Count > 10;
            bool showEmpty = connected && players.Count == 0;
            float bodyH = (visibleCount * rowH) + (showEmpty ? rowH : 0f) + (showMoreHint ? 16f : 0f) + 4f;
            float totalH = headerH + bodyH + (connected ? trafficH : 0f) + (showSwitchBtn ? switchH : 0f);

            float x = RimSphereMod.Settings.OnlineHudPosX >= 0f
                ? RimSphereMod.Settings.OnlineHudPosX
                : Verse.UI.screenWidth - width - 12f;
            float y = RimSphereMod.Settings.OnlineHudPosY >= 0f
                ? RimSphereMod.Settings.OnlineHudPosY
                : 148f;

            x = Mathf.Clamp(x, 4f, Math.Max(4f, Verse.UI.screenWidth - width - 4f));
            y = Mathf.Clamp(y, 4f, Math.Max(4f, Verse.UI.screenHeight - totalH - 4f));

            Rect panel = new Rect(x, y, width, totalH);
            Rect switchRect = new Rect(panel.x + 1f, panel.yMax - switchH, width - 2f, switchH - 1f);
            Rect rates = new Rect(panel.x + 1f, panel.yMax - trafficH - (showSwitchBtn ? switchH : 0f), width - 2f, trafficH - 1f);

            Event ev = Event.current;
            if (ev != null)
            {
                bool onInteractiveButton = (connected && rates.Contains(ev.mousePosition)) ||
                                           (showSwitchBtn && switchRect.Contains(ev.mousePosition));
                if (ev.type == EventType.MouseDown && ev.button == 0 && Mouse.IsOver(panel) && !onInteractiveButton)
                {
                    _draggingHud = true;
                    _dragOffset = ev.mousePosition - new Vector2(x, y);
                    ev.Use();
                }
                else if (ev.type == EventType.MouseDrag && _draggingHud)
                {
                    float nx = Mathf.Clamp(ev.mousePosition.x - _dragOffset.x, 4f, Math.Max(4f, Verse.UI.screenWidth - width - 4f));
                    float ny = Mathf.Clamp(ev.mousePosition.y - _dragOffset.y, 4f, Math.Max(4f, Verse.UI.screenHeight - totalH - 4f));
                    RimSphereMod.Settings.OnlineHudPosX = nx;
                    RimSphereMod.Settings.OnlineHudPosY = ny;
                    panel.x = nx;
                    panel.y = ny;
                    switchRect.x = panel.x + 1f;
                    switchRect.y = panel.yMax - switchH;
                    rates.x = panel.x + 1f;
                    rates.y = panel.yMax - trafficH - (showSwitchBtn ? switchH : 0f);
                    ev.Use();
                }
                else if ((ev.type == EventType.MouseUp || ev.type == EventType.Ignore) && _draggingHud)
                {
                    _draggingHud = false;
                    RimSphereMod.Settings.Write();
                }
            }

            Color border = _draggingHud
                ? new Color(0.65f, 0.92f, 1f)
                : new Color(0.38f, 0.72f, 0.92f, 0.85f);
            Widgets.DrawBoxSolidWithOutline(panel, new Color(0.05f, 0.08f, 0.12f, 0.78f), border, 1);

            // Header: online count + live self ping (draggable handle)
            Rect headerRect = new Rect(panel.x, panel.y, width, headerH);
            Widgets.DrawBoxSolid(headerRect, new Color(0.09f, 0.15f, 0.22f, 0.88f));
            TooltipHandler.TipRegion(headerRect, RimText.Get("按住左键拖动位置"));

            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = new Color(0.84f, 0.94f, 1f);
            string title = connected ? string.Format(RimText.Get("在线玩家 ({0})"), players.Count) : RimText.Get("连接中...");
            Widgets.Label(new Rect(panel.x + 6f, panel.y, width - 60f, headerH), title);

            if (connected)
            {
                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = PingColor(myPing);
                Widgets.Label(new Rect(headerRect.xMax - 54f, panel.y, 48f, headerH), $"{myPing} ms");
            }

            float cy = panel.y + headerH + 2f;
            if (showEmpty)
            {
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = new Color(0.75f, 0.82f, 0.88f);
                Widgets.Label(new Rect(panel.x + 6f, cy, width - 12f, rowH), RimText.Get("等待同步…"));
                cy += rowH;
            }

            for (int i = 0; i < visibleCount; i++)
            {
                var p = players[i];
                bool isSelf = string.Equals(p.PlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
                var stl = settlements.FirstOrDefault(s => string.Equals(s.OwnerPlayerId, p.PlayerId, StringComparison.OrdinalIgnoreCase));
                bool underRaid = stl?.UnderRaid == true;
                bool ownsView = ReplicaClientManager.HasActiveReplica && settlements.Any(s =>
                    string.Equals(s.SettlementKey, ReplicaClientManager.ActiveSettlementKey, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.OwnerPlayerId, p.PlayerId, StringComparison.OrdinalIgnoreCase));

                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = underRaid ? new Color(1f, 0.55f, 0.50f) : isSelf ? new Color(0.78f, 1f, 0.82f) : Color.white;
                string displayName = ChatInbox.PlainText(p.DisplayName, 18);
                Rect rowRect = new Rect(panel.x + 6f, cy, width - 12f, rowH);
                Widgets.Label(rowRect, $"• {displayName}".Truncate(rowRect.width));

                if (Mouse.IsOver(rowRect))
                {
                    int pPing = isSelf ? myPing : p.PingMs;
                    string role = isSelf ? RimText.Get("你") : ownsView ? RimText.Get("房主")
                        : p.Mode == PlayMode.PureCoop ? RimText.Get("队友")
                        : p.Role is PlayerRole.SuperAdmin or PlayerRole.Admin ? RimText.Get("管理") : RimText.Get("玩家");
                    string raid = underRaid ? RimText.Get(" · 遇袭中") : string.Empty;
                    TooltipHandler.TipRegion(rowRect, $"{p.DisplayName} · {role} · {pPing} ms{raid}");
                }

                cy += rowH;
            }

            if (showMoreHint)
            {
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = new Color(0.75f, 0.82f, 0.88f);
                Widgets.Label(new Rect(panel.x + 6f, cy, width - 12f, 16f), string.Format(RimText.Get("…还有 {0} 人"), players.Count - 10));
            }

            if (connected)
            {
                var stats = RimSphereRuntime.Transport.Telemetry;
                bool hoverRates = Mouse.IsOver(rates) && !_draggingHud;
                GUI.color = Color.white;
                Widgets.DrawBoxSolid(rates, hoverRates
                    ? new Color(0.14f, 0.25f, 0.36f, 0.96f)
                    : new Color(0.08f, 0.14f, 0.20f, 0.92f));
                if (hoverRates)
                    Widgets.DrawBoxSolidWithOutline(rates, Color.clear, new Color(0.55f, 0.86f, 1f, 0.85f), 1);

                string up = BandwidthTracker.FormatRate(stats.SentBytesPerSec).Replace(" ", "");
                string down = BandwidthTracker.FormatRate(stats.RecvBytesPerSec).Replace(" ", "");
                Text.Anchor = TextAnchor.MiddleLeft;
                GUI.color = new Color(0.68f, 0.91f, 1f);
                Widgets.Label(new Rect(rates.x + 5f, rates.y, rates.width * 0.5f - 5f, rates.height), $"↑{up}");
                Text.Anchor = TextAnchor.MiddleRight;
                GUI.color = new Color(0.72f, 0.96f, 0.78f);
                Widgets.Label(new Rect(rates.center.x, rates.y, rates.width * 0.5f - 5f, rates.height), $"↓{down}");

                if (Mouse.IsOver(rates))
                    TooltipHandler.TipRegion(rates, string.Format(RimText.Get("点击查看网络监控\n累计上传 {0}\n累计下载 {1}"), BandwidthTracker.FormatMegabytes(stats.TotalWireSent), BandwidthTracker.FormatMegabytes(stats.TotalWireReceived)));
                if (!_draggingHud && Widgets.ButtonInvisible(rates))
                {
                    RimSphereMainTabWindow.OpenNetworkMonitor();
                    return;
                }
            }

            if (showSwitchBtn)
            {
                bool hoverSwitch = Mouse.IsOver(switchRect) && !_draggingHud;
                GUI.color = Color.white;
                Widgets.DrawBoxSolid(switchRect, hoverSwitch
                    ? (canBackHome ? new Color(0.18f, 0.28f, 0.42f, 0.96f) : new Color(0.14f, 0.30f, 0.28f, 0.96f))
                    : (canBackHome ? new Color(0.10f, 0.16f, 0.26f, 0.92f) : new Color(0.08f, 0.18f, 0.20f, 0.92f)));
                if (hoverSwitch)
                    Widgets.DrawBoxSolidWithOutline(switchRect, Color.clear,
                        canBackHome ? new Color(0.58f, 0.84f, 1f, 0.9f) : new Color(0.55f, 0.95f, 0.80f, 0.9f), 1);
                Text.Anchor = TextAnchor.MiddleCenter;
                bool urgent = canBackHome && HomeClock.Alert.Length > 0;
                GUI.color = urgent ? new Color(1f, 0.65f, 0.45f) :
                    canBackHome ? new Color(0.80f, 0.92f, 1f) : new Color(0.76f, 1f, 0.88f);
                string switchLabel = canBackHome
                    ? (urgent ? RimText.Get("◀ 自家告急 · 切回") : RimText.Get("◀ 切回自己基地"))
                    : (hasAwayPawns ? RimText.Get("▶ 切到支援基地") : RimText.Get("▶ 切到共管基地"));
                Widgets.Label(switchRect, switchLabel);
                if (Mouse.IsOver(switchRect))
                    TooltipHandler.TipRegion(switchRect, canBackHome
                        ? (urgent ? HomeClock.Alert + "\n" : "") + RimText.Get("切回自己基地（对方镜像保持后台连接）")
                        : string.Format(RimText.Get("切换到盟友殖民地。共管时自家{0}。"), HomeClock.Description));
                if (!_draggingHud && Widgets.ButtonInvisible(switchRect))
                {
                    if (canBackHome)
                        ReplicaClientManager.SwitchToHomeMap();
                    else if (ReplicaClientManager.CanSwitchBetweenHomeAndReplica)
                        ReplicaClientManager.SwitchToReplicaMap();
                    else if (Transfer.PawnTransferService.GetAwayPawns().FirstOrDefault() is { } away)
                        ReplicaClientManager.SwitchToOrSubscribe(away.TargetSettlementKey, requestControl: true);
                    return;
                }
            }
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
    }

    private static Color PingColor(int pingMs) =>
        pingMs < 80 ? new Color(0.55f, 0.96f, 0.62f)
        : pingMs < 180 ? new Color(1f, 0.84f, 0.42f)
        : new Color(1f, 0.48f, 0.45f);
}

[HarmonyPatch(typeof(WorldInterface), nameof(WorldInterface.WorldInterfaceOnGUI))]
public static class Patch_ReplicaWorldSnapshotProgress
{
    public static void Postfix() => Patch_ReplicaHudBanner.DrawSnapshotProgressBar();
}
