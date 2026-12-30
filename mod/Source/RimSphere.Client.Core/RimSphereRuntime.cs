using System.Text.Json;
using System.Text.Json.Nodes;
using RimSphere.Protocol;
using RimSphere.Transport;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimSphere.Client;

public sealed record ChatLogEntry(
    ChatChannel Channel,
    string SenderName,
    string Text,
    long UnixTime,
    string SenderId = "",
    string TargetPlayerId = "",
    string TargetName = "");

/// <summary>
/// Central client runtime bridging background network I/O with RimWorld 1.7's main thread.
/// </summary>
public static class RimSphereRuntime
{
    public static readonly RimSphereClientTransport Transport = new();
    internal static ManagedGame? OnlineSave { get; private set; }
    internal static UI.HomeSavePicker? HomeSaves { get; private set; }

    internal static void ShowHomeSaves()
    {
        ClearHomeSaves();
        HomeSaves = new UI.HomeSavePicker(ConnectionAddress, LocalPlayerId);
        if (Find.WindowStack != null && !Find.WindowStack.IsOpen<UI.Dialog_JoinRimSphere>())
            Find.WindowStack.Add(new UI.Dialog_JoinRimSphere());
    }

    internal static void ClearHomeSaves()
    {
        HomeSaves?.Cancel();
        HomeSaves = null;
    }
    internal static bool WaitingForSave => OnlineSave is { Ready: false };

    public static bool IsConnected => Transport.IsConnected && Welcomed;
    public static bool IsConnecting { get; private set; }
    public static bool Welcomed { get; private set; }
    public static string ServerName { get; private set; } = string.Empty;
    internal static string ServerDescription { get; private set; } = "";
    internal static string ConnectionAddress { get; private set; } = "";
    private static bool _publicConnection;
    private static int _serverCapacity;
    private static bool _serverLocked;
    internal static bool ServerBlockDevMode { get; private set; }
    internal static bool ServerAllowPvpWar { get; private set; } = true;
    private static string _registeredName = "";
    private static int _registeredTileId = -1;
    private static int _registeredLayerId = -1;
    private static float _lastCoopJoinRequestAt;
    private static string _lastCoopJoinRequestKey = "";
    private static string _pendingMenuStatus = string.Empty;
    private static bool _reopenJoinOnMenu;
    private static bool _pendingReopenJoinDialog;
    private static string _localPassword = "";

    internal static void SetPendingMenuStatus(string message, bool reopenJoinDialog = false)
    {
        _pendingMenuStatus = message ?? string.Empty;
        _reopenJoinOnMenu = reopenJoinDialog;
    }
    private static LanServerBeacon? _hostRoom;
    private static string? _pendingListing;
    internal static bool LanVisible { get; private set; }
    internal static bool CanAdvertiseRoom => LocalServerRunning || (IsConnected && LocalRole == PlayerRole.SuperAdmin);
    internal static int ListedOnlinePlayers => IsConnected && (!LocalServerRunning ||
        ConnectionAddress == GetHostLocalConnectAddress()) ? Players.Count : -1;
    internal static string RoomName => _hostRoom?.ServerName ?? ServerName;
    internal static string RoomDescription => _hostRoom?.ServerDescription ?? ServerDescription;
    internal static void Advertise(string address)
    {
        if (!CanAdvertiseRoom || !PublicRoomListing.TryEndpoint(address, out var host, out int port)) return;
        SteamRoomDirectory.Advertise(new LanServerBeacon
        {
            HostAddress = host, TcpPort = port, ServerName = RoomName, ServerDescription = RoomDescription,
            MaxPlayers = _hostRoom?.MaxPlayers ?? _serverCapacity, OnlinePlayers = ListedOnlinePlayers,
            PasswordProtected = _hostRoom?.PasswordProtected ?? _serverLocked
        });
    }
    public static string LocalPlayerId { get; private set; } = string.Empty;
    public static PlayerRole LocalRole { get; private set; } = PlayerRole.Player;
    public static PlayMode ActiveMode { get; private set; } = PlayMode.Independent;
    public static void SetActiveMode(PlayMode mode) => ActiveMode = mode;
    public static WorldParamsDto? ServerWorldParams { get; private set; }
    public static bool ServerWorldNeedsSetup { get; private set; }
    public static List<ModDescriptor> ServerRequiredMods { get; private set; } = new();
    internal static (string Reason, List<ModDescriptor> HostMods, List<string> BlockedMods)? LastHostModMismatch { get; private set; }
    internal static void RememberHostModMismatch(string reason, List<ModDescriptor> hostMods, List<string> blockedMods) =>
        LastHostModMismatch = (reason, hostMods, blockedMods);
    public static int AllowedClientOptionalMods { get; private set; }
    public static string LastStatusMessage { get; private set; } = string.Empty;
    public static bool PendingWorldCreationFlow { get; set; }

    internal static string DisplayEndpoint =>
        FormatDisplayEndpoint(ConnectionAddress.Length > 0 ? ConnectionAddress : Transport.Endpoint);

    internal static string FormatDisplayEndpoint(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return string.Empty;
        if (!ServerAccounts.TryParseAddress(address, out string host, out int port))
            return address.Trim();
        return PublicDirectoryClient.FormatDisplayHost(host, port, preferDomainOnly: true);
    }

    internal static string FormatEditableAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return string.Empty;
        if (!ServerAccounts.TryParseAddress(address, out string host, out int port))
            return address.Trim();
        return port == ProtocolConstants.DefaultPort ? host : ServerAccounts.Address(host, port);
    }

    internal static string FormatRoleName(PlayerRole role) => role switch
    {
        PlayerRole.SuperAdmin => RimText.Get("超级管理员"),
        PlayerRole.Admin => RimText.Get("管理员"),
        PlayerRole.Moderator => RimText.Get("协管"),
        _ => RimText.Get("普通玩家")
    };

    internal static string FormatRejectDetail(RejectPacket reject)
    {
        string raw = RimText.Received((reject.Detail ?? string.Empty).Trim());
        return reject.Reason switch
        {
            RejectReason.WrongPassword => string.IsNullOrEmpty(raw) || raw.Contains("Incorrect server password", StringComparison.OrdinalIgnoreCase)
                ? RimText.Get("房间密码错误，请检查密码后重试。")
                : raw,
            RejectReason.ServerFull => string.IsNullOrEmpty(raw) || raw.StartsWith("Server is full", StringComparison.OrdinalIgnoreCase)
                ? RimText.Get("服务器人数已满，请稍后再试。")
                : raw,
            RejectReason.GameVersionMismatch => string.IsNullOrEmpty(raw) || raw.StartsWith("RimWorld version mismatch", StringComparison.OrdinalIgnoreCase)
                ? string.Format(RimText.Get("RimWorld 游戏版本不匹配：{0}"), raw)
                : raw,
            RejectReason.InvalidName => string.IsNullOrEmpty(raw) || raw.StartsWith("Display name", StringComparison.OrdinalIgnoreCase)
                ? RimText.Get("玩家昵称格式无效（须为 1~32 个字符）。")
                : raw,
            RejectReason.Banned => string.IsNullOrEmpty(raw) || raw.StartsWith("You are banned", StringComparison.OrdinalIgnoreCase)
                ? RimText.Get("你已被此服务器封禁。")
                : raw,
            _ => string.IsNullOrEmpty(raw) ? RimText.Get("服务器拒绝了连接。") : raw
        };
    }

    public static List<PlayerInfoDto> Players { get; private set; } = new();
    public static List<SettlementInfoDto> Settlements { get; private set; } = new();
    public static List<DiplomacyPairDto> DiplomacyPairs { get; private set; } = new();
    public static List<ExchangeOfferDto> ExchangeOffers { get; private set; } = new();
    public static List<LogisticsHistoryRow> Shipments { get; private set; } = new();
    public static List<ChatLogEntry> ChatHistory { get; } = new();

    private static float _nextHeartbeatRealtime;
    private static IDisposable? _embeddedServerHandle;
    private static bool _manualDisconnect;
    private static string _lastPassword = string.Empty;
    private static float _nextAutoReconnectRealtime;
    private static int _reconnectAttempts;
    private static float _pendingLocalAutoConnectAt;
    private static int _localAutoConnectRetriesRemaining;
    private static bool _pendingLocalAutoStartNewWorld;

    public static string LocalServerBindAddress { get; private set; } = "0.0.0.0";
    public static int LocalServerPort { get; private set; } = ProtocolConstants.DefaultPort;
    public static string LocalServerListenAddress => $"{LocalServerBindAddress}:{LocalServerPort}";
    public static bool LocalServerRunning => _embeddedServerHandle != null;

    public static string GetHostLocalConnectAddress()
    {
        if (string.IsNullOrWhiteSpace(LocalServerBindAddress) ||
            LocalServerBindAddress == "0.0.0.0" ||
            LocalServerBindAddress == "::")
        {
            return $"127.0.0.1:{LocalServerPort}";
        }
        return $"{LocalServerBindAddress}:{LocalServerPort}";
    }

    public static void Connect(string address, string playerName, string password, PlayMode mode) =>
        StartConnection(address, playerName, password, mode, retry: false);

    internal static void ConnectListed(string address, string playerName, string password, PlayMode mode, bool requirePublicAddress) =>
        StartConnection(address, playerName, password, mode, retry: false, requirePublicAddress);

    // Resolve identity and mod policy before opening a session.
    private static void StartConnection(string address, string playerName, string password, PlayMode mode, bool retry, bool requirePublicAddress = false)
    {
        if (!retry && (Replica.CoopRecovery.Waiting || _reconnectAttempts > 0))
            Disconnect(RimText.Get("已手动选择连接"));
        bool listedDomain = PublicDirectoryClient.TryResolveCachedPort(address, out string cachedResolved);
        if (listedDomain)
            address = cachedResolved;
        if (!GameAddress.TryParse(address, out var service))
        {
            LastStatusMessage = RimText.Get("请输入 IP、域名或 wss://play.example.com，可指定端口。");
            RimSphereLog.Warn("CLIENT", LastStatusMessage);
            Messages.Message(LastStatusMessage, MessageTypeDefOf.RejectInput, false);
            return;
        }

        try
        {
            if (!LocalServerRunning) SteamRoomDirectory.Stop();
            var (host, port, secure) = service;
            // Public directories and Steam store host and port, not a URI.
            if (port == 443 && (requirePublicAddress || listedDomain || !System.Net.IPAddress.TryParse(host, out _)))
                secure = true;
            // Preserve a previously verified WSS login if the local resolver temporarily loses SRV.
            if (!secure && port == ProtocolConstants.DefaultPort && !PublicDirectoryClient.HasExplicitPort(address) &&
                RimSphereMod.Settings.AccountFor(new GameAddress(host, 443, true).Key).AuthToken.Length != 0)
            {
                port = 443;
                secure = true;
            }
            ConnectionAddress = new GameAddress(host, port, secure).Key;
            _publicConnection = requirePublicAddress;
            var account = RimSphereMod.Settings.AccountFor(ConnectionAddress);
            RimSphereMod.Settings.SyncSteamDefaults(writeIfChanged: false);
            RimSphereMod.Settings.ApplyUserEditedName(playerName);
            bool hidePortOnSave = port == ProtocolConstants.DefaultPort || PublicDirectoryClient.TryResolveCachedPort(host, out _);
            RimSphereMod.Settings.LastServerAddress = !secure && hidePortOnSave ? host : ConnectionAddress;
            RimSphereMod.Settings.Write();

            bool allowSteam = !SteamIdentity.IsCoopLabProfile();
            string effectivePlayerId = PlayerIdentityRules.ResolveEffectivePlayerId(account.PlayerId, SteamIdentity.SteamId64, allowSteam);
            string effectiveAuthToken = string.IsNullOrWhiteSpace(account.PlayerId) ? string.Empty : account.AuthToken;

            _manualDisconnect = false;
            _lastPassword = password ?? string.Empty;
            if (!retry) _reconnectAttempts = 0;
            _nextAutoReconnectRealtime = 0f;
            Welcomed = false;
            IsConnecting = true;
            ActiveMode = mode;
            LastStatusMessage = "RimSphere_Status_Connecting".Translate(DisplayEndpoint);

            var game = Current.Game;
            var gameComp = game?.GetComponent<RimSphereGameComponent>();
            var activeMods = MultiModScanner.CaptureActiveMods();
            var hello = new HelloPacket
            {
                SupportsRoomInfo = true,
                SupportsManagedSaves = mode == PlayMode.Independent,
                SupportsWorldSetup = true,
                SupportsMotionPreview = mode == PlayMode.PureCoop && RimSphereMod.Settings.EnableMotionPreview,
                SupportsWalkRoutes = mode == PlayMode.PureCoop && RimSphereMod.Settings.EnableRoutePlayback,
                ProtocolVersion = ProtocolConstants.ProtocolVersion,
                GameVersion = VersionControl.CurrentVersionStringWithRev,
                PlayerId = effectivePlayerId,
                AuthToken = effectiveAuthToken,
                DisplayName = RimSphereMod.Settings.PlayerName,
                Password = password ?? string.Empty,
                RequestedMode = mode,
                SaveGuid = gameComp?.SaveGuid ?? string.Empty,
                SaveTicksGame = game?.tickManager?.TicksGame ?? 0,
                DevModeEnabled = Prefs.DevMode,
                ActiveMods = activeMods
            };

            RimSphereLog.Diagnostic("CLIENT", $"正在连接 {host}:{port}（玩家={hello.DisplayName}，模式={mode}，Mod={activeMods.Count}，场景={Current.ProgramState}）");
            Transport.Connect(host, port, hello, requirePublicAddress, resolved => RimSphereMod.Settings.AccountFor(resolved), secure);
        }
        catch (Exception ex)
        {
            IsConnecting = false;
            Welcomed = false;
            LastStatusMessage = string.Format(RimText.Get("连接失败：{0}"), ex.Message);
            RimSphereLog.Error("CLIENT", $"Connect({address}) 异常", ex);
            Messages.Message(LastStatusMessage, MessageTypeDefOf.RejectInput, false);
        }
    }

    internal static void ReturnedToMenu()
    {
        bool active = Welcomed || IsConnecting || Transport.IsConnected || _nextAutoReconnectRealtime > 0f ||
            _pendingLocalAutoConnectAt > 0f || LocalServerRunning;
        if (!active) return;
        RimSphereLog.Info("CLIENT", "已返回主菜单，结束上一局联机。");
        bool reopen = _reopenJoinOnMenu;
        _reopenJoinOnMenu = false;
        DisconnectCore(RimText.Get("已返回主菜单"), sceneUnloaded: true);
        if (LocalServerRunning) StopLocalDedicatedServer();
        if (!string.IsNullOrEmpty(_pendingMenuStatus))
        {
            LastStatusMessage = _pendingMenuStatus;
            _pendingMenuStatus = string.Empty;
        }
        if (reopen)
        {
            ActiveMode = PlayMode.PureCoop;
            _pendingReopenJoinDialog = true;
        }
    }

    public static void Disconnect(string reason = "已主动断开连接") =>
        DisconnectCore(reason, sceneUnloaded: false);

    private static void DisconnectCore(string reason, bool sceneUnloaded)
    {
        _manualDisconnect = true;
        _pendingLocalAutoConnectAt = 0f;
        _localAutoConnectRetriesRemaining = 0;
        _pendingLocalAutoStartNewWorld = false;
        _lastPassword = string.Empty;
        _nextAutoReconnectRealtime = 0f;
        _reconnectAttempts = 0;
        PendingWorldCreationFlow = false;
        Transport.Disconnect(reason);
        ClearSession(sceneUnloaded);
        ActiveMode = PlayMode.Independent;
        LastStatusMessage = "RimSphere_Status_Disconnected".Translate();
    }

    private static void ClearSession(bool sceneUnloaded, bool reconnecting = false)
    {
        bool hold = reconnecting && !sceneUnloaded && Replica.CoopRecovery.Hold(hostLeft: false);
        UI.CoopAccess.Clear(reconnecting);
        World.LandClient.Reset();
        Replica.ReplicaTradeHost.Clear();
        Replica.ReplicaTradeClient.Clear();
        ClearHomeSaves();
        OnlineSave = null;
        if (!LocalServerRunning) SteamRoomDirectory.Stop();
        ServerDescription = _registeredName = "";
        _registeredTileId = -1;
        _registeredLayerId = -1;
        _lastCoopJoinRequestAt = 0f;
        _lastCoopJoinRequestKey = "";
        IsConnecting = false;
        Welcomed = false;
        _nextHeartbeatRealtime = 0f;
        ServerName = LocalPlayerId = string.Empty;
        LocalRole = PlayerRole.Player;
        ServerBlockDevMode = false;
        ServerAllowPvpWar = true;
        ServerWorldParams = null;
        ServerWorldNeedsSetup = false;
        ServerRequiredMods = new();
        LastHostModMismatch = null;
        AllowedClientOptionalMods = 0;
        Players = new();
        Settlements = new();
        DiplomacyPairs = new();
        ExchangeOffers = new();
        Shipments = new();
        ChatHistory.Clear();
        UI.ChatAlerts.Clear();
        Replica.CoopSelections.Clear();
        World.WorldPointers.Clear();
        World.TravelSync.Disconnect();
        Combat.RaidAidManager.ResetLocalHelp();
        Replica.ReplicaHostSampler.ClearAll();
        if (!hold) Replica.ReplicaClientManager.CloseReplica(notifyServer: false, sceneUnloaded: sceneUnloaded);
    }

    /// <summary>Called once per frame on RimWorld's main thread via Harmony Root.Update postfix.</summary>
    public static void MainThreadUpdate()
    {
        SteamRoomDirectory.Update();
        UI.CoopAccess.UpdateTools();
        Replica.ReplicaFrameMonitor.Begin();
        Replica.ReplicaBackground.Update(IsConnected && Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica &&
            Replica.ReplicaClientManager.HasActiveReplica);
        Replica.ReplicaClientManager.MeasureViewerFrame();
        Transport.DrainEvents(HandleTransportEvent, maxPerTick: 48,
            recoverStale: Replica.ReplicaClientManager.HasActiveReplica);
        Replica.CoopRecovery.Tick();
        Replica.ReplicaClientManager.FlushMotion();
        Transport.DrainPreviews(Replica.ReplicaClientManager.ApplyPreview);
        if (IsConnected && !LongEventHandler.AnyEventNowOrWaiting)
        {
            World.LandClient.Update();
            if (HomeSaves != null && Current.ProgramState == ProgramState.Playing)
            {
                PendingWorldCreationFlow = false;
                ClearHomeSaves();
            }
            OnlineSave?.Tick();
            // First-time players choose a site before they can upload a save.
            // Only world pointers may run while the first save is still pending.
            if (!Replica.CoopRecovery.Waiting && (!WaitingForSave ||
                (World.LandClient.Independent && World.WorldPointers.ChoosingSite)))
                World.WorldPointers.Tick();
        }
        Replica.ReplicaFrameMonitor.AfterDrain();
        Replica.ReplicaClientManager.TickFrameBudgetAndInterpolation();
        Replica.ReplicaFrameMonitor.AfterPlayback();
        Replica.ReplicaItemSync.FlushForbid();
        if (IsConnected && !Replica.CoopRecovery.Waiting && !WaitingForSave && !LongEventHandler.AnyEventNowOrWaiting)
        {
            Replica.CoopSelections.Tick();
            Replica.ReplicaTradeHost.Tick();
            Replica.ReplicaTradeClient.Tick();
            World.TravelSync.Tick();
            if (Replica.ReplicaClientManager.HasActiveReplica)
            {
                Replica.ReplicaClientManager.ReportViewport();
                Replica.ReplicaZoneSync.Tick();
                Replica.ReplicaBillSync.Tick();
                Replica.ReplicaPawnSync.Tick();
                Replica.ReplicaCargoSync.Tick();
                Compat.ComponentBridge.Tick();
            }
        }

        // Delayed auto-connect right after launching the local embedded server.
        if (_pendingLocalAutoConnectAt > 0f && UnityEngine.Time.realtimeSinceStartup >= _pendingLocalAutoConnectAt)
        {
            _pendingLocalAutoConnectAt = 0f;
            if (!IsConnected && !IsConnecting && LocalServerRunning)
            {
                PendingWorldCreationFlow = _pendingLocalAutoStartNewWorld && Current.ProgramState == ProgramState.Entry;
                Connect(GetHostLocalConnectAddress(), RimSphereMod.Settings.PlayerName, _localPassword, PlayMode.Independent);
            }
        }

        // Polite exponential-backoff auto-reconnect for 10+ player long-running servers on transient network drops.
        if (!IsConnected && !IsConnecting && !_manualDisconnect &&
            _pendingLocalAutoConnectAt <= 0f &&
            RimSphereMod.Settings.AutoReconnectOnLoad &&
            _nextAutoReconnectRealtime > 0f &&
            UnityEngine.Time.realtimeSinceStartup >= _nextAutoReconnectRealtime &&
            !string.IsNullOrWhiteSpace(ConnectionAddress))
        {
            _nextAutoReconnectRealtime = 0f;
            StartConnection(ConnectionAddress, RimSphereMod.Settings.PlayerName, _lastPassword, ActiveMode, retry: true, _publicConnection);
        }

        if (_pendingReopenJoinDialog && Current.ProgramState == ProgramState.Entry &&
            !LongEventHandler.AnyEventNowOrWaiting && Find.WindowStack != null)
        {
            _pendingReopenJoinDialog = false;
            if (!Find.WindowStack.IsOpen<UI.Dialog_JoinRimSphere>())
                Find.WindowStack.Add(new UI.Dialog_JoinRimSphere());
            if (!string.IsNullOrEmpty(LastStatusMessage))
                Messages.Message(LastStatusMessage, MessageTypeDefOf.NeutralEvent, false);
        }

        if (IsConnected && !Replica.CoopRecovery.Waiting && !WaitingForSave && Current.ProgramState == ProgramState.Playing && Current.Game != null)
        {
            Replica.ReplicaHostSampler.TickSample();

            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now >= _nextHeartbeatRealtime)
            {
                _nextHeartbeatRealtime = now + 15f; // Low-bandwidth: 1 tiny heartbeat every 15s!
                SendColonyHeartbeatIfReady();
            }
        }
        Replica.ReplicaFrameMonitor.End();
    }

    private static void HandleTransportEvent(ClientTransportEvent ev)
    {
        if (ev.PacketData is not ReplicaDeltaBatchPacket)
            Replica.ReplicaClientManager.FlushMotion();
        switch (ev.Kind)
        {
            case ClientTransportEventKind.Connected:
                LastStatusMessage = string.Format(RimText.Get("已建立连接 {0}，正在握手校验多 Mod 与身份..."), FormatDisplayEndpoint(ev.Message));
                RimSphereLog.Diagnostic("CLIENT", $"已建立连接 {ev.Message}，正在握手校验多 Mod 与身份...");
                break;

            case ClientTransportEventKind.Disconnected:
                // Manual teardown already cleared the session. Keep a rejection reason visible, too.
                if (_manualDisconnect) break;
                bool wasWelcomed = Welcomed;
                int delaySec = RimSphereMod.Settings.AutoReconnectOnLoad
                    ? ReconnectPolicy.DelaySeconds(wasWelcomed, _reconnectAttempts) : 0;
                ClearSession(sceneUnloaded: Current.ProgramState == ProgramState.Entry && Current.Game == null,
                    reconnecting: delaySec > 0);

                if (!_manualDisconnect && LocalServerRunning && _localAutoConnectRetriesRemaining > 0)
                {
                    _localAutoConnectRetriesRemaining--;
                    _pendingLocalAutoConnectAt = UnityEngine.Time.realtimeSinceStartup + 1.0f;
                    LastStatusMessage = string.Format(RimText.Get("本机服务端初始化中，正在自动重试连接本机 ({0})..."), GetHostLocalConnectAddress());
                    RimSphereLog.Diagnostic("CLIENT", $"{LastStatusMessage} 原因：{ev.Message}");
                    break;
                }

                LastStatusMessage = string.Format(RimText.Get("已断开连接：{0}"), RimText.Received(ev.Message));
                RimSphereLog.Warn("CLIENT", LastStatusMessage);
                // Only auto-reconnect if a session had actually completed handshake before dropping;
                // never loop forever on initial connection failures (e.g. proxy/wrong port/CF orange cloud).
                if (delaySec > 0)
                {
                    _reconnectAttempts++;
                    _nextAutoReconnectRealtime = UnityEngine.Time.realtimeSinceStartup + delaySec;
                    LastStatusMessage += string.Format(RimText.Get("（将在 {0:0} 秒后自动重连 #{1}）"), delaySec, _reconnectAttempts);
                }
                else _reconnectAttempts = 0;
                if (!wasWelcomed)
                    Messages.Message(LastStatusMessage, MessageTypeDefOf.RejectInput, false);
                else if (Current.ProgramState == ProgramState.Playing)
                    Messages.Message(LastStatusMessage, MessageTypeDefOf.NeutralEvent, false);
                break;

            case ClientTransportEventKind.Packet when ev.PacketData != null:
                HandlePacket(ev.PacketData);
                break;
        }
    }

    // Dispatch incoming packets on the game thread.
    private static void HandlePacket(IPacket packet)
    {
        switch (packet)
        {
            case LandPacket land:
                World.LandClient.Receive(land);
                break;
            case ManagedSavePacket managed:
                OnlineSave?.Receive(managed);
                break;
            case WelcomePacket welcome:
                Replica.HomeClock.SetPolicy("pause");
                bool explicitNewWorld = _pendingLocalAutoStartNewWorld;
                OnlineSave = welcome.ManagedSaves ? new ManagedGame() : null;
                IsConnecting = false;
                Welcomed = true;
                _reconnectAttempts = 0;
                _localAutoConnectRetriesRemaining = 0;
                _pendingLocalAutoConnectAt = 0f;
                _pendingLocalAutoStartNewWorld = false;
                ServerName = PublicRoomListing.Text(welcome.ServerName, PublicRoomListing.NameLimit);
                ServerDescription = PublicRoomListing.Text(welcome.ServerDescription, PublicRoomListing.DescriptionLimit);
                _serverCapacity = welcome.ServerCapacity;
                World.WorldPointers.Connect(welcome.SupportsWorldPointer);
                World.TravelSync.Connect(welcome.SupportsTravel);
                _serverLocked = welcome.RequiresPassword || _lastPassword.Length > 0;
                ServerBlockDevMode = welcome.ServerBlockDevMode;
                ServerAllowPvpWar = welcome.ServerAllowPvpWar;
                LocalPlayerId = welcome.AssignedPlayerId;
                UI.CoopAccess.CheckOwner(LocalPlayerId);
                UI.ChatAlerts.Clear();
                Replica.CoopSelections.Clear();
                LocalRole = welcome.Role;
                UI.CoopAccess.UpdateTools();
                ServerWorldParams = welcome.WorldParams;
                ServerWorldNeedsSetup = welcome.WorldNeedsSetup;
                ServerRequiredMods = welcome.ServerRequiredMods;
                AllowedClientOptionalMods = welcome.AllowedClientOptionalModCount;

                // Persist assigned account credentials for seamless reconnect on 10+ player long-running servers.
                if (Transport.Endpoint.StartsWith("wss://", StringComparison.Ordinal))
                {
                    ConnectionAddress = Transport.Endpoint;
                    RimSphereMod.Settings.LastServerAddress = ConnectionAddress;
                }
                RimSphereMod.Settings.RememberAccount(ConnectionAddress, welcome.AssignedPlayerId, welcome.IssuedAuthToken);
                string resolvedEndpoint = Transport.ResolvedEndpoint;
                if (!string.IsNullOrEmpty(resolvedEndpoint) &&
                    !string.Equals(resolvedEndpoint, ConnectionAddress, StringComparison.OrdinalIgnoreCase) &&
                    ServerAccounts.TryParseAddress(resolvedEndpoint, out string resHost, out _) &&
                    System.Net.IPAddress.TryParse(resHost, out var resIp) &&
                    !System.Net.IPAddress.IsLoopback(resIp))
                {
                    RimSphereMod.Settings.RememberAccount(resolvedEndpoint, welcome.AssignedPlayerId, welcome.IssuedAuthToken);
                }
                RimSphereMod.Settings.Write();
                if (_pendingListing != null && LocalServerRunning && ConnectionAddress == GetHostLocalConnectAddress())
                {
                    if (LocalRole == PlayerRole.SuperAdmin) Advertise(_pendingListing);
                    _pendingListing = null;
                }

                LastStatusMessage = string.Format(RimText.Get("已连接到「{0}」"), ServerName);
                World.LandClient.Connect(welcome.SupportsLand);
                string roleName = FormatRoleName(LocalRole);
                RimSphereLog.Info("CLIENT", $"已连接「{ServerName}」（{FormatDisplayEndpoint(Transport.Endpoint)}，身份：{roleName}）");
                RimSphereLog.Diagnostic("CLIENT", $"握手详情：{ServerName}（角色={LocalRole}，放行纯客户端Mod={AllowedClientOptionalMods}，待创世={ServerWorldNeedsSetup}）");
                string devNote = ServerBlockDevMode && LocalRole >= PlayerRole.Admin
                    ? RimText.Get("，已禁止普通玩家使用开发者模式（你当前为管理员）")
                    : ServerBlockDevMode ? RimText.Get("，已禁止使用开发者模式") : "";
                string pvpNote = ServerAllowPvpWar ? RimText.Get("，敌对模式") : RimText.Get("，和平模式");
                AddSystemChat(string.Format(RimText.Get("已连接服务器「{0}」（{1}{2}{3}）"), ServerName, roleName, devNote, pvpNote));

                if (WaitingForSave || Replica.CoopRecovery.Waiting) break;
                if (Current.ProgramState == ProgramState.Playing)
                {
                    RegisterOrSyncLocalHomeSettlement();
                }
                else if (ActiveMode == PlayMode.Independent && PendingWorldCreationFlow)
                {
                    if (explicitNewWorld) StartLockedWorldCreationFlow();
                    else ShowHomeSaves();
                }
                break;

            case RejectPacket reject:
                if (Replica.CoopRecovery.Waiting) Replica.ReplicaClientManager.CloseReplica(notifyServer: false);
                UI.CoopAccess.Clear();
                _nextAutoReconnectRealtime = 0;
                _reconnectAttempts = 0;
                _manualDisconnect = true;
                PendingWorldCreationFlow = false;
                IsConnecting = false;
                Welcomed = false;
                string friendlyReject = FormatRejectDetail(reject);
                LastStatusMessage = string.Format(RimText.Get("连接被拒绝：{0}"), friendlyReject);
                RimSphereLog.Warn("CLIENT", $"连接被拒绝 [{reject.Reason}]：{friendlyReject}");
                if (reject.Reason == RejectReason.ModMismatch && (reject.ServerRequiredMods.Count > 0 || reject.BlockedModIds.Count > 0))
                {
                    ServerRequiredMods = reject.ServerRequiredMods;
                    Find.WindowStack.Add(new UI.Dialog_ModMismatch(friendlyReject, reject.ServerRequiredMods, reject.BlockedModIds));
                }
                else
                {
                    Messages.Message(LastStatusMessage, MessageTypeDefOf.RejectInput, false);
                }
                break;

            case PlayerListPacket plist:
                Players = plist.Players;
                if (Players.FirstOrDefault(p => p.PlayerId == LocalPlayerId) is { } self && self.Role != LocalRole)
                {
                    LocalRole = self.Role;
                    UI.CoopAccess.UpdateTools();
                }
                UI.CoopAccess.UpdatePlayers(Players);
                Replica.CoopRecovery.RosterChanged();
                Replica.CoopSelections.UpdatePlayers(Players);
                Replica.ReplicaClientManager.OnPlayerListUpdated(Players);
                break;

            case SettlementListPacket slist:
                Settlements = slist.Settlements;
                World.LandClient.ScheduleRefresh();
                break;

            case ChatBroadcastPacket chat:
                UI.ChatAlerts.Receive(chat);
                break;

            case CoopSelectionPacket selection:
                Replica.CoopSelections.Receive(selection);
                break;

            case ServerNoticePacket notice:
                if (notice.Code == "HOME_CLOCK")
                {
                    Replica.HomeClock.SetPolicy(notice.Message);
                    UI.ServerSettingsDialog.HomeClockChanged(notice.Message);
                    break;
                }
                if (notice.Code == "DEFEND_HOME")
                {
                    Replica.ReplicaClientManager.SwitchToHomeMap();
                    Messages.Message(RimText.Received(notice.Message), MessageTypeDefOf.ThreatBig, false);
                    break;
                }
                if (notice.Code is "KICKED" or "MOD_BLOCKED" or "DUPLICATE_LOGIN")
                {
                    Disconnect(notice.Message);
                    Messages.Message(RimText.Received(notice.Message), MessageTypeDefOf.RejectInput, false);
                    break;
                }
                if (notice.Code == "HOST_LEFT_COLONY" && Replica.CoopRecovery.Hold(hostLeft: true))
                    break;
                if (notice.Code == "LAND_CONFLICT")
                {
                    Disconnect(notice.Message);
                    Messages.Message(RimText.Get("殖民地登记失败，已断开联机，保留本地存档。") + RimText.Received(notice.Message),
                        MessageTypeDefOf.RejectInput, false);
                    break;
                }
                if (string.Equals(notice.Code, "DEVMODE_POLICY", StringComparison.OrdinalIgnoreCase))
                {
                    ServerBlockDevMode = notice.Message == "1";
                    UI.CoopAccess.UpdateTools();
                    string devMsg = ServerBlockDevMode
                        ? (LocalRole >= PlayerRole.Admin ? RimText.Get("普通玩家的开发者模式已禁用，管理员不受此限制。") : RimText.Get("服务器已禁止普通玩家使用开发者模式。"))
                        : RimText.Get("服务器已允许玩家使用开发者模式。");
                    AddSystemChat($"[POLICY] {devMsg}");
                    Messages.Message(devMsg, MessageTypeDefOf.NeutralEvent, false);
                    break;
                }
                if (string.Equals(notice.Code, "PVP_POLICY", StringComparison.OrdinalIgnoreCase))
                {
                    ServerAllowPvpWar = notice.Message == "1";
                    string pvpMsg = ServerAllowPvpWar
                        ? RimText.Get("服务器已切换为【敌对模式】：允许玩家通过空投/穿梭机互相进攻。")
                        : RimText.Get("服务器已切换为【和平模式】：已禁止玩家间互相进攻。");
                    AddSystemChat($"[POLICY] {pvpMsg}");
                    Messages.Message(pvpMsg, MessageTypeDefOf.NeutralEvent, false);
                    break;
                }
                if (string.Equals(notice.Code, "WORLD_LOCKED", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var locked = JsonSerializer.Deserialize<WorldParamsDto>(notice.Message);
                        if (locked != null)
                        {
                            ServerWorldParams = locked;
                            ServerWorldNeedsSetup = false;
                            AddSystemChat(RimText.Get("服务器世界参数已由首位玩家初始化并锁定。"));
                        }
                    }
                    catch { }
                    break;
                }
                if (string.Equals(notice.Code, "WORLD_RESET", StringComparison.OrdinalIgnoreCase))
                {
                    ServerWorldNeedsSetup = true;
                    AddSystemChat(string.Format(RimText.Get("[系统] {0}"), RimText.Received(notice.Message)));
                    Messages.Message(RimText.Received(notice.Message), MessageTypeDefOf.ThreatBig, false);
                    break;
                }
                AddSystemChat($"[{notice.Code}] {RimText.Received(notice.Message)}");
                if (string.Equals(notice.Code, "HOST_LEFT_COLONY", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(notice.Code, "HOST_MAP_CHANGED", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(notice.Code, "COOP_KICKED", StringComparison.OrdinalIgnoreCase))
                {
                    bool mapChanged = string.Equals(notice.Code, "HOST_MAP_CHANGED", StringComparison.OrdinalIgnoreCase);
                    Replica.ReplicaClientManager.OnHostColonyClosed(RimText.Received(notice.Message), reopenJoinMenu: mapChanged);
                }
                else
                    Messages.Message(RimText.Received(notice.Message), notice.IsWarning ? MessageTypeDefOf.RejectInput : MessageTypeDefOf.NeutralEvent, false);
                break;

            case RaidHelpAlertPacket raid:
                AddSystemChat(string.Format(RimText.Get("[紧急袭击呼救] {0} 的殖民地「{1}」遭到 {2} 袭击（威胁 {3:0}）！"), raid.HostPlayerName, raid.SettlementName, raid.EnemyFactionLabel, raid.ThreatPoints));
                Messages.Message(string.Format(RimText.Get("【星环呼救】{0} 正在遭受袭击，可立即派兵空投增援！"), raid.HostPlayerName), MessageTypeDefOf.ThreatBig, false);
                Combat.RaidAidManager.OnIncomingRaidAlert(raid);
                break;

            case DiplomacyStatePacket dipState:
                DiplomacyPairs = dipState.Pairs;
                break;

            case ExchangeListPacket exList:
                ExchangeOffers = exList.Offers;
                break;

            case ExchangeActionResultPacket exRes:
                Transfer.PawnTransferService.OnExchangeResult(exRes);
                break;

            case TransferResultPacket txRes:
                Transfer.PawnTransferService.OnTransferResult(txRes);
                break;

            case LogisticsHistoryPacket history:
                Shipments = history.Rows;
                break;

            case TransferDeliverPacket txDel:
                Transfer.PawnTransferService.OnTransferDeliver(txDel);
                break;

            case PawnReturnRequestPacket retReq:
                Transfer.PawnTransferService.OnPawnReturnRequest(retReq);
                break;

            case PawnRevokedPacket revoked:
                Transfer.PawnTransferService.OnPawnRevoked(revoked);
                break;

            case SupportControlPacket supCtrl:
                Transfer.PawnTransferService.OnSupportControlUpdated(supCtrl);
                break;

            case WarBattleStatusPacket warStatus:
                Combat.WarClientManager.OnWarBattleStatus(warStatus);
                break;

            case WarRetreatRequestPacket warRetreat:
                Combat.WarClientManager.OnWarRetreatRequest(warRetreat);
                break;

            case RansomListPacket ransomList:
                Combat.WarClientManager.OpenRansoms = ransomList.Ransoms;
                break;

            case RemoteLogisticsQueryPacket logQuery:
                Control.RemoteLogisticsService.OnHostQuery(logQuery);
                break;

            case RemoteLogisticsSnapshotPacket logSnap:
                Control.RemoteLogisticsService.OnClientSnapshot(logSnap);
                break;

            case RemoteLogisticsMutatePacket logMut:
                if (!Replica.ReplicaWorkScheduleSync.TryHandleHostMutation(logMut))
                    Control.RemoteLogisticsService.OnHostMutate(logMut);
                break;

            case AdminResponsePacket adminResp:
                if (UI.ServerSettingsDialog.TryHandleResponse(adminResp)) break;
                AddSystemChat(string.Format(RimText.Get("[管理回执 {0}] {1}"), (adminResp.Ok ? "OK" : "ERR"), RimText.Received(adminResp.Output)));
                break;

            case ReplicaStreamStatePacket streamState:
                Replica.ReplicaHostSampler.OnStreamState(streamState);
                World.TravelSync.StreamChanged(streamState);
                break;
            case TravelStatePacket travel:
                World.TravelSync.Receive(travel);
                break;

            case ReplicaViewportPacket viewport:
                Replica.ReplicaHostSampler.OnViewport(viewport);
                break;

            case ReplicaSnapshotChunkPacket snapChunk:
                Replica.ReplicaClientManager.OnSnapshotChunk(snapChunk);
                break;

            case ReplicaDeltaBatchPacket deltaBatch:
                Replica.ReplicaClientManager.ReceiveFromNetwork(deltaBatch);
                break;

            case RemoteCommandPacket remoteCmd:
                Control.RemoteControlHost.OnRemoteCommand(remoteCmd);
                break;

            case RemoteReplyPacket remoteReply:
                if (Replica.ReplicaTradeClient.Receive(remoteReply)) break;
                Control.RemoteControlClient.OnRemoteReply(remoteReply);
                break;

            case WorldPointerPacket pointer:
                World.WorldPointers.Receive(pointer);
                break;

            case PermissionUpdatePacket permUpd:
                UI.CoopAccess.Confirmed(permUpd);
                break;

            case CoopJoinRequestPacket coopReq:
                HandleIncomingCoopRequest(coopReq);
                break;

            case CoopJoinDecisionPacket coopDec:
                if (!Replica.CoopRecovery.Accept(coopDec)) break;
                if (coopDec.Approved)
                {
                    LastHostModMismatch = null;
                    UI.CoopAccess.Joined(coopDec);
                    RimSphereLog.Info("CLIENT", $"房主已同意加入「{coopDec.TargetSettlementKey}」共管，准备进入实时画面");
                    AddSystemChat(RimText.Get("共管申请已通过，正在加载对方殖民地实时画面..."));
                    Messages.Message(RimText.Get("共管申请已通过，正在加载对方殖民地实时画面..."), MessageTypeDefOf.PositiveEvent, false);
                    Replica.ReplicaClientManager.BeginPureCoopEntryIfNeeded(coopDec.TargetSettlementKey);
                }
                else
                {
                    RimSphereLog.Warn("CLIENT", $"共管申请被拒绝：{coopDec.Reason}");
                    if (coopDec.HostRequiredMods.Count > 0 || coopDec.BlockedModIds.Count > 0)
                    {
                        RememberHostModMismatch(coopDec.Reason, coopDec.HostRequiredMods, coopDec.BlockedModIds);
                        Find.WindowStack?.Add(new UI.Dialog_ModMismatch(
                            coopDec.Reason, coopDec.HostRequiredMods, coopDec.BlockedModIds, targetLabel: RimText.Get("房主")));
                    }
                    else
                    {
                        Messages.Message(string.Format(RimText.Get("共管申请被拒绝：{0}"), RimText.Received(coopDec.Reason)), MessageTypeDefOf.RejectInput, false);
                    }
                }
                break;
        }
    }

    private static void HandleIncomingCoopRequest(CoopJoinRequestPacket req)
    {
        if (UI.CoopAccess.Request(req))
            AddSystemChat(string.Format(RimText.Get("[共管申请] {0} 申请加入你的殖民地共同操作与规划。"), req.RequesterName));
    }

    public static void RequestCoopJoin(string targetSettlementKey)
    {
        if (!IsConnected || Replica.CoopRecovery.Waiting || string.IsNullOrWhiteSpace(targetSettlementKey)) return;
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (now - _lastCoopJoinRequestAt < 2f &&
            string.Equals(_lastCoopJoinRequestKey, targetSettlementKey, StringComparison.OrdinalIgnoreCase))
        {
            Messages.Message(RimText.Get("已发送共管申请，请稍候..."), MessageTypeDefOf.NeutralEvent, false);
            return;
        }
        _lastCoopJoinRequestAt = now;
        _lastCoopJoinRequestKey = targetSettlementKey;
        Transport.Send(new CoopJoinRequestPacket
        {
            SupportsCompactRoutes = true,
            SupportsModAlignList = true,
            TargetSettlementKey = targetSettlementKey,
            Message = Replica.CoopRecovery.StartVisit(targetSettlementKey)
        });
        Messages.Message(RimText.Get("已向目标殖民地房主发送共管加入申请，请等待对方确认..."), MessageTypeDefOf.NeutralEvent, false);
    }

    public static void ToggleLocalCoopOpen()
    {
        var comp = Current.Game?.GetComponent<RimSphereGameComponent>();
        if (comp == null) return;
        comp.CoopOpen = !comp.CoopOpen;
        RegisterOrSyncLocalHomeSettlement();
        Messages.Message(comp.CoopOpen ? RimText.Get("已开放本殖民地接受共管申请。") : RimText.Get("已关闭共管开放标记。"), MessageTypeDefOf.NeutralEvent, false);
    }

    public static DiplomacyRelation GetRelationWith(string otherPlayerId)
    {
        foreach (var pair in DiplomacyPairs)
        {
            bool match = (string.Equals(pair.PlayerA, LocalPlayerId, StringComparison.OrdinalIgnoreCase) && string.Equals(pair.PlayerB, otherPlayerId, StringComparison.OrdinalIgnoreCase))
                      || (string.Equals(pair.PlayerB, LocalPlayerId, StringComparison.OrdinalIgnoreCase) && string.Equals(pair.PlayerA, otherPlayerId, StringComparison.OrdinalIgnoreCase));
            if (match) return pair.Relation;
        }
        return DiplomacyRelation.Neutral;
    }

    public static DiplomacyPairDto? GetDiplomacyPairWith(string otherPlayerId)
    {
        return DiplomacyPairs.FirstOrDefault(pair =>
            (string.Equals(pair.PlayerA, LocalPlayerId, StringComparison.OrdinalIgnoreCase) && string.Equals(pair.PlayerB, otherPlayerId, StringComparison.OrdinalIgnoreCase))
            || (string.Equals(pair.PlayerB, LocalPlayerId, StringComparison.OrdinalIgnoreCase) && string.Equals(pair.PlayerA, otherPlayerId, StringComparison.OrdinalIgnoreCase)));
    }

    public static void SendDiplomacyAction(string targetPlayerId, DiplomacyActionKind action)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(targetPlayerId)) return;
        Transport.Send(new DiplomacyActionPacket { TargetPlayerId = targetPlayerId, Action = action });
    }

    public static void BroadcastRaidHelp()
    {
        Combat.RaidAidManager.SetLocalHelpActive(!Combat.RaidAidManager.IsLocalHelpActive, RimText.Get("请求盟友通过空投舱或穿梭机增援"));
    }

    public static bool SendChat(string text, ChatChannel channel = ChatChannel.Global, string targetPlayerId = "")
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(text)) return false;

        string trimmed = text.Trim();
        if (trimmed.StartsWith('/'))
        {
            if (UI.ChatInbox.TryParseWhisperCommand(
                    trimmed,
                    Players,
                    LocalPlayerId,
                    UI.ChatAlerts.LastWhisperPartnerId,
                    out string whisperTargetId,
                    out string whisperTargetName,
                    out string whisperBody,
                    out string whisperError))
            {
                if (!string.IsNullOrEmpty(whisperError))
                {
                    AddSystemChat(whisperError);
                    return false;
                }
                UI.ChatAlerts.RememberWhisperPartner(whisperTargetId, whisperTargetName);
                return Transport.Send(new ChatSendPacket
                {
                    ChatChannel = ChatChannel.Private,
                    TargetPlayerId = whisperTargetId,
                    Text = whisperBody
                });
            }

            return Transport.Send(new AdminCommandPacket
            {
                RequestId = Guid.NewGuid().ToString("N")[..8],
                CommandLine = trimmed
            });
        }

        if (channel == ChatChannel.Private && !string.IsNullOrWhiteSpace(targetPlayerId))
        {
            string targetName = Players.FirstOrDefault(p =>
                string.Equals(p.PlayerId, targetPlayerId, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? targetPlayerId;
            UI.ChatAlerts.RememberWhisperPartner(targetPlayerId, targetName);
        }

        return Transport.Send(new ChatSendPacket
        {
            ChatChannel = channel,
            TargetPlayerId = targetPlayerId,
            Text = trimmed
        });
    }

    public static void RegisterOrSyncLocalHomeSettlement() => RegisterOrSyncLocalHomeSettlement(false);

    internal static void RegisterOrSyncLocalHomeSettlement(bool mapChanged)
    {
        if (WaitingForSave) return;
        if (ActiveMode == PlayMode.PureCoop || Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        var world = Current.Game?.World;
        if (!IsConnected || world == null) return;
        Map? map = UI.ColonyName.FindLocalHomeMap();
        MapParent? home = map?.Parent ?? UI.ColonyName.FindLocalHomeParent();
        if (home == null || !home.Tile.Valid) return;
        if (!World.LandClient.IsHome(home, map)) return;

        var comp = Current.Game?.GetComponent<RimSphereGameComponent>();
        if (comp != null && ActiveMode == PlayMode.Independent)
            comp.BindCurrentServer();
        string key = comp?.EnsureSettlementKey(home.Tile.tileId) ?? $"stl_{LocalPlayerId}_{home.Tile.tileId}";

        _registeredName = UI.ColonyName.Read(home, map);
        _registeredTileId = home.Tile.tileId;
        _registeredLayerId = home.Tile.Layer?.LayerID ?? 0;
        WorldParamsDto? worldSetup = null;
        if (ServerWorldNeedsSetup)
        {
            worldSetup = World.SharedWorldSync.Capture(world.info);
            worldSetup.StorytellerDefName = Current.Game?.storyteller?.def?.defName ?? string.Empty;
            worldSetup.DifficultyDefName = Current.Game?.storyteller?.difficultyDef?.defName ?? string.Empty;
            worldSetup.DefaultMapSize = map?.Size.x ?? Find.GameInitData?.mapSize ?? 250;
            ServerWorldParams = worldSetup;
            ServerWorldNeedsSetup = false;
            RimSphereLog.Info("CLIENT", $"已上传首位玩家世界参数：种子={worldSetup.SeedString}，叙事者={worldSetup.StorytellerDefName}，地图={worldSetup.DefaultMapSize}");
        }
        World.LandClient.Register(new SettlementRegisterPacket
        {
            SettlementKey = key,
            SettlementName = _registeredName,
            TileId = _registeredTileId,
            LayerId = _registeredLayerId,
            CoopOpen = comp?.CoopOpen ?? RimSphereMod.Settings.AllowCoopJoinDefault,
            MapChanged = mapChanged,
            WorldSetup = worldSetup
        });

        SendColonyHeartbeatIfReady();
    }

    internal static void SendColonyHeartbeatIfReady()
    {
        if (ActiveMode == PlayMode.PureCoop || Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        Map? map = UI.ColonyName.FindLocalHomeMap();
        MapParent? home = map?.Parent ?? UI.ColonyName.FindLocalHomeParent();
        if (home == null || !home.Tile.Valid) return;
        if (!World.LandClient.IsHome(home, map)) return;

        Map? effectiveMap = map ?? home.Map;
        int tileId = home.Tile.tileId;
        int layerId = home.Tile.Layer?.LayerID ?? 0;
        if (_registeredName != UI.ColonyName.Read(home, map) || _registeredTileId != tileId || _registeredLayerId != layerId)
        {
            RegisterOrSyncLocalHomeSettlement();
            return;
        }
        var comp = Current.Game?.GetComponent<RimSphereGameComponent>();
        string key = comp?.EnsureSettlementKey(tileId) ?? $"stl_{LocalPlayerId}_{tileId}";

        int colonists = effectiveMap?.mapPawns?.FreeColonistsCount ?? 0;
        int wealth = effectiveMap != null ? (int)effectiveMap.wealthWatcher.WealthTotal : 0;
        int days = GenDate.DaysPassed;
        bool underRaid = Combat.RaidAidManager.IsLocalHelpActiveFor(key);

        Transport.Send(new ColonyStatsHeartbeatPacket
        {
            SettlementKey = key,
            ColonistCount = colonists,
            Wealth = wealth,
            DaysPassed = days,
            SaveTicksGame = Current.Game?.tickManager?.TicksGame ?? 0,
            CoopOpen = comp?.CoopOpen ?? false,
            VisitingKey = Replica.ReplicaClientManager.ActiveSettlementKey,
            AtHome = !Replica.ReplicaClientManager.IsViewingReplicaMap,
            UnderRaid = underRaid
        });
    }

    internal static void StartLockedWorldCreationFlow()
    {
        ClearHomeSaves();
        PendingWorldCreationFlow = false;
        Find.WindowStack?.TryRemove(typeof(UI.Dialog_JoinRimSphere), doCloseSound: false);
        if (Find.WindowStack != null && !Find.WindowStack.IsOpen<Page_SelectScenario>())
            Find.WindowStack.Add(new Page_SelectScenario());
        if (ServerWorldNeedsSetup)
        {
            RimSphereLog.Info("CLIENT", "服务器尚未初始化世界，进入首位玩家创世流程：可自由设置剧本、叙事者、星球与地图大小。");
            Messages.Message(RimText.Get("你是首个进入本服的玩家：请设置剧本、叙事者、星球与地图大小，开局后将作为全服统一世界。"), MessageTypeDefOf.PositiveEvent, false);
        }
        else
        {
            RimSphereLog.Info("CLIENT", "进入联机创世流程：选择开局剧本后将自动跳过叙事者与世界参数设置，直达星球着陆点选择。");
            Messages.Message(RimText.Get("已连接星环服务器：只需选择开局剧本，星球与叙事者将自动按服务器配置生成，直达选择着陆点。"), MessageTypeDefOf.PositiveEvent, false);
        }
    }

    private static string? FindLocalServerDll()
    {
        string modRoot = RimSphereMod.Instance.Content.RootDir;
        string[] candidates =
        {
            Path.Combine(modRoot, "Server", "RimSphere.Server.dll"),
            Path.Combine(modRoot, "Source", "RimSphere.Server", "bin", "Release", "net10.0", "RimSphere.Server.dll"),
            Path.Combine(modRoot, "Source", "RimSphere.Server", "bin", "Debug", "net10.0", "RimSphere.Server.dll")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    internal sealed record HostOptions(
        string Name,
        string Description,
        int Port,
        bool Lan,
        string? SteamAddress,
        bool BlockDevMode = false,
        int MaxPlayers = 32,
        string? Password = null,
        bool ChangePassword = false,
        bool EnforceModPolicy = true,
        bool ExemptAdminsFromBlockedMods = true,
        List<string>? BlockedModIds = null,
        List<string>? ClientOptionalAllowlist = null,
        Dictionary<string, List<string>>? ScopedBlockedMods = null,
        bool AdvertiseToPublicDirectory = false,
        string PublicAddress = "",
        string PublicDirectoryUrl = "",
        bool EnablePublicDirectoryHost = false,
        int PublicDirectoryPort = ProtocolConstants.DefaultDirectoryPort,
        bool AllowPvpWar = true);

    private static Dictionary<string, List<string>> ReadScopedBlockedMods(JsonObject? obj)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (obj?["ScopedBlockedMods"] is not JsonObject scoped) return result;
        foreach (var kv in scoped)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is not JsonArray arr) continue;
            var players = arr.Select(n => n?.GetValue<string>()?.Trim() ?? string.Empty)
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (players.Count > 0)
                result[kv.Key.Trim().ToLowerInvariant()] = players;
        }
        return result;
    }

    private static List<string> ReadStringList(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonArray arr) return new();
        return arr.Select(n => n?.GetValue<string>()?.Trim().ToLowerInvariant() ?? string.Empty)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static JsonObject ReadConfig(string path)
    {
        var options = new JsonNodeOptions { PropertyNameCaseInsensitive = true };
        return !File.Exists(path) ? new JsonObject(options) :
            JsonNode.Parse(File.ReadAllText(path), options) as JsonObject ??
                throw new InvalidDataException(RimText.Get("无法读取 server.json，原文件已保留。"));
    }

    internal static HostOptions ReadHostOptions()
    {
        string dir = Path.GetDirectoryName(FindLocalServerDll()) ?? RimSphereMod.Instance.Content.RootDir;
        var root = ReadConfig(Path.Combine(dir, "server.json"));
        var modPolicy = root["ModPolicy"] as JsonObject;
        var allowList = ReadStringList(modPolicy, "ClientOptionalAllowlist");
        if (allowList.Count == 0 && modPolicy?["ClientOptionalAllowlist"] == null)
            allowList = new ModPolicyConfig().ClientOptionalAllowlist.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        return new(
            root["ServerName"]?.GetValue<string>() ?? RimText.Get("星环共境"),
            root["ServerDescription"]?.GetValue<string>() ?? "",
            root["Port"]?.GetValue<int>() ?? ProtocolConstants.DefaultPort,
            root["EnableLanDiscovery"]?.GetValue<bool>() ?? true,
            null,
            root["BlockDevMode"]?.GetValue<bool>() ?? true,
            Math.Clamp(root["MaxPlayers"]?.GetValue<int>() ?? 32, 1, 256),
            root["Password"]?.GetValue<string>() ?? "",
            ChangePassword: false,
            root["EnforceModPolicy"]?.GetValue<bool>() ?? true,
            modPolicy?["ExemptAdminsFromBlockedMods"]?.GetValue<bool>() ?? true,
            ReadStringList(modPolicy, "BlockedModIds"),
            allowList,
            ReadScopedBlockedMods(modPolicy),
            root["AdvertiseToPublicDirectory"]?.GetValue<bool>() ?? false,
            root["PublicAddress"]?.GetValue<string>() ?? "",
            root["PublicDirectoryUrl"]?.GetValue<string>() ?? "",
            root["EnablePublicDirectoryHost"]?.GetValue<bool>() ?? false,
            root["PublicDirectoryPort"]?.GetValue<int>() is >= 1 and <= 65535 and int dp ? dp : ProtocolConstants.DefaultDirectoryPort,
            root["AllowPvpWar"]?.GetValue<bool>() ?? true);
    }

    // Locate the bundled server relative to the active mod.
    public static bool TryLaunchLocalDedicatedServer(out string status, bool autoConnectHost = true, bool startNewWorldAfterConnect = false)
        => LaunchConfigured(out status, autoConnectHost, startNewWorldAfterConnect, null);

    // Use the configured room and data directory for this process.
    internal static bool LaunchConfigured(out string status, bool autoConnectHost, bool startNewWorldAfterConnect, HostOptions? options)
    {
        if (LocalServerRunning)
        {
            if (autoConnectHost && !IsConnected && !IsConnecting)
            {
                _pendingLocalAutoStartNewWorld = startNewWorldAfterConnect;
                _localAutoConnectRetriesRemaining = 3;
                _pendingLocalAutoConnectAt = UnityEngine.Time.realtimeSinceStartup + 0.15f;
            }
            status = string.Format(RimText.Get("服务端已在运行，监听地址：{0}"), LocalServerListenAddress);
            RimSphereLog.Info("CLIENT", status);
            return true;
        }

        string? serverDll = FindLocalServerDll();
        if (serverDll == null)
        {
            status = RimText.Get("未找到 Server\\RimSphere.Server.dll，请确认模组文件完整。");
            RimSphereLog.Error("CLIENT", status);
            return false;
        }

        try
        {
            string serverDir = Path.GetDirectoryName(serverDll) ?? RimSphereMod.Instance.Content.RootDir;
            string configPath = Path.Combine(serverDir, "server.json");
            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };

            JsonObject root = ReadConfig(configPath);
            if (options != null)
            {
                root["ServerName"] = options.Name;
                root["ServerDescription"] = options.Description;
                root["Port"] = options.Port;
                root["MaxPlayers"] = Math.Clamp(options.MaxPlayers, 1, 256);
                if (options.ChangePassword) root["Password"] = options.Password ?? "";
                root["EnableLanDiscovery"] = options.Lan;
                root["AdvertiseToPublicDirectory"] = options.AdvertiseToPublicDirectory;
                root["PublicAddress"] = options.PublicAddress ?? "";
                root["PublicDirectoryUrl"] = options.PublicDirectoryUrl ?? "";
                root["EnablePublicDirectoryHost"] = options.EnablePublicDirectoryHost;
                root["PublicDirectoryPort"] = options.PublicDirectoryPort is >= 1 and <= 65535 ? options.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort;
                root["BlockDevMode"] = options.BlockDevMode;
                root["AllowPvpWar"] = options.AllowPvpWar;
                root["EnforceModPolicy"] = options.EnforceModPolicy;
                var policyObj = root["ModPolicy"] as JsonObject ?? new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
                policyObj["ExemptAdminsFromBlockedMods"] = options.ExemptAdminsFromBlockedMods;
                if (options.BlockedModIds != null)
                    policyObj["BlockedModIds"] = JsonSerializer.SerializeToNode(options.BlockedModIds.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
                if (options.ScopedBlockedMods != null)
                {
                    var normScoped = ModPolicyConfig.NormalizeScopedBlockedMods(options.ScopedBlockedMods,
                        options.BlockedModIds != null
                            ? new HashSet<string>(options.BlockedModIds.Select(s => s.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase)
                            : null)
                        .ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.OrdinalIgnoreCase);
                    policyObj["ScopedBlockedMods"] = JsonSerializer.SerializeToNode(normScoped);
                }
                if (options.ClientOptionalAllowlist != null)
                    policyObj["ClientOptionalAllowlist"] = JsonSerializer.SerializeToNode(options.ClientOptionalAllowlist.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
                root["ModPolicy"] = policyObj;
            }

            if (root["BindAddress"] is JsonValue bindVal && bindVal.TryGetValue<string>(out string? bindStr) && !string.IsNullOrWhiteSpace(bindStr))
            {
                LocalServerBindAddress = bindStr.Trim();
            }
            else
            {
                LocalServerBindAddress = "0.0.0.0";
                root["BindAddress"] = LocalServerBindAddress;
            }

            if (root["Port"] is JsonValue portVal && portVal.TryGetValue<int>(out int configuredPort) && configuredPort is >= 1 and <= 65535)
            {
                LocalServerPort = configuredPort;
            }
            else
            {
                LocalServerPort = ProtocolConstants.DefaultPort;
                root["Port"] = LocalServerPort;
            }

            if (root["ServerName"] == null)
                root["ServerName"] = string.Format(RimText.Get("{0} 的星环服务器"), RimSphereMod.Settings.PlayerName);

            var requiredMods = MultiModScanner.CaptureActiveMods()
                .Where(m => m.Category != ModCategory.ClientOptional)
                .ToList();
            root["RequiredMods"] = JsonSerializer.SerializeToNode(requiredMods);

            WorldInfo? worldInfo = Current.ProgramState == ProgramState.Playing ? Current.Game?.World?.info : null;
            if (worldInfo != null)
            {
                var worldDto = World.SharedWorldSync.Capture(worldInfo);
                root["WorldParams"] = JsonSerializer.SerializeToNode(worldDto);
            }

            var room = new LanServerBeacon
            {
                ServerName = root["ServerName"]!.GetValue<string>(),
                ServerDescription = root["ServerDescription"]?.GetValue<string>() ?? "",
                MaxPlayers = root["MaxPlayers"]?.GetValue<int>() ?? 32,
                PasswordProtected = !string.IsNullOrEmpty(root["Password"]?.GetValue<string>())
            };
            var lan = root["EnableLanDiscovery"]?.GetValue<bool>() ?? true;
            var password = root["Password"]?.GetValue<string>() ?? "";
            File.WriteAllText(configPath, root.ToJsonString(jsonOpts));

            _embeddedServerHandle = EmbeddedServerLoader.StartEmbeddedServer(
                serverDll,
                configPath,
                msg => RimSphereLog.Info("SERVER", msg),
                out int boundPort,
                out string boundBindAddr);

            LocalServerPort = boundPort;
            LocalServerBindAddress = boundBindAddr;
            _localPassword = password;
            LanVisible = lan;
            _hostRoom = room;
            SteamRoomDirectory.Stop();
            // Wait for the host to claim the fresh server's first administrator
            // seat before publishing. Background-only servers are opt-in later.
            _pendingListing = autoConnectHost ? options?.SteamAddress : null;

            RimSphereLog.Info("CLIENT", $"内嵌服务端已启动（免外部 .NET 运行时），监听 {LocalServerListenAddress}");

            if (autoConnectHost)
            {
                _pendingLocalAutoStartNewWorld = startNewWorldAfterConnect;
                _localAutoConnectRetriesRemaining = 3;
                _pendingLocalAutoConnectAt = UnityEngine.Time.realtimeSinceStartup + 0.35f;
                LastStatusMessage = string.Format(RimText.Get("服务端已开启（监听 {0}），正在自动连接本机..."), LocalServerListenAddress);
                status = LastStatusMessage;
            }
            else
            {
                _pendingLocalAutoConnectAt = 0f;
                _localAutoConnectRetriesRemaining = 0;
                _pendingLocalAutoStartNewWorld = false;
                LastStatusMessage = string.Format(RimText.Get("服务端已在后台开启（监听 {0}）"), LocalServerListenAddress);
                status = LastStatusMessage;
            }

            return true;
        }
        catch (Exception ex)
        {
            _embeddedServerHandle = null;
            status = string.Format(RimText.Get("开启服务端失败：{0}"), ex.Message);
            LastStatusMessage = status;
            RimSphereLog.Error("CLIENT", "开启内嵌服务端失败", ex);
            return false;
        }
    }

    // ProcessExit can run on the CLR shutdown thread after Waylith has already
    // freed the world grid. Only flush our embedded server. Never switch maps,
    // close trade UI, call Steam or write to the game log on that thread.
    internal static void DisposeServerAtExit()
    {
        try { System.Threading.Interlocked.Exchange(ref _embeddedServerHandle, null)?.Dispose(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
    }

    public static void StopLocalDedicatedServer()
    {
        if (!Environment.HasShutdownStarted) SteamRoomDirectory.Stop();
        _pendingListing = null;
        _hostRoom = null;
        LanVisible = false;
        _localPassword = "";
        _pendingLocalAutoConnectAt = 0f;
        _localAutoConnectRetriesRemaining = 0;
        _pendingLocalAutoStartNewWorld = false;

        var server = System.Threading.Interlocked.Exchange(ref _embeddedServerHandle, null);
        try
        {
            server?.Dispose();
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("CLIENT", $"关闭内嵌服务端时出现异常：{ex.Message}");
        }
        if (server != null)
            RimSphereLog.Info("CLIENT", "已关闭本机服务端");

        string lastAddr = ConnectionAddress;
        string localConnect = GetHostLocalConnectAddress();
        if ((IsConnected || IsConnecting) &&
            (lastAddr.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
             lastAddr.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(lastAddr, localConnect, StringComparison.OrdinalIgnoreCase)))
        {
            Disconnect(RimText.Get("已关闭本机服务端"));
        }

        LastStatusMessage = RimText.Get("已关闭本机服务端");
        if (server != null && (Current.ProgramState == ProgramState.Playing || Find.WindowStack != null))
            Messages.Message(LastStatusMessage, MessageTypeDefOf.NeutralEvent, false);
    }

    private static void AddSystemChat(string message)
    {
        ChatHistory.Add(new ChatLogEntry(ChatChannel.System, "SYSTEM", message, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        if (ChatHistory.Count > 200) ChatHistory.RemoveAt(0);
    }

    public static bool TryParseAddress(string raw, out string host, out int port) =>
        ServerAccounts.TryParseAddress(raw, out host, out port);
}

public sealed class RimSphereGameComponent : GameComponent
{
    public string SaveGuid = string.Empty;
    public string PublicColonyName = "";
    public string SettlementKey = string.Empty;
    public string BoundServerAddress = string.Empty;
    private string _boundOwner = string.Empty;

    internal void BindCurrentServer()
    {
        BoundServerAddress = RimSphereRuntime.ConnectionAddress;
        _boundOwner = RimSphereRuntime.LocalPlayerId;
    }
    public bool CoopOpen = RimSphereMod.Settings?.AllowCoopJoinDefault ?? false;
    public List<Transfer.AwayPawnRecord> AwayPawns = new();
    public List<Transfer.HostedGuestRecord> HostedGuests = new();
    public List<Combat.ActiveInvaderRecord> HostedInvaders = new();

    public RimSphereGameComponent(Game game)
    {
        if (string.IsNullOrEmpty(SaveGuid))
            SaveGuid = Guid.NewGuid().ToString("N")[..16];
    }

    public string EnsureSettlementKey(int tileId)
    {
        if (string.IsNullOrEmpty(SettlementKey))
        {
            string pid = string.IsNullOrEmpty(RimSphereRuntime.LocalPlayerId) ? "local" : RimSphereRuntime.LocalPlayerId;
            SettlementKey = $"stl_{pid}_{tileId}";
        }
        return SettlementKey;
    }

    public override void FinalizeInit()
    {
        base.FinalizeInit();
        // Do NOT open replica maps or queue LongEvents inside FinalizeInit (runs on LongEventHandler background thread).
        if (Replica.ReplicaClientManager.ShouldIsolatePureCoopReplica)
            return;
        if (RimSphereRuntime.IsConnected && RimSphereRuntime.OnlineSave is { } managed)
        {
            managed.Finalized(this);
            return;
        }
        if (RimSphereRuntime.IsConnected)
        {
            BindCurrentServer();
            RimSphereRuntime.RegisterOrSyncLocalHomeSettlement();
        }
        else if (!RimSphereRuntime.IsConnecting && RimSphereRuntime.LocalServerRunning)
        {
            RimSphereRuntime.Connect(RimSphereRuntime.GetHostLocalConnectAddress(), RimSphereMod.Settings.PlayerName, string.Empty, PlayMode.Independent);
        }
        else if (!RimSphereRuntime.IsConnecting && RimSphereMod.Settings.AutoReconnectOnLoad && !string.IsNullOrWhiteSpace(BoundServerAddress))
        {
            RimSphereRuntime.Connect(BoundServerAddress, RimSphereMod.Settings.PlayerName, string.Empty, PlayMode.Independent);
        }
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref SaveGuid, "rimsphere_saveGuid", string.Empty);
        Scribe_Values.Look(ref PublicColonyName, "rimsphere_colonyName", "");
        Scribe_Values.Look(ref SettlementKey, "rimsphere_settlementKey", string.Empty);
        Scribe_Values.Look(ref BoundServerAddress, "rimsphere_serverAddress", string.Empty);
        Scribe_Values.Look(ref _boundOwner, "rimsphere_owner", string.Empty);
        Scribe_Values.Look(ref CoopOpen, "rimsphere_coopOpen", false);
        Scribe_Collections.Look(ref AwayPawns, "rimsphere_awayPawns", LookMode.Deep);
        Scribe_Collections.Look(ref HostedGuests, "rimsphere_hostedGuests", LookMode.Deep);
        Scribe_Collections.Look(ref HostedInvaders, "rimsphere_hostedInvaders", LookMode.Deep);
        AwayPawns ??= new List<Transfer.AwayPawnRecord>();
        HostedGuests ??= new List<Transfer.HostedGuestRecord>();
        HostedInvaders ??= new List<Combat.ActiveInvaderRecord>();
        if (string.IsNullOrEmpty(SaveGuid))
            SaveGuid = Guid.NewGuid().ToString("N")[..16];
    }
}
