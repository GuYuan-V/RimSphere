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
    private readonly CheckBox _lanCheck = new() { Content = "允许局域网广播发现（仅同局域网 / 异地组网可见）" };
    private readonly CheckBox _advertisePublicCheck = new() { Content = "公开到公网服务器列表（24 小时自动显示，免配 SRV）" };
    private readonly TextBox _publicAddressBox = new() { PlaceholderText = "公网域名或 IP（可省端口，例如 rim.148516.xyz）" };
    private readonly TextBox _directoryUrlBox = new() { PlaceholderText = "公网目录地址（留空则仅写入本机目录，例如 http://list.example.com:25672）" };
    private readonly CheckBox _hostDirectoryCheck = new() { Content = "本机兼任公网目录中心服务（不限请求次数）" };
    private readonly TextBox _directoryPortBox = new();
    private readonly CheckBox _blockDevCheck = new() { Content = "禁止普通玩家使用开发者模式" };
    private readonly CheckBox _enforceModsCheck = new() { Content = "核对核心模组一致" };
    private readonly CheckBox _orderCheck = new() { Content = "要求加载顺序一致" };
    private readonly CheckBox _autoOptCheck = new() { Content = "自动放行纯 UI / 汉化模组" };
    private readonly CheckBox _exemptAdminCheck = new() { Content = "管理员豁免禁用检查" };
    private readonly TextBox _cooldownBox = new();
    private readonly TextBox _protHoursBox = new();
    private readonly TextBox _warPrepBox = new();

    private readonly ObservableCollection<string> _blockedMods = new();
    private readonly ObservableCollection<string> _allowMods = new();
    private readonly ObservableCollection<string> _adminIds = new();
    private readonly ListBox _blockedList = new() { Height = 150 };
    private readonly ListBox _allowList = new() { Height = 130 };
    private readonly ListBox _adminList = new() { Height = 110 };
    private readonly TextBox _banInput = new() { PlaceholderText = "输入要禁用的 PackageId，点击「添加禁用」" };
    private readonly TextBox _allowInput = new() { PlaceholderText = "输入允许的纯客户端 PackageId" };
    private readonly TextBox _adminInput = new() { PlaceholderText = "输入管理员 SteamID64 或 PlayerId" };

    private readonly ObservableCollection<PlayerItem> _players = new();
    private readonly ListBox _playerList = new() { Height = 170 };
    private readonly TextBox _logBox = new() { IsReadOnly = true, AcceptsReturn = true, FontFamily = new FontFamily("Consolas, Monospace"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _cmdBox = new() { PlaceholderText = "输入管理命令，例如 /status、/reset-token <id>、/modban add <PackageId>、/devmode off" };
    private readonly List<string> _logLines = new();

    private sealed record PlayerItem(string PlayerId, string Summary)
    {
        public override string ToString() => Summary;
    }

    public MainWindow()
    {
        Title = "星环共境服务端管理器 v6.29 (RimSphere Server GUI)";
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
        _adminList.ItemsSource = _adminIds;
        _playerList.ItemsSource = _players;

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
                            new TextBlock { Text = "星环共境服务端管理器 v6.29", FontSize = 18, FontWeight = FontWeight.Bold },
                            _statusBadge
                        }
                    }
                }
            }
        };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "基础与规则设置", Content = BuildBasicTab() });
        tabs.Items.Add(new TabItem { Header = "模组管控与管理员", Content = BuildModAndAdminTab() });
        tabs.Items.Add(new TabItem { Header = "在线玩家与控制台", Content = BuildConsoleTab() });
        root.Children.Add(tabs);
        return root;
    }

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
        panel.Children.Add(new TextBlock
        {
            Text = "说明：局域网广播不会穿透公网。公网玩家可直接输入 IP/域名连接；如需 24 小时自动出现在列表里，请开启下方公网列表。",
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24, -4, 0, 2)
        });
        panel.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        panel.Children.Add(new TextBlock { Text = "公网服务器列表（免配 SRV，列表仅显示域名）", FontWeight = FontWeight.SemiBold });
        panel.Children.Add(_advertisePublicCheck);
        panel.Children.Add(Row("公网域名或 IP（可省端口）", _publicAddressBox));
        panel.Children.Add(Row("公网目录地址（可留空）", _directoryUrlBox));
        panel.Children.Add(_hostDirectoryCheck);
        panel.Children.Add(Row("目录服务 HTTP 端口", _directoryPortBox));
        panel.Children.Add(new TextBlock
        {
            Text = "提示：兼任目录中心时请在防火墙/安全组放行上述 TCP 端口（无需管理员权限，无请求次数限制）。若只填裸域名如 rim.148516.xyz，列表会隐藏端口并自动匹配本服实际端口。",
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, -2, 0, 2)
        });
        panel.Children.Add(_blockDevCheck);
        panel.Children.Add(_enforceModsCheck);
        panel.Children.Add(_orderCheck);
        panel.Children.Add(_autoOptCheck);
        panel.Children.Add(_exemptAdminCheck);
        panel.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        panel.Children.Add(Row("共管申请被拒冷却 (秒)", _cooldownBox));
        panel.Children.Add(Row("新殖民地保护期 (小时)", _protHoursBox));
        panel.Children.Add(Row("宣战备战倒计时 (分钟)", _warPrepBox));
        panel.Children.Add(new TextBlock
        {
            Text = $"配置文件路径：{_configPath}（修改后点击右上角「保存配置」，运行中可实时生效并同步在线玩家）",
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap
        });
        return new ScrollViewer { Content = panel };
    }

    private Control BuildModAndAdminTab()
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(10) };

        var reqRow = new DockPanel { LastChildFill = true };
        var clearReqBtn = new Button { Content = "清空必装清单", Width = 110, Margin = new Thickness(8, 0, 0, 0) };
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
        DockPanel.SetDock(clearReqBtn, Dock.Right);
        reqRow.Children.Add(clearReqBtn);
        reqRow.Children.Add(_requiredModsSummary);
        panel.Children.Add(reqRow);

        panel.Children.Add(new TextBlock { Text = "禁用模组（支持「modId @p1,p2」仅对指定玩家禁用）", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        var quickBan = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var removeBan = new Button { Content = "移除选中" };
        removeBan.Click += (_, _) => RemoveSelected(_blockedList, _blockedMods);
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
        var allowAddBtn = new Button { Content = "添加", Width = 86 };
        allowAddBtn.Click += (_, _) => { AddUnique(_allowMods, _allowInput.Text); _allowInput.Text = ""; };
        var allowRemBtn = new Button { Content = "移除选中", Width = 86 };
        allowRemBtn.Click += (_, _) => RemoveSelected(_allowList, _allowMods);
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
        var admAddBtn = new Button { Content = "添加管理员", Width = 96 };
        admAddBtn.Click += (_, _) => { AddUnique(_adminIds, _adminInput.Text, lower: false); _adminInput.Text = ""; };
        var admRemBtn = new Button { Content = "移除选中", Width = 86 };
        admRemBtn.Click += (_, _) => RemoveSelected(_adminList, _adminIds);
        admRight.Children.Add(admAddBtn);
        admRight.Children.Add(admRemBtn);
        DockPanel.SetDock(admRight, Dock.Right);
        admRow.Children.Add(admRight);
        admRow.Children.Add(_adminInput);
        panel.Children.Add(admRow);
        panel.Children.Add(_adminList);

        return new ScrollViewer { Content = panel };
    }

    private Control BuildConsoleTab()
    {
        var grid = new Grid
        {
            Margin = new Thickness(10),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto")
        };

        var playerHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var kickBtn = new Button { Content = "踢出选中玩家", Width = 110 };
        kickBtn.Click += (_, _) =>
        {
            if (_host == null || _playerList.SelectedItem is not PlayerItem item) return;
            bool ok = _host.KickPlayer(item.PlayerId, "被管理员从服务端管理器踢出。");
            AppendLog(ok ? $"[GUI] 已踢出 {item.PlayerId}" : $"[GUI] 玩家不在线：{item.PlayerId}");
        };
        DockPanel.SetDock(kickBtn, Dock.Right);
        playerHeader.Children.Add(kickBtn);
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
        _blockDevCheck.IsChecked = _config.BlockDevMode;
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
            EnableMotionPreview = _config.EnableMotionPreview,
            LanDiscoveryPort = _config.LanDiscoveryPort,
            BlockDevMode = _config.BlockDevMode,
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
        _config.BlockDevMode = imported.BlockDevMode;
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

        _config.BindAddress = (_bindAddrBox.Text ?? "0.0.0.0").Trim();
        _config.Port = port;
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

    private void RefreshPlayersAndStatus()
    {
        if (_host == null) return;
        var list = _host.GetOnlinePlayersSnapshot();
        _players.Clear();
        foreach (var p in list)
            _players.Add(new PlayerItem(p.PlayerId, $"{p.DisplayName} ({p.PlayerId}) | 角色={p.Role} | 模式={p.Mode} | {p.PingMs}ms"));
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_host == null)
        {
            _statusBadge.Text = "● 已停止";
            _statusBadge.Foreground = new SolidColorBrush(Color.Parse("#F5A5A5"));
        }
        else
        {
            int online = _host.GetOnlinePlayersSnapshot().Count;
            string extra = _host.BoundDirectoryPort > 0 ? $" · 目录服 :{_host.BoundDirectoryPort}" : "";
            if (_host.IsAdvertisingPublic) extra += " · 公网已公开";
            _statusBadge.Text = $"● 运行中 · {_config.BindAddress}:{_host.BoundPort} · 在线 {online}/{_config.MaxPlayers} · 禁用模组 {_config.ModPolicy.BlockedModIds.Count}{extra}";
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
