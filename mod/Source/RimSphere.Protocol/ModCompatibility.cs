namespace RimSphere.Protocol;

public enum ModCategory : byte
{
    OfficialDlc = 0,
    CoreContent = 1,
    ClientOptional = 2
}

public sealed class ModDescriptor
{
    public string PackageId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string ContentId { get; set; } = string.Empty;
    public ulong WorkshopId { get; set; }
    public ModCategory Category { get; set; } = ModCategory.CoreContent;
    public int LoadOrderIndex { get; set; }

    public string NormalizedId => PackageId.Trim().ToLowerInvariant();

    public void Write(BinaryPackWriter w, bool includeContent = true)
    {
        w.WriteString(PackageId);
        w.WriteString(Name);
        w.WriteString(Version);
        w.WriteVarInt64((long)WorkshopId);
        w.WriteByte((byte)Category);
        w.WriteVarInt32(LoadOrderIndex);
        if (includeContent) w.WriteString(ContentId);
    }

    public static ModDescriptor Read(ref BinaryPackReader r, bool includeContent = true) => new()
    {
        PackageId = r.ReadString(),
        Name = r.ReadString(),
        Version = r.ReadString(),
        WorkshopId = (ulong)r.ReadVarInt64(),
        Category = (ModCategory)r.ReadByte(),
        LoadOrderIndex = r.ReadVarInt32(),
        ContentId = includeContent ? r.ReadString() : ""
    };
}

public sealed class KnownPlayerRefDto
{
    public string PlayerId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Online { get; set; }
    public PlayerRole Role { get; set; } = PlayerRole.Player;
}

/// <summary>
/// Defines which mods are required identically vs allowed to vary per client
/// (e.g., Chinese translation packs, pure UI/HUD/camera mods, audio/texture packs).
/// </summary>
public sealed class ServerLiveConfigDto
{
    public string ServerName { get; set; } = string.Empty;
    public string ServerDescription { get; set; } = string.Empty;
    public int MaxPlayers { get; set; } = 32;
    public bool HasPassword { get; set; }
    public bool ChangePassword { get; set; }
    public string Password { get; set; } = string.Empty;
    public bool EnableLanDiscovery { get; set; } = true;
    public bool AdvertiseToPublicDirectory { get; set; }
    public string PublicAddress { get; set; } = string.Empty;
    public string PublicDirectoryUrl { get; set; } = ProtocolConstants.DefaultPublicDirectoryUrl;
    public bool EnablePublicDirectoryHost { get; set; }
    public int PublicDirectoryPort { get; set; } = ProtocolConstants.DefaultDirectoryPort;
    public bool BlockDevMode { get; set; }
    public bool EnforceModPolicy { get; set; } = true;
    public bool RequireCoreLoadOrderMatch { get; set; } = true;
    public bool AutoAllowClientOptionalMods { get; set; } = true;
    public bool ExemptAdminsFromBlockedMods { get; set; } = true;
    public List<string> BlockedModIds { get; set; } = new();
    public Dictionary<string, List<string>> ScopedBlockedMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<KnownPlayerRefDto> KnownPlayers { get; set; } = new();
    public List<string> ClientOptionalAllowlist { get; set; } = new();
    public int CoopJoinRejectCooldownSeconds { get; set; } = 30;
    // A settings editor built before this option must not reset the server's clock policy.
    public string? HomeClock { get; set; }
    public int NewColonyProtectionHours { get; set; } = 24;
    public int WarPrepMinutes { get; set; } = 15;
    public bool AllowPvpWar { get; set; } = true;
    public int RequiredModsCount { get; set; }
    public bool UpdateRequiredMods { get; set; }
    public List<ModDescriptor>? RequiredMods { get; set; }
    public bool WorldInitialized { get; set; }
    public string WorldSummary { get; set; } = string.Empty;
    public List<string> AdminPlayerIds { get; set; } = new();
}

public sealed class ModPolicyConfig
{
    public bool RequireCoreLoadOrderMatch { get; set; } = true;
    public bool AutoAllowClientOptionalMods { get; set; } = true;
    public bool ExemptAdminsFromBlockedMods { get; set; } = true;

    /// <summary>
    /// PackageIds (lowercase) explicitly banned for all non-exempt clients.
    /// </summary>
    public HashSet<string> BlockedModIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// PackageIds (lowercase) banned only for specific target playerIds (supports steam:ID &amp; bare 17-digit Steam64 ID).
    /// </summary>
    public Dictionary<string, HashSet<string>> ScopedBlockedMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// PackageIds (lowercase) explicitly allowed to differ between server and clients.
    /// Defaults to RimSphere itself only; localization suffixes and pure UI/texture/audio mods are auto-allowed
    /// when AutoAllowClientOptionalMods is true, and admins can add any extra mods via the Mod Picker window.
    /// </summary>
    public HashSet<string> ClientOptionalAllowlist { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "rimsphere.multiplayer"
    };

    /// <summary>
    /// Localization suffixes. Strings like .china, .cnweapons and .zhuangjia are not translations.
    /// </summary>
    public List<string> LocalizationIdMarkers { get; set; } = new()
    {
        ".zh",
        ".cn",
        ".chinese",
        ".translation",
        ".lang",
        "_zh",
        "_cn"
    };

    public bool HasAnyBlockedRules =>
        BlockedModIds.Count > 0 || ScopedBlockedMods.Any(kv => kv.Value != null && kv.Value.Count > 0);

    public bool IsBlocked(string packageId) =>
        !string.IsNullOrWhiteSpace(packageId) && BlockedModIds.Contains(packageId.Trim());

    public bool IsBlockedForPlayer(string packageId, string? playerId, bool isAdmin = false)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return false;
        if (isAdmin && ExemptAdminsFromBlockedMods) return false;
        string pkg = packageId.Trim().ToLowerInvariant();
        if (BlockedModIds.Contains(pkg)) return true;
        if (!string.IsNullOrWhiteSpace(playerId) &&
            ScopedBlockedMods.TryGetValue(pkg, out var targets) &&
            targets is { Count: > 0 } &&
            MatchesPlayerEntry(targets, playerId))
            return true;
        return false;
    }

    public List<string> GetEffectiveBlockedModsForPlayer(string? playerId, bool isAdmin = false)
    {
        if (isAdmin && ExemptAdminsFromBlockedMods) return new();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in BlockedModIds)
            if (!string.IsNullOrWhiteSpace(id)) result.Add(id.Trim().ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(playerId))
        {
            foreach (var (pkg, targets) in ScopedBlockedMods)
            {
                if (!string.IsNullOrWhiteSpace(pkg) && targets is { Count: > 0 } && MatchesPlayerEntry(targets, playerId))
                    result.Add(pkg.Trim().ToLowerInvariant());
            }
        }
        return result.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool MatchesPlayerEntry(IEnumerable<string>? entries, string? playerId)
    {
        if (entries == null || string.IsNullOrWhiteSpace(playerId)) return false;
        string pid = playerId.Trim();
        string? bareSteam = TryExtractSteam64(pid);
        foreach (string raw in entries)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string entry = raw.Trim();
            if (string.Equals(entry, pid, StringComparison.OrdinalIgnoreCase)) return true;
            if (bareSteam != null)
            {
                string? entrySteam = TryExtractSteam64(entry);
                if (entrySteam != null && string.Equals(entrySteam, bareSteam, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static string? TryExtractSteam64(string value)
    {
        string s = value.Trim();
        if (s.StartsWith("steam_", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            s = s[6..].Trim();
        if (s.Length == 17 && s.All(char.IsDigit)) return s;
        return null;
    }

    public static Dictionary<string, HashSet<string>> NormalizeScopedBlockedMods(
        IDictionary<string, List<string>>? source,
        ISet<string>? globalBlocked = null)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (source == null) return result;
        foreach (var (rawKey, list) in source)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || list == null) continue;
            string pkg = rawKey.Trim().ToLowerInvariant();
            if (globalBlocked != null && globalBlocked.Contains(pkg)) continue;
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawPid in list)
            {
                if (!string.IsNullOrWhiteSpace(rawPid))
                    targets.Add(rawPid.Trim());
            }
            if (targets.Count > 0)
                result[pkg] = targets;
        }
        return result;
    }

    public static Dictionary<string, HashSet<string>> NormalizeScopedBlockedMods(
        IDictionary<string, HashSet<string>>? source,
        ISet<string>? globalBlocked = null)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (source == null) return result;
        foreach (var (rawKey, set) in source)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || set == null) continue;
            string pkg = rawKey.Trim().ToLowerInvariant();
            if (globalBlocked != null && globalBlocked.Contains(pkg)) continue;
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawPid in set)
            {
                if (!string.IsNullOrWhiteSpace(rawPid))
                    targets.Add(rawPid.Trim());
            }
            if (targets.Count > 0)
                result[pkg] = targets;
        }
        return result;
    }

    public bool IsAllowlisted(string packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return false;
        string norm = packageId.Trim().ToLowerInvariant();
        if (ClientOptionalAllowlist.Contains(norm)) return true;

        if (AutoAllowClientOptionalMods)
        {
            foreach (string marker in LocalizationIdMarkers)
            {
                if (!string.IsNullOrWhiteSpace(marker) && norm.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }
}

public sealed class ModCompatibilityReport
{
    public bool IsCompatible { get; set; }
    public List<ModDescriptor> MissingCoreMods { get; set; } = new();
    public List<ModDescriptor> ExtraCoreMods { get; set; } = new();
    public List<ModDescriptor> BlockedMods { get; set; } = new();
    public List<(ModDescriptor Host, ModDescriptor Local)> DifferentMods { get; } = new();
    public bool CoreOrderMismatch { get; set; }
    public List<(ModDescriptor Mod, int ExpectedPosition, int LocalPosition)> OrderDiffs { get; } = new();
    public List<string> DuplicateModIds { get; } = new();
    public List<ModDescriptor> AllowedClientOnlyMods { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
}

public static class ModPolicyEvaluator
{
    public static bool RequiresSharedGameplay(string normalizedId) =>
        normalizedId is "ceteam.combatextended" or "ferny.progressionammunition";

    public static bool IsClientOptional(ModDescriptor mod, ModPolicyConfig policy)
    {
        if (mod.Category == ModCategory.OfficialDlc || RequiresSharedGameplay(mod.NormalizedId)) return false;
        if (mod.Category == ModCategory.CoreContent && !string.IsNullOrEmpty(mod.ContentId) &&
            !policy.ClientOptionalAllowlist.Contains(mod.NormalizedId)) return false;
        if (policy.IsAllowlisted(mod.PackageId)) return true;
        return policy.AutoAllowClientOptionalMods && mod.Category == ModCategory.ClientOptional;
    }

    // Compare client content against the server's effective policy.
    public static ModCompatibilityReport Evaluate(
        IReadOnlyList<ModDescriptor> serverMods,
        IReadOnlyList<ModDescriptor> clientMods,
        ModPolicyConfig policy) => Evaluate(serverMods, clientMods, policy, isAdmin: false, playerId: null);

    // Classify differences by package ID and load order.
    public static ModCompatibilityReport Evaluate(
        IReadOnlyList<ModDescriptor> serverMods,
        IReadOnlyList<ModDescriptor> clientMods,
        ModPolicyConfig policy,
        bool isAdmin) => Evaluate(serverMods, clientMods, policy, isAdmin, playerId: null);

    /// <summary>
    /// Evaluates whether a client's active mod list is compatible with the server's required core mods
    /// and blocked-mod blacklist (both global and per-player scoped bans). Pure client UI/localization
    /// mods are transparently permitted unless blocked for this player.
    /// </summary>
    public static ModCompatibilityReport Evaluate(
        IReadOnlyList<ModDescriptor> serverMods,
        IReadOnlyList<ModDescriptor> clientMods,
        ModPolicyConfig policy,
        bool isAdmin,
        string? playerId)
    {
        var report = new ModCompatibilityReport();

        if (!(isAdmin && policy.ExemptAdminsFromBlockedMods) && policy.HasAnyBlockedRules)
        {
            foreach (var mod in clientMods.OrderBy(m => m.LoadOrderIndex))
            {
                if (policy.IsBlockedForPlayer(mod.PackageId, playerId, isAdmin))
                    report.BlockedMods.Add(mod);
            }
        }

        if (serverMods.Count == 0)
        {
            foreach (var mod in clientMods.OrderBy(m => m.LoadOrderIndex))
                if (IsClientOptional(mod, policy) && !policy.IsBlockedForPlayer(mod.PackageId, playerId, isAdmin))
                    report.AllowedClientOnlyMods.Add(mod);

            report.IsCompatible = report.BlockedMods.Count == 0;
            report.Summary = report.IsCompatible
                ? "模组检查通过。"
                : $"已禁用模组 {report.BlockedMods.Count} 个（{string.Join("、", report.BlockedMods.Take(5).Select(m => $"{m.Name}({m.PackageId})"))}），请关闭后重连。";
            return report;
        }

        var requiredServerCore = serverMods
            .Where(m => !IsClientOptional(m, policy))
            .OrderBy(m => m.LoadOrderIndex)
            .ToList();

        var clientCore = new List<ModDescriptor>();
        foreach (var mod in clientMods.OrderBy(m => m.LoadOrderIndex))
        {
            if (IsClientOptional(mod, policy))
            {
                report.AllowedClientOnlyMods.Add(mod);
            }
            else
            {
                clientCore.Add(mod);
            }
        }

        var serverSet = requiredServerCore.DistinctBy(m => m.NormalizedId).ToDictionary(m => m.NormalizedId);
        var clientSet = clientCore.DistinctBy(m => m.NormalizedId).ToDictionary(m => m.NormalizedId);
        report.DuplicateModIds.AddRange(clientCore
            .GroupBy(m => m.NormalizedId, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key));
        report.CoreOrderMismatch = serverSet.Count != requiredServerCore.Count || clientSet.Count != clientCore.Count;

        foreach (var req in requiredServerCore)
        {
            if (!clientSet.TryGetValue(req.NormalizedId, out var local))
                report.MissingCoreMods.Add(req);
            else if ((!string.IsNullOrWhiteSpace(req.Version) && !string.IsNullOrWhiteSpace(local.Version) &&
                      !string.Equals(req.Version.Trim(), local.Version.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrEmpty(req.ContentId) && !string.IsNullOrEmpty(local.ContentId) &&
                      !string.Equals(req.ContentId, local.ContentId, StringComparison.OrdinalIgnoreCase)))
                report.DifferentMods.Add((req, local));
        }

        foreach (var cli in clientCore)
        {
            if (!serverSet.ContainsKey(cli.NormalizedId))
                report.ExtraCoreMods.Add(cli);
        }

        if (!report.CoreOrderMismatch && policy.RequireCoreLoadOrderMatch &&
            report.MissingCoreMods.Count == 0 && report.ExtraCoreMods.Count == 0 &&
            clientCore.Count == requiredServerCore.Count)
        {
            var localPositions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int j = 0; j < clientCore.Count; j++)
                localPositions.TryAdd(clientCore[j].NormalizedId, j + 1);

            for (int i = 0; i < requiredServerCore.Count; i++)
            {
                if (!string.Equals(requiredServerCore[i].NormalizedId, clientCore[i].NormalizedId, StringComparison.OrdinalIgnoreCase))
                {
                    report.CoreOrderMismatch = true;
                    report.OrderDiffs.Add((
                        requiredServerCore[i],
                        i + 1,
                        localPositions.GetValueOrDefault(requiredServerCore[i].NormalizedId, -1)));
                }
            }
        }

        report.IsCompatible = report.BlockedMods.Count == 0
                              && report.MissingCoreMods.Count == 0
                              && report.ExtraCoreMods.Count == 0
                              && report.DifferentMods.Count == 0
                              && !report.CoreOrderMismatch;

        if (report.IsCompatible)
        {
            report.Summary = report.AllowedClientOnlyMods.Count > 0
                ? $"Core mods match ({requiredServerCore.Count}); {report.AllowedClientOnlyMods.Count} client-only UI/translation mods allowed."
                : $"All {requiredServerCore.Count} core mods match.";
        }
        else
        {
            var parts = new List<string>();
            if (report.BlockedMods.Count > 0)
                parts.Add($"已禁用模组 {report.BlockedMods.Count} 个（{string.Join("、", report.BlockedMods.Take(5).Select(m => $"{m.Name}({m.PackageId})"))}）");
            if (report.MissingCoreMods.Count > 0) parts.Add($"缺少 {report.MissingCoreMods.Count} 个");
            if (report.ExtraCoreMods.Count > 0) parts.Add($"多出 {report.ExtraCoreMods.Count} 个");
            if (report.DifferentMods.Count > 0) parts.Add($"版本或内容不同 {report.DifferentMods.Count} 个");
            if (report.CoreOrderMismatch) parts.Add("加载顺序不同或重复启用");
            report.Summary = "模组策略校验未通过：" + string.Join("，", parts) + "。";
        }

        return report;
    }

    /// <summary>
    /// Builds a target active mod list that aligns all server CoreContent mods in exact server order
    /// while preserving the player's own allowed non-blocked client-only UI/localization mods at the end.
    /// </summary>
    public static List<string> BuildAlignedModList(
        IReadOnlyList<ModDescriptor> serverMods,
        IReadOnlyList<ModDescriptor> currentClientMods,
        ModPolicyConfig policy)
    {
        var aligned = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (serverMods.Count == 0)
        {
            foreach (var mod in currentClientMods.OrderBy(m => m.LoadOrderIndex))
            {
                if (!policy.IsBlocked(mod.PackageId) && seen.Add(mod.NormalizedId))
                    aligned.Add(mod.NormalizedId);
            }
            if (seen.Add("rimsphere.multiplayer"))
                aligned.Add("rimsphere.multiplayer");
            return aligned;
        }

        foreach (var mod in serverMods.Where(m => !IsClientOptional(m, policy) && !policy.IsBlocked(m.PackageId)).OrderBy(m => m.LoadOrderIndex))
        {
            if (seen.Add(mod.NormalizedId))
                aligned.Add(mod.NormalizedId);
        }

        // Keep rimsphere itself and any user's allowed non-blocked client-only UI/translation mods.
        foreach (var mod in currentClientMods.OrderBy(m => m.LoadOrderIndex))
        {
            if (IsClientOptional(mod, policy) && !policy.IsBlocked(mod.PackageId) && seen.Add(mod.NormalizedId))
                aligned.Add(mod.NormalizedId);
        }

        if (seen.Add("rimsphere.multiplayer"))
            aligned.Add("rimsphere.multiplayer");

        return aligned;
    }
}
