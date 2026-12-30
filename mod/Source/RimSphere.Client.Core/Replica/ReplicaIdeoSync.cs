using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Synchronizes the host colony's primary Ideology (precepts, memes, rituals, styles, icon, color)
/// to isolated PureCoop replica clients using Scribe + Brotli compression with FNV-1a idle dedup.
/// Volatile entity/thing/pawn references are scrubbed so deserialization never aliases local things.
/// </summary>
internal static class ReplicaIdeoSync
{
    private static readonly AccessTools.FieldRef<IdeoManager, List<Ideo>> IdeosRef =
        AccessTools.FieldRefAccess<IdeoManager, List<Ideo>>("ideos");
    private static readonly AccessTools.FieldRef<FactionIdeosTracker, Ideo?> PrimaryIdeoRef =
        AccessTools.FieldRefAccess<FactionIdeosTracker, Ideo?>("primaryIdeo");

    private static readonly Regex RefRegex = new(
        @"^(Thing|Pawn|Map|WorldObject|Faction|Lord|Zone|Bill|Quest|Corpse|MinifiedThing|Area|StorageGroup|Hediff|Ability)_-?\d+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed class HostState
    {
        public int LastHash;
        public float NextCheckAt;
    }

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();
    private static int _appliedHash;
    private static Ideo? _syncedIdeo;

    internal static void Clear()
    {
        _appliedHash = 0;
        _syncedIdeo = null;
    }

    internal static void ResetHostMap(Map? map)
    {
        if (map != null) HostStates.Remove(map);
    }

    internal static Ideo? CurrentSyncedIdeo => _syncedIdeo;

    internal static void BindPawn(Pawn? pawn)
    {
        if (!ModsConfig.IdeologyActive || pawn?.ideo == null || _syncedIdeo == null ||
            !ReplicaClientManager.ShouldIsolatePureCoopReplica || pawn.Faction != Faction.OfPlayer)
            return;
        if (pawn.Ideo != _syncedIdeo)
        {
            try { pawn.ideo.SetIdeo(_syncedIdeo); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 绑定角色文化失败：{ex.GetBaseException().Message}", 508214); }
        }
    }

    internal static ReplicaIdeoData? Capture(Map map, bool initial)
    {
        if (!ModsConfig.IdeologyActive || map == null || map.Disposed ||
            ReplicaClientManager.IsReplicaMap(map) || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !map.IsPlayerHome || Scribe.mode != LoadSaveMode.Inactive)
            return null;

        var ideo = Faction.OfPlayer?.ideos?.PrimaryIdeo;
        if (ideo == null) return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (!initial && now < state.NextCheckAt) return null;
        state.NextCheckAt = now + 5.0f;

        string? xml = TrySerializeIdeo(ideo);
        if (string.IsNullOrEmpty(xml)) return null;

        int hash = Fnv1a32(xml);
        if (!initial && hash == state.LastHash) return null;

        byte[] compressed = ReplicaColonyExtras.CompressUtf8(xml);
        if (compressed.Length is 0 or > ReplicaColonyExtras.MaxIdeoBytes)
            return null;

        state.LastHash = hash;
        return new ReplicaIdeoData(compressed, hash, ideo.id);
    }

    internal static void Apply(Map map, ReplicaIdeoData? data)
    {
        if (!ModsConfig.IdeologyActive || data == null || map == null || map.Disposed ||
            !ReplicaClientManager.ShouldIsolatePureCoopReplica || !ReplicaClientManager.IsReplicaMap(map) ||
            Scribe.mode != LoadSaveMode.Inactive)
            return;

        if (_syncedIdeo != null && _appliedHash == data.IdeoHash &&
            Faction.OfPlayer?.ideos?.PrimaryIdeo == _syncedIdeo)
            return;

        try
        {
            string xml = ReplicaColonyExtras.DecompressUtf8(data.IdeoXmlBrotli, 512 * 1024);
            var ideo = TryDeserializeIdeo(xml);
            if (ideo == null) return;

            var ideoMgr = Find.IdeoManager;
            if (ideoMgr != null)
            {
                var list = IdeosRef(ideoMgr);
                if (list != null && !list.Contains(ideo))
                {
                    if (_syncedIdeo != null) list.Remove(_syncedIdeo);
                    list.Add(ideo);
                }
            }

            if (Faction.OfPlayer?.ideos is { } tracker)
            {
                PrimaryIdeoRef(tracker) = ideo;
                try { ideo.RecachePossibleRoles(); } catch { }
            }

            _syncedIdeo = ideo;
            _appliedHash = data.IdeoHash;

            foreach (var p in map.mapPawns.FreeColonistsSpawned)
                BindPawn(p);

            Find.ColonistBar?.MarkColonistsDirty();
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 同步文化信息失败：{ex.GetBaseException().Message}", 508211);
        }
    }

    private static string? TrySerializeIdeo(Ideo ideo)
    {
        if (Scribe.mode != LoadSaveMode.Inactive) return null;
        string tempPath = Path.Combine(Path.GetTempPath(), $"rs_ideo_save_{Guid.NewGuid():N}.xml");
        try
        {
            Scribe.saver.InitSaving(tempPath, "IdeoRoot");
            try
            {
                var target = ideo;
                Scribe_Deep.Look(ref target, "ideo");
            }
            finally
            {
                try { Scribe.saver.FinalizeSaving(); } catch { }
                Scribe.mode = LoadSaveMode.Inactive;
            }

            if (!File.Exists(tempPath)) return null;
            string raw = File.ReadAllText(tempPath, System.Text.Encoding.UTF8);
            var doc = new XmlDocument();
            doc.LoadXml(raw);
            if (doc.DocumentElement == null) return null;
            ScrubReferences(doc.DocumentElement);

            using var sw = new StringWriter();
            using (var xw = XmlWriter.Create(sw, new XmlWriterSettings { Indent = false, OmitXmlDeclaration = false }))
            {
                doc.WriteTo(xw);
                xw.Flush();
            }
            return sw.ToString();
        }
        catch (Exception ex)
        {
            Scribe.mode = LoadSaveMode.Inactive;
            Log.WarningOnce($"[RimSphere] 序列化文化信息失败：{ex.GetBaseException().Message}", 508212);
            return null;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static Ideo? TryDeserializeIdeo(string xml)
    {
        if (Scribe.mode != LoadSaveMode.Inactive) return null;
        string tempPath = Path.Combine(Path.GetTempPath(), $"rs_ideo_load_{Guid.NewGuid():N}.xml");
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            var ideoNode = doc.SelectSingleNode("/IdeoRoot/ideo");
            if (ideoNode != null)
            {
                var idNode = ideoNode.SelectSingleNode("id");
                if (idNode != null && Find.UniqueIDsManager != null)
                    idNode.InnerText = Find.UniqueIDsManager.GetNextIdeoID().ToString(System.Globalization.CultureInfo.InvariantCulture);
                // Drop live relic/thing references that belong to host save.
                var refs = ideoNode.SelectSingleNode("thingStyleCategories");
                if (refs != null) ScrubReferences(refs);
            }
            doc.Save(tempPath);

            Ideo? loaded = null;
            Scribe.loader.InitLoading(tempPath);
            try
            {
                Scribe_Deep.Look(ref loaded, "ideo");
            }
            finally
            {
                try { Scribe.loader.FinalizeLoading(); } catch { }
                Scribe.mode = LoadSaveMode.Inactive;
            }
            if (loaded != null)
            {
                loaded.culture ??= DefDatabase<CultureDef>.AllDefsListForReading.FirstOrDefault();
                loaded.foundation ??= new IdeoFoundation_Deity { ideo = loaded };
            }
            return loaded;
        }
        catch (Exception ex)
        {
            Scribe.mode = LoadSaveMode.Inactive;
            Log.WarningOnce($"[RimSphere] 反序列化文化信息失败：{ex.GetBaseException().Message}", 508213);
            return null;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static void ScrubReferences(XmlNode node)
    {
        if (!node.HasChildNodes) return;
        if (node.ChildNodes.Count == 1 && node.FirstChild is XmlText text)
        {
            string val = text.Value?.Trim() ?? string.Empty;
            if (val.Length > 0 && RefRegex.IsMatch(val))
                text.Value = "null";
            return;
        }
        for (int i = 0; i < node.ChildNodes.Count; i++)
            ScrubReferences(node.ChildNodes[i]!);
    }

    private static int Fnv1a32(string s)
    {
        unchecked
        {
            uint h = 2166136261u;
            for (int i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= 16777619u;
            }
            return (int)h;
        }
    }
}
