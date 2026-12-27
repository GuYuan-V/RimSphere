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
    public bool EnableMotionPreview { get; set; } = true;
    public int LanDiscoveryPort { get; set; } = 25671;
    public bool BlockDevMode { get; set; } = false;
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

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static ServerConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ServerConfig>(json, JsonOpts) ?? new ServerConfig();
        }

        var cfg = new ServerConfig();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonOpts));
        return cfg;
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
    }
}
