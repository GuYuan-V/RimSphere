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

    public static ReplicaResearch? Capture(Map map)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica || !map.IsPlayerHome ||
            ReplicaClientManager.IsReplicaMap(map) || Find.ResearchManager is not { } manager) return null;

        var state = new ReplicaResearch { GravEngineInspected = manager.gravEngineInspected };
        foreach (var tab in DefDatabase<ResearchTabDef>.AllDefsListForReading)
            if (manager.TabInfoVisible(tab)) state.VisibleTabs.Add(tab.defName);

        var current = manager.GetProject();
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
                else if (project.CanStartNow) flags |= Flags.CanStart;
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
        AccessTools.Field(typeof(ResearchManager), "currentProj").SetValue(view, current);
        AccessTools.Field(typeof(ResearchManager), "progress").SetValue(view, progress);
        AccessTools.Field(typeof(ResearchManager), "anomalyKnowledge").SetValue(view, knowledge);
        AccessTools.Field(typeof(ResearchManager), "techprints").SetValue(view, prints);
        AccessTools.Field(typeof(ResearchManager), "tabInfoVisibility").SetValue(view, tabs);

        if (!reuse)
        {
            original = Current.Game.researchManager;
            Current.Game.researchManager = projection = view;
        }
        availability = status;
        if (pending.Project != null && view.IsCurrentProject(pending.Project) == pending.Start)
            pending = default;
    }

    public static void Clear()
    {
        if (original != null && projection != null && ReferenceEquals(Current.Game?.researchManager, projection))
            Current.Game.researchManager = original;
        projection = original = null;
        availability.Clear();
        pending = default;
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
        if ((ReplicaClientManager.CurrentPermissions & ColonyPermissionFlags.BuildAndPlan) == 0)
        {
            Messages.Message("没有更改研究项目的规划权限。", MessageTypeDefOf.RejectInput, false);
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
            return "研究请求与当前殖民地不匹配。";
        var manager = Find.ResearchManager;
        var project = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(cmd.DefName);
        if (project == null || (project.knowledgeCategory != null && !ModsConfig.AnomalyActive))
            return "房主没有该研究项目。";
        var current = manager.GetProject(project.knowledgeCategory);
        if (cmd.BoolFlag ? current == project : current == null) return null;
        if ((current?.defName ?? string.Empty) != cmd.StuffDefName || (!cmd.BoolFlag && current != project))
            return "研究项目已改变，请确认最新进度后重试。";
        if (cmd.BoolFlag)
        {
            if (!project.CanStartNow || (project.tab != null && !manager.TabInfoVisible(project.tab)))
                return "房主尚未满足该项目的研究条件。";
            manager.SetCurrentProject(project);
        }
        else manager.StopProject(project);
        return null;
    }
}

[HarmonyPatch(typeof(ResearchManager), nameof(ResearchManager.SetCurrentProject))]
internal static class Patch_ReplicaStartResearch
{
    public static bool Prefix(ResearchManager __instance, ResearchProjectDef __0) =>
        ReplicaResearchSync.RouteInput(__instance, __0, true);
}

[HarmonyPatch(typeof(ResearchManager), nameof(ResearchManager.StopProject))]
internal static class Patch_ReplicaStopResearch
{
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
