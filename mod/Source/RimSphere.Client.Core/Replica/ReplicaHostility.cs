using HarmonyLib;
using RimSphere.Client.Combat;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// The viewer's temporary planet can have no pirates, or entirely different faction
/// relations. Project the host's pawn-specific faction and hostility using ephemeral,
/// unregistered shadow factions that are never added to Find.FactionManager or saved.
/// </summary>
internal static class ReplicaHostility
{
    private static readonly Dictionary<(string Def, string Name, FactionRelationKind Relation), Faction> ShadowCache = new();
    private static readonly Dictionary<Faction, FactionRelation> ShadowPlayerRelations = new(ReferenceEqualityComparer.Instance);
    private static readonly AccessTools.FieldRef<Faction, List<FactionRelation>> RelationsField =
        AccessTools.FieldRefAccess<Faction, List<FactionRelation>>("relations");
    private static readonly AccessTools.FieldRef<Pawn_GuestTracker, Faction?> GuestHostFaction =
        AccessTools.FieldRefAccess<Pawn_GuestTracker, Faction?>("hostFactionInt");
    private static int _nextShadowLoadId = -910000;

    internal static bool HasShadowFactions => ShadowPlayerRelations.Count > 0;
    internal static bool IsShadowFaction(Faction? faction) => faction != null && ShadowPlayerRelations.ContainsKey(faction);

    internal static void Clear()
    {
        ShadowCache.Clear();
        ShadowPlayerRelations.Clear();
        _nextShadowLoadId = -910000;
    }

    internal static Faction GetShadowFaction(string defName, string factionName, FactionRelationKind relation)
    {
        defName ??= "";
        factionName ??= "";
        var key = (defName, factionName, relation);
        if (ShadowCache.TryGetValue(key, out var cached)) return cached;

        FactionDef? def = defName.Length > 0 ? DefDatabase<FactionDef>.GetNamedSilentFail(defName) : null;
        def ??= relation == FactionRelationKind.Hostile ? FactionDefOf.Pirate : FactionDefOf.OutlanderCivil;
        def ??= DefDatabase<FactionDef>.AllDefsListForReading.First(d => !d.isPlayer);

        var faction = new Faction
        {
            def = def,
            loadID = --_nextShadowLoadId,
            hidden = true,
            temporary = true,
            colorFromSpectrum = 0.5f
        };
        if (factionName.Length > 0) faction.Name = factionName;

        var rel = new FactionRelation
        {
            other = Faction.OfPlayer,
            kind = relation,
            baseGoodwill = relation == FactionRelationKind.Hostile ? -100 : relation == FactionRelationKind.Ally ? 100 : 0
        };
        RelationsField(faction) = new List<FactionRelation> { rel };
        ReplicaWorldIsolation.Mark(faction);
        ShadowCache[key] = faction;
        ShadowPlayerRelations[faction] = rel;
        return faction;
    }

    internal static bool TryGetShadowRelation(Faction? a, Faction? b, out FactionRelation relation)
    {
        if (ShadowPlayerRelations.Count == 0 || a == null || b == null || a == b)
        {
            relation = null!;
            return false;
        }
        if (ShadowPlayerRelations.TryGetValue(a, out var relA))
        {
            relation = b.IsPlayer ? relA : new FactionRelation { other = b, kind = FactionRelationKind.Neutral };
            return true;
        }
        if (ShadowPlayerRelations.TryGetValue(b, out var relB))
        {
            relation = a.IsPlayer
                ? new FactionRelation { other = b, kind = relB.kind, baseGoodwill = relB.baseGoodwill }
                : new FactionRelation { other = b, kind = FactionRelationKind.Neutral };
            return true;
        }
        relation = null!;
        return false;
    }

    public static byte SpawnFlags(byte factionTag, Pawn pawn)
    {
        // Thing.SpawnSetup runs before all of Pawn.SpawnSetup. An incomplete mod pawn
        // must not interrupt the host spawn. Its first full delta supplies the final bit.
        bool hostile = factionTag == 3;
        if (pawn.mindState != null && pawn.kindDef != null)
        {
            try
            {
                hostile = pawn.HostileTo(Faction.OfPlayer);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 生成阶段读取人物敌对状态失败，暂用派系关系：{ex.Message}", 168647143);
            }
        }
        return ReplicaHostilityFlags.PackSpawn(factionTag, hostile);
    }

    private static bool IsAttackerView =>
        WarClientManager.ActiveBattle is { } battle &&
        string.Equals(battle.TargetSettlementKey, ReplicaClientManager.ActiveSettlementKey, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(battle.AttackerPlayerId, RimSphereRuntime.LocalPlayerId, StringComparison.OrdinalIgnoreCase);

    private static Faction? FindAttackerHostileFaction(bool allowShadow) =>
        Find.FactionManager?.FirstFactionOfDef(FactionDefOf.Pirate)
        ?? Find.FactionManager?.AllFactions?.FirstOrDefault(f =>
            f != null && !f.IsPlayer && !f.Hidden && !f.defeated && f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction)
        ?? Find.FactionManager?.RandomEnemyFaction(allowHidden: false, allowDefeated: false, allowNonHumanlike: true)
        ?? (allowShadow ? GetShadowFaction("", "", FactionRelationKind.Hostile) : null);

    // Safe to pass into PawnGenerator.GeneratePawn (never returns an unregistered shadow faction).
    public static Faction? FactionFor(byte spawnFlags)
    {
        return ReplicaHostilityFlags.FactionTag(spawnFlags) switch
        {
            1 => Faction.OfPlayer,
            3 when IsAttackerView => FindAttackerHostileFaction(allowShadow: false),
            _ => null
        };
    }

    // Applied AFTER PawnGenerator/Spawn so neutral/enemy factions display accurately without
    // polluting PawnGenerator or registering synthetic factions in Find.FactionManager.
    public static Faction? ProvisionalFactionFor(byte spawnFlags)
    {
        byte tag = ReplicaHostilityFlags.FactionTag(spawnFlags);
        bool hostile = ReplicaHostilityFlags.IsHostile(spawnFlags);
        if (tag == 1) return Faction.OfPlayer;
        if (tag == 3)
            return IsAttackerView
                ? FindAttackerHostileFaction(allowShadow: true)
                : GetShadowFaction("", "", FactionRelationKind.Hostile);
        if (tag == 2)
            return GetShadowFaction("", "", hostile ? FactionRelationKind.Hostile : FactionRelationKind.Neutral);
        return null;
    }

    internal static void ApplyPawnFaction(Map? map, Pawn pawn, Faction? targetFaction, bool isPrisoner = false, bool isSlave = false)
    {
        Faction? oldFaction = pawn.Faction;
        bool roleChanged = pawn.IsPrisonerOfColony != isPrisoner || pawn.IsSlaveOfColony != isSlave;
        if (oldFaction != targetFaction)
        {
            if (oldFaction != null && IsShadowFaction(oldFaction) && map != null)
            {
                try { map.mapPawns.SpawnedPawnsInFaction(oldFaction).Remove(pawn); }
                catch { }
            }
            pawn.SetFactionDirect(targetFaction);
        }

        if (targetFaction == Faction.OfPlayer || isPrisoner)
        {
            pawn.playerSettings ??= new Pawn_PlayerSettings(pawn);
            if (pawn.RaceProps.Animal) pawn.training ??= new Pawn_TrainingTracker(pawn);
        }

        if (pawn.guest != null && pawn.RaceProps.Humanlike)
        {
            if (isPrisoner)
            {
                GuestHostFaction(pawn.guest) = Faction.OfPlayer;
                pawn.guest.guestStatusInt = GuestStatus.Prisoner;
            }
            else if (isSlave && targetFaction == Faction.OfPlayer)
            {
                GuestHostFaction(pawn.guest) = null;
                pawn.guest.guestStatusInt = GuestStatus.Slave;
            }
            else if (pawn.guest.guestStatusInt != GuestStatus.Guest || pawn.guest.HostFaction != null)
            {
                GuestHostFaction(pawn.guest) = null;
                pawn.guest.guestStatusInt = GuestStatus.Guest;
            }
        }

        if ((oldFaction != targetFaction || roleChanged) && map != null && pawn.Spawned && pawn.Map == map && !pawn.Dead)
        {
            try { map.mapPawns.UpdateRegistryForPawn(pawn); }
            catch { }
            if (pawn.RaceProps.Humanlike)
            {
                if (targetFaction == Faction.OfPlayer || isPrisoner)
                    PawnComponentsUtility.AddAndRemoveDynamicComponents(pawn);
                else pawn.needs?.AddOrRemoveNeedsAsAppropriate();
                pawn.Notify_DisabledWorkTypesChanged();
            }
            if (pawn.RaceProps.Humanlike && Find.UIRoot is UIRoot_Play play)
                play.mapUI?.colonistBar?.MarkColonistsDirty();
        }
    }

    internal static void CleanupDespawningPawn(Map? map, Pawn pawn)
    {
        if (pawn.Faction != null && IsShadowFaction(pawn.Faction))
        {
            try { map?.mapPawns?.SpawnedPawnsInFaction(pawn.Faction)?.Remove(pawn); }
            catch { }
            pawn.SetFactionDirect(null);
        }
    }

    internal static void SyncHostilityFlip(Map? map, Pawn pawn, bool hostile)
    {
        if (pawn.IsPrisonerOfColony) return;
        if (IsAttackerView && pawn.Faction != Faction.OfPlayer)
        {
            if (hostile && (pawn.Faction == null || !pawn.Faction.HostileTo(Faction.OfPlayer)))
                ApplyPawnFaction(map, pawn, FindAttackerHostileFaction(allowShadow: true));
            return;
        }
        if (pawn.Faction == null || pawn.Faction == Faction.OfPlayer || pawn.IsPrisonerOfColony || !IsShadowFaction(pawn.Faction))
            return;
        if (!ShadowPlayerRelations.TryGetValue(pawn.Faction, out var rel)) return;
        if (hostile && rel.kind != FactionRelationKind.Hostile)
        {
            string defName = pawn.Faction.def?.defName ?? "";
            string name = pawn.Faction.HasName ? pawn.Faction.Name : "";
            ApplyPawnFaction(map, pawn, GetShadowFaction(defName, name, FactionRelationKind.Hostile));
        }
        else if (!hostile && rel.kind == FactionRelationKind.Hostile)
        {
            string defName = pawn.Faction.def?.defName ?? "";
            string name = pawn.Faction.HasName ? pawn.Faction.Name : "";
            ApplyPawnFaction(map, pawn, GetShadowFaction(defName, name, FactionRelationKind.Neutral));
        }
    }

    public static bool TryGet(Thing? thing, out bool hostile)
    {
        hostile = false;
        if (ReplicaClientManager.ActiveParent == null || thing is not Pawn pawn ||
            !ReplicaClientManager.TryGetPuppetState(pawn, out var state) || !pawn.Spawned ||
            !ReferenceEquals(pawn.Map?.Parent, ReplicaClientManager.ActiveParent) || IsAttackerView)
            return false;

        hostile = ReplicaHostilityFlags.IsHostile(state.Flags);
        return true;
    }
}

[HarmonyPatch(typeof(Faction), nameof(Faction.RelationWith), new[] { typeof(Faction), typeof(bool) })]
internal static class Patch_ReplicaShadowFactionRelation
{
    public static bool Prefix(Faction __instance, Faction __0, ref FactionRelation __result)
    {
        if (!ReplicaHostility.TryGetShadowRelation(__instance, __0, out var rel)) return true;
        __result = rel;
        return false;
    }
}

// 1.7 picks name colors from faction relations directly, bypassing Thing.HostileTo.
[HarmonyPatch(typeof(PawnNameColorUtility), nameof(PawnNameColorUtility.PawnNameColorOf))]
internal static class Patch_ReplicaPawnNameColor
{
    public static bool Prefix(Pawn __0, ref Color __result)
    {
        if (!ReplicaHostility.TryGet(__0, out bool hostile) || !hostile) return true;
        __result = PawnNameColorUtility.ColorBaseHostile;
        return false;
    }
}

// Both distant dots and silhouettes use this cache, which can remain stale while paused.
// Keep vanilla visibility/fog checks and opacity, overriding only the hostile color.
[HarmonyPatch(typeof(SilhouetteUtility), "GetColor", new[] { typeof(Thing) })]
internal static class Patch_ReplicaSilhouetteColor
{
    public static bool Prefix(Thing __0, ref Color __result)
    {
        if (!ReplicaHostility.TryGet(__0, out bool hostile) || !hostile) return true;
        __result = PawnNameColorUtility.ColorBaseHostile;
        return false;
    }
}

// "Highlight hostiles only" calls this before asking for the color. An explicit
// false matters here too, e.g. when a prisoner belongs to an enemy faction.
[HarmonyPatch(typeof(GenHostility), nameof(GenHostility.HostileTo), new[] { typeof(Thing), typeof(Faction) })]
internal static class Patch_ReplicaHostileToPlayer
{
    public static bool Prefix(Thing __0, Faction __1, ref bool __result)
    {
        if (ReplicaClientManager.ActiveParent == null || __1?.def?.isPlayer != true ||
            !ReplicaHostility.TryGet(__0, out bool hostile)) return true;
        __result = hostile;
        return false;
    }
}
