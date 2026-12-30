global using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LocalCoopLab;
using Microsoft.Win32;
using RimSphere.Protocol;
using RimSphere.Server;
using RimSphere.Transport;

namespace CoopDesk;

public partial class MainWindow : Window
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RimSphere", "CoopLab");
    private static readonly string OptionsFile = Path.Combine(Root, "desktop.json");
    private static readonly LinkSettings[] Profiles =
    [
        new(0, 0, 0, 0, 0), new(30, 8, 1, 2000, 8000),
        new(80, 35, 5, 512, 512), new(150, 60, 10, 256, 256)
    ];
    private record Options(string GameDir, bool Full, LinkSettings Link, string? ServerName = null, string? ServerDescription = null, ModLaunchMode? ModMode = null);
    private ModLaunchMode _modMode = ModLaunchMode.LastFixed;
    private int _previewSeq;
    private readonly GameLauncher _games = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private RimSphereServerHost? _server;
    private LoopbackLink? _link;
    private CancellationTokenSource? _opening;
    private bool _closing, _done, _savePending, _motionUnavailable, _loading = true;
    private bool _guestOnline, _defaultLink;
    private long _inspectAt, _lastUdp, _udpAt;
    private int _ownerPort = 35770, _friendPort = 35771;
    private static readonly Brush Amber = new SolidColorBrush(Color.FromRgb(135, 73, 12));
    private static readonly Brush Waiting = new SolidColorBrush(Color.FromRgb(255, 244, 223));
    private static readonly Brush OnlineBackground = new SolidColorBrush(Color.FromRgb(228, 248, 241));
    private long _lastTime, _lastUp, _lastDown, _hintEnd, _resume, _saveAt;

    public MainWindow()
    {
        InitializeComponent();
        if (App.Checking)
        {
            ShowActivated = ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Top = -32000;
        }
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        Up.Init("上传带宽", "kbit/s", 100000);
        Down.Init("下载带宽", "kbit/s", 100000);
        Delay.Init("单向延迟", "ms", 2000);
        Jitter.Init("抖动幅度 ±", "ms", 1000);
        Loss.Init("快传丢包", "%", 100);
        foreach (var row in new[] { Up, Down, Delay, Jitter, Loss }) row.Changed += Apply;
        var options = ReadOptions();
        _games.GameDir = options.GameDir;
        _modMode = options.ModMode ?? (options.Full ? ModLaunchMode.LastFixed : ModLaunchMode.Minimal);
        SetModModeRadio(_modMode);
        RoomNameBox.Text = string.IsNullOrWhiteSpace(options.ServerName) ? "本机双端测试" : options.ServerName;
        RoomDescBox.Text = options.ServerDescription ?? "";
        RefreshList();
        ShowSettings(options.Link);
        _loading = false;
        _timer.Tick += (_, _) => RefreshStatus();
        RefreshStatus();
    }

    private string CurrentServerName =>
        PublicRoomListing.Text(RoomNameBox.Text, PublicRoomListing.NameLimit) is { Length: > 0 } name ? name : "本机双端测试";

    private string CurrentServerDescription =>
        PublicRoomListing.Text(RoomDescBox.Text ?? "", PublicRoomListing.DescriptionLimit);

    private void RoomInfoChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        if (_server != null)
        {
            _server.Config.ServerName = CurrentServerName;
            _server.Config.ServerDescription = CurrentServerDescription;
        }
        ScheduleSave();
    }

    private Options ReadOptions()
    {
        try
        {
            if (!App.Checking && File.Exists(OptionsFile))
            {
                var value = JsonSerializer.Deserialize<Options>(File.ReadAllText(OptionsFile));
                if (value?.Link != null && !string.IsNullOrWhiteSpace(value.GameDir))
                {
                    value.Link.Validate();
                    return value;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return new(_games.GameDir, true, Profiles[2], "本机双端测试", "", ModLaunchMode.LastFixed);
    }

    private void ScheduleSave()
    {
        if (App.Checking) return;
        _saveAt = Environment.TickCount64 + 650;
        _savePending = true;
    }

    private void Save()
    {
        _savePending = false;
        try
        {
            Directory.CreateDirectory(Root);
            var value = new Options(_games.GameDir, _modMode != ModLaunchMode.Minimal, Current, CurrentServerName, CurrentServerDescription, _modMode);
            File.WriteAllText(OptionsFile + ".tmp", JsonSerializer.Serialize(value));
            File.Move(OptionsFile + ".tmp", OptionsFile, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowHint("本次设置无法保存到下次使用。");
        }
    }

    private void SetModModeRadio(ModLaunchMode mode)
    {
        ModeLastFixed.IsChecked = mode == ModLaunchMode.LastFixed;
        ModeCoreOnly.IsChecked = mode == ModLaunchMode.CoreOnly;
        ModeAllMods.IsChecked = mode == ModLaunchMode.AllMods;
        ModeMinimal.IsChecked = mode == ModLaunchMode.Minimal;
    }

    private void ChooseModMode(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !Enum.TryParse<ModLaunchMode>(tag, out var mode))
            return;
        _modMode = mode;
        SetModModeRadio(mode);
        RefreshList();
        if (!_loading) ScheduleSave();
    }

    private void RefreshList()
    {
        Browse.ToolTip = _games.GameDir;
        var mode = _modMode;
        int seq = ++_previewSeq;
        ModModeNote.Text = "计算模组中…";
        if (App.Checking)
        {
            var quick = new ModProfilePreview(mode, [], 0, 0, 0,
                $"模式：{ModProfileBuilder.ModeDisplayName(mode)}", "自检模式下跳过全盘扫描。");
            ModModeNote.Text = quick.SummaryText;
            ModModeBar.ToolTip = quick.TooltipText;
            return;
        }
        _ = Task.Run(() => _games.PreviewMode(mode)).ContinueWith(t =>
        {
            if (seq != _previewSeq || _closing) return;
            if (t.IsCompletedSuccessfully)
            {
                ModModeNote.Text = t.Result.SummaryText;
                ModModeBar.ToolTip = t.Result.TooltipText;
            }
            else
            {
                ModModeNote.Text = "模组扫描失败";
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // Initialize launch options before opening the test room.
    private async void Ready(object sender, RoutedEventArgs e)
    {
        var args = Environment.GetCommandLineArgs();
        try
        {
            var s = Current;
            if (App.Checking)
            {
                _ownerPort = CheckPort(args, "--owner-port=");
                _friendPort = CheckPort(args, "--friend-port=");
            }
            _server = new RimSphereServerHost(new ServerConfig
            {
                BindAddress = "127.0.0.1", Port = _ownerPort, DatabasePath = ":memory:",
                MaxPlayers = 2, ServerName = CurrentServerName, ServerDescription = CurrentServerDescription,
                EnableLanDiscovery = false, EnforceModPolicy = true, EnableMotionPreview = true,
                BlockDevMode = false,
                AllowPvpWar = true,
                NewColonyProtectionHours = 0,
                WarPrepMinutes = 0,
                PostBattleProtectionHours = 0,
                CombatLogGraceSeconds = 15
            }, msg => { if (msg.Contains("快传不可用")) _motionUnavailable = true; }, sessionOnlySettlements: true);
            _server.Start();
            if (_motionUnavailable) throw new InvalidOperationException("房主的快传端口已被占用。");
            _link = new LoopbackLink(_server.BoundPort, s.DelayMs, s.JitterMs, s.LossPercent, s.Kbps, listenPort: _friendPort);
            _ownerPort = _server.BoundPort;
            _friendPort = _link.Port;
            OwnerAddress.Content = $"127.0.0.1:{_ownerPort}";
            FriendAddress.Content = $"127.0.0.1:{_friendPort}";
            _link.Configure(s);
        }
        catch (Exception ex)
        {
            if (App.Checking)
            {
                Application.Current.Exit += (_, e) => e.ApplicationExitCode = 1;
                File.WriteAllText(App.CheckPrefix + ".txt", ex.ToString());
                Close();
                return;
            }
            MessageBox.Show(this, "本机测试服启动失败。请确认 35770、35771 没有被旧测试占用。\n" + ex.Message,
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            Close();
            return;
        }
        _lastTime = Environment.TickCount64;
        RefreshStatus();
        _timer.Start();
#if DEBUG
        if (args.Contains("--check"))
        {
            await RunChecks();
            return;
        }
#endif
        if (args.Contains("--launch"))
        {
            _modMode = ModLaunchMode.LastFixed;
            SetModModeRadio(_modMode);
            await Start(true, true, automatic: true);
        }
    }

    private static int CheckPort(string[] args, string prefix)
    {
        string? option = args.FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.Ordinal));
        if (option == null) return 0;
        if (int.TryParse(option[prefix.Length..], out var value) && value is >= 40000 and <= 65535)
            return value;
        throw new ArgumentException("自检请选用 40000 至 65535 的临时端口，或留空自动分配。");
    }

    private LinkSettings Current => new(Delay.Value, Jitter.Value, Loss.Value, Up.Value, Down.Value);

    private void ShowSettings(LinkSettings value)
    {
        Up.Set(value.Kbps);
        Down.Set(value.Rate(true));
        Delay.Set(value.DelayMs);
        Jitter.Set(value.JitterMs);
        Loss.Set(value.LossPercent);
        Apply();
    }

    private void Apply()
    {
        var s = Current;
        _link?.Configure(s);
        var modes = new[] { Clean, Normal, Weak, Bad };
        int preset = Array.IndexOf(Profiles, s);
        for (int i = 0; i < modes.Length; i++) modes[i].IsChecked = i == preset;
        if (_link != null)
        {
            ScheduleSave();
            RefreshStatus();
        }
    }

    private void UsePreset(object sender, RoutedEventArgs e)
    {
        int index = int.Parse((string)((RadioButton)sender).Tag);
        if (index == 0 && _link != null)
        {
            _link.PauseDownstream(0);
            _resume = 0;
        }
        ShowSettings(Profiles[index]);
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        long now = Environment.TickCount64;
        bool owner = _games.OwnerRunning, guest = _games.FriendRunning, starting = _opening != null;
        bool ready = _link != null && !starting && !_closing;
        Launch.Content = starting ? "正在启动…" : owner && guest ? "已双开" : owner || guest ? "补开另一端" : "启动双开";
        Launch.IsEnabled = ready && (!owner || !guest);
        StartOwner.IsEnabled = ready && !owner;
        StartFriend.IsEnabled = ready && !guest;
        ModeLastFixed.IsEnabled = ModeCoreOnly.IsEnabled = ModeAllMods.IsEnabled = ModeMinimal.IsEnabled = Browse.IsEnabled = ready && !owner && !guest;
        ExitGames.IsEnabled = starting || guest || owner;
        if (_link == null || _server == null) return;
        var players = _server.GetOnlinePlayersSnapshot().Where(p => p.Online).ToArray();
        bool relay = _link.GuestConnected;
        if (!App.Checking && players.Length < 2 && now >= _inspectAt)
        {
            _defaultLink = UsingDefaultPort();
            _inspectAt = now + 2500;
        }
        ShowConnection(players, relay, _defaultLink, owner, guest, now);
        Gap.IsEnabled = now >= _resume && _guestOnline;
        Gap.Content = now >= _resume ? "断流 2 秒" : $"恢复中 {(_resume-now)/1000d:F1}s";
        if (now - _lastTime >= 950)
        {
            long up = _link.UploadBytes, down = _link.DownloadBytes;
            double scale = 1d / (1000d * (now - _lastTime));
            UpNow.Text = $"{(up - _lastUp) * scale:F2} MB/s";
            DownNow.Text = $"{(down - _lastDown) * scale:F2} MB/s";
            long dropped = _link.UdpDropped;
            Lost.Text = $"{dropped} / {dropped + _link.UdpForwarded}";
            Lost.ToolTip = "本次测试台启动后的累计数据，含快传连接和保活消息。";
            _lastUp = up;
            _lastDown = down;
            _lastTime = now;
        }
        if (_savePending && now >= _saveAt) Save();
    }

    // Only look for an established connection to the game's normal loopback port.
    // No active probe: an unrelated game or server must not receive a connection.
    private static bool UsingDefaultPort()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Any(c =>
                c.State == TcpState.Established && c.RemoteEndPoint.Port == ProtocolConstants.DefaultPort &&
                IPAddress.IsLoopback(c.RemoteEndPoint.Address));
        }
        catch (NetworkInformationException) { return false; }
    }

    private void UpdatePolicyNote()
    {
        if (_server == null) return;
        bool allowDev = !_server.Config.BlockDevMode;
        bool allowPvp = _server.Config.AllowPvpWar;
        DevPolicyNote.Text = $"当前：{(allowDev ? "允许开发者" : "仅管理开发者")} · {(allowPvp ? "允许敌对" : "和平模式")}";
        var selected = _server.Config.HomeClock switch
        {
            "normal" => HomeNormal,
            "keep" => HomeKeep,
            _ => HomePause
        };
        // The in-game admin dialog can also change this while the desk is open.
        selected.IsChecked = true;
        HomeClockNote.Text = $"全服 · {selected.Content}";
    }

    private void ChooseHomeClock(object sender, RoutedEventArgs e)
    {
        if (_server == null || sender is not RadioButton { Tag: string policy } ||
            policy is not ("pause" or "normal" or "keep") || policy == _server.Config.HomeClock) return;
        _server.Config.HomeClock = policy;
        _server.BroadcastSystemNotice("HOME_CLOCK", policy, isWarning: false);
        UpdatePolicyNote();
        ShowHint("独立建家后去共管别人的基地时生效，手动暂停优先。");
    }

    private void DevModeToggled(object sender, RoutedEventArgs e)
    {
        if (_server == null) return;
        bool allow = AllowDevMode.IsChecked == true;
        _server.Config.BlockDevMode = !allow;
        _server.BroadcastDeveloperPolicy();
        UpdatePolicyNote();
        ShowHint(allow ? "已允许所有测试端开启开发者模式（已实时同步）。" : "已限制仅管理员可开启开发者模式（已实时同步）。");
    }

    private void PvpToggled(object sender, RoutedEventArgs e)
    {
        if (_server == null) return;
        bool allow = AllowPvpCheck.IsChecked == true;
        _server.Config.AllowPvpWar = allow;
        _server.BroadcastPvpPolicy();
        UpdatePolicyNote();
        ShowHint(allow ? "已切换为全局敌对模式（允许互相进攻，已实时同步）。" : "已切换为全局和平模式（禁止玩家间进攻，已实时同步）。");
    }

    private (PlayerInfoDto? Owner, PlayerInfoDto? Friend) ResolveDeskPlayers(PlayerInfoDto[] players)
    {
        PlayerInfoDto? owner = players.FirstOrDefault(p => string.Equals(p.DisplayName, "Owner", StringComparison.OrdinalIgnoreCase));
        PlayerInfoDto? friend = players.FirstOrDefault(p => string.Equals(p.DisplayName, "Friend", StringComparison.OrdinalIgnoreCase));
        if (owner == null)
            owner = players.FirstOrDefault(p => p.Mode == PlayMode.Independent && p != friend);
        if (friend == null)
            friend = players.FirstOrDefault(p => p != owner);
        return (owner, friend);
    }

    private void ToggleOwnerAdmin(object sender, RoutedEventArgs e)
    {
        if (_server == null) return;
        var (owner, _) = ResolveDeskPlayers(_server.GetOnlinePlayersSnapshot().Where(p => p.Online).ToArray());
        if (owner == null) return;
        bool makeAdmin = owner.Role < PlayerRole.Admin;
        var (_, msg) = _server.SetPlayerAdminRole(owner.PlayerId, makeAdmin, "CoopDesk");
        ShowHint(msg);
        RefreshStatus();
    }

    private void ToggleFriendAdmin(object sender, RoutedEventArgs e)
    {
        if (_server == null) return;
        var (_, friend) = ResolveDeskPlayers(_server.GetOnlinePlayersSnapshot().Where(p => p.Online).ToArray());
        if (friend == null) return;
        bool makeAdmin = friend.Role < PlayerRole.Admin;
        var (_, msg) = _server.SetPlayerAdminRole(friend.PlayerId, makeAdmin, "CoopDesk");
        ShowHint(msg);
        RefreshStatus();
    }

    private void ShowConnection(PlayerInfoDto[] players, bool relay, bool defaultPort,
        bool ownerRunning, bool friendRunning, long now)
    {
        if (_server != null)
        {
            bool allowDev = !_server.Config.BlockDevMode;
            if (AllowDevMode.IsChecked != allowDev)
                AllowDevMode.IsChecked = allowDev;
            bool allowPvp = _server.Config.AllowPvpWar;
            if (AllowPvpCheck.IsChecked != allowPvp)
                AllowPvpCheck.IsChecked = allowPvp;
            UpdatePolicyNote();
        }

        var (owner, friend) = ResolveDeskPlayers(players);
        OwnerAdminBtn.IsEnabled = owner != null;
        OwnerAdminBtn.Content = owner != null && owner.Role >= PlayerRole.Admin ? "撤销管理" : "设为管理";
        FriendAdminBtn.IsEnabled = friend != null;
        FriendAdminBtn.Content = friend != null && friend.Role >= PlayerRole.Admin ? "撤销管理" : "设为管理";

        bool dualIndependent = players.Length == 2 && players.All(p => p.Mode == PlayMode.Independent);
        bool wrongMode = players.Length == 2 && players.All(p => p.Mode == PlayMode.PureCoop);
        bool direct = !relay && (friend is { Mode: PlayMode.PureCoop } || (players.Length == 2 && !dualIndependent));
        _guestOnline = relay && friend != null && !wrongMode;
        bool joined = !dualIndependent && _guestOnline && owner != null && !string.IsNullOrEmpty(owner.ActiveColonyKey) &&
            friend!.ActiveColonyKey == owner.ActiveColonyKey;
        bool warn = direct || wrongMode || (defaultPort && players.Length < 2 && !_guestOnline);
        Lamp.Fill = warn ? Brushes.Salmon : (joined || dualIndependent) ? Brushes.Aquamarine : Brushes.Gold;
        Online.Text = $"测试服  {players.Length} / 2   ·   " +
            (warn ? "请核对连接" : dualIndependent ? "双独立殖民地" : joined ? "已共管" : players.Length == 0 ? "未接入" : "已连接");
        string waiting(bool running) => running ? "游戏已开 · 未接入" : "未接入";
        OwnerState.Text = owner != null ? (owner.Role >= PlayerRole.Admin ? "管理" : "玩家") : waiting(ownerRunning);
        FriendState.Text = direct ? "直连" : wrongMode ? "双纯共管" :
            friend != null ? (friend.Role >= PlayerRole.Admin ? "管理" : (joined ? "共管" : "玩家")) :
            relay ? "等待登录" : waiting(friendRunning);
        var teal = (Brush)FindResource("Teal");
        OwnerState.Foreground = owner == null ? Amber : teal;
        FriendState.Foreground = friend != null ? teal : Amber;
        NoticeBar.Background = (joined || dualIndependent) ? OnlineBackground : Waiting;
        Notice.Foreground = (joined || dualIndependent) ? teal : Amber;
        Notice.Text = direct ? $"队友绕过了模拟入口。房主保留 {_ownerPort}，队友请断开后连接 {_friendPort}。"
            : wrongMode ? $"两端都选了纯共管，至少一端需要进入自己的殖民地。"
            : warn ? $"检测到本机有连接走 25670，未经过测试台。请勿在游戏内开服，房主连 {_ownerPort}，队友连 {_friendPort}。"
            : dualIndependent ? "双独立殖民地已连接，可测试星球同步、空投舱/穿梭机支援、双图切换与共控开关。"
            : joined ? "房主与队友已进入同一殖民地。调整网络只影响队友，点击地址可复制。"
            : owner == null && _guestOnline ? $"队友已接入模拟入口。房主请进图点「连接测试台」，直连 {_ownerPort} 并开放共管。"
            : owner != null && friend != null ? "两端已登录。房主开放共管后队友即可申请加入。"
            : owner != null ? $"房主已登录。队友请连接 {_friendPort}（可选纯共管或独立开档）。"
            : $"测试服已内置。两边都点「连接测试台」，房主直连 {_ownerPort}，队友走 {_friendPort}。";

        var s = Current;
        string label = Array.IndexOf(Profiles, s) < 0 ? "自定义 · " : "";
        bool clean = s == Profiles[0];
        bool lossOnly = s.LossPercent > 0 && s with { LossPercent = 0 } == Profiles[0];
        long total = _link!.UdpDropped + _link.UdpForwarded;
        if (!_guestOnline) _udpAt = 0;
        else if (total != _lastUdp) _udpAt = now;
        _lastUdp = total;
        bool udp = _udpAt != 0 && now - _udpAt < 5000;
        bool paused = now < _resume;
        string ping = friend?.PingMs > 0 ? $"实测往返 {friend.PingMs} ms" : "等待测速";
        Profile.Foreground = _guestOnline && !paused && !(lossOnly && !udp) ? teal : Amber;
        Profile.Text = label + (!_guestOnline ? "模拟未生效" : paused ? "断流中" :
            clean ? "原速" : lossOnly && !udp ? "等待快传" : "模拟中") +
            (_guestOnline ? " · " + ping : "");
        if (now < _hintEnd) return;
        Hint.Text = !_guestOnline ? relay ? "模拟入口有连接，尚未确认队友登录。"
                : $"模拟入口 {_friendPort} 暂无连接。点击上方地址可复制。"
            : paused ? "已暂停队友下载，即将自动恢复。"
            : clean ? "原速转发，未添加延迟、限速或丢包。"
            : !udp ? "近期无快传流量，快传丢包设置不影响主连接。"
            : "快传通道有流量。往返时间由队友游戏上报。";
    }

    private void Interrupt(object sender, RoutedEventArgs e)
    {
        if (_link == null || !_guestOnline || !_link.GuestConnected) return;
        _resume = Environment.TickCount64 + 2000;
        _link.PauseDownstream(2000);
        ShowHint("队友下载已暂停，两秒后自动恢复。");
        RefreshStatus();
    }

    internal static void ShowHint(string message)
    {
        if (Application.Current.MainWindow is not MainWindow w) return;
        w.Hint.Text = message;
        w._hintEnd = Environment.TickCount64 + 3500;
    }

    private void Copy(object sender, RoutedEventArgs e)
    {
        string address = (string)((Button)sender).Content;
        try { Clipboard.SetText(address); ShowHint($"已复制 {address}"); }
        catch (System.Runtime.InteropServices.COMException) { ShowHint("剪贴板忙，请再点一次。"); }
    }

    private void Folder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Root);
            Process.Start(new ProcessStartInfo(_games.RunPath ?? Root) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }

    private void PickGame(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择 RimWorld.exe", Filter = "RimWorld|RimWorld.exe",
            InitialDirectory = _games.GameDir, CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        _games.GameDir = Path.GetDirectoryName(dialog.FileName)!;
        RefreshList();
        ScheduleSave();
    }

    private async void OpenGames(object sender, RoutedEventArgs e) =>
        await Start(sender != StartFriend, sender != StartOwner);

    private async Task Start(bool owner, bool guest, bool automatic = false)
    {
        if (_opening != null || _closing || _link == null) return;
        if (!_games.OwnerRunning && !_games.FriendRunning && Process.GetProcessesByName("RimWorld").Length != 0 &&
            (automatic ||
            MessageBox.Show(this, "检测到已有游戏窗口。继续会额外占用内存，确定还要启动吗？", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes))
        {
            ShowHint("已有其他游戏在运行，已避免重复启动。");
            return;
        }
        RefreshList();
        using var cancel = new CancellationTokenSource();
        _opening = cancel;
        RefreshStatus();
        try
        {
            await _games.StartAsync(_modMode, owner, guest, cancel.Token);
            ScheduleSave();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally
        {
            _opening = null;
            if (!_closing) RefreshStatus();
        }
    }

    private void StopGames(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "向这次启动的游戏发送正常关闭请求？请先保存需要保留的进度。",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _opening?.Cancel();
        _games.CloseGames();
        ShowHint("已请求退出，请在游戏窗口里确认。");
    }

    private async void CloseDesk(object? sender, CancelEventArgs e)
    {
        if (_done) return;
        e.Cancel = true;
        if (_closing) return;
        if (!App.Checking && (_opening != null || _games.OwnerRunning || _games.FriendRunning || _link?.GuestConnected == true ||
            _server?.GetOnlinePlayersSnapshot().Count > 0) &&
            MessageBox.Show(this, "退出测试台会停止本机联机，已启动的游戏窗口将保留。确定退出？",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _closing = true;
        _timer.Stop();
        _opening?.Cancel();
        IsEnabled = false;
        if (_savePending) Save();
        await Task.Yield();
        try
        {
            if (_link != null) await _link.DisposeAsync();
        }
        finally
        {
            if (_server != null) await _server.DisposeAsync();
            _done = true;
            Close();
        }
    }
}
