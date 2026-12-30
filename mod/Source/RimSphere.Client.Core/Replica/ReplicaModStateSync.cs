using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld.Planet;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Generic read-only sync for standalone third-party quest/journal/progression/codex
/// GameComponents and WorldComponents. Zero hardcoded mod names, FNV-1a idle 0-byte dedup,
/// deep-entity rejection, cross-reference scrubbing to "null", and per-type circuit breaker.
/// </summary>
internal static class ReplicaModStateSync
{
    private static readonly AccessTools.FieldRef<ScribeSaver, Stream?> SaveStreamRef =
        AccessTools.FieldRefAccess<ScribeSaver, Stream?>("saveStream");
    private static readonly AccessTools.FieldRef<ScribeSaver, XmlWriter?> SaveWriterRef =
        AccessTools.FieldRefAccess<ScribeSaver, XmlWriter?>("writer");

    private static readonly Assembly VanillaAssembly = typeof(Game).Assembly;
    private static readonly Assembly SelfAssembly = typeof(RimSphereMod).Assembly;
    private static readonly Dictionary<Type, bool> EligibilityCache = new();
    private static readonly HashSet<Type> DisabledTypes = new();

    private static readonly string[] DomainKeywords =
    [
        "Quest", "Mission", "Bounty", "Contract", "Task", "Codex", "Journal",
        "Progression", "Achievement", "Milestone", "Objective", "Diary", "Lore",
        "Compendium", "Book"
    ];

    private static readonly string[] DeepEntityMarkers =
    [
        "Class=\"Verse.Pawn\"", "Class=\"Verse.Thing\"", "<pawn Class=", "<thing Class=", "<map Class="
    ];

    private static readonly Regex HostRefIdRegex = new(
        @"^(Thing|Pawn|Map|WorldObject|Faction|Lord|Zone|Bill|Quest|Corpse|MinifiedThing|Ideo|Area|StorageGroup|Hediff|Ability)_-?\d+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed class HostState
    {
        public readonly Dictionary<string, ulong> SentHashes = new(StringComparer.Ordinal);
        public int Cursor;
        public float NextCheckAt;
        public bool ForceRefresh;
    }

    private const float CheckIntervalSec = 3.0f;
    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();

    internal static void ForceNextCapture(Map? map)
    {
        if (map != null && HostStates.TryGetValue(map, out var state))
            state.ForceRefresh = true;
    }

    internal static void ResetHostMap(Map? map)
    {
        if (map != null)
            HostStates.Remove(map);
    }

    internal static bool IsEligibleModStateComponent(Type type)
    {
        if (EligibilityCache.TryGetValue(type, out bool cached))
            return cached && !DisabledTypes.Contains(type);

        bool eligible = false;
        try
        {
            bool isGameComp = typeof(GameComponent).IsAssignableFrom(type);
            bool isWorldComp = typeof(WorldComponent).IsAssignableFrom(type);
            if (type.IsClass && !type.IsAbstract && (isGameComp || isWorldComp) &&
                type.Assembly != VanillaAssembly && type.Assembly != SelfAssembly)
            {
                string name = type.Name;
                bool keywordMatch = false;
                for (int i = 0; i < DomainKeywords.Length; i++)
                {
                    if (name.IndexOf(DomainKeywords[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        keywordMatch = true;
                        break;
                    }
                }
                if (keywordMatch)
                {
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    var exposeMethod = type.GetMethod(nameof(IExposable.ExposeData), flags, null, Type.EmptyTypes, null);
                    eligible = exposeMethod != null &&
                               exposeMethod.DeclaringType != typeof(GameComponent) &&
                               exposeMethod.DeclaringType != typeof(WorldComponent);
                }
            }
        }
        catch
        {
            eligible = false;
        }

        EligibilityCache[type] = eligible;
        return eligible && !DisabledTypes.Contains(type);
    }

    internal static string? SanitizeXmlForReplica(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml) || xml.Length > ReplicaEnvironment.MaxModStateXmlLength)
            return null;

        for (int i = 0; i < DeepEntityMarkers.Length; i++)
        {
            if (xml.IndexOf(DeepEntityMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return null;
        }

        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            if (doc.DocumentElement == null)
                return null;

            ScrubNodeReferences(doc.DocumentElement);

            using var sw = new StringWriter();
            var settings = new XmlWriterSettings
            {
                Indent = false,
                OmitXmlDeclaration = false,
                CloseOutput = true
            };
            using (var xw = XmlWriter.Create(sw, settings))
                doc.WriteTo(xw);

            string clean = sw.ToString();
            return clean.Length <= ReplicaEnvironment.MaxModStateXmlLength ? clean : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ScrubNodeReferences(XmlNode node)
    {
        if (!node.HasChildNodes) return;
        if (node.ChildNodes.Count == 1 && node.FirstChild is XmlText textNode)
        {
            string trimmed = textNode.Value?.Trim() ?? string.Empty;
            if (trimmed.Length > 0 && HostRefIdRegex.IsMatch(trimmed))
                textNode.Value = "null";
            return;
        }
        for (int i = 0; i < node.ChildNodes.Count; i++)
            ScrubNodeReferences(node.ChildNodes[i]!);
    }

    private static ulong HashFnv1a(string text)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < text.Length; i++)
        {
            h ^= text[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    // Gather map state at the channel's sampling interval.
    internal static List<ReplicaModMapComponent>? Capture(Map map, bool initial, float now)
    {
        if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map) ||
            ReplicaClientManager.ShouldIsolatePureCoopReplica || !map.IsPlayerHome ||
            Scribe.mode != LoadSaveMode.Inactive)
            return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        if (!initial && !state.ForceRefresh && now < state.NextCheckAt)
            return null;
        // A second viewer also needs the unchanged tail of a multipage journal.
        // Keep the cursor moving even on refresh, so busy early entries cannot
        // starve later world components.
        if (initial || state.ForceRefresh) state.SentHashes.Clear();
        state.NextCheckAt = now + CheckIntervalSec;
        state.ForceRefresh = false;

        List<ReplicaModMapComponent>? output = null;

        var game = Current.Game?.components;
        var world = Find.World?.components;
        int games = game?.Count ?? 0, total = games + (world?.Count ?? 0);
        for (int checkedCount = 0; checkedCount < total; checkedCount++)
        {
            if ((output?.Count ?? 0) >= ReplicaEnvironment.MaxModStateComponents) break;
            int i = state.Cursor % total;
            state.Cursor = (i + 1) % total;
            IExposable? comp = i < games ? game![i] : world![i - games];
            if (comp == null) continue;
            var type = comp.GetType();
            string? fullName = type.FullName;
            if (string.IsNullOrEmpty(fullName) || !IsEligibleModStateComponent(type))
                continue;

            string key = (i < games ? "G:" : "W:") + fullName;
            if (key.Length > ReplicaEnvironment.MaxDefNameLength)
                continue;

            string? rawXml = TrySaveToMemoryXml(comp, type);
            if (rawXml == null) continue;
            string? cleanXml = SanitizeXmlForReplica(rawXml);
            if (cleanXml == null)
            {
                DisabledTypes.Add(type);
                RimSphereLog.Info("REPLICA", $"已跳过含深层实体存档的第三方状态组件：{fullName}");
                continue;
            }

            ulong hash = HashFnv1a(cleanXml);
            if (state.SentHashes.TryGetValue(key, out ulong prevHash) && prevHash == hash)
                continue;

            state.SentHashes[key] = hash;
            output ??= new List<ReplicaModMapComponent>(2);
            output.Add(new ReplicaModMapComponent(key, cleanXml));
        }
        return output;
    }

    internal static void Apply(Map map, List<ReplicaModMapComponent>? items)
    {
        if (items == null || items.Count == 0 || map == null || map.Disposed ||
            !ReplicaClientManager.ShouldIsolatePureCoopReplica || !ReplicaClientManager.IsReplicaMap(map) ||
            Scribe.mode != LoadSaveMode.Inactive)
            return;

        for (int i = 0; i < items.Count; i++)
        {
            var dto = items[i];
            if (string.IsNullOrEmpty(dto.TypeName) || dto.TypeName.Length < 3) continue;
            string? cleanXml = SanitizeXmlForReplica(dto.XmlPayload);
            if (cleanXml == null) continue;

            IExposable? target = null;
            if (dto.TypeName.StartsWith("G:", StringComparison.Ordinal) && Current.Game?.components != null)
            {
                string fullName = dto.TypeName[2..];
                for (int c = 0; c < Current.Game.components.Count; c++)
                {
                    var comp = Current.Game.components[c];
                    if (comp != null && string.Equals(comp.GetType().FullName, fullName, StringComparison.Ordinal))
                    {
                        target = comp;
                        break;
                    }
                }
            }
            else if (dto.TypeName.StartsWith("W:", StringComparison.Ordinal) && Find.World?.components != null)
            {
                string fullName = dto.TypeName[2..];
                for (int c = 0; c < Find.World.components.Count; c++)
                {
                    var comp = Find.World.components[c];
                    if (comp != null && string.Equals(comp.GetType().FullName, fullName, StringComparison.Ordinal))
                    {
                        target = comp;
                        break;
                    }
                }
            }

            if (target == null || !IsEligibleModStateComponent(target.GetType()))
                continue;

            TryLoadFromMemoryXml(target, cleanXml);
        }
    }

    private static string? TrySaveToMemoryXml(IExposable comp, Type type)
    {
        if (Scribe.mode != LoadSaveMode.Inactive) return null;
        try
        {
            using var ms = new MemoryStream(1024);
            var settings = new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(false),
                Indent = false,
                OmitXmlDeclaration = false,
                CloseOutput = false
            };
            using var xw = XmlWriter.Create(ms, settings);

            Scribe.mode = LoadSaveMode.Saving;
            SaveStreamRef(Scribe.saver) = ms;
            SaveWriterRef(Scribe.saver) = xw;
            xw.WriteStartDocument();
            Scribe.saver.EnterNode("c");
            comp.ExposeData();
            Scribe.saver.FinalizeSaving();
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (Exception ex)
        {
            DisabledTypes.Add(type);
            try { Scribe.ForceStop(); } catch { }
            Log.WarningOnce($"[RimSphere] 跳过异常第三方状态组件 {type.FullName}：{ex.Message}",
                508950 + (type.FullName?.GetHashCode() ?? 0));
            return null;
        }
    }

    private static void TryLoadFromMemoryXml(IExposable comp, string xml)
    {
        if (Scribe.mode != LoadSaveMode.Inactive) return;
        Type type = comp.GetType();
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            if (doc.DocumentElement == null) return;

            // Follow ScribeExtractor's load order for this existing root instance.
            // Even null references and empty lists are keyed by parent and path.
            Scribe.mode = LoadSaveMode.LoadingVars;
            Scribe.loader.crossRefs.RegisterForCrossRefResolve(comp);
            Scribe.loader.curParent = comp;
            Scribe.loader.curPathRelToParent = null;
            Scribe.loader.curXmlParent = doc.DocumentElement;
            comp.ExposeData();
            Scribe.loader.initer.RegisterForPostLoadInit(comp);
            Scribe.loader.FinalizeLoading();
        }
        catch (Exception ex)
        {
            DisabledTypes.Add(type);
            try { Scribe.ForceStop(); } catch { }
            Log.WarningOnce($"[RimSphere] 应用第三方状态组件失败 {type.FullName}：{ex.Message}",
                509950 + (type.FullName?.GetHashCode() ?? 0));
        }
    }
}
