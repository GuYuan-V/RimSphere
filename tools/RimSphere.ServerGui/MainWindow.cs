using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RimSphere.Protocol;
using RimSphere.Server;

namespace RimSphere.ServerGui;

internal sealed class MainWindow : Window
{
    private readonly string _configPath;
    private ServerConfig _config;
    private RimSphereServerHost? _host;
    private readonly DispatcherTimer _refreshTimer;

    private readonly TextBlock _statusBadge = new() { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold };
    private readonly Button _toggleBtn = new() { Content = "启动服务端", Width = 110, Height = 32 };
    private readonly Button _saveBtn = new() { Content = "保存配置", Width = 94, Height = 32 };
    private readonly Button _importBtn = new() { Content = "导入配置", Width = 94, Height = 32 };
    private readonly Button _exportBtn = new() { Content = "导出配置", Width = 94, Height = 32 };
    private readonly TextBlock _requiredModsSummary = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

    private readonly TextBox _serverNameBox = new();
    private readonly TextBox _serverDescBox = new();
    private readonly TextBox _bindAddrBox = new();
    private readonly TextBox _portBox = new();
    private readonly TextBox _maxPlayersBox = new();
    private readonly TextBox _passwordBox = new() { PasswordChar = '*' };
    private readonly CheckBox _lanCheck = new() { Content = "局域网发现" };
    private readonly CheckBox _advertisePublicCheck = new() { Content = "公开到公网服务器列表" };
    private readonly TextBox _publicAddressBox = new() { PlaceholderText = "例如 play.example.com 或服务器 IP" };
    private readonly TextBox _directoryUrlBox = new() { PlaceholderText = "例如 http://list.example.com:25672（留空仅使用本机目录）" };
    private readonly CheckBox _hostDirectoryCheck = new() { Content = "本机同时运行目录服务" };
    private readonly TextBox _directoryPortBox = new();
    private readonly CheckBox _webPanelCheck = new() { Content = "启用 Web 管理面板" };
    private readonly TextBox _webPanelPortBox = new();
    private readonly TextBox _webPanelUserBox = new();
    private long _shownAccountRevision = -1;
    private readonly TextBox _webPanelPassBox = new() { PasswordChar = '*', PlaceholderText = "留空首次启动自动生成随机密码" };
    private readonly CheckBox _blockDevCheck = new() { Content = "禁止普通玩家使用开发者模式" };
    private readonly CheckBox _allowPvpCheck = new() { Content = "全局敌对模式（允许玩家间互相进攻）" };
    private readonly CheckBox _enforceModsCheck = new() { Content = "核对核心模组（共管时与房主比对）" };
    private readonly CheckBox _orderCheck = new() { Content = "要求加载顺序一致" };
    private readonly CheckBox _autoOptCheck = new() { Content = "放行纯 UI / 汉化模组" };
    private readonly CheckBox _exemptAdminCheck = new() { Content = "管理员豁免禁用检查" };
    private readonly TextBox _cooldownBox = new();
    private readonly TextBox _protHoursBox = new();
    private readonly TextBox _warPrepBox = new();
    private readonly TextBlock _worldStatusText = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button _resetWorldBtn = new() { Content = "清空世界存档", MinWidth = 128 };
    private long _resetConfirmUntilMs;
    private readonly Dictionary<string, ModDescriptor> _knownMods = new(StringComparer.OrdinalIgnoreCase);

    private readonly ObservableCollection<string> _blockedMods = new();
    private readonly ObservableCollection<string> _allowMods = new();
    private readonly ObservableCollection<string> _adminIds = new();
    private sealed record AdminRow(string Id, string Name)
    {
        public override string ToString() => $"{(Name.Length == 0 ? "尚未登录" : Name)}    ·    {Id}";
    }
    private readonly ObservableCollection<AdminRow> _adminRows = new();
    private readonly ListBox _blockedList = new() { Height = 150 };
    private readonly ListBox _allowList = new() { Height = 130 };
    private readonly ListBox _adminList = new() { Height = 110 };
    private readonly TextBox _banInput = new() { PlaceholderText = "输入要禁用的 PackageId，点击「添加禁用」" };
    private readonly TextBox _allowInput = new() { PlaceholderText = "输入允许的纯客户端 PackageId" };
    private readonly TextBox _adminInput = new() { PlaceholderText = "输入管理员 SteamID64 或 PlayerId" };

    private readonly ObservableCollection<PlayerItem> _players = new();
    private readonly ListBox _playerList = new() { Height = 170 };
    private readonly ObservableCollection<PlayerItem> _monitorPlayers = new();
    private readonly ListBox _monitorPlayerList = new() { Height = 210 };
    private readonly ObservableCollection<string> _monitorColonies = new();
    private readonly ListBox _monitorColonyList = new() { Height = 120 };
    private readonly TextBlock _kpiText = new() { Text = "服务端未启动", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _chatLogBox = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 210 };
    private readonly TextBox _chatInputBox = new() { PlaceholderText = "输入要发送到游戏的聊天或公告..." };
    private readonly TextBox _logBox = new() { IsReadOnly = true, AcceptsReturn = true, FontFamily = new FontFamily("Consolas, Monospace"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _cmdBox = new() { PlaceholderText = "输入管理命令，例如 /status、/reset-token <id>、/modban add <PackageId>、/devmode off" };
    private readonly List<string> _logLines = new();

    private sealed record PlayerItem(string PlayerId, string Summary)
    {
        public override string ToString() => Summary;
    }

    public MainWindow()
    {
        Title = "星环共境服务端管理器 v0.1.9 (RimSphere Server GUI)";
        Width = 940;
        Height = 680;
        MinWidth = 780;
        MinHeight = 560;

        string baseDir = AppContext.BaseDirectory;
        _configPath = Path.Combine(baseDir, "server.json");
        string examplePath = Path.Combine(baseDir, "server.example.json");
        if (!File.Exists(_configPath) && File.Exists(examplePath))
            File.Copy(examplePath, _configPath);
        _config = ServerConfig.LoadOrCreate(_configPath);

        _blockedList.ItemsSource = _blockedMods;
        _allowList.ItemsSource = _allowMods;
        _adminList.ItemsSource = _adminRows;
        _adminIds.CollectionChanged += (_, _) =>
        {
            if (_host == null) RefreshAdminLabels();
        };
        _playerList.ItemsSource = _players;
        _monitorPlayerList.ItemsSource = _monitorPlayers;
        _monitorColonyList.ItemsSource = _monitorColonies;

        _toggleBtn.Click += (_, _) => ToggleServer();
        _saveBtn.Click += (_, _) => SaveConfigFromUi(applyLive: true);
        _importBtn.Click += async (_, _) => await ImportConfigAsync();
        _exportBtn.Click += async (_, _) => await ExportConfigAsync();

        Content = BuildLayout();
        LoadConfigToUi();
        UpdateStatus();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += (_, _) => RefreshPlayersAndStatus();
        _refreshTimer.Start();

        Closing += (_, _) => StopServer();
    }

    private Control BuildLayout()
    {
        var root = new DockPanel { Margin = new Thickness(12) };

        var header = new Border
        {
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 10),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#1F2633")),
            Child = new DockPanel
            {
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        [DockPanel.DockProperty] = Dock.Right,
                        Children = { _importBtn, _exportBtn, _saveBtn, _toggleBtn }
                    },
                    new StackPanel
                    {
                        Spacing = 2,
                        Children =
                        {
                            new TextBlock { Text = "星环共境服务端管理器 v0.1.9", FontSize = 18, FontWeight = FontWeight.Bold },
                            _statusBadge
                        }
                    }
                }
            }
        };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "运行监控与聊天", Content = BuildMonitorTab() });
        tabs.Items.Add(new TabItem { Header = "基础与规则设置", Content = BuildBasicTab() });
        tabs.Items.Add(new TabItem { Header = "模组管控与管理员", Content = BuildModAndAdminTab() });
        tabs.Items.Add(new TabItem { Header = "控制台与日志", Content = BuildConsoleTab() });
        root.Children.Add(tabs);
        return root;
    }

    // Bind the monitor to live server statistics.
    private Control BuildMonitorTab()
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(10) };

        var kpiCard = new Border
        {
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#1F2633")),
            Child = _kpiText
        };
        panel.Children.Add(kpiCard);

        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("1.15*,12,1*") };

        // Left: Live players with ping & bandwidth
        var leftStack = new StackPanel { Spacing = 6 };
        var pHead = new DockPanel();
        var pBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var mGrant = new Button { Content = "设为管理" };
        mGrant.Click += (_, _) =>
        {
            if (_host == null || _monitorPlayerList.SelectedItem is not PlayerItem item) return;
            var (_, msg) = _host.SetPlayerAdminRole(item.PlayerId, true, "GUI");
            AppendLog($"[GUI] {msg}");
            SyncAdminsFromConfig();
            RefreshPlayersAndStatus();
        };
        var mRevoke = new Button { Content = "撤销" };
        mRevoke.Click += (_, _) =>
        {
            if (_host == null || _monitorPlayerList.SelectedItem is not PlayerItem item) return;
            var (_, msg) = _host.SetPlayerAdminRole(item.PlayerId, false, "GUI");
            AppendLog($"[GUI] {msg}");
            SyncAdminsFromConfig();
            RefreshPlayersAndStatus();
        };
        var mKick = new Button { Content = "踢出" };
        mKick.Click += (_, _) =>
        {
            if (_host == null || _monitorPlayerList.SelectedItem is not PlayerItem item) return;
            bool ok = _host.KickPlayer(item.PlayerId, "被管理员从服务端管理器踢出。");
            AppendLog(ok ? $"[GUI] 已踢出 {item.PlayerId}" : $"[GUI] 玩家不在线：{item.PlayerId}");
        };
        pBtns.Children.Add(mGrant);
        pBtns.Children.Add(mRevoke);
        pBtns.Children.Add(mKick);
        DockPanel.SetDock(pBtns, Dock.Right);
        pHead.Children.Add(pBtns);
        pHead.Children.Add(new TextBlock { Text = "在线玩家（延迟 / 流量 / 模组数）", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold });
        leftStack.Children.Add(pHead);
        leftStack.Children.Add(_monitorPlayerList);
        Grid.SetColumn(leftStack, 0);
        split.Children.Add(leftStack);

        // Right: Live chat
        var rightStack = new StackPanel { Spacing = 6 };
        rightStack.Children.Add(new TextBlock { Text = "实时聊天", FontWeight = FontWeight.SemiBold });
        rightStack.Children.Add(_chatLogBox);
        var chatRow = new DockPanel();
        var chatBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(6, 0, 0, 0) };
        var sendChatBtn = new Button { Content = "发送聊天" };
        sendChatBtn.Click += (_, _) => SendGuiChat(announce: false);
        var sendAnnBtn = new Button { Content = "发全服公告" };
        sendAnnBtn.Click += (_, _) => SendGuiChat(announce: true);
        _chatInputBox.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) SendGuiChat(announce: false); };
        chatBtns.Children.Add(sendChatBtn);
        chatBtns.Children.Add(sendAnnBtn);
        DockPanel.SetDock(chatBtns, Dock.Right);
        chatRow.Children.Add(chatBtns);
        chatRow.Children.Add(_chatInputBox);
        rightStack.Children.Add(chatRow);
        Grid.SetColumn(rightStack, 2);
        split.Children.Add(rightStack);

        panel.Children.Add(split);

        panel.Children.Add(new TextBlock { Text = "世界殖民地", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(_monitorColonyList);

        return new ScrollViewer { Content = panel };
    }

    private void SendGuiChat(bool announce)
    {
        if (_host == null) { AppendLog("[GUI] 请先启动服务端。"); return; }
        string txt = (_chatInputBox.Text ?? string.Empty).Trim();
        if (txt.Length == 0) return;
        if (_host.SendServerChat(txt, "服务器", announce))
        {
            _chatInputBox.Text = "";
            RefreshPlayersAndStatus();
        }
    }

    // Present editable room and connection options.
    private Control BuildBasicTab()
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(10) };
        panel.Children.Add(Row("服务器名称", _serverNameBox));
        panel.Children.Add(Row("服务器介绍", _serverDescBox));
        panel.Children.Add(Row("监听地址", _bindAddrBox));
        panel.Children.Add(Row("端口", _portBox));
        panel.Children.Add(Row("最大人数", _maxPlayersBox));
        panel.Children.Add(Row("房间密码（留空无密码）", _passwordBox));
        panel.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        panel.Children.Add(_lanCheck);
        panel.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        panel.Children.Add(new TextBlock { Text = "公网服务器列表", FontWeight = FontWeight.SemiBold });
        panel.Children.Add(_advertisePublicCheck);
        panel.Children.Add(Row("公网地址", _publicAddressBox));
        panel.Children.Add(Row("公网目录地址", _directoryUrlBox));
        panel.Children.Add(_hostDirectoryCheck);
        panel.Children.Add(Row("目录服务端口", _directoryPortBox));
        panel.Children.Add(new TextBlock
        {
            Text = "橙云可用 WSS，需将 /rimsphere 转发到游戏端口。UDP 快传可单独配置 SRV，详见服务端说明。",
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, -2, 0, 2)
        });
        panel.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        panel.Children.Add(new TextBlock { Text = "Web 管理面板", FontWeight = FontWeight.SemiBold });
        var webHeadRow = new DockPanel();
        var openWebBtn = new Button { Content = "打开网页面板", Width = 120 };
        openWebBtn.Click += (_, _) =>
        {
            if (_host == null || _host.BoundWebPanelPort <= 0)
            {
                AppendLog("[GUI] Web 管理面板尚未启动，请先勾选启用并启动服务端。");
                return;
            }
            string url = $"http://127.0.0.1:{_host.BoundWebPanelPort}";
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { AppendLog($"[GUI] 无法自动打开浏览器，请手动访问 {url}（{ex.Message}）"); }
        };
        DockPanel.SetDock(openWebBtn, Dock.Right);
        webHeadRow.Children.Add(openWebBtn);
        webHeadRow.Children.Add(_webPanelCheck);
        panel.Children.Add(webHeadRow);
        panel.Children.Add(Row("Web 面板端口", _webPanelPortBox));
        panel.Children.Add(Row("管理员用户名", _webPanelUserBox));
        panel.Children.Add(Row("管理员密码", _webPanelPassBox));
        panel.Children.Add(_blockDevCheck);
        panel.Children.Add(_allowPvpCheck);
        panel.Children.Add(_enforceModsCheck);
        panel.Children.Add(_orderCheck);
        panel.Children.Add(_autoOptCheck);
        panel.Children.Add(_exemptAdminCheck);
        panel.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        panel.Children.Add(Row("共管申请被拒冷却 (秒)", _cooldownBox));
        panel.Children.Add(Row("新殖民地保护期 (小时)", _protHoursBox));
        panel.Children.Add(Row("宣战备战倒计时 (分钟)", _warPrepBox));
        panel.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        var worldRow = new DockPanel { LastChildFill = true };
        _resetWorldBtn.Click += (_, _) => HandleResetWorldClick();
        DockPanel.SetDock(_resetWorldBtn, Dock.Right);
        worldRow.Children.Add(_resetWorldBtn);
        worldRow.Children.Add(_worldStatusText);
        panel.Children.Add(worldRow);
        panel.Children.Add(new TextBlock
        {
            Text = $"配置文件：{_configPath}",
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap
        });
        return new ScrollViewer { Content = panel };
    }

    // Keep package rules and administrator controls together.
    private Control BuildModAndAdminTab()
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(10) };

        var reqRow = new DockPanel { LastChildFill = true };
        var reqBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 0, 0, 0) };
        var syncReqBtn = new Button { Content = "同步在线玩家核心模组" };
        syncReqBtn.Click += (_, _) =>
        {
            if (_host == null) { AppendLog("[GUI] 请先启动服务端并等待至少一名玩家上线。"); return; }
            var online = _host.GetOnlinePlayersSnapshot();
            if (online.Count == 0) { AppendLog("[GUI] 当前无在线玩家，无法采集模组清单。"); return; }
            var selectedId = (_playerList.SelectedItem as PlayerItem)?.PlayerId ?? online[0].PlayerId;
            var core = _host.GetPlayerCoreMods(selectedId);
            _config.RequiredMods = core;
            UpdateRequiredModsSummary();
            var dto = BuildLiveDtoFromUi(updateRequiredMods: true);
            var (_, msg) = _host.ApplyLiveConfigUpdate(dto, "GUI");
            AppendLog($"[GUI] 已采集 {core.Count} 个核心模组：{msg}");
        };
        var clearReqBtn = new Button { Content = "清空必装清单", Width = 110 };
        clearReqBtn.Click += (_, _) =>
        {
            _config.RequiredMods = new();
            UpdateRequiredModsSummary();
            if (_host != null)
            {
                var dto = BuildLiveDtoFromUi(updateRequiredMods: true);
                var (_, msg) = _host.ApplyLiveConfigUpdate(dto, "GUI");
                AppendLog($"[GUI] {msg}");
            }
            else
            {
                _config.Save(_configPath);
                AppendLog("[GUI] 已清空必装核心模组清单并保存。");
            }
        };
        reqBtns.Children.Add(syncReqBtn);
        reqBtns.Children.Add(clearReqBtn);
        DockPanel.SetDock(reqBtns, Dock.Right);
        reqRow.Children.Add(reqBtns);
        reqRow.Children.Add(_requiredModsSummary);
        panel.Children.Add(reqRow);

        panel.Children.Add(new TextBlock { Text = "禁用模组", FontWeight = FontWeight.SemiBold });
        var quickBan = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var pickBanBtn = new Button { Content = "选择模组..." };
        pickBanBtn.Click += async (_, _) => await OpenModPickerAsync(isBanMode: true);
        var removeBan = new Button { Content = "移除选中" };
        removeBan.Click += (_, _) => RemoveSelected(_blockedList, _blockedMods);
        quickBan.Children.Add(pickBanBtn);
        quickBan.Children.Add(removeBan);
        panel.Children.Add(quickBan);

        var banRow = new DockPanel { LastChildFill = true };
        var banAddBtn = new Button { Content = "添加", Width = 96, Margin = new Thickness(8, 0, 0, 0) };
        banAddBtn.Click += (_, _) => { AddUnique(_blockedMods, _banInput.Text); _banInput.Text = ""; };
        DockPanel.SetDock(banAddBtn, Dock.Right);
        banRow.Children.Add(banAddBtn);
        banRow.Children.Add(_banInput);
        panel.Children.Add(banRow);
        panel.Children.Add(_blockedList);

        panel.Children.Add(new TextBlock { Text = "允许的可选模组", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        var allowRow = new DockPanel { LastChildFill = true };
        var allowRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 0, 0) };
        var allowPickBtn = new Button { Content = "选择模组..." };
        allowPickBtn.Click += async (_, _) => await OpenModPickerAsync(isBanMode: false);
        var allowAddBtn = new Button { Content = "添加", Width = 72 };
        allowAddBtn.Click += (_, _) => { AddUnique(_allowMods, _allowInput.Text); _allowInput.Text = ""; };
        var allowRemBtn = new Button { Content = "移除选中", Width = 86 };
        allowRemBtn.Click += (_, _) => RemoveSelected(_allowList, _allowMods);
        allowRight.Children.Add(allowPickBtn);
        allowRight.Children.Add(allowAddBtn);
        allowRight.Children.Add(allowRemBtn);
        DockPanel.SetDock(allowRight, Dock.Right);
        allowRow.Children.Add(allowRight);
        allowRow.Children.Add(_allowInput);
        panel.Children.Add(allowRow);
        panel.Children.Add(_allowList);

        panel.Children.Add(new TextBlock { Text = "管理员列表", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        var admRow = new DockPanel { LastChildFill = true };
        var admRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 0, 0) };
        var admPickBtn = new Button { Content = "选择玩家..." };
        admPickBtn.Click += async (_, _) => await OpenAdminPlayerPickerAsync();
        var admAddBtn = new Button { Content = "添加", Width = 68 };
        admAddBtn.Click += (_, _) =>
        {
            string id = (_adminInput.Text ?? string.Empty).Trim();
            if (id.Length == 0) return;
            _adminInput.Text = "";
            if (_host != null)
            {
                var (_, msg) = _host.SetPlayerAdminRole(id, isAdmin: true, "GUI");
                AppendLog($"[GUI] {msg}");
                SyncAdminsFromConfig();
            }
            else
            {
                AddUnique(_adminIds, id, lower: false);
            }
        };
        var admRemBtn = new Button { Content = "移除选中", Width = 86 };
        admRemBtn.Click += (_, _) =>
        {
            if (_adminList.SelectedItem is not AdminRow selected) return;
            string s = selected.Id;
            if (_host != null)
            {
                var (_, msg) = _host.SetPlayerAdminRole(s, isAdmin: false, "GUI");
                AppendLog($"[GUI] {msg}");
                SyncAdminsFromConfig();
            }
            else
            {
                _adminIds.Remove(s);
            }
        };
        admRight.Children.Add(admPickBtn);
        admRight.Children.Add(admAddBtn);
        admRight.Children.Add(admRemBtn);
        DockPanel.SetDock(admRight, Dock.Right);
        admRow.Children.Add(admRight);
        admRow.Children.Add(_adminInput);
        panel.Children.Add(admRow);
        panel.Children.Add(_adminList);

        return new ScrollViewer { Content = panel };
    }

    // Pair command input with server responses.
    private Control BuildConsoleTab()
    {
        var grid = new Grid
        {
            Margin = new Thickness(10),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto")
        };

        var playerHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var playerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var grantAdminBtn = new Button { Content = "设为管理员" };
        grantAdminBtn.Click += (_, _) =>
        {
            if (_host == null || _playerList.SelectedItem is not PlayerItem item) return;
            var (_, msg) = _host.SetPlayerAdminRole(item.PlayerId, isAdmin: true, "GUI");
            AppendLog($"[GUI] {msg}");
            SyncAdminsFromConfig();
            RefreshPlayersAndStatus();
        };
        var revokeAdminBtn = new Button { Content = "撤销管理员" };
        revokeAdminBtn.Click += (_, _) =>
        {
            if (_host == null || _playerList.SelectedItem is not PlayerItem item) return;
            var (_, msg) = _host.SetPlayerAdminRole(item.PlayerId, isAdmin: false, "GUI");
            AppendLog($"[GUI] {msg}");
            SyncAdminsFromConfig();
            RefreshPlayersAndStatus();
        };
        var kickBtn = new Button { Content = "踢出选中玩家", Width = 110 };
        kickBtn.Click += (_, _) =>
        {
            if (_host == null || _playerList.SelectedItem is not PlayerItem item) return;
            bool ok = _host.KickPlayer(item.PlayerId, "被管理员从服务端管理器踢出。");
            AppendLog(ok ? $"[GUI] 已踢出 {item.PlayerId}" : $"[GUI] 玩家不在线：{item.PlayerId}");
        };
        playerActions.Children.Add(grantAdminBtn);
        playerActions.Children.Add(revokeAdminBtn);
        playerActions.Children.Add(kickBtn);
        DockPanel.SetDock(playerActions, Dock.Right);
        playerHeader.Children.Add(playerActions);
        playerHeader.Children.Add(new TextBlock { Text = "在线玩家列表", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold });
        Grid.SetRow(playerHeader, 0);
        grid.Children.Add(playerHeader);

        Grid.SetRow(_playerList, 1);
        grid.Children.Add(_playerList);

        var logLabel = new TextBlock { Text = "实时日志与命令输出", Margin = new Thickness(0, 8, 0, 4), FontWeight = FontWeight.SemiBold };
        Grid.SetRow(logLabel, 2);
        grid.Children.Add(logLabel);

        Grid.SetRow(_logBox, 3);
        grid.Children.Add(_logBox);

        var cmdRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var sendBtn = new Button { Content = "执行命令", Width = 96, Margin = new Thickness(8, 0, 0, 0) };
        sendBtn.Click += (_, _) => ExecuteConsoleCommand();
        _cmdBox.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) ExecuteConsoleCommand(); };
        DockPanel.SetDock(sendBtn, Dock.Right);
        cmdRow.Children.Add(sendBtn);
        cmdRow.Children.Add(_cmdBox);
        Grid.SetRow(cmdRow, 4);
        grid.Children.Add(cmdRow);

        return grid;
    }

    private static Control Row(string label, Control input)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("210,*") };
        var tb = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(tb, 0);
        Grid.SetColumn(input, 1);
        grid.Children.Add(tb);
        grid.Children.Add(input);
        return grid;
    }

    private static void AddUnique(ObservableCollection<string> list, string? raw, bool lower = true)
    {
        string value = (raw ?? string.Empty).Trim();
        if (lower) value = value.ToLowerInvariant();
        if (value.Length == 0 || list.Any(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase))) return;
        list.Add(value);
    }

    private static void RemoveSelected(ListBox box, ObservableCollection<string> list)
    {
        if (box.SelectedItem is string s) list.Remove(s);
    }

    private void LoadConfigToUi()
    {
        _serverNameBox.Text = _config.ServerName;
        _serverDescBox.Text = _config.ServerDescription;
        _bindAddrBox.Text = _config.BindAddress;
        _portBox.Text = _config.Port.ToString();
        _maxPlayersBox.Text = _config.MaxPlayers.ToString();
        _passwordBox.Text = _config.Password;
        _lanCheck.IsChecked = _config.EnableLanDiscovery;
        _advertisePublicCheck.IsChecked = _config.AdvertiseToPublicDirectory;
        _publicAddressBox.Text = _config.PublicAddress ?? "";
        _directoryUrlBox.Text = _config.PublicDirectoryUrl ?? "";
        _hostDirectoryCheck.IsChecked = _config.EnablePublicDirectoryHost;
        _directoryPortBox.Text = (_config.PublicDirectoryPort is >= 1 and <= 65535 ? _config.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort).ToString();
        _webPanelCheck.IsChecked = _config.EnableWebPanel;
        _webPanelPortBox.Text = (_config.WebPanelPort is >= 1 and <= 65535 ? _config.WebPanelPort : ProtocolConstants.DefaultWebPanelPort).ToString();
        RefreshPanelAccount(force: true);
        _blockDevCheck.IsChecked = _config.BlockDevMode;
        _allowPvpCheck.IsChecked = _config.AllowPvpWar;
        _enforceModsCheck.IsChecked = _config.EnforceModPolicy;
        _orderCheck.IsChecked = _config.ModPolicy.RequireCoreLoadOrderMatch;
        _autoOptCheck.IsChecked = _config.ModPolicy.AutoAllowClientOptionalMods;
        _exemptAdminCheck.IsChecked = _config.ModPolicy.ExemptAdminsFromBlockedMods;
        _cooldownBox.Text = _config.CoopJoinRejectCooldownSeconds.ToString();
        _protHoursBox.Text = _config.NewColonyProtectionHours.ToString();
        _warPrepBox.Text = _config.WarPrepMinutes.ToString();

        _blockedMods.Clear();
        foreach (var id in _config.ModPolicy.BlockedModIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) _blockedMods.Add(id);
        foreach (var (pkg, players) in ModPolicyConfig.NormalizeScopedBlockedMods(_config.ModPolicy.ScopedBlockedMods, _config.ModPolicy.BlockedModIds)
                     .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            _blockedMods.Add($"{pkg} @{string.Join(",", players.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))}");
        _allowMods.Clear();
        foreach (var id in _config.ModPolicy.ClientOptionalAllowlist.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) _allowMods.Add(id);
        _adminIds.Clear();
        foreach (var id in _config.AdminPlayerIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) _adminIds.Add(id);
        UpdateRequiredModsSummary();
        UpdateWorldStatusText();
    }

    private void UpdateWorldStatusText()
    {
        if (_host != null)
        {
            _worldStatusText.Text = $"当前世界：{_host.FormatWorldSummary()}";
        }
        else
        {
            _worldStatusText.Text = _config.WorldInitialized
                ? $"当前世界：种子 {_config.WorldParams?.SeedString} · 覆盖 {(_config.WorldParams?.PlanetCoverage ?? 0.3f):P0}"
                : "当前世界：未初始化（等待首位玩家创世）";
        }
        if (Environment.TickCount64 >= _resetConfirmUntilMs)
            _resetWorldBtn.Content = "清空世界存档";
    }

    private void HandleResetWorldClick()
    {
        long now = Environment.TickCount64;
        if (now >= _resetConfirmUntilMs)
        {
            _resetConfirmUntilMs = now + 5000;
            _resetWorldBtn.Content = "确认清空世界存档？";
            AppendLog("[GUI] 再次点击「确认清空世界存档？」将清空所有殖民地、外交、交易所与世界参数（保留玩家账号与权限）。");
            return;
        }
        _resetConfirmUntilMs = 0;
        _resetWorldBtn.Content = "清空世界存档";

        if (_host != null)
        {
            var (_, msg) = _host.ResetWorldAndSaveData("GUI");
            AppendLog($"[GUI] {msg}");
        }
        else
        {
            try
            {
                string dbPath = _config.DatabasePath;
                if (!string.IsNullOrWhiteSpace(dbPath) &&
                    !dbPath.Equals(":memory:", StringComparison.OrdinalIgnoreCase) &&
                    !Path.IsPathRooted(dbPath))
                {
                    dbPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory, dbPath));
                }
                int cleared = 0;
                if (File.Exists(dbPath))
                {
                    using var db = new ServerDatabase(dbPath);
                    cleared = db.ResetAllWorldData("GUI");
                }
                _config.WorldInitialized = false;
                _config.WorldParams = new WorldParamsDto();
                _config.Save(_configPath);
                AppendLog($"[GUI] 已清空世界存档（清理 {cleared} 个殖民地），下次首位玩家进入时将重新创世。");
            }
            catch (Exception ex)
            {
                AppendLog($"[GUI][错误] 清空存档失败：{ex.Message}");
            }
        }
        UpdateWorldStatusText();
    }

    private void SyncAdminsFromConfig()
    {
        var desired = _config.AdminPlayerIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        if (!desired.SequenceEqual(_adminIds, StringComparer.Ordinal))
        {
            _adminIds.Clear();
            foreach (var id in desired) _adminIds.Add(id);
        }
        RefreshAdminLabels();
    }

    private void RefreshAdminLabels()
    {
        // Display database roles without writing a formatted name or upgrading
        // a database-only Admin to a configured SuperAdmin on save.
        var names = _host?.GetAdministratorNames() ??
            _adminIds.ToDictionary(id => id, id => _adminRows.FirstOrDefault(r => r.Id == id)?.Name ?? "");
        var next = names.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(p => new AdminRow(p.Key, p.Value)).ToList();
        if (_adminRows.SequenceEqual(next)) return;
        string? selected = (_adminList.SelectedItem as AdminRow)?.Id;
        _adminRows.Clear();
        foreach (var row in next) _adminRows.Add(row);
        _adminList.SelectedItem = next.FirstOrDefault(r => r.Id == selected);
    }

    private List<PickablePlayer> GetPickablePlayers()
    {
        var map = new Dictionary<string, PickablePlayer>(StringComparer.OrdinalIgnoreCase);
        if (_host != null)
        {
            foreach (var p in _host.GetOnlinePlayersSnapshot())
                map[p.PlayerId] = new PickablePlayer(p.PlayerId, p.DisplayName, true, p.Role.ToString());
            foreach (var k in _host.GetKnownPlayersSnapshot())
                if (!map.ContainsKey(k.PlayerId))
                    map[k.PlayerId] = new PickablePlayer(k.PlayerId, k.DisplayName, k.Online);
        }
        return map.Values
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task OpenAdminPlayerPickerAsync()
    {
        var players = GetPickablePlayers();
        var picker = new OnlinePlayerPickerWindow("选择管理员玩家", players, _adminIds);
        var picked = await picker.ShowDialog<List<string>?>(this);
        if (picked == null) return;
        foreach (string id in picked)
        {
            if (_host != null)
            {
                var (_, msg) = _host.SetPlayerAdminRole(id, isAdmin: true, "GUI");
                AppendLog($"[GUI] {msg}");
            }
            else
            {
                AddUnique(_adminIds, id, lower: false);
            }
        }
        if (_host != null) SyncAdminsFromConfig();
    }

    private async Task OpenModPickerAsync(bool isBanMode)
    {
        var mods = _host != null
            ? _host.GetOnlinePlayerModsSnapshot()
            : (_config.RequiredMods ?? new List<ModDescriptor>()).ToList();
        foreach (var m in mods)
            if (!string.IsNullOrWhiteSpace(m.PackageId)) _knownMods[m.NormalizedId] = m;

        var players = GetPickablePlayers();
        var preselected = isBanMode
            ? ParseBlockedEntries(_blockedMods).Global
            : _allowMods.ToList();
        var picker = new OnlineModPickerWindow(isBanMode ? "选择禁用模组" : "选择允许的可选模组", mods, isBanMode, players, preselected);
        var result = await picker.ShowDialog<OnlineModPickerWindow.Result?>(this);
        if (result == null) return;

        if (isBanMode)
        {
            if (result.ScopedPlayerIds.Count > 0)
            {
                string suffix = " @" + string.Join(",", result.ScopedPlayerIds);
                foreach (string pkg in result.SelectedPackageIds)
                {
                    if (!_blockedMods.Any(x => x.StartsWith(pkg + " @", StringComparison.OrdinalIgnoreCase) || string.Equals(x, pkg, StringComparison.OrdinalIgnoreCase)))
                        _blockedMods.Add(pkg + suffix);
                }
            }
            else
            {
                foreach (string pkg in result.SelectedPackageIds)
                    AddUnique(_blockedMods, pkg);
            }
        }
        else
        {
            foreach (string pkg in result.SelectedPackageIds)
                AddUnique(_allowMods, pkg);
        }
    }

    private void UpdateRequiredModsSummary()
    {
        int count = _config.RequiredMods?.Count ?? 0;
        _requiredModsSummary.Text = $"核心模组清单：{count} 个";
    }

    private static (List<string> Global, Dictionary<string, List<string>> Scoped) ParseBlockedEntries(IEnumerable<string> entries)
    {
        var global = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scoped = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in entries)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string line = raw.Trim();
            int at = line.IndexOf('@');
            if (at > 0)
            {
                string pkg = line[..at].Trim().ToLowerInvariant();
                var players = line[(at + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (pkg.Length > 0 && players.Length > 0)
                {
                    if (!scoped.TryGetValue(pkg, out var set))
                        scoped[pkg] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in players) set.Add(p);
                }
            }
            else
            {
                global.Add(line.ToLowerInvariant());
            }
        }
        var normScoped = ModPolicyConfig.NormalizeScopedBlockedMods(scoped, global)
            .ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.OrdinalIgnoreCase);
        return (global.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(), normScoped);
    }

    private ServerLiveConfigDto BuildLiveDtoFromUi(bool updateRequiredMods)
    {
        int.TryParse(_maxPlayersBox.Text, out int maxPlayers);
        int.TryParse(_cooldownBox.Text, out int cooldown);
        int.TryParse(_protHoursBox.Text, out int prot);
        int.TryParse(_warPrepBox.Text, out int prep);
        int.TryParse(_directoryPortBox.Text, out int dirPort);
        var (globalBans, scopedBans) = ParseBlockedEntries(_blockedMods);
        return new ServerLiveConfigDto
        {
            ServerName = (_serverNameBox.Text ?? "").Trim(),
            ServerDescription = (_serverDescBox.Text ?? "").Trim(),
            MaxPlayers = Math.Clamp(maxPlayers <= 0 ? 32 : maxPlayers, 1, 256),
            ChangePassword = true,
            Password = _passwordBox.Text ?? "",
            EnableLanDiscovery = _lanCheck.IsChecked == true,
            AdvertiseToPublicDirectory = _advertisePublicCheck.IsChecked == true,
            PublicAddress = (_publicAddressBox.Text ?? "").Trim(),
            PublicDirectoryUrl = (_directoryUrlBox.Text ?? "").Trim(),
            EnablePublicDirectoryHost = _hostDirectoryCheck.IsChecked == true,
            PublicDirectoryPort = dirPort is >= 1 and <= 65535 ? dirPort : ProtocolConstants.DefaultDirectoryPort,
            BlockDevMode = _blockDevCheck.IsChecked == true,
            AllowPvpWar = _allowPvpCheck.IsChecked == true,
            EnforceModPolicy = _enforceModsCheck.IsChecked == true,
            RequireCoreLoadOrderMatch = _orderCheck.IsChecked == true,
            AutoAllowClientOptionalMods = _autoOptCheck.IsChecked == true,
            ExemptAdminsFromBlockedMods = _exemptAdminCheck.IsChecked == true,
            BlockedModIds = globalBans,
            ScopedBlockedMods = scopedBans,
            ClientOptionalAllowlist = _allowMods.ToList(),
            CoopJoinRejectCooldownSeconds = Math.Clamp(cooldown, 0, 3600),
            NewColonyProtectionHours = Math.Clamp(prot, 0, 720),
            WarPrepMinutes = Math.Clamp(prep, 0, 1440),
            UpdateRequiredMods = updateRequiredMods,
            RequiredMods = updateRequiredMods ? _config.RequiredMods : null
        };
    }

    // Export a portable copy of the selected settings.
    private async Task ExportConfigAsync()
    {
        if (!SaveConfigFromUi(applyLive: false)) return;
        var portable = new ServerConfigExport.PortableServerConfig
        {
            ServerName = _config.ServerName,
            ServerDescription = _config.ServerDescription,
            BindAddress = _config.BindAddress,
            Port = _config.Port,
            MaxPlayers = _config.MaxPlayers,
            Password = _config.Password,
            RequiredGameVersionPrefix = _config.RequiredGameVersionPrefix,
            DatabasePath = _config.DatabasePath,
            EnableLanDiscovery = _config.EnableLanDiscovery,
            AdvertiseToPublicDirectory = _config.AdvertiseToPublicDirectory,
            PublicAddress = _config.PublicAddress,
            PublicDirectoryUrl = _config.PublicDirectoryUrl,
            EnablePublicDirectoryHost = _config.EnablePublicDirectoryHost,
            PublicDirectoryPort = _config.PublicDirectoryPort,
            EnableWebPanel = _config.EnableWebPanel,
            WebPanelBindAddress = _config.WebPanelBindAddress,
            WebPanelPort = _config.WebPanelPort,
            WebPanelUsername = _config.WebPanelUsername,
            WebPanelPassword = _config.WebPanelPassword,
            EnableMotionPreview = _config.EnableMotionPreview,
            LanDiscoveryPort = _config.LanDiscoveryPort,
            BlockDevMode = _config.BlockDevMode,
            AllowPvpWar = _config.AllowPvpWar,
            StrictSaves = _config.StrictSaves,
            SaveUploadSlots = _config.SaveUploadSlots,
            SaveQuotaMiB = _config.SaveQuotaMiB,
            EnforceModPolicy = _config.EnforceModPolicy,
            NewColonyProtectionHours = _config.NewColonyProtectionHours,
            WarPrepMinutes = _config.WarPrepMinutes,
            PostWarTruceHours = _config.PostWarTruceHours,
            CombatLogGraceSeconds = _config.CombatLogGraceSeconds,
            CombatLogReputationPenalty = _config.CombatLogReputationPenalty,
            PostBattleProtectionHours = _config.PostBattleProtectionHours,
            MaxRansomSilver = _config.MaxRansomSilver,
            RansomExpireHours = _config.RansomExpireHours,
            MaxOpenOffersPerPlayer = _config.MaxOpenOffersPerPlayer,
            MaxTransferMarketValue = _config.MaxTransferMarketValue,
            MaxPacketsPerSecond = _config.MaxPacketsPerSecond,
            MaxBurstPackets = _config.MaxBurstPackets,
            CoopJoinRejectCooldownSeconds = _config.CoopJoinRejectCooldownSeconds,
            WorldParams = _config.WorldParams,
            RequiredMods = _config.RequiredMods,
            ModPolicy = _config.ModPolicy,
            AdminPlayerIds = _config.AdminPlayerIds
        };
        string json = ServerConfigExport.Serialize(portable, includePassword: true);
        string fallbackPath = Path.Combine(AppContext.BaseDirectory, $"server-export-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        try
        {
            var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (provider != null && provider.CanSave)
            {
                var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "导出服务端配置 (server.json)",
                    SuggestedFileName = "server.json",
                    DefaultExtension = "json",
                    FileTypeChoices = [new FilePickerFileType("JSON 配置") { Patterns = ["*.json"] }]
                });
                if (file == null) return;
                await using var stream = await file.OpenWriteAsync();
                await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
                await writer.WriteAsync(json);
                AppendLog($"[GUI] 已导出配置到：{file.Name}");
                return;
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[GUI][提示] 文件对话框不可用，改存默认路径（{ex.Message}）");
        }
        await File.WriteAllTextAsync(fallbackPath, json, new System.Text.UTF8Encoding(false));
        AppendLog($"[GUI] 已导出配置到：{fallbackPath}");
    }

    // Preview the imported configuration before applying it.
    private async Task ImportConfigAsync()
    {
        string json;
        string sourceLabel;
        try
        {
            var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (provider == null || !provider.CanOpen)
            {
                AppendLog("[GUI][提示] 当前桌面环境不支持打开文件对话框，请直接替换 server.json 后重启。");
                return;
            }
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入服务端配置 (server.json)",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("JSON 配置") { Patterns = ["*.json"] }]
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            json = await reader.ReadToEndAsync();
            sourceLabel = files[0].Name;
        }
        catch (Exception ex)
        {
            AppendLog($"[GUI][错误] 读取配置文件失败：{ex.Message}");
            return;
        }

        if (!ServerConfigExport.TryDeserialize(json, out var imported, out string err) || imported == null)
        {
            AppendLog($"[GUI][错误] 导入失败：{err}");
            return;
        }

        _config.ServerName = imported.ServerName;
        _config.ServerDescription = imported.ServerDescription;
        _config.BindAddress = imported.BindAddress;
        _config.Port = imported.Port;
        _config.MaxPlayers = imported.MaxPlayers;
        _config.Password = imported.Password;
        _config.EnableLanDiscovery = imported.EnableLanDiscovery;
        _config.AdvertiseToPublicDirectory = imported.AdvertiseToPublicDirectory;
        _config.PublicAddress = imported.PublicAddress;
        _config.PublicDirectoryUrl = imported.PublicDirectoryUrl;
        _config.EnablePublicDirectoryHost = imported.EnablePublicDirectoryHost;
        _config.PublicDirectoryPort = imported.PublicDirectoryPort;
        _config.EnableWebPanel = imported.EnableWebPanel;
        _config.WebPanelBindAddress = imported.WebPanelBindAddress;
        _config.WebPanelPort = imported.WebPanelPort;
        _config.WebPanelUsername = imported.WebPanelUsername;
        _config.WebPanelPassword = imported.WebPanelPassword;
        _config.BlockDevMode = imported.BlockDevMode;
        _config.AllowPvpWar = imported.AllowPvpWar;
        if (_host == null)
        {
            _config.StrictSaves = imported.StrictSaves;
            _config.SaveUploadSlots = imported.SaveUploadSlots;
            _config.SaveQuotaMiB = imported.SaveQuotaMiB;
        }
        else if (_config.StrictSaves != imported.StrictSaves || _config.SaveUploadSlots != imported.SaveUploadSlots ||
                 _config.SaveQuotaMiB != imported.SaveQuotaMiB)
        {
            AppendLog("[GUI] 运行中保留现有联机存档设置。请在网页面板调整或停服后重新导入。");
        }
        _config.EnforceModPolicy = imported.EnforceModPolicy;
        _config.CoopJoinRejectCooldownSeconds = imported.CoopJoinRejectCooldownSeconds;
        _config.NewColonyProtectionHours = imported.NewColonyProtectionHours;
        _config.WarPrepMinutes = imported.WarPrepMinutes;
        _config.WorldParams = imported.WorldParams;
        _config.RequiredMods = imported.RequiredMods;
        _config.ModPolicy = imported.ModPolicy;
        _config.AdminPlayerIds = imported.AdminPlayerIds;

        LoadConfigToUi();
        if (_host != null)
        {
            var (_, msg) = _host.ApplyLiveConfigUpdate(BuildLiveDtoFromUi(updateRequiredMods: true), "GUI");
            AppendLog($"[GUI] 已从 {sourceLabel} 导入配置：{msg}");
        }
        else
        {
            _config.Save(_configPath);
            AppendLog($"[GUI] 已从 {sourceLabel} 导入并保存（必装核心 {imported.RequiredMods.Count}，禁用 {imported.ModPolicy.BlockedModIds.Count}，白名单 {imported.ModPolicy.ClientOptionalAllowlist.Count}）。");
        }
        UpdateStatus();
    }

    private void RefreshPanelAccount(bool force = false)
    {
        lock (_config.SettingsGate)
        {
            if (!force && _shownAccountRevision == _config.PanelAccountRevision) return;
            _webPanelUserBox.Text = string.IsNullOrWhiteSpace(_config.WebPanelUsername) ? "admin" : _config.WebPanelUsername;
            _webPanelPassBox.Text = _config.WebPanelPassword;
            _shownAccountRevision = _config.PanelAccountRevision;
        }
    }

    // Validate the edited settings before writing the server file.
    private bool SaveConfigFromUi(bool applyLive)
    {
        if (!int.TryParse(_portBox.Text, out int port) || port is < 1 or > 65535)
        { AppendLog("[GUI][错误] 端口范围必须为 1~65535。"); return false; }
        if (!int.TryParse(_maxPlayersBox.Text, out int maxPlayers) || maxPlayers is < 1 or > 256)
        { AppendLog("[GUI][错误] 最大人数必须为 1~256。"); return false; }
        if (!System.Net.IPAddress.TryParse((_bindAddrBox.Text ?? "").Trim(), out _))
        { AppendLog("[GUI][错误] 监听地址必须是有效 IP（例如 0.0.0.0 或 127.0.0.1）。"); return false; }

        int.TryParse(_cooldownBox.Text, out int cooldown);
        int.TryParse(_protHoursBox.Text, out int prot);
        int.TryParse(_warPrepBox.Text, out int prep);
        if (!int.TryParse(_directoryPortBox.Text, out int dirPort) || dirPort is < 1 or > 65535)
        { AppendLog("[GUI][错误] 目录服务端口范围必须为 1~65535。"); return false; }
        if (_hostDirectoryCheck.IsChecked == true && dirPort == port)
        { AppendLog("[GUI][错误] 目录服务端口不能与游戏端口相同。"); return false; }
        if (!int.TryParse(_webPanelPortBox.Text, out int webPort) || webPort is < 1 or > 65535)
        { AppendLog("[GUI][错误] Web 管理面板端口范围必须为 1~65535。"); return false; }
        if (_webPanelCheck.IsChecked == true && (webPort == port || (_hostDirectoryCheck.IsChecked == true && webPort == dirPort)))
        { AppendLog("[GUI][错误] Web 管理面板端口不能与游戏或目录端口相同。"); return false; }

        _config.BindAddress = (_bindAddrBox.Text ?? "0.0.0.0").Trim();
        _config.Port = port;
        _config.EnableWebPanel = _webPanelCheck.IsChecked == true;
        _config.WebPanelPort = webPort;
        lock (_config.SettingsGate)
        {
            RefreshPanelAccount();
            _config.WebPanelUsername = string.IsNullOrWhiteSpace(_webPanelUserBox.Text) ? "admin" : _webPanelUserBox.Text.Trim();
            _config.WebPanelPassword = _webPanelPassBox.Text ?? "";
            _shownAccountRevision = _config.PanelAccountRevision;
        }
        if (_host == null)
            _config.AdminPlayerIds = new HashSet<string>(_adminIds.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);

        var (globalBans, scopedBans) = ParseBlockedEntries(_blockedMods);
        var dto = new ServerLiveConfigDto
        {
            ServerName = (_serverNameBox.Text ?? "").Trim(),
            ServerDescription = (_serverDescBox.Text ?? "").Trim(),
            MaxPlayers = maxPlayers,
            ChangePassword = true,
            Password = _passwordBox.Text ?? "",
            EnableLanDiscovery = _lanCheck.IsChecked == true,
            AdvertiseToPublicDirectory = _advertisePublicCheck.IsChecked == true,
            PublicAddress = (_publicAddressBox.Text ?? "").Trim(),
            PublicDirectoryUrl = (_directoryUrlBox.Text ?? "").Trim(),
            EnablePublicDirectoryHost = _hostDirectoryCheck.IsChecked == true,
            PublicDirectoryPort = dirPort,
            BlockDevMode = _blockDevCheck.IsChecked == true,
            AllowPvpWar = _allowPvpCheck.IsChecked == true,
            EnforceModPolicy = _enforceModsCheck.IsChecked == true,
            RequireCoreLoadOrderMatch = _orderCheck.IsChecked == true,
            AutoAllowClientOptionalMods = _autoOptCheck.IsChecked == true,
            ExemptAdminsFromBlockedMods = _exemptAdminCheck.IsChecked == true,
            BlockedModIds = globalBans,
            ScopedBlockedMods = scopedBans,
            ClientOptionalAllowlist = _allowMods.ToList(),
            CoopJoinRejectCooldownSeconds = Math.Clamp(cooldown, 0, 3600),
            NewColonyProtectionHours = Math.Clamp(prot, 0, 720),
            WarPrepMinutes = Math.Clamp(prep, 0, 1440)
        };

        if (applyLive && _host != null)
        {
            var (ok, msg) = _host.ApplyLiveConfigUpdate(dto, "GUI");
            AppendLog($"[GUI] {msg}");
            return ok;
        }

        _config.ServerName = string.IsNullOrEmpty(dto.ServerName) ? "RimSphere Server" : dto.ServerName;
        _config.ServerDescription = dto.ServerDescription;
        _config.MaxPlayers = dto.MaxPlayers;
        _config.Password = dto.Password;
        _config.EnableLanDiscovery = dto.EnableLanDiscovery;
        _config.AdvertiseToPublicDirectory = dto.AdvertiseToPublicDirectory;
        _config.PublicAddress = dto.PublicAddress;
        _config.PublicDirectoryUrl = dto.PublicDirectoryUrl;
        _config.EnablePublicDirectoryHost = dto.EnablePublicDirectoryHost;
        _config.PublicDirectoryPort = dto.PublicDirectoryPort;
        _config.BlockDevMode = dto.BlockDevMode;
        _config.AllowPvpWar = dto.AllowPvpWar;
        _config.EnforceModPolicy = dto.EnforceModPolicy;
        _config.ModPolicy.RequireCoreLoadOrderMatch = dto.RequireCoreLoadOrderMatch;
        _config.ModPolicy.AutoAllowClientOptionalMods = dto.AutoAllowClientOptionalMods;
        _config.ModPolicy.ExemptAdminsFromBlockedMods = dto.ExemptAdminsFromBlockedMods;
        _config.ModPolicy.BlockedModIds = new HashSet<string>(dto.BlockedModIds, StringComparer.OrdinalIgnoreCase);
        _config.ModPolicy.ScopedBlockedMods = ModPolicyConfig.NormalizeScopedBlockedMods(dto.ScopedBlockedMods, _config.ModPolicy.BlockedModIds);
        _config.ModPolicy.ClientOptionalAllowlist = new HashSet<string>(dto.ClientOptionalAllowlist, StringComparer.OrdinalIgnoreCase);
        _config.CoopJoinRejectCooldownSeconds = dto.CoopJoinRejectCooldownSeconds;
        _config.NewColonyProtectionHours = dto.NewColonyProtectionHours;
        _config.WarPrepMinutes = dto.WarPrepMinutes;
        _config.Save(_configPath);
        AppendLog($"[GUI] 已保存配置文件：{_configPath}");
        return true;
    }

    private void ToggleServer()
    {
        if (_host != null)
        {
            StopServer();
            return;
        }
        if (!SaveConfigFromUi(applyLive: false)) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(_config.DatabasePath) &&
                !_config.DatabasePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase) &&
                !Path.IsPathRooted(_config.DatabasePath))
            {
                _config.DatabasePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory, _config.DatabasePath));
            }
            _host = new RimSphereServerHost(_config, msg => Dispatcher.UIThread.Post(() => AppendLog(msg)));
            _host.Start();
            _toggleBtn.Content = "停止服务端";
            AppendLog($"[GUI] 服务端已启动，监听 {_config.BindAddress}:{_host.BoundPort}");
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _host = null;
            AppendLog($"[GUI][错误] 启动失败：{ex.Message}");
            UpdateStatus();
        }
    }

    private void StopServer()
    {
        var h = _host;
        _host = null;
        if (h == null) return;
        try { h.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch (Exception ex) { AppendLog($"[GUI][警告] 停止异常：{ex.Message}"); }
        _toggleBtn.Content = "启动服务端";
        _players.Clear();
        _monitorPlayers.Clear();
        _monitorColonies.Clear();
        _kpiText.Text = "服务端未启动";
        AppendLog("[GUI] 服务端已停止。");
        UpdateStatus();
    }

    private void ExecuteConsoleCommand()
    {
        string cmd = (_cmdBox.Text ?? string.Empty).Trim();
        if (cmd.Length == 0) return;
        _cmdBox.Text = "";
        if (_host == null) { AppendLog("[GUI] 请先启动服务端。"); return; }
        var (_, output) = _host.Admin.Execute(PlayerRole.SuperAdmin, "GUI", cmd);
        AppendLog($"> {cmd}\n{output}");
    }

    private static string FormatBytesPerSec(double bps) =>
        bps >= 1048576 ? $"{bps / 1048576.0:0.00} MB/s" : bps >= 1024 ? $"{bps / 1024.0:0.0} KB/s" : $"{bps:0} B/s";

    private static string FormatBytesTotal(long bytes) =>
        bytes >= 1048576 ? $"{bytes / 1048576.0:0.00} MB" : $"{bytes / 1024.0:0.0} KB";

    private void RefreshPlayersAndStatus()
    {
        if (Environment.TickCount64 >= _resetConfirmUntilMs && _resetConfirmUntilMs != 0)
        {
            _resetConfirmUntilMs = 0;
            _resetWorldBtn.Content = "清空世界存档";
        }
        if (_host == null) return;
        var metrics = _host.GetMetricsSnapshot();
        var up = TimeSpan.FromSeconds(metrics.UptimeSeconds);
        _kpiText.Text = $"运行 {(int)up.TotalHours:00}:{up.Minutes:00}:{up.Seconds:00}  ·  内存 {metrics.MemoryMb:0.0} MB  ·  在线 {metrics.OnlinePlayers}/{metrics.MaxPlayers}  ·  殖民地 {metrics.SettlementCount}  ·  镜像流 {metrics.ActiveReplicaViewers}\n上传 {FormatBytesPerSec(metrics.TotalSentBytesPerSec)}（累计 {FormatBytesTotal(metrics.TotalWireSent)}）  ·  下载 {FormatBytesPerSec(metrics.TotalRecvBytesPerSec)}（累计 {FormatBytesTotal(metrics.TotalWireReceived)}）";

        string? selId = (_monitorPlayerList.SelectedItem as PlayerItem)?.PlayerId;
        _players.Clear();
        _monitorPlayers.Clear();
        PlayerItem? restoreSel = null;
        foreach (var p in metrics.Players)
        {
            var basic = new PlayerItem(p.PlayerId, $"{p.DisplayName} ({p.PlayerId}) | 角色={p.Role} | 模式={p.Mode} | {p.PingMs}ms");
            var detail = new PlayerItem(p.PlayerId, $"{p.DisplayName} [{p.Role}] · {p.PingMs}ms · ↑{FormatBytesPerSec(p.SentBytesPerSec)} ↓{FormatBytesPerSec(p.RecvBytesPerSec)} · 累计↑{FormatBytesTotal(p.TotalWireSent)} ↓{FormatBytesTotal(p.TotalWireReceived)} · 模组 {p.ModCount}");
            _players.Add(basic);
            _monitorPlayers.Add(detail);
            if (selId != null && string.Equals(p.PlayerId, selId, StringComparison.OrdinalIgnoreCase))
                restoreSel = detail;
        }
        if (restoreSel != null) _monitorPlayerList.SelectedItem = restoreSel;

        _monitorColonies.Clear();
        foreach (var s in metrics.Settlements)
            _monitorColonies.Add($"{s.SettlementName} · 房主 {s.OwnerName} · {s.ColonistCount}人 · 财富 {s.Wealth} · 第{s.DaysPassed}天 · {(s.CoopOpen ? "开放共管" : "私有")}{(s.UnderRaid ? " · 遇袭中" : "")}");

        var chat = _host.GetRecentChat();
        string chatText = string.Join(Environment.NewLine, chat.Select(c =>
            $"[{DateTimeOffset.FromUnixTimeSeconds(c.UnixTime).ToLocalTime():HH:mm:ss}] [{c.Channel}] {c.SenderName}{(string.IsNullOrEmpty(c.TargetName) ? "" : "→" + c.TargetName)}: {c.Text}"));
        if (_chatLogBox.Text != chatText)
        {
            _chatLogBox.Text = chatText;
            _chatLogBox.CaretIndex = chatText.Length;
        }

        RefreshPanelAccount();

        SyncAdminsFromConfig();
        UpdateWorldStatusText();
        UpdateStatus(metrics);
    }

    private void UpdateStatus(ServerMetricsSnapshot? metrics = null)
    {
        if (_host == null)
        {
            _statusBadge.Text = "● 已停止";
            _statusBadge.Foreground = new SolidColorBrush(Color.Parse("#F5A5A5"));
        }
        else
        {
            metrics ??= _host.GetMetricsSnapshot();
            string extra = _host.BoundDirectoryPort > 0 ? $" · 目录 :{_host.BoundDirectoryPort}" : "";
            if (_host.BoundWebPanelPort > 0) extra += $" · Web :{_host.BoundWebPanelPort}";
            if (_host.IsAdvertisingPublic) extra += " · 公网已公开";
            _statusBadge.Text = $"● 运行中 · {_config.BindAddress}:{_host.BoundPort} · 在线 {metrics.OnlinePlayers}/{_config.MaxPlayers} · ↑{FormatBytesPerSec(metrics.TotalSentBytesPerSec)} ↓{FormatBytesPerSec(metrics.TotalRecvBytesPerSec)}{extra}";
            _statusBadge.Foreground = new SolidColorBrush(Color.Parse("#86EFAC"));
        }
    }

    private void AppendLog(string text)
    {
        _logLines.Add($"[{DateTime.Now:HH:mm:ss}] {text}");
        if (_logLines.Count > 400) _logLines.RemoveRange(0, _logLines.Count - 400);
        _logBox.Text = string.Join(Environment.NewLine, _logLines);
        _logBox.CaretIndex = _logBox.Text.Length;
    }
}
