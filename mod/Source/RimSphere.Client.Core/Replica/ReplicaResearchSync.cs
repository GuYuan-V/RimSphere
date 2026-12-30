using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using Flags = RimSphere.Protocol.ReplicaResearchFlags;

namespace RimSphere.Client.Replica;

internal static class ReplicaResearchSync
{
    private static ResearchManager? original;
    private static ResearchManager? projection;
    private static Dictionary<ResearchProjectDef, Flags> availability = new();
    private static (ResearchProjectDef? Project, bool Start, string? Previous, float Until) pending;
    private static ulong _lastAppliedHash;
    private static bool _hasAppliedHash;
    private static readonly System.Reflection.FieldInfo CurrentProjField = AccessTools.Field(typeof(ResearchManager), "currentProj");
    private static readonly System.Reflection.FieldInfo ProgressField = AccessTools.Field(typeof(ResearchManager), "progress");
    private static readonly System.Reflection.FieldInfo AnomalyKnowledgeField = AccessTools.Field(typeof(ResearchManager), "anomalyKnowledge");
    private static readonly System.Reflection.FieldInfo TechprintsField = AccessTools.Field(typeof(ResearchManager), "techprints");
    private static readonly System.Reflection.FieldInfo TabInfoVisibilityField = AccessTools.Field(typeof(ResearchManager), "tabInfoVisibility");

    private static ulong HashState(ReplicaResearch state)
    {
        ulong h = 14695981039346656037UL;
        void Mix(ulong v) { h = (h ^ v) * 1099511628211UL; }
        void MixStr(string s) { for (int i = 0; i < s.Length; i++) Mix(s[i]); Mix(0xFF); }
        Mix(state.GravEngineInspected ? 1UL : 0UL);
        Mix((ulong)state.VisibleTabs.Count);
        for (int i = 0; i < state.VisibleTabs.Count; i++) MixStr(state.VisibleTabs[i]);
        Mix((ulong)state.Projects.Count);
        for (int i = 0; i < state.Projects.Count; i++)
        {
            var p = state.Projects[i];
            MixStr(p.DefName);
            Mix((ulong)BitConverter.SingleToInt32Bits(p.Progress));
            Mix((ulong)p.Techprints);
            Mix((ulong)p.Flags);
        }
        return h;
    }

    // Semi-Random Research rejects direct ResearchManager starts. Its own UI
    // first checks the offer list and category lock, then commits through the
    // world tracker. Never reroll or generate choices while sampling a map.
    private static class SemiRandom
    {
        private static readonly Type? Utility = AccessTools.TypeByName("CM_Semi_Random_Research.SemiRandomResearchUtility");
        private static readonly Type? Tracker = Utility?.Assembly.GetType("CM_Semi_Random_Research.ResearchTracker");
        private static readonly System.Reflection.PropertyInfo? Enabled = Utility?.GetProperty("IsControllingResearchSelection");
        private static readonly System.Reflection.PropertyInfo? Instance = Utility?.GetProperty("Tracker");
        private static readonly System.Reflection.MethodInfo? Peek = Tracker?.GetMethod("PeekAvailableProjects", Type.EmptyTypes);
        private static readonly System.Reflection.MethodInfo? Allowed = Tracker?.GetMethod("PlayerCanStartProject", [typeof(ResearchProjectDef)]);
        private static readonly System.Reflection.MethodInfo? Key = Tracker?.GetMethod("GetCategoryKey", [typeof(ResearchProjectDef)]);
        private static readonly System.Reflection.MethodInfo? Set = Tracker?.GetMethod("SetCurrentProjectByKey", [typeof(ResearchProjectDef), typeof(string)]);
        private static readonly System.Reflection.MethodInfo? Commission = Utility?.Assembly.GetType("CM_Semi_Random_Research.Compatibility")
            ?.GetMethod("IsCommissionProject", [typeof(ResearchProjectDef)]);

        internal static object? Current => Enabled?.GetValue(null) is true ? Instance?.GetValue(null) : null;

        private static readonly System.Reflection.FieldInfo? AvailField =
            Tracker?.GetField("currentAvailableProjects", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        private static readonly System.Reflection.FieldInfo? LastOfferedField =
            Tracker?.GetField("lastOfferedProjects", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        private static readonly System.Reflection.FieldInfo? RerolledField =
            Tracker?.GetField("rerolled", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        internal static ReplicaSemiRandomData? CaptureState()
        {
            if (Current is not { } tracker) return null;
            var data = new ReplicaSemiRandomData { Active = true };
            if (AvailField?.GetValue(tracker) is IEnumerable<ResearchProjectDef> avail)
                foreach (var p in avail)
                    if (p != null && data.Offers.Count < ReplicaColonyExtras.MaxResearchEntries)
                        data.Offers.Add(p.defName);
            if (RerolledField?.GetValue(tracker) is Dictionary<string, bool> rr)
                data.Rerolled = rr.Values.Any(v => v);
            return data;
        }

        internal static void ApplyState(ReplicaSemiRandomData? data)
        {
            if (data == null || !data.Active || Instance?.GetValue(null) is not { } tracker) return;
            var resolved = new List<ResearchProjectDef>(data.Offers.Count);
            foreach (var name in data.Offers)
                if (DefDatabase<ResearchProjectDef>.GetNamedSilentFail(name) is { } p)
                    resolved.Add(p);
            if (AvailField?.GetValue(tracker) is List<ResearchProjectDef> avail)
            {
                avail.Clear();
                avail.AddRange(resolved);
            }
            LastOfferedField?.SetValue(tracker, new List<ResearchProjectDef>(resolved));
            if (RerolledField?.GetValue(tracker) is Dictionary<string, bool> rr)
            {
                foreach (var key in rr.Keys.ToArray()) rr[key] = data.Rerolled;
            }
        }

        internal static HashSet<ResearchProjectDef>? Choices(object? tracker)
        {
            if (tracker == null) return null;
            var choices = new HashSet<ResearchProjectDef>();
            if (Peek?.Invoke(tracker, null) is IEnumerable<ResearchProjectDef> offered)
                foreach (var project in offered)
                    if (project != null && Allowed?.Invoke(tracker, [project]) is true)
                        choices.Add(project);
            return choices;
        }

        internal static bool IsCommission(ResearchProjectDef project) => Commission?.Invoke(null, [project]) is true;

        internal static bool Commit(object tracker, ResearchProjectDef project, bool start)
        {
            if (Set == null || Key?.Invoke(null, [project]) is not string key || string.IsNullOrEmpty(key)) return false;
            if (start && Choices(tracker)?.Contains(project) != true) return false;
            Set.Invoke(tracker, [start ? project : null, key]);
            return true;
        }
    }

    public static ReplicaResearch? Capture(Map map)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica || !map.IsPlayerHome ||
            ReplicaClientManager.IsReplicaMap(map) || Find.ResearchManager is not { } manager) return null;

        var state = new ReplicaResearch { GravEngineInspected = manager.gravEngineInspected };
        foreach (var tab in DefDatabase<ResearchTabDef>.AllDefsListForReading)
            if (manager.TabInfoVisible(tab)) state.VisibleTabs.Add(tab.defName);

        var current = manager.GetProject();
        var choices = SemiRandom.Choices(SemiRandom.Current);
        foreach (var project in DefDatabase<ResearchProjectDef>.AllDefsListForReading)
        {
            try
            {
                float points = manager.GetProgress(project);
                if (!float.IsFinite(points) || points < 0) points = 0;
                int prints = Math.Max(0, manager.GetTechprints(project));
                Flags flags = project == current ? Flags.Current : Flags.None;
                if (ModsConfig.AnomalyActive && project.knowledgeCategory != null &&
                    manager.GetProject(project.knowledgeCategory) == project)
                    flags |= Flags.CurrentKnowledge;
                if (project.IsFinished) flags |= Flags.Finished;
                else if (project.IsHidden) flags |= Flags.Hidden;
                else if (project.CanStartNow && (choices == null || choices.Contains(project)))
                    flags |= Flags.CanStart;
                if (flags != Flags.None || points > 0 || prints > 0)
                    state.Projects.Add(new ReplicaResearchProject(project.defName, points, prints, flags));
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法读取研究 {project.defName}：{ex.Message}", 12153402 + project.index);
            }
        }
        return state;
    }

    // Restore research progress and the current project.
    public static void Apply(Map map, ReplicaResearch? state)
    {
        if (state == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            ReplicaClientManager.ActiveParent == null || map.Disposed ||
            !ReferenceEquals(map.Parent, ReplicaClientManager.ActiveParent)) return;

        // A separate manager lives only in the temporary co-op game. Fill its display
        // data directly. FinishProject/SetCurrentProject would run mod hooks, signals,
        // global research effects and our own input forwarding.
        // Keep a stable reference for an open research window and modded tabs.
        bool reuse = projection != null && ReferenceEquals(Current.Game.researchManager, projection);
        ulong hash = HashState(state);
        if (reuse && _hasAppliedHash && hash == _lastAppliedHash)
            return;
        var view = reuse ? projection! : new ResearchManager();
        view.gravEngineInspected = state.GravEngineInspected;
        if (ModsConfig.AnomalyActive)
            foreach (var slot in view.CurrentAnomalyKnowledgeProjects) slot.project = null;
        var status = new Dictionary<ResearchProjectDef, Flags>(state.Projects.Count);
        var progress = new Dictionary<ResearchProjectDef, float>();
        var knowledge = new Dictionary<ResearchProjectDef, float>();
        var prints = new Dictionary<ResearchProjectDef, int>();
        var tabs = new DefMap<ResearchTabDef, bool>();
        foreach (string name in state.VisibleTabs)
            if (DefDatabase<ResearchTabDef>.GetNamedSilentFail(name) is { } tab) tabs[tab] = true;
        ResearchProjectDef? current = null;
        foreach (var item in state.Projects)
        {
            var project = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(item.DefName);
            if (project == null) continue;
            status[project] = item.Flags;
            if ((item.Flags & Flags.Current) != 0) current = project;
            if (ModsConfig.AnomalyActive && project.knowledgeCategory != null &&
                (item.Flags & Flags.CurrentKnowledge) != 0)
            {
                foreach (var slot in view.CurrentAnomalyKnowledgeProjects)
                    if (slot.category == project.knowledgeCategory) slot.project = project;
            }
            if (item.Techprints > 0) prints[project] = item.Techprints;
            // IsFinished is derived from points and local cost. Keep completion in
            // sync even when a mod changes the displayed cost on this computer.
            float points = (item.Flags & Flags.Finished) != 0 ? project.Cost :
                Math.Min(item.Progress, MathF.BitDecrement(project.Cost));
            if (points > 0) (project.baseCost > 0 ? progress : knowledge)[project] = points;
        }
        CurrentProjField.SetValue(view, current);
        ProgressField.SetValue(view, progress);
        AnomalyKnowledgeField.SetValue(view, knowledge);
        TechprintsField.SetValue(view, prints);
        TabInfoVisibilityField.SetValue(view, tabs);
        _lastAppliedHash = hash;
        _hasAppliedHash = true;

        if (!reuse)
        {
            original = Current.Game.researchManager;
            Current.Game.researchManager = projection = view;
        }
        availability = status;
        if (pending.Project != null && view.IsCurrentProject(pending.Project) == pending.Start)
            pending = default;
    }

    internal static ReplicaSemiRandomData? CaptureSemiRandom()
    {
        try { return SemiRandom.CaptureState(); }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 读取半随机研究状态失败：{ex.GetBaseException().Message}", 12153405);
            return null;
        }
    }

    internal static void ApplySemiRandom(ReplicaSemiRandomData? data)
    {
        if (data == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        try { SemiRandom.ApplyState(data); }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 同步半随机研究状态失败：{ex.GetBaseException().Message}", 12153406);
        }
    }

    public static void Clear()
    {
        if (original != null && projection != null && ReferenceEquals(Current.Game?.researchManager, projection))
            Current.Game.researchManager = original;
        projection = original = null;
        availability.Clear();
        pending = default;
        _lastAppliedHash = 0;
        _hasAppliedHash = false;
    }

    // Buildings, entity discoveries and facilities may not exist on the guest's
    // map yet. Use the host's eligibility while keeping its start-time validation.
    public static bool UseLocalRequirement(ResearchProjectDef project, Flags flag, ref bool result)
    {
        if (projection == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !ReferenceEquals(Current.Game.researchManager, projection)) return true;
        result = (availability.GetValueOrDefault(project) & flag) != 0;
        return false;
    }

    public static bool RouteInput(ResearchManager manager, ResearchProjectDef project, bool start)
    {
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || ReplicaClientManager.ActiveParent == null ||
            !ReferenceEquals(manager, Current.Game.researchManager)) return true;
        if (project == null || manager != projection || !RimSphereRuntime.IsConnected ||
            !ReplicaClientManager.HasActiveReplica) return false;
        if (!ReplicaClientManager.CurrentPermissions.CanManageResearch())
        {
            Messages.Message(RimText.Get("没有研究项目管理权限。"), MessageTypeDefOf.RejectInput, false);
            return false;
        }
        if (manager.IsCurrentProject(project) == start) return false;
        string previous = manager.GetProject(project.knowledgeCategory)?.defName ?? string.Empty;
        float now = Time.realtimeSinceStartup;
        if (pending.Project == project && pending.Start == start && pending.Previous == previous &&
            now < pending.Until) return false;
        pending = (project, start, previous, now + 2f);
        RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            RequestId = Guid.NewGuid().ToString("N")[..10],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            Kind = RemoteCommandKind.SetResearchProject,
            DefName = project.defName,
            StuffDefName = previous,
            BoolFlag = start
        });
        return false;
    }

    // The relay checks co-op membership and BuildAndPlan. Revalidate against
    // the host's actual project so a delayed click cannot replace a newer choice.
    public static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica || map.Disposed || !map.IsPlayerHome ||
            ReplicaClientManager.IsReplicaMap(map) || string.IsNullOrEmpty(cmd.SettlementKey) ||
            !string.Equals(Current.Game?.GetComponent<RimSphereGameComponent>()?.SettlementKey,
                cmd.SettlementKey, StringComparison.OrdinalIgnoreCase))
            return RimText.Get("研究请求与当前殖民地不匹配。");
        var manager = Find.ResearchManager;
        var project = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(cmd.DefName);
        if (project == null || (project.knowledgeCategory != null && !ModsConfig.AnomalyActive))
            return RimText.Get("房主没有该研究项目。");
        var current = manager.GetProject(project.knowledgeCategory);
        if (cmd.BoolFlag ? current == project : current == null) return null;
        if ((current?.defName ?? string.Empty) != cmd.StuffDefName || (!cmd.BoolFlag && current != project))
            return RimText.Get("研究项目已改变，请确认最新进度后重试。");
        if (cmd.BoolFlag && (!project.CanStartNow || (project.tab != null && !manager.TabInfoVisible(project.tab))))
            return RimText.Get("房主尚未满足该项目的研究条件。");
        try
        {
            if (SemiRandom.Current is { } tracker && !SemiRandom.IsCommission(project))
            {
                if (!SemiRandom.Commit(tracker, project, cmd.BoolFlag))
                    return RimText.Get("该研究不在房主当前可选的研究项目中。");
            }
            else if (cmd.BoolFlag) manager.SetCurrentProject(project);
            else manager.StopProject(project);
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 操作研究 {project.defName} 失败：{ex.GetBaseException().Message}", 12153400);
            return RimText.Get("房主的研究管理器执行失败，请刷新后重试。");
        }
        // Other mods may suppress the original method with a Harmony prefix.
        // A silent veto must not produce a successful remote acknowledgement.
        if (manager.GetProject(project.knowledgeCategory) != (cmd.BoolFlag ? project : null))
            return RimText.Get("房主的研究管理器未应用该操作，请刷新后重试。");
        return null;
    }
}

[HarmonyPatch(typeof(ResearchManager), nameof(ResearchManager.SetCurrentProject))]
internal static class Patch_ReplicaStartResearch
{
    // Route a guest click before another mod can suppress the local setter.
    // Host requests still pass all host-side research restrictions.
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(ResearchManager __instance, ResearchProjectDef __0) =>
        ReplicaResearchSync.RouteInput(__instance, __0, true);
}

[HarmonyPatch(typeof(ResearchManager), nameof(ResearchManager.StopProject))]
internal static class Patch_ReplicaStopResearch
{
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(ResearchManager __instance, ResearchProjectDef __0) =>
        ReplicaResearchSync.RouteInput(__instance, __0, false);
}

[HarmonyPatch(typeof(ResearchProjectDef), nameof(ResearchProjectDef.CanStartNow), MethodType.Getter)]
internal static class Patch_ReplicaCanStartResearch
{
    public static bool Prefix(ResearchProjectDef __instance, ref bool __result) =>
        ReplicaResearchSync.UseLocalRequirement(__instance, Flags.CanStart, ref __result);
}

[HarmonyPatch(typeof(ResearchProjectDef), nameof(ResearchProjectDef.IsHidden), MethodType.Getter)]
internal static class Patch_ReplicaHiddenResearch
{
    public static bool Prefix(ResearchProjectDef __instance, ref bool __result) =>
        ReplicaResearchSync.UseLocalRequirement(__instance, Flags.Hidden, ref __result);
}
