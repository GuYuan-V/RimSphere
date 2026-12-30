using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Synchronizes live non-player faction names, goodwill, relation kind, color, and leader display name
/// from Host to PureCoop replica clients so the Factions tab matches 1:1.
/// </summary>
internal static class ReplicaFactionSync
{
    private static readonly AccessTools.FieldRef<Faction, Color?> ColorRef =
        AccessTools.FieldRefAccess<Faction, Color?>("color");

    private sealed class HostState
    {
        public ulong LastSig;
        public float NextCheckAt;
    }

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();
    private static readonly Dictionary<int, string> LeaderNamesByLoadId = new();
    private static readonly Dictionary<string, string> LeaderNamesByName = new(StringComparer.Ordinal);

    internal static void Clear()
    {
        LeaderNamesByLoadId.Clear();
        LeaderNamesByName.Clear();
    }

    internal static void ResetHostMap(Map? map)
    {
        if (map != null) HostStates.Remove(map);
    }

    internal static bool TryGetLeaderName(Faction? faction, out string leaderName)
    {
        leaderName = string.Empty;
        if (faction == null) return false;
        if (LeaderNamesByLoadId.TryGetValue(faction.loadID, out var byId) && !string.IsNullOrEmpty(byId))
        {
            leaderName = byId;
            return true;
        }
        if (!string.IsNullOrEmpty(faction.Name) &&
            LeaderNamesByName.TryGetValue(faction.Name, out var byName) && !string.IsNullOrEmpty(byName))
        {
            leaderName = byName;
            return true;
        }
        return false;
    }

    internal static List<ReplicaFactionRelation>? Capture(Map map, bool initial)
    {
        if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map) ||
            ReplicaClientManager.ShouldIsolatePureCoopReplica || !map.IsPlayerHome ||
            Find.FactionManager == null)
            return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        float now = Time.realtimeSinceStartup;
        if (!initial && now < state.NextCheckAt) return null;
        state.NextCheckAt = now + 5.0f;

        var list = new List<ReplicaFactionRelation>();
        ulong sig = 14695981039346656037UL;
        foreach (var f in Find.FactionManager.AllFactionsListForReading)
        {
            if (f == null || f.IsPlayer || f.def == null || f.Hidden) continue;
            if (list.Count >= ReplicaColonyExtras.MaxFactions) break;
            Color32 c = f.Color;
            int rgb = (c.r << 16) | (c.g << 8) | c.b;
            string leader = f.leader?.Name?.ToStringFull ?? string.Empty;
            int goodwill = f.PlayerGoodwill;
            byte kind = (byte)f.PlayerRelationKind;
            list.Add(new ReplicaFactionRelation(f.loadID, f.def.defName, f.Name ?? string.Empty,
                goodwill, kind, leader, rgb));
            sig = Mix(sig, f.loadID);
            sig = Mix(sig, goodwill);
            sig = Mix(sig, kind);
            sig = Mix(sig, rgb);
            sig = MixStr(sig, f.Name);
            sig = MixStr(sig, leader);
        }

        if (!initial && sig == state.LastSig) return null;
        state.LastSig = sig;
        return list.Count == 0 ? null : list;
    }

    internal static void Apply(Map map, List<ReplicaFactionRelation>? items)
    {
        if (items == null || items.Count == 0 || map == null || map.Disposed ||
            !ReplicaClientManager.ShouldIsolatePureCoopReplica || !ReplicaClientManager.IsReplicaMap(map) ||
            Find.FactionManager == null || Faction.OfPlayer == null)
            return;

        LeaderNamesByLoadId.Clear();
        LeaderNamesByName.Clear();
        var used = new HashSet<Faction>();
        var locals = Find.FactionManager.AllFactionsListForReading
            .Where(f => f != null && !f.IsPlayer && f.def != null && !f.Hidden)
            .ToList();

        foreach (var dto in items)
        {
            Faction? target = locals.FirstOrDefault(f => !used.Contains(f) &&
                                                         f.def.defName == dto.DefName &&
                                                         string.Equals(f.Name, dto.Name, StringComparison.Ordinal));
            target ??= locals.FirstOrDefault(f => !used.Contains(f) && f.def.defName == dto.DefName);
            if (target == null) continue;
            used.Add(target);

            if (!string.IsNullOrWhiteSpace(dto.Name) && target.Name != dto.Name)
                target.Name = dto.Name;
            Color32 col = new((byte)((dto.ColorRgb >> 16) & 0xFF),
                (byte)((dto.ColorRgb >> 8) & 0xFF),
                (byte)(dto.ColorRgb & 0xFF), 255);
            ColorRef(target) = col;

            var rel = target.RelationWith(Faction.OfPlayer, allowNull: true);
            if (rel != null)
            {
                rel.baseGoodwill = dto.Goodwill;
                rel.kind = (FactionRelationKind)dto.RelationKind;
            }
            if (!string.IsNullOrEmpty(dto.LeaderName))
            {
                LeaderNamesByLoadId[target.loadID] = dto.LeaderName;
                if (!string.IsNullOrEmpty(target.Name))
                    LeaderNamesByName[target.Name] = dto.LeaderName;
                if (target.leader != null)
                    target.leader.Name = new NameSingle(dto.LeaderName);
            }
        }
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
