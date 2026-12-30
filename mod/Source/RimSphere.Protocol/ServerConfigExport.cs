using System.Text.Json;

namespace RimSphere.Protocol;

public static class ServerConfigExport
{
    public sealed class PortableServerConfig
    {
        public string ServerName { get; set; } = "RimSphere Public Server";
        public string ServerDescription { get; set; } = string.Empty;
        public string BindAddress { get; set; } = "0.0.0.0";
        public int Port { get; set; } = ProtocolConstants.DefaultPort;
        public int MaxPlayers { get; set; } = 32;
        public string Password { get; set; } = string.Empty;
        public string RequiredGameVersionPrefix { get; set; } = "1.7";
        public string DatabasePath { get; set; } = "server_data/rimsphere.db";

        public bool EnableLanDiscovery { get; set; } = true;
        public bool AdvertiseToPublicDirectory { get; set; }
        public string PublicAddress { get; set; } = string.Empty;
        public string PublicDirectoryUrl { get; set; } = ProtocolConstants.DefaultPublicDirectoryUrl;
        public bool EnablePublicDirectoryHost { get; set; }
        public int PublicDirectoryPort { get; set; } = ProtocolConstants.DefaultDirectoryPort;
        public bool EnableWebPanel { get; set; }
        public string WebPanelBindAddress { get; set; } = "0.0.0.0";
        public int WebPanelPort { get; set; } = ProtocolConstants.DefaultWebPanelPort;
        public string WebPanelUsername { get; set; } = "admin";
        public string WebPanelPassword { get; set; } = string.Empty;
        public bool EnableMotionPreview { get; set; } = true;
        public int LanDiscoveryPort { get; set; } = 25671;
        public bool BlockDevMode { get; set; }
        public bool StrictSaves { get; set; }
        public int SaveUploadSlots { get; set; } = 1;
        public int SaveQuotaMiB { get; set; }
        public bool EnforceModPolicy { get; set; } = true;
        public int NewColonyProtectionHours { get; set; } = 24;
        public int WarPrepMinutes { get; set; } = 15;
        public int PostWarTruceHours { get; set; } = 12;
        public bool AllowPvpWar { get; set; } = true;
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

        public bool WorldInitialized { get; set; }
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

        public List<ModDescriptor> RequiredMods { get; set; } = new();
        public ModPolicyConfig ModPolicy { get; set; } = new();
        public HashSet<string> AdminPlayerIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string Serialize(PortableServerConfig cfg, bool includePassword)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        var copy = CloneForExport(cfg, includePassword);
        return JsonSerializer.Serialize(copy, WriteOpts);
    }

    // Validate the portable format before importing settings.
    public static bool TryDeserialize(string json, out PortableServerConfig? cfg, out string error)
    {
        cfg = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "配置内容为空。";
            return false;
        }
        try
        {
            var parsed = JsonSerializer.Deserialize<PortableServerConfig>(json, ReadOpts);
            if (parsed == null)
            {
                error = "无法解析配置 JSON。";
                return false;
            }
            Normalize(parsed);
            cfg = parsed;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"JSON 解析失败：{ex.Message}";
            return false;
        }
    }

    public static string ResolveModInput(string rawInput, IReadOnlyDictionary<ulong, string>? workshopToPackageId)
    {
        string trimmed = (rawInput ?? string.Empty).Trim();
        if (trimmed.Length == 0) return string.Empty;
        if (ulong.TryParse(trimmed, out ulong wid) && wid > 0 &&
            workshopToPackageId != null && workshopToPackageId.TryGetValue(wid, out string? pid) &&
            !string.IsNullOrWhiteSpace(pid))
        {
            return pid.Trim().ToLowerInvariant();
        }
        return trimmed.ToLowerInvariant();
    }

    // Keep instance-specific data out of shared presets.
    private static PortableServerConfig CloneForExport(PortableServerConfig src, bool includePassword)
    {
        var copy = new PortableServerConfig
        {
            ServerName = string.IsNullOrWhiteSpace(src.ServerName) ? "星环共境" : src.ServerName.Trim(),
            ServerDescription = (src.ServerDescription ?? string.Empty).Trim(),
            BindAddress = string.IsNullOrWhiteSpace(src.BindAddress) ? "0.0.0.0" : src.BindAddress.Trim(),
            Port = src.Port is >= 1 and <= 65535 ? src.Port : ProtocolConstants.DefaultPort,
            MaxPlayers = Math.Clamp(src.MaxPlayers <= 0 ? 32 : src.MaxPlayers, 1, 256),
            Password = includePassword ? (src.Password ?? string.Empty) : string.Empty,
            RequiredGameVersionPrefix = string.IsNullOrWhiteSpace(src.RequiredGameVersionPrefix) ? "1.7" : src.RequiredGameVersionPrefix.Trim(),
            DatabasePath = string.IsNullOrWhiteSpace(src.DatabasePath) ? "server_data/rimsphere.db" : src.DatabasePath.Trim(),
            EnableLanDiscovery = src.EnableLanDiscovery,
            AdvertiseToPublicDirectory = src.AdvertiseToPublicDirectory,
            PublicAddress = (src.PublicAddress ?? string.Empty).Trim(),
            PublicDirectoryUrl = (src.PublicDirectoryUrl ?? string.Empty).Trim(),
            EnablePublicDirectoryHost = src.EnablePublicDirectoryHost,
            PublicDirectoryPort = src.PublicDirectoryPort is >= 1 and <= 65535 ? src.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort,
            EnableWebPanel = src.EnableWebPanel,
            WebPanelBindAddress = string.IsNullOrWhiteSpace(src.WebPanelBindAddress) ? "0.0.0.0" : src.WebPanelBindAddress.Trim(),
            WebPanelPort = src.WebPanelPort is >= 1 and <= 65535 ? src.WebPanelPort : ProtocolConstants.DefaultWebPanelPort,
            WebPanelUsername = string.IsNullOrWhiteSpace(src.WebPanelUsername) ? "admin" : src.WebPanelUsername.Trim(),
            WebPanelPassword = includePassword ? (src.WebPanelPassword ?? string.Empty) : string.Empty,
            EnableMotionPreview = src.EnableMotionPreview,
            LanDiscoveryPort = src.LanDiscoveryPort is >= 1 and <= 65535 ? src.LanDiscoveryPort : 25671,
            BlockDevMode = src.BlockDevMode,
            StrictSaves = src.StrictSaves,
            SaveUploadSlots = Math.Clamp(src.SaveUploadSlots, 1, 256),
            SaveQuotaMiB = Math.Clamp(src.SaveQuotaMiB, 0, 131072),
            EnforceModPolicy = src.EnforceModPolicy,
            NewColonyProtectionHours = Math.Clamp(src.NewColonyProtectionHours, 0, 720),
            WarPrepMinutes = Math.Clamp(src.WarPrepMinutes, 0, 1440),
            PostWarTruceHours = src.PostWarTruceHours,
            AllowPvpWar = src.AllowPvpWar,
            CombatLogGraceSeconds = src.CombatLogGraceSeconds,
            CombatLogReputationPenalty = src.CombatLogReputationPenalty,
            PostBattleProtectionHours = src.PostBattleProtectionHours,
            MaxRansomSilver = src.MaxRansomSilver,
            RansomExpireHours = src.RansomExpireHours,
            MaxOpenOffersPerPlayer = src.MaxOpenOffersPerPlayer,
            MaxTransferMarketValue = src.MaxTransferMarketValue,
            MaxPacketsPerSecond = src.MaxPacketsPerSecond,
            MaxBurstPackets = src.MaxBurstPackets,
            CoopJoinRejectCooldownSeconds = Math.Clamp(src.CoopJoinRejectCooldownSeconds, 0, 3600),
            WorldInitialized = src.WorldInitialized,
            WorldParams = src.WorldParams ?? new WorldParamsDto(),
            RequiredMods = (src.RequiredMods ?? new List<ModDescriptor>()).Where(m => m != null && !string.IsNullOrWhiteSpace(m.PackageId)).ToList(),
            ModPolicy = CloneModPolicy(src.ModPolicy),
            AdminPlayerIds = new HashSet<string>(
                (src.AdminPlayerIds ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase)
        };
        return copy;
    }

    private static ModPolicyConfig CloneModPolicy(ModPolicyConfig? src)
    {
        var global = NormalizeModSet(src?.BlockedModIds);
        return new ModPolicyConfig
        {
            RequireCoreLoadOrderMatch = src?.RequireCoreLoadOrderMatch ?? true,
            AutoAllowClientOptionalMods = src?.AutoAllowClientOptionalMods ?? true,
            ExemptAdminsFromBlockedMods = src?.ExemptAdminsFromBlockedMods ?? true,
            BlockedModIds = global,
            ScopedBlockedMods = ModPolicyConfig.NormalizeScopedBlockedMods(src?.ScopedBlockedMods, global),
            ClientOptionalAllowlist = NormalizeModSet(src?.ClientOptionalAllowlist),
            LocalizationIdMarkers = (src?.LocalizationIdMarkers ?? new ModPolicyConfig().LocalizationIdMarkers).ToList()
        };
    }

    // Normalize optional collections at the import boundary.
    private static void Normalize(PortableServerConfig cfg)
    {
        cfg.ServerName = string.IsNullOrWhiteSpace(cfg.ServerName) ? "星环共境" : cfg.ServerName.Trim();
        cfg.ServerDescription = (cfg.ServerDescription ?? string.Empty).Trim();
        cfg.BindAddress = string.IsNullOrWhiteSpace(cfg.BindAddress) ? "0.0.0.0" : cfg.BindAddress.Trim();
        cfg.Port = cfg.Port is >= 1 and <= 65535 ? cfg.Port : ProtocolConstants.DefaultPort;
        cfg.SaveUploadSlots = Math.Clamp(cfg.SaveUploadSlots, 1, 256);
        cfg.SaveQuotaMiB = Math.Clamp(cfg.SaveQuotaMiB, 0, 131072);
        cfg.MaxPlayers = Math.Clamp(cfg.MaxPlayers <= 0 ? 32 : cfg.MaxPlayers, 1, 256);
        cfg.Password ??= string.Empty;
        cfg.RequiredGameVersionPrefix = string.IsNullOrWhiteSpace(cfg.RequiredGameVersionPrefix) ? "1.7" : cfg.RequiredGameVersionPrefix.Trim();
        cfg.DatabasePath = string.IsNullOrWhiteSpace(cfg.DatabasePath) ? "server_data/rimsphere.db" : cfg.DatabasePath.Trim();
        cfg.PublicAddress = (cfg.PublicAddress ?? string.Empty).Trim();
        cfg.PublicDirectoryUrl = (cfg.PublicDirectoryUrl ?? string.Empty).Trim();
        cfg.PublicDirectoryPort = cfg.PublicDirectoryPort is >= 1 and <= 65535 ? cfg.PublicDirectoryPort : ProtocolConstants.DefaultDirectoryPort;
        cfg.WebPanelBindAddress = string.IsNullOrWhiteSpace(cfg.WebPanelBindAddress) ? "0.0.0.0" : cfg.WebPanelBindAddress.Trim();
        cfg.WebPanelPort = cfg.WebPanelPort is >= 1 and <= 65535 ? cfg.WebPanelPort : ProtocolConstants.DefaultWebPanelPort;
        cfg.WebPanelUsername = string.IsNullOrWhiteSpace(cfg.WebPanelUsername) ? "admin" : cfg.WebPanelUsername.Trim();
        cfg.WebPanelPassword ??= string.Empty;
        cfg.CoopJoinRejectCooldownSeconds = Math.Clamp(cfg.CoopJoinRejectCooldownSeconds, 0, 3600);
        cfg.NewColonyProtectionHours = Math.Clamp(cfg.NewColonyProtectionHours, 0, 720);
        cfg.WarPrepMinutes = Math.Clamp(cfg.WarPrepMinutes, 0, 1440);
        cfg.WorldParams ??= new WorldParamsDto();
        cfg.RequiredMods = (cfg.RequiredMods ?? new List<ModDescriptor>())
            .Where(m => m != null && !string.IsNullOrWhiteSpace(m.PackageId))
            .ToList();
        cfg.ModPolicy ??= new ModPolicyConfig();
        cfg.ModPolicy.BlockedModIds = NormalizeModSet(cfg.ModPolicy.BlockedModIds);
        cfg.ModPolicy.ScopedBlockedMods = ModPolicyConfig.NormalizeScopedBlockedMods(cfg.ModPolicy.ScopedBlockedMods, cfg.ModPolicy.BlockedModIds);
        cfg.ModPolicy.ClientOptionalAllowlist = NormalizeModSet(cfg.ModPolicy.ClientOptionalAllowlist);
        cfg.ModPolicy.LocalizationIdMarkers ??= new ModPolicyConfig().LocalizationIdMarkers;
        cfg.AdminPlayerIds = new HashSet<string>(
            (cfg.AdminPlayerIds ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
            StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<string> NormalizeModSet(IEnumerable<string>? ids) =>
        new((ids ?? Enumerable.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);
}
