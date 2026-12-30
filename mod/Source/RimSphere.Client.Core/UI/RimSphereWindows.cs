using RimSphere.Protocol;
using RimSphere.Transport;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

public sealed class Dialog_RimSphereLogs : Window
{
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(740f, 520f);

    public Dialog_RimSphereLogs()
    {
        doCloseX = true;
        absorbInputAroundWindow = true;
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 30f), RimText.Get("星环共境 — 运行日志"));
        Text.Font = GameFont.Small;

        Rect body = new Rect(inRect.x, inRect.y + 34f, inRect.width, inRect.height - 34f);
        RimSphereMainTabWindow.DrawLogsContent(body, ref _scroll);
    }
}

public sealed class Dialog_HostServerOptions : Window
{
    private readonly Window _parentDialog;
    private readonly Action<string> _onAddressUpdated;

    public override Vector2 InitialSize => new(500f, 340f);

    public Dialog_HostServerOptions(Window parentDialog, Action<string> onAddressUpdated)
    {
        _parentDialog = parentDialog;
        _onAddressUpdated = onAddressUpdated;
        doCloseX = true;
        forcePause = true;
        absorbInputAroundWindow = true;
    }

    public override void DoWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        list.Begin(inRect);

        Text.Font = GameFont.Medium;
        list.Label(RimText.Get("开启服务端 — 选择联机方式"));
        Text.Font = GameFont.Small;
        list.GapLine();

        list.Label(RimText.Get("当前处于游戏主菜单，尚未加载任何存档。\n请选择你的联机开服方式："));
        list.Gap(14f);

        GUI.color = new Color(0.68f, 1f, 0.76f);
        if (Widgets.ButtonText(list.GetRect(40f), RimText.Get("用已有存档开服（去读取存档）  [推荐]")))
        {
            GUI.color = Color.white;
            Close();
            _parentDialog.Close();
            Find.WindowStack.Add(new Dialog_SaveFileList_Load());
            Messages.Message(RimText.Get("请先读取你想联机的存档，进档后点击底部星环图标 →「开启服务端」即可联机"), MessageTypeDefOf.NeutralEvent, false);
            return;
        }
        GUI.color = Color.white;

        list.Gap(10f);
        if (Widgets.ButtonText(list.GetRect(36f), RimText.Get("新开一个联机世界并开服")))
        {
            RoomOptionsDialog.Host(addr =>
            {
                _onAddressUpdated(addr);
                Close();
                _parentDialog.Close();
            }, newWorld: true);
        }

        list.Gap(10f);
        if (Widgets.ButtonText(list.GetRect(36f), RimText.Get("仅启动服务端")))
        {
            RoomOptionsDialog.Host(addr =>
            {
                _onAddressUpdated(addr);
                Close();
            }, autoConnect: false);
        }

        list.Gap(14f);
        GUI.color = new Color(0.8f, 0.85f, 0.9f);
        list.Label(RimText.Get("进档后开启服务端，会自动使用当前存档的星球参数与核心模组。"));
        GUI.color = Color.white;

        list.End();
    }
}

public sealed class Dialog_JoinRimSphere : Window
{
    private string _playerName;
    private string _address;
    private string _directoryUrl;
    private string _password = string.Empty;
    private PlayMode _mode = PlayMode.Independent;
    private List<LanServerBeacon> _lanBeacons = new();
    private List<LanServerBeacon> _publicRooms = new();
    private Task<(List<LanServerBeacon> Rooms, string Status)>? _publicSearch;
    private string _publicScanStatus = "";
    private List<LanServerBeacon> _steamRooms = new();
    private string _steamScanStatus = "";
    private Task<List<LanServerBeacon>>? _search;
    private string _lanScanStatus = string.Empty;
    private Vector2 _resultsScroll;
    private LocalTestRoom? _desk;
    private bool _useDesk;

    public override Vector2 InitialSize => new(620f, 640f);

    public Dialog_JoinRimSphere()
    {
        doCloseX = true;
        forcePause = true;
        absorbInputAroundWindow = true;
        RimSphereMod.Settings.SyncSteamDefaults(writeIfChanged: false);
        _playerName = RimSphereMod.Settings.PlayerName;
        _address = RimSphereRuntime.FormatEditableAddress(RimSphereMod.Settings.LastServerAddress);
        _directoryUrl = RimSphereMod.Settings.PublicDirectoryUrl ?? string.Empty;
        _mode = RimSphereRuntime.ActiveMode;
        _desk = LocalTestRoom.Find(GenFilePaths.SaveDataFolderPath);
        if (_desk != null && !RimSphereRuntime.LocalServerRunning)
            SelectTestRoom();
    }

    private void SelectTestRoom()
    {
        if (_desk == null) return;
        _useDesk = true;
        _address = _desk.Address;
        _mode = _desk.Guest ? PlayMode.PureCoop : PlayMode.Independent;
        _password = string.Empty;
    }

    private void SaveDirectoryUrl()
    {
        string trimmed = (_directoryUrl ?? string.Empty).Trim();
        _directoryUrl = trimmed;
        RimSphereMod.Settings.PublicDirectoryUrl = trimmed;
        if (trimmed.Length > 0) RimSphereMod.Settings.SearchPublicDirectory = true;
        RimSphereMod.Settings.Write();
    }

    private void RefreshRooms()
    {
        if (_search != null) return;
        SaveDirectoryUrl();
        _desk = LocalTestRoom.Find(GenFilePaths.SaveDataFolderPath);
        if (_desk == null) _useDesk = false;
        _resultsScroll = Vector2.zero;
        _lanBeacons.Clear();
        _lanScanStatus = RimText.Get("正在搜索局域网房间…");
        // Only this window, on the game thread, consumes the completed result.
        _search = Task.Run(() => LanDiscoveryClient.ProbeAsync());
        _publicRooms.Clear();
        _publicScanStatus = "";
        _publicSearch = null;
        if (_desk == null && RimSphereMod.Settings.SearchPublicDirectory &&
            !string.IsNullOrWhiteSpace(RimSphereMod.Settings.PublicDirectoryUrl))
        {
            _publicScanStatus = RimText.Get("正在拉取公网目录服务器…");
            string dirUrl = RimSphereMod.Settings.PublicDirectoryUrl;
            _publicSearch = Task.Run(() => PublicDirectoryClient.FetchAsync(dirUrl));
        }
        _steamRooms.Clear();
        _steamScanStatus = "";
        if (_desk == null && RimSphereMod.Settings.SearchSteamRooms)
        {
            _steamScanStatus = RimText.Get("正在搜索 Steam 公开房间…");
            SteamRoomDirectory.Search((rooms, status) => { _steamRooms = rooms; _steamScanStatus = status; });
        }
    }

    private void ReadRooms()
    {
        if (_publicSearch is { IsCompleted: true } pubSearch)
        {
            _publicSearch = null;
            try
            {
                var (rooms, status) = pubSearch.GetAwaiter().GetResult();
                _publicRooms = rooms;
                _publicScanStatus = status;
            }
            catch (Exception ex)
            {
                _publicScanStatus = string.Format(RimText.Get("公网列表拉取失败：{0}"), ex.Message);
            }
        }
        if (_search is not { IsCompleted: true } search) return;
        _search = null;
        try
        {
            _lanBeacons = search.GetAwaiter().GetResult();
            _lanScanStatus = _lanBeacons.Count == 0
                ? RimText.Get("未发现局域网房间，可直接填写地址。")
                : string.Format(RimText.Get("找到 {0} 个局域网房间"), _lanBeacons.Count);
        }
        catch (Exception ex)
        {
            _lanScanStatus = string.Format(RimText.Get("搜索失败，可重试。{0}"), ex.Message);
        }
    }

    public override void DoWindowContents(Rect inRect)
    {
        ReadRooms();
        if (RimSphereRuntime.IsConnected && RimSphereRuntime.HomeSaves is { } picker)
        {
            picker.Draw(inRect);
            return;
        }
        if (RimSphereRuntime.IsConnected && RimSphereRuntime.OnlineSave is { } managed)
        {
            var online = new Listing_Standard();
            online.Begin(inRect);
            online.Label(RimSphereRuntime.ServerName);
            managed.Draw(online);
            if (online.ButtonText(RimText.Get("断开连接"))) RimSphereRuntime.Disconnect();
            online.End();
            return;
        }
        if (RimSphereRuntime.Welcomed && RimSphereRuntime.ActiveMode == PlayMode.PureCoop)
        {
            DrawJoinColony(inRect);
            return;
        }
        var list = new Listing_Standard();
        list.Begin(inRect);
        Text.Font = GameFont.Medium;
        list.Label("RimSphere_JoinTitle".Translate());
        Text.Font = GameFont.Small;
        list.GapLine();

        bool connected = RimSphereRuntime.IsConnected;
        bool busy = connected || RimSphereRuntime.IsConnecting;
        if (busy)
        {
            list.Label(string.Format(RimText.Get("当前地址  {0}"), RimSphereRuntime.DisplayEndpoint));
            list.Label(string.Format(RimText.Get("玩家  {0}    ·    "), RimSphereMod.Settings.PlayerName) +
                (RimSphereRuntime.ActiveMode == PlayMode.PureCoop ? RimText.Get("加入他人殖民地") : RimText.Get("单独开设殖民地")));
        }
        else if (_useDesk && _desk != null)
        {
            list.Label(string.Format(RimText.Get("本机测试台    ·    {0}    ·    {1}"), _desk.Label, _desk.Address));
            list.Label(_mode == PlayMode.PureCoop
                ? RimText.Get("当前：加入他人殖民地（连接后申请共管）。")
                : RimText.Get("当前：独立殖民地模式（可继续原档或新建）。"));
            _playerName = list.TextEntryLabeled("RimSphere_PlayerName".Translate() + " ", _playerName);
            list.Gap(4f);
            if (list.RadioButton("RimSphere_Mode_Independent".Translate(), _mode == PlayMode.Independent))
                _mode = PlayMode.Independent;
            if (list.RadioButton("RimSphere_Mode_CoopJoin".Translate(), _mode == PlayMode.PureCoop))
                _mode = PlayMode.PureCoop;
        }
        else
        {
            _playerName = list.TextEntryLabeled("RimSphere_PlayerName".Translate() + " ", _playerName);
            if (SteamIdentity.TryRead(out ulong steamId, out string steamName))
            {
                string formattedId = PlayerIdentityRules.FormatSteamPlayerId(steamId);
                Rect idRow = list.GetRect(24f);
                bool canReset = steamName.Length > 0 && !string.Equals(_playerName, steamName, StringComparison.Ordinal);
                Rect labelRect = canReset ? new Rect(idRow.x, idRow.y, idRow.width - 96f, idRow.height) : idRow;
                GUI.color = new Color(0.72f, 0.88f, 1f);
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(labelRect, string.Format(RimText.Get("Steam 已识别：{0}（{1}）"), steamName, formattedId).Truncate(labelRect.width));
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
                if (canReset && Widgets.ButtonText(new Rect(idRow.xMax - 92f, idRow.y + 1f, 92f, 22f), RimText.Get("用 Steam 名")))
                {
                    _playerName = steamName;
                    RimSphereMod.Settings.ResetToSteamName();
                }
            }
            else
            {
                GUI.color = new Color(0.75f, 0.78f, 0.82f);
                Widgets.Label(list.GetRect(22f), RimText.Get("Steam 未登录（离线模式）"));
                GUI.color = Color.white;
            }
            _address = list.TextEntryLabeled("RimSphere_ServerAddress".Translate() + " (IP / SRV / WSS) ", _address);
            _password = list.TextEntryLabeled("RimSphere_Password".Translate() + " ", _password);
            list.Gap(6f);
            if (list.RadioButton("RimSphere_Mode_Independent".Translate(), _mode == PlayMode.Independent))
                _mode = PlayMode.Independent;
            if (list.RadioButton("RimSphere_Mode_CoopJoin".Translate(), _mode == PlayMode.PureCoop))
                _mode = PlayMode.PureCoop;
        }

        list.Gap(8f);
        Rect btnRow = list.GetRect(34f);
        float third = (btnRow.width - 12f) / 3f;
        Rect leftBtn = new(btnRow.x, btnRow.y, third, btnRow.height);
        Rect middleBtn = new(leftBtn.xMax + 6f, btnRow.y, third, btnRow.height);
        Rect rightBtn = new(middleBtn.xMax + 6f, btnRow.y, third, btnRow.height);
        if (busy)
        {
            if (Widgets.ButtonText(leftBtn, connected ? RimText.Get("断开连接") : RimText.Get("取消连接")))
            {
                RimSphereRuntime.Disconnect();
                _resultsScroll = Vector2.zero;
            }
        }
        else if (Widgets.ButtonText(leftBtn, _useDesk ? RimText.Get("连接测试台") : "RimSphere_Connect".Translate().ToString()))
        {
            RimSphereRuntime.PendingWorldCreationFlow = _mode == PlayMode.Independent;
            RimSphereRuntime.Connect(_address, _playerName, _password, _mode);
            _resultsScroll = Vector2.zero;
        }
        if (Widgets.ButtonText(middleBtn, _search != null ? RimText.Get("正在搜索…") : RimText.Get("刷新服务器列表")))
            RefreshRooms();

        if (_desk == null)
        {
            list.Gap(6f);
            Rect dirRow = list.GetRect(26f);
            Rect dirLabel = new(dirRow.x, dirRow.y, 76f, dirRow.height);
            Rect dirBtn = new(dirRow.xMax - 92f, dirRow.y, 92f, dirRow.height);
            Rect dirInput = new(dirLabel.xMax + 4f, dirRow.y, Math.Max(80f, dirBtn.x - dirLabel.xMax - 10f), dirRow.height);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(dirLabel, RimText.Get("公网目录"));
            Text.Anchor = TextAnchor.UpperLeft;
            _directoryUrl = Widgets.TextField(dirInput, _directoryUrl ?? string.Empty);
            TooltipHandler.TipRegion(dirRow, RimText.Get("填写公网目录地址（例如 http://play.example.com:25672），留空则不拉取公网列表。"));
            if (Widgets.ButtonText(dirBtn, RimText.Get("应用并刷新")))
                RefreshRooms();
        }

        if (_useDesk && !RimSphereRuntime.LocalServerRunning)
        {
            if (!busy && Widgets.ButtonText(rightBtn, RimText.Get("普通联机"))) _useDesk = false;
        }
        else
        {
            string serverBtn = RimSphereRuntime.LocalServerRunning
                ? "RimSphere_StopLocalServer".Translate()
                : "RimSphere_LaunchLocalServer".Translate();
            if ((RimSphereRuntime.LocalServerRunning || !busy) && Widgets.ButtonText(rightBtn, serverBtn))
            {
                if (RimSphereRuntime.LocalServerRunning)
                    RimSphereRuntime.StopLocalDedicatedServer();
                else if (Current.ProgramState == ProgramState.Entry)
                    Find.WindowStack.Add(new Dialog_HostServerOptions(this, addr => _address = addr));
                else
                {
                    RoomOptionsDialog.Host(addr => _address = addr);
                }
            }
        }

        if (RimSphereRuntime.LocalServerRunning)
        {
            list.Gap(8f);
            Rect listenRow = list.GetRect(30f);
            string listenAddr = RimSphereRuntime.LocalServerListenAddress;
            Widgets.DrawBoxSolidWithOutline(listenRow, new Color(0.08f, 0.24f, 0.14f, 0.85f), new Color(0.4f, 0.9f, 0.55f), 1);
            Text.Anchor = TextAnchor.MiddleLeft;
            GUI.color = new Color(0.75f, 1f, 0.8f);
            Widgets.Label(new Rect(listenRow.x + 8f, listenRow.y, listenRow.width - 108f, listenRow.height),
                string.Format(RimText.Get("本机服务端运行中　{0} · {1}"), listenAddr, (RimSphereRuntime.LanVisible ? RimText.Get("局域网可见") : RimText.Get("局域网隐藏"))));
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            if (Widgets.ButtonText(new Rect(listenRow.xMax - 96f, listenRow.y + 4f, 92f, 22f), RimText.Get("复制监听地址")))
            {
                GUIUtility.systemCopyBuffer = listenAddr;
                Messages.Message(string.Format(RimText.Get("已复制监听地址：{0}"), listenAddr), MessageTypeDefOf.NeutralEvent, false);
            }
        }
        list.Gap(6f);
        string statusText = RimText.Get("状态：") + (string.IsNullOrEmpty(RimSphereRuntime.LastStatusMessage)
            ? "RimSphere_Status_Disconnected".Translate().ToString()
            : RimSphereRuntime.LastStatusMessage);
        GUI.color = new Color(0.75f, 0.9f, 1f);
        int errCount = RimSphereLog.ErrorCount;
        float statusHeight = statusText.Contains(RimText.Get("新地图"), StringComparison.Ordinal) ? 44f : 28f;
        Rect status = list.GetRect(statusHeight);
        var message = status.LeftPart(0.74f);
        Widgets.Label(message, statusHeight > 28f ? statusText : statusText.Truncate(message.width));
        TooltipHandler.TipRegion(message, statusText);
        GUI.color = errCount > 0 ? new Color(1f, 0.68f, 0.65f) : Color.white;
        if (Widgets.ButtonText(new Rect(status.x + status.width * 0.75f, status.y, status.width * 0.25f, 28f), errCount > 0 ? string.Format(RimText.Get("运行日志 ({0})"), errCount) : RimText.Get("运行日志")))
            Find.WindowStack.Add(new Dialog_RimSphereLogs());
        GUI.color = Color.white;

        Rect body = list.GetRect(Math.Max(42f, inRect.height - list.CurHeight - 4f));
        list.End();
        DrawRooms(body, RimSphereRuntime.IsConnected, RimSphereRuntime.IsConnecting);
    }

    private Vector2 _joinScroll;

    private void DrawJoinColony(Rect rect)
    {
        var homes = SettlementInfoDto.ActiveHomes(RimSphereRuntime.Settlements, RimSphereRuntime.Players,
            RimSphereRuntime.LocalPlayerId, true);
        var heading = new Rect(rect.x, rect.y, rect.width - 42f, 38f);
        Text.Font = GameFont.Medium;
        Widgets.Label(heading, RimSphereRuntime.ServerName.Truncate(heading.width));
        Text.Font = GameFont.Small;
        Widgets.Label(new Rect(rect.x, rect.y + 44f, rect.width, 26f),
            string.Format(RimText.Get("在线 {0} 人    ·    可加入 {1} 个殖民地"), RimSphereRuntime.Players.Count(p => p.Online), homes.Count));
        string description = RimSphereRuntime.ServerDescription;
        var info = new Rect(rect.x, rect.y + 73f, rect.width, 25f);
        Widgets.Label(info, (string.IsNullOrWhiteSpace(description) ? RimText.Get("选择殖民地，等待房主批准后即可共管。") : description).Truncate(info.width));
        if (!string.IsNullOrEmpty(description)) TooltipHandler.TipRegion(info, description);
        var box = new Rect(rect.x, info.yMax + 10f, rect.width, rect.height - 172f);
        Widgets.DrawMenuSection(box);
        var area = box.ContractedBy(10f);
        Rect view = new(0, 0, area.width - 18f, Math.Max(area.height, homes.Count * 68f));
        Widgets.BeginScrollView(area, ref _joinScroll, view);
        if (homes.Count == 0) Widgets.Label(view, RimText.Get("当前没有开放共管的殖民地。房主开放后，这里会自动更新。"));
        for (int i = 0; i < homes.Count; i++)
        {
            var home = homes[i];
            float y = i * 68f;
            var row = new Rect(0, y, view.width, 64f);
            Widgets.DrawHighlightIfMouseover(row);
            var title = new Rect(8f, y + 5f, row.width - 150f, 26f);
            Widgets.Label(title, home.SettlementName.Truncate(title.width));
            string details = string.Format(RimText.Get("房主 {0}    ·    {1} 人"), home.OwnerName, home.ColonistCount) + (home.UnderRaid ? RimText.Get("    ·    遇袭") : "");
            Widgets.Label(new Rect(8f, y + 32f, title.width, 24f), details.Truncate(title.width));
            TooltipHandler.TipRegion(row.LeftPart(.7f), home.SettlementName + "\n" + details);
            var action = new Rect(row.xMax - 124f, y + 14f, 116f, 36f);
            if (CoopAccess.IsManagingColony(home.SettlementKey)) Widgets.Label(action, RimText.Get("已加入"));
            else if (Widgets.ButtonText(action, RimText.Get("申请共管"))) RimSphereRuntime.RequestCoopJoin(home.SettlementKey);
            Widgets.DrawLineHorizontal(0f, y + 65f, row.width);
        }
        Widgets.EndScrollView();
        if (Widgets.ButtonText(new Rect(rect.x, rect.yMax - 40f, 112f, 34f), RimText.Get("断开连接")))
        {
            RimSphereRuntime.Disconnect();
            _joinScroll = _resultsScroll = Vector2.zero;
            return;
        }
        if (Widgets.ButtonText(new Rect(rect.xMax - 112f, rect.yMax - 40f, 112f, 34f), RimText.Get("运行日志")))
            Find.WindowStack.Add(new Dialog_RimSphereLogs());
        Rect status = new(rect.x + 125f, rect.yMax - 36f, rect.width - 250f, 28f);
        string message = RimSphereRuntime.LastStatusMessage ?? "";
        Widgets.Label(status, message.Truncate(status.width));
        TooltipHandler.TipRegion(status, message);
    }

    // Show advertised rooms and their join options.
    private void DrawRooms(Rect body, bool connected, bool connecting)
    {
        bool canList = RimSphereRuntime.CanAdvertiseRoom && _desk == null;
        int rows = (connected ? 1 : 0) + (canList ? 1 : 0) +
            (_desk == null ? 0 : 1) + (_lanScanStatus.Length == 0 ? 0 : 1) +
            (_publicScanStatus.Length == 0 ? 0 : 1) + (_steamScanStatus.Length == 0 ? 0 : 1) +
            2 * (_lanBeacons.Count + _publicRooms.Count + _steamRooms.Count);
        Rect view = new(0f, 0f, body.width - 18f, Math.Max(body.height, rows * 32f));
        Widgets.BeginScrollView(body, ref _resultsScroll, view);
        float y = 0;
        void Row(string label, string? action = null, Action? click = null, string? tooltip = null)
        {
            Rect line = new(0f, y, view.width, 29f);
            var text = action == null ? line : line.LeftPart(0.72f);
            Widgets.Label(text, label.Truncate(text.width));
            TooltipHandler.TipRegion(text, tooltip ?? label);
            if (action != null && Widgets.ButtonText(line.RightPart(0.27f), action)) click?.Invoke();
            y += 32f;
        }
        if (connected)
            Row(string.Format(RimText.Get("已连入「{0}」 · 在线 {1} 人　{2}"), RimSphereRuntime.ServerName, RimSphereRuntime.Players.Count, RimSphereRuntime.ServerDescription));
        if (canList)
            Row(SteamRoomDirectory.HostStatus.Length > 0 ? SteamRoomDirectory.HostStatus : RimText.Get("未在 Steam 公开"),
                SteamRoomDirectory.IsAdvertising ? RimText.Get("撤下公开") : RimText.Get("在 Steam 公开"), RoomOptionsDialog.ToggleListing);
        bool busy = connecting || connected;
        if (_desk != null)
            Row(string.Format(RimText.Get("本机测试台 · {0}    {1}"), _desk.Label, _desk.Address), busy || _useDesk ? null : RimText.Get("选择测试台"), SelectTestRoom);
        if (_lanScanStatus.Length != 0) Row(_lanScanStatus);
        void Room(LanServerBeacon b, bool requirePublic, string badge, bool hideDomainPort)
        {
            string connectAddr = ServerAccounts.Address(b.HostAddress, b.TcpPort);
            string displayAddr = PublicDirectoryClient.FormatDisplayHost(b.HostAddress, b.TcpPort, hideDomainPort);
            string count = b.OnlinePlayers < 0 ? "" : b.MaxPlayers > 0 ? string.Format(RimText.Get(" · {0}/{1} 人"), b.OnlinePlayers, b.MaxPlayers) : string.Format(RimText.Get(" · {0} 人"), b.OnlinePlayers);
            void Join(string password)
            {
                if (RimSphereRuntime.IsConnected || RimSphereRuntime.IsConnecting) return;
                _useDesk = false;
                _address = displayAddr;
                _password = string.Empty;
                RimSphereRuntime.PendingWorldCreationFlow = _mode == PlayMode.Independent;
                RimSphereRuntime.ConnectListed(connectAddr, _playerName, password, _mode, requirePublic);
                _resultsScroll = Vector2.zero;
            }
            string title = $"{badge}{b.ServerName}{count}{(b.PasswordProtected ? RimText.Get(" · 需密码") : "")}";
            Row(title, busy ? null : RimText.Get("连接"), () =>
            {
                if (b.PasswordProtected) Find.WindowStack.Add(new RoomPasswordDialog(b.ServerName, Join));
                else Join("");
            }, string.Format(RimText.Get("{0}\n连接地址：{1}"), title, connectAddr));
            Row(displayAddr + (b.ServerDescription.Length == 0 ? "" : "　" + b.ServerDescription),
                tooltip: $"{connectAddr}\n{b.ServerDescription}");
        }
        foreach (var b in _lanBeacons) Room(b, false, RimText.Get("[局域网] "), false);
        if (_publicScanStatus.Length > 0) Row(_publicScanStatus);
        var listedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in _publicRooms)
        {
            listedKeys.Add(ServerAccounts.Address(b.HostAddress, b.TcpPort));
            Room(b, true, RimText.Get("[公网] "), true);
        }
        if (_steamScanStatus.Length > 0) Row(_steamScanStatus);
        foreach (var b in _steamRooms)
        {
            if (listedKeys.Contains(ServerAccounts.Address(b.HostAddress, b.TcpPort))) continue;
            Room(b, true, "[Steam] ", true);
        }
        Widgets.EndScrollView();
    }
}

public sealed class Dialog_ModMismatch : Window
{
    private readonly string _detail;
    private readonly List<ModDescriptor> _serverMods;
    private readonly List<string> _blockedModIds;
    private readonly string _targetLabel;
    private readonly ModCompatibilityReport _report;
    private Vector2 _scroll;

    public override Vector2 InitialSize => new(680f, 540f);

    public Dialog_ModMismatch(string detail, List<ModDescriptor> serverMods, List<string>? blockedModIds = null, string targetLabel = "服务器")
    {
        doCloseX = true;
        forcePause = true;
        absorbInputAroundWindow = true;
        _detail = RimText.Received(detail);
        _serverMods = serverMods;
        _blockedModIds = blockedModIds ?? new();
        _targetLabel = string.IsNullOrWhiteSpace(targetLabel) ? RimText.Get("服务器") : RimText.Get(targetLabel);
        var policy = MultiModScanner.BuildEffectivePolicy();
        foreach (string id in _blockedModIds)
            if (!string.IsNullOrWhiteSpace(id)) policy.BlockedModIds.Add(id.Trim().ToLowerInvariant());
        _report = ModPolicyEvaluator.Evaluate(serverMods, MultiModScanner.CaptureActiveMods(policy), policy);
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 32f), "RimSphere_ModCheck_Title".Translate());
        Text.Font = GameFont.Small;

        Widgets.Label(new Rect(inRect.x, inRect.y + 34f, inRect.width, 44f),
            $"{_detail}\n" + (_report.DifferentMods.Count > 0 ? string.Format(RimText.Get("请先将下列模组更新为与{0}相同的版本，调整顺序无法替换文件。"), _targetLabel) :
                RimText.Get("只影响显示的模组和纯翻译包可以保留。点击下方按钮将自动备份当前模组列表并重启游戏。")));

        Rect listRect = new Rect(inRect.x, inRect.y + 84f, inRect.width, inRect.height - 142f);
        int lineCount = _report.BlockedMods.Count + _report.MissingCoreMods.Count + _report.ExtraCoreMods.Count +
                        _report.DifferentMods.Count + _report.DuplicateModIds.Count + _report.OrderDiffs.Count + 12;
        float contentHeight = Math.Max(listRect.height, lineCount * 24f);
        Rect viewRect = new Rect(0f, 0f, listRect.width - 18f, contentHeight);

        Widgets.BeginScrollView(listRect, ref _scroll, viewRect);
        float y = 0f;

        if (_report.BlockedMods.Count > 0)
        {
            GUI.color = new Color(1f, 0.35f, 0.35f);
            Widgets.Label(new Rect(0f, y, viewRect.width, 24f), string.Format(RimText.Get("服务器已禁用的模组（{0}，对齐时将自动关闭）："), _report.BlockedMods.Count));
            y += 24f;
            GUI.color = Color.white;
            foreach (var m in _report.BlockedMods)
            {
                Widgets.Label(new Rect(14f, y, viewRect.width - 14f, 22f), $"- {m.Name} ({m.PackageId})");
                y += 22f;
            }
            y += 8f;
        }

        if (_report.MissingCoreMods.Count > 0)
        {
            GUI.color = new Color(1f, 0.55f, 0.55f);
            Widgets.Label(new Rect(0f, y, viewRect.width, 24f), string.Format(RimText.Get("缺失核心模组（{0}）："), _report.MissingCoreMods.Count));
            y += 24f;
            GUI.color = Color.white;
            foreach (var m in _report.MissingCoreMods)
            {
                Widgets.Label(new Rect(14f, y, viewRect.width - 14f, 22f), $"- {m.Name} ({m.PackageId})");
                y += 22f;
            }
            y += 8f;
        }

        if (_report.ExtraCoreMods.Count > 0)
        {
            GUI.color = new Color(1f, 0.85f, 0.45f);
            Widgets.Label(new Rect(0f, y, viewRect.width, 24f), string.Format(RimText.Get("多出的核心模组（{0}，对齐时将关闭）："), _report.ExtraCoreMods.Count));
            y += 24f;
            GUI.color = Color.white;
            foreach (var m in _report.ExtraCoreMods)
            {
                Widgets.Label(new Rect(14f, y, viewRect.width - 14f, 22f), $"- {m.Name} ({m.PackageId})");
                y += 22f;
            }
            y += 8f;
        }

        foreach (var (host, local) in _report.DifferentMods)
        {
            string cause = !string.IsNullOrEmpty(host.Version) && !string.IsNullOrEmpty(local.Version) && host.Version != local.Version
                ? string.Format(RimText.Get("{0} {1}，本机 {2}"), _targetLabel, host.Version, local.Version) : RimText.Get("玩法文件不同，请核对创意工坊更新或本地修改");
            Widgets.Label(new Rect(0f, y, viewRect.width, 24f), $"{host.Name}  ·  {cause}");
            y += 24f;
        }
        if (_report.DuplicateModIds.Count > 0)
        {
            GUI.color = new Color(1f, 0.7f, 0.45f);
            Widgets.Label(new Rect(0f, y, viewRect.width, 24f), string.Format(RimText.Get("重复启用的核心模组（{0}，对齐时将去重）："), _report.DuplicateModIds.Count));
            y += 24f;
            GUI.color = Color.white;
            foreach (string dupId in _report.DuplicateModIds)
            {
                Widgets.Label(new Rect(14f, y, viewRect.width - 14f, 22f), $"- {dupId}");
                y += 22f;
            }
            y += 8f;
        }
        if (_report.OrderDiffs.Count > 0)
        {
            GUI.color = new Color(0.6f, 0.9f, 1f);
            Widgets.Label(new Rect(0f, y, viewRect.width, 24f), string.Format(RimText.Get("与{0}加载顺序不同的核心模组（{1} 处，一键对齐将自动重排）："), _targetLabel, _report.OrderDiffs.Count));
            y += 24f;
            GUI.color = Color.white;
            foreach (var (mod, expPos, locPos) in _report.OrderDiffs)
            {
                string posText = locPos > 0 ? string.Format(RimText.Get("{0}第 {1} 位，本机第 {2} 位"), _targetLabel, expPos, locPos) : string.Format(RimText.Get("{0}第 {1} 位"), _targetLabel, expPos);
                Widgets.Label(new Rect(14f, y, viewRect.width - 14f, 22f), $"• {mod.Name} ({mod.PackageId})  ·  {posText}");
                y += 22f;
            }
            y += 8f;
        }
        else if (_report.CoreOrderMismatch && _report.DuplicateModIds.Count == 0)
        {
            GUI.color = new Color(0.6f, 0.9f, 1f);
            Widgets.Label(new Rect(0f, y, viewRect.width, 24f), string.Format(RimText.Get("• 核心模组加载顺序与{0}不一致。"), _targetLabel));
            GUI.color = Color.white;
        }

        Widgets.EndScrollView();

        Rect footer = new Rect(inRect.x, inRect.yMax - 42f, inRect.width, 36f);
        string alignBtnText = _targetLabel == RimText.Get("房主")
            ? RimText.Get("备份并一键对齐房主模组并重启")
            : "RimSphere_ModCheck_ApplyRestart".Translate().ToString();
        if (Widgets.ButtonText(footer.LeftPart(0.68f).ContractedBy(2f, 0f), alignBtnText))
        {
            if (_report.DifferentMods.Count > 0)
                Messages.Message(RimText.Get("请先更新版本或内容不同的模组。"), MessageTypeDefOf.RejectInput, false);
            else if (MultiModScanner.TryBackupAndAlignCoreMods(_serverMods, out var missing, out string err, _blockedModIds))
            {
                GenCommandLine.Restart();
            }
            else
            {
                string tip = missing.Count > 0
                    ? string.Format(RimText.Get("本机未安装 {0} 个核心模组，请先在创意工坊订阅：{1}"), missing.Count, string.Join(", ", missing.Take(5).Select(m => m.Name)))
                    : err;
                Messages.Message(tip, MessageTypeDefOf.RejectInput, false);
            }
        }

        if (Widgets.ButtonText(footer.RightPart(0.30f).ContractedBy(2f, 0f), "Close".Translate()))
        {
            Close();
        }
    }
}

public sealed class RimSphereMainTabWindow : MainTabWindow
{
    private enum SubTab { Colonies, PlayersChat, Support, Status }
    private enum SupportSubTab { Diplomacy, Exchange }
    private enum StatusSubTab { ModCompat, Network, Logs }

    private SubTab _tab = SubTab.Colonies;
    private SupportSubTab _supportSubTab = SupportSubTab.Diplomacy;
    private StatusSubTab _statusSubTab = StatusSubTab.ModCompat;

    private string _chatInput = string.Empty;
    private string _whisperTargetId = string.Empty;
    private string _whisperTargetName = string.Empty;
    private const string ChatField = "RimSphere.Chat";
    private bool _chatFocused, _refocusChat;
    private Vector2 _overviewScroll;
    private float _overviewHeight;
    private Vector2 _coloniesScroll;
    private Vector2 _playersScroll;
    private string _quickAddress = string.Empty;
    private LocalTestRoom? _desk;
    private Vector2 _chatScroll;
    private ChatLogEntry? _lastDisplayedChat;
    private int _chatVersion = -1;
    private Vector2 _modScroll;
    private Vector2 _supportScroll;
    private Vector2 _exchangeScroll;
    private Vector2 _logScroll;

    public override Vector2 RequestedTabSize => new(940f, 580f);

    internal static bool IsChatVisible => Current.ProgramState == ProgramState.Playing &&
        Find.WindowStack?.WindowOfType<RimSphereMainTabWindow>()?._tab == SubTab.PlayersChat;

    internal static void OpenChat()
    {
        var button = RimSphereDefOf.RimSphere_MainButton;
        if (button.Worker.Disabled || button.TabWindow is not RimSphereMainTabWindow window) return;
        window._tab = SubTab.PlayersChat;
        window._lastDisplayedChat = null;
        if (!Find.WindowStack.IsOpen(window)) button.Worker.InterfaceTryActivate();
    }

    internal static void OpenNetworkMonitor()
    {
        var button = RimSphereDefOf.RimSphere_MainButton;
        if (button.Worker.Disabled || button.TabWindow is not RimSphereMainTabWindow window) return;
        window._tab = SubTab.Status;
        window._statusSubTab = StatusSubTab.Network;
        if (!Find.WindowStack.IsOpen(window)) button.Worker.InterfaceTryActivate();
    }

    public override void PreOpen()
    {
        base.PreOpen();
        _chatFocused = _refocusChat = false;
        if (ChatAlerts.Unread > 0) _tab = SubTab.PlayersChat;
        _lastDisplayedChat = null;
        _desk = LocalTestRoom.Find(GenFilePaths.SaveDataFolderPath);
        if (_desk != null && !RimSphereRuntime.LocalServerRunning)
            _quickAddress = _desk.Address;
        else if (string.IsNullOrEmpty(_quickAddress))
            _quickAddress = RimSphereRuntime.FormatEditableAddress(RimSphereMod.Settings.LastServerAddress);
    }

    // WindowStack handles the Accept binding before this window draws its text field.
    public override void OnAcceptKeyPressed()
    {
        if (_tab != SubTab.PlayersChat || !_chatFocused)
        {
            base.OnAcceptKeyPressed();
            return;
        }
        AcceptChat();
    }

    private void AcceptChat()
    {
        if (!string.IsNullOrEmpty(Input.compositionString)) return;
        Event.current?.Use();
        SubmitChat();
    }

    private void SubmitChat()
    {
        if (string.IsNullOrWhiteSpace(_chatInput) || !string.IsNullOrEmpty(Input.compositionString)) return;
        ChatChannel ch = !string.IsNullOrEmpty(_whisperTargetId) ? ChatChannel.Private : ChatChannel.Global;
        string targetId = _whisperTargetId;
        if (!ChatInbox.Submit(ref _chatInput, Input.compositionString, text => RimSphereRuntime.SendChat(text, ch, targetId)))
        {
            Messages.Message(RimText.Get("消息未发出，请检查对象与连接后重试。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        _refocusChat = true;
    }

    public override void DoWindowContents(Rect inRect)
    {
        // Top status & quick connect bar
        Rect header = new Rect(inRect.x, inRect.y, inRect.width, 34f);
        DrawHeader(header);

        // 4 top-level tabs
        Rect tabRow = new Rect(inRect.x, header.yMax + 8f, inRect.width, 30f);
        float w = tabRow.width / 4f;
        int errCount = RimSphereLog.ErrorCount;
        string chatTabLabel = "RimSphere_Tab_PlayersChat".Translate();
        if (ChatAlerts.Unread > 0) chatTabLabel += $" ({ChatAlerts.Badge})";
        string supportTabLabel = "RimSphere_Tab_Support".Translate();
        if (RimSphereRuntime.ExchangeOffers.Count > 0) supportTabLabel += $" ({RimSphereRuntime.ExchangeOffers.Count})";
        string statusTabLabel = "RimSphere_Tab_Status".Translate();
        if (errCount > 0) statusTabLabel += $" ({errCount})";

        DrawTabButton(new Rect(tabRow.x, tabRow.y, w - 4f, 28f), "RimSphere_Tab_Overview".Translate(), _tab == SubTab.Colonies, () => _tab = SubTab.Colonies);
        DrawTabButton(new Rect(tabRow.x + w, tabRow.y, w - 4f, 28f), chatTabLabel, _tab == SubTab.PlayersChat, () => _tab = SubTab.PlayersChat);
        DrawTabButton(new Rect(tabRow.x + w * 2, tabRow.y, w - 4f, 28f), supportTabLabel, _tab == SubTab.Support, () => _tab = SubTab.Support);
        GUI.color = errCount > 0 ? new Color(1f, 0.72f, 0.68f) : Color.white;
        DrawTabButton(new Rect(tabRow.x + w * 3, tabRow.y, w - 4f, 28f), statusTabLabel, _tab == SubTab.Status, () => _tab = SubTab.Status);
        GUI.color = Color.white;

        Rect body = new Rect(inRect.x, tabRow.yMax + 8f, inRect.width, inRect.yMax - (tabRow.yMax + 8f));
        switch (_tab)
        {
            case SubTab.Colonies: DrawColoniesTab(body); break;
            case SubTab.PlayersChat: DrawPlayersAndChatTab(body); break;
            case SubTab.Support:
                if (RimSphereRuntime.WaitingForSave)
                    Widgets.Label(body, RimText.Get("请先在总览载入审核通过的联机存档，再使用交易和支援。"));
                else DrawSupportTabWrapper(body);
                break;
            case SubTab.Status: DrawStatusTabWrapper(body); break;
        }
    }

    private static void DrawTabButton(Rect rect, string label, bool selected, Action onClick)
    {
        if (Widgets.ButtonText(rect, selected ? $"【{label}】" : label))
            onClick();
    }

    private void DrawHeader(Rect rect)
    {
        const float gap = 6f;
        const float hudBtnW = 74f;
        const float srvBtnW = 92f;
        const float connBtnW = 88f;

        float xMax = rect.xMax;

        // Always right-most: compact on-screen HUD toggle
        Rect hudBtnRect = new Rect(xMax - hudBtnW, rect.y, hudBtnW, rect.height);
        xMax = hudBtnRect.x - gap;
        string hudLabel = RimSphereMod.Settings.ShowOnlineHud ? RimText.Get("HUD:开") : RimText.Get("HUD:关");
        if (Widgets.ButtonText(hudBtnRect, hudLabel))
        {
            RimSphereMod.Settings.ShowOnlineHud = !RimSphereMod.Settings.ShowOnlineHud;
            RimSphereMod.Settings.Write();
            Messages.Message(
                RimSphereMod.Settings.ShowOnlineHud ? RimText.Get("已开启画面右上角在线玩家 HUD。") : RimText.Get("已隐藏在线玩家 HUD（可随时在面板或模组设置重新开启）。"),
                MessageTypeDefOf.NeutralEvent, false);
        }

        // In a test profile the server is already running in the desktop tool.
        Rect srvBtnRect = new Rect(xMax - srvBtnW, rect.y, srvBtnW, rect.height);
        xMax = srvBtnRect.x - gap;
        bool running = RimSphereRuntime.LocalServerRunning;
        GUI.color = running ? new Color(1f, 0.68f, 0.68f) : Color.white;
        bool testing = _desk != null && !running;
        if (testing)
        {
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(srvBtnRect, RimText.Get("测试台已开服"));
            Text.Anchor = TextAnchor.UpperLeft;
        }
        else if (Widgets.ButtonText(srvBtnRect, running ? "RimSphere_StopLocalServer".Translate() : "RimSphere_LaunchLocalServer".Translate()))
        {
            GUI.color = Color.white;
            if (running)
            {
                RimSphereRuntime.StopLocalDedicatedServer();
            }
            else
            {
                RoomOptionsDialog.Host(addr => _quickAddress = addr);
            }
        }
        GUI.color = Color.white;

        if (RimSphereRuntime.IsConnected)
        {
            const float discBtnW = 82f;
            Rect discRect = new Rect(xMax - discBtnW, rect.y, discBtnW, rect.height);
            xMax = discRect.x - gap;

            var stats = RimSphereRuntime.Transport.Telemetry;
            string line = "RimSphere_Status_Connected".Translate(
                RimSphereRuntime.ServerName,
                RimSphereRuntime.Transport.PingMs,
                BandwidthTracker.FormatRate(stats.SentBytesPerSec),
                BandwidthTracker.FormatRate(stats.RecvBytesPerSec));

            float lineW = Math.Max(40f, xMax - rect.x);
            Text.Anchor = TextAnchor.MiddleLeft;
            try
            {
                Widgets.Label(new Rect(rect.x, rect.y, lineW, rect.height), line.Truncate(lineW));
            }
            finally
            {
                Text.Anchor = TextAnchor.UpperLeft;
            }

            if (Widgets.ButtonText(discRect, "RimSphere_Disconnect".Translate()))
                RimSphereRuntime.Disconnect();
        }
        else
        {
            Rect connRect = new Rect(xMax - connBtnW, rect.y, connBtnW, rect.height);
            xMax = connRect.x - gap;

            Rect address = new(rect.x, rect.y, Math.Max(60f, xMax - rect.x), rect.height);
            if (testing) Widgets.Label(address, string.Format(RimText.Get("本机测试台  ·  {0}    {1}"), _desk!.Label, _quickAddress).Truncate(address.width));
            else _quickAddress = Widgets.TextField(address, _quickAddress);
            string connLabel = RimSphereRuntime.IsConnecting ? RimText.Get("取消连接") : testing ? RimText.Get("连接测试台") : "RimSphere_Connect".Translate().ToString();
            if (Widgets.ButtonText(connRect, connLabel))
            {
                if (RimSphereRuntime.IsConnecting) RimSphereRuntime.Disconnect();
                else RimSphereRuntime.Connect(_quickAddress, RimSphereMod.Settings.PlayerName, string.Empty,
                    testing && _desk!.Guest ? PlayMode.PureCoop : PlayMode.Independent);
            }
        }
    }

    // Group room settings and colony access by role.
    private void DrawColoniesTab(Rect rect)
    {
        Rect left = rect.LeftPart(0.42f).ContractedBy(0f, 2f);
        Rect right = rect.RightPart(0.56f).ContractedBy(0f, 2f);

        // Left: Server info, hosting controls & co-op switches
        Widgets.DrawMenuSection(left);
        Rect leftInner = left.ContractedBy(8f);
        var list = new Listing_Standard();
        var overview = new Rect(0f, 0f, leftInner.width - 18f, Math.Max(leftInner.height, _overviewHeight));
        Widgets.BeginScrollView(leftInner, ref _overviewScroll, overview);
        list.Begin(overview);
        RimSphereRuntime.OnlineSave?.Draw(list);

        if (RimSphereRuntime.LocalServerRunning)
        {
            Rect srvCard = list.GetRect(46f);
            Widgets.DrawBoxSolidWithOutline(srvCard, new Color(0.08f, 0.24f, 0.14f, 0.85f), new Color(0.4f, 0.9f, 0.55f), 1);
            string listenAddr = RimSphereRuntime.LocalServerListenAddress;
            Text.Font = GameFont.Tiny;
            try
            {
                GUI.color = new Color(0.75f, 1f, 0.8f);
                Widgets.Label(new Rect(srvCard.x + 6f, srvCard.y + 5f, srvCard.width - 70f, 18f),
                    RimSphereRuntime.LanVisible ? RimText.Get("本机服务端 · 局域网可见") : RimText.Get("本机服务端 · 局域网隐藏"));
                GUI.color = Color.white;
                Widgets.Label(new Rect(srvCard.x + 6f, srvCard.y + 23f, srvCard.width - 70f, 18f),
                    string.Format(RimText.Get("监听地址：{0}"), listenAddr));
            }
            finally
            {
                Text.Font = GameFont.Small;
                GUI.color = Color.white;
            }
            if (Widgets.ButtonText(new Rect(srvCard.xMax - 60f, srvCard.y + 11f, 54f, 24f), RimText.Get("复制")))
            {
                GUIUtility.systemCopyBuffer = listenAddr;
                Messages.Message(string.Format(RimText.Get("已复制监听地址：{0}"), listenAddr), MessageTypeDefOf.NeutralEvent, false);
            }
            list.Gap(6f);
        }
        else if (!RimSphereRuntime.IsConnected)
        {
            Rect guideCard = list.GetRect(86f);
            Widgets.DrawBoxSolidWithOutline(guideCard, new Color(0.10f, 0.14f, 0.20f, 0.85f), new Color(0.45f, 0.72f, 0.95f), 1);
            Text.Font = GameFont.Tiny;
            try
            {
                GUI.color = new Color(0.78f, 0.92f, 1f);
                Widgets.Label(guideCard.ContractedBy(6f), _desk != null
                    ? (_desk.Guest ? RimText.Get("队友测试窗口\n请从主菜单连接测试台，再申请加入房主的殖民地。")
                        : RimText.Get("房主测试窗口\n点上方「连接测试台」后开放共管。\n让队友在主菜单申请加入，房主同意即可。"))
                    :
                    RimText.Get("快速开始：\n") +
                    RimText.Get("① 用当前存档开服：直接点上方「开启服务端」，自动同步本存档星球并连入本机。\n") +
                    RimText.Get("② 邀请好友：将地址发给好友（跨外网需 Radmin/ZeroTier/端口映射 25670）。\n") +
                    RimText.Get("③ 加入别人：输入 IP、域名或 wss://域名，点「连接服务器」。"));
            }
            finally
            {
                Text.Font = GameFont.Small;
                GUI.color = Color.white;
            }
            list.Gap(6f);
        }

        if (_desk == null && RimSphereRuntime.CanAdvertiseRoom)
        {
            var visibility = list.GetRect(28f);
            var label = visibility.LeftPart(0.64f);
            string state = SteamRoomDirectory.HostStatus.Length > 0 ? SteamRoomDirectory.HostStatus : RimText.Get("未在 Steam 公开");
            Widgets.Label(label, state.Truncate(label.width));
            TooltipHandler.TipRegion(label, state);
            if (Widgets.ButtonText(visibility.RightPart(0.35f), SteamRoomDirectory.IsAdvertising ? RimText.Get("撤下公开") : RimText.Get("Steam 公开")))
                RoomOptionsDialog.ToggleListing();
        }
        if (RimSphereRuntime.IsConnected || RimSphereRuntime.LocalServerRunning)
        {
            string roomName = string.IsNullOrWhiteSpace(RimSphereRuntime.RoomName) ? RimText.Get("未命名房间") : RimSphereRuntime.RoomName;
            string roomDesc = string.IsNullOrWhiteSpace(RimSphereRuntime.RoomDescription) ? RimText.Get("（未填写介绍）") : RimSphereRuntime.RoomDescription;
            float infoW = list.ColumnWidth - 10f;
            float descH = Math.Max(22f, Text.CalcHeight(string.Format(RimText.Get("介绍：{0}"), roomDesc), infoW));
            Rect roomBox = list.GetRect(24f + descH + 10f);
            Widgets.DrawMenuSection(roomBox);
            Rect ri = roomBox.ContractedBy(6f, 4f);
            Widgets.Label(new Rect(ri.x, ri.y, ri.width, 22f), string.Format(RimText.Get("房间：{0}"), roomName).Truncate(ri.width));
            Widgets.Label(new Rect(ri.x, ri.y + 22f, ri.width, descH), string.Format(RimText.Get("介绍：{0}"), roomDesc));
            TooltipHandler.TipRegion(roomBox, $"{roomName}\n{roomDesc}");
            list.Gap(6f);
            list.Label(string.Format(RimText.Get("在线玩家：{0} 人 ｜ 正在观看本基地：{1} 人"), RimSphereRuntime.Players.Count, Replica.ReplicaHostSampler.TotalActiveViewers));
            list.GapLine();
        }

        if (RimSphereRuntime.IsConnected)
        {
            bool isPureCoop = RimSphereRuntime.ActiveMode == PlayMode.PureCoop ||
                Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica;
            if (!isPureCoop && !RimSphereRuntime.WaitingForSave)
            {
                var comp = Current.Game?.GetComponent<RimSphereGameComponent>();
                bool coopOpen = comp?.CoopOpen ?? false;
                Rect actionRow = list.GetRect(28f);
                Rect coopBtnRect = actionRow.LeftHalf().ContractedBy(2f, 0f);
                if (Widgets.ButtonText(coopBtnRect, coopOpen ? RimText.Get("共管：已开放") : RimText.Get("共管：已关闭")))
                    RimSphereRuntime.ToggleLocalCoopOpen();
                TooltipHandler.TipRegion(coopBtnRect, RimText.Get("开放后好友可申请加入并共同操作本基地。"));
                if (Widgets.ButtonText(actionRow.RightHalf().ContractedBy(2f, 0f),
                        Combat.RaidAidManager.IsLocalHelpActive ? RimText.Get("取消求援（求援中）") : RimText.Get("发起求援")))
                    RimSphereRuntime.BroadcastRaidHelp();
                list.Gap(6f);
                int blockedCount = CoopAccess.BlockedCount;
                Rect blockBtnRect = list.GetRect(26f).ContractedBy(2f, 0f);
                if (RimSphereRuntime.LocalRole >= PlayerRole.Admin)
                {
                    if (Widgets.ButtonText(blockBtnRect.LeftHalf().ContractedBy(1f, 0f), blockedCount > 0 ? string.Format(RimText.Get("共管黑名单（{0}）"), blockedCount) : RimText.Get("共管黑名单")))
                        CoopAccess.OpenBlocklist();
                    if (Widgets.ButtonText(blockBtnRect.RightHalf().ContractedBy(1f, 0f), RimText.Get("服务器设置")))
                        ServerSettingsDialog.Open();
                }
                else if (Widgets.ButtonText(blockBtnRect, blockedCount > 0 ? string.Format(RimText.Get("共管黑名单（{0}）"), blockedCount) : RimText.Get("共管黑名单")))
                    CoopAccess.OpenBlocklist();
            }
            else if (RimSphereRuntime.LocalRole >= PlayerRole.Admin)
            {
                list.Gap(6f);
                if (Widgets.ButtonText(list.GetRect(26f).ContractedBy(2f, 0f), RimText.Get("服务器设置")))
                    ServerSettingsDialog.Open();
            }

            if (Replica.ReplicaClientManager.HasActiveReplica)
            {
                list.Gap(6f);
                if (Replica.ReplicaClientManager.CanSwitchBetweenHomeAndReplica)
                {
                    bool viewingRep = Replica.ReplicaClientManager.IsViewingReplicaMap;
                    if (Widgets.ButtonText(list.GetRect(28f).ContractedBy(2f, 0f),
                            viewingRep ? RimText.Get("切回自己基地") : RimText.Get("切到支援/共管基地")))
                    {
                        if (viewingRep) Replica.ReplicaClientManager.SwitchToHomeMap();
                        else Replica.ReplicaClientManager.SwitchToReplicaMap();
                    }
                    list.Gap(4f);
                }
                Rect repRow = list.GetRect(28f);
                if (Widgets.ButtonText(repRow.LeftHalf().ContractedBy(2f, 0f), RimText.Get("退出镜像")))
                    Replica.ReplicaClientManager.CloseReplica(notifyServer: true);
                if (Widgets.ButtonText(repRow.RightHalf().ContractedBy(2f, 0f), RimSphereMod.Settings.PinReplicaBanner ? RimText.Get("横条:固定") : RimText.Get("横条:自动")))
                {
                    RimSphereMod.Settings.PinReplicaBanner = !RimSphereMod.Settings.PinReplicaBanner;
                    RimSphereMod.Settings.Write();
                }
            }

            if (Combat.WarClientManager.ActiveBattle != null)
            {
                list.Gap(6f);
                if (Widgets.ButtonText(list.GetRect(28f), RimText.Get("【交战中】边缘撤离部队并结算")))
                    Combat.WarClientManager.RequestRetreatFromActiveBattle();
            }
        }
        _overviewHeight = list.CurHeight + 8f;
        list.End();
        Widgets.EndScrollView();

        // Right: Planet settlements list
        Widgets.DrawMenuSection(right);
        Rect rightInner = right.ContractedBy(10f);
        var activeHomes = SettlementInfoDto.ActiveHomes(RimSphereRuntime.Settlements, RimSphereRuntime.Players,
            RimSphereRuntime.LocalPlayerId, false);
        Widgets.Label(new Rect(rightInner.x, rightInner.y, rightInner.width, 24f), string.Format(RimText.Get("在线殖民地（{0}）"), activeHomes.Count));
        Widgets.DrawLineHorizontal(rightInner.x, rightInner.y + 24f, rightInner.width);

        Rect listRect = new Rect(rightInner.x, rightInner.y + 30f, rightInner.width, rightInner.height - 30f);
        if (activeHomes.Count == 0)
        {
            GUI.color = new Color(0.75f, 0.80f, 0.86f);
            Widgets.Label(listRect, RimText.Get("暂无在线殖民地。"));
            GUI.color = Color.white;
            return;
        }

        Rect view = new Rect(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, activeHomes.Count * 32f));
        Widgets.BeginScrollView(listRect, ref _coloniesScroll, view);
        float y = 0f;
        bool isAdmin = RimSphereRuntime.LocalRole >= PlayerRole.Admin;
        foreach (var s in activeHomes)
        {
            bool isMine = string.Equals(s.OwnerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
            bool ownerOnline = RimSphereRuntime.Players.Any(p =>
                p.Online && p.PlayerId == s.OwnerPlayerId && p.HostedHomeKey == s.SettlementKey);
            Rect row = new Rect(0f, y, view.width, 28f);
            string offlineTag = (!isMine && !ownerOnline) ? RimText.Get(" [离线]") : "";
            string raidTag = s.UnderRaid ? RimText.Get(" [遇袭]") : "";
            float labelW = row.width - (isAdmin && !isMine && ownerOnline ? 168f : 112f);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(row.x, row.y, labelW, row.height),
                string.Format(RimText.Get("• {0} ({1}) · {2}人{3}{4}"), s.SettlementName, s.OwnerName, s.ColonistCount, raidTag, offlineTag).Truncate(labelW));
            Text.Anchor = TextAnchor.UpperLeft;

            if (isMine && Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey == s.SettlementKey)
            {
                if (Widgets.ButtonText(new Rect(row.xMax - 84f, row.y + 1f, 84f, 26f), RimText.Get("改名")))
                    ColonyName.OpenEditor();
            }
            else if (!isMine && RimSphereRuntime.IsConnected && ownerOnline)
            {
                bool alreadyViewing = CoopAccess.IsManagingColony(s.SettlementKey) ||
                    (Replica.ReplicaClientManager.HasActiveReplica &&
                     string.Equals(Replica.ReplicaClientManager.ActiveSettlementKey, s.SettlementKey, StringComparison.OrdinalIgnoreCase));
                if (alreadyViewing)
                {
                    bool canToggleHere = !Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica &&
                        Replica.ReplicaClientManager.HasActiveReplica &&
                        string.Equals(Replica.ReplicaClientManager.ActiveSettlementKey, s.SettlementKey, StringComparison.OrdinalIgnoreCase);
                    if (canToggleHere && !Replica.ReplicaClientManager.IsViewingReplicaMap)
                    {
                        Color prevBtn = GUI.color;
                        GUI.color = new Color(0.72f, 1f, 0.84f);
                        if (Widgets.ButtonText(new Rect(row.xMax - 96f, row.y + 1f, 96f, 26f), RimText.Get("切到画面")))
                            Replica.ReplicaClientManager.SwitchToReplicaMap();
                        GUI.color = prevBtn;
                    }
                    else if (canToggleHere && Replica.ReplicaClientManager.CanSwitchBetweenHomeAndReplica)
                    {
                        if (Widgets.ButtonText(new Rect(row.xMax - 96f, row.y + 1f, 96f, 26f), RimText.Get("切回基地")))
                            Replica.ReplicaClientManager.SwitchToHomeMap();
                    }
                    else
                    {
                        string statusLabel = Replica.ReplicaClientManager.IsSilentInspecting
                            ? RimText.Get("隐身巡查中")
                            : CoopAccess.IsManagingColony(s.SettlementKey) ? RimText.Get("共管中") : RimText.Get("观战中");
                        GUI.color = Replica.ReplicaClientManager.IsSilentInspecting
                            ? new Color(0.82f, 0.68f, 1f)
                            : new Color(0.65f, 0.92f, 0.82f);
                        Text.Anchor = TextAnchor.MiddleCenter;
                        Widgets.Label(new Rect(row.xMax - 96f, row.y, 96f, row.height), statusLabel);
                        Text.Anchor = TextAnchor.UpperLeft;
                        GUI.color = Color.white;
                    }
                }
                else if (isAdmin)
                {
                    if (Widgets.ButtonText(new Rect(row.xMax - 156f, row.y + 1f, 74f, 26f), s.CoopOpen ? RimText.Get("共管") : RimText.Get("观察")))
                    {
                        if (s.CoopOpen) RimSphereRuntime.RequestCoopJoin(s.SettlementKey);
                        else Replica.ReplicaClientManager.SubscribeToColony(s.SettlementKey, requestControl: false);
                    }
                    GUI.color = new Color(0.85f, 0.72f, 1f);
                    if (Widgets.ButtonText(new Rect(row.xMax - 78f, row.y + 1f, 78f, 26f), RimText.Get("隐身查")))
                        Replica.ReplicaClientManager.SubscribeToColony(s.SettlementKey, requestControl: false, silentSpectate: true);
                    GUI.color = Color.white;
                }
                else
                {
                    string btnLabel = s.CoopOpen ? RimText.Get("加入共管") : RimText.Get("申请观察");
                    if (Widgets.ButtonText(new Rect(row.xMax - 96f, row.y + 1f, 96f, 26f), btnLabel))
                    {
                        if (s.CoopOpen) RimSphereRuntime.RequestCoopJoin(s.SettlementKey);
                        else Replica.ReplicaClientManager.SubscribeToColony(s.SettlementKey, requestControl: false);
                    }
                }
            }
            y += 32f;
        }
        Widgets.EndScrollView();
    }

    // Keep chat history alongside the online roster.
    private void DrawPlayersAndChatTab(Rect rect)
    {
        Rect left = rect.LeftPart(0.35f).ContractedBy(0f, 2f);
        Rect right = rect.RightPart(0.63f).ContractedBy(0f, 2f);

        // Ensure whisper target stays valid if they disconnect
        if (!string.IsNullOrEmpty(_whisperTargetId) &&
            !RimSphereRuntime.Players.Any(p => p.Online && string.Equals(p.PlayerId, _whisperTargetId, StringComparison.OrdinalIgnoreCase)))
        {
            _whisperTargetId = string.Empty;
            _whisperTargetName = string.Empty;
        }

        // Left: Online players list with ping, permissions & quick whisper
        Widgets.DrawMenuSection(left);
        Rect leftInner = left.ContractedBy(8f);
        Widgets.Label(new Rect(leftInner.x, leftInner.y, leftInner.width, 22f), string.Format(RimText.Get("在线玩家（{0}）"), RimSphereRuntime.Players.Count));
        Widgets.DrawLineHorizontal(leftInner.x, leftInner.y + 23f, leftInner.width);
        Rect pListRect = new Rect(leftInner.x, leftInner.y + 28f, leftInner.width, leftInner.height - 28f);
        Rect pView = new Rect(0f, 0f, pListRect.width - 16f, Math.Max(pListRect.height, RimSphereRuntime.Players.Count * 28f));
        Widgets.BeginScrollView(pListRect, ref _playersScroll, pView);
        float py = 0f;
        foreach (var p in RimSphereRuntime.Players)
        {
            bool selected = !string.IsNullOrEmpty(_whisperTargetId) &&
                string.Equals(p.PlayerId, _whisperTargetId, StringComparison.OrdinalIgnoreCase);
            CoopAccess.DrawPlayer(new Rect(0f, py, pView.width, 26f), p, target =>
            {
                _whisperTargetId = target.PlayerId;
                _whisperTargetName = target.DisplayName;
                _refocusChat = true;
            }, selected);
            py += 28f;
        }
        Widgets.EndScrollView();

        // Right: World & private chat
        if (_chatVersion != ChatAlerts.HistoryVersion)
        {
            _chatVersion = ChatAlerts.HistoryVersion;
            _chatInput = string.Empty;
            _lastDisplayedChat = null;
            _chatScroll = Vector2.zero;
        }
        Widgets.DrawMenuSection(right);
        Rect rightInner = right.ContractedBy(8f);

        // Channel header bar
        Rect chBar = new Rect(rightInner.x, rightInner.y, rightInner.width, 26f);
        bool isWhisper = !string.IsNullOrEmpty(_whisperTargetId);
        Text.Anchor = TextAnchor.MiddleLeft;
        if (isWhisper)
        {
            GUI.color = new Color(0.88f, 0.72f, 1f);
            Widgets.Label(new Rect(chBar.x, chBar.y, chBar.width - 96f, chBar.height), string.Format(RimText.Get("正在私聊：{0}"), _whisperTargetName).Truncate(chBar.width - 96f));
            GUI.color = Color.white;
            if (Widgets.ButtonText(new Rect(chBar.xMax - 88f, chBar.y + 1f, 88f, 24f), RimText.Get("切回全服")))
            {
                _whisperTargetId = string.Empty;
                _whisperTargetName = string.Empty;
                _refocusChat = true;
            }
        }
        else
        {
            GUI.color = new Color(0.76f, 0.90f, 1f);
            Widgets.Label(new Rect(chBar.x, chBar.y, chBar.width, chBar.height), RimText.Get("当前频道：全服聊天  （/w 玩家名 消息，/r 回复私聊）").Truncate(chBar.width));
            GUI.color = Color.white;
        }
        Text.Anchor = TextAnchor.UpperLeft;
        Widgets.DrawLineHorizontal(rightInner.x, chBar.yMax + 2f, rightInner.width);

        Rect chatArea = new Rect(rightInner.x, chBar.yMax + 6f, rightInner.width, rightInner.height - 72f);
        float chatTextWidth = Math.Max(80f, chatArea.width - 18f);
        var chatLines = new List<(string Text, float Height, Color Color)>(RimSphereRuntime.ChatHistory.Count);
        float totalChatH = 6f;
        foreach (var entry in RimSphereRuntime.ChatHistory)
        {
            string body = entry.Channel == ChatChannel.System ? entry.Text.Replace('<', '＜').Replace('>', '＞') : entry.Text;
            string line;
            Color color;
            switch (entry.Channel)
            {
                case ChatChannel.Private:
                    bool sentByMe = !string.IsNullOrEmpty(entry.SenderId) &&
                        string.Equals(entry.SenderId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
                    line = sentByMe
                        ? string.Format(RimText.Get("[私聊 → {0}] {1}"), entry.TargetName, body)
                        : string.Format(RimText.Get("[私聊 ← {0}] {1}"), entry.SenderName, body);
                    color = new Color(0.90f, 0.72f, 1f);
                    break;
                case ChatChannel.Alliance:
                    line = string.Format(RimText.Get("[联盟] {0}: {1}"), entry.SenderName, body);
                    color = new Color(0.68f, 0.95f, 0.78f);
                    break;
                case ChatChannel.System:
                    line = string.Format(RimText.Get("[系统] {0}"), body);
                    color = new Color(0.78f, 0.85f, 0.92f);
                    break;
                default:
                    line = string.Format(RimText.Get("[世界] {0}: {1}"), entry.SenderName, body);
                    color = Color.white;
                    break;
            }
            float h = Math.Max(22f, Text.CalcHeight(line, chatTextWidth) + 2f);
            chatLines.Add((line, h, color));
            totalChatH += h;
        }
        Rect chatView = new Rect(0f, 0f, chatTextWidth, Math.Max(chatArea.height, totalChatH));
        var latest = RimSphereRuntime.ChatHistory.LastOrDefault();
        if (!ReferenceEquals(_lastDisplayedChat, latest) || ChatAlerts.Unread != 0)
        {
            _chatScroll.y = chatView.height - chatArea.height;
            _lastDisplayedChat = latest;
        }
        Widgets.BeginScrollView(chatArea, ref _chatScroll, chatView);
        float cy = 0f;
        foreach (var item in chatLines)
        {
            GUI.color = item.Color;
            Widgets.Label(new Rect(0f, cy, chatView.width, item.Height), item.Text);
            cy += item.Height;
        }
        GUI.color = Color.white;
        Widgets.EndScrollView();
        ChatAlerts.MarkRead();

        Rect inputRow = new Rect(rightInner.x, rightInner.yMax - 32f, rightInner.width, 30f);
        if (GUI.GetNameOfFocusedControl() == ChatField && Event.current.type == EventType.KeyDown &&
            Event.current.keyCode is KeyCode.Return or KeyCode.KeypadEnter)
            AcceptChat();
        GUI.SetNextControlName(ChatField);
        _chatInput = Widgets.TextField(inputRow.LeftPart(0.80f), _chatInput);
        if (_refocusChat)
        {
            GUI.FocusControl(ChatField);
            _refocusChat = false;
        }
        _chatFocused = GUI.GetNameOfFocusedControl() == ChatField;
        if (Widgets.ButtonText(inputRow.RightPart(0.18f), "RimSphere_Send".Translate())) SubmitChat();
    }

    private void DrawSupportTabWrapper(Rect rect)
    {
        Rect subBar = new Rect(rect.x, rect.y, rect.width, 28f);
        float sw = 156f;
        DrawTabButton(new Rect(subBar.x, subBar.y, sw, 26f), RimText.Get("外交与支援"), _supportSubTab == SupportSubTab.Diplomacy, () => _supportSubTab = SupportSubTab.Diplomacy);
        DrawTabButton(new Rect(subBar.x + sw + 6f, subBar.y, sw, 26f), string.Format(RimText.Get("全服交易 ({0})"), RimSphereRuntime.ExchangeOffers.Count), _supportSubTab == SupportSubTab.Exchange, () => _supportSubTab = SupportSubTab.Exchange);

        Rect body = new Rect(rect.x, subBar.yMax + 6f, rect.width, rect.yMax - (subBar.yMax + 6f));
        if (_supportSubTab == SupportSubTab.Exchange) DrawExchangeTab(body);
        else DrawSupportAndDiplomacyTab(body);
    }

    private void DrawStatusTabWrapper(Rect rect)
    {
        Rect subBar = new Rect(rect.x, rect.y, rect.width, 28f);
        float sw = 156f;
        int errCount = RimSphereLog.ErrorCount;
        string logLabel = errCount > 0 ? string.Format(RimText.Get("运行日志 ({0})"), errCount) : RimText.Get("运行日志");

        DrawTabButton(new Rect(subBar.x, subBar.y, sw, 26f), "RimSphere_Tab_ModCheck".Translate(), _statusSubTab == StatusSubTab.ModCompat, () => _statusSubTab = StatusSubTab.ModCompat);
        DrawTabButton(new Rect(subBar.x + sw + 6f, subBar.y, sw, 26f), "RimSphere_Tab_Network".Translate(), _statusSubTab == StatusSubTab.Network, () => _statusSubTab = StatusSubTab.Network);
        GUI.color = errCount > 0 ? new Color(1f, 0.72f, 0.68f) : Color.white;
        DrawTabButton(new Rect(subBar.x + (sw + 6f) * 2f, subBar.y, sw, 26f), logLabel, _statusSubTab == StatusSubTab.Logs, () => _statusSubTab = StatusSubTab.Logs);
        GUI.color = Color.white;

        Rect body = new Rect(rect.x, subBar.yMax + 6f, rect.width, rect.yMax - (subBar.yMax + 6f));
        switch (_statusSubTab)
        {
            case StatusSubTab.ModCompat: DrawMultiModTab(body); break;
            case StatusSubTab.Network: DrawNetworkTab(body); break;
            case StatusSubTab.Logs: DrawLogsTab(body); break;
        }
    }

    // Present actions available for the current relationship.
    private void DrawSupportAndDiplomacyTab(Rect rect)
    {
        Widgets.DrawMenuSection(rect);
        Rect inner = rect.ContractedBy(10f);
        var away = Transfer.PawnTransferService.GetAwayPawns();
        var guests = Transfer.PawnTransferService.GetHostedGuests();

        Rect view = new Rect(0f, 0f, inner.width - 16f, Math.Max(inner.height, (RimSphereRuntime.Settlements.Count + away.Count + guests.Count + 8) * 32f));
        Widgets.BeginScrollView(inner, ref _supportScroll, view);
        float y = 0f;

        bool isPureCoop = RimSphereRuntime.ActiveMode == PlayMode.PureCoop ||
            Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica;

        Widgets.Label(new Rect(0f, y, view.width - 265f, 24f), RimText.Get("【跨殖民地和平/敌对、载具支援/进攻与俘虏赎回】"));
        if (!isPureCoop)
        {
            bool helpOn = Combat.RaidAidManager.IsLocalHelpActive;
            Color prevHelpColor = GUI.color;
            if (helpOn) GUI.color = new Color(1f, 0.85f, 0.55f);
            if (Widgets.ButtonText(new Rect(view.width - 258f, y, 118f, 24f), helpOn ? RimText.Get("取消求援（求援中）") : RimText.Get("发起求援")))
                Combat.RaidAidManager.SetLocalHelpActive(!helpOn);
            GUI.color = prevHelpColor;
        }
        if (!isPureCoop && Widgets.ButtonText(new Rect(view.width - 135f, y, 130f, 24f), string.Format(RimText.Get("俘虏赎回 ({0})"), Combat.WarClientManager.OpenRansoms.Count)))
            Find.WindowStack.Add(new Dialog_PrisonerRansoms());
        y += 28f;

        if (isPureCoop)
        {
            GUI.color = new Color(1f, 0.88f, 0.55f);
            Widgets.Label(new Rect(0f, y, view.width, 24f), RimText.Get("当前为纯共管模式（无独立殖民地），不支持跨殖民地外交、派兵支援、宣战或俘虏赎回。"));
            GUI.color = Color.white;
            y += 28f;
        }
        else
        {
            bool pvpOn = RimSphereRuntime.ServerAllowPvpWar;
            Rect modeBar = new(0f, y, view.width, 28f);
            Widgets.DrawBoxSolid(modeBar, pvpOn ? new Color(0.32f, 0.14f, 0.14f, 0.72f) : new Color(0.12f, 0.28f, 0.20f, 0.72f));
            Color prevBarC = GUI.color;
            GUI.color = pvpOn ? new Color(1f, 0.74f, 0.66f) : new Color(0.70f, 0.96f, 0.82f);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(8f, y, view.width - 156f, 28f),
                pvpOn
                    ? RimText.Get("当前服务器：敌对模式（允许空投/穿梭机互相进攻，求援殖民地仍可支援）")
                    : RimText.Get("当前服务器：和平模式（禁止玩家间进攻，仅支持求援支援与物资运送）"));
            if (RimSphereRuntime.LocalRole >= PlayerRole.Admin)
            {
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = pvpOn ? new Color(0.78f, 1f, 0.86f) : new Color(1f, 0.76f, 0.68f);
                if (Widgets.ButtonText(new Rect(view.width - 144f, y + 2f, 138f, 24f), pvpOn ? RimText.Get("切换为和平模式") : RimText.Get("开启敌对模式")))
                {
                    RimSphereRuntime.Transport.Send(new AdminCommandPacket
                    {
                        RequestId = "pvp_" + Guid.NewGuid().ToString("N")[..8],
                        CommandLine = pvpOn ? "/pvp off" : "/pvp on"
                    });
                }
            }
            else
            {
                GUI.color = new Color(0.78f, 0.82f, 0.86f);
                Text.Anchor = TextAnchor.MiddleRight;
                Widgets.Label(new Rect(view.width - 148f, y, 140f, 28f), RimText.Get("由服务器全局控制"));
            }
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = prevBarC;
            y += 34f;
        }

        bool serverPvp = RimSphereRuntime.ServerAllowPvpWar;
        foreach (var s in RimSphereRuntime.Settlements)
        {
            if (string.Equals(s.OwnerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase)) continue;
            bool coManaging = CoopAccess.IsManagingColony(s.SettlementKey) ||
                string.Equals(Replica.ReplicaClientManager.ActiveSettlementKey, s.SettlementKey, StringComparison.OrdinalIgnoreCase);
            string helpTag = s.UnderRaid ? RimText.Get("[求援中] ") : "";

            Rect row = new Rect(0f, y, view.width, 28f);
            Color prevRowColor = GUI.color;
            if (s.UnderRaid) GUI.color = new Color(1f, 0.88f, 0.58f);
            else if (serverPvp) GUI.color = new Color(1f, 0.78f, 0.72f);
            Widgets.Label(row.LeftPart(0.38f), string.Format(RimText.Get("{0}{1} ({2}) · {3}人"), helpTag, s.SettlementName, s.OwnerName, s.ColonistCount));
            GUI.color = prevRowColor;

            float bx = row.x + row.width * 0.40f;
            if (isPureCoop)
            {
                GUI.color = new Color(0.75f, 0.82f, 0.9f);
                Widgets.Label(new Rect(bx, y, row.width * 0.58f, 26f), coManaging ? RimText.Get("[共同共管中]") : RimText.Get("[仅可浏览]"));
                GUI.color = Color.white;
                y += 32f;
                continue;
            }
            if (coManaging)
            {
                bool canToggleHere = !Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica &&
                    Replica.ReplicaClientManager.HasActiveReplica &&
                    string.Equals(Replica.ReplicaClientManager.ActiveSettlementKey, s.SettlementKey, StringComparison.OrdinalIgnoreCase);
                if (canToggleHere)
                {
                    bool viewingRep = Replica.ReplicaClientManager.IsViewingReplicaMap;
                    if (Widgets.ButtonText(new Rect(bx, y, 86f, 26f), viewingRep ? RimText.Get("切回基地") : RimText.Get("切到画面")))
                    {
                        if (viewingRep) Replica.ReplicaClientManager.SwitchToHomeMap();
                        else Replica.ReplicaClientManager.SwitchToReplicaMap();
                    }
                    bx += 94f;
                }
                GUI.color = new Color(0.65f, 0.92f, 0.82f);
                Widgets.Label(new Rect(bx, y, Math.Max(80f, row.xMax - bx), 26f), RimText.Get("[共管中 · 不可进攻]"));
                GUI.color = Color.white;
                y += 32f;
                continue;
            }

            if (Widgets.ButtonText(new Rect(bx, y, 92f, 26f), RimText.Get("定位基地")))
                Dialog_RaidReinforce.TryLocateSettlementOnWorld(s.SettlementKey, s.SettlementName);
            bx += 100f;

            string statusText;
            Color statusColor;
            if (serverPvp && s.UnderRaid)
            {
                statusText = RimText.Get("求援中 · 世界发射可支援或进攻");
                statusColor = new Color(1f, 0.84f, 0.58f);
            }
            else if (serverPvp)
            {
                statusText = RimText.Get("敌对模式（世界发射可进攻）");
                statusColor = new Color(1f, 0.72f, 0.65f);
            }
            else if (s.UnderRaid)
            {
                statusText = RimText.Get("求援中（世界发射可支援）");
                statusColor = new Color(0.70f, 1f, 0.82f);
            }
            else
            {
                statusText = RimText.Get("和平模式（仅可运物资）");
                statusColor = new Color(0.72f, 0.78f, 0.84f);
            }
            GUI.color = statusColor;
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(new Rect(bx, y, Math.Max(80f, row.xMax - bx), 26f), statusText);
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;

            y += 32f;
        }

        y += 10f;
        Widgets.Label(new Rect(0f, y, view.width, 24f), string.Format(RimText.Get("【我派出去的小人（{0} 人）】"), away.Count));
        y += 28f;
        foreach (var group in away.GroupBy(a => a.TargetSettlementKey, StringComparer.OrdinalIgnoreCase))
        {
            string names = string.Join("、", group.Select(a => a.DisplayName));
            string stlName = group.First().TargetColonyName;
            bool hostCanCtrl = group.Any(a => a.HostCanControl);
            string ctrlTag = hostCanCtrl ? RimText.Get("共控：已开") : RimText.Get("仅我方");
            Rect row = new Rect(0f, y, view.width, 28f);
            Widgets.Label(row.LeftPart(0.42f), $"• 「{stlName}」（{ctrlTag}）：{names}".Truncate(row.width * 0.42f));
            float rx = row.x + row.width * 0.43f;
            if (Widgets.ButtonText(new Rect(rx, y, 76f, 26f), RimText.Get("切到画面")))
                Replica.ReplicaClientManager.SwitchToOrSubscribe(group.Key, requestControl: true);
            rx += 82f;
            if (Widgets.ButtonText(new Rect(rx, y, 80f, 26f), hostCanCtrl ? RimText.Get("关闭共控") : RimText.Get("开启共控")))
                Transfer.PawnTransferService.SetAwayHostCanControl(group.Key, !hostCanCtrl);
            rx += 86f;
            if (Widgets.ButtonText(new Rect(rx, y, 76f, 26f), RimText.Get("召回回家")))
                Transfer.PawnTransferService.RequestRecallAwayPawns(group.Key, emergencyOffline: false);
            rx += 82f;
            if (Widgets.ButtonText(new Rect(rx, y, 78f, 26f), RimText.Get("离线强召")))
                Transfer.PawnTransferService.RequestRecallAwayPawns(group.Key, emergencyOffline: true);
            y += 32f;
        }

        y += 10f;
        Widgets.Label(new Rect(0f, y, view.width, 24f), string.Format(RimText.Get("【正在我家支援的盟友小人（{0} 人）】"), guests.Count));
        y += 28f;
        foreach (var group in guests.GroupBy(g => g.OwnerPlayerId, StringComparer.OrdinalIgnoreCase))
        {
            string ownerName = group.First().OwnerName;
            bool canCtrl = group.Any(g => g.HostCanControl);
            string ctrlTag = canCtrl ? RimText.Get("共同操控中") : RimText.Get("仅原主操控");
            Rect row = new Rect(0f, y, view.width, 28f);
            Widgets.Label(row.LeftPart(0.70f), string.Format(RimText.Get("• 来自 {0} 的 {1} 名小人（{2}）"), ownerName, group.Count(), ctrlTag));
            if (Widgets.ButtonText(row.RightPart(0.26f), RimText.Get("全部送回")))
                Transfer.PawnTransferService.SendGuestsBackToOwner(group.Key);
            y += 32f;
        }

        Widgets.EndScrollView();
    }

    // Show available orders and their settlement controls.
    private void DrawExchangeTab(Rect rect)
    {
        Widgets.DrawMenuSection(rect);
        Rect inner = rect.ContractedBy(10f);
        bool home = Transfer.ExchangeLedger.LocalMap(Find.CurrentMap);
        string hint = Transfer.ExchangeLedger.PendingHint;
        bool canAct = home && hint.Length == 0;
        Rect top = new(inner.x, inner.y, inner.width, 34f);
        if (Widgets.ButtonText(new Rect(top.x, top.y, 152f, top.height), RimText.Get("挂单出售／赠送"), active: canAct))
            Find.WindowStack.Add(new Dialog_PostExchangeOffer());
        if (Widgets.ButtonText(new Rect(top.xMax - 110f, top.y, 110f, top.height), RimText.Get("物流记录")))
            Find.WindowStack.Add(new Dialog_Shipments());
        string prompt = hint.Length > 0 ? hint : !home ? RimText.Get("请切回自己的基地进行交易。") : RimText.Get("买家用信标白银支付，签收后结算。");
        Rect description = new(top.x + 164f, top.y + 4f, top.width - 284f, 28f);
        Widgets.Label(description, prompt.Truncate(description.width));
        TooltipHandler.TipRegion(description, prompt);

        Rect listRect = new(inner.x, top.yMax + 10f, inner.width, inner.height - 44f);
        var offers = RimSphereRuntime.ExchangeOffers;
        if (offers.Count == 0)
        {
            Widgets.Label(listRect, RimText.Get("暂无公开挂单或发给你的定向交易。"));
            return;
        }
        Rect view = new(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, offers.Count * 60f));
        Widgets.BeginScrollView(listRect, ref _exchangeScroll, view);
        float y = 0f;
        foreach (var offer in offers)
        {
            bool mine = string.Equals(offer.SellerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);
            Rect row = new(0f, y, view.width, 56f);
            Widgets.DrawLightHighlight(row);
            var button = new Rect(row.xMax - 134f, y + 10f, 128f, 36f);
            float width = button.x - 14f;
            string scope = offer.TargetPlayerId.Length == 0 ? RimText.Get("公开") :
                mine ? string.Format(RimText.Get("仅限 {0}"), offer.TargetPlayerId) : RimText.Get("指定给你");
            string info = $"{offer.SellerName}    {scope}    {(offer.PriceSilver > 0 ? string.Format(RimText.Get("{0} 银"), offer.PriceSilver) : RimText.Get("赠送"))}";
            Widgets.Label(new Rect(7f, y + 2f, width, 26f), offer.Summary.Truncate(width));
            Widgets.Label(new Rect(7f, y + 28f, width, 26f), info.Truncate(width));
            TooltipHandler.TipRegion(row.LeftPart(.70f), string.Format(RimText.Get("{0}\n{1}\n估值 {2} 银"), offer.Summary, info, offer.MarketValue));
            if (mine)
            {
                if (Widgets.ButtonText(button, RimText.Get("撤回挂单"), active: canAct))
                    RimSphereRuntime.Transport.Send(new ExchangeCancelPacket { OfferId = offer.OfferId });
            }
            else
            {
                string action = offer.PriceSilver > 0 ? string.Format(RimText.Get("购买 {0} 银"), offer.PriceSilver) : RimText.Get("领取赠送");
                if (Widgets.ButtonText(button, action, active: canAct))
                {
                    string note = offer.PawnUid.Length > 0 ? RimText.Get("\n角色将永久加入你的基地，保留原身份。") : "";
                    Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                        $"{offer.SellerName}\n{offer.Summary}\n{action}{note}",
                        () => Transfer.PawnTransferService.BuyExchangeOffer(offer)));
                }
            }
            y += 60f;
        }
        Widgets.EndScrollView();
    }

    private void DrawMultiModTab(Rect rect)
    {
        Widgets.DrawMenuSection(rect);
        Rect inner = rect.ContractedBy(10f);
        var mods = MultiModScanner.CaptureActiveMods();
        int coreCount = mods.Count(m => m.Category != ModCategory.ClientOptional);
        int optCount = mods.Count(m => m.Category == ModCategory.ClientOptional);

        bool isAdminHere = RimSphereRuntime.IsConnected && RimSphereRuntime.LocalRole >= PlayerRole.Admin;
        var hostMismatch = RimSphereRuntime.LastHostModMismatch;
        float rightBtnsW = (isAdminHere ? 140f : 0f) + (hostMismatch != null ? 150f : 0f);
        Widgets.Label(new Rect(inner.x, inner.y, inner.width - rightBtnsW, 48f),
            string.Format(RimText.Get("已启用 {0} 个模组，其中 {1} 个需要和房主一致，另外 {2} 个可以各自选择。\n"), mods.Count, coreCount, optCount) +
            RimText.Get("加入失败时，先和房主核对下方标为「核心内容」的模组及其加载顺序。"));
        float bx = inner.xMax;
        if (isAdminHere)
        {
            bx -= 130f;
            if (Widgets.ButtonText(new Rect(bx, inner.y + 6f, 130f, 32f), RimText.Get("服务器模组设置")))
                ServerSettingsDialog.Open();
            bx -= 10f;
        }
        if (hostMismatch is { } mm)
        {
            bx -= 140f;
            if (Widgets.ButtonText(new Rect(bx, inner.y + 6f, 140f, 32f), RimText.Get("一键对齐房主模组")))
                Find.WindowStack?.Add(new Dialog_ModMismatch(mm.Reason, mm.HostMods, mm.BlockedMods, targetLabel: RimText.Get("房主")));
        }

        Rect listRect = new Rect(inner.x, inner.y + 54f, inner.width, inner.height - 54f);
        Rect view = new Rect(0f, 0f, listRect.width - 16f, Math.Max(listRect.height, mods.Count * 22f));
        Widgets.BeginScrollView(listRect, ref _modScroll, view);
        float y = 0f;
        foreach (var m in mods)
        {
            string tag = m.Category switch
            {
                ModCategory.OfficialDlc => "[DLC]",
                ModCategory.ClientOptional => RimText.Get("[可选]"),
                _ => RimText.Get("[核心内容]")
            };
            Widgets.Label(new Rect(0f, y, view.width, 22f), $"{m.LoadOrderIndex + 1:000}. {tag} {m.Name} ({m.PackageId})");
            y += 22f;
        }
        Widgets.EndScrollView();
    }

    // Display movement delivery separately from connection latency.
    private void DrawNetworkTab(Rect rect)
    {
        Widgets.DrawMenuSection(rect);
        Rect inner = rect.ContractedBy(14f);
        var t = RimSphereRuntime.Transport.Telemetry;

        var list = new Listing_Standard();
        list.Begin(inner);
        Text.Font = GameFont.Medium;
        list.Label(RimText.Get("星环共境 — 网络状况"));
        Text.Font = GameFont.Small;
        list.GapLine();

        list.Label(string.Format(RimText.Get("本机服务端状态：{0}"), (RimSphereRuntime.LocalServerRunning ? string.Format(RimText.Get("运行中（监听 {0}）"), RimSphereRuntime.LocalServerListenAddress) : RimText.Get("未运行"))));
        if (RimSphereRuntime.LocalServerRunning && !RimSphereRuntime.IsConnected)
        {
            list.Label(RimText.Get("连接状态：本机服务端已启动，正在自动连接本机..."));
            if (Widgets.ButtonText(list.GetRect(28f), RimText.Get("立即连接本机")))
                RimSphereRuntime.Connect(RimSphereRuntime.GetHostLocalConnectAddress(), RimSphereMod.Settings.PlayerName, string.Empty, PlayMode.Independent);
        }
        else
        {
            list.Label(RimSphereRuntime.IsConnected ? string.Format(RimText.Get("在线　{0}　{1}"), RimSphereRuntime.DisplayEndpoint, RimSphereRuntime.Transport.Route) : RimText.Get("未连接"));
        }

        if (RimSphereRuntime.IsConnected && RimSphereRuntime.Players.Count <= 1)
        {
            GUI.color = new Color(0.8f, 0.92f, 1f);
            list.Label(RimText.Get("目前只有你在线。好友加入后，这里会显示联机产生的流量。"));
            GUI.color = Color.white;
        }

        list.Label(string.Format(RimText.Get("往返延迟 {0} ms　本次最高 {1} ms"), RimSphereRuntime.Transport.PingMs, RimSphereRuntime.Transport.PeakPingMs));
        list.Label(string.Format(RimText.Get("上传 {0}　累计发送 {1}"), BandwidthTracker.FormatRate(t.SentBytesPerSec), BandwidthTracker.FormatMegabytes(t.TotalWireSent)));
        list.Label(string.Format(RimText.Get("下载 {0}　累计接收 {1}"), BandwidthTracker.FormatRate(t.RecvBytesPerSec), BandwidthTracker.FormatMegabytes(t.TotalWireReceived)));
        list.Label(string.Format(RimText.Get("本机发送时合并 {0} 次移动，跳过 {1} 次过时更新"), BandwidthTracker.FormatCount(t.CoalescedReplicaFrames), BandwidthTracker.FormatCount(t.DroppedStaleReplicaFrames)));
        if (Replica.ReplicaHostSampler.IsSamplingAny)
        {
            string mode = !RimSphereMod.Settings.EnableViewportCache ? RimText.Get("关闭") :
                Replica.ReplicaHostSampler.HasCameraCoverage ? RimText.Get("开启") : RimText.Get("全图更新");
            list.Label(string.Format(RimText.Get("视野缓存　{0}　已省去 {1} 次远处位置更新"), mode, BandwidthTracker.FormatCount(Replica.ReplicaHostSampler.ReducedPositions)));
        }
        if (Replica.ReplicaClientManager.HasActiveReplica)
        {
            var clock = Replica.ReplicaClientManager.Playback;
            list.Label(RimText.Get("本机视野缓存　") + Replica.ReplicaClientManager.ViewportStatus);
            var inbox = Replica.ReplicaClientManager.Inbox;
            string link = Replica.ReplicaClientManager.UsingPreview ? RimText.Get("UDP 快传中") :
                RimSphereRuntime.Transport.MotionAvailable ? RimText.Get("UDP 就绪") : RimText.Get("使用主连接");
            list.Label(string.Format(RimText.Get("UDP 快传入口　{0}"), RimSphereRuntime.Transport.MotionRoute));
            list.Label(string.Format(RimText.Get("人物移动　{0}　最近更新间隔　房主 {1:0} ms　本机 {2:0} ms"), link, clock.HostIntervalMs, clock.LastIntervalMs));
            list.Label(string.Format(RimText.Get("人物移动方式　沿路线 {0}　按坐标 {1}"), BandwidthTracker.FormatCount(Replica.ReplicaClientManager.RouteCount), BandwidthTracker.FormatCount(Replica.ReplicaClientManager.CoordinateCount)));
            list.Label(string.Format(RimText.Get("主连接处理前等待 {0} ms　快传最近间隔 {1} ms"), inbox.QueueMs, Replica.ReplicaClientManager.LastPreviewGap));
            list.Label(string.Format(RimText.Get("快传收到 {0} 次　本机合并 {1} 次移动　跳过 {2} 次过时画面"), BandwidthTracker.FormatCount(Replica.ReplicaClientManager.PreviewCount), BandwidthTracker.FormatCount(inbox.Coalesced), BandwidthTracker.FormatCount(inbox.Retired)));
        }
        list.Gap(12f);
        list.Label(RimText.Get("快传只用于人物位置，不可用时会自动使用主连接。流量只统计本次联机。"));
        list.End();
    }

    private void DrawLogsTab(Rect rect)
    {
        Widgets.DrawMenuSection(rect);
        DrawLogsContent(rect.ContractedBy(10f), ref _logScroll);
    }

    // Filter the runtime log without changing stored entries.
    public static void DrawLogsContent(Rect inner, ref Vector2 scroll)
    {
        var snapshot = RimSphereLog.GetSnapshot();
        int errCount = snapshot.Count(e => e.Level == "ERR");

        Rect topBar = new Rect(inner.x, inner.y, inner.width, 30f);
        Text.Anchor = TextAnchor.MiddleLeft;
        Widgets.Label(new Rect(topBar.x, topBar.y, Math.Max(80f, topBar.width - 344f), topBar.height),
            string.Format(RimText.Get("共 {0} 条记录（错误 {1} 条）｜ 包含客户端与内嵌服务端日志"), snapshot.Count, errCount));
        Text.Anchor = TextAnchor.UpperLeft;

        bool verbose = RimSphereMod.Settings.VerboseDiagnosticLogs;
        bool nextVerbose = verbose;
        Widgets.CheckboxLabeled(new Rect(topBar.xMax - 336f, topBar.y + 3f, 90f, 24f), RimText.Get("详细日志"), ref nextVerbose);
        if (nextVerbose != verbose)
        {
            RimSphereMod.Settings.VerboseDiagnosticLogs = nextVerbose;
            RimSphereMod.Settings.Write();
        }

        if (Widgets.ButtonText(new Rect(topBar.xMax - 238f, topBar.y + 1f, 134f, 26f), RimText.Get("复制全部日志")))
        {
            GUIUtility.systemCopyBuffer = RimSphereLog.FormatAllForCopy();
            Messages.Message(RimText.Get("已复制全部运行日志到剪贴板，可直接粘贴发送！"), MessageTypeDefOf.PositiveEvent, false);
        }

        if (Widgets.ButtonText(new Rect(topBar.xMax - 96f, topBar.y + 1f, 92f, 26f), RimText.Get("清空日志")))
        {
            RimSphereLog.Clear();
            return;
        }

        Rect listRect = new Rect(inner.x, topBar.yMax + 8f, inner.width, Math.Max(40f, inner.height - 38f));
        Widgets.DrawBoxSolid(listRect, new Color(0.05f, 0.06f, 0.08f, 0.90f));
        Rect padRect = listRect.ContractedBy(4f);
        float textWidth = Math.Max(100f, padRect.width - 18f);

        GameFont prevFont = Text.Font;
        Color prevColor = GUI.color;
        try
        {
            Text.Font = GameFont.Tiny;
            if (snapshot.Count == 0)
            {
                Widgets.Label(padRect, RimText.Get("暂无日志记录。"));
                return;
            }

            var lines = new List<(string Text, float Height, Color Color)>(snapshot.Count);
            float totalH = 6f;
            foreach (var e in snapshot)
            {
                string msg = e.Count > 1 ? $"{e.Message}（×{e.Count}）" : e.Message;
                string line = $"[{e.Timestamp}] [{e.Level}] [{e.Source}] {msg}";
                float h = Math.Max(18f, Text.CalcHeight(line, textWidth) + 2f);
                Color color = e.Level == "ERR" ? new Color(1f, 0.55f, 0.52f)
                            : e.Level == "WARN" ? new Color(1f, 0.85f, 0.45f)
                            : e.Source == "SERVER" ? new Color(0.68f, 0.95f, 0.74f)
                            : new Color(0.90f, 0.94f, 0.98f);
                lines.Add((line, h, color));
                totalH += h;
            }

            Rect view = new Rect(0f, 0f, textWidth, Math.Max(padRect.height, totalH));
            Widgets.BeginScrollView(padRect, ref scroll, view);
            float y = 0f;
            foreach (var item in lines)
            {
                GUI.color = item.Color;
                Widgets.Label(new Rect(0f, y, view.width, item.Height), item.Text);
                y += item.Height;
            }
            Widgets.EndScrollView();
        }
        finally
        {
            Text.Font = prevFont;
            GUI.color = prevColor;
        }
    }
}
