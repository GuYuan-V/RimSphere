using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// Host event hooks

[HarmonyPatch(typeof(Thing), nameof(Thing.SpawnSetup))]
public static class Patch_HostThingSpawned
{
    public static void Postfix(Thing __instance)
    {
        if (!ReplicaHostSampler.IsSamplingAny) return;
        ReplicaHostSampler.NotifyThingSpawned(__instance);
    }
}

[HarmonyPatch(typeof(Thing), nameof(Thing.DeSpawn))]
public static class Patch_HostThingDespawned
{
    public static void Prefix(Thing __instance, out Map? __state)
    {
        __state = ReplicaHostSampler.IsSamplingAny ? __instance.Map : null;
        // Some projectile position getters need the map. Read before DeSpawn clears it.
        if (__state != null && ReplicaShotSampler.IsShot(__instance))
            ReplicaHostSampler.NotifyProjectileRemoved(__state, __instance);
    }

    public static void Postfix(Thing __instance, Map? __state)
    {
        if (__state != null)
            ReplicaHostSampler.NotifyThingDespawned(__instance, __state);
    }
}

[HarmonyPatch]
public static class Patch_HostTerrainChanged
{
    private static readonly FieldInfo? MapField = AccessTools.Field(typeof(TerrainGrid), "map");

    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrain), [typeof(IntVec3), typeof(TerrainDef)]);
        if (AccessTools.Method(typeof(TerrainGrid), nameof(TerrainGrid.SetFoundation), [typeof(IntVec3), typeof(TerrainDef)]) is { } setFoundation)
            yield return setFoundation;
    }

    public static void Postfix(TerrainGrid __instance, IntVec3 c, TerrainDef newTerr)
    {
        if (!ReplicaHostSampler.IsSamplingAny) return;
        if (MapField?.GetValue(__instance) is Map map)
            ReplicaHostSampler.NotifyTerrainChanged(map, c, newTerr);
    }
}

[HarmonyPatch(typeof(RoofGrid), nameof(RoofGrid.SetRoof))]
public static class Patch_HostRoofChanged
{
    private static readonly FieldInfo? MapField = AccessTools.Field(typeof(RoofGrid), "map");

    public static void Postfix(RoofGrid __instance, IntVec3 c, RoofDef def)
    {
        if (!ReplicaHostSampler.IsSamplingAny) return;
        if (MapField?.GetValue(__instance) is Map map)
            ReplicaHostSampler.NotifyRoofChanged(map, c, def);
    }
}

[HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.AddDesignation))]
public static class Patch_HostDesignationAdded
{
    public static void Postfix(DesignationManager __instance, Designation newDes)
    {
        if (!ReplicaHostSampler.IsSamplingAny) return;
        ReplicaHostSampler.NotifyDesignation(__instance.map, newDes, added: true);
    }
}

[HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation))]
public static class Patch_HostDesignationRemoved
{
    public static void Postfix(DesignationManager __instance, Designation des)
    {
        if (!ReplicaHostSampler.IsSamplingAny) return;
        ReplicaHostSampler.NotifyDesignation(__instance.map, des, added: false);
    }
}

[HarmonyPatch]
internal static class Patch_HostProjectileContact
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var type in new[] { typeof(Projectile), typeof(Bullet), typeof(Projectile_Explosive),
                     ReplicaShotSampler.CeType("ProjectileCE"), ReplicaShotSampler.CeType("BulletCE"),
                     ReplicaShotSampler.CeType("ProjectileCE_Explosive") })
        {
            if (type == null || !typeof(Thing).IsAssignableFrom(type)) continue;
            Type[] signature = typeof(Projectile).IsAssignableFrom(type) ? [typeof(Thing), typeof(bool)] : [typeof(Thing)];
            var method = type.GetMethod("Impact", ReplicaShotSampler.Declared, null, signature, null);
            if (method is { IsAbstract: false }) yield return method;
        }
    }

    private static void Prefix(Thing __instance, Thing? __0)
    {
        if (ReplicaHostSampler.IsSamplingAny) ReplicaHostSampler.NotifyProjectileContact(__instance, __0);
    }
}

[HarmonyPatch]
internal static class Patch_HostInstantBeam
{
    private static MethodBase? TargetMethod() =>
        ReplicaShotSampler.CeType("Lasers.LaserBeamCE")?.GetMethod("SpawnBeam", ReplicaShotSampler.Declared,
            null, [typeof(Vector3), typeof(Vector3)], null);
    private static bool Prepare() => TargetMethod()?.DeclaringType?.IsAssignableTo(typeof(Thing)) == true;
    private static void Prefix(Thing __instance, Vector3 __0, Vector3 __1)
    {
        if (ReplicaHostSampler.IsSamplingAny) ReplicaHostSampler.NotifyInstantBeam(__instance, __0, __1);
    }
}

[HarmonyPatch]
public static class Patch_HostExplosion
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        Type[] signature = [typeof(SoundDef), typeof(List<Thing>)];
        yield return AccessTools.DeclaredMethod(typeof(Explosion), nameof(Explosion.StartExplosion), signature);
        var ce = ReplicaShotSampler.CeType("ExplosionCE");
        if (ce != null && typeof(Explosion).IsAssignableFrom(ce) &&
            ce.GetMethod("StartExplosionCE", ReplicaShotSampler.Declared, null, signature, null) is { } method)
            yield return method;
    }

    private static void Prefix(Explosion __instance)
    {
        if (ReplicaHostSampler.IsSamplingAny) ReplicaHostSampler.NotifyExplosion(__instance);
    }
}

// Replica simulation guards

// MapPreTick/MapPostTick don't cover TickList, History or GameEnder. The temporary
// co-op Game must render frames and drain network traffic but never simulate a colony.
[HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
public static class Patch_ReplicaClock
{
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(ref int ___ticksThisFrame, ref TimeSpeed ___curTimeSpeed)
    {
        HomeClock.CheckHome();
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica)
        {
            if (!HomeClock.Frozen) return true;
            ___ticksThisFrame = 0;
            return false;
        }
        // This is a remote display state, not a local player speed command. The public
        // setter can reject changes during screen fades or while a modal is open.
        if (ReplicaClientManager.HostSpeed is TimeSpeed speed) ___curTimeSpeed = speed;
        ___ticksThisFrame = 0;
        return false;
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
public static class Patch_ReplicaSingleTick
{
    [HarmonyPriority(Priority.First)]
    public static bool Prefix() =>
        Current.ProgramState != ProgramState.Playing ||
        (!ReplicaClientManager.ShouldIsolatePureCoopReplica && !HomeClock.Frozen);
}

// Removing the temporary starting pawns can trigger a game-over check outside the tick loop.
[HarmonyPatch]
public static class Patch_ReplicaGameEnd
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(GameEnder), nameof(GameEnder.CheckOrUpdateGameOver));
        yield return AccessTools.Method(typeof(GameEnder), nameof(GameEnder.GameEndTick));
    }

    [HarmonyPriority(Priority.First)]
    public static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
}

[HarmonyPatch(typeof(TimeControls), nameof(TimeControls.DoTimeControlsGUI))]
public static class Patch_ReplicaTimeControls
{
    private static string SpeedText(TimeSpeed? speed) => speed switch
    {
        TimeSpeed.Paused => RimText.Get("已暂停"),
        TimeSpeed.Normal => RimText.Get("正常"),
        TimeSpeed.Fast => RimText.Get("快速"),
        TimeSpeed.Superfast => RimText.Get("超快"),
        TimeSpeed.Ultrafast => RimText.Get("极速"),
        _ => RimText.Get("跟随")
    };

    [HarmonyPriority(Priority.First)]
    public static bool Prefix(Rect __0)
    {
        bool pureCoop = ReplicaClientManager.ShouldIsolatePureCoopReplica;
        bool viewingReplica = ReplicaClientManager.IsReplicaMap(Find.CurrentMap);
        if (!pureCoop && !viewingReplica) return true;

        bool waiting = !ReplicaClientManager.HasActiveReplica ||
            Time.realtimeSinceStartup - ReplicaClientManager.LastHostFrameRealtime > 3f;
        string ownerTag = pureCoop ? RimText.Get("房主") : RimText.Get("对方");
        string label = waiting ? string.Format(RimText.Get("等待{0}同步"), ownerTag) : ReplicaClientManager.HostSpeed switch
        {
            TimeSpeed.Paused => string.Format(RimText.Get("{0}已暂停"), ownerTag),
            TimeSpeed.Normal => string.Format(RimText.Get("{0} · 正常"), ownerTag),
            TimeSpeed.Fast => string.Format(RimText.Get("{0} · 快速"), ownerTag),
            TimeSpeed.Superfast => string.Format(RimText.Get("{0} · 超快"), ownerTag),
            TimeSpeed.Ultrafast => string.Format(RimText.Get("{0} · 极速"), ownerTag),
            _ => string.Format(RimText.Get("跟随{0}"), ownerTag)
        };
        var localSpeed = Find.TickManager?.CurTimeSpeed;
        string home = HomeClock.Applies
            ? string.Format(RimText.Get("共管时自家{0}，切回后恢复「{1}」。"), HomeClock.Description, SpeedText(localSpeed))
            : string.Format(RimText.Get("自家在后台保持「{0}」。"), SpeedText(localSpeed));
        string tip = pureCoop
            ? RimText.Get("共管时由房主控制暂停和速度。")
            : string.Format(RimText.Get("对方基地的暂停与倍速由对方房主控制。\n{0}"), home);
        TextAnchor anchor = Text.Anchor;
        try
        {
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(__0, label);
            TooltipHandler.TipRegion(__0, tip);
            GenUI.AbsorbClicksInRect(__0);
        }
        finally
        {
            Text.Anchor = anchor;
        }
        return false;
    }
}

[HarmonyPatch(typeof(Map), nameof(Map.MapPreTick))]
public static class Patch_FreezeReplicaPreTick
{
    public static bool Prefix(Map __instance) => !ReplicaClientManager.IsReplicaMap(__instance);
}

[HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
public static class Patch_FreezeReplicaPostTick
{
    public static bool Prefix(Map __instance) => !ReplicaClientManager.IsReplicaMap(__instance);
}

[HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
public static class Patch_ReplicaMapUpdateOverlay
{
    public static void Postfix(Map __instance)
    {
        if (ReplicaClientManager.IsReplicaMap(__instance))
            ReplicaClientManager.DrawReplicaOverlays(__instance);
    }
}

[HarmonyPatch(typeof(PawnTweener), nameof(PawnTweener.PreDrawPosCalculation))]
public static class Patch_ReplicaPuppetTweener
{
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(Pawn ___pawn, ref Vector3 ___tweenedPos)
    {
        if (ReplicaClientManager.TryGetPuppetState(___pawn, out var state))
        {
            ___tweenedPos = state.CurrentDrawPos + state.ActionOffset;
            return false;
        }
        return true;
    }
}

/// <summary>
/// Only an independent game may save. Its real maps are selected at serialization time.
/// </summary>
[HarmonyPatch(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame))]
public static class Patch_NeverSaveReplicaMap
{
    internal static bool CanSaveHome => !ReplicaClientManager.ShouldIsolatePureCoopReplica &&
        (!ReplicaClientManager.HasActiveReplica ||
            Patch_SaveHomeMaps.Ready && ReplicaClientManager.GetLocalHomeMap() != null);
    public static bool Prefix()
    {
        if (CanSaveHome) return true;
        if (ReplicaClientManager.HasActiveReplica && !ReplicaClientManager.ShouldIsolatePureCoopReplica)
            Messages.Message(RimText.Get("无法安全保存本地地图，请先退出共管再保存。"), MessageTypeDefOf.RejectInput, false);
        return false;
    }
}

// Both vanilla saves and the managed SafeSaver path serialize Game.ExposeData.
// WorldObjectsHolder omits parents with saved=false. Game writes a separate map list.
// Thing.Map uses a live index into Find.Maps: never swap this list, even temporarily.
[HarmonyPatch(typeof(Game), nameof(Game.ExposeData))]
internal static class Patch_SaveHomeMaps
{
    internal static bool Ready { get; private set; }

    // Only replace the two by-ref arguments passed to Scribe. All game and mod
    // components continue to see the original map indices throughout the save.
    private static ref List<Map> SaveMaps(ref List<Map> live, ref List<Map> saved)
    {
        if (Scribe.mode != LoadSaveMode.Saving || !live.Any(ReplicaClientManager.IsReplicaMap)) return ref live;
        saved = live.Where(m => !ReplicaClientManager.IsReplicaMap(m)).ToList();
        return ref saved;
    }

    private static ref sbyte SaveIndex(ref sbyte live, Game game, ref sbyte saved)
    {
        if (Scribe.mode != LoadSaveMode.Saving || !game.Maps.Any(ReplicaClientManager.IsReplicaMap)) return ref live;
        var selected = game.CurrentMap;
        if (selected == null || ReplicaClientManager.IsReplicaMap(selected))
            selected = ReplicaClientManager.GetLocalHomeMap();
        int index = 0;
        foreach (var map in game.Maps)
        {
            if (ReplicaClientManager.IsReplicaMap(map)) continue;
            if (map == selected)
            {
                saved = checked((sbyte)index);
                return ref saved;
            }
            index++;
        }
        throw new InvalidOperationException(RimText.Get("没有可保存的本地地图。"));
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var maps = AccessTools.Field(typeof(Game), "maps");
        var current = AccessTools.Field(typeof(Game), nameof(Game.currentMapIndex));
        var code = instructions.ToList();
        Ready = code.Count(i => i.LoadsField(maps, byAddress: true)) == 1 &&
                code.Count(i => i.LoadsField(current, byAddress: true)) == 1;
        if (!Ready)
        {
            Log.Warning("[RimSphere] 未找到游戏地图存档字段，共管期间禁用存档。");
            return code;
        }
        var output = new List<CodeInstruction>(code.Count + 5);
        foreach (var instruction in code)
        {
            output.Add(instruction);
            if (instruction.LoadsField(maps, byAddress: true))
            {
                output.Add(new CodeInstruction(OpCodes.Ldloca, generator.DeclareLocal(typeof(List<Map>))));
                output.Add(CodeInstruction.Call(typeof(Patch_SaveHomeMaps), nameof(SaveMaps)));
            }
            else if (instruction.LoadsField(current, byAddress: true))
            {
                output.Add(new CodeInstruction(OpCodes.Ldarg_0));
                output.Add(new CodeInstruction(OpCodes.Ldloca, generator.DeclareLocal(typeof(sbyte))));
                output.Add(CodeInstruction.Call(typeof(Patch_SaveHomeMaps), nameof(SaveIndex)));
            }
        }
        return output;
    }
}

[HarmonyPatch(typeof(Root_Play), nameof(Root_Play.Update))]
internal static class Patch_FinishReplicaExit
{
    public static void Postfix() => ReplicaClientManager.FinishShellExit();
}

/// <summary>
/// Keep the host's map and its passenger groups. Never expose shell colonists.
/// </summary>
[HarmonyPatch(typeof(ColonistBar), "CheckRecacheEntries")]
public static class Patch_ReplicaColonistBarFilter
{
    private static readonly FieldInfo? CachedEntriesField = AccessTools.Field(typeof(ColonistBar), "cachedEntries");
    private static readonly FieldInfo? CachedDrawLocsField = AccessTools.Field(typeof(ColonistBar), "cachedDrawLocs");
    private static readonly FieldInfo? CachedReorderableGroupsField = AccessTools.Field(typeof(ColonistBar), "cachedReorderableGroups");
    private static readonly FieldInfo? CachedScaleField = AccessTools.Field(typeof(ColonistBar), "cachedScale");
    private static readonly FieldInfo? DrawLocsFinderField = AccessTools.Field(typeof(ColonistBar), "drawLocsFinder");

    // The native layout calculation reads Entries again. Only filter once,
    // after a real recache, never inside those nested property reads.
    private static void Prefix(bool ___entriesDirty, out bool __state) => __state = ___entriesDirty;

    [HarmonyPriority(Priority.Last)]
    public static void Postfix(ColonistBar __instance, bool __state)
    {
        if (!__state || !ReplicaClientManager.HasActiveReplica)
            return;

        Map? replicaMap = ReplicaClientManager.ActiveMap;
        if (replicaMap == null)
            return;

        if (CachedEntriesField?.GetValue(__instance) is not List<ColonistBar.Entry> cachedEntries)
            return;

        bool isolate = ReplicaClientManager.ShouldIsolatePureCoopReplica;
        bool viewingReplica = isolate || Find.CurrentMap == replicaMap;

        var filtered = new List<ColonistBar.Entry>(cachedEntries.Count);
        int groups;
        if (viewingReplica)
        {
            bool needsFilter = false;
            for (int i = 0; i < cachedEntries.Count; i++)
            {
                if (cachedEntries[i].map != replicaMap || cachedEntries[i].pawn == null)
                {
                    needsFilter = true;
                    break;
                }
            }
            if (!needsFilter && (!isolate || !TravelPortraits.HasPassengers))
                return;

            for (int i = 0; i < cachedEntries.Count; i++)
            {
                var e = cachedEntries[i];
                if (e.map == replicaMap && e.pawn != null)
                    filtered.Add(new ColonistBar.Entry(e.pawn, e.map, 0));
            }

            groups = filtered.Count > 0 ? 1 : 0;
            if (isolate && Find.PlaySettings.showColonistBar)
                groups = TravelPortraits.AppendGroups(filtered, groups);
        }
        else
        {
            bool hasReplicaEntry = false;
            for (int i = 0; i < cachedEntries.Count; i++)
            {
                if (cachedEntries[i].map == replicaMap || cachedEntries[i].pawn == null)
                {
                    hasReplicaEntry = true;
                    break;
                }
            }
            if (!hasReplicaEntry)
                return;

            var awayNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in Transfer.PawnTransferService.GetAwayPawns())
            {
                if (string.Equals(a.TargetSettlementKey, ReplicaClientManager.ActiveSettlementKey, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(a.DisplayName))
                {
                    awayNames.Add(a.DisplayName);
                }
            }

            var groupRemap = new Dictionary<int, int>();
            int nextGroup = 0;
            var awayEntries = new List<ColonistBar.Entry>();
            for (int i = 0; i < cachedEntries.Count; i++)
            {
                var e = cachedEntries[i];
                if (e.pawn == null)
                    continue;
                if (e.map == replicaMap)
                {
                    if (awayNames.Count > 0 && awayNames.Contains(e.pawn.LabelShortCap ?? string.Empty))
                        awayEntries.Add(e);
                    continue;
                }
                if (!groupRemap.TryGetValue(e.group, out int mapped))
                {
                    mapped = nextGroup++;
                    groupRemap[e.group] = mapped;
                }
                filtered.Add(new ColonistBar.Entry(e.pawn, e.map, mapped));
            }
            if (awayEntries.Count > 0)
            {
                int awayGroup = nextGroup++;
                for (int i = 0; i < awayEntries.Count; i++)
                    filtered.Add(new ColonistBar.Entry(awayEntries[i].pawn, awayEntries[i].map, awayGroup));
            }
            groups = nextGroup;
        }

        cachedEntries.Clear();
        cachedEntries.AddRange(filtered);

        if (CachedReorderableGroupsField?.GetValue(__instance) is List<int> reorderableGroups)
        {
            reorderableGroups.Clear();
            for (int i = 0; i < filtered.Count; i++)
                reorderableGroups.Add(-1);
        }

        __instance.drawer?.Notify_RecachedEntries();

        if (DrawLocsFinderField?.GetValue(__instance) is ColonistBarDrawLocsFinder finder &&
            CachedDrawLocsField?.GetValue(__instance) is List<Vector2> drawLocs)
        {
            finder.CalculateDrawLocs(drawLocs, out float newScale, groups);
            CachedScaleField?.SetValue(__instance, newScale);
        }
    }
}

[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.Notify_SwitchedMap))]
public static class Patch_ReplicaMapSwitchedRefresh
{
    public static void Postfix()
    {
        if (!ReplicaClientManager.IsReplicaMap(Find.CurrentMap))
            ReplicaVisualEffects.Clear();
        if (!ReplicaClientManager.HasActiveReplica) return;
        Find.ColonistBar?.MarkColonistsDirty();
        MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
        UI.CoopAccess.UpdateTools();
    }
}

/// <summary>
/// Reflect the host map's live outdoor temperature on the replica map.
/// </summary>
[HarmonyPatch(typeof(MapTemperature), nameof(MapTemperature.OutdoorTemp), MethodType.Getter)]
public static class Patch_ReplicaOutdoorTemp
{
    private static readonly FieldInfo? MapField = AccessTools.Field(typeof(MapTemperature), "map");

    public static void Postfix(MapTemperature __instance, ref float __result)
    {
        if (!ReplicaClientManager.HasSyncedHostTemp)
            return;
        if (MapField?.GetValue(__instance) is Map map && ReplicaClientManager.IsReplicaMap(map))
            __result = ReplicaClientManager.SyncedHostOutdoorTemp;
    }
}

/// <summary>
/// Override LongLatOf for the replica map's dummy PlanetTile so GenLocalDate computes the host's
/// exact local year, quadrum, day, hour, season, and daylight.
/// </summary>
[HarmonyPatch(typeof(WorldGrid), nameof(WorldGrid.LongLatOf), new[] { typeof(PlanetTile) })]
public static class Patch_ReplicaWorldGridLongLat
{
    public static void Postfix(PlanetTile tile, ref Vector2 __result)
    {
        if (!ReplicaClientManager.HasSyncedHostLocation)
            return;
        if (ReplicaClientManager.IsReplicaMap(Find.CurrentMap) &&
            ReplicaClientManager.ActiveParent != null &&
            tile == ReplicaClientManager.ActiveParent.Tile)
        {
            __result = ReplicaClientManager.SyncedHostLongLat;
        }
    }
}

/// <summary>
/// Hide the shell colony's local tutorial helper while viewing a pure co-op replica map.
/// </summary>
[HarmonyPatch(typeof(LearningReadout), nameof(LearningReadout.LearningReadoutOnGUI))]
public static class Patch_ReplicaLearningReadoutSuppress
{
    public static bool Prefix() =>
        !(ReplicaClientManager.HasActiveReplica && ReplicaClientManager.ShouldIsolatePureCoopReplica);
}

/// <summary>
/// Suppress local shell-colony alert calculation while inside a pure co-op replica map.
/// </summary>
[HarmonyPatch(typeof(AlertsReadout), nameof(AlertsReadout.AlertsReadoutUpdate))]
public static class Patch_ReplicaAlertsUpdateSuppress
{
    public static bool Prefix() =>
        !(ReplicaClientManager.IsReplicaMap(Find.CurrentMap) && ReplicaClientManager.ShouldIsolatePureCoopReplica);
}

[HarmonyPatch(typeof(AlertsReadout), nameof(AlertsReadout.AlertsHeight), MethodType.Getter)]
public static class Patch_ReplicaAlertsHeight
{
    public static bool Prefix(ref float __result)
    {
        if (!ReplicaClientManager.IsReplicaMap(Find.CurrentMap) || !ReplicaClientManager.HasSyncedHostAlerts)
            return true;

        var alerts = ReplicaClientManager.SyncedHostAlerts;
        float sum = 0f;
        GameFont prevFont = Text.Font;
        try
        {
            Text.Font = GameFont.Small;
            for (int i = 0; i < alerts.Count; i++)
                sum += Math.Max(28f, Text.CalcHeight(alerts[i].Label, 148f));
        }
        finally
        {
            Text.Font = prevFont;
        }
        __result = sum;
        return false;
    }
}

/// <summary>
/// Draw the host colony's real active alerts (with priority color &amp; hover explanation) on the replica right panel.
/// </summary>
[HarmonyPatch(typeof(AlertsReadout), nameof(AlertsReadout.AlertsReadoutOnGUI))]
public static class Patch_ReplicaAlertsOnGUI
{
    private static readonly Texture2D AlertBGTex = SolidColorMaterials.NewSolidColorTexture(Color.white);
    private static readonly Texture2D AlertBGTexHighlight = SolidColorMaterials.NewSolidColorTexture(new Color(1f, 1f, 1f, 0.14f));

    public static bool Prefix()
    {
        if (!ReplicaClientManager.IsReplicaMap(Find.CurrentMap) || !ReplicaClientManager.HasSyncedHostAlerts)
            return true;

        if (Event.current.type is EventType.Layout or EventType.MouseDrag)
            return false;

        var alerts = ReplicaClientManager.SyncedHostAlerts;
        if (alerts.Count == 0)
            return false;

        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;
        try
        {
            Text.Font = GameFont.Small;
            var ordered = alerts.OrderByDescending(a => a.Priority).ToList();
            float totalH = 0f;
            for (int i = 0; i < ordered.Count; i++)
                totalH += Math.Max(28f, Text.CalcHeight(ordered[i].Label, 148f));

            float topY = Math.Max(0f, (Find.LetterStack?.LastTopY ?? Verse.UI.screenHeight - 350f) - totalH);
            Rect blockRect = new Rect(Verse.UI.screenWidth - 154f, topY, 154f, totalH);
            float darkAlpha = GenUI.BackgroundDarkAlphaForText();
            if (darkAlpha > 0.001f)
            {
                GUI.color = new Color(1f, 1f, 1f, darkAlpha);
                Widgets.DrawShadowAround(blockRect);
                GUI.color = Color.white;
            }

            float curY = topY;
            RimSphere.Protocol.RemoteAlertDto? hovered = null;
            for (int i = 0; i < ordered.Count; i++)
            {
                var a = ordered[i];
                float h = Math.Max(28f, Text.CalcHeight(a.Label, 148f));
                Rect rect = new Rect(Verse.UI.screenWidth - 154f, curY, 154f, h);

                Color bg = a.Priority switch
                {
                    2 => Alert_Critical.BgColor(),
                    _ => Color.clear
                };
                if (bg.a > 0.001f)
                {
                    GUI.color = bg;
                    GUI.DrawTexture(rect, AlertBGTex);
                    GUI.color = Color.white;
                }

                Widgets.BeginGroup(rect);
                Text.Anchor = TextAnchor.MiddleRight;
                Widgets.Label(new Rect(0f, 0f, 148f, h), a.Label);
                Widgets.EndGroup();

                if (Mouse.IsOver(rect))
                {
                    GUI.DrawTexture(rect, AlertBGTexHighlight);
                    hovered = a;
                    if (Widgets.ButtonInvisible(rect, doMouseoverSound: false))
                        ReplicaAlertNavigation.Jump(Find.CurrentMap, a);
                }

                curY += h;
            }

            if (hovered != null && !string.IsNullOrEmpty(hovered.Explanation))
            {
                Text.Anchor = TextAnchor.UpperLeft;
                float expH = Text.CalcHeight(hovered.Explanation, 310f) + 20f;
                float infoY = Mathf.Clamp(Event.current.mousePosition.y, 0f, Math.Max(0f, Verse.UI.screenHeight - expH));
                Rect infoRect = new Rect(Verse.UI.screenWidth - 154f - 330f - 8f, infoY, 330f, expH);
                Widgets.DrawWindowBackground(infoRect);
                Widgets.Label(infoRect.ContractedBy(10f), hovered.Explanation);
            }
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
        return false;
    }
}

/// <summary>
/// Prevent RimWorld 1.7 TileMutator/Biome extraGenSteps (ancient complexes, ruins, landmarks)
/// and Scenario post-generation hooks from populating a Live Replica map.
/// </summary>
[HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateContentsIntoMap))]
public static class Patch_ReplicaBlockGenerateContents
{
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(Map map) => map?.Parent is not LiveReplicaMapParent;
}

[HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.MapGeneratorPostInit))]
public static class Patch_ReplicaBlockMapGeneratorPostInit
{
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(Map map) => map?.Parent is not LiveReplicaMapParent;
}

[HarmonyPatch(typeof(Scenario), nameof(Scenario.PostMapGenerate))]
public static class Patch_ReplicaBlockScenarioPostMapGenerate
{
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(Map map) => map?.Parent is not LiveReplicaMapParent;
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.SetFaction))]
public static class Patch_HostPawnFactionChanged
{
    public static void Postfix(Pawn __instance)
    {
        if (ReplicaHostSampler.IsSamplingAny && __instance.Spawned && __instance.Map != null)
            ReplicaHostSampler.RequestPanelRefresh(__instance.Map);
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.Name), MethodType.Setter)]
public static class Patch_HostPawnNameChanged
{
    public static void Postfix(Pawn __instance)
    {
        if (ReplicaHostSampler.IsSamplingAny && __instance.Spawned && __instance.Map != null &&
            !ReplicaClientManager.IsReplicaMap(__instance.Map))
            ReplicaHostSampler.RequestPanelRefresh(__instance.Map);
    }
}
