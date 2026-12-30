using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using RimWorld;
using Verse;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Suppresses random warrant spawning on PureCoop replicas, mirrors Simple Warrants
/// active/available/accepted entries into safe display shells (with real non-null target
/// Pawn/Thing/AnimalRace &amp; issuer so MainTabWindow_Warrants draws with 0 NREs),
/// and forwards Accept/Reject actions to Host via OnGlobal. Zero hard dependency.
/// </summary>
internal sealed class SimpleWarrantsCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.simplewarrants";
    public string TargetModPackageId => "";

    public sealed record WarrantSummaryDto(
        string LoadId,
        string Kind,
        int Reward,
        int RewardForDead,
        int RewardForLiving,
        string Reason,
        int Status,
        string Message,
        int CreatedTick,
        int TickToBeCompleted,
        string IssuerName,
        string IssuerDef,
        string TargetDefName,
        string TargetStuffDef,
        string TargetName,
        bool Accepted);

    public sealed record SnapshotDto(int LastWarrantId, List<WarrantSummaryDto> Warrants);
    public sealed record ActionDto(string LoadId, string Action);

    private static Type? _mgrType;
    private static Type? _warrantBaseType;
    private static Type? _warrantArtifactType;
    private static Type? _warrantPawnType;
    private static Type? _warrantTameType;
    private static FieldInfo? _instanceField;
    private static FieldInfo? _availableField;
    private static FieldInfo? _acceptedField;
    private static FieldInfo? _lastIdField;
    private static IGlobalModRequest<ActionDto>? _actionRequest;
    private static readonly Dictionary<string, Thing> ShellThingCache = new(StringComparer.Ordinal);
    private static bool _active;

    internal static List<WarrantSummaryDto> SyncedSummary { get; private set; } = [];

    public void Initialize(IRimSphereCompatHost host)
    {
        _mgrType = AccessTools.TypeByName("SimpleWarrants.WarrantsManager");
        if (_mgrType == null) return;
        _warrantBaseType = AccessTools.TypeByName("SimpleWarrants.Warrant");
        _warrantArtifactType = AccessTools.TypeByName("SimpleWarrants.Warrant_Artifact");
        _warrantPawnType = AccessTools.TypeByName("SimpleWarrants.Warrant_Pawn");
        _warrantTameType = AccessTools.TypeByName("SimpleWarrants.Warrant_TameAnimal");
        _instanceField = _mgrType.GetField("Instance", BindingFlags.Public | BindingFlags.Static);
        _availableField = _mgrType.GetField("availableWarrants", BindingFlags.Public | BindingFlags.Instance);
        _acceptedField = _mgrType.GetField("acceptedWarrants", BindingFlags.Public | BindingFlags.Instance);
        _lastIdField = _mgrType.GetField("lastWarrantID", BindingFlags.Public | BindingFlags.Instance);
        _active = _instanceField != null;
        if (!_active) return;

        host.MirrorGlobal<SnapshotDto>("warrants", Read, Apply, version: 2);
        _actionRequest = host.OnGlobal<ActionDto>("action", ExecuteAction,
            valid: a => !string.IsNullOrEmpty(a.LoadId) && a.Action is "Accept" or "Reject", version: 1);
    }

    // Read the active warrants for the shared view.
    private static SnapshotDto Read()
    {
        var list = new List<WarrantSummaryDto>();
        object? mgr = _instanceField?.GetValue(null);
        if (!_active || mgr == null) return new SnapshotDto(0, list);
        int lastId = _lastIdField?.GetValue(mgr) is int id ? id : 0;

        void AddFrom(FieldInfo? field, bool accepted)
        {
            if (field?.GetValue(mgr) is not IEnumerable en) return;
            foreach (var w in en)
            {
                if (w == null || list.Count >= 64) continue;
                var wt = w.GetType();
                string loadId = GetField<string>(w, "loadID") ?? string.Empty;
                int reward = GetField<int>(w, "reward");
                if (reward == 0) reward = GetField<int>(w, "Reward");
                int rewardDead = GetField<int>(w, "rewardForDead");
                int rewardLiving = GetField<int>(w, "rewardForLiving");
                string reason = Clip(GetField<string>(w, "reason"), 120);
                int status = 0;
                var stObj = wt.GetField("status", BindingFlags.Public | BindingFlags.Instance)?.GetValue(w);
                if (stObj is Enum se) status = Convert.ToInt32(se);
                string message = Clip(GetField<string>(w, "message"), 200);
                int created = GetField<int>(w, "createdTick");
                int due = GetField<int>(w, "tickToBeCompleted");
                var issuer = wt.GetField("issuer", BindingFlags.Public | BindingFlags.Instance)?.GetValue(w) as Faction;
                string targetDef = string.Empty;
                string targetStuff = string.Empty;
                string targetName = string.Empty;
                var thing = wt.GetField("thing", BindingFlags.Public | BindingFlags.Instance)?.GetValue(w) as Thing;
                if (thing is Corpse c && c.InnerPawn != null) thing = c.InnerPawn;
                if (thing is Pawn tp)
                {
                    targetDef = tp.kindDef?.defName ?? tp.def?.defName ?? string.Empty;
                    targetName = Clip(tp.Name?.ToStringFull ?? tp.LabelShortCap, 80);
                }
                else if (thing != null)
                {
                    targetDef = thing.def?.defName ?? string.Empty;
                    targetStuff = thing.Stuff?.defName ?? string.Empty;
                    targetName = Clip(thing.LabelCap, 80);
                }
                else if (wt.GetField("AnimalRace", BindingFlags.Public | BindingFlags.Instance)?.GetValue(w) is PawnKindDef ak)
                {
                    targetDef = ak.defName;
                    targetName = Clip(ak.LabelCap, 80);
                }
                list.Add(new WarrantSummaryDto(
                    loadId, wt.Name, reward, rewardDead, rewardLiving, reason, status, message, created, due,
                    Clip(issuer?.Name, 64), issuer?.def?.defName ?? string.Empty,
                    targetDef, targetStuff, targetName, accepted));
            }
        }

        AddFrom(_availableField, accepted: false);
        AddFrom(_acceptedField, accepted: true);
        return new SnapshotDto(lastId, list);
    }

    private static IList? EnsureList(object mgr, FieldInfo? field)
    {
        if (field == null) return null;
        if (field.GetValue(mgr) is IList existing) return existing;
        var created = Activator.CreateInstance(field.FieldType) as IList;
        if (created != null) field.SetValue(mgr, created);
        return created;
    }

    // Bind warrant data to the host's targets.
    private static void Apply(SnapshotDto snap)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        object? mgr = _instanceField?.GetValue(null);
        if (mgr == null) return;
        _lastIdField?.SetValue(mgr, snap.LastWarrantId);
        SyncedSummary = snap.Warrants ?? [];

        var availList = EnsureList(mgr, _availableField);
        var accList = EnsureList(mgr, _acceptedField);
        if (availList == null || accList == null) return;

        var activeIds = new HashSet<string>(SyncedSummary.Select(x => x.LoadId), StringComparer.Ordinal);
        foreach (var stale in ShellThingCache.Keys.Where(k => !activeIds.Contains(k)).ToArray())
            ShellThingCache.Remove(stale);

        availList.Clear();
        accList.Clear();
        Faction? fallbackIssuer = Find.FactionManager?.AllFactionsListForReading.FirstOrDefault(f => f != null && !f.IsPlayer);

        foreach (var dto in SyncedSummary)
        {
            Type? targetType = dto.Kind switch
            {
                "Warrant_Artifact" => _warrantArtifactType,
                "Warrant_TameAnimal" => _warrantTameType,
                _ => _warrantPawnType ?? _warrantArtifactType
            };
            if (targetType == null) continue;
            try
            {
                object? shell = Activator.CreateInstance(targetType);
                if (shell == null) continue;
                SetField(shell, "loadID", dto.LoadId);
                SetField(shell, "message", dto.Message);
                SetField(shell, "createdTick", dto.CreatedTick);
                SetField(shell, "tickToBeCompleted", dto.TickToBeCompleted);
                if (targetType.GetField("status", BindingFlags.Public | BindingFlags.Instance) is { } sf && sf.FieldType.IsEnum)
                    sf.SetValue(shell, Enum.ToObject(sf.FieldType, Math.Max(0, dto.Status)));

                Faction? issuer = Find.FactionManager?.AllFactionsListForReading.FirstOrDefault(f =>
                    !string.IsNullOrEmpty(dto.IssuerName) && f.Name == dto.IssuerName)
                    ?? Find.FactionManager?.AllFactionsListForReading.FirstOrDefault(f =>
                    !string.IsNullOrEmpty(dto.IssuerDef) && f.def?.defName == dto.IssuerDef)
                    ?? fallbackIssuer;
                if (issuer != null) SetField(shell, "issuer", issuer);

                if (dto.Kind == "Warrant_Artifact")
                {
                    SetField(shell, "reward", dto.Reward);
                    if (!ShellThingCache.TryGetValue(dto.LoadId, out var art))
                    {
                        var def = (!string.IsNullOrEmpty(dto.TargetDefName)
                            ? DefDatabase<ThingDef>.GetNamedSilentFail(dto.TargetDefName) : null)
                            ?? ThingDefOf.Silver;
                        var stuff = !string.IsNullOrEmpty(dto.TargetStuffDef)
                            ? DefDatabase<ThingDef>.GetNamedSilentFail(dto.TargetStuffDef) : null;
                        if (def.MadeFromStuff && stuff == null) stuff = GenStuff.DefaultStuffFor(def);
                        art = ThingMaker.MakeThing(def, stuff);
                        ShellThingCache[dto.LoadId] = art;
                    }
                    SetField(shell, "thing", art);
                }
                else if (dto.Kind == "Warrant_TameAnimal")
                {
                    SetField(shell, "Reward", dto.Reward);
                    var kind = (!string.IsNullOrEmpty(dto.TargetDefName)
                        ? DefDatabase<PawnKindDef>.GetNamedSilentFail(dto.TargetDefName) : null)
                        ?? DefDatabase<PawnKindDef>.AllDefsListForReading.FirstOrDefault(k => k.RaceProps.Animal);
                    if (kind != null) SetField(shell, "AnimalRace", kind);
                }
                else
                {
                    SetField(shell, "reason", dto.Reason ?? string.Empty);
                    SetField(shell, "rewardForDead", dto.RewardForDead);
                    SetField(shell, "rewardForLiving", dto.RewardForLiving);
                    if (!ShellThingCache.TryGetValue(dto.LoadId, out var pawnThing))
                    {
                        var kind = (!string.IsNullOrEmpty(dto.TargetDefName)
                            ? DefDatabase<PawnKindDef>.GetNamedSilentFail(dto.TargetDefName) : null)
                            ?? PawnKindDefOf.Colonist;
                        var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(
                            kind, issuer, PawnGenerationContext.NonPlayer,
                            forceGenerateNewPawn: true, canGeneratePawnRelations: false,
                            allowFood: false, allowAddictions: false, forceNoGear: true));
                        if (p != null)
                        {
                            ReplicaWorldIsolation.Mark(p);
                            if (!string.IsNullOrWhiteSpace(dto.TargetName))
                                p.Name = new NameSingle(dto.TargetName);
                            pawnThing = p;
                            ShellThingCache[dto.LoadId] = p;
                        }
                    }
                    if (pawnThing != null) SetField(shell, "thing", pawnThing);
                }

                (dto.Accepted ? accList : availList).Add(shell);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 重建悬赏展示项失败：{ex.GetBaseException().Message}", 508291);
            }
        }
    }

    private static bool ExecuteAction(ActionDto act)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        object? mgr = _instanceField?.GetValue(null);
        if (mgr == null) return false;
        if (act.Action == "Accept" && _availableField?.GetValue(mgr) is IEnumerable av)
        {
            foreach (var w in av)
            {
                if (w == null || GetField<string>(w, "loadID") != act.LoadId) continue;
                var m = w.GetType().GetMethod("Accept", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m != null) { m.Invoke(w, null); return true; }
            }
        }
        else if (act.Action == "Reject" && _availableField?.GetValue(mgr) is IList avList)
        {
            for (int i = 0; i < avList.Count; i++)
            {
                var w = avList[i];
                if (w == null || GetField<string>(w, "loadID") != act.LoadId) continue;
                avList.RemoveAt(i);
                return true;
            }
        }
        return false;
    }

    internal static bool RequestAction(string loadId, string action) =>
        _active && _actionRequest != null && _actionRequest.TryRequest(new ActionDto(loadId, action));

    private static T? GetField<T>(object target, string name)
    {
        var f = target.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return f != null && f.GetValue(target) is T val ? val : default;
    }

    private static void SetField(object target, string name, object? val) =>
        target.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(target, val);

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    [HarmonyPatch]
    private static class SuppressReplicaWarrantGen
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("SimpleWarrants.WarrantsManager")
                ?.GetMethod("StartedNewGame", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

        private static bool Prepare() => TargetMethod() != null;

        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }

    [HarmonyPatch]
    private static class ForwardReplicaWarrantAccept
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var name in new[] { "SimpleWarrants.Warrant_Pawn", "SimpleWarrants.Warrant_Artifact", "SimpleWarrants.Warrant_TameAnimal" })
            {
                var m = AccessTools.TypeByName(name)
                    ?.GetMethod("Accept", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m != null) yield return m;
            }
        }

        private static bool Prepare() => TargetMethods().Any();

        private static bool Prefix(object __instance)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || _warrantBaseType == null) return true;
            string? loadId = GetField<string>(__instance, "loadID");
            if (!string.IsNullOrEmpty(loadId)) RequestAction(loadId, "Accept");
            return false;
        }
    }
}
