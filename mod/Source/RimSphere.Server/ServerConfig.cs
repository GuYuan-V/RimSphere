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
    public string WebPanelUsername { get; set; } = "admin";
    public string WebPanelPassword { get; set; } = string.Empty;
    public bool EnableMotionPreview { get; set; } = true;
    public int LanDiscoveryPort { get; set; } = 25671;
    public bool BlockDevMode { get; set; } = true;
    public bool WorldInitialized { get; set; } = false;
    public bool EnforceModPolicy { get; set; } = true;
    public int NewColonyProtectionHours { get; set; } = 24;
    public int WarPrepMinutes { get; set; } = 15;
    public int PostWarTruceHours { get; set; } = 12;
    public int CombatLogGraceSeconds { get; set; } = 180;
    public int CombatLogReputationPenalty { get; set; } = 25;
    public int PostBattleProtectionHours { get; set; } = 24;
    public int MaxRansomSilver { get; set; } = 25000;
    public int RansomExpireHours { get; set; } = 72;
    public int MaxOpenOffersPerPlayer { get; set; } = 30;
    public int MaxTransferMarketValue { get; set; } = 250000;
    public int MaxPacketsPerSecond { get; set; } = 200;
    public int MaxBurstPackets { get; set; } = 400;
    public int CoopJoinRejectCooldownSeconds { get; set; } = 30;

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
    /// Core mods enforced by the server. Empty list means "adopt first connecting SuperAdmin/Host mod list"
    /// or "no core mod enforcement until locked".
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
        File.WriteAllText(full, JsonSerializer.Serialize(cfg, JsonOpts));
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
        NewColonyProtectionHours = NewColonyProtectionHours,
        WarPrepMinutes = WarPrepMinutes,
        RequiredModsCount = RequiredMods?.Count ?? 0,
        WorldInitialized = worldInitialized ?? WorldInitialized,
        WorldSummary = worldSummary ?? (WorldInitialized
            ? $"种子 {WorldParams?.SeedString} · 覆盖 {(WorldParams?.PlanetCoverage ?? 0.3f):P0}"
            : "未初始化（等待首位玩家创世）")
    };

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
    }
}
