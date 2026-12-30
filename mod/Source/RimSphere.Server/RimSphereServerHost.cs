using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using RimSphere.Protocol;
using RimSphere.Transport;

namespace RimSphere.Server;

public sealed class ClientSession
{
    public required RimSphereConnection Connection { get; init; }
    internal readonly SaveSession Saves = new();
    internal Task Handler = Task.CompletedTask;
    public required TokenBucketRateLimiter RateLimiter { get; init; }
    public string PlayerId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public PlayerRole Role { get; set; } = PlayerRole.Player;
    public PlayMode Mode { get; set; } = PlayMode.Independent;
    public string ActiveSettlementKey { get; set; } = string.Empty;
    // ActiveSettlementKey can also identify a colony we are visiting. Only a
    // successful registration on this connection establishes a hosted colony.
    internal sealed record HostedColony(string Key, bool Open, bool UnderRaid);
    internal volatile HostedColony? Hosting;
    // Keep the registered home while visiting, without advertising it as a live target.
    internal volatile bool VisitingAway;
    internal string PendingCoopKey = string.Empty;
    public string ApprovedCoopKey { get; set; } = string.Empty;
    internal readonly HashSet<string> SilentInspectKeys = new(StringComparer.OrdinalIgnoreCase);
    // Permissions belong to this connection's current membership. They must
    // never follow a player ID into another room or a replacement connection.
    internal ColonyPermissionFlags CoopPermissions;
    internal void LeaveCoop()
    {
        CoopPermissions = ColonyPermissionFlags.None;
        if (IsManaging(ApprovedCoopKey)) ActiveSettlementKey = Hosting?.Key ?? string.Empty;
        VisitingAway = false;
        ApprovedCoopKey = string.Empty;
    }
    public bool IsManaging(string key) => !string.IsNullOrEmpty(key) &&
        StringComparer.OrdinalIgnoreCase.Equals(ApprovedCoopKey, key) &&
        StringComparer.OrdinalIgnoreCase.Equals(ActiveSettlementKey, key);
    public int Reputation { get; set; } = 100;
    public int PingMs { get; set; }
    public long LastPingBroadcastMs { get; set; }
    internal readonly ReplicaMotionRelay Motion = new();
    internal bool SupportsMotion;
    internal bool SupportsWalkRoutes;
    internal bool SupportsRoomInfo;
    internal bool WantsLand;
    internal (HomeTile Site, int Request, long Until)? PendingLand;
    internal readonly TokenBucketRateLimiter LandRate = new(6, 3);
    internal bool TravelReady;
    internal readonly TokenBucketRateLimiter TravelRate = new(8, 6);
    internal bool WorldPointerReady;
    internal bool WorldPointerVisible;
    internal readonly TokenBucketRateLimiter WorldPointerRate = new(12, 3);
    internal readonly TokenBucketRateLimiter DeveloperRate = new(12, 15);
    internal readonly TokenBucketRateLimiter ModActionRate = new(32, 64);
    internal bool SupportsCompactRoutes;
    internal readonly TokenBucketRateLimiter ViewportRate = new(16, 5);
    internal sealed record ViewSnapshot(string Key, string OwnerConnection, uint Id, ushort Total, int Next);
    internal ViewSnapshot? Viewport;
    internal void ClearViewport(string key)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(Viewport?.Key, key)) Viewport = null;
    }
    public List<ModDescriptor> ActiveMods { get; set; } = new();
    public bool Authenticated { get; set; }
}

/// <summary>
/// Cross-platform headless dedicated server for RimSphere (10+ players, zero RimWorld simulation load).
/// </summary>
public sealed partial class RimSphereServerHost : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, ClientSession> _sessionsByPlayerId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ClientSession> _allConnections = new();
    private readonly ConcurrentDictionary<string, string> _settlementOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ActiveWarBattle> _activeBattles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _coopRejectCooldownUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _streamChanges = new();
    private readonly bool _sessionOnlySettlements;
    private readonly Action<string> _log;

    private sealed class ActiveWarBattle
    {
        public required string BattleId { get; init; }
        public required string AttackerPlayerId { get; init; }
        public required string AttackerName { get; init; }
        public required string DefenderPlayerId { get; init; }
        public required string DefenderName { get; init; }
        public required string SettlementKey { get; init; }
        public required List<string> AttackingPawnUids { get; init; }
        public WarBattlePhase Phase { get; set; } = WarBattlePhase.Active;
        public CancellationTokenSource? GraceCts { get; set; }
    }
    private Task? _acceptTask;
    private LanDiscoveryResponder? _lanResponder;
    private ReplicaDatagramServer? _motion;
    private PublicDirectoryServer? _directoryServer;
    private WebAdminServer? _webAdminServer;
    private Task? _directoryHeartbeatTask;
    private readonly string _directoryToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
    private readonly SemaphoreSlim _directorySignal = new(0, 1);
    private string _lastAdvertisedHost = string.Empty;
    private int _lastAdvertisedPort;
    private string _lastAdvertisedUrl = string.Empty;
    private bool _lastDirectoryWarned;
    private string _lastDirectoryHeartbeatError = string.Empty;
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private long _historicalWireSent;
    private long _historicalWireRecv;
    private readonly object _chatLock = new();
    private readonly List<ServerChatRecord> _chatRing = new();
    private long _chatSeq;
    private readonly object _logLock = new();
    private readonly List<string> _logRing = new();
    private string _lastLogRaw = string.Empty;
    private int _lastLogCount;

    public ServerConfig Config { get; }
    public ServerDatabase Database { get; }
    public ReplicaFanoutRouter ReplicaRouter { get; } = new();
    public AdminCommandProcessor Admin { get; }
    public int BoundPort { get; private set; }
    public int BoundDirectoryPort => _directoryServer?.BoundPort ?? 0;
    public int BoundWebPanelPort => _webAdminServer?.BoundPort ?? 0;
    public bool IsAdvertisingPublic => Config.AdvertiseToPublicDirectory &&
        PublicDirectoryClient.TryNormalizePublicEndpoint(Config.PublicAddress, BoundPort > 0 ? BoundPort : Config.Port, out _, out _);

    private readonly bool _deskSession;
    private readonly HashSet<string> _explicitRoleOverrides = new(StringComparer.OrdinalIgnoreCase);

    public RimSphereServerHost(ServerConfig config, Action<string>? log = null, bool sessionOnlySettlements = false)
    {
        Config = config;
        _sessionOnlySettlements = sessionOnlySettlements;
        _deskSession = sessionOnlySettlements &&
            string.Equals(config.DatabasePath, ":memory:", StringComparison.OrdinalIgnoreCase) &&
            config.AdminPlayerIds.Count == 0;
        Action<string> sink = log ?? Console.WriteLine;
        _log = msg =>
        {
            string normalized = msg ?? string.Empty;
            bool folded = false;
            lock (_logLock)
            {
                if (_logRing.Count > 0 && string.Equals(_lastLogRaw, normalized, StringComparison.Ordinal))
                {
                    _lastLogCount++;
                    _logRing[^1] = $"[{DateTime.Now:HH:mm:ss}] {normalized} (×{_lastLogCount})";
                    folded = true;
                }
                else
                {
                    _lastLogRaw = normalized;
                    _lastLogCount = 1;
                    _logRing.Add($"[{DateTime.Now:HH:mm:ss}] {normalized}");
                    if (_logRing.Count > 300) _logRing.RemoveAt(0);
                }
            }
            if (!folded) sink(normalized);
        };
        Database = new ServerDatabase(config.DatabasePath);
        config.SaveQuotaMiB = Math.Clamp(config.SaveQuotaMiB,0,131072);
        Database.SaveQuota = (long)config.SaveQuotaMiB << 20;
        config.SaveUploadSlots = Math.Clamp(config.SaveUploadSlots,1,256);
        Admin = new AdminCommandProcessor(this);

        IPAddress ip = IPAddress.TryParse(config.BindAddress, out var parsed) ? parsed : IPAddress.Any;
        _listener = new TcpListener(ip, config.Port);
    }

    public void Start()
    {
        foreach (var stl in Database.GetAllSettlements())
            _settlementOwners[stl.SettlementKey] = stl.OwnerPlayerId;

        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        if (Config.EnableLanDiscovery)
        {
            try
            {
                _lanResponder = new LanDiscoveryResponder(Config.LanDiscoveryPort, () => new LanServerBeacon
                {
                    ServerName = Config.ServerName,
                    ServerDescription = PublicRoomListing.Text(Config.ServerDescription, PublicRoomListing.DescriptionLimit),
                    TcpPort = BoundPort,
                    OnlinePlayers = _sessionsByPlayerId.Count,
                    MaxPlayers = Config.MaxPlayers,
                    GameVersion = Config.RequiredGameVersionPrefix,
                    RequiredCoreMods = Config.RequiredMods.Count,
                    PasswordProtected = !string.IsNullOrEmpty(Config.Password)
                });
            }
            catch (Exception ex)
            {
                _log($"[RimSphere.Server] LAN discovery disabled (port busy): {ex.Message}");
            }
        }

        if (Config.EnableMotionPreview)
        {
            try { _motion = new ReplicaDatagramServer((IPEndPoint)_listener.LocalEndpoint); }
            catch (Exception ex) { _log($"[RimSphere.Server] 移动快传不可用，沿用原连接 ({ex.GetType().Name})。"); }
        }
        EnsureDirectoryServerState();
        EnsureWebPanelState();
        _directoryHeartbeatTask = Task.Run(() => RunDirectoryHeartbeatLoopAsync(_cts.Token));
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log($"[RimSphere.Server] Listening on {Config.BindAddress}:{BoundPort} (MaxPlayers={Config.MaxPlayers}, RequiredMods={Config.RequiredMods.Count})");
    }

    private void EnsureDirectoryServerState()
    {
        bool want = Config.EnablePublicDirectoryHost;
        int wantPort = Config.PublicDirectoryPort is >= 0 and <= 65535 ? Config.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort;
        if (!want)
        {
            if (_directoryServer != null)
            {
                var old = _directoryServer;
                _directoryServer = null;
                _ = Task.Run(async () => { try { await old.DisposeAsync().ConfigureAwait(false); } catch { } });
            }
            return;
        }
        if (wantPort == BoundPort && wantPort != 0)
        {
            _log($"[RimSphere.Directory] Directory port {wantPort} conflicts with game port; directory host disabled.");
            return;
        }
        if (_directoryServer != null && _directoryServer.BoundPort == wantPort)
            return;
        if (_directoryServer != null)
        {
            var old = _directoryServer;
            _directoryServer = null;
            _ = Task.Run(async () => { try { await old.DisposeAsync().ConfigureAwait(false); } catch { } });
        }
        try
        {
            var srv = new PublicDirectoryServer(Config.BindAddress, wantPort, _log);
            srv.Start();
            _directoryServer = srv;
        }
        catch (Exception ex)
        {
            _log($"[RimSphere.Directory] Failed to start HTTP directory on port {wantPort}: {ex.Message}");
        }
    }

    private void EnsureWebPanelState()
    {
        if (!Config.EnableWebPanel)
        {
            if (_webAdminServer != null)
            {
                var old = _webAdminServer;
                _webAdminServer = null;
                _ = Task.Run(async () => { try { await old.DisposeAsync().ConfigureAwait(false); } catch { } });
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(Config.WebPanelUsername))
            Config.WebPanelUsername = "admin";
        if (string.IsNullOrWhiteSpace(Config.WebPanelPassword))
        {
            const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
            Span<byte> raw = stackalloc byte[12];
            System.Security.Cryptography.RandomNumberGenerator.Fill(raw);
            var chars = new char[12];
            for (int i = 0; i < chars.Length; i++) chars[i] = alphabet[raw[i] % alphabet.Length];
            Config.WebPanelPassword = new string(chars);
            Config.SaveIfBound();
            _log("[RimSphere.WebPanel] 已生成初始密码。可在本机 server.json 查看 WebPanelPassword，或在托管菜单中重设。");
        }

        int wantPort = Config.WebPanelPort is >= 0 and <= 65535 ? Config.WebPanelPort : ProtocolConstants.DefaultWebPanelPort;
        if (wantPort != 0 && (wantPort == BoundPort || (BoundDirectoryPort > 0 && wantPort == BoundDirectoryPort)))
        {
            _log($"[RimSphere.WebPanel] Web 管理面板端口 {wantPort} 与游戏/目录端口冲突，已跳过启动。");
            return;
        }
        if (_webAdminServer != null && _webAdminServer.BoundPort == wantPort)
            return;
        if (_webAdminServer != null)
        {
            var old = _webAdminServer;
            _webAdminServer = null;
            _ = Task.Run(async () => { try { await old.DisposeAsync().ConfigureAwait(false); } catch { } });
        }
        try
        {
            var web = new WebAdminServer(this, Config.WebPanelBindAddress, wantPort, _log);
            web.Start();
            _webAdminServer = web;
        }
        catch (Exception ex)
        {
            _log($"[RimSphere.WebPanel] 启动管理面板失败（端口 {wantPort}）：{ex.Message}");
        }
    }

    public List<ServerChatRecord> GetRecentChat(long afterSeq = 0)
    {
        lock (_chatLock)
            return afterSeq <= 0 ? _chatRing.ToList() : _chatRing.Where(c => c.Seq > afterSeq).ToList();
    }

    public List<string> GetRecentLogs(int maxLines = 200)
    {
        lock (_logLock)
            return _logRing.Count <= maxLines ? _logRing.ToList() : _logRing.Skip(_logRing.Count - maxLines).ToList();
    }

    private void RecordChat(string channel, string senderId, string senderName, string targetName, string text, long unixTime)
    {
        lock (_chatLock)
        {
            _chatSeq++;
            _chatRing.Add(new ServerChatRecord
            {
                Seq = _chatSeq,
                UnixTime = unixTime,
                Channel = channel,
                SenderId = senderId,
                SenderName = senderName,
                TargetName = targetName,
                Text = text
            });
            if (_chatRing.Count > 200) _chatRing.RemoveAt(0);
        }
    }

    public bool SendServerChat(string text, string senderName = "服务器", bool asAnnouncement = false)
    {
        string clean = (text ?? string.Empty).Trim();
        if (clean.Length == 0) return false;
        if (clean.Length > 500) clean = clean[..500];
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (asAnnouncement)
            BroadcastSystemNotice("ANNOUNCE", clean, isWarning: false);
        var msg = new ChatBroadcastPacket
        {
            ChatChannel = asAnnouncement ? ChatChannel.System : ChatChannel.Global,
            SenderId = "SERVER",
            SenderName = string.IsNullOrWhiteSpace(senderName) ? "服务器" : senderName.Trim(),
            TargetPlayerId = string.Empty,
            Text = clean,
            UnixTime = now
        };
        EncodedFrame frame = FrameCodec.Encode(msg);
        foreach (var peer in _sessionsByPlayerId.Values)
            peer.Connection.TryEnqueueEncoded(frame);
        RecordChat(asAnnouncement ? "公告" : "全服", "SERVER", msg.SenderName, "", clean, now);
        return true;
    }

    // Collect a point-in-time view of connections and traffic.
    public ServerMetricsSnapshot GetMetricsSnapshot()
    {
        var settlements = Database.GetAllSettlements();
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        long liveSent = 0, liveRecv = 0;
        double sentBps = 0, recvBps = 0;
        var playerDtos = new List<ServerPlayerTelemetryDto>();
        foreach (var s in _sessionsByPlayerId.Values.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var snap = s.Connection.Telemetry.GetSnapshot();
            liveSent += snap.TotalWireSent;
            liveRecv += snap.TotalWireReceived;
            sentBps += snap.SentBytesPerSec;
            recvBps += snap.RecvBytesPerSec;
            playerDtos.Add(new ServerPlayerTelemetryDto
            {
                PlayerId = s.PlayerId,
                DisplayName = s.DisplayName,
                Role = s.Role.ToString(),
                Mode = s.Mode.ToString(),
                PingMs = s.PingMs,
                ActiveColonyKey = s.ActiveSettlementKey,
                SentBytesPerSec = snap.SentBytesPerSec,
                RecvBytesPerSec = snap.RecvBytesPerSec,
                TotalWireSent = snap.TotalWireSent,
                TotalWireReceived = snap.TotalWireReceived,
                ModCount = s.ActiveMods.Count,
                RemoteEndpoint = s.Connection.RemoteEndpoint
            });
        }
        int viewers = 0;
        foreach (var stl in settlements)
            viewers += ReplicaRouter.GetViewers(stl.SettlementKey).Count;
        return new ServerMetricsSnapshot
        {
            ServerName = Config.ServerName,
            ServerDescription = Config.ServerDescription,
            GamePort = BoundPort,
            DirectoryPort = BoundDirectoryPort,
            WebPanelPort = BoundWebPanelPort,
            AdvertisingPublic = IsAdvertisingPublic,
            PublicAddress = Config.PublicAddress,
            UptimeSeconds = Math.Max(0, (long)(DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds),
            MemoryMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
            ThreadCount = proc.Threads.Count,
            OnlinePlayers = playerDtos.Count,
            MaxPlayers = Config.MaxPlayers,
            SettlementCount = settlements.Count,
            ActiveReplicaViewers = viewers,
            TotalSentBytesPerSec = sentBps,
            TotalRecvBytesPerSec = recvBps,
            TotalWireSent = Interlocked.Read(ref _historicalWireSent) + liveSent,
            TotalWireReceived = Interlocked.Read(ref _historicalWireRecv) + liveRecv,
            WorldInitialized = IsWorldInitialized,
            WorldSummary = FormatWorldSummary(),
            RequiredModsCount = Config.RequiredMods?.Count ?? 0,
            BlockedModsCount = Config.ModPolicy.BlockedModIds.Count + Config.ModPolicy.ScopedBlockedMods.Count,
            Players = playerDtos,
            Settlements = settlements
        };
    }

    private void TriggerDirectoryRefresh()
    {
        try { _directorySignal.Release(); } catch (SemaphoreFullException) { }
    }

    private PublicDirectoryHeartbeatRequest? BuildDirectoryHeartbeat(bool unlist)
    {
        int gamePort = BoundPort > 0 ? BoundPort : Config.Port;
        if (!PublicDirectoryClient.TryNormalizePublicEndpoint(Config.PublicAddress, gamePort, out string cleanHost, out int resolvedPort))
            return null;
        return new PublicDirectoryHeartbeatRequest
        {
            ServerToken = _directoryToken,
            PublicHost = cleanHost,
            GamePort = resolvedPort,
            ServerName = PublicRoomListing.Text(Config.ServerName, PublicRoomListing.NameLimit),
            ServerDescription = PublicRoomListing.Text(Config.ServerDescription, PublicRoomListing.DescriptionLimit),
            GameVersionPrefix = Config.RequiredGameVersionPrefix,
            ProtocolVersion = ProtocolConstants.ProtocolVersion,
            OnlinePlayers = _sessionsByPlayerId.Count,
            MaxPlayers = Config.MaxPlayers,
            PasswordProtected = !string.IsNullOrEmpty(Config.Password),
            RequiredModsCount = Config.RequiredMods.Count,
            Unlist = unlist
        };
    }

    private bool PointsToLocalDirectory(string normalizedUrl, string cleanHost)
    {
        if (_directoryServer == null || string.IsNullOrEmpty(normalizedUrl)) return false;
        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Port != _directoryServer.BoundPort) return false;
        return string.Equals(uri.Host, cleanHost, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) ||
               string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    // Report the current room to the server directory.
    private async Task SendDirectoryPulseAsync(bool shuttingDown)
    {
        if (!shuttingDown && Config.AdvertiseToPublicDirectory)
        {
            var req = BuildDirectoryHeartbeat(unlist: false);
            if (req == null)
            {
                if (!_lastDirectoryWarned && !string.IsNullOrWhiteSpace(Config.PublicAddress))
                {
                    _lastDirectoryWarned = true;
                    _log($"[RimSphere.Directory] Invalid PublicAddress '{Config.PublicAddress}': must be a public IP or domain.");
                }
                return;
            }
            _lastDirectoryWarned = false;
            if (!string.IsNullOrEmpty(_lastAdvertisedHost) &&
                (!string.Equals(_lastAdvertisedHost, req.PublicHost, StringComparison.OrdinalIgnoreCase) || _lastAdvertisedPort != req.GamePort))
            {
                _directoryServer?.RemoveLocal(_lastAdvertisedHost, _lastAdvertisedPort, _directoryToken);
            }
            _lastAdvertisedHost = req.PublicHost;
            _lastAdvertisedPort = req.GamePort;

            if (_directoryServer != null)
                _directoryServer.UpsertLocal(req);

            string normUrl = PublicDirectoryClient.NormalizeDirectoryBaseUrl(Config.PublicDirectoryUrl);
            _lastAdvertisedUrl = normUrl;
            if (normUrl.Length > 0 && !PointsToLocalDirectory(normUrl, req.PublicHost))
            {
                var (ok, detail) = await PublicDirectoryClient.SendHeartbeatAsync(normUrl, req, _cts.Token).ConfigureAwait(false);
                if (ok)
                {
                    _lastDirectoryHeartbeatError = string.Empty;
                }
                else if (!string.Equals(_lastDirectoryHeartbeatError, detail, StringComparison.Ordinal))
                {
                    _lastDirectoryHeartbeatError = detail;
                    _log($"[RimSphere.Directory] Heartbeat to {normUrl} failed: {detail}");
                }
            }
            return;
        }

        // Unlist previous registration when disabled or shutting down
        if (!string.IsNullOrEmpty(_lastAdvertisedHost))
        {
            string prevHost = _lastAdvertisedHost;
            int prevPort = _lastAdvertisedPort;
            string prevUrl = _lastAdvertisedUrl;
            _lastAdvertisedHost = string.Empty;
            _lastAdvertisedPort = 0;
            _lastAdvertisedUrl = string.Empty;
            _directoryServer?.RemoveLocal(prevHost, prevPort, _directoryToken);
            if (prevUrl.Length > 0 && !PointsToLocalDirectory(prevUrl, prevHost))
            {
                try
                {
                    using var unlistCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                    await PublicDirectoryClient.SendHeartbeatAsync(prevUrl, new PublicDirectoryHeartbeatRequest
                    {
                        ServerToken = _directoryToken,
                        PublicHost = prevHost,
                        GamePort = prevPort,
                        ProtocolVersion = ProtocolConstants.ProtocolVersion,
                        Unlist = true
                    }, unlistCts.Token).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private async Task RunDirectoryHeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SendDirectoryPulseAsync(shuttingDown: false).ConfigureAwait(false);
                await _directorySignal.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch { try { await Task.Delay(5000, ct).ConfigureAwait(false); } catch { break; } }
        }
    }

    public List<PlayerInfoDto> GetOnlinePlayersSnapshot() =>
        _sessionsByPlayerId.Values.Select(s => new PlayerInfoDto
        {
            PlayerId = s.PlayerId,
            DisplayName = s.DisplayName,
            Role = s.Role,
            Mode = s.Mode,
            Online = s.Connection.IsConnected,
            ActiveColonyKey = s.ActiveSettlementKey,
            HostedHomeKey = s.VisitingAway ? "" : s.Hosting?.Key ?? "",
            PingMs = s.PingMs,
            Reputation = s.Reputation
        }).OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public string FormatStatusSummary()
    {
        int online = _sessionsByPlayerId.Count;
        int settlements = Database.GetAllSettlements().Count;
        long totalSent = _sessionsByPlayerId.Values.Sum(s => s.Connection.Telemetry.GetSnapshot().TotalWireSent);
        long totalRecv = _sessionsByPlayerId.Values.Sum(s => s.Connection.Telemetry.GetSnapshot().TotalWireReceived);
        string dirPart = _directoryServer != null ? $" DirPort={_directoryServer.BoundPort} DirServers={_directoryServer.LiveCount}" : "";
        string pubPart = Config.AdvertiseToPublicDirectory ? $" Public={Config.PublicAddress}" : "";
        return $"Server='{Config.ServerName}' Port={BoundPort} Online={online}/{Config.MaxPlayers} Settlements={settlements} WireSent={totalSent}B WireRecv={totalRecv}B{dirPart}{pubPart}";
    }

    public bool KickPlayer(string playerId, string reason)
    {
        ClientSession? session;
        lock (_streamChanges)
        {
            if (!_sessionsByPlayerId.TryRemove(playerId, out session))
                return false;
            DropSessionViews(session);
        }

        session.Connection.TryEnqueue(new ServerNoticePacket { Code = "KICKED", Message = reason, IsWarning = true });
        session.Connection.CloseAfterFlush();
        BroadcastPlayerList();
        return true;
    }

    public void BroadcastSystemNotice(string code, string message, bool isWarning)
    {
        EncodedFrame frame = FrameCodec.Encode(new ServerNoticePacket { Code = code, Message = message, IsWarning = isWarning });
        foreach (var session in _sessionsByPlayerId.Values)
            session.Connection.TryEnqueueEncoded(frame);
    }

    public bool IsWorldInitialized => Config.WorldInitialized || Database.GetAllSettlements().Count > 0;

    public string FormatWorldSummary()
    {
        if (!IsWorldInitialized)
            return "未初始化（等待首位玩家创世）";
        var wp = Config.WorldParams ?? new WorldParamsDto();
        var parts = new List<string>
        {
            $"种子 {(string.IsNullOrWhiteSpace(wp.SeedString) ? "rimsphere" : wp.SeedString)}",
            $"覆盖 {wp.PlanetCoverage:P0}"
        };
        if (!string.IsNullOrWhiteSpace(wp.StorytellerDefName))
            parts.Add($"叙事者 {wp.StorytellerDefName}");
        if (!string.IsNullOrWhiteSpace(wp.DifficultyDefName))
            parts.Add($"难度 {wp.DifficultyDefName}");
        if (wp.DefaultMapSize > 0)
            parts.Add($"地图 {wp.DefaultMapSize}x{wp.DefaultMapSize}");
        return string.Join(" · ", parts);
    }

    public List<ModDescriptor> GetOnlinePlayerModsSnapshot()
    {
        var map = new Dictionary<string, ModDescriptor>(StringComparer.OrdinalIgnoreCase);
        void Merge(ModDescriptor? m)
        {
            if (m == null || string.IsNullOrWhiteSpace(m.PackageId)) return;
            string key = m.NormalizedId;
            if (!map.TryGetValue(key, out var existing))
            {
                map[key] = new ModDescriptor
                {
                    PackageId = m.PackageId,
                    Name = m.Name,
                    Version = m.Version,
                    ContentId = m.ContentId,
                    WorkshopId = m.WorkshopId,
                    Category = m.Category,
                    LoadOrderIndex = m.LoadOrderIndex
                };
            }
            else
            {
                if (string.IsNullOrWhiteSpace(existing.Name) && !string.IsNullOrWhiteSpace(m.Name))
                    existing.Name = m.Name;
                if (existing.WorkshopId == 0 && m.WorkshopId > 0)
                    existing.WorkshopId = m.WorkshopId;
                if (existing.Category == ModCategory.ClientOptional && m.Category != ModCategory.ClientOptional)
                    existing.Category = m.Category;
            }
        }
        foreach (var req in Config.RequiredMods ?? []) Merge(req);
        foreach (var session in _sessionsByPlayerId.Values)
            foreach (var mod in session.ActiveMods)
                Merge(mod);
        return map.Values
            .OrderBy(m => m.LoadOrderIndex)
            .ThenBy(m => string.IsNullOrWhiteSpace(m.Name) ? m.PackageId : m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public List<ModDescriptor> GetPlayerCoreMods(string? playerId = null)
    {
        IEnumerable<ModDescriptor> source;
        if (!string.IsNullOrWhiteSpace(playerId) && _sessionsByPlayerId.TryGetValue(playerId, out var target))
            source = target.ActiveMods;
        else
            source = GetOnlinePlayerModsSnapshot();
        return source
            .Where(m => m != null && !string.IsNullOrWhiteSpace(m.PackageId) &&
                        !ModPolicyEvaluator.IsClientOptional(m, Config.ModPolicy) &&
                        !Config.ModPolicy.IsBlocked(m.PackageId))
            .DistinctBy(m => m.NormalizedId)
            .OrderBy(m => m.LoadOrderIndex)
            .ToList();
    }

    public Dictionary<string, string> GetAdministratorNames() => Database.GetAdministratorNames(Config.AdminPlayerIds);

    private void ApplyLiveRole(string id, PlayerRole role)
    {
        if (!_sessionsByPlayerId.TryGetValue(id, out var live)) return;
        lock (_streamChanges)
        {
            live.Role = role;
            RecheckDeveloperGrant(live);
        }
        BroadcastPlayerList();
        live.Connection.TryEnqueue(new ServerNoticePacket
        {
            Code = "ROLE_CHANGED", Message = $"你的服务器角色已更新为 {role}，权限已生效。",
            IsWarning = role < PlayerRole.Admin
        });
    }

    internal bool SetAccountRole(string id, PlayerRole role)
    {
        if (!Database.SetRole(id, role)) return false;
        _explicitRoleOverrides.Add(id);
        // The configured list grants SuperAdmin on every future login.
        if (role >= PlayerRole.SuperAdmin)
        {
            if (Config.AdminPlayerIds.Add(id)) Config.SaveIfBound();
        }
        else if (RemoveConfiguredAdmin(id))
        {
            Config.SaveIfBound();
        }
        ApplyLiveRole(id, role);
        return true;
    }

    private bool RemoveConfiguredAdmin(string id) => Config.AdminPlayerIds.RemoveWhere(entry =>
        string.Equals(entry, id, StringComparison.OrdinalIgnoreCase) ||
        (id.StartsWith("steam_", StringComparison.OrdinalIgnoreCase) && entry == id[6..])) > 0;

    public (bool Ok, string Message) SetPlayerAdminRole(string playerId, bool isAdmin, string actorId)
    {
        string id = (playerId ?? string.Empty).Trim();
        if (!PlayerIdentityRules.IsValidRequestedPlayerId(id)) return (false, "玩家 ID 格式无效。");
        string accountId = id.Length == 17 && id.All(char.IsAsciiDigit) ? "steam_" + id : id;
        _explicitRoleOverrides.Add(id);
        _explicitRoleOverrides.Add(accountId);
        if (isAdmin)
        {
            Config.AdminPlayerIds.Add(id);
        }
        else
        {
            RemoveConfiguredAdmin(accountId);
        }

        var nextRole = isAdmin ? PlayerRole.SuperAdmin : PlayerRole.Player;
        Database.SetRole(accountId, nextRole);
        ApplyLiveRole(accountId, nextRole);
        bool saved = Config.SaveIfBound();
        Database.WriteAudit("INFO", "ADMIN_ROLE", actorId, $"{(isAdmin ? "grant" : "revoke")} admin for {id} (saved={saved}).");
        return (true, isAdmin
            ? $"已将 {id} 设为管理员{(saved ? "（已保存）" : "")}。"
            : $"已撤销 {id} 的管理员权限{(saved ? "（已保存）" : "")}。");
    }

    public (bool Ok, string Message) ResetWorldAndSaveData(string actorId)
    {
        int cleared;
        lock (_streamChanges)
        {
            foreach (var session in _sessionsByPlayerId.Values)
            {
                if (session.WorldPointerVisible) BroadcastWorldPointer(session, new WorldPointerPacket());
                session.PendingCoopKey = string.Empty;
                session.ApprovedCoopKey = string.Empty;
                session.SilentInspectKeys.Clear();
                session.LeaveCoop();
                session.Hosting = null;
                session.ActiveSettlementKey = string.Empty;
            }
            foreach (string key in _settlementOwners.Keys.ToList())
            {
                foreach (string viewer in ReplicaRouter.GetViewers(key).ToList())
                    StopViewing(key, viewer);
            }
            _settlementOwners.Clear();
            _activeBattles.Clear();

            if (Config.StrictSaves)
                foreach (var session in _sessionsByPlayerId.Values)
                {
                    session.Saves.Ready = false;
                    session.Connection.Close();
                }
            cleared = Database.ResetAllWorldData(actorId);
            Config.WorldInitialized = false;
            Config.WorldParams = new WorldParamsDto();
            Config.SaveIfBound();

            var emptySettlements = FrameCodec.Encode(new SettlementListPacket());
            var emptyDip = FrameCodec.Encode(new DiplomacyStatePacket());
            var emptyEx = FrameCodec.Encode(new ExchangeListPacket());
            var notice = FrameCodec.Encode(new ServerNoticePacket
            {
                Code = "WORLD_RESET",
                Message = "管理员已清空服务器世界与殖民地存档，请返回主菜单重新创世。",
                IsWarning = true
            });
            foreach (var session in _sessionsByPlayerId.Values)
            {
                session.Connection.TryEnqueueEncoded(emptySettlements);
                session.PendingLand = null;
                if (session.WantsLand) session.Connection.TryEnqueue(new LandPacket { Op = LandOp.Directory });
                session.Connection.TryEnqueueEncoded(emptyDip);
                session.Connection.TryEnqueueEncoded(emptyEx);
                session.Connection.TryEnqueueEncoded(notice);
            }
        }
        BroadcastPlayerList();
        return (true, $"已清空服务器世界与存档（清理 {cleared} 个殖民地），下次首位玩家进入时将重新设置叙事者与星球。");
    }

    private static WorldParamsDto SanitizeWorldSetup(WorldParamsDto src)
    {
        return new WorldParamsDto
        {
            WorldName = string.IsNullOrWhiteSpace(src.WorldName) ? "RimSphere" : src.WorldName.Trim()[..Math.Min(src.WorldName.Trim().Length, 64)],
            SeedString = string.IsNullOrWhiteSpace(src.SeedString) ? "rimsphere" : src.SeedString.Trim()[..Math.Min(src.SeedString.Trim().Length, 64)],
            PlanetCoverage = float.IsFinite(src.PlanetCoverage) ? Math.Clamp(src.PlanetCoverage, 0.05f, 1f) : 0.3f,
            Rainfall = Math.Clamp(src.Rainfall, 0, 6),
            Temperature = Math.Clamp(src.Temperature, 0, 6),
            Population = Math.Clamp(src.Population, 0, 6),
            LandmarkDensity = Math.Clamp(src.LandmarkDensity, 0, 6),
            Pollution = float.IsFinite(src.Pollution) ? Math.Clamp(src.Pollution, 0f, 1f) : 0f,
            FactionDefs = (src.FactionDefs ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Take(256).ToList(),
            ActiveDlcIds = (src.ActiveDlcIds ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Take(64).ToList(),
            StorytellerDefName = (src.StorytellerDefName ?? string.Empty).Trim(),
            DifficultyDefName = (src.DifficultyDefName ?? string.Empty).Trim(),
            DefaultMapSize = src.DefaultMapSize is >= 50 and <= 500 ? src.DefaultMapSize : 0,
            NpcFactions = (src.NpcFactions ?? [])
                .Where(f => f != null && !string.IsNullOrWhiteSpace(f.DefName))
                .Take(128)
                .Select(f =>
                {
                    string name = (f.Name ?? string.Empty).Trim();
                    return new NpcFactionDto
                    {
                        DefName = f.DefName.Trim(),
                        Name = name.Length > 64 ? name[..64] : name,
                        ColorFromSpectrum = float.IsFinite(f.ColorFromSpectrum) ? Math.Clamp(f.ColorFromSpectrum, 0f, 1f) : 0f
                    };
                }).ToList(),
            NpcSettlements = (src.NpcSettlements ?? [])
                .Where(s => s != null && !string.IsNullOrWhiteSpace(s.FactionDefName) && s.TileId >= 0 && s.LayerId >= 0)
                .Take(1024)
                .Select(s =>
                {
                    string name = (s.Name ?? string.Empty).Trim();
                    return new NpcSettlementDto
                    {
                        FactionIndex = s.FactionIndex,
                        FactionDefName = s.FactionDefName.Trim(),
                        TileId = s.TileId,
                        LayerId = s.LayerId,
                        Name = name.Length > 64 ? name[..64] : name
                    };
                }).ToList()
        };
    }

    private static WorldParamsDto StripWorldExtras(WorldParamsDto src) => new()
    {
        WorldName = src.WorldName,
        SeedString = src.SeedString,
        PlanetCoverage = src.PlanetCoverage,
        Rainfall = src.Rainfall,
        Temperature = src.Temperature,
        Population = src.Population,
        LandmarkDensity = src.LandmarkDensity,
        Pollution = src.Pollution,
        FactionDefs = src.FactionDefs?.ToList() ?? new(),
        ActiveDlcIds = src.ActiveDlcIds?.ToList() ?? new()
    };

    public List<KnownPlayerRefDto> GetKnownPlayersSnapshot()
    {
        var map = new Dictionary<string, KnownPlayerRefDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in _sessionsByPlayerId.Values)
        {
            if (string.IsNullOrWhiteSpace(session.PlayerId)) continue;
            map[session.PlayerId] = new KnownPlayerRefDto
            {
                PlayerId = session.PlayerId,
                DisplayName = session.DisplayName,
                Online = true,
                Role = session.Role
            };
        }
        foreach (var (pid, name) in Database.GetKnownPlayers(200))
        {
            if (string.IsNullOrWhiteSpace(pid) || map.ContainsKey(pid)) continue;
            map[pid] = new KnownPlayerRefDto
            {
                PlayerId = pid,
                DisplayName = name,
                Online = false,
                Role = Database.GetPlayerRole(pid)
            };
        }
        return map.Values
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Propagate live policy changes to connected players.
    public (bool Ok, string Message) ApplyLiveConfigUpdate(ServerLiveConfigDto dto, string actorId)
    {
        if (dto == null) return (false, "配置数据为空。");
        string name = (dto.ServerName ?? string.Empty).Trim();
        if (name.Length is < 1 or > 64) return (false, "服务器名称长度须为 1~64 字符。");
        if (dto.MaxPlayers is < 1 or > 256) return (false, "最大人数须为 1~256。");
        if (dto.HomeClock is not (null or "pause" or "normal" or "keep"))
            return (false, "共管期间的自家速度只能选暂停、一倍或保持原速。");

        if (dto.EnablePublicDirectoryHost && dto.PublicDirectoryPort is < 1 or > 65535)
            return (false, "目录服务端口须为 1~65535。");
        if (dto.EnablePublicDirectoryHost && dto.PublicDirectoryPort == BoundPort && BoundPort > 0)
            return (false, "目录服务端口不能与游戏端口相同。");

        bool prevBlockDev = Config.BlockDevMode;
        bool prevAllowPvp = Config.AllowPvpWar;
        string prevHomeClock = Config.HomeClock;
        Config.ServerName = name;
        Config.ServerDescription = PublicRoomListing.Text(dto.ServerDescription ?? string.Empty, PublicRoomListing.DescriptionLimit);
        Config.MaxPlayers = dto.MaxPlayers;
        if (dto.ChangePassword) Config.Password = dto.Password ?? string.Empty;
        Config.EnableLanDiscovery = dto.EnableLanDiscovery;
        Config.AdvertiseToPublicDirectory = dto.AdvertiseToPublicDirectory;
        Config.PublicAddress = (dto.PublicAddress ?? string.Empty).Trim();
        Config.PublicDirectoryUrl = (dto.PublicDirectoryUrl ?? string.Empty).Trim();
        Config.EnablePublicDirectoryHost = dto.EnablePublicDirectoryHost;
        Config.PublicDirectoryPort = dto.PublicDirectoryPort is >= 1 and <= 65535 ? dto.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort;
        Config.BlockDevMode = dto.BlockDevMode;
        Config.EnforceModPolicy = dto.EnforceModPolicy;
        Config.ModPolicy.RequireCoreLoadOrderMatch = dto.RequireCoreLoadOrderMatch;
        Config.ModPolicy.AutoAllowClientOptionalMods = dto.AutoAllowClientOptionalMods;
        Config.ModPolicy.ExemptAdminsFromBlockedMods = dto.ExemptAdminsFromBlockedMods;
        Config.ModPolicy.BlockedModIds = new HashSet<string>(
            (dto.BlockedModIds ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);
        Config.ModPolicy.ScopedBlockedMods = ModPolicyConfig.NormalizeScopedBlockedMods(
            dto.ScopedBlockedMods, Config.ModPolicy.BlockedModIds);
        Config.ModPolicy.ClientOptionalAllowlist = new HashSet<string>(
            (dto.ClientOptionalAllowlist ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);
        Config.CoopJoinRejectCooldownSeconds = Math.Clamp(dto.CoopJoinRejectCooldownSeconds, 0, 3600);
        Config.NewColonyProtectionHours = Math.Clamp(dto.NewColonyProtectionHours, 0, 720);
        Config.WarPrepMinutes = Math.Clamp(dto.WarPrepMinutes, 0, 1440);
        Config.AllowPvpWar = dto.AllowPvpWar;
        if (dto.HomeClock != null) Config.HomeClock = dto.HomeClock;

        string reqModMsg = "";
        if (dto.UpdateRequiredMods)
        {
            Config.RequiredMods = (dto.RequiredMods ?? [])
                .Where(m => m != null && !string.IsNullOrWhiteSpace(m.PackageId))
                .Take(2048)
                .ToList();
            reqModMsg = $"，必装核心模组已更新为 {Config.RequiredMods.Count} 个";
        }

        bool saved = Config.SaveIfBound();
        Database.WriteAudit("INFO", "SERVER_CONFIG", actorId,
            $"Updated server config: name='{Config.ServerName}', max={Config.MaxPlayers}, blockDev={Config.BlockDevMode}, enforceMods={Config.EnforceModPolicy}, bannedMods={Config.ModPolicy.BlockedModIds.Count}, scopedBannedMods={Config.ModPolicy.ScopedBlockedMods.Count}, requiredMods={Config.RequiredMods.Count}, saved={saved}.");

        if (prevBlockDev != Config.BlockDevMode)
            BroadcastDeveloperPolicy();
        if (prevAllowPvp != Config.AllowPvpWar)
            BroadcastPvpPolicy();
        if (prevHomeClock != Config.HomeClock)
            BroadcastSystemNotice("HOME_CLOCK", Config.HomeClock, isWarning: false);

        EnsureDirectoryServerState();
        TriggerDirectoryRefresh();

        int kicked = EnforceBlockedModsOnConnectedClients();
        int ended = RecheckCoopMods();
        string extra = kicked > 0 ? $"，已断开 {kicked} 名使用了禁用模组的玩家" : "";
        if (ended > 0) extra += $"，已结束 {ended} 个模组不一致的共管连接";
        return (true, saved ? $"服务器设置已保存并实时生效{reqModMsg}{extra}。" : $"服务器设置已实时生效（当前未绑定配置文件）{reqModMsg}{extra}。");
    }

    public int EnforceBlockedModsOnConnectedClients()
    {
        if (!Config.ModPolicy.HasAnyBlockedRules) return 0;
        var toKick = new List<(string PlayerId, string Names)>();
        foreach (var session in _sessionsByPlayerId.Values)
        {
            bool sessionAdmin = session.Role >= PlayerRole.Admin;
            if (sessionAdmin && Config.ModPolicy.ExemptAdminsFromBlockedMods)
                continue;
            var hit = session.ActiveMods
                .Where(m => Config.ModPolicy.IsBlockedForPlayer(m.PackageId, session.PlayerId, sessionAdmin))
                .Select(m => $"{m.Name}({m.PackageId})")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (hit.Count > 0)
                toKick.Add((session.PlayerId, string.Join("、", hit.Take(5))));
        }

        foreach (var (playerId, names) in toKick)
        {
            ClientSession? session;
            lock (_streamChanges)
            {
                if (!_sessionsByPlayerId.TryRemove(playerId, out session)) continue;
                DropSessionViews(session);
            }
            session.Connection.TryEnqueue(new ServerNoticePacket
            {
                Code = "MOD_BLOCKED",
                Message = $"服务器已禁用模组：{names}，请关闭这些模组后重连。",
                IsWarning = true
            });
            session.Connection.CloseAfterFlush();
        }
        if (toKick.Count > 0) BroadcastPlayerList();
        return toKick.Count;
    }

    public void BroadcastPlayerList()
    {
        EncodedFrame frame = FrameCodec.Encode(new PlayerListPacket { Players = GetOnlinePlayersSnapshot() });
        foreach (var session in _sessionsByPlayerId.Values)
            session.Connection.TryEnqueueEncoded(frame);
    }

    public void BroadcastSettlementList(bool landChanged = false)
    {
        lock (_streamChanges)
        {
            if (_cts.IsCancellationRequested) return;
            var frame = FrameCodec.Encode(CurrentSettlementList());
            EncodedFrame? land = null;
            foreach (var session in _sessionsByPlayerId.Values)
            {
                session.Connection.TryEnqueueEncoded(frame);
                if (landChanged && session.WantsLand) session.Connection.TryEnqueueEncoded(land ??= LandDirectory());
            }
        }
    }

    private bool TryGetLiveHost(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ClientSession? host)
    {
        host = null;
        return _settlementOwners.TryGetValue(key, out var id) &&
               _sessionsByPlayerId.TryGetValue(id, out host) && host.Connection.IsConnected &&
               !host.VisitingAway && host.Hosting is { } colony && StringComparer.OrdinalIgnoreCase.Equals(colony.Key, key);
    }

    // Database records are history. Do not expose yesterday's raid or open
    // invitations before this connection has loaded and reported the colony.
    private SettlementListPacket CurrentSettlementList()
    {
        var packet = new SettlementListPacket();
        foreach (var row in Database.GetAllSettlements())
        {
            ClientSession.HostedColony? live = TryGetLiveHost(row.SettlementKey, out var owner) &&
                owner.PlayerId == row.OwnerPlayerId && owner.Hosting?.Key == row.SettlementKey ? owner.Hosting : null;
            if (live == null && _sessionOnlySettlements) continue;
            row.CoopOpen = live?.Open == true;
            row.UnderRaid = live?.UnderRaid == true;
            packet.Settlements.Add(row);
        }
        return packet;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var session = new ClientSession
                {
                    Connection = new RimSphereConnection(tcp),
                    RateLimiter = new TokenBucketRateLimiter(Config.MaxPacketsPerSecond, Config.MaxBurstPackets)
                };
                _allConnections[session.Connection.ConnectionId] = session;
                if (Config.VerboseLogs)
                    _log($"[RimSphere.Server] Incoming TCP connection from {session.Connection.RemoteEndpoint}");
                // Always enter the cleanup path even if shutdown races the accept.
                session.Handler = Task.Run(async () =>
                {
                    try { await HandleClientAsync(session, ct).ConfigureAwait(false); }
                    finally { _allConnections.TryRemove(session.Connection.ConnectionId, out _); }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _log($"[RimSphere.Server] Accept loop error: {ex.Message}");
        }
    }

    // Separate the initial handshake from authenticated traffic.
    private async Task HandleClientAsync(ClientSession session, CancellationToken ct)
    {
        long nextReport = Environment.TickCount64 + 15000, dropped = 0, combined = 0;
        int peakPing = 0;
        void ReportRelay()
        {
            var stats = session.Connection.Telemetry.GetSnapshot();
            var (queue, write, pending) = session.Connection.ReadSendPeaks();
            if (Config.VerboseLogs && (queue >= 125 || write >= 125 || pending >= 125 || peakPing >= 250 ||
                stats.DroppedStaleReplicaFrames != dropped || stats.CoalescedReplicaFrames != combined))
                _log($"[RimSphere.Server] 转发 {session.Connection.ConnectionId} 本段往返最高 {peakPing} ms，地图排队最长 {queue} ms，写入最长 {write} ms，当前写入已等待 {pending} ms，合并 {stats.CoalescedReplicaFrames - combined}，跳过 {stats.DroppedStaleReplicaFrames - dropped}。");
            dropped = stats.DroppedStaleReplicaFrames;
            combined = stats.CoalescedReplicaFrames;
            peakPing = 0;
        }
        try
        {
            await session.Connection.AcceptTransportAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested && session.Connection.IsConnected)
            {
                IPacket? packet = await session.Connection.ReadNextPacketAsync(ct).ConfigureAwait(false);
                if (packet == null) break;

                if (!session.RateLimiter.TryConsume())
                {
                    Database.WriteAudit("WARN", "RATE_LIMIT", session.PlayerId, $"Disconnected {session.Connection.RemoteEndpoint} for packet flooding.");
                    session.Connection.TryEnqueue(new ServerNoticePacket { Code = "RATE_LIMIT", Message = "Packet rate limit exceeded.", IsWarning = true });
                    break;
                }

                if (packet is PingPacket ping)
                {
                    int reported = Math.Clamp(ping.ReportedPingMs, 0, 9999);
                    bool changed = Math.Abs(reported - session.PingMs) >= 3;
                    session.PingMs = reported;
                    session.Connection.TryEnqueue(new PongPacket { EchoTimestampMs = ping.TimestampMs });
                    long nowMs = Environment.TickCount64;
                    peakPing = Math.Max(peakPing, reported);
                    if (session.Authenticated && nowMs >= nextReport)
                    {
                        ReportRelay();
                        nextReport = nowMs + 15000;
                    }
                    if (session.Authenticated && (changed || nowMs - session.LastPingBroadcastMs >= 10000))
                    {
                        session.LastPingBroadcastMs = nowMs;
                        BroadcastPlayerList();
                    }
                    continue;
                }

                if (!session.Authenticated)
                {
                    if (packet is not HelloPacket hello)
                    {
                        RejectAndClose(session, RejectReason.ProtocolMismatch, "握手协议异常：首个数据包必须为 Hello。");
                        break;
                    }

                    if (!HandleHello(session, hello))
                        break;
                    continue;
                }

                DispatchAuthenticatedPacket(session, packet);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidDataException ex)
        {
            Database.WriteAudit("WARN", "BAD_PACKET", session.PlayerId, $"Malformed packet from {session.Connection.RemoteEndpoint}: {ex.Message}");
        }
        catch (Exception ex)
        {
            if (ex is IOException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException)
            {
                if (Config.VerboseLogs)
                    _log($"[RimSphere.Server] Client disconnect ({session.Connection.RemoteEndpoint}): {ex.Message}");
            }
            else
            {
                _log($"[RimSphere.Server] Client error ({session.Connection.RemoteEndpoint}): {ex.Message}");
            }
        }
        finally
        {
            _saveQueue.Release(session);
            if (session.SupportsMotion) _motion?.Unregister(session.Connection);
            if (session.Authenticated) ReportRelay();
            if (!string.IsNullOrEmpty(session.PlayerId))
            {
                // A duplicate-login kick may close the previous transport after the replacement
                // has subscribed. Don't revoke that new session's view or start another timeout.
                lock (_streamChanges)
                {
                    if (_sessionsByPlayerId.TryRemove(new KeyValuePair<string, ClientSession>(session.PlayerId, session)))
                        DropSessionViews(session);
                }
                BroadcastPlayerList();
                _log($"[RimSphere.Server] 玩家「{session.DisplayName}」已断开。");
            }
            var endStats = session.Connection.Telemetry.GetSnapshot();
            Interlocked.Add(ref _historicalWireSent, endStats.TotalWireSent);
            Interlocked.Add(ref _historicalWireRecv, endStats.TotalWireReceived);
            await session.Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Validate identity, protocol and mod policy before admitting a player.
    private bool HandleHello(ClientSession session, HelloPacket hello)
    {
        bool strict = Config.StrictSaves;
        if (strict && (hello.RequestedMode is not (PlayMode.Independent or PlayMode.PureCoop) ||
            (hello.RequestedMode == PlayMode.Independent && !hello.SupportsManagedSaves)))
        {
            RejectAndClose(session, RejectReason.ProtocolMismatch, "服务器已启用严格联机档，请升级星环共境至 0.1.0 或以上。");
            return false;
        }
        if (hello.ProtocolVersion != ProtocolConstants.ProtocolVersion)
        {
            RejectAndClose(session, RejectReason.ProtocolMismatch,
                $"星环共境版本不一致。房间是 v{ProtocolConstants.ProtocolVersion}，你的是 v{hello.ProtocolVersion}。请更新到同一版并重启游戏。");
            return false;
        }

        if (!string.IsNullOrEmpty(Config.RequiredGameVersionPrefix) &&
            !hello.GameVersion.StartsWith(Config.RequiredGameVersionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            RejectAndClose(session, RejectReason.GameVersionMismatch,
                $"RimWorld 游戏版本不匹配：服务器要求 {Config.RequiredGameVersionPrefix}.x，当前客户端为 {hello.GameVersion}。");
            return false;
        }

        if (!string.IsNullOrEmpty(Config.Password) &&
            !string.Equals(Config.Password, hello.Password, StringComparison.Ordinal))
        {
            RejectAndClose(session, RejectReason.WrongPassword, "房间密码错误，请检查密码后重试。");
            return false;
        }

        bool deskMode = _deskSession;
        bool hasExplicitRole = !string.IsNullOrWhiteSpace(hello.PlayerId) &&
            (_explicitRoleOverrides.Contains(hello.PlayerId) ||
             PlayerIdentityRules.MatchesAdminEntry(Config.AdminPlayerIds, hello.PlayerId));
        bool isAdmin = deskMode && !hasExplicitRole
            ? hello.RequestedMode == PlayMode.Independent
            : PlayerIdentityRules.MatchesAdminEntry(Config.AdminPlayerIds, hello.PlayerId) ||
              (!string.IsNullOrWhiteSpace(hello.PlayerId) && Database.GetPlayerRole(hello.PlayerId) >= PlayerRole.Admin);

        // A fresh persistent database determines its first administrator during
        // registration, under the DB lock, before any new player row is written.
        if (deskMode && Config.BlockDevMode && hello.DevModeEnabled && !isAdmin)
        {
            RejectAndClose(session, RejectReason.DevModeBlocked, "服务器已禁止普通玩家开启开发者模式，请关闭开发者模式后重连。");
            return false;
        }

        if (_sessionsByPlayerId.Count >= Config.MaxPlayers)
        {
            RejectAndClose(session, RejectReason.ServerFull, $"服务器人数已满（上限 {Config.MaxPlayers} 人），请稍后再试。");
            return false;
        }

        int allowedClientOptional = 0;
        var requiredToCheck = Config.EnforceModPolicy ? Config.RequiredMods : [];
        if (requiredToCheck.Count > 0 || Config.ModPolicy.HasAnyBlockedRules)
        {
            ModCompatibilityReport report = ModPolicyEvaluator.Evaluate(requiredToCheck, hello.ActiveMods, Config.ModPolicy, isAdmin, hello.PlayerId);
            if (!report.IsCompatible)
            {
                _log($"[RimSphere.Server] Rejected '{hello.DisplayName}' ({session.Connection.RemoteEndpoint}): ModMismatch - {report.Summary}");
                session.Connection.TryEnqueue(new RejectPacket
                {
                    Reason = RejectReason.ModMismatch,
                    Detail = report.Summary,
                    ServerRequiredMods = requiredToCheck,
                    BlockedModIds = Config.ModPolicy.GetEffectiveBlockedModsForPlayer(hello.PlayerId, isAdmin)
                });
                session.Connection.CloseAfterFlush();
                return false;
            }
            allowedClientOptional = report.AllowedClientOnlyMods.Count;
        }

        AuthResult auth = Database.AuthenticateOrCreatePlayer(
            hello.PlayerId,
            hello.AuthToken,
            hello.DisplayName,
            strict ? "" : hello.SaveGuid,
            strict ? 0 : hello.SaveTicksGame,
            Config.AdminPlayerIds, requireAdminForDev: !deskMode && Config.BlockDevMode && hello.DevModeEnabled);

        if (!auth.Ok)
        {
            RejectAndClose(session, auth.RejectReason, auth.Detail);
            return false;
        }

        PlayerRole effectiveRole = auth.Role;
        if (deskMode)
        {
            bool explicitAfterAuth = _explicitRoleOverrides.Contains(auth.PlayerId) ||
                                     PlayerIdentityRules.MatchesAdminEntry(Config.AdminPlayerIds, auth.PlayerId);
            if (!explicitAfterAuth)
            {
                PlayerRole deskRole = hello.RequestedMode == PlayMode.Independent ? PlayerRole.SuperAdmin : PlayerRole.Player;
                if (effectiveRole != deskRole)
                {
                    Database.SetRole(auth.PlayerId, deskRole);
                    effectiveRole = deskRole;
                }
            }
            else if (PlayerIdentityRules.MatchesAdminEntry(Config.AdminPlayerIds, auth.PlayerId) &&
                     effectiveRole < PlayerRole.SuperAdmin)
            {
                Database.SetRole(auth.PlayerId, PlayerRole.SuperAdmin);
                effectiveRole = PlayerRole.SuperAdmin;
            }
        }
        else if (auth.Role >= PlayerRole.SuperAdmin &&
                 Config.AdminPlayerIds.Count == 0 &&
                 !string.IsNullOrWhiteSpace(auth.PlayerId))
        {
            // Keep server.json and ServerGui Admin list synchronized with auto-promoted first SuperAdmin.
            Config.AdminPlayerIds.Add(auth.PlayerId);
            Config.SaveIfBound();
        }

        session.PlayerId = auth.PlayerId;
        session.DisplayName = hello.DisplayName.Trim();
        session.Role = effectiveRole;
        session.Mode = hello.RequestedMode;
        session.Reputation = auth.Reputation;
        session.ActiveMods = hello.ActiveMods.ToList();
        // Login already broadcasts the player list. The first heartbeat is a probe
        // with no measured RTT yet, not a reason for a second room-wide broadcast.
        session.LastPingBroadcastMs = Environment.TickCount64;
        session.Authenticated = true;
        lock (_streamChanges)
        {
            if (strict != Config.StrictSaves)
            {
                RejectAndClose(session, RejectReason.AuthFailed, "存档规则已变更，请重新连接。");
                return false;
            }
            session.Saves.Required = strict && session.Mode == PlayMode.Independent;
            // A menu login has no map for pending shipments until the selected colony registers.
            session.Saves.DeferDeliveries = !strict && hello.SupportsManagedSaves &&
                session.Mode == PlayMode.Independent && string.IsNullOrEmpty(hello.SaveGuid);
            // A replacement transport is a fresh session. Reconnect below will restore
            // a live battle with its clipped snapshot, never an older full subscription.
            if (_sessionsByPlayerId.TryRemove(auth.PlayerId, out var prev))
            {
                DropSessionViews(prev);
                prev.Connection.TryEnqueue(new ServerNoticePacket { Code = "DUPLICATE_LOGIN", Message = "Signed in from another location.", IsWarning = true });
                prev.Connection.Close();
            }
            _sessionsByPlayerId[session.PlayerId] = session;
        }
        _log($"[RimSphere.Server] 玩家「{session.DisplayName}」已连接（{session.Mode}，{session.Connection.RemoteEndpoint}）");

        byte[] ticket = [];
        if (_motion != null && hello.SupportsMotionPreview)
        {
            try { ticket = _motion.Register(session.Connection); }
            catch (Exception ex) { _log($"[RimSphere.Server] 移动快传注册失败，沿用原连接 ({ex.GetType().Name})。"); }
        }
        session.SupportsMotion = ticket.Length != 0;
        session.SupportsRoomInfo = hello.SupportsRoomInfo;
        session.SupportsWalkRoutes = hello.SupportsWalkRoutes;
        bool worldNeedsSetup = hello.SupportsWorldSetup && !IsWorldInitialized && hello.RequestedMode == PlayMode.Independent;
        WorldParamsDto welcomeWorld = hello.SupportsWorldSetup ? Config.WorldParams : StripWorldExtras(Config.WorldParams);
        session.Connection.TryEnqueue(new WelcomePacket
        {
            MotionTicket = ticket,
            ServerName = Config.ServerName,
            ServerDescription = hello.SupportsRoomInfo ? PublicRoomListing.Text(Config.ServerDescription, PublicRoomListing.DescriptionLimit) : "",
            ServerCapacity = hello.SupportsRoomInfo ? Config.MaxPlayers : 0,
            RequiresPassword = hello.SupportsRoomInfo && !string.IsNullOrEmpty(Config.Password),
            SupportsWorldPointer = hello.SupportsRoomInfo,
            SupportsTravel = hello.SupportsRoomInfo,
            SupportsLand = true,
            ManagedSaves = session.Saves.Required,
            ServerBlockDevMode = Config.BlockDevMode,
            ServerAllowPvpWar = Config.AllowPvpWar,
            WorldNeedsSetup = worldNeedsSetup,
            AssignedPlayerId = auth.PlayerId,
            IssuedAuthToken = auth.IssuedToken,
            Role = effectiveRole,
            WorldParams = welcomeWorld,
            ServerRequiredMods = Config.RequiredMods,
            AllowedClientOptionalModCount = allowedClientOptional,
            ServerUnixTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });

        // Older servers send no policy. Independent clients start paused on each Welcome.
        if (hello.RequestedMode == PlayMode.Independent && Config.HomeClock != "pause")
            session.Connection.TryEnqueue(new ServerNoticePacket { Code = "HOME_CLOCK", Message = Config.HomeClock });
        lock (_streamChanges) session.Connection.TryEnqueue(CurrentSettlementList());
        session.Connection.TryEnqueue(new DiplomacyStatePacket { Pairs = Database.GetAllDiplomacyPairs() });
        session.Connection.TryEnqueue(new ExchangeListPacket { Offers = Database.GetOpenExchangeOffers(session.PlayerId) });
        session.Connection.TryEnqueue(Database.GetLogisticsHistory(session.PlayerId));
        session.Connection.TryEnqueue(new RansomListPacket { Ransoms = Database.GetOpenRansomsForPlayer(session.PlayerId) });
        BroadcastPlayerList();
        if (session.Saves.Required) SendSaveStatus(session);
        else if (!strict && !session.Saves.DeferDeliveries) ResumeDeliveries(session);
        return true;
    }

    private void ResumeDeliveries(ClientSession session)
    {
        if (session.Mode == PlayMode.PureCoop || !IsCurrentSession(session) ||
            session.Saves.DeferDeliveries || (Config.StrictSaves && !session.Saves.Ready)) return;
        HandleReconnectDuringWarBattle(session);

        // Flush any pending revoked duplicate-pawn notices for this host.
        var revocations = Database.PendingRevocations(session.PlayerId);
        foreach (var group in revocations.GroupBy(r => r.SettlementKey, StringComparer.OrdinalIgnoreCase))
        foreach (var batch in group.Chunk(128))
        {
            session.Connection.TryEnqueue(new PawnRevokedPacket
            {
                SettlementKey = group.Key,
                PawnUids = batch.Select(x => x.PawnUid).ToList(),
                Reason = batch[0].Reason
            });
        }

        // Deliver any queued offline mailbox transfers.
        foreach (var pending in Database.GetPendingDeliveriesFor(session.PlayerId))
            DeliverRecord(session.PlayerId, pending, resume: true);
        RefreshHistory(session.PlayerId);
    }

    // Dispatch using the identity bound to this connection.
    private void DispatchAuthenticatedPacket(ClientSession session, IPacket packet)
    {
        if (packet is LandPacket land)
        {
            HandleLand(session, land);
            return;
        }
        if (packet is ManagedSavePacket save)
        {
            if (session.Saves.Required) HandleManagedSave(session,save);
            return;
        }
        // A policy change after the original debit cannot turn an accepted
        // shipment into a new rejection (and a second local refund).
        if (packet is TransferPreparePacket retry && Database.ExistingTransfer(session.PlayerId, retry) is { } receipt)
        {
            session.Connection.TryEnqueue(receipt);
            return;
        }
        if (Config.StrictSaves && BlockedBySavePolicy(session, packet)) return;
        switch (packet)
        {
            case SettlementRegisterPacket reg:
                RegisterColony(session, reg);
                break;

            case ColonyStatsHeartbeatPacket hb:
                lock (_streamChanges)
                {
                    if (session.Hosting?.Key != hb.SettlementKey || !IsCurrentSession(session) ||
                        !Database.UpdateSettlementHeartbeat(session.PlayerId, hb, out bool rollback)) break;
                    // Ignore stale heartbeats from before an approval or a previous visit.
                    if (session.IsManaging(hb.VisitingKey) && session.VisitingAway == hb.AtHome)
                    {
                        if (!hb.AtHome && _activeBattles.Values.Any(b => b.SettlementKey == hb.SettlementKey))
                        {
                            session.Connection.TryEnqueue(new ServerNoticePacket { Code = "DEFEND_HOME",
                                Message = "基地正在遭受玩家进攻，请先完成防守。", IsWarning = true });
                            break;
                        }
                        if (!hb.AtHome) CloseHomeViewers(session, session.Hosting);
                        session.VisitingAway = !hb.AtHome;
                        BroadcastPlayerList();
                    }
                    session.Hosting = new(hb.SettlementKey, hb.CoopOpen, hb.UnderRaid);
                    if (rollback)
                    {
                        session.Connection.TryEnqueue(new ServerNoticePacket
                        {
                            Code = "SL_AUDIT",
                            Message = "Save rollback detected and logged by server integrity monitor.",
                            IsWarning = true
                        });
                    }
                    BroadcastSettlementList();
                }
                break;

            case ChatSendPacket chat:
                HandleChat(session, chat);
                break;

            case WorldPointerPacket pointer:
                RelayWorldPointer(session, pointer);
                break;
            case TravelStatePacket travel:
                RelayTravel(session, travel);
                break;

            case DiplomacyActionPacket dip:
                HandleDiplomacyAction(session, dip);
                break;

            case ExchangePostPacket exPost:
                HandleExchangePost(session, exPost);
                break;

            case ExchangeBuyPacket exBuy:
                HandleExchangeBuy(session, exBuy);
                break;

            case ExchangeCancelPacket exCancel:
                HandleExchangeCancel(session, exCancel);
                break;

            case PawnReturnRequestPacket retReq:
                lock (_streamChanges) HandlePawnReturnRequest(session, retReq);
                break;

            case SupportControlPacket supCtrl:
                HandleSupportControl(session, supCtrl);
                break;

            case ReplicaSubscribePacket sub:
                HandleReplicaSubscribe(session, sub);
                break;

            case ReplicaUnsubscribePacket unsub:
                HandleReplicaUnsubscribe(session, unsub);
                break;

            case ReplicaSnapshotChunkPacket chunk:
                HandleReplicaSnapshotChunk(session, chunk);
                break;

            case CoopSelectionPacket selection:
                RelaySelection(session, selection);
                break;

            case ReplicaViewportPacket viewport:
                RelayViewport(session, viewport);
                break;

            case ReplicaDeltaBatchPacket delta:
                if (!TryGetLiveHost(delta.SettlementKey, out var deltaOwner) || deltaOwner != session) break;
                if (!string.IsNullOrEmpty(delta.TargetViewerId))
                {
                    // Fog-of-War clipped stream targeted exclusively to an attacking PvP player.
                    if ((delta.ColonyStatus == null || delta.ColonyStatus.IsFogOnly()) &&
                        !delta.HasRightPanelSync && delta.WorkProgress == null &&
                        delta.Suppression == null && delta.Turrets == null)
                        ResolveViewer(delta.SettlementKey, delta.TargetViewerId, fogged: true)?.TryEnqueue(delta);
                }
                else
                {
                    // Normal friendly 1-to-N fan-out (exclude active hostile attackers so they NEVER get unclipped deltas!).
                    ReplicaRouter.FanoutDelta(delta, session.PlayerId,
                        id => ResolveViewer(delta.SettlementKey, id, fogged: false),
                        (id, connection) => PreviewMotion(delta, id, connection));
                }
                break;

            case RemoteLogisticsQueryPacket logQuery:
                lock (_streamChanges) HandleRemoteLogisticsQuery(session, logQuery);
                break;

            case RemoteLogisticsSnapshotPacket logSnap:
                lock (_streamChanges)
                {
                    if (TryGetLiveHost(logSnap.SettlementKey, out var logOwner) && logOwner == session &&
                        _sessionsByPlayerId.TryGetValue(logSnap.TargetPlayerId, out var logTarget) &&
                        CanManageLogistics(logTarget, logSnap.SettlementKey))
                        logTarget.Connection.TryEnqueue(logSnap);
                }
                break;

            case RemoteLogisticsMutatePacket logMut:
                lock (_streamChanges) HandleRemoteLogisticsMutate(session, logMut);
                break;

            case WarAttackRequestPacket warAtk:
                lock (_streamChanges) HandleWarAttackRequest(session, warAtk);
                break;

            case WarRetreatRequestPacket warRetreat:
                HandleWarRetreatRequest(session, warRetreat);
                break;

            case WarSettlementReportPacket warReport:
                HandleWarSettlementReport(session, warReport);
                break;

            case RansomActionPacket ransomAct:
                HandleRansomAction(session, ransomAct);
                break;

            case CoopJoinRequestPacket coopReq:
                HandleCoopJoinRequest(session, coopReq);
                break;

            case CoopJoinDecisionPacket coopDec:
                HandleCoopJoinDecision(session, coopDec);
                break;

            case PermissionUpdatePacket permUpd:
                HandlePermissionUpdate(session, permUpd);
                break;

            case RemoteCommandPacket remoteCmd:
                HandleRemoteCommand(session, remoteCmd);
                break;

            case RemoteReplyPacket remoteReply:
                lock (_streamChanges)
                {
                    if (TryGetLiveHost(remoteReply.SettlementKey, out var commandOwner) && commandOwner == session &&
                        _sessionsByPlayerId.TryGetValue(remoteReply.TargetPlayerId, out var replyTarget) &&
                        GetEffectivePermissions(remoteReply.SettlementKey, replyTarget.PlayerId).HasFlag(ColonyPermissionFlags.View))
                        replyTarget.Connection.TryEnqueue(remoteReply);
                }
                break;

            case TransferPreparePacket prep:
                HandleTransferPrepare(session, prep);
                break;

            case TransferAckPacket ack:
                HandleTransferAck(session, ack);
                break;

            case RaidHelpAlertPacket raid:
                if (!TryGetLiveHost(raid.SettlementKey, out var raidHost) || raidHost != session) break;
                raid.HostPlayerId = session.PlayerId;
                raid.HostPlayerName = session.DisplayName;
                lock (_streamChanges)
                {
                    if (session.Hosting != null &&
                        string.Equals(session.Hosting.Key, raid.SettlementKey, StringComparison.OrdinalIgnoreCase))
                    {
                        session.Hosting = session.Hosting with { UnderRaid = raid.AllowDropPodAid };
                    }
                }
                BroadcastSettlementList();
                if (!raid.AllowDropPodAid) break;
                EncodedFrame raidFrame = FrameCodec.Encode(raid);
                foreach (var peer in _sessionsByPlayerId.Values)
                {
                    if (!string.Equals(peer.PlayerId, session.PlayerId, StringComparison.OrdinalIgnoreCase))
                        peer.Connection.TryEnqueueEncoded(raidFrame);
                }
                break;

            case AdminCommandPacket adminCmd:
                var (ok, output) = Admin.Execute(session.Role, session.PlayerId, adminCmd.CommandLine);
                session.Connection.TryEnqueue(new AdminResponsePacket
                {
                    RequestId = adminCmd.RequestId,
                    Ok = ok,
                    Output = output
                });
                break;
        }
    }

    private bool PreviewMotion(ReplicaDeltaBatchPacket delta, string id, RimSphereConnection connection)
    {
        if (_motion == null || !_sessionsByPlayerId.TryGetValue(id, out var peer) ||
            peer.Connection != connection || !peer.SupportsMotion) return false;
        string key = delta.SettlementKey;
        lock (_streamChanges)
        {
            if (!peer.IsManaging(key) || !peer.Motion.Matches(key) ||
                !ReplicaRouter.HasViewer(key, id) || IsAttacker(key, id)) return false;
            if (!_motion.IsActive(connection) || !peer.Motion.AllowPreview(delta))
                return peer.Motion.CanSkipDuplicate(delta, false);
            bool sent;
            if (peer.SupportsWalkRoutes)
            {
                var parts = peer.SupportsCompactRoutes
                    ? ReplicaMotionPreview.EncodeCompact(delta, peer.Motion.Snapshot)
                    : ReplicaMotionPreview.EncodeWithRoutes(delta, peer.Motion.Snapshot);
                sent = false;
                if (parts != null)
                {
                    // A partial preview still needs the complete TCP checkpoint.
                    foreach (byte[] part in parts)
                    {
                        sent = _motion.TrySend(connection, part);
                        if (!sent) break;
                    }
                }
            }
            else
            {
                byte[]? payload = ReplicaMotionPreview.Encode(delta, peer.Motion.Snapshot);
                sent = payload != null && _motion.TrySend(connection, payload);
            }
            return peer.Motion.CanSkipDuplicate(delta, sent);
        }
    }

    private bool IsAttacker(string key, string viewer)
    {
        foreach (var (_, battle) in _activeBattles)
            if (StringComparer.OrdinalIgnoreCase.Equals(battle.SettlementKey, key) &&
                StringComparer.OrdinalIgnoreCase.Equals(battle.AttackerPlayerId, viewer)) return true;
        return false;
    }

    private RimSphereConnection? ResolveViewer(string key, string viewer, bool fogged)
    {
        // Fanout takes a copy before compressing. Recheck membership and battle mode
        // together: a retreat during compression must not turn an attacker into an ally.
        lock (_streamChanges)
            return ReplicaRouter.HasViewer(key, viewer) && fogged == IsAttacker(key, viewer) &&
                _sessionsByPlayerId.TryGetValue(viewer, out var session) ? session.Connection : null;
    }

    // Bind the settlement to its owner and world tile.
    private void RegisterColony(ClientSession session, SettlementRegisterPacket reg, IReadOnlyList<LandClaim>? homes = null)
    {
        lock (_streamChanges)
        {
            if (!_sessionsByPlayerId.TryGetValue(session.PlayerId, out var current) || current != session) return;
            bool initialize = reg.WorldSetup != null && !IsWorldInitialized;
            SettlementInfoDto row;
            try
            {
                if (ReservedByOther(session, new(reg.LayerId, reg.TileId)) ||
                    homes?.Any(h => ReservedByOther(session, h.Site)) == true)
                    throw new LandConflictException("有其他玩家正在此地建家，请另选地块。");
                row = Database.UpsertSettlement(session.PlayerId, session.DisplayName, reg, Config.NewColonyProtectionHours, homes);
            }
            catch (LandConflictException ex)
            {
                session.Connection.TryEnqueue(new ServerNoticePacket
                {
                    Code = "LAND_CONFLICT", Message = ex.Message, IsWarning = true
                });
                return;
            }
            if (session.PendingLand is { } pending &&
                (pending.Site == new HomeTile(reg.LayerId, reg.TileId) || homes?.Any(h => h.Site == pending.Site) == true))
                session.PendingLand = null;
            bool worldJustLocked = false;
            WorldParamsDto? lockedWorld = null;
            if (initialize && reg.WorldSetup != null)
            {
                lockedWorld = SanitizeWorldSetup(reg.WorldSetup);
                Config.WorldParams = lockedWorld;
                Config.WorldInitialized = true;
                Config.SaveIfBound();
                worldJustLocked = true;
                Database.WriteAudit("INFO", "WORLD_INIT", session.PlayerId,
                    $"Initialized server world: seed='{lockedWorld.SeedString}', coverage={lockedWorld.PlanetCoverage:P0}, storyteller='{lockedWorld.StorytellerDefName}', difficulty='{lockedWorld.DifficultyDefName}', mapSize={lockedWorld.DefaultMapSize}.");
                _log($"[RimSphere.Server] 世界参数已由首位玩家「{session.DisplayName}」初始化并锁定：{FormatWorldSummary()}");
            }
            bool changed = session.Hosting?.Key != row.SettlementKey;
            bool notifiedAny = false;
            if (changed)
            {
                RetireColony(session);
                if (!string.IsNullOrEmpty(session.ApprovedCoopKey))
                    StopViewing(session.ApprovedCoopKey, session.PlayerId);
                session.PendingCoopKey = string.Empty;
                session.LeaveCoop();
            }
            else if (reg.MapChanged)
            {
                foreach (string id in ReplicaRouter.GetViewers(row.SettlementKey))
                {
                    if (IsAttacker(row.SettlementKey, id)) continue;
                    if (_sessionsByPlayerId.TryGetValue(id, out var viewer) && viewer.Connection.IsConnected)
                    {
                        viewer.Connection.TryEnqueue(new ServerNoticePacket
                        {
                            Code = "HOST_MAP_CHANGED",
                            Message = $"房主已切换至新地图「{row.SettlementName}」，请重新申请加入共管。",
                            IsWarning = false
                        });
                    }
                    StopViewing(row.SettlementKey, id);
                    notifiedAny = true;
                }
            }
            _settlementOwners[row.SettlementKey] = session.PlayerId;
            session.Hosting = new(row.SettlementKey, row.CoopOpen, session.Hosting?.UnderRaid == true);
            if (!session.IsManaging(session.ApprovedCoopKey)) session.ActiveSettlementKey = row.SettlementKey;
            if (session.Saves.DeferDeliveries)
            {
                session.Saves.DeferDeliveries = false;
                ResumeDeliveries(session);
            }
            if (changed || notifiedAny)
            {
                BroadcastPlayerList();
            }
            if (changed)
            {
                // A defender can sign in before the save is ready to stream.
                foreach (var battle in _activeBattles.Values)
                    if (battle.Phase == WarBattlePhase.Active && battle.SettlementKey == row.SettlementKey &&
                        _sessionsByPlayerId.ContainsKey(battle.AttackerPlayerId))
                        StartViewing(row.SettlementKey, battle.AttackerPlayerId);
            }
            BroadcastSettlementList(landChanged: true);
            if (worldJustLocked && lockedWorld != null)
            {
                var lockedFrame = FrameCodec.Encode(new ServerNoticePacket
                {
                    Code = "WORLD_LOCKED",
                    Message = System.Text.Json.JsonSerializer.Serialize(lockedWorld),
                    IsWarning = false
                });
                foreach (var peer in _sessionsByPlayerId.Values)
                    peer.Connection.TryEnqueueEncoded(lockedFrame);
            }
        }
    }

    private void RetireColony(ClientSession host)
    {
        if (host.Hosting is not { } colony) return;
        CloseHomeViewers(host, colony);
        host.Hosting = null;
        host.VisitingAway = false;
        host.ActiveSettlementKey = string.Empty;
    }

    private void CloseHomeViewers(ClientSession host, ClientSession.HostedColony colony)
    {
        foreach (var peer in _sessionsByPlayerId.Values)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(peer.PendingCoopKey, colony.Key)) continue;
            peer.PendingCoopKey = string.Empty;
            peer.Connection.TryEnqueue(new CoopJoinDecisionPacket
            {
                TargetSettlementKey = colony.Key, RequesterPlayerId = peer.PlayerId,
                Approved = false, Reason = "房主已离线或切换殖民地。"
            });
        }
        foreach (string id in ReplicaRouter.GetViewers(colony.Key))
        {
            if (!IsAttacker(colony.Key, id) &&
                _sessionsByPlayerId.TryGetValue(id, out var viewer) &&
                viewer.Connection.IsConnected)
            {
                viewer.Connection.TryEnqueue(new ServerNoticePacket
                {
                    Code = "HOST_LEFT_COLONY",
                    Message = "房主已离开当前殖民地，实时镜像已关闭。",
                    IsWarning = false
                });
            }
            StopViewing(colony.Key, id);
        }
    }

    private void DropSessionViews(ClientSession session)
    {
        session.PendingLand = null;
        if (session.WorldPointerVisible) BroadcastWorldPointer(session, new WorldPointerPacket());
        session.PendingCoopKey = string.Empty;
        session.SilentInspectKeys.Clear();
        session.LeaveCoop();
        if (session.Hosting != null)
        {
            RetireColony(session);
            BroadcastSettlementList();
        }
        foreach (string key in _settlementOwners.Keys)
            StopViewing(key, session.PlayerId);
        HandleDisconnectDuringWarBattle(session.PlayerId);
    }

    private void StartViewing(string key, string viewer)
    {
        if (!TryGetLiveHost(key, out _)) return;
        bool silent = false;
        if (_sessionsByPlayerId.TryGetValue(viewer, out var peer))
        {
            silent = peer.SilentInspectKeys.Contains(key);
            if (peer.IsManaging(key)) peer.Viewport = null;
        }
        int count = ReplicaRouter.Subscribe(key, viewer, out _);
        NotifyHostStreamState(key, count, shouldStream: true, requestSnapshot: true, targetViewerId: viewer,
            isHostileFoggedViewer: !silent && IsAttacker(key, viewer));
    }

    private void StopViewing(string key, string viewer)
    {
        if (_sessionsByPlayerId.TryGetValue(viewer, out var old))
        {
            old.SilentInspectKeys.Remove(key);
            if (old.IsManaging(key)) old.LeaveCoop();
            old.ClearViewport(key);
            if (old.Motion.Matches(key)) old.Motion.Reset();
        }
        if (!ReplicaRouter.HasViewer(key, viewer)) return;
        int count = ReplicaRouter.Unsubscribe(key, viewer, out _);
        // A departure matters even with other viewers remaining: stop sampling this
        // attacker's line of sight and restore the correct friendly-viewer count.
        NotifyHostStreamState(key, count, shouldStream: count > 0, requestSnapshot: false, targetViewerId: viewer);
    }

    private int CountSilentViewers(string settlementKey)
    {
        int silent = 0;
        foreach (string id in ReplicaRouter.GetViewers(settlementKey))
            if (_sessionsByPlayerId.TryGetValue(id, out var s) && s.SilentInspectKeys.Contains(settlementKey))
                silent++;
        return silent;
    }

    private void HandleReplicaSubscribe(ClientSession viewer, ReplicaSubscribePacket sub)
    {
        lock (_streamChanges)
        {
            if (!IsCurrentSession(viewer)) return;
            if (!TryGetLiveHost(sub.TargetSettlementKey, out var host))
            {
                viewer.Connection.TryEnqueue(new ServerNoticePacket
                {
                    Code = "HOST_OFFLINE", Message = "此殖民地当前未载入。", IsWarning = true
                });
                return;
            }
            if (sub.SilentSpectate)
            {
                if (viewer.Role < PlayerRole.Admin)
                {
                    viewer.Connection.TryEnqueue(new ServerNoticePacket
                    {
                        Code = "PERM_DENIED", Message = "只有管理员才能使用隐身巡查模式。", IsWarning = true
                    });
                    return;
                }
                viewer.SilentInspectKeys.Add(sub.TargetSettlementKey);
                Database.WriteAudit("INFO", "ADMIN_INSPECT", viewer.PlayerId,
                    $"Admin '{viewer.DisplayName}' started silent inspection of '{sub.TargetSettlementKey}'.");
                StartViewing(sub.TargetSettlementKey, viewer.PlayerId);
                return;
            }
            viewer.SilentInspectKeys.Remove(sub.TargetSettlementKey);
            // A hostile may rejoin an existing battle, but never open an unfiltered
            // spectator view before an assault or after retreat.
            if (!IsAttacker(sub.TargetSettlementKey, viewer.PlayerId) &&
                Database.GetRelationBetween(viewer.PlayerId, host.PlayerId) == DiplomacyRelation.Hostile)
            {
                viewer.Connection.TryEnqueue(new ServerNoticePacket
                {
                    Code = "PERM_DENIED", Message = "不能观察敌对殖民地。", IsWarning = true
                });
                return;
            }
            StartViewing(sub.TargetSettlementKey, viewer.PlayerId);
        }
    }

    private void HandleReplicaUnsubscribe(ClientSession viewer, ReplicaUnsubscribePacket unsub)
    {
        lock (_streamChanges)
        {
            if (!IsCurrentSession(viewer)) return;
            if (StringComparer.OrdinalIgnoreCase.Equals(viewer.PendingCoopKey, unsub.TargetSettlementKey))
                viewer.PendingCoopKey = string.Empty;
            if (viewer.IsManaging(unsub.TargetSettlementKey))
            {
                RelaySelection(viewer, new CoopSelectionPacket { SettlementKey = unsub.TargetSettlementKey });
                viewer.LeaveCoop();
                BroadcastPlayerList();
                BroadcastSettlementList();
            }
            StopViewing(unsub.TargetSettlementKey, viewer.PlayerId);
        }
    }

    private bool CanReportViewport(ClientSession viewer, string key) =>
        viewer.Mode == PlayMode.PureCoop && (viewer.SupportsWalkRoutes || viewer.SupportsRoomInfo) && viewer.IsManaging(key) &&
        viewer.CoopPermissions.HasFlag(ColonyPermissionFlags.View) &&
        ReplicaRouter.HasViewer(key, viewer.PlayerId) && !IsAttacker(key, viewer.PlayerId);

    private void RelayViewport(ClientSession viewer, ReplicaViewportPacket viewport)
    {
        string key = viewport.SettlementKey;
        if (viewport.Active && (viewport.MinX > viewport.MaxX || viewport.MinZ > viewport.MaxZ)) return;
        lock (_streamChanges)
        {
            if (viewer.Viewport is not { } snap || snap.Next != snap.Total || viewport.SnapshotId != snap.Id ||
                !StringComparer.OrdinalIgnoreCase.Equals(snap.Key, key) ||
                !_sessionsByPlayerId.TryGetValue(viewer.PlayerId, out var current) || current != viewer ||
                !TryGetLiveHost(key, out var owner) || owner == viewer ||
                owner.Connection.ConnectionId != snap.OwnerConnection || !CanReportViewport(viewer, key) ||
                !viewer.ViewportRate.TryConsume()) return;
            viewport.ViewerId = viewer.PlayerId;
            owner.Connection.TryEnqueue(viewport);
        }
    }

    // Route snapshot fragments to the requested viewer.
    private void HandleReplicaSnapshotChunk(ClientSession sender, ReplicaSnapshotChunkPacket chunk)
    {
        // Only the settlement owner is allowed to push snapshots for their settlement.
        if (chunk.ChunkIndex >= chunk.TotalChunks ||
            !TryGetLiveHost(chunk.SettlementKey, out var currentOwner) || currentOwner != sender)
            return;

        if (!string.IsNullOrEmpty(chunk.TargetViewerId))
        {
            string key = chunk.SettlementKey;
            string target = chunk.TargetViewerId;
            bool final = chunk.ChunkIndex + 1 == chunk.TotalChunks;
            ClientSession? viewer;
            ClientSession.ViewSnapshot? pending = null;
            lock (_streamChanges)
            {
                if (!_sessionsByPlayerId.TryGetValue(target, out viewer) ||
                    ResolveViewer(key, target, chunk.IsHostileFoggedViewer) != viewer.Connection) return;
                if (chunk.ChunkIndex == 0) viewer.ClearViewport(key);
                if (!chunk.IsHostileFoggedViewer && chunk.SnapshotId != 0 && CanReportViewport(viewer, key))
                {
                    if (chunk.ChunkIndex == 0)
                        viewer.Viewport = new(key, sender.Connection.ConnectionId, chunk.SnapshotId, chunk.TotalChunks, 0);
                    if (viewer.Viewport is { } snap && snap.Id == chunk.SnapshotId && snap.Total == chunk.TotalChunks &&
                        snap.Next == chunk.ChunkIndex && snap.OwnerConnection == sender.Connection.ConnectionId &&
                        StringComparer.OrdinalIgnoreCase.Equals(snap.Key, key))
                        pending = snap;
                }
                chunk.SupportsViewport &= final && pending != null;
            }
            // Compress outside the shared lock. A resubscribe, disconnect, or battle
            // during compression must never activate the previous snapshot.
            EncodedFrame encoded = FrameCodec.Encode(chunk);
            lock (_streamChanges)
            {
                if (!TryGetLiveHost(key, out var host) || host != sender ||
                    ResolveViewer(key, target, chunk.IsHostileFoggedViewer) != viewer.Connection ||
                    (pending != null && !ReferenceEquals(viewer.Viewport, pending)) ||
                    !viewer.Connection.TryEnqueueEncoded(encoded)) return;
                if (pending != null)
                    viewer.Viewport = final && !chunk.SupportsViewport ? null : pending with { Next = pending.Next + 1 };
                if (final && !chunk.IsHostileFoggedViewer && viewer.SupportsMotion && viewer.IsManaging(key))
                    viewer.Motion.Reset(key, chunk.SnapshotId);
            }
            return;
        }

        if (chunk.IsHostileFoggedViewer) return;
        bool isFinal = chunk.ChunkIndex + 1 == chunk.TotalChunks;
        string bKey = chunk.SettlementKey;
        chunk.SupportsViewport = false;
        EncodedFrame plain = FrameCodec.Encode(chunk);
        EncodedFrame? withViewport = null;
        foreach (string viewerId in ReplicaRouter.GetViewers(bKey))
        {
            ClientSession? viewer;
            ClientSession.ViewSnapshot? pending = null;
            bool sendViewport = false;
            lock (_streamChanges)
            {
                if (!_sessionsByPlayerId.TryGetValue(viewerId, out viewer) ||
                    ResolveViewer(bKey, viewerId, fogged: false) != viewer.Connection)
                    continue;
                if (chunk.ChunkIndex == 0)
                {
                    viewer.ClearViewport(bKey);
                    if (chunk.SnapshotId != 0 && CanReportViewport(viewer, bKey))
                        viewer.Viewport = new(bKey, sender.Connection.ConnectionId, chunk.SnapshotId, chunk.TotalChunks, 0);
                }
                if (viewer.Viewport is { } snap && snap.Id == chunk.SnapshotId && snap.Total == chunk.TotalChunks &&
                    snap.Next == chunk.ChunkIndex && snap.OwnerConnection == sender.Connection.ConnectionId &&
                    StringComparer.OrdinalIgnoreCase.Equals(snap.Key, bKey))
                {
                    pending = snap;
                    sendViewport = isFinal;
                }
            }
            if (sendViewport && withViewport == null)
            {
                chunk.SupportsViewport = true;
                withViewport = FrameCodec.Encode(chunk);
                chunk.SupportsViewport = false;
            }
            EncodedFrame frameToSend = sendViewport ? withViewport!.Value : plain;
            lock (_streamChanges)
            {
                if (!TryGetLiveHost(bKey, out var host) || host != sender ||
                    ResolveViewer(bKey, viewerId, fogged: false) != viewer.Connection ||
                    (pending != null && !ReferenceEquals(viewer.Viewport, pending)) ||
                    !viewer.Connection.TryEnqueueEncoded(frameToSend))
                    continue;
                if (pending != null)
                    viewer.Viewport = pending with { Next = pending.Next + 1 };
                if (isFinal && viewer.SupportsMotion && viewer.IsManaging(bKey))
                    viewer.Motion.Reset(bKey, chunk.SnapshotId);
            }
        }
    }

    private static string CoopCooldownKey(string playerId, string settlementKey) => $"{playerId}\0{settlementKey}";

    private void RecordCoopRejectCooldown(string playerId, string settlementKey)
    {
        int sec = Config.CoopJoinRejectCooldownSeconds;
        if (sec <= 0 || string.IsNullOrEmpty(playerId) || string.IsNullOrEmpty(settlementKey)) return;
        long now = Environment.TickCount64;
        if (_coopRejectCooldownUntil.Count > 256)
        {
            foreach (var stale in _coopRejectCooldownUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToArray())
                _coopRejectCooldownUntil.Remove(stale);
        }
        _coopRejectCooldownUntil[CoopCooldownKey(playerId, settlementKey)] = now + sec * 1000L;
    }

    // Dedicated servers can have an empty required list. A live colony still
    // has a concrete set of gameplay defs that a managing client must share.
    private string? CoopModMismatch(ClientSession host, ClientSession guest)
    {
        if (!Config.EnforceModPolicy) return null;
        if (host.ActiveMods.Count == 0 && guest.ActiveMods.Count != 0)
            return "未收到房主的运行模组清单，请房主重新连接。";
        var report = ModPolicyEvaluator.Evaluate(host.ActiveMods, guest.ActiveMods, Config.ModPolicy,
            guest.Role >= PlayerRole.Admin, guest.PlayerId);
        if (report.IsCompatible) return null;
        static string ShortId(ModDescriptor mod)
        {
            string id = mod.NormalizedId;
            return new string(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_').Take(72).ToArray());
        }
        var parts = new List<string>();
        void Add(string text, IEnumerable<ModDescriptor> mods)
        {
            var ids = mods.Take(3).Select(ShortId).ToArray();
            if (ids.Length != 0) parts.Add(text + string.Join("、", ids));
        }
        Add("缺少 ", report.MissingCoreMods);
        Add("多出 ", report.ExtraCoreMods);
        Add("版本或内容不同 ", report.DifferentMods.Select(pair => pair.Host));
        Add("已禁用 ", report.BlockedMods);
        if (report.DuplicateModIds.Count > 0)
            parts.Add("重复启用 " + string.Join("、", report.DuplicateModIds.Take(3)));
        if (report.OrderDiffs.Count > 0)
            parts.Add($"加载顺序不同（共 {report.OrderDiffs.Count} 处，如 {string.Join("、", report.OrderDiffs.Take(3).Select(d => ShortId(d.Mod)))}）");
        else if (report.CoreOrderMismatch && report.DuplicateModIds.Count == 0)
            parts.Add("加载顺序不同或重复启用");
        return $"与房主的玩法模组不一致（{string.Join("，", parts)}）。请调整并重启游戏后再加入。";
    }

    private int RecheckCoopMods()
    {
        if (!Config.EnforceModPolicy) return 0;
        int ended = 0;
        lock (_streamChanges)
        {
            foreach (var guest in _sessionsByPlayerId.Values)
            {
                string key = guest.ApprovedCoopKey;
                if (!guest.IsManaging(key) || !TryGetLiveHost(key, out var host) ||
                    CoopModMismatch(host, guest) is not { } reason) continue;
                StopViewing(key, guest.PlayerId);
                guest.Connection.TryEnqueue(new ServerNoticePacket { Code = "COOP_KICKED", Message = reason, IsWarning = true });
                ended++;
            }
        }
        if (ended > 0) { BroadcastPlayerList(); BroadcastSettlementList(); }
        return ended;
    }

    // Look up the owner before forwarding the access request.
    private void HandleCoopJoinRequest(ClientSession requester, CoopJoinRequestPacket req)
    {
        lock (_streamChanges)
        {
            if (!IsCurrentSession(requester)) return;
            if (!TryGetLiveHost(req.TargetSettlementKey, out var owner) || owner == requester ||
                owner.Hosting?.Open != true)
            {
                requester.Connection.TryEnqueue(new CoopJoinDecisionPacket
                {
                    TargetSettlementKey = req.TargetSettlementKey,
                    RequesterPlayerId = requester.PlayerId,
                    Approved = false,
                    Reason = "此殖民地当前未载入或未开放共管。"
                });
                return;
            }
            string targetKey = owner.Hosting.Key;
            if (CoopModMismatch(owner, requester) is { } mismatch)
            {
                var decision = new CoopJoinDecisionPacket
                {
                    TargetSettlementKey = targetKey,
                    RequesterPlayerId = requester.PlayerId,
                    Approved = false,
                    Reason = mismatch
                };
                if (req.SupportsModAlignList && owner.ActiveMods.Count > 0)
                {
                    decision.HostRequiredMods = owner.ActiveMods
                        .Where(m => !ModPolicyEvaluator.IsClientOptional(m, Config.ModPolicy))
                        .OrderBy(m => m.LoadOrderIndex)
                        .Take(2048)
                        .ToList();
                    decision.BlockedModIds = Config.ModPolicy.GetEffectiveBlockedModsForPlayer(
                        requester.PlayerId, requester.Role >= PlayerRole.Admin);
                }
                requester.Connection.TryEnqueue(decision);
                return;
            }
            if (requester.IsManaging(targetKey))
            {
                requester.Connection.TryEnqueue(new CoopJoinDecisionPacket
                {
                    TargetSettlementKey = targetKey,
                    RequesterPlayerId = requester.PlayerId,
                    Approved = false,
                    Reason = "你当前已在该殖民地共管中。"
                });
                return;
            }
            if (StringComparer.OrdinalIgnoreCase.Equals(requester.PendingCoopKey, targetKey))
            {
                requester.Connection.TryEnqueue(new CoopJoinDecisionPacket
                {
                    TargetSettlementKey = targetKey,
                    RequesterPlayerId = requester.PlayerId,
                    Approved = false,
                    Reason = "你的共管申请正在等待房主确认，请勿重复发送。"
                });
                return;
            }
            if (Config.CoopJoinRejectCooldownSeconds > 0 &&
                _coopRejectCooldownUntil.TryGetValue(CoopCooldownKey(requester.PlayerId, targetKey), out long untilMs))
            {
                long remainMs = untilMs - Environment.TickCount64;
                if (remainMs > 0)
                {
                    int remainSec = Math.Max(1, (int)Math.Ceiling(remainMs / 1000.0));
                    requester.Connection.TryEnqueue(new CoopJoinDecisionPacket
                    {
                        TargetSettlementKey = targetKey,
                        RequesterPlayerId = requester.PlayerId,
                        Approved = false,
                        Reason = $"共管申请冷却中，请 {remainSec} 秒后再试。"
                    });
                    return;
                }
                _coopRejectCooldownUntil.Remove(CoopCooldownKey(requester.PlayerId, targetKey));
            }
            requester.PendingCoopKey = targetKey;
            req.TargetSettlementKey = targetKey;
            requester.SupportsCompactRoutes = requester.SupportsWalkRoutes && req.SupportsCompactRoutes;
            // This is a connection capability, not an instruction for the owner.
            req.SupportsCompactRoutes = false;
            req.RequesterPlayerId = requester.PlayerId;
            req.RequesterName = requester.DisplayName;
            owner.Connection.TryEnqueue(req);
        }
    }

    // Apply the owner's decision to the pending session.
    private void HandleCoopJoinDecision(ClientSession host, CoopJoinDecisionPacket dec)
    {
        lock (_streamChanges)
        {
            if (!TryGetLiveHost(dec.TargetSettlementKey, out var current) || current != host ||
                !_sessionsByPlayerId.TryGetValue(dec.RequesterPlayerId, out var requester) || requester == host ||
                !requester.Connection.IsConnected ||
                !StringComparer.OrdinalIgnoreCase.Equals(requester.PendingCoopKey, dec.TargetSettlementKey)) return;
            requester.PendingCoopKey = string.Empty;
            bool hostRejected = !dec.Approved;
            if (dec.Approved && requester.Hosting is { } home &&
                _activeBattles.Values.Any(b => b.SettlementKey == home.Key))
            {
                dec.Approved = false;
                dec.Reason = "你的基地正在遭受玩家进攻，请先完成防守。";
            }
            if (dec.Approved && CoopModMismatch(host, requester) is { } mismatch)
            {
                dec.Approved = false;
                dec.Reason = mismatch;
            }
            if (dec.Approved && current.Hosting?.Open != true)
            {
                dec.Approved = false;
                dec.Reason = "此殖民地已切换或停止接受共管。";
            }
            if (dec.Approved && (IsAttacker(dec.TargetSettlementKey, requester.PlayerId) ||
                Database.GetRelationBetween(requester.PlayerId, host.PlayerId) == DiplomacyRelation.Hostile))
            {
                dec.Approved = false;
                dec.Reason = "敌对期间无法加入共管。";
            }
            dec.TargetSettlementKey = host.Hosting!.Key;
            dec.RequesterPlayerId = requester.PlayerId;
            if (dec.Approved)
                _coopRejectCooldownUntil.Remove(CoopCooldownKey(requester.PlayerId, dec.TargetSettlementKey));
            else if (hostRejected)
                RecordCoopRejectCooldown(requester.PlayerId, dec.TargetSettlementKey);
            // Legacy approvals omit a grant. Developer access always requires
            // a second, targeted grant after membership is established.
            dec.GrantedPermissions = !dec.Approved ? ColonyPermissionFlags.None :
                dec.GrantedPermissions == ColonyPermissionFlags.None ? ColonyPermissionFlags.DefaultCoopMember :
                NormalizeGrant(dec.GrantedPermissions, allowDeveloper: false);
            requester.Connection.TryEnqueue(dec);
            if (dec.Approved)
            {
                if (!string.IsNullOrEmpty(requester.ApprovedCoopKey) && !requester.IsManaging(dec.TargetSettlementKey))
                    StopViewing(requester.ApprovedCoopKey, requester.PlayerId);
                if (requester.Hosting is { } registeredHome)
                {
                    CloseHomeViewers(requester, registeredHome);
                    requester.VisitingAway = true;
                    BroadcastSettlementList();
                }
                requester.ActiveSettlementKey = dec.TargetSettlementKey;
                requester.ApprovedCoopKey = dec.TargetSettlementKey;
                requester.CoopPermissions = dec.GrantedPermissions;
                StartViewing(dec.TargetSettlementKey, requester.PlayerId);
                host.Connection.TryEnqueue(MemberGrant(requester));
            }
        }
        if (dec.Approved) BroadcastPlayerList();
    }

    private void HandlePermissionUpdate(ClientSession host, PermissionUpdatePacket upd)
    {
        bool revoked = false;
        lock (_streamChanges)
        {
            if (!TryGetLiveHost(upd.SettlementKey, out var current) || current != host ||
                string.IsNullOrWhiteSpace(upd.TargetPlayerId) || upd.TargetPlayerId == "*" ||
                !_sessionsByPlayerId.TryGetValue(upd.TargetPlayerId, out var target) || target == host ||
                !IsCurrentMember(target, upd.SettlementKey)) return;

            if (upd.RevokeMembership)
            {
                string settlementKey = current.Hosting!.Key;
                StopViewing(settlementKey, target.PlayerId);
                RecordCoopRejectCooldown(target.PlayerId, settlementKey);
                target.Connection.TryEnqueue(new ServerNoticePacket
                {
                    Code = "COOP_KICKED",
                    Message = "房主已将你移出当前共管殖民地。",
                    IsWarning = true
                });
                revoked = true;
            }
            else
            {
                target.CoopPermissions = NormalizeGrant(upd.Permissions, CanUseDeveloperTools(target));
                var effective = MemberGrant(target);
                target.Connection.TryEnqueue(effective);
                host.Connection.TryEnqueue(effective);
            }
        }
        if (revoked) { BroadcastPlayerList(); BroadcastSettlementList(); }
    }

    private bool CanUseDeveloperTools(ClientSession peer) => !Config.BlockDevMode || peer.Role >= PlayerRole.Admin;

    public void BroadcastDeveloperPolicy()
    {
        BroadcastSystemNotice("DEVMODE_POLICY", Config.BlockDevMode ? "1" : "0", isWarning: false);
        lock (_streamChanges)
            foreach (var peer in _sessionsByPlayerId.Values) RecheckDeveloperGrant(peer);
    }

    public void BroadcastPvpPolicy()
    {
        BroadcastSystemNotice("PVP_POLICY", Config.AllowPvpWar ? "1" : "0", isWarning: false);
    }

    private void RecheckDeveloperGrant(ClientSession peer)
    {
        if (CanUseDeveloperTools(peer) || !peer.CoopPermissions.HasFlag(ColonyPermissionFlags.DeveloperTools)) return;
        peer.CoopPermissions &= ~ColonyPermissionFlags.DeveloperTools;
        var change = MemberGrant(peer);
        peer.Connection.TryEnqueue(change);
        if (TryGetLiveHost(change.SettlementKey, out var owner)) owner.Connection.TryEnqueue(change);
    }

    private static ColonyPermissionFlags NormalizeGrant(ColonyPermissionFlags requested, bool allowDeveloper)
    {
        var allowed = ColonyPermissionFlags.AllGrantableWithoutDev;
        if (allowDeveloper) allowed |= ColonyPermissionFlags.DeveloperTools;
        return (requested & allowed) | ColonyPermissionFlags.View;
    }

    private static PermissionUpdatePacket MemberGrant(ClientSession member) => new()
    {
        SettlementKey = member.ApprovedCoopKey,
        TargetPlayerId = member.PlayerId,
        Permissions = member.CoopPermissions
    };

    private bool IsCurrentSession(ClientSession peer) => peer.Connection.IsConnected &&
        _sessionsByPlayerId.TryGetValue(peer.PlayerId, out var current) && current == peer;

    private bool IsCurrentMember(ClientSession peer, string key) =>
        IsCurrentSession(peer) && peer.IsManaging(key) && peer.CoopPermissions.HasFlag(ColonyPermissionFlags.View) &&
        ReplicaRouter.HasViewer(key, peer.PlayerId) && !IsAttacker(key, peer.PlayerId);

    private void RelayTravel(ClientSession sender, TravelStatePacket packet)
    {
        lock (_streamChanges)
        {
            if (!IsCurrentSession(sender) || !sender.SupportsRoomInfo || !sender.TravelRate.TryConsume()) return;
            if (packet.Subscribe && packet.SettlementKey.Length == 0)
            {
                sender.TravelReady = true;
                return;
            }
            string key = packet.SettlementKey;
            if (!sender.TravelReady || !TryGetLiveHost(key, out var host) || !host.TravelReady) return;
            if (packet.Subscribe)
            {
                if (sender != host && IsCurrentMember(sender, key)) host.Connection.TryEnqueue(packet);
                return;
            }
            if (host != sender) return;
            foreach (string id in ReplicaRouter.GetViewers(key))
                if (_sessionsByPlayerId.TryGetValue(id, out var viewer) && viewer != host &&
                    viewer.TravelReady && IsCurrentMember(viewer, key))
                    viewer.Connection.TryEnqueue(packet);
        }
    }

    private void HandleRemoteCommand(ClientSession sender, RemoteCommandPacket cmd)
    {
        lock (_streamChanges)
        {
            if (IsCurrentSession(sender)) RelayCommand(sender, cmd);
        }
    }

    // Check the viewer's permissions before forwarding input.
    private void RelayCommand(ClientSession sender, RemoteCommandPacket cmd)
    {
        if (!TryGetLiveHost(cmd.SettlementKey, out var host))
        {
            sender.Connection.TryEnqueue(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = sender.PlayerId,
                Success = false,
                Message = "Target colony host is offline."
            });
            return;
        }

        // Server authoritatively stamps caller identity (anti-spoofing) and checks baseline permissions.
        cmd.SenderPlayerId = sender.PlayerId;
        cmd.SenderName = sender.DisplayName;

        ColonyPermissionFlags perms = GetEffectivePermissions(cmd.SettlementKey, sender.PlayerId);
        bool member = IsCurrentMember(sender, cmd.SettlementKey);
        cmd.MayControlHostPawns = member && perms.HasFlag(ColonyPermissionFlags.ControlHostPawns);
        // Never trust a previous menu reply, an ID or flags attached by the
        // client. Recheck both query and invocation against this live session.
        bool pawnOrder = cmd.Kind is RemoteCommandKind.DraftToggle or RemoteCommandKind.FireAtWillToggle
            or RemoteCommandKind.GotoCell or RemoteCommandKind.FloatMenuQuery or RemoteCommandKind.FloatMenuInvoke
            or RemoteCommandKind.QueryGizmos or RemoteCommandKind.TriggerGizmo;
        bool gravshipRequest = cmd.Kind == RemoteCommandKind.FloatMenuInvoke &&
            cmd.DefName == "GravshipLaunchRequest" &&
            member && perms.CanRequestGravshipLaunch() &&
            cmd.ClickedThingIds.Count == 1 && cmd.ClickedThingIds[0] > 0 &&
            cmd.PawnIds.Count == 1 && !string.IsNullOrEmpty(cmd.Label);
        bool authorized = gravshipRequest || (pawnOrder
            ? cmd.PawnIds.Count > 0 && (cmd.MayControlHostPawns ||
              (perms.HasFlag(ColonyPermissionFlags.ControlOwnGuests) &&
               (!member || Database.HasActivePawnsAtSettlement(sender.PlayerId, cmd.SettlementKey))))
            : member && HasPermissionForCommand(perms, cmd));
        if (host == sender || !authorized || (cmd.IsDeveloperAction && !sender.DeveloperRate.TryConsume()) ||
            (cmd.Kind == RemoteCommandKind.ModAction && !sender.ModActionRate.TryConsume()) ||
            (cmd.Kind == RemoteCommandKind.EditTravel &&
                (!sender.TravelReady || !host.TravelReady || !TravelStatePacket.ValidOrder(cmd))) ||
            (cmd.Kind is RemoteCommandKind.QueryComponents or RemoteCommandKind.EditComponent &&
                (cmd.ClickedThingIds.Count != 1 || cmd.ClickedThingIds[0] <= 0 || cmd.PawnIds.Count != 0 ||
                 cmd.DefName.Length is 0 or > 256 || cmd.Label.Length > 512)) ||
            (cmd.Kind == RemoteCommandKind.EditTurret && (cmd.ClickedThingIds.Count is < 1 or > 2 ||
                cmd.ClickedThingIds[0] <= 0 || cmd.PawnIds.Count > 0)) ||
            (cmd.Kind == RemoteCommandKind.EditPawn && (cmd.PawnEdit == null || cmd.PawnIds.Count != 1)) ||
            (cmd.Kind == RemoteCommandKind.EditBill && cmd.BillEdit == null) ||
            (cmd.Kind == RemoteCommandKind.EditQuest && (cmd.ClickedThingIds.Count != 1 || cmd.ClickedThingIds[0] <= 0 ||
                cmd.PawnIds.Count > 1 || cmd.IntValue is < -1 or > 16 ||
                cmd.Label is not ("accept" or "dismiss" or "undismiss" or "delete"))) ||
            (cmd.Kind == RemoteCommandKind.ToggleForbid && cmd.ClickedThingIds.Count is < 1 or > 2048))
        {
            sender.Connection.TryEnqueue(new RemoteReplyPacket
            {
                RequestId = cmd.RequestId,
                SettlementKey = cmd.SettlementKey,
                TargetPlayerId = sender.PlayerId,
                Success = false,
                Message = cmd.IsDeveloperAction ? "操作未获批准，请检查房主的开发者授权、服务器策略或操作频率。"
                    : $"Permission denied by colony owner ({cmd.Kind})."
            });
            return;
        }

        if (cmd.IsDeveloperAction)
            Database.WriteAudit("INFO", "DEV_ORDER", sender.PlayerId, $"{cmd.Kind} -> {cmd.SettlementKey}");
        host.Connection.TryEnqueue(cmd);
    }

    public ColonyPermissionFlags GetEffectivePermissions(string settlementKey, string playerId)
    {
        lock (_streamChanges)
        {
            if (!TryGetLiveHost(settlementKey, out var host) ||
                !_sessionsByPlayerId.TryGetValue(playerId, out var peer) || !peer.Connection.IsConnected)
                return ColonyPermissionFlags.None;
            if (host == peer) return ColonyPermissionFlags.DefaultCoopMember;
            if (IsAttacker(settlementKey, playerId)) return ColonyPermissionFlags.DefaultAllyVisitor;
            if (IsCurrentMember(peer, settlementKey))
                return NormalizeGrant(peer.CoopPermissions, CanUseDeveloperTools(peer));

            // A visitor may order their own dispatched pawns only. A member's
            // explicit read-only grant is never widened by this fallback.
            return Database.HasActivePawnsAtSettlement(playerId, settlementKey)
                ? ColonyPermissionFlags.DefaultAllyVisitor : ColonyPermissionFlags.None;
        }
    }

    // Validate both parties before changing diplomatic relations.
    private void HandleDiplomacyAction(ClientSession session, DiplomacyActionPacket dip)
    {
        if (session.Mode == PlayMode.PureCoop && dip.Action != DiplomacyActionKind.DeclareWar)
        {
            session.Connection.TryEnqueue(new ServerNoticePacket
            {
                Code = "DIPLOMACY_ERR",
                Message = "纯共管玩家无独立殖民地，无法进行跨殖民地外交。",
                IsWarning = true
            });
            return;
        }
        if (dip.Action != DiplomacyActionKind.DeclareWar &&
            dip.Action != DiplomacyActionKind.SetHostile &&
            !string.IsNullOrEmpty(session.ApprovedCoopKey) &&
            _settlementOwners.TryGetValue(session.ApprovedCoopKey, out var coopOwner) &&
            StringComparer.OrdinalIgnoreCase.Equals(coopOwner, dip.TargetPlayerId))
        {
            session.Connection.TryEnqueue(new ServerNoticePacket
            {
                Code = "DIPLOMACY_ERR",
                Message = "正在共管对方殖民地，请先退出共管后再进行外交操作。",
                IsWarning = true
            });
            return;
        }

        if (dip.Action is DiplomacyActionKind.SetHostile or DiplomacyActionKind.SetPeace)
        {
            session.Connection.TryEnqueue(new ServerNoticePacket
            {
                Code = "DIPLOMACY_ERR",
                Message = "敌对/和平模式由服务器全局统一控制，请由管理员在服务器设置或使用 /pvp on|off 切换。",
                IsWarning = true
            });
            return;
        }

        var outcome = Database.ApplyDiplomacyAction(
            session.PlayerId,
            dip.TargetPlayerId,
            dip.Action,
            Config.WarPrepMinutes,
            Config.PostWarTruceHours);

        session.Connection.TryEnqueue(new ServerNoticePacket
        {
            Code = outcome.Success ? "DIPLOMACY_OK" : "DIPLOMACY_ERR",
            Message = outcome.Message,
            IsWarning = !outcome.Success
        });

        if (outcome.Success)
        {
            if (Database.GetRelationBetween(session.PlayerId, dip.TargetPlayerId) == DiplomacyRelation.Hostile)
            {
                lock (_streamChanges)
                {
                    // A former spectator or co-manager cannot retain an unrestricted
                    // subscription by declaring war while the colony is already open.
                    bool membershipChanged = false;
                    foreach (var (key, owner) in _settlementOwners)
                    {
                        string? visitor = StringComparer.OrdinalIgnoreCase.Equals(owner, session.PlayerId) ? dip.TargetPlayerId :
                            StringComparer.OrdinalIgnoreCase.Equals(owner, dip.TargetPlayerId) ? session.PlayerId : null;
                        if (visitor == null || IsAttacker(key, visitor)) continue;
                        if (_sessionsByPlayerId.TryGetValue(visitor, out var peer) && peer.IsManaging(key))
                            membershipChanged = true;
                        StopViewing(key, visitor);
                    }
                    if (membershipChanged) { BroadcastPlayerList(); BroadcastSettlementList(); }
                }
            }
            EncodedFrame frame = FrameCodec.Encode(new DiplomacyStatePacket { Pairs = Database.GetAllDiplomacyPairs() });
            foreach (var peer in _sessionsByPlayerId.Values)
                peer.Connection.TryEnqueueEncoded(frame);
        }
    }

    private void HandleExchangePost(ClientSession session, ExchangePostPacket post)
    {
        if (session.Mode == PlayMode.PureCoop)
        {
            session.Connection.TryEnqueue(Database.DenyExchange(session.PlayerId, post, "请从自己的殖民地挂单。"));
            return;
        }
        var (ok, offerId, msg) = Database.TryPostExchangeOffer(
            session.PlayerId, session.DisplayName, post, Config.MaxOpenOffersPerPlayer, Config.MaxTransferMarketValue);

        session.Connection.TryEnqueue(new ExchangeActionResultPacket
        {
            ClientNonce = post.ClientNonce,
            Success = ok,
            OfferId = offerId,
            Message = msg
        });

        if (ok) BroadcastExchangeList();
    }

    private void HandleExchangeBuy(ClientSession session, ExchangeBuyPacket buy)
    {
        if (session.Mode == PlayMode.PureCoop)
        {
            session.Connection.TryEnqueue(Database.DenyExchange(session.PlayerId, buy, "请从自己的殖民地购买。"));
            return;
        }
        ExchangeBuyOutcome outcome = Database.TryBuyExchangeOffer(session.PlayerId, session.DisplayName,
            buy.OfferId, buy.ClientNonce, buy.PriceSilver);

        session.Connection.TryEnqueue(new ExchangeActionResultPacket
        {
            ClientNonce = buy.ClientNonce,
            Success = outcome.Success,
            OfferId = buy.OfferId,
            Message = outcome.Message,
            RefundSilver = outcome.RefundSilver
        });

        if (outcome.Success)
        {
            if (outcome.BuyerDelivery != null)
                DeliverRecord(session.PlayerId, outcome.BuyerDelivery);
            RefreshHistory(session.PlayerId, outcome.SellerPlayerId);
            BroadcastExchangeList();
        }
    }

    private void HandleExchangeCancel(ClientSession session, ExchangeCancelPacket cancel)
    {
        var (ok, msg, retDelivery) = Database.TryCancelExchangeOffer(session.PlayerId, cancel.OfferId);
        session.Connection.TryEnqueue(new ExchangeActionResultPacket
        {
            Success = ok,
            OfferId = cancel.OfferId,
            Message = msg
        });

        if (ok)
        {
            if (retDelivery != null) DeliverRecord(session.PlayerId, retDelivery);
            RefreshHistory(session.PlayerId);
            BroadcastExchangeList();
        }
    }

    private void HandlePawnReturnRequest(ClientSession caller, PawnReturnRequestPacket req)
    {
        if (!IsCurrentSession(caller)) return;
        void Deny(string message, string code = "RECALL_ERR") => caller.Connection.TryEnqueue(
            new ServerNoticePacket { Code = code, Message = message, IsWarning = true });

        // A disconnected settlement still has an owner in the persistent land registry.
        var hostPlayerId = Database.RecallHost(req.SettlementKey);
        if (hostPlayerId == null || caller.Mode != PlayMode.Independent || caller.PlayerId == hostPlayerId)
        {
            Deny("无法确认召回目标的殖民地归属。");
            return;
        }

        bool online = _sessionsByPlayerId.TryGetValue(hostPlayerId, out var host) && IsCurrentSession(host);
        var (hosted, released) = Database.AuthorizeReturn(caller.PlayerId, hostPlayerId, req, !online);
        if (released.Count > 0)
        {
            caller.Connection.TryEnqueue(new PawnReturnRequestPacket
            {
                OwnerPlayerId = caller.PlayerId, SettlementKey = req.SettlementKey,
                IsEmergencyOfflineRecall = true, PawnUids = released
            });
            caller.Connection.TryEnqueue(new ServerNoticePacket
            {
                Code = "EMERGENCY_RECALL_OK",
                Message = $"已批准紧急召回 {released.Count} 人，对方上线后将清理原有副本。"
            });
        }
        if (hosted.Count == 0)
        {
            if (released.Count == 0) Deny("该据点没有可召回的人物。仍在托管或返程中的人物请等待签收。");
            return;
        }
        if (!online)
        {
            Deny("对方已离线，请等待其上线或使用紧急召回。", "HOST_OFFLINE_RECALL");
            return;
        }
        if (host?.Mode != PlayMode.Independent || host.Hosting?.Key != req.SettlementKey ||
            host.Saves.DeferDeliveries || (Config.StrictSaves && !host.Saves.Ready))
        {
            Deny("对方在线，但尚未载入受派遣的殖民地，请稍后再试。");
            return;
        }
        host.Connection.TryEnqueue(new PawnReturnRequestPacket
        {
            OwnerPlayerId = caller.PlayerId, SettlementKey = req.SettlementKey,
            IsEmergencyOfflineRecall = false, PawnUids = hosted
        });
    }

    private void HandleSupportControl(ClientSession caller, SupportControlPacket pkt)
    {
        if (string.IsNullOrWhiteSpace(pkt.TargetSettlementKey))
            return;

        if (!TryGetLiveHost(pkt.TargetSettlementKey, out var host) || host == caller)
            return;

        if (Database.GetRelationBetween(caller.PlayerId, host.PlayerId) == DiplomacyRelation.Hostile)
            return;

        pkt.OwnerPlayerId = caller.PlayerId;
        host.Connection.TryEnqueue(pkt);
    }

    private void DeliverRecord(string targetPlayerId, PendingDeliveryRecord rec, bool resume = false)
    {
        if (!_sessionsByPlayerId.TryGetValue(targetPlayerId, out var recipient) ||
            recipient.Mode == PlayMode.PureCoop ||
            (Config.StrictSaves && !recipient.Saves.Ready) || recipient.Saves.DeferDeliveries) return;

        if (!Database.BeginDelivery(rec.TransferId, targetPlayerId, resume)) return;
        recipient.Connection.TryEnqueue(new TransferDeliverPacket
        {
            TransferId = rec.TransferId,
            Kind = rec.Kind,
            FromPlayerId = rec.FromPlayerId,
            FromPlayerName = rec.FromPlayerName,
            Summary = rec.Summary,
            PawnUids = rec.PawnUids,
            PayloadBlob = rec.PayloadBlob,
            TargetSettlementKey = rec.TargetSettlementKey,
            HostCanControl = rec.HostCanControl
        });
    }

    private void BroadcastExchangeList()
    {
        foreach (var peer in _sessionsByPlayerId.Values)
            peer.Connection.TryEnqueue(new ExchangeListPacket { Offers = Database.GetOpenExchangeOffers(peer.PlayerId) });
    }

    private void RefreshHistory(params string[] players)
    {
        foreach (string player in players.Distinct(StringComparer.OrdinalIgnoreCase))
            if (_sessionsByPlayerId.TryGetValue(player, out var peer))
                peer.Connection.TryEnqueue(Database.GetLogisticsHistory(peer.PlayerId));
    }

    private void HandleTransferAck(ClientSession receiver, TransferAckPacket ack)
    {
        if (!IsCurrentSession(receiver) || receiver.Mode == PlayMode.PureCoop) return;
        var decision = Database.ResolveDelivery(ack.TransferId, receiver.PlayerId, ack.Accepted, requireDispatched: true);
        if (decision != null) PublishDeliveryDecision(decision);
    }

    internal bool TryAbortUndispatched(string transferId)
    {
        var decision = Database.AbortUndispatched(transferId, "Aborted via admin command");
        if (decision == null) return false;
        PublishDeliveryDecision(decision);
        return true;
    }

    private void PublishDeliveryDecision(ServerDatabase.DeliveryAck decision)
    {
        if (decision.Result != null && _sessionsByPlayerId.TryGetValue(decision.Sender, out var sender))
            sender.Connection.TryEnqueue(decision.Result);
        foreach (var (target, next) in decision.FollowUps)
            DeliverRecord(target, next);
        RefreshHistory(decision.Receiver, decision.Sender);
    }

    private static bool HasPermissionForCommand(ColonyPermissionFlags perms, RemoteCommandPacket cmd) => cmd.Kind switch
    {
        RemoteCommandKind.ModAction => ModSync.Valid(cmd) && ModSync.Allowed(perms, (ModTarget)cmd.Rotation),
        RemoteCommandKind.DeveloperSpawn or RemoteCommandKind.DeveloperNeed or RemoteCommandKind.DeveloperBuild or
            RemoteCommandKind.GodHandMove => perms.HasFlag(ColonyPermissionFlags.DeveloperTools) && cmd.ValidDeveloperAction(),
        RemoteCommandKind.RefreshColonyPanels when TradePanel.IsRequest(cmd) && cmd.Label != "view" =>
            perms.HasFlag(ColonyPermissionFlags.View) && TradePanel.CanEdit(perms),
        RemoteCommandKind.RefreshColonyPanels or RemoteCommandKind.QueryComponents => perms.HasFlag(ColonyPermissionFlags.View),
        RemoteCommandKind.EditZone when cmd.ZoneEdit is { RequiresPawnControl: true } area
            => perms.CanControlHostPawns() && cmd.PawnIds.Count == 1 &&
               area.PawnId > 0 && area.PawnId == cmd.PawnIds[0],
        RemoteCommandKind.EditZone when cmd.ZoneEdit is { } zone
            => cmd.PawnIds.Count == 0 && Enum.IsDefined(zone.Action) &&
               (zone.RequiresPlanning ? perms.CanPlanZones() : perms.CanManageZonesAndStorage()),
        RemoteCommandKind.EditBed when cmd.Label is "Assign" or "Release"
            => cmd.PawnIds.Count == 1 && perms.CanManageZonesAndStorage() && perms.CanControlHostPawns(),
        RemoteCommandKind.EditBed => cmd.PawnIds.Count == 0 && perms.CanManageZonesAndStorage(),
        RemoteCommandKind.EditGrower => perms.CanManageZonesAndStorage(),
        RemoteCommandKind.EditBill or RemoteCommandKind.ToggleForbid => perms.CanManageBillsAndForbid(),
        RemoteCommandKind.SetWorkPriority => perms.CanManageWorkSchedule(),
        RemoteCommandKind.EditPawn => perms.CanControlHostPawns(),
        RemoteCommandKind.EditTravel => cmd.Label switch
        {
            "Move" or "Stop" => perms.CanControlHostPawns(),
            "Board" or "Unload" or "RefuelFromCargo" or "LaunchFromMap" or "LaunchFromCaravan"
                => perms.CanUseShuttle() && (string.IsNullOrEmpty(cmd.StuffDefName) || perms.CanShuttleAttackOrVisit()),
            _ => false
        },
        RemoteCommandKind.EditTurret when cmd.Label == "reload"
            => perms.CanManageTurretsAndComponents() && perms.CanControlHostPawns(),
        RemoteCommandKind.EditTurret or RemoteCommandKind.EditComponent
            => perms.CanManageTurretsAndComponents(),
        RemoteCommandKind.SetResearchProject => perms.CanManageResearch(),
        RemoteCommandKind.DesignateBuild or RemoteCommandKind.DesignateOrder => perms.CanBuildAndPlan(),
        RemoteCommandKind.EditQuest => cmd.Label switch
        {
            "accept" => perms.CanAcceptQuests(),
            "dismiss" or "undismiss" or "delete" => perms.CanCancelQuests(),
            _ => false
        },
        _ => false
    };

    private void NotifyHostStreamState(string settlementKey, int viewerCount, bool shouldStream, bool requestSnapshot, string targetViewerId, bool isHostileFoggedViewer = false)
    {
        if (TryGetLiveHost(settlementKey, out var host))
        {
            host.Connection.TryEnqueue(new ReplicaStreamStatePacket
            {
                SettlementKey = settlementKey,
                ViewerCount = viewerCount,
                ShouldStream = shouldStream,
                RequestSnapshot = requestSnapshot,
                TargetViewerId = targetViewerId,
                IsHostileFoggedViewer = isHostileFoggedViewer,
                PositionMode = shouldStream && viewerCount > 0
                    ? PositionModeFor(host, settlementKey) : ReplicaPositionMode.Coordinates,
                SilentViewerCount = shouldStream && viewerCount > 0
                    ? CountSilentViewers(settlementKey) : 0
            });
        }
    }

    private ReplicaPositionMode PositionModeFor(ClientSession host, string key)
    {
        // One shared stream. Keep sending actual positions for a viewer who
        // opted out, but include path hints if another viewer still uses them.
        bool routes = false, coordinates = false;
        foreach (var id in ReplicaRouter.GetViewers(key))
        {
            if (!_sessionsByPlayerId.TryGetValue(id, out var viewer) ||
                !viewer.IsManaging(key) || IsAttacker(key, id)) return ReplicaPositionMode.Coordinates;
            if (viewer.SupportsWalkRoutes) routes = true;
            else if (host.SupportsRoomInfo && viewer.SupportsRoomInfo && viewer.Mode == PlayMode.PureCoop)
                coordinates = true;
            else return ReplicaPositionMode.Coordinates;
        }
        if (!routes) return coordinates ? ReplicaPositionMode.ViewportCoordinates : ReplicaPositionMode.Coordinates;
        return coordinates ? ReplicaPositionMode.FullRateWithRoutes : ReplicaPositionMode.AdaptiveRoutes;
    }

    // Battle arbitration and disconnect handling

    // Check the defending colony and active battle state.
    private void HandleWarAttackRequest(ClientSession attacker, WarAttackRequestPacket req)
    {
        if (!Config.AllowPvpWar)
        {
            SendWarRejected(attacker, req.ClientNonce, "当前服务器处于和平模式，禁止玩家间进攻。");
            return;
        }

        // 1. Validate settlement exists & defender is ONLINE (hard offline anti-grief guard).
        if (!_settlementOwners.TryGetValue(req.TargetSettlementKey, out string? defenderId) ||
            string.Equals(defenderId, attacker.PlayerId, StringComparison.OrdinalIgnoreCase))
        {
            SendWarRejected(attacker, req.ClientNonce, "Invalid target settlement.");
            return;
        }

        if (!TryGetLiveHost(req.TargetSettlementKey, out var defender) || defender.Hosting is not { } home)
        {
            SendWarRejected(attacker, req.ClientNonce, "Target defender is offline (offline anti-grief protection active).");
            return;
        }
        // Routing accepts case variants. Protection, escrow, and the defense lock
        // must all use the same key that the defender registered.
        req.TargetSettlementKey = home.Key;

        // 2. Global PvP mode is the sole hostility gate; block co-managing or friendly support abuse.
        if (attacker.IsManaging(req.TargetSettlementKey))
        {
            SendWarRejected(attacker, req.ClientNonce, "正在共管对方殖民地，请先退出共管后再发起进攻。");
            return;
        }

        if (Database.HasFriendlySupportPawnsAtSettlement(attacker.PlayerId, req.TargetSettlementKey))
        {
            SendWarRejected(attacker, req.ClientNonce, "你仍有支援小人在对方基地，请先召回后再发起进攻。");
            return;
        }

        // 3. Validate defender settlement is not under new-colony or post-battle protection.
        if (Database.IsSettlementProtected(req.TargetSettlementKey, out _))
        {
            SendWarRejected(attacker, req.ClientNonce, "目标殖民地处于新手/战后保护期内（管理员可在服务器设置中将保护时间设为 0）。");
            return;
        }

        if (_activeBattles.Values.Any(b => b.SettlementKey.Equals(req.TargetSettlementKey, StringComparison.OrdinalIgnoreCase)))
        {
            SendWarRejected(attacker, req.ClientNonce, "Target colony is already engaged in an active battle.");
            return;
        }

        // 4. Lock attacking pawns in Escrow (anti-dupe).
        var escrow = Database.TryPrepareTransfer(attacker.PlayerId, attacker.DisplayName, new TransferPreparePacket
        {
            ClientNonce = req.ClientNonce,
            Kind = TransferKind.WarAttackPawns,
            TargetPlayerId = defenderId,
            TargetSettlementKey = req.TargetSettlementKey,
            PawnUids = req.PawnUids,
            DeclaredMarketValue = req.DeclaredMarketValue,
            Summary = req.Summary,
            PayloadBlob = req.PayloadBlob
        }, Config.MaxTransferMarketValue);

        attacker.Connection.TryEnqueue(new TransferResultPacket
        {
            ClientNonce = req.ClientNonce,
            TransferId = escrow.TransferId,
            State = escrow.State,
            Reason = escrow.Reason
        });

        if (!escrow.Ok || !Database.BeginDelivery(escrow.TransferId, defenderId)) return;

        // 5. Launch authoritative WarBattleSession + Fog-of-War Clipped stream!
        string battleId = "war_" + Guid.NewGuid().ToString("N")[..10];
        var battle = new ActiveWarBattle
        {
            BattleId = battleId,
            AttackerPlayerId = attacker.PlayerId,
            AttackerName = attacker.DisplayName,
            DefenderPlayerId = defenderId,
            DefenderName = defender.DisplayName,
            SettlementKey = req.TargetSettlementKey,
            AttackingPawnUids = req.PawnUids.ToList()
        };
        var delivery = FrameCodec.Encode(new TransferDeliverPacket
        {
            TransferId = escrow.TransferId,
            Kind = TransferKind.WarAttackPawns,
            TargetSettlementKey = req.TargetSettlementKey,
            FromPlayerId = attacker.PlayerId,
            FromPlayerName = attacker.DisplayName,
            Summary = req.Summary,
            PawnUids = req.PawnUids,
            PayloadBlob = req.PayloadBlob
        });

        // Subscribe attacker to defender's settlement in HOSTILE FOGGED mode!
        lock (_streamChanges)
        {
            _activeBattles[battleId] = battle;
            defender.Connection.TryEnqueueEncoded(delivery);
            if (attacker.IsManaging(req.TargetSettlementKey)) attacker.LeaveCoop();
            if (ReplicaRouter.HasViewer(req.TargetSettlementKey, attacker.PlayerId))
                StopViewing(req.TargetSettlementKey, attacker.PlayerId);
            StartViewing(req.TargetSettlementKey, attacker.PlayerId);
        }

        BroadcastBattleStatus(battle, $"战争打响：{attacker.DisplayName} 正在进攻 {defender.DisplayName}！");
        Database.WriteAudit("INFO", "WAR_BATTLE_START", attacker.PlayerId, $"Battle {battleId} started against {defenderId} on {req.TargetSettlementKey}.");
    }

    private void SendWarRejected(ClientSession attacker, string nonce, string reason)
    {
        attacker.Connection.TryEnqueue(new TransferResultPacket
        {
            ClientNonce = nonce,
            TransferId = string.Empty,
            State = TransferState.Rejected,
            Reason = reason
        });
        attacker.Connection.TryEnqueue(new ServerNoticePacket { Code = "WAR_DENIED", Message = reason, IsWarning = true });
    }

    private void HandleWarRetreatRequest(ClientSession caller, WarRetreatRequestPacket req)
    {
        if (!_activeBattles.TryGetValue(req.BattleId, out var battle)) return;
        if (!string.Equals(battle.AttackerPlayerId, caller.PlayerId, StringComparison.OrdinalIgnoreCase)) return;

        if (_sessionsByPlayerId.TryGetValue(battle.DefenderPlayerId, out var defender))
            defender.Connection.TryEnqueue(req);
    }

    private void HandleWarSettlementReport(ClientSession caller, WarSettlementReportPacket report)
    {
        if (!_activeBattles.TryGetValue(report.BattleId, out var battle) ||
            !string.Equals(battle.DefenderPlayerId, caller.PlayerId, StringComparison.OrdinalIgnoreCase)) return;
        lock (_streamChanges)
        {
            if (!_activeBattles.ContainsKey(report.BattleId)) return;
            StopViewing(battle.SettlementKey, battle.AttackerPlayerId);
            _activeBattles.TryRemove(report.BattleId, out _);
            battle.GraceCts?.Cancel();
            battle.Phase = report.FinalPhase;
        }

        report.DeadPawnUids = report.DeadPawnUids.Intersect(battle.AttackingPawnUids).ToList();
        report.CapturedPawnUids = report.CapturedPawnUids.Intersect(battle.AttackingPawnUids).ToList();
        if (report.DeadPawnUids.Count > 0)
            Database.ReleaseSettledWarPawns(battle.AttackerPlayerId, report.DeadPawnUids);

        // Apply post-battle shield to prevent chain-raiding the defender.
        Database.SetSettlementProtection(battle.SettlementKey, Config.PostBattleProtectionHours);

        BroadcastBattleStatus(battle, report.Summary, deadPawnUids: report.DeadPawnUids, capturedPawnUids: report.CapturedPawnUids);
        BroadcastSettlementList();
    }

    private void HandleDisconnectDuringWarBattle(string playerId)
    {
        if (_cts.IsCancellationRequested) return;
        foreach (var battle in _activeBattles.Values.ToList())
        {
            bool isDefender = string.Equals(battle.DefenderPlayerId, playerId, StringComparison.OrdinalIgnoreCase);
            bool isAttacker = string.Equals(battle.AttackerPlayerId, playerId, StringComparison.OrdinalIgnoreCase);
            if (!isDefender && !isAttacker) continue;

            battle.Phase = isDefender ? WarBattlePhase.DefenderDisconnectedGrace : WarBattlePhase.AttackerDisconnectedGrace;
            battle.GraceCts?.Cancel();
            battle.GraceCts = new CancellationTokenSource();
            int graceSec = Math.Max(1, Config.CombatLogGraceSeconds);

            BroadcastBattleStatus(battle,
                isDefender
                    ? $"防守方 {battle.DefenderName} 战斗中断线！等待重连宽限 {graceSec} 秒（超时判弃战）。"
                    : $"进攻方 {battle.AttackerName} 战斗中断线！等待重连宽限 {graceSec} 秒。",
                graceSec);

            CancellationToken token = battle.GraceCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(graceSec), token).ConfigureAwait(false);
                    lock (_streamChanges)
                    {
                        if (!token.IsCancellationRequested && !_cts.IsCancellationRequested)
                            ResolveCombatLogTimeout(battle, isDefender);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }
    }

    private void HandleReconnectDuringWarBattle(ClientSession reconnected)
    {
        foreach (var battle in _activeBattles.Values)
        {
            bool isDefender = string.Equals(battle.DefenderPlayerId, reconnected.PlayerId, StringComparison.OrdinalIgnoreCase);
            bool isAttacker = string.Equals(battle.AttackerPlayerId, reconnected.PlayerId, StringComparison.OrdinalIgnoreCase);
            if (!isDefender && !isAttacker) continue;

            lock (_streamChanges)
            {
                if (!_activeBattles.ContainsKey(battle.BattleId) ||
                    !((isDefender && battle.Phase == WarBattlePhase.DefenderDisconnectedGrace) ||
                      (isAttacker && battle.Phase == WarBattlePhase.AttackerDisconnectedGrace))) continue;
                battle.GraceCts?.Cancel();
                battle.Phase = WarBattlePhase.Active;
                if (isAttacker || ReplicaRouter.HasViewer(battle.SettlementKey, battle.AttackerPlayerId))
                    StartViewing(battle.SettlementKey, battle.AttackerPlayerId);
                BroadcastBattleStatus(battle, $"{reconnected.DisplayName} 已重连，战斗继续！");
            }
        }
    }

    private void ResolveCombatLogTimeout(ActiveWarBattle battle, bool defenderDisconnected)
    {
        lock (_streamChanges)
        {
            var expected = defenderDisconnected ? WarBattlePhase.DefenderDisconnectedGrace : WarBattlePhase.AttackerDisconnectedGrace;
            if (battle.Phase != expected || !_activeBattles.ContainsKey(battle.BattleId)) return;
            StopViewing(battle.SettlementKey, battle.AttackerPlayerId);
            _activeBattles.TryRemove(battle.BattleId, out _);
        }

        if (defenderDisconnected)
        {
            battle.Phase = WarBattlePhase.EndedDefenderForfeitCombatLog;
            int newRep = Database.AdjustPlayerReputation(battle.DefenderPlayerId, -Config.CombatLogReputationPenalty);
            Database.WriteAudit("WARN", "COMBAT_LOG_FORFEIT", battle.DefenderPlayerId,
                $"Defender combat-logged in battle {battle.BattleId}; reputation reduced to {newRep}.");

            // Unlock attacker pawns cleanly back to Home & queue remote revocation for when defender returns!
            Database.EmergencyRecallAndQueueRevocations(
                battle.AttackerPlayerId,
                battle.DefenderPlayerId,
                battle.SettlementKey,
                battle.AttackingPawnUids,
                $"Defender combat-log forfeit in battle {battle.BattleId}.");

            BroadcastBattleStatus(battle,
                $"防守方 {battle.DefenderName} 战斗断线超时判负（信誉 -{Config.CombatLogReputationPenalty}），进攻方出征小人已安全释放！");
        }
        else
        {
            battle.Phase = WarBattlePhase.EndedAttackerDefeated;
            Database.SetSettlementProtection(battle.SettlementKey, Config.PostBattleProtectionHours);
            BroadcastBattleStatus(battle, $"进攻方 {battle.AttackerName} 断线超时，防守方获胜！");
        }
    }

    private void BroadcastBattleStatus(ActiveWarBattle battle, string summary, int graceSec = 0,
        List<string>? deadPawnUids = null, List<string>? capturedPawnUids = null)
    {
        var pkt = new WarBattleStatusPacket
        {
            BattleId = battle.BattleId,
            Phase = battle.Phase,
            AttackerPlayerId = battle.AttackerPlayerId,
            AttackerName = battle.AttackerName,
            DefenderPlayerId = battle.DefenderPlayerId,
            DefenderName = battle.DefenderName,
            TargetSettlementKey = battle.SettlementKey,
            GraceSecondsRemaining = graceSec,
            Summary = summary,
            DeadPawnUids = deadPawnUids ?? new List<string>(),
            CapturedPawnUids = capturedPawnUids ?? new List<string>()
        };

        if (_sessionsByPlayerId.TryGetValue(battle.AttackerPlayerId, out var a)) a.Connection.TryEnqueue(pkt);
        if (_sessionsByPlayerId.TryGetValue(battle.DefenderPlayerId, out var d)) d.Connection.TryEnqueue(pkt);
    }

    // Prisoner ransoms

    private void HandleRansomAction(ClientSession caller, RansomActionPacket pkt)
    {
        switch (pkt.Action)
        {
            case RansomActionKind.Create:
                var (ok, ransomId, msg) = Database.CreatePrisonerRansom(
                    caller.PlayerId, caller.DisplayName, pkt.OwnerPlayerId, pkt.PawnUid, pkt.PawnName,
                    pkt.RansomSilver, pkt.PawnPayloadBlob, Config.MaxRansomSilver, Config.RansomExpireHours);
                caller.Connection.TryEnqueue(new ServerNoticePacket { Code = ok ? "RANSOM_CREATED" : "RANSOM_ERR", Message = msg, IsWarning = !ok });
                if (ok) PushRansomLists(caller.PlayerId, pkt.OwnerPlayerId);
                break;

            case RansomActionKind.Pay:
            case RansomActionKind.ReleaseFree:
                var outcome = Database.TryResolveRansom(caller.PlayerId, caller.DisplayName, pkt.RansomId, pkt.Action == RansomActionKind.ReleaseFree);
                caller.Connection.TryEnqueue(new ExchangeActionResultPacket
                {
                    Success = outcome.Success,
                    OfferId = pkt.RansomId,
                    Message = outcome.Message,
                    RefundSilver = outcome.RefundSilver
                });
                if (outcome.Success)
                {
                    if (outcome.OwnerPawnDelivery != null) DeliverRecord(outcome.OwnerPlayerId, outcome.OwnerPawnDelivery);
                    if (outcome.CaptorSilverDelivery != null) DeliverRecord(outcome.CaptorPlayerId, outcome.CaptorSilverDelivery);
                    RefreshHistory(outcome.CaptorPlayerId, outcome.OwnerPlayerId);
                    PushRansomLists(outcome.CaptorPlayerId, outcome.OwnerPlayerId);
                }
                break;
        }
    }

    private void PushRansomLists(params string[] playerIds)
    {
        foreach (string pid in playerIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (_sessionsByPlayerId.TryGetValue(pid, out var sess))
                sess.Connection.TryEnqueue(new RansomListPacket { Ransoms = Database.GetOpenRansomsForPlayer(pid) });
        }
    }

    // Remote logistics

    private bool CanManageLogistics(ClientSession caller, string key) =>
        IsCurrentMember(caller, key) && caller.CoopPermissions.HasAnyLogisticsPermission();

    private void HandleRemoteLogisticsQuery(ClientSession caller, RemoteLogisticsQueryPacket req)
    {
        if (!TryGetLiveHost(req.SettlementKey, out var host))
            return;

        if (!Enum.IsDefined(req.Kind) || !CanManageLogistics(caller, req.SettlementKey))
        {
            caller.Connection.TryEnqueue(new ServerNoticePacket { Code = "PERM_DENIED", Message = "No logistics permission for this colony.", IsWarning = true });
            return;
        }

        req.SenderPlayerId = caller.PlayerId;
        host.Connection.TryEnqueue(req);
    }

    private void HandleRemoteLogisticsMutate(ClientSession caller, RemoteLogisticsMutatePacket mut)
    {
        if (!TryGetLiveHost(mut.SettlementKey, out var host))
            return;

        // The older bill-by-index actions can target a different bill after a
        // reorder. Use the revision-checked EditBill command exclusively.
        bool allowed = IsCurrentMember(caller, mut.SettlementKey) && mut.Kind switch
        {
            LogisticsKind.WorkPriorities => (mut.Action is "SetWork" or ReplicaWorkSchedule.ChangeMode
                or ReplicaWorkSchedule.ChangeHours or ReplicaWorkSchedule.ChangePriority) &&
                caller.CoopPermissions.CanManageWorkSchedule(),
            LogisticsKind.StoragePriority => mut.Action == "SetStoragePriority" &&
                caller.CoopPermissions.CanManageZonesAndStorage(),
            _ => false
        };
        if (!allowed)
        {
            caller.Connection.TryEnqueue(new ServerNoticePacket { Code = "PERM_DENIED", Message = "No logistics permission for this colony.", IsWarning = true });
            return;
        }

        mut.SenderPlayerId = caller.PlayerId;
        host.Connection.TryEnqueue(mut);
    }

    private void RelayWorldPointer(ClientSession sender, WorldPointerPacket pointer)
    {
        // Only the game knows the exact grid and modded layers. Drop implausible
        // values here; the renderer still checks against its loaded world.
        if (!sender.SupportsRoomInfo || pointer.TileId is < -1 or > 0xFFFFFF ||
            pointer.LayerId is < 0 or > ushort.MaxValue) return;
        lock (_streamChanges)
        {
            if (!IsCurrentSession(sender)) return;
            // Clients predating this feature also advertise room info. The first
            // valid packet after Welcome proves that this peer can read cursors.
            sender.WorldPointerReady = true;
            if (pointer.TileId < 0)
            {
                // A clear should always get through, even after a burst of moves.
                if (!sender.WorldPointerVisible) return;
                pointer.LayerId = 0;
            }
            else if (!sender.WorldPointerRate.TryConsume()) return;
            BroadcastWorldPointer(sender, pointer);
        }
    }

    private void BroadcastWorldPointer(ClientSession sender, WorldPointerPacket pointer)
    {
        pointer.SenderId = sender.PlayerId;
        sender.WorldPointerVisible = pointer.TileId >= 0;
        var frame = FrameCodec.Encode(pointer);
        foreach (var peer in _sessionsByPlayerId.Values)
            if (peer != sender && peer.SupportsRoomInfo && peer.WorldPointerReady)
                peer.Connection.TryEnqueueEncoded(frame);
    }

    private void RelaySelection(ClientSession sender, CoopSelectionPacket selection)
    {
        string key = selection.SettlementKey;
        if (!TryGetLiveHost(key, out var owner)) return;
        // A map subscription alone (visiting an ally, observing a raid) is insufficient.
        bool CanParticipate(ClientSession peer) => peer == owner ||
            (IsCurrentMember(peer, key) &&
             !_activeBattles.Values.Any(b => StringComparer.OrdinalIgnoreCase.Equals(b.SettlementKey, key) &&
                 StringComparer.OrdinalIgnoreCase.Equals(b.AttackerPlayerId, peer.PlayerId)));
        if (!CanParticipate(sender)) return;
        selection.SenderId = sender.PlayerId;
        selection.SenderName = sender.DisplayName;
        var encoded = FrameCodec.Encode(selection);
        if (sender != owner) owner.Connection.TryEnqueueEncoded(encoded);
        foreach (string id in ReplicaRouter.GetViewers(key))
            if (_sessionsByPlayerId.TryGetValue(id, out var viewer) && viewer != owner && viewer != sender &&
                CanParticipate(viewer)) viewer.Connection.TryEnqueueEncoded(encoded);
    }

    private void HandleChat(ClientSession session, ChatSendPacket chat)
    {
        if (chat.ChatChannel is not (ChatChannel.Global or ChatChannel.Private or ChatChannel.Alliance)) return;
        if (Database.IsPlayerMuted(session.PlayerId))
        {
            session.Connection.TryEnqueue(new ServerNoticePacket { Code = "MUTED", Message = "You are currently muted.", IsWarning = true });
            return;
        }

        string text = chat.Text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 500) text = text[..500];

        var msg = new ChatBroadcastPacket
        {
            ChatChannel = chat.ChatChannel,
            SenderId = session.PlayerId,
            SenderName = session.DisplayName,
            TargetPlayerId = chat.TargetPlayerId,
            Text = text,
            UnixTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        if (chat.ChatChannel == ChatChannel.Private)
        {
            if (string.IsNullOrWhiteSpace(chat.TargetPlayerId)) return;
            session.Connection.TryEnqueue(msg);
            string targetName = chat.TargetPlayerId;
            if (_sessionsByPlayerId.TryGetValue(chat.TargetPlayerId, out var target) && target != session)
            {
                targetName = target.DisplayName;
                target.Connection.TryEnqueue(msg);
            }
            RecordChat("私聊", session.PlayerId, session.DisplayName, targetName, text, msg.UnixTime);
            return;
        }

        EncodedFrame frame = FrameCodec.Encode(msg);
        foreach (var peer in _sessionsByPlayerId.Values)
        {
            if (chat.ChatChannel == ChatChannel.Alliance && peer != session &&
                Database.GetRelationBetween(session.PlayerId, peer.PlayerId) != DiplomacyRelation.Ally) continue;
            peer.Connection.TryEnqueueEncoded(frame);
        }
        RecordChat(chat.ChatChannel == ChatChannel.Alliance ? "同盟" : "全服", session.PlayerId, session.DisplayName, "", text, msg.UnixTime);
    }

    private void HandleTransferPrepare(ClientSession session, TransferPreparePacket prep)
    {
        string? reject = session.Mode == PlayMode.PureCoop ? "纯共管模式无独立殖民地，无法派遣或转移小人。"
            : prep.Kind == TransferKind.WarAttackPawns ? "进攻必须通过战争请求。"
            : prep.Kind == TransferKind.GiftItems && !Database.RegisteredRecipient(prep.TargetPlayerId) ? "收件玩家不存在。"
            : prep.Kind is TransferKind.VisitSupportPawns or TransferKind.RaidReinforcePawns &&
              (!TryGetLiveHost(prep.TargetSettlementKey, out var host) || host.PlayerId != prep.TargetPlayerId || host == session)
                ? "接收支援的殖民地未在线或归属不符。" : null;
        if (reject != null)
        {
            session.Connection.TryEnqueue(Database.DenyTransfer(session.PlayerId, prep, reject));
            return;
        }

        EscrowPreparationResult res = Database.TryPrepareTransfer(
            session.PlayerId,
            session.DisplayName,
            prep,
            Config.MaxTransferMarketValue);

        if (res.State == TransferState.Rejected)
        {
            session.Connection.TryEnqueue(Database.DenyTransfer(session.PlayerId, prep, res.Reason));
            return;
        }
        session.Connection.TryEnqueue(new TransferResultPacket
        {
            ClientNonce = prep.ClientNonce,
            TransferId = res.TransferId,
            State = res.State,
            Reason = res.Reason
        });

        if (res.Ok)
        {
            DeliverRecord(prep.TargetPlayerId, new(res.TransferId, prep.Kind, session.PlayerId,
                session.DisplayName, prep.Summary, prep.PawnUids, prep.PayloadBlob,
                prep.HostCanControl, prep.TargetSettlementKey));
            RefreshHistory(session.PlayerId, prep.TargetPlayerId);
        }
    }

    private void RejectAndClose(ClientSession session, RejectReason reason, string detail)
    {
        _log($"[RimSphere.Server] Rejected ({session.Connection.RemoteEndpoint}) [{reason}]: {detail}");
        session.Connection.TryEnqueue(new RejectPacket { Reason = reason, Detail = detail });
        session.Connection.CloseAfterFlush();
    }

    public async ValueTask DisposeAsync()
    {
        try { await SendDirectoryPulseAsync(shuttingDown: true).ConfigureAwait(false); } catch { }
        _cts.Cancel();
        try { _listener.Stop(); } catch { }

        if (_directoryHeartbeatTask != null)
        {
            try { await _directoryHeartbeatTask.ConfigureAwait(false); } catch { }
        }
        if (_acceptTask != null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }

        // No new connections can be accepted now. A disconnect still unwinds
        // memberships and may finish a database operation initiated before stop.
        var clients = _allConnections.Values.ToArray();
        foreach (var client in clients) client.Connection.Close();
        await Task.WhenAll(clients.Select(client => client.Handler)).ConfigureAwait(false);
        lock (_streamChanges)
        {
            foreach (var battle in _activeBattles.Values) battle.GraceCts?.Cancel();
        }
        if (_webAdminServer != null) await _webAdminServer.DisposeAsync().ConfigureAwait(false);
        if (_directoryServer != null) await _directoryServer.DisposeAsync().ConfigureAwait(false);
        if (_lanResponder != null) await _lanResponder.DisposeAsync().ConfigureAwait(false);
        if (_motion != null) await _motion.DisposeAsync().ConfigureAwait(false);
        Database.Dispose();
        _directorySignal.Dispose();
        _cts.Dispose();
    }
}
