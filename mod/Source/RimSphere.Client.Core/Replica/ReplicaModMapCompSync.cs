using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using HarmonyLib;
using RimSphere.Protocol;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Generic value-only state sync for third-party visual MapComponents (e.g. shield domes,
/// magic circles, area overlays) that override both MapComponentUpdate() and ExposeData().
/// Never hardcodes any mod name and rejects any XML referencing RimWorld entities/maps.
/// </summary>
internal static class ReplicaModMapCompSync
{
    private static readonly AccessTools.FieldRef<ScribeSaver, Stream?> SaveStreamRef =
        AccessTools.FieldRefAccess<ScribeSaver, Stream?>("saveStream");
    private static readonly AccessTools.FieldRef<ScribeSaver, XmlWriter?> SaveWriterRef =
        AccessTools.FieldRefAccess<ScribeSaver, XmlWriter?>("writer");

    private static readonly Assembly VanillaAssembly = typeof(Map).Assembly;
    private static readonly Assembly SelfAssembly = typeof(RimSphereMod).Assembly;
    private static readonly Dictionary<Type, bool> EligibilityCache = new();
    private static readonly HashSet<Type> DisabledTypes = new();

    private static readonly string[] UnsafeMarkers =
    [
        "Thing_", "Pawn_", "WorldObject_", "Faction_", "Lord_", "Zone_",
        "Bill_", "Map_", "Corpse_", "MinifiedThing_", "Ideo_", "Quest_",
        "Area_", "StorageGroup_", "Hediff_", "Ability_", "<thing", "<pawn"
    ];

    private sealed class HostState
    {
        public readonly Dictionary<string, ulong> SentHashes = new(StringComparer.Ordinal);
        public readonly Dictionary<string, float> NextCheckAt = new(StringComparer.Ordinal);
        public readonly Dictionary<string, bool> WasLarge = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();

    private const int LargeXmlThreshold = 4096;
    private const float SmallCheckIntervalSec = 0.5f;
    private const float LargeCheckIntervalSec = 1.5f;

    internal static void ResetHostMap(Map? map)
    {
        if (map != null)
            HostStates.Remove(map);
    }

    internal static bool IsEligibleVisualMapComponent(Type type)
    {
        if (EligibilityCache.TryGetValue(type, out bool cached))
            return cached && !DisabledTypes.Contains(type);

        bool eligible = false;
        try
        {
            if (type.IsClass && !type.IsAbstract &&
                typeof(MapComponent).IsAssignableFrom(type) &&
                type.Assembly != VanillaAssembly &&
                type.Assembly != SelfAssembly)
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var updateMethod = type.GetMethod(nameof(MapComponent.MapComponentUpdate), flags, null, Type.EmptyTypes, null);
                var exposeMethod = type.GetMethod(nameof(MapComponent.ExposeData), flags, null, Type.EmptyTypes, null);
                eligible = updateMethod != null && updateMethod.DeclaringType != typeof(MapComponent) &&
                           exposeMethod != null && exposeMethod.DeclaringType != typeof(MapComponent);
            }
        }
        catch
        {
            eligible = false;
        }

        EligibilityCache[type] = eligible;
        return eligible && !DisabledTypes.Contains(type);
    }

    internal static bool IsXmlSafeForReplica(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml) || xml.Length > ReplicaEnvironment.MaxMapComponentXmlLength)
            return false;
        for (int i = 0; i < UnsafeMarkers.Length; i++)
        {
            if (xml.IndexOf(UnsafeMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
        }
        return true;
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

    // Sample map components registered by content mods.
    internal static List<ReplicaModMapComponent>? Capture(Map map, bool initial, float now, bool smallOnly)
    {
        if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map) || map.components == null)
            return null;
        if (Scribe.mode != LoadSaveMode.Inactive)
            return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        List<ReplicaModMapComponent>? output = null;

        if (ReplicaBandSync.Capture(map, initial, state.SentHashes) is { } bandEntry)
        {
            output ??= new List<ReplicaModMapComponent>();
            output.Add(bandEntry);
        }

        for (int i = 0; i < map.components.Count; i++)
        {
            var comp = map.components[i];
            if (comp == null) continue;
            var type = comp.GetType();
            string? fullName = type.FullName;
            if (string.IsNullOrEmpty(fullName) || !IsEligibleVisualMapComponent(type))
                continue;

            if (!initial)
            {
                if (smallOnly && state.WasLarge.TryGetValue(fullName, out bool large) && large)
                    continue;
                if (state.NextCheckAt.TryGetValue(fullName, out float nextAt) && now < nextAt)
                    continue;
            }

            string? xml = TrySaveToMemoryXml(comp);
            if (xml == null || !IsXmlSafeForReplica(xml))
            {
                if (xml != null && xml.Length > 0 && !IsXmlSafeForReplica(xml))
                {
                    DisabledTypes.Add(type);
                    RimSphereLog.Info("REPLICA", $"已跳过含实体引用的第三方地图组件：{fullName}");
                }
                continue;
            }

            bool isLarge = xml.Length > LargeXmlThreshold;
            state.WasLarge[fullName] = isLarge;
            state.NextCheckAt[fullName] = now + (isLarge ? LargeCheckIntervalSec : SmallCheckIntervalSec);

            ulong hash = HashFnv1a(xml);
            if (!initial && state.SentHashes.TryGetValue(fullName, out ulong prevHash) && prevHash == hash)
                continue;

            state.SentHashes[fullName] = hash;
            output ??= new List<ReplicaModMapComponent>();
            output.Add(new ReplicaModMapComponent(fullName, xml));
            if (output.Count >= ReplicaEnvironment.MaxMapComponents)
                break;
        }

        return output;
    }

    internal static void Apply(Map map, List<ReplicaModMapComponent>? items)
    {
        if (items == null || items.Count == 0 || map == null || map.Disposed ||
            !ReplicaClientManager.IsReplicaMap(map) || map.components == null)
            return;
        if (Scribe.mode != LoadSaveMode.Inactive)
            return;

        for (int i = 0; i < items.Count; i++)
        {
            var dto = items[i];
            if (string.Equals(dto.TypeName, ReplicaBandSync.ComponentTypeName, StringComparison.Ordinal))
            {
                ReplicaBandSync.ApplyLive(map, dto.XmlPayload);
                continue;
            }
            if (!IsXmlSafeForReplica(dto.XmlPayload)) continue;

            MapComponent? target = null;
            for (int c = 0; c < map.components.Count; c++)
            {
                var comp = map.components[c];
                if (comp != null && string.Equals(comp.GetType().FullName, dto.TypeName, StringComparison.Ordinal))
                {
                    target = comp;
                    break;
                }
            }
            if (target == null || !IsEligibleVisualMapComponent(target.GetType()))
                continue;

            TryLoadFromMemoryXml(target, dto.XmlPayload);
        }
    }

    private static string? TrySaveToMemoryXml(MapComponent comp)
    {
        if (Scribe.mode != LoadSaveMode.Inactive) return null;
        try
        {
            using var ms = new MemoryStream(512);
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
            DisabledTypes.Add(comp.GetType());
            try { Scribe.ForceStop(); } catch { }
            Log.WarningOnce($"[RimSphere] 跳过异常第三方地图组件 {comp.GetType().FullName}：{ex.Message}",
                508900 + (comp.GetType().FullName?.GetHashCode() ?? 0));
            return null;
        }
    }

    private static void TryLoadFromMemoryXml(MapComponent comp, string xml)
    {
        if (Scribe.mode != LoadSaveMode.Inactive) return;
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            if (doc.DocumentElement == null) return;

            Scribe.loader.crossRefs.Clear(errorIfNotEmpty: false);
            Scribe.loader.curParent = null;
            Scribe.loader.curPathRelToParent = null;
            Scribe.loader.curXmlParent = doc.DocumentElement;
            Scribe.mode = LoadSaveMode.LoadingVars;
            comp.ExposeData();
            Scribe.loader.crossRefs.Clear(errorIfNotEmpty: false);
            Scribe.loader.FinalizeLoading();
        }
        catch (Exception ex)
        {
            DisabledTypes.Add(comp.GetType());
            try { Scribe.loader.crossRefs.Clear(errorIfNotEmpty: false); } catch { }
            try { Scribe.ForceStop(); } catch { }
            Log.WarningOnce($"[RimSphere] 应用第三方地图组件失败 {comp.GetType().FullName}：{ex.Message}",
                509900 + (comp.GetType().FullName?.GetHashCode() ?? 0));
        }
    }
}
