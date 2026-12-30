using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Synchronizes Biotech gene data for ground Genepacks, Building_GeneBank containers,
/// non-colonist corpses, and non-Scribe pawns so Gene Ledger and inspect cards match Host.
/// </summary>
internal static class ReplicaGeneSync
{
    private static readonly AccessTools.FieldRef<GeneSet, List<GeneDef>> GeneSetGenesRef =
        AccessTools.FieldRefAccess<GeneSet, List<GeneDef>>("genes");
    private static readonly AccessTools.FieldRef<GeneSet, string> GeneSetNameRef =
        AccessTools.FieldRefAccess<GeneSet, string>("name");

    private sealed class HostState
    {
        public ulong LastSig;
        public float NextCheckAt;
    }

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();
    private static List<ReplicaGeneEntry>? _cachedEntries;

    internal static void Clear() => _cachedEntries = null;

    internal static void OnBuilt(Map map)
    {
        if (_cachedEntries != null) Apply(map, _cachedEntries);
    }

    internal static void ResetHostMap(Map? map)
    {
        if (map != null) HostStates.Remove(map);
    }

    // Collect the pawn's gene state for the character panel.
    internal static List<ReplicaGeneEntry>? Capture(Map map, bool initial)
    {
        if (!ModsConfig.BiotechActive || map == null || map.Disposed ||
            ReplicaClientManager.IsReplicaMap(map) || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !map.IsPlayerHome)
            return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (!initial && now < state.NextCheckAt) return null;
        state.NextCheckAt = now + 4.0f;

        var list = new List<ReplicaGeneEntry>();
        ulong sig = 14695981039346656037UL;

        // 1. Ground Genepacks
        if (map.listerThings?.ThingsOfDef(ThingDefOf.Genepack) is { Count: > 0 } packs)
        {
            foreach (var t in packs)
            {
                if (list.Count >= ReplicaColonyExtras.MaxGeneEntries) break;
                if (t is not Genepack gp || !gp.Spawned || gp.Position.Fogged(map) || gp.GeneSet == null) continue;
                var entry = new ReplicaGeneEntry
                {
                    ThingId = gp.thingIDNumber,
                    Kind = ReplicaGeneOwnerKind.Genepack,
                    CustomXenotypeName = gp.GeneSet.Label ?? string.Empty
                };
                foreach (var gd in gp.GeneSet.GenesListForReading)
                {
                    if (entry.Endogenes.Count >= ReplicaColonyExtras.MaxGenesPerEntry) break;
                    if (gd != null) entry.Endogenes.Add(gd.defName);
                }
                if (entry.Endogenes.Count > 0)
                {
                    list.Add(entry);
                    sig = MixEntry(sig, entry);
                }
            }
        }

        // 2. Gene Banks
        if (map.listerBuildings?.allBuildingsColonist != null)
        {
            foreach (var b in map.listerBuildings.allBuildingsColonist)
            {
                if (list.Count >= ReplicaColonyExtras.MaxGeneEntries) break;
                if (b is not Building bank || !bank.Spawned || bank.Position.Fogged(map)) continue;
                var container = bank.GetComp<CompGenepackContainer>();
                if (container?.ContainedGenepacks == null || container.ContainedGenepacks.Count == 0) continue;
                var entry = new ReplicaGeneEntry
                {
                    ThingId = bank.thingIDNumber,
                    Kind = ReplicaGeneOwnerKind.GeneBank
                };
                foreach (var gp in container.ContainedGenepacks)
                {
                    if (entry.ContainedPacks.Count >= ReplicaColonyExtras.MaxPacksPerBank) break;
                    if (gp?.GeneSet == null) continue;
                    var packGenes = new List<string>();
                    foreach (var gd in gp.GeneSet.GenesListForReading)
                    {
                        if (packGenes.Count >= ReplicaColonyExtras.MaxGenesPerEntry) break;
                        if (gd != null) packGenes.Add(gd.defName);
                    }
                    if (packGenes.Count > 0) entry.ContainedPacks.Add(packGenes);
                }
                if (entry.ContainedPacks.Count > 0)
                {
                    list.Add(entry);
                    sig = MixEntry(sig, entry);
                }
            }
        }

        // 3. Corpses (up to 64 unfogged)
        if (map.listerThings?.ThingsInGroup(ThingRequestGroup.Corpse) is { Count: > 0 } corpses)
        {
            int corpseCount = 0;
            foreach (var t in corpses)
            {
                if (corpseCount >= 64 || list.Count >= ReplicaColonyExtras.MaxGeneEntries) break;
                if (t is not Corpse c || !c.Spawned || c.Position.Fogged(map) || c.InnerPawn?.genes == null) continue;
                var entry = CapturePawnGenes(c.thingIDNumber, ReplicaGeneOwnerKind.Corpse, c.InnerPawn.genes);
                if (entry == null) continue;
                list.Add(entry);
                sig = MixEntry(sig, entry);
                corpseCount++;
            }
        }

        // 4. Colony pawns / prisoners / slaves (compact backup if non-Scribe)
        foreach (var p in map.mapPawns.AllPawnsSpawned)
        {
            if (list.Count >= ReplicaColonyExtras.MaxGeneEntries) break;
            if (p?.genes == null || p.Position.Fogged(map)) continue;
            if (p.Faction != Faction.OfPlayer && !p.IsPrisonerOfColony && !p.IsSlaveOfColony) continue;
            if (!p.RaceProps.Humanlike) continue;
            var entry = CapturePawnGenes(p.thingIDNumber, ReplicaGeneOwnerKind.Pawn, p.genes);
            if (entry == null) continue;
            list.Add(entry);
            sig = MixEntry(sig, entry);
        }

        if (!initial && sig == state.LastSig) return null;
        state.LastSig = sig;
        return list.Count == 0 ? null : list;
    }

    private static ReplicaGeneEntry? CapturePawnGenes(int id, ReplicaGeneOwnerKind kind, Pawn_GeneTracker tracker)
    {
        var entry = new ReplicaGeneEntry
        {
            ThingId = id,
            Kind = kind,
            XenotypeDef = tracker.Xenotype?.defName ?? string.Empty,
            CustomXenotypeName = tracker.xenotypeName ?? string.Empty
        };
        foreach (var g in tracker.Endogenes)
        {
            if (entry.Endogenes.Count >= ReplicaColonyExtras.MaxGenesPerEntry) break;
            if (g?.def != null) entry.Endogenes.Add(g.def.defName);
        }
        foreach (var g in tracker.Xenogenes)
        {
            if (entry.Xenogenes.Count >= ReplicaColonyExtras.MaxGenesPerEntry) break;
            if (g?.def != null) entry.Xenogenes.Add(g.def.defName);
        }
        return entry.Endogenes.Count == 0 && entry.Xenogenes.Count == 0 && entry.XenotypeDef.Length == 0
            ? null : entry;
    }

    internal static void Apply(Map map, List<ReplicaGeneEntry>? entries)
    {
        if (!ModsConfig.BiotechActive || entries == null || entries.Count == 0 ||
            map == null || map.Disposed || !ReplicaClientManager.IsReplicaMap(map))
            return;
        _cachedEntries = entries;

        foreach (var entry in entries)
        {
            try
            {
                if (!ReplicaClientManager.TryResolveRemoteThing(entry.ThingId, out var thing) || thing == null)
                    continue;

                switch (entry.Kind)
                {
                    case ReplicaGeneOwnerKind.Genepack when thing is Genepack gp:
                        ApplyGeneSet(gp.GeneSet, entry.Endogenes, entry.CustomXenotypeName);
                        break;

                    case ReplicaGeneOwnerKind.GeneBank when thing is Building bank:
                        ApplyGeneBank(bank, entry.ContainedPacks);
                        break;

                    case ReplicaGeneOwnerKind.Corpse when thing is Corpse c && c.InnerPawn?.genes != null:
                        ApplyPawnGenes(c.InnerPawn.genes, entry);
                        break;

                    case ReplicaGeneOwnerKind.Pawn when thing is Pawn p && p.genes != null:
                        ApplyPawnGenes(p.genes, entry);
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 同步基因数据失败：{ex.Message}", 508241);
            }
        }
    }

    private static void ApplyGeneSet(GeneSet? set, List<string> geneDefs, string name)
    {
        if (set == null) return;
        var list = GeneSetGenesRef(set);
        if (list == null) return;
        list.Clear();
        foreach (var defName in geneDefs)
            if (DefDatabase<GeneDef>.GetNamedSilentFail(defName) is { } gd)
                list.Add(gd);
        if (!string.IsNullOrEmpty(name))
            GeneSetNameRef(set) = name;
    }

    private static void ApplyGeneBank(Building bank, List<List<string>> packs)
    {
        var comp = bank.GetComp<CompGenepackContainer>();
        if (comp?.innerContainer == null) return;
        bool same = comp.innerContainer.Count == packs.Count;
        if (same)
        {
            for (int i = 0; i < packs.Count; i++)
            {
                if (comp.innerContainer[i] is not Genepack gp || gp.GeneSet == null ||
                    gp.GeneSet.GenesListForReading.Count != packs[i].Count)
                {
                    same = false;
                    break;
                }
                for (int j = 0; j < packs[i].Count; j++)
                {
                    if (gp.GeneSet.GenesListForReading[j]?.defName != packs[i][j])
                    {
                        same = false;
                        break;
                    }
                }
                if (!same) break;
            }
        }
        if (same) return;

        comp.innerContainer.ClearAndDestroyContents();
        foreach (var packGenes in packs)
        {
            if (ThingMaker.MakeThing(ThingDefOf.Genepack) is not Genepack gp) continue;
            ApplyGeneSet(gp.GeneSet, packGenes, string.Empty);
            comp.innerContainer.TryAdd(gp, canMergeWithExistingStacks: false);
        }
    }

    private static void ApplyPawnGenes(Pawn_GeneTracker tracker, ReplicaGeneEntry entry)
    {
        var curEndo = tracker.Endogenes.Select(g => g.def.defName).ToList();
        var curXeno = tracker.Xenogenes.Select(g => g.def.defName).ToList();
        if (curEndo.SequenceEqual(entry.Endogenes) && curXeno.SequenceEqual(entry.Xenogenes))
            return;

        foreach (var g in tracker.Endogenes.ToList()) tracker.RemoveGene(g);
        foreach (var g in tracker.Xenogenes.ToList()) tracker.RemoveGene(g);
        if (!string.IsNullOrEmpty(entry.XenotypeDef) &&
            DefDatabase<XenotypeDef>.GetNamedSilentFail(entry.XenotypeDef) is { } xdef)
            tracker.SetXenotypeDirect(xdef);
        if (!string.IsNullOrEmpty(entry.CustomXenotypeName))
            tracker.xenotypeName = entry.CustomXenotypeName;
        foreach (var name in entry.Endogenes)
            if (DefDatabase<GeneDef>.GetNamedSilentFail(name) is { } gd)
                tracker.AddGene(gd, xenogene: false);
        foreach (var name in entry.Xenogenes)
            if (DefDatabase<GeneDef>.GetNamedSilentFail(name) is { } gd)
                tracker.AddGene(gd, xenogene: true);
    }

    private static ulong MixEntry(ulong h, ReplicaGeneEntry e)
    {
        h = Mix(h, e.ThingId);
        h = Mix(h, (int)e.Kind);
        h = Mix(h, e.Endogenes.Count);
        h = Mix(h, e.Xenogenes.Count);
        h = Mix(h, e.ContainedPacks.Count);
        foreach (var g in e.Endogenes) h = MixStr(h, g);
        foreach (var g in e.Xenogenes) h = MixStr(h, g);
        foreach (var p in e.ContainedPacks)
            foreach (var g in p) h = MixStr(h, g);
        return h;
    }

    private static ulong Mix(ulong h, long v)
    {
        h ^= (ulong)v;
        return h * 1099511628211UL;
    }

    private static ulong MixStr(ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s)) return Mix(h, 0);
        for (int i = 0; i < s.Length; i++)
        {
            h ^= s[i];
            h *= 1099511628211UL;
        }
        return h;
    }
}
