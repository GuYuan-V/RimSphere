using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using RimSphere.Protocol;

namespace CoopDesk;

public enum ModLaunchMode
{
    LastFixed = 0,
    CoreOnly = 1,
    AllMods = 2,
    Minimal = 3
}

public sealed record ModProfilePreview(
    ModLaunchMode Mode,
    IReadOnlyList<string> ActiveIds,
    int TotalDailyCount,
    int FilteredCount,
    int AddedDependenciesCount,
    string SummaryText,
    string TooltipText);

public sealed record InstalledModInfo(
    string PackageId,
    string Name,
    string RootPath,
    IReadOnlyList<string> Dependencies,
    bool HasAssemblies,
    bool HasDefs,
    bool HasPatches,
    bool HasOnlyVisualDefs);

public static class ModProfileBuilder
{
    public static readonly string LastFixedPresetFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RimSphere", "CoopLab", "last-fixed-mods.txt");

    // Default last-repaired focused preset (33 verified mods + RimSphere).
    // Users or future fix runs can override via %LOCALAPPDATA%\RimSphere\CoopLab\last-fixed-mods.txt.
    public static readonly string[] DefaultLastFixedIds =
    [
        "brrainz.harmony",
        "ludeon.rimworld",
        "ludeon.rimworld.royalty",
        "ludeon.rimworld.ideology",
        "ludeon.rimworld.biotech",
        "ludeon.rimworld.anomaly",
        "ludeon.rimworld.odyssey",
        "oskarpotocki.vanillafactionsexpanded.core",
        "unlimitedhugs.hugslib",
        "unlimitedhugs.allowtool",
        "ferny.progressionammunition",
        "chaoticenrico.researchpapers",
        "morton.retextureresearchpaperstechlevels",
        "lazyfridaystudio.uirethemed.core",
        "lazyfridaystudio.uirethemed.work",
        "lazyfridaystudio.uirethemed.wildlife",
        "lazyfridaystudio.uirethemed.notifications",
        "mehni.numbers",
        "woolyung.dotheritualsyourselves",
        "memegoddess.giddyup",
        "ferny.characterdevelopment",
        "tikubonn.corpsetab",
        "orion.hospitality",
        "akaster.equalmilking",
        "cruesoe.semirandompfork.continued",
        "pb3n.simplewarrants",
        "yokai.todolist",
        "zhuma.geneledger",
        "oskarpotocki.vfe.empire",
        "astryl.modernempiretab",
        "kechna.pausesettlementsfix",
        "yancy.factiongearcustomizer",
        "dubwise.dubsmintmenus",
        "rimsphere.multiplayer"
    ];

    private static readonly HashSet<string> AlwaysKeepIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "brrainz.harmony",
        "ludeon.rimworld",
        "rimsphere.multiplayer",
        "unlimitedhugs.hugslib",
        "oskarpotocki.vanillafactionsexpanded.core",
        "zetrith.prepatcher",
        "adaptive.storage.framework",
        "erdelf.humanoidalienraces"
    };

    private static readonly HashSet<string> VisualOnlyDefRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "HairDef", "BeardDef", "TattooDef", "StyleItemDef", "SoundDef", "SongDef",
        "ColorDef", "HeadTypeDef", "ShaderTypeDef", "ApparelLayerDef", "BodyTypeDef",
        "SkinColorDef", "GraphicDef", "FleshTypeDef", "StyleItemCategoryDef", "RulePackDef"
    };

    private static readonly string[] TranslationIdSuffixes =
    [
        ".zh", ".cn", ".chinese", ".translation", ".lang", "_zh", "_cn", ".zhtw", ".zhcn"
    ];

    private static readonly Regex TranslationNameRegex = new(
        @"汉化|简体中文|简中|繁中|繁体中文|中文翻译|\b(chinese\s+translation|zh[-_]?cn|translation\s+pack|simplified\s+chinese|traditional\s+chinese)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Strict token / word-boundary matching so gameplay mods like "helpmebuild",
    // "getoutofmychair", "foxesnosuicide", or "rimdeed" are NEVER mistakenly excluded.
    private static readonly HashSet<string> UiOrCosmeticIdTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "retexture", "retextures", "reskin", "texture", "textures", "cleantextures",
        "facial", "hair", "hairs", "beard", "beards", "tattoo", "tattoos",
        "cosmetic", "cosmetics", "aesthetic", "aesthetics",
        "portrait", "portraits", "dynamicportrait",
        "hud", "rimhud", "ui", "gui", "minimap", "camera", "camera+",
        "tooltip", "tooltips", "icon", "icons", "font", "fonts",
        "music", "bgm", "sfx", "sound", "sounds", "audio",
        "moodbar", "bubbles", "heatmap", "rethemed", "theme", "themes",
        "uiscale", "freeuiscaling", "prettyui", "modernui", "omnitab"
    };

    private static readonly Regex UiOrCosmeticNameRegex = new(
        @"\b(retexture|retextures|reskin|hd\s+textures?|clean\s+textures?|textures?|facial\s+animation|gradient\s+hair|hair\s+pack|hairs?|beards?|tattoos?|cosmetics?|aesthetics?|portraits?|rimhud|hud|ui\s+overhaul|ui\s+scaling|prettyui|modernui|minimap|camera\+|tooltip|tooltips|icons?|fonts?|music|bgm|sfx|sound\s+pack|audio|mood\s+bar|speech\s+bubbles|interaction\s+bubbles|heat\s+map|map\s+preview|faction\s+lens|omni\s+tab|rethemed|theme|mod\s+options\s+sort|dubs\s+performance\s+analyzer)\b|美化|重绘|贴图|纹理|材质|发型|捏脸|表情|头像|界面美化|音乐|音效|字体|加载画面",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string NormalizePackageId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return string.Empty;
        string s = id.Trim().ToLowerInvariant();
        if (s.EndsWith("_steam", StringComparison.Ordinal)) s = s[..^6];
        else if (s.EndsWith("_copy", StringComparison.Ordinal)) s = s[..^5];
        return s;
    }

    public static string ModeDisplayName(ModLaunchMode mode) => mode switch
    {
        ModLaunchMode.LastFixed => "精简清单",
        ModLaunchMode.CoreOnly => "核心模组",
        ModLaunchMode.AllMods => "全部模组",
        ModLaunchMode.Minimal => "仅本体",
        _ => "精简清单"
    };

    public static ModProfilePreview BuildPreview(ModLaunchMode mode, string gameDir, string dailyConfigDir)
    {
        string dailyPath = Path.Combine(dailyConfigDir, "ModsConfig.xml");
        var dailyRaw = File.Exists(dailyPath) ? ReadActiveIds(File.ReadAllBytes(dailyPath)) : [];

        if (mode == ModLaunchMode.Minimal)
        {
            string[] minimal = ["brrainz.harmony", "ludeon.rimworld", "rimsphere.multiplayer"];
            return new ModProfilePreview(
                mode, minimal, dailyRaw.Length, Math.Max(0, dailyRaw.Length - minimal.Length), 0,
                $"预计 {minimal.Length} 项（极速启动）",
                "仅启用 Harmony、游戏本体与星环共境，适合快速验证联机底层。");
        }

        if (mode == ModLaunchMode.AllMods)
        {
            return new ModProfilePreview(
                mode, dailyRaw, dailyRaw.Length, 0, 0,
                dailyRaw.Length == 0 ? "未找到日常模组配置" : $"预计 {dailyRaw.Length} 项（完整配置）",
                "完整载入你日常配置中的全部模组。");
        }

        var installed = ScanInstalledMods(gameDir);

        if (mode == ModLaunchMode.LastFixed)
        {
            var presetIds = LoadLastFixedIds();
            var filtered = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Preserve relative order from daily config first if present, otherwise preset order.
            var presetSet = new HashSet<string>(presetIds.Select(NormalizePackageId), StringComparer.OrdinalIgnoreCase);
            var dailyOrder = dailyRaw
                .Select((id, idx) => (Norm: NormalizePackageId(id), Id: id.Trim().ToLowerInvariant(), idx))
                .GroupBy(x => x.Norm, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

            foreach (var raw in presetIds)
            {
                string norm = NormalizePackageId(raw);
                if (string.IsNullOrEmpty(norm)) continue;
                bool exists = norm.StartsWith("ludeon.rimworld", StringComparison.OrdinalIgnoreCase) ||
                              installed.ContainsKey(norm);
                if (!exists) continue;
                string pick = dailyOrder.TryGetValue(norm, out var dId) ? dId : norm;
                if (seen.Add(norm)) filtered.Add(pick);
            }

            if (seen.Add("rimsphere.multiplayer")) filtered.Add("rimsphere.multiplayer");

            int addedDeps = EnsureDependencies(filtered, installed, dailyOrder, out var finalIds);
            finalIds = OrderLikeDaily(finalIds, dailyRaw);

            string srcLabel = File.Exists(LastFixedPresetFile) ? "自定义预设" : "默认精简清单";
            return new ModProfilePreview(
                mode, finalIds, dailyRaw.Length, Math.Max(0, dailyRaw.Length - finalIds.Count), addedDeps,
                $"预计 {finalIds.Count} 项（{srcLabel}）",
                $"仅启用精简清单中的模组（{finalIds.Count} 项，自动补齐 {addedDeps} 个前置依赖），双开更流畅。\n可在 {LastFixedPresetFile} 自定义清单。");
        }

        // ModLaunchMode.CoreOnly: exclude pure UI, retexture, cosmetic, audio, and translation-only mods.
        if (dailyRaw.Length == 0)
        {
            return new ModProfilePreview(
                mode, [], 0, 0, 0,
                "未找到日常模组配置",
                "请先在游戏内启用需要测试的模组后再使用核心模组过滤。");
        }

        var keptNorms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keptIds = new List<string>();
        var dailyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int excludedCount = 0;

        foreach (string raw in dailyRaw)
        {
            string id = raw.Trim().ToLowerInvariant();
            string norm = NormalizePackageId(id);
            dailyMap.TryAdd(norm, id);

            if (AlwaysKeepIds.Contains(norm) ||
                norm.StartsWith("ludeon.rimworld", StringComparison.OrdinalIgnoreCase) ||
                ModPolicyEvaluator.RequiresSharedGameplay(norm))
            {
                if (keptNorms.Add(norm)) keptIds.Add(id);
                continue;
            }

            if (!installed.TryGetValue(norm, out var info))
            {
                // Unknown local path: keep conservatively so we don't drop a real gameplay mod.
                if (keptNorms.Add(norm)) keptIds.Add(id);
                continue;
            }

            if (IsUiOrCosmeticMod(info))
            {
                excludedCount++;
                continue;
            }

            if (keptNorms.Add(norm)) keptIds.Add(id);
        }

        if (keptNorms.Add("rimsphere.multiplayer"))
            keptIds.Add("rimsphere.multiplayer");

        int coreAddedDeps = EnsureDependencies(keptIds, installed, dailyMap, out var coreFinalIds);
        coreFinalIds = OrderLikeDaily(coreFinalIds, dailyRaw);
        int finalFiltered = Math.Max(0, dailyRaw.Length - coreFinalIds.Count);

        return new ModProfilePreview(
            mode, coreFinalIds, dailyRaw.Length, finalFiltered, coreAddedDeps,
            $"预计 {coreFinalIds.Count} / {dailyRaw.Length} 项（已精简 {finalFiltered} 项）",
            $"自动从日常配置排除 UI、美化、重绘贴图、发型捏脸、音效音乐与纯汉化包共 {excludedCount} 项，并自动保回 {coreAddedDeps} 个必需前置依赖，保留原始加载顺序。");
    }

    public static byte[] BuildModsConfigXml(ModLaunchMode mode, string gameDir, string dailyConfigDir, out ModProfilePreview preview)
    {
        preview = BuildPreview(mode, gameDir, dailyConfigDir);
        if (mode == ModLaunchMode.AllMods)
        {
            string dailyPath = Path.Combine(dailyConfigDir, "ModsConfig.xml");
            if (!File.Exists(dailyPath))
                throw new InvalidOperationException("未找到日常 ModsConfig.xml。");
            var raw = File.ReadAllBytes(dailyPath);
            var ids = ReadActiveIds(raw);
            if (!ids.Contains("rimsphere.multiplayer", StringComparer.OrdinalIgnoreCase) ||
                !ids.Contains("brrainz.harmony", StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("日常配置缺少星环共境或 Harmony。");
            return raw;
        }

        if (preview.ActiveIds.Count == 0)
            throw new InvalidOperationException($"「{ModeDisplayName(mode)}」模式下没有可启用的模组，请检查游戏目录或日常配置。");

        string version = "1.7.5041 rev1065";
        string[] expansions =
        [
            "ludeon.rimworld.royalty",
            "ludeon.rimworld.ideology",
            "ludeon.rimworld.biotech",
            "ludeon.rimworld.anomaly",
            "ludeon.rimworld.odyssey"
        ];

        string sourcePath = Path.Combine(dailyConfigDir, "ModsConfig.xml");
        if (File.Exists(sourcePath))
        {
            try
            {
                var doc = XDocument.Load(sourcePath);
                var v = doc.Root?.Element("version")?.Value?.Trim();
                if (!string.IsNullOrEmpty(v)) version = v;
                var exps = doc.Root?.Element("knownExpansions")?.Elements("li")
                    .Select(x => x.Value.Trim()).Where(x => x.Length > 0).ToArray();
                if (exps is { Length: > 0 }) expansions = exps;
            }
            catch { }
        }

        var resultDoc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("ModsConfigData",
                new XElement("version", version),
                new XElement("activeMods", preview.ActiveIds.Select(id => new XElement("li", id))),
                new XElement("knownExpansions", expansions.Select(id => new XElement("li", id)))));

        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
            resultDoc.Save(writer);
        return ms.ToArray();
    }

    public static bool IsUiOrCosmeticMod(InstalledModInfo info)
    {
        string norm = NormalizePackageId(info.PackageId);
        if (AlwaysKeepIds.Contains(norm) ||
            norm.StartsWith("ludeon.rimworld", StringComparison.OrdinalIgnoreCase) ||
            ModPolicyEvaluator.RequiresSharedGameplay(norm))
            return false;

        // 1. Translation-only / language packs (without custom gameplay assemblies).
        bool isTransId = TranslationIdSuffixes.Any(suf => norm.EndsWith(suf, StringComparison.OrdinalIgnoreCase));
        if ((isTransId || TranslationNameRegex.IsMatch(info.Name)) && !info.HasAssemblies)
            return true;

        // 2. Pure texture / sound / language packs (no Assemblies, no Defs, no Patches).
        if (!info.HasAssemblies && !info.HasDefs && !info.HasPatches)
            return true;

        // 3. Visual-only Def packs (no Assemblies, no Patches, and Defs only define Hair/Beard/Tattoo/Sound/etc.).
        if (!info.HasAssemblies && !info.HasPatches && info.HasDefs && info.HasOnlyVisualDefs)
            return true;

        // 4. Tokenized UI / retexture / cosmetic / audio match on packageId or word-boundary name.
        string[] tokens = norm.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        foreach (string t in tokens)
        {
            if (UiOrCosmeticIdTokens.Contains(t))
                return true;
        }

        if (UiOrCosmeticNameRegex.IsMatch(info.Name))
            return true;

        return false;
    }

    public static int EnsureDependencies(
        IEnumerable<string> initialIds,
        IReadOnlyDictionary<string, InstalledModInfo> installed,
        IReadOnlyDictionary<string, string> preferredIdMap,
        out List<string> result)
    {
        result = [];
        var keptNorms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        int added = 0;

        foreach (string raw in initialIds)
        {
            string id = raw.Trim().ToLowerInvariant();
            string norm = NormalizePackageId(id);
            if (string.IsNullOrEmpty(norm) || !keptNorms.Add(norm)) continue;
            result.Add(id);
            queue.Enqueue(norm);
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!installed.TryGetValue(cur, out var info)) continue;
            foreach (string rawDep in info.Dependencies)
            {
                string depNorm = NormalizePackageId(rawDep);
                if (string.IsNullOrEmpty(depNorm) || keptNorms.Contains(depNorm)) continue;
                bool available = depNorm.StartsWith("ludeon.rimworld", StringComparison.OrdinalIgnoreCase) ||
                                 installed.ContainsKey(depNorm);
                if (!available) continue;
                keptNorms.Add(depNorm);
                string depId = preferredIdMap.TryGetValue(depNorm, out var p) ? p : depNorm;
                result.Add(depId);
                queue.Enqueue(depNorm);
                added++;
            }
        }

        return added;
    }

    private static List<string> OrderLikeDaily(List<string> ids, string[] dailyRaw)
    {
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < dailyRaw.Length; i++)
            order.TryAdd(NormalizePackageId(dailyRaw[i]), i);

        return ids
            .OrderBy(id =>
            {
                string norm = NormalizePackageId(id);
                if (order.TryGetValue(norm, out int idx)) return idx;
                if (norm == "brrainz.harmony") return -100;
                if (norm == "ludeon.rimworld") return -90;
                if (norm.StartsWith("ludeon.rimworld.", StringComparison.OrdinalIgnoreCase)) return -80;
                if (norm == "rimsphere.multiplayer") return int.MaxValue;
                return int.MaxValue - 1;
            })
            .ThenBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string[] LoadLastFixedIds()
    {
        try
        {
            if (File.Exists(LastFixedPresetFile))
            {
                var custom = File.ReadAllLines(LastFixedPresetFile)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith('#'))
                    .ToArray();
                if (custom.Length > 0) return custom;
            }
        }
        catch { }
        return DefaultLastFixedIds;
    }

    public static string[] ReadActiveIds(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            return XDocument.Load(reader).Element("ModsConfigData")?.Element("activeMods")?.Elements("li")
                .Select(x => x.Value.Trim()).Where(x => x.Length > 0).ToArray() ?? [];
        }
        catch { return []; }
    }

    private static Dictionary<string, InstalledModInfo> ScanInstalledMods(string gameDir)
    {
        var result = new Dictionary<string, InstalledModInfo>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(gameDir)) return result;

        var searchRoots = new List<string>
        {
            Path.Combine(gameDir, "Data"),
            Path.Combine(gameDir, "Mods")
        };

        try
        {
            string workshop = Path.GetFullPath(Path.Combine(gameDir, "..", "..", "workshop", "content", "294100"));
            if (Directory.Exists(workshop)) searchRoots.Add(workshop);
        }
        catch { }

        foreach (string root in searchRoots)
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root); }
            catch { continue; }

            foreach (string dir in dirs)
            {
                if (string.Equals(Path.GetFileName(dir), "RimSphereLocalProbe", StringComparison.OrdinalIgnoreCase))
                    continue;
                string aboutPath = Path.Combine(dir, "About", "About.xml");
                if (!File.Exists(aboutPath)) continue;
                try
                {
                    var doc = XDocument.Load(aboutPath);
                    var meta = doc.Root;
                    if (meta == null) continue;
                    string pkgId = meta.Element("packageId")?.Value?.Trim() ?? string.Empty;
                    string norm = NormalizePackageId(pkgId);
                    if (string.IsNullOrEmpty(norm) || result.ContainsKey(norm)) continue;
                    string name = meta.Element("name")?.Value?.Trim() ?? pkgId;
                    var deps = ParseDependencies(meta);
                    InspectContentFolders(dir, out bool hasDll, out bool hasDefs, out bool hasPatches, out bool onlyVisualDefs);
                    result[norm] = new InstalledModInfo(pkgId, name, dir, deps, hasDll, hasDefs, hasPatches, onlyVisualDefs);
                }
                catch { }
            }
        }

        return result;
    }

    private static List<string> ParseDependencies(XElement meta)
    {
        var deps = new List<string>();
        void ReadNode(XElement? container)
        {
            if (container == null) return;
            foreach (var li in container.Elements("li"))
            {
                string? depId = li.Element("packageId")?.Value?.Trim();
                if (!string.IsNullOrEmpty(depId)) deps.Add(depId);
            }
        }

        ReadNode(meta.Element("modDependencies"));
        var byVer = meta.Element("modDependenciesByVersion");
        if (byVer != null)
        {
            ReadNode(byVer.Element("v1.7"));
            if (byVer.Element("v1.7") == null)
                ReadNode(byVer.Element("v1.6"));
        }
        return deps;
    }

    // Inspect content folders for loadable packages.
    private static void InspectContentFolders(
        string modRoot,
        out bool hasDll,
        out bool hasDefs,
        out bool hasPatches,
        out bool onlyVisualDefs)
    {
        hasDll = false;
        hasDefs = false;
        hasPatches = false;
        bool sawDefFile = false;
        bool sawNonVisualDef = false;

        string[] subs = ["", "Common", "1.7", "v1.7", "1.6", "v1.6"];
        foreach (string sub in subs)
        {
            string baseDir = sub.Length == 0 ? modRoot : Path.Combine(modRoot, sub);
            if (!Directory.Exists(baseDir)) continue;

            if (!hasDll)
            {
                string asmDir = Path.Combine(baseDir, "Assemblies");
                if (Directory.Exists(asmDir))
                {
                    try { hasDll = Directory.EnumerateFiles(asmDir, "*.dll", SearchOption.AllDirectories).Any(); }
                    catch { hasDll = true; }
                }
            }

            if (!hasPatches)
            {
                string patchDir = Path.Combine(baseDir, "Patches");
                if (Directory.Exists(patchDir))
                {
                    try { hasPatches = Directory.EnumerateFiles(patchDir, "*.xml", SearchOption.AllDirectories).Any(); }
                    catch { hasPatches = true; }
                }
            }

            string defDir = Path.Combine(baseDir, "Defs");
            if (Directory.Exists(defDir))
            {
                try
                {
                    int inspected = 0;
                    foreach (string xml in Directory.EnumerateFiles(defDir, "*.xml", SearchOption.AllDirectories))
                    {
                        hasDefs = true;
                        sawDefFile = true;
                        if (hasDll || hasPatches || sawNonVisualDef || inspected >= 12) break;
                        inspected++;
                        try
                        {
                            using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                            var xdoc = XDocument.Load(reader);
                            var defsRoot = xdoc.Root;
                            if (defsRoot == null) continue;
                            foreach (var el in defsRoot.Elements())
                            {
                                if (!VisualOnlyDefRoots.Contains(el.Name.LocalName))
                                {
                                    sawNonVisualDef = true;
                                    break;
                                }
                            }
                        }
                        catch { sawNonVisualDef = true; }
                    }
                }
                catch { hasDefs = true; sawNonVisualDef = true; }
            }
        }

        onlyVisualDefs = sawDefFile && !sawNonVisualDef;
    }
}
