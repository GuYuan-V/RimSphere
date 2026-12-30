using System.Text.Json;
using RimSphere.Protocol;

namespace RimSphere.Server;

public sealed class ServerConfig
{
    public string ServerName { get; set; } = "RimSphere Public Server";
    public string ServerDescription { get; set; } = string.Empty;
    public string BindAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = ProtocolConstants.DefaultPort;
    public int MaxPlayers { get; set; } = 32;
    public string Password { get; set; } = string.Empty;
    public string RequiredGameVersionPrefix { get; set; } = "1.7";
    public string DatabasePath { get; set; } = "server_data/rimsphere.db";

    // Public-server integrity & anti-abuse settings
    public bool EnableLanDiscovery { get; set; } = true;
    public bool AdvertiseToPublicDirectory { get; set; } = false;
    public string PublicAddress { get; set; } = string.Empty;
    public string PublicDirectoryUrl { get; set; } = ProtocolConstants.DefaultPublicDirectoryUrl;
    public bool EnablePublicDirectoryHost { get; set; } = false;
    public int PublicDirectoryPort { get; set; } = ProtocolConstants.DefaultDirectoryPort;
    public bool EnableWebPanel { get; set; } = false;
    public string WebPanelBindAddress { get; set; } = "0.0.0.0";
    public int WebPanelPort { get; set; } = ProtocolConstants.DefaultWebPanelPort;
    // One gate for login, account updates, GUI saves and disk persistence.
    [System.Text.Json.Serialization.JsonIgnore]
    public object SettingsGate { get; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public long PanelAccountRevision { get; private set; }
    private string _panelUser = "admin", _panelPassword = "";
    public string WebPanelUsername
    {
        get => _panelUser;
        set { lock (SettingsGate) if (_panelUser != value) { _panelUser = value ?? ""; PanelAccountRevision++; } }
    }
    public string WebPanelPassword
    {
        get => _panelPassword;
        set { lock (SettingsGate) if (_panelPassword != value) { _panelPassword = value ?? ""; PanelAccountRevision++; } }
    }
    public bool EnableMotionPreview { get; set; } = true;
    public bool VerboseLogs { get; set; } = false;
    public int LanDiscoveryPort { get; set; } = 25671;
    public bool StrictSaves { get; set; }
    public int SaveQuotaMiB { get; set; }
    public int SaveUploadSlots { get; set; } = 1;
    public bool BlockDevMode { get; set; } = true;
    public bool WorldInitialized { get; set; } = false;
    public bool EnforceModPolicy { get; set; } = true;
    public int NewColonyProtectionHours { get; set; } = 24;
    public int WarPrepMinutes { get; set; } = 15;
    public int PostWarTruceHours { get; set; } = 12;
    public bool AllowPvpWar { get; set; } = true;
    public int CombatLogGraceSeconds { get; set; } = 60;
    public int CombatLogReputationPenalty { get; set; } = 25;
    public int PostBattleProtectionHours { get; set; } = 24;
    public int MaxRansomSilver { get; set; } = 25000;
    public int RansomExpireHours { get; set; } = 72;
    public int MaxOpenOffersPerPlayer { get; set; } = 30;
    public int MaxTransferMarketValue { get; set; } = 250000;
    public int MaxPacketsPerSecond { get; set; } = 200;
    public int MaxBurstPackets { get; set; } = 400;
    public int CoopJoinRejectCooldownSeconds { get; set; } = 30;
    private string _homeClock = "pause";
    public string HomeClock
    {
        get => _homeClock;
        set => _homeClock = value is "keep" or "normal" ? value : "pause";
    }

    public WorldParamsDto WorldParams { get; set; } = new()
    {
        WorldName = "RimSphere Prime",
        SeedString = "rimsphere-17",
        PlanetCoverage = 0.3f,
        Rainfall = 2,
        Temperature = 2,
        Population = 2,
        LandmarkDensity = 2,
        Pollution = 0.05f,
        ActiveDlcIds = new List<string> { "ludeon.rimworld" }
    };

    /// <summary>
    /// Server-wide core list at login. With consistency enabled, co-op also
    /// checks the live host even if this list is empty.
    /// </summary>
    public List<ModDescriptor> RequiredMods { get; set; } = new();

    public ModPolicyConfig ModPolicy { get; set; } = new();

    public HashSet<string> AdminPlayerIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [System.Text.Json.Serialization.JsonIgnore]
    public string ConfigFilePath { get; set; } = string.Empty;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static ServerConfig LoadOrCreate(string path)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full))
        {
            string json = File.ReadAllText(full);
            var loaded = JsonSerializer.Deserialize<ServerConfig>(json, JsonOpts) ?? new ServerConfig();
            loaded.ConfigFilePath = full;
            return loaded;
        }

        var cfg = new ServerConfig { ConfigFilePath = full };
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        cfg.Save(full);
        return cfg;
    }

    public bool SaveIfBound()
    {
        if (string.IsNullOrWhiteSpace(ConfigFilePath)) return false;
        Save(ConfigFilePath);
        return true;
    }

    public ServerLiveConfigDto ToLiveDto(
        IReadOnlyList<KnownPlayerRefDto>? knownPlayers = null,
        bool? worldInitialized = null,
        string? worldSummary = null) => new()
    {
        ServerName = ServerName,
        ServerDescription = ServerDescription,
        MaxPlayers = MaxPlayers,
        HasPassword = !string.IsNullOrEmpty(Password),
        EnableLanDiscovery = EnableLanDiscovery,
        AdvertiseToPublicDirectory = AdvertiseToPublicDirectory,
        PublicAddress = PublicAddress,
        PublicDirectoryUrl = PublicDirectoryUrl,
        EnablePublicDirectoryHost = EnablePublicDirectoryHost,
        PublicDirectoryPort = PublicDirectoryPort,
        BlockDevMode = BlockDevMode,
        EnforceModPolicy = EnforceModPolicy,
        RequireCoreLoadOrderMatch = ModPolicy.RequireCoreLoadOrderMatch,
        AutoAllowClientOptionalMods = ModPolicy.AutoAllowClientOptionalMods,
        ExemptAdminsFromBlockedMods = ModPolicy.ExemptAdminsFromBlockedMods,
        BlockedModIds = ModPolicy.BlockedModIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        ScopedBlockedMods = ModPolicyConfig.NormalizeScopedBlockedMods(ModPolicy.ScopedBlockedMods, ModPolicy.BlockedModIds)
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                kv => kv.Key,
                kv => kv.Value.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase),
        KnownPlayers = knownPlayers?.ToList() ?? new(),
        ClientOptionalAllowlist = ModPolicy.ClientOptionalAllowlist.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
        CoopJoinRejectCooldownSeconds = CoopJoinRejectCooldownSeconds,
        HomeClock = HomeClock,
        NewColonyProtectionHours = NewColonyProtectionHours,
        WarPrepMinutes = WarPrepMinutes,
        AllowPvpWar = AllowPvpWar,
        RequiredModsCount = RequiredMods?.Count ?? 0,
        WorldInitialized = worldInitialized ?? WorldInitialized,
        WorldSummary = worldSummary ?? (WorldInitialized
            ? $"种子 {WorldParams?.SeedString} · 覆盖 {(WorldParams?.PlanetCoverage ?? 0.3f):P0}"
            : "未初始化（等待首位玩家创世）"),
        AdminPlayerIds = AdminPlayerIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
    };

    public void Save(string path)
    {
        lock (SettingsGate)
        {
            path = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                using (var file = new FileStream(temp, options))
                {
                    JsonSerializer.Serialize(file, this, JsonOpts);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    internal bool SavePanelAccount(string user, string password)
    {
        lock (SettingsGate)
        {
            if (string.IsNullOrWhiteSpace(ConfigFilePath)) return false;
            var previous = (_panelUser, _panelPassword, PanelAccountRevision);
            try
            {
                WebPanelUsername = user;
                WebPanelPassword = password;
                Save(ConfigFilePath);
                return true;
            }
            catch
            {
                (_panelUser, _panelPassword, PanelAccountRevision) = previous;
                return false;
            }
        }
    }
}
