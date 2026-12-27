using RimSphere.Protocol;
using Verse;

namespace RimSphere.Client;

/// <summary>
/// Inspects RimWorld 1.7 active mods on disk to accurately classify Official DLC, CoreContent,
/// and ClientOptional (pure translation / pure texture-audio / allowlisted UI) mods.
/// Never touches or transmits private Mod_*.xml settings files.
/// </summary>
public static class MultiModScanner
{
    public static List<ModDescriptor> CaptureActiveMods(ModPolicyConfig? policy = null)
    {
        policy ??= BuildEffectivePolicy();
        var list = new List<ModDescriptor>();
        int idx = 0;

        foreach (ModMetaData mod in ModsConfig.ActiveModsInLoadOrder)
        {
            if (mod == null) continue;
            string? contentId = mod.Official ? null : Compat.ModContentIndex.Get(mod.PackageId ?? "");
            ModCategory category = ClassifyMod(mod, policy, contentId);
            ulong workshopId = 0;
            try
            {
                var pfid = mod.GetPublishedFileId();
                workshopId = pfid.m_PublishedFileId;
            }
            catch
            {
            }

            list.Add(new ModDescriptor
            {
                PackageId = mod.PackageId ?? string.Empty,
                Name = mod.Name ?? mod.PackageId ?? "Unknown",
                Version = mod.ModVersion ?? string.Empty,
                ContentId = category == ModCategory.CoreContent ? contentId ?? "" : "",
                WorkshopId = workshopId,
                Category = category,
                LoadOrderIndex = idx++
            });
        }

        return list;
    }

    public static ModPolicyConfig BuildEffectivePolicy()
    {
        var policy = new ModPolicyConfig();
        if (RimSphereMod.Compat != null)
        {
            foreach (string extra in RimSphereMod.Compat.ExtraClientOptionalMods)
                policy.ClientOptionalAllowlist.Add(extra);
        }
        return policy;
    }

    private static ModCategory ClassifyMod(ModMetaData mod, ModPolicyConfig policy, string? contentId)
    {
        string pkgId = (mod.PackageId ?? string.Empty).Trim().ToLowerInvariant();
        if (mod.Official || pkgId.StartsWith("ludeon.rimworld", StringComparison.OrdinalIgnoreCase))
            return ModCategory.OfficialDlc;

        if (pkgId == "ceteam.combatextended") return ModCategory.CoreContent;
        if (policy.ClientOptionalAllowlist.Contains(pkgId))
            return ModCategory.ClientOptional;
        if (contentId != null)
            return contentId.Length == 0 ? ModCategory.ClientOptional : ModCategory.CoreContent;

        // Filesystem heuristic: if a mod has NO Defs, NO Patches, and NO Assemblies (.dll),
        // it is a pure translation / texture / sound pack and safe to treat as ClientOptional!
        try
        {
            string root = mod.RootDir.FullName;
            if (!HasGameplayContentOnDisk(root))
                return ModCategory.ClientOptional;
        }
        catch
        {
            // Conservative fallback: if disk inspection fails, treat as CoreContent.
        }

        return ModCategory.CoreContent;
    }

    private static bool HasGameplayContentOnDisk(string rootDir)
    {
        if (!Directory.Exists(rootDir)) return true;

        string[] candidateRoots =
        {
            rootDir,
            Path.Combine(rootDir, "Common"),
            Path.Combine(rootDir, "1.7"),
            Path.Combine(rootDir, "v1.7")
        };

        foreach (string dir in candidateRoots)
        {
            if (!Directory.Exists(dir)) continue;

            if (HasAnyFile(Path.Combine(dir, "Defs"), "*.xml")) return true;
            if (HasAnyFile(Path.Combine(dir, "Patches"), "*.xml")) return true;
            if (HasAnyFile(Path.Combine(dir, "Assemblies"), "*.dll")) return true;
        }

        return false;
    }

    private static bool HasAnyFile(string dir, string pattern)
    {
        if (!Directory.Exists(dir)) return false;
        try
        {
            return Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories).Any();
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Backs up current ModsConfig.xml, aligns CoreContent mods to server order while preserving
    /// the player's own allowed ClientOptional UI/translation mods, and triggers a clean restart.
    /// </summary>
    public static bool TryBackupAndAlignCoreMods(
        IReadOnlyList<ModDescriptor> serverRequiredMods,
        out List<ModDescriptor> missingNotInstalled,
        out string error,
        IEnumerable<string>? blockedModIds = null)
    {
        missingNotInstalled = new List<ModDescriptor>();
        error = string.Empty;

        try
        {
            var policy = BuildEffectivePolicy();
            if (blockedModIds != null)
            {
                foreach (string id in blockedModIds)
                    if (!string.IsNullOrWhiteSpace(id)) policy.BlockedModIds.Add(id.Trim().ToLowerInvariant());
            }
            var installedById = ModLister.AllInstalledMods
                .GroupBy(m => m.PackageId.ToLowerInvariant())
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var req in serverRequiredMods.Where(m => !ModPolicyEvaluator.IsClientOptional(m, policy) && !policy.IsBlocked(m.PackageId)))
            {
                if (!installedById.ContainsKey(req.NormalizedId))
                    missingNotInstalled.Add(req);
            }

            if (missingNotInstalled.Count > 0)
            {
                error = $"Missing {missingNotInstalled.Count} required core mod(s). Subscribe/install them first.";
                return false;
            }

            // 1. Backup existing ModsConfig.xml safely (never touching Mod_*.xml settings).
            string configPath = GenFilePaths.ModsConfigFilePath;
            if (File.Exists(configPath))
            {
                string backupDir = Path.Combine(GenFilePaths.SaveDataFolderPath, "RimSphereModBackups");
                Directory.CreateDirectory(backupDir);
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                File.Copy(configPath, Path.Combine(backupDir, $"ModsConfig_{stamp}.xml"), overwrite: true);
            }

            // 2. Build aligned list preserving player's ClientOptional UI/localization mods while stripping blocked mods.
            var currentActive = CaptureActiveMods(policy);
            List<string> targetIds = ModPolicyEvaluator.BuildAlignedModList(serverRequiredMods, currentActive, policy);

            // Reset would automatically activate installed DLC ahead of Harmony.
            ModsConfig.SaveFromList(targetIds);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
