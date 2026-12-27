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
    public bool BlockDevMode { get; set; }
    public bool EnforceModPolicy { get; set; } = true;
    public bool RequireCoreLoadOrderMatch { get; set; } = true;
    public bool AutoAllowClientOptionalMods { get; set; } = true;
    public bool ExemptAdminsFromBlockedMods { get; set; } = true;
    public List<string> BlockedModIds { get; set; } = new();
    public List<string> ClientOptionalAllowlist { get; set; } = new();
    public int CoopJoinRejectCooldownSeconds { get; set; } = 30;
    public int NewColonyProtectionHours { get; set; } = 24;
    public int WarPrepMinutes { get; set; } = 15;
    public int RequiredModsCount { get; set; }
    public bool UpdateRequiredMods { get; set; }
    public List<ModDescriptor>? RequiredMods { get; set; }
}

public sealed class ModPolicyConfig
{
    public bool RequireCoreLoadOrderMatch { get; set; } = true;
    public bool AutoAllowClientOptionalMods { get; set; } = true;
    public bool ExemptAdminsFromBlockedMods { get; set; } = true;

    /// <summary>
    /// PackageIds (lowercase) explicitly banned for clients (e.g. cheat/god-mode mods like palpha.godhands).
    /// </summary>
    public HashSet<string> BlockedModIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// PackageIds (lowercase) explicitly allowed to differ between server and clients.
    /// Pre-populated with common safe UI / translation / camera QoL mods; server admins can customize.
    /// </summary>
    public HashSet<string> ClientOptionalAllowlist { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "rimsphere.multiplayer",
        "brrainz.cameraplus",
        "jaxe.rimhud",
        "dubwise.dubsmintmenus",
        "dubwise.dubsmintminimap",
        "fluffy.modmanager",
        "mehni.numbers",
        "owlchemist.toggleableoverlays",
        "rodion.followcam",
        "targhetti.showdrafteesweapon",
        "andery233xj.mod.chinesetranslation"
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

    public bool IsBlocked(string packageId) =>
        !string.IsNullOrWhiteSpace(packageId) && BlockedModIds.Contains(packageId.Trim());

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
    public List<ModDescriptor> AllowedClientOnlyMods { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
}

public static class ModPolicyEvaluator
{
    public static bool IsClientOptional(ModDescriptor mod, ModPolicyConfig policy)
    {
        if (mod.Category == ModCategory.OfficialDlc || mod.NormalizedId == "ceteam.combatextended") return false;
        if (mod.Category == ModCategory.CoreContent && !string.IsNullOrEmpty(mod.ContentId) &&
            !policy.ClientOptionalAllowlist.Contains(mod.NormalizedId)) return false;
        if (policy.IsAllowlisted(mod.PackageId)) return true;
        return policy.AutoAllowClientOptionalMods && mod.Category == ModCategory.ClientOptional;
    }

    public static ModCompatibilityReport Evaluate(
        IReadOnlyList<ModDescriptor> serverMods,
        IReadOnlyList<ModDescriptor> clientMods,
        ModPolicyConfig policy) => Evaluate(serverMods, clientMods, policy, isAdmin: false);

    /// <summary>
    /// Evaluates whether a client's active mod list is compatible with the server's required core mods
    /// and blocked-mod blacklist. Pure client UI/localization mods are transparently permitted unless blocked.
    /// </summary>
    public static ModCompatibilityReport Evaluate(
        IReadOnlyList<ModDescriptor> serverMods,
        IReadOnlyList<ModDescriptor> clientMods,
        ModPolicyConfig policy,
        bool isAdmin)
    {
        var report = new ModCompatibilityReport();

        if (!(isAdmin && policy.ExemptAdminsFromBlockedMods) && policy.BlockedModIds.Count > 0)
        {
            foreach (var mod in clientMods.OrderBy(m => m.LoadOrderIndex))
            {
                if (policy.IsBlocked(mod.PackageId))
                    report.BlockedMods.Add(mod);
            }
        }

        if (serverMods.Count == 0)
        {
            foreach (var mod in clientMods.OrderBy(m => m.LoadOrderIndex))
                if (IsClientOptional(mod, policy) && !policy.IsBlocked(mod.PackageId))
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

        if (!report.CoreOrderMismatch && policy.RequireCoreLoadOrderMatch && report.MissingCoreMods.Count == 0 && report.ExtraCoreMods.Count == 0)
        {
            for (int i = 0; i < requiredServerCore.Count; i++)
            {
                if (!string.Equals(requiredServerCore[i].NormalizedId, clientCore[i].NormalizedId, StringComparison.OrdinalIgnoreCase))
                {
                    report.CoreOrderMismatch = true;
                    break;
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
