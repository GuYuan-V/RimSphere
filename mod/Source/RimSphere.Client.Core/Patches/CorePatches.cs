using System.Reflection;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace RimSphere.Client.Patches;

[HarmonyPatch(typeof(Root), nameof(Root.Update))]
public static class Patch_RootUpdate
{
    private static bool _played;

    public static void Postfix(Root __instance)
    {
        try
        {
            // Loading a save and creating a guest world can temporarily set ProgramState.Entry
            // without ever returning to the menu. Only a real scene change ends the session.
            if (__instance is Root_Play && Current.ProgramState == ProgramState.Playing)
                _played = true;
            else if (_played && __instance is Root_Entry)
            {
                _played = false;
                RimSphereRuntime.ReturnedToMenu();
            }
            RimSphereRuntime.MainThreadUpdate();
        }
        catch (Exception ex)
        {
            RimSphereLog.Error("CLIENT", "MainThreadUpdate 异常", ex);
            Log.ErrorOnce($"[RimSphere] MainThreadUpdate error: {ex}", 4918201);
        }
    }
}

[HarmonyPatch(typeof(OptionListingUtility), nameof(OptionListingUtility.DrawOptionListing))]
public static class Patch_MainMenuButton
{
    public static void Prefix(List<ListableOption> optList)
    {
        if (Current.ProgramState != ProgramState.Entry || optList == null)
            return;

        // Only inject into the primary play options column (contains "NewColony").
        string newColonyLabel = "NewColony".Translate();
        if (!optList.Any(o => o.label == newColonyLabel))
            return;

        string mpLabel = "RimSphere_MainMenuButton".Translate();
        if (optList.Any(o => o.label == mpLabel))
            return;

        int insertIndex = Math.Min(2, optList.Count);
        optList.Insert(insertIndex, new ListableOption(mpLabel, () =>
        {
            Find.WindowStack.Add(new UI.Dialog_JoinRimSphere());
        }));
    }
}

/// <summary>
/// Streamlines founding an independent colony on a shared RimSphere planet:
/// pick a scenario ONLY -> auto-assign default storyteller & server-locked world params ->
/// generate shared planet cleanly -> jump straight to landing site selection!
/// </summary>
[HarmonyPatch(typeof(Page_SelectScenario), nameof(Page_SelectScenario.BeginScenarioConfiguration))]
public static class Patch_SkipStorytellerAndWorldParamsOnMultiplayer
{
    public static void Postfix(Page originPage)
    {
        if (!RimSphereRuntime.IsConnected ||
            RimSphereRuntime.ActiveMode != PlayMode.Independent ||
            RimSphereRuntime.ServerWorldNeedsSetup ||
            RimSphereRuntime.ServerWorldParams == null ||
            originPage == null ||
            Current.Game == null)
        {
            return;
        }

        try
        {
            // Use storyteller & difficulty locked by the first player (fallback to Cassandra / Rough).
            WorldParamsDto wpLocked = RimSphereRuntime.ServerWorldParams;
            StorytellerDef stDef = (!string.IsNullOrWhiteSpace(wpLocked.StorytellerDefName)
                    ? DefDatabase<StorytellerDef>.GetNamedSilentFail(wpLocked.StorytellerDefName)
                    : null)
                ?? StorytellerDefOf.Cassandra
                ?? DefDatabase<StorytellerDef>.AllDefs.Where(d => d.listVisible).OrderBy(d => d.listOrder).First();
            DifficultyDef diffDef = (!string.IsNullOrWhiteSpace(wpLocked.DifficultyDefName)
                    ? DefDatabase<DifficultyDef>.GetNamedSilentFail(wpLocked.DifficultyDefName)
                    : null)
                ?? DifficultyDefOf.Rough
                ?? DefDatabase<DifficultyDef>.AllDefsListForReading.First();
            Current.Game.storyteller = new Storyteller(stDef, diffDef);

            // Walk past Page_SelectStoryteller & Page_CreateWorldParams to find landing site page.
            Page? p = originPage.next;
            while (p != null && p is not Page_CreateWorldParams)
                p = p.next;

            Page? landingPage = p?.next;
            if (landingPage == null)
                return;

            landingPage.prev = originPage;
            originPage.next = null;
            originPage.nextAct = () => GenerateServerLockedWorldAndOpen(landingPage);
            RimSphereLog.Info("CLIENT", "已绑定共享星球一键生成：将跳过叙事者与世界参数页，直达着陆点选择。");
        }
        catch (Exception ex)
        {
            RimSphereLog.Error("CLIENT", "跳过创世配置页失败，已回退默认流程", ex);
        }
    }

    private static void GenerateServerLockedWorldAndOpen(Page targetPage)
    {
        WorldParamsDto? wp = RimSphereRuntime.ServerWorldParams;
        if (wp == null)
        {
            Find.WindowStack?.Add(targetPage);
            return;
        }

        var configurable = new HashSet<FactionDef>(FactionGenerator.ConfigurableFactions);
        var factions = new List<FactionDef>();
        foreach (string defName in wp.FactionDefs)
        {
            FactionDef? def = DefDatabase<FactionDef>.GetNamedSilentFail(defName);
            if (def != null && configurable.Contains(def))
                factions.Add(def);
        }

        float coverage = Mathf.Clamp(wp.PlanetCoverage, 0.05f, 1f);
        string seed = string.IsNullOrWhiteSpace(wp.SeedString) ? "rimsphere" : wp.SeedString;
        RimSphereLog.Info("CLIENT", $"正在按服务器参数生成共享星球（种子={seed}，覆盖率={coverage:P0}，派系={(factions.Count > 0 ? factions.Count.ToString() : "默认")}）...");

        LongEventHandler.QueueLongEvent(() =>
        {
            Find.GameInitData.ResetWorldRelatedMapInitData();
            if (wp.DefaultMapSize is >= 50 and <= 500)
                Find.GameInitData.mapSize = wp.DefaultMapSize;
            using (SharedWorldGenGuard.Enter(wp))
            {
                Current.Game.World = WorldGenerator.GenerateWorld(
                    coverage,
                    seed,
                    (OverallRainfall)wp.Rainfall,
                    (OverallTemperature)wp.Temperature,
                    (OverallPopulation)wp.Population,
                    (LandmarkDensity)wp.LandmarkDensity,
                    factions.Count == 0 ? null : factions,
                    wp.Pollution);
            }
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                Find.WindowStack.Add(targetPage);
                World.SharedWorldSync.SyncRemoteSettlements(RimSphereRuntime.Settlements, RimSphereRuntime.LocalPlayerId);
                MemoryUtility.UnloadUnusedUnityAssets();
                Find.World.renderer.RegenerateAllLayersNow();
            });
        }, "GeneratingWorld", doAsynchronously: true, null);
    }
}

/// <summary>
/// Fallback guard: if Page_CreateWorldParams is somehow opened directly while connected,
/// apply server world parameters safely without crashing.
/// </summary>
[HarmonyPatch(typeof(Page_CreateWorldParams), nameof(Page_CreateWorldParams.PreOpen))]
public static class Patch_LockWorldParamsPreOpen
{
    private static readonly FieldInfo? SeedField = AccessTools.Field(typeof(Page_CreateWorldParams), "seedString");
    private static readonly FieldInfo? CoverageField = AccessTools.Field(typeof(Page_CreateWorldParams), "planetCoverage");
    private static readonly FieldInfo? RainfallField = AccessTools.Field(typeof(Page_CreateWorldParams), "rainfall");
    private static readonly FieldInfo? TempField = AccessTools.Field(typeof(Page_CreateWorldParams), "temperature");
    private static readonly FieldInfo? PopField = AccessTools.Field(typeof(Page_CreateWorldParams), "population");
    private static readonly FieldInfo? LandmarkField = AccessTools.Field(typeof(Page_CreateWorldParams), "landmarkDensity");

    public static void Postfix(Page_CreateWorldParams __instance)
    {
        try
        {
            WorldParamsDto? wp = RimSphereRuntime.ServerWorldParams;
            if (!RimSphereRuntime.IsConnected || RimSphereRuntime.ServerWorldNeedsSetup || wp == null) return;

            SeedField?.SetValue(__instance, wp.SeedString);
            CoverageField?.SetValue(__instance, wp.PlanetCoverage);
            RainfallField?.SetValue(__instance, (OverallRainfall)wp.Rainfall);
            TempField?.SetValue(__instance, (OverallTemperature)wp.Temperature);
            PopField?.SetValue(__instance, (OverallPopulation)wp.Population);
            LandmarkField?.SetValue(__instance, (LandmarkDensity)wp.LandmarkDensity);
            __instance.pollution = wp.Pollution;
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("CLIENT", $"锁定世界参数失败：{ex.Message}");
        }
    }
}

[HarmonyPatch(typeof(Page_CreateWorldParams), nameof(Page_CreateWorldParams.DoWindowContents))]
public static class Patch_LockWorldParamsBanner
{
    public static void Postfix(Rect rect)
    {
        try
        {
            if (!RimSphereRuntime.IsConnected || RimSphereRuntime.ServerWorldParams == null) return;
            Rect banner = new Rect(rect.x, rect.y + 42f, rect.width, 24f);
            GUI.color = new Color(0.55f, 0.9f, 1f);
            Widgets.Label(banner, RimSphereRuntime.ServerWorldNeedsSetup
                ? RimText.Get("首个玩家创世模式：你设置的星球、叙事者与地图大小将作为本服统一世界。")
                : "RimSphere_WorldParamsLocked".Translate().ToString());
            GUI.color = Color.white;
        }
        catch
        {
        }
    }
}

[HarmonyPatch(typeof(Dialog_AdvancedGameConfig), nameof(Dialog_AdvancedGameConfig.DoWindowContents))]
public static class Patch_EnforceServerMapSizeAfterAdvancedConfig
{
    public static void Postfix()
    {
        try
        {
            if (!RimSphereRuntime.IsConnected ||
                RimSphereRuntime.ServerWorldNeedsSetup ||
                RimSphereRuntime.LocalRole >= PlayerRole.Admin ||
                RimSphereRuntime.ServerWorldParams is not { DefaultMapSize: >= 50 and <= 500 } wp ||
                Find.GameInitData == null)
            {
                return;
            }
            if (Find.GameInitData.mapSize != wp.DefaultMapSize)
            {
                Find.GameInitData.mapSize = wp.DefaultMapSize;
                Messages.Message(string.Format(RimText.Get("地图大小已由服务器锁定为 {0}x{1}。"), wp.DefaultMapSize, wp.DefaultMapSize), MessageTypeDefOf.NeutralEvent, false);
            }
        }
        catch
        {
        }
    }
}

/// <summary>
/// Thread-local guard active while generating a server-locked shared planet so a single
/// modded faction leader generation error never aborts WorldGenStep_Factions for the rest
/// of the planet.
/// </summary>
internal static class SharedWorldGenGuard
{
    [ThreadStatic] private static int _depth;
    [ThreadStatic] private static WorldParamsDto? _activeParams;

    public static bool IsActive => _depth > 0;
    public static WorldParamsDto? ActiveParams => _depth > 0 ? _activeParams : null;

    public static IDisposable Enter(WorldParamsDto? worldParams = null)
    {
        var previous = _activeParams;
        _depth++;
        if (worldParams != null)
            _activeParams = worldParams;
        return new Scope(previous);
    }

    private sealed class Scope : IDisposable
    {
        private readonly WorldParamsDto? _previous;
        private bool _disposed;

        public Scope(WorldParamsDto? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_depth > 0) _depth--;
            _activeParams = _previous;
        }
    }
}

[HarmonyPatch(typeof(WorldGenStep_Factions), nameof(WorldGenStep_Factions.GenerateFresh))]
public static class Patch_ApplySharedWorldNpcBases
{
    public static void Postfix(PlanetLayer layer)
    {
        if (!SharedWorldGenGuard.IsActive || layer == null) return;
        WorldParamsDto? wp = SharedWorldGenGuard.ActiveParams;
        if (wp == null || wp.NpcSettlements.Count == 0) return;
        World.SharedWorldSync.ApplyAuthoritativeNpcLayer(layer, wp);
    }
}

[HarmonyPatch(typeof(Faction), nameof(Faction.TryGenerateNewLeader))]
public static class Patch_GuardSharedWorldLeaderGen
{
    public static Exception? Finalizer(Faction __instance, ref bool __result, Exception? __exception)
    {
        if (__exception == null || !SharedWorldGenGuard.IsActive)
            return __exception;

        string label = __instance?.Name ?? __instance?.def?.defName ?? "unknown";
        RimSphereLog.Warn("WORLD", $"生成派系「{label}」首领时第三方模组抛出异常，已跳过该首领以保持星球据点一致：{__exception.Message}");
        __result = false;
        return null;
    }
}
