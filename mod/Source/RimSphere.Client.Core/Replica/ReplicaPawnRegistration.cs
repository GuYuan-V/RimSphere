using HarmonyLib;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Thing.Spawned becomes true before Pawn.SpawnSetup registers the pawn. The
/// colonist bar and work/schedule tables all read the native MapPawns lists.
/// </summary>
internal static class ReplicaPawnRegistration
{
    [ThreadStatic] private static Pawn? loadingColonist;
    [ThreadStatic] private static Pawn? suppressingAdultLoadPawn;
    [ThreadStatic] internal static bool UnpackingReplicaPawns;

    private sealed class AdultLoadSuppressionScope(Pawn? previous) : IDisposable
    {
        public void Dispose() => suppressingAdultLoadPawn = previous;
    }

    internal static IDisposable SuppressInitialAdultLoad(Pawn pawn)
    {
        var previous = suppressingAdultLoadPawn;
        suppressingAdultLoadPawn = pawn;
        return new AdultLoadSuppressionScope(previous);
    }

    internal static bool ReadyForSpawn(Pawn pawn) =>
        pawn.def?.race?.Humanlike == true && pawn.kindDef != null &&
        PawnUtility.InValidState(pawn) && !pawn.Dead && pawn.mindState.Active &&
        pawn.carryTracker != null && pawn.jobs != null && pawn.story != null &&
        pawn.skills != null && pawn.workSettings != null && pawn.playerSettings != null &&
        pawn.equipment != null && pawn.apparel != null && pawn.guest != null;

    internal static void Spawn(Map map, Pawn pawn, IntVec3 cell, Rot4 rotation, int id, bool exact)
    {
        var previous = loadingColonist;
        loadingColonist = exact ? pawn : null;
        try
        {
            GenSpawn.Spawn(pawn, cell, map, rotation, WipeMode.Vanish, respawningAfterLoad: true);
            // Warm life-stage cache while loadingColonist is active so OnGUI's ColonistBar
            // never triggers an initial adult transition with previousLifeStage == null.
            _ = pawn.ageTracker?.CurLifeStageIndex;
        }
        catch (Exception ex) when (pawn.Spawned && pawn.Map == map)
        {
            RimSphereLog.Warn("REPLICA", $"镜像人物 {id} 生成回调中断，将核对地图名册：{ex}");
        }
        finally { loadingColonist = previous; }

        if (!pawn.Spawned || pawn.Map != map)
            throw new InvalidOperationException(RimText.Get("镜像人物未能生成到目标地图。"));
        if (pawn.Faction != Faction.OfPlayer) return;
        if (pawn.IsAnimal)
        {
            EnsureAnimalRegistered(map, pawn);
            EnsureNonNullIdleJob(pawn);
            return;
        }
        if (!pawn.RaceProps.Humanlike || pawn.IsSubhuman) return;

        if (EnsureRegistered(map, pawn))
        {
            RimSphereLog.Info("REPLICA", $"镜像殖民者 {id} 已补登地图人物及玩家派系名册。");
            try { pawn.Drawer.Notify_Spawned(); }
            catch (Exception ex) { RimSphereLog.Warn("REPLICA", $"镜像人物 {id} 绘制位置刷新失败：{ex}"); }
        }
        ReplicaIdeoSync.BindPawn(pawn);
        EnsureNonNullIdleJob(pawn);
    }

    // Some UI mods (e.g. Dubs Mint Menus gear view) read pawn.CurJob.def without null-checking.
    // Assign an inert Wait job and its driver directly so no StartJob side effects run on the
    // frozen replica map and Pawn_RotationTracker.UpdateRotation() never dereferences a null curDriver.
    internal static void EnsureNonNullIdleJob(Pawn? pawn)
    {
        if (pawn?.jobs == null || pawn.Dead || !ReplicaClientManager.IsReplicaMap(pawn.Map))
            return;
        try
        {
            if (pawn.jobs.curJob == null)
            {
                var idle = JobMaker.MakeJob(JobDefOf.Wait);
                idle.expiryInterval = int.MaxValue;
                pawn.jobs.curJob = idle;
            }
            if (pawn.jobs.curDriver == null && pawn.jobs.curJob != null)
                pawn.jobs.curDriver = pawn.jobs.curJob.MakeDriver(pawn);
        }
        catch { }
    }

    // Only for a live player pet on the mirror map. RegisterPawn silently
    // returns for an inactive mind even when Thing.Spawned is already true.
    internal static bool EnsureAnimalRegistered(Map map, Pawn pawn)
    {
        if (!ReplicaClientManager.IsReplicaMap(map) || pawn.Map != map || !pawn.Spawned ||
            pawn.Dead || !pawn.IsAnimal || pawn.Faction != Faction.OfPlayer) return false;
        bool Listed() => map.mapPawns.AllPawnsSpawned.Contains(pawn) &&
                         map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Contains(pawn);
        if (Listed()) return false;
        try
        {
            if (pawn.mindState is { Active: false }) pawn.mindState.Active = true;
            if (!Listed()) map.mapPawns.RegisterPawn(pawn);
        }
        catch (Exception ex) when (Listed())
        {
            RimSphereLog.Warn("REPLICA", $"镜像动物登记成功，但更新界面时出现异常：{ex}");
        }
        if (!Listed()) throw new InvalidOperationException(RimText.Get("镜像动物未进入地图及玩家派系名册。"));
        return true;
    }

    internal static void DiscardFailedSpawn(Map map, Pawn pawn)
    {
        if (!ReplicaClientManager.IsReplicaMap(map) || pawn.Map != map ||
            ReplicaClientManager.TryGetPuppetState(pawn, out _)) return;
        try { pawn.DeSpawn(); }
        catch (Exception ex) when (!pawn.Spawned)
        {
            RimSphereLog.Warn("REPLICA", $"未完成的镜像人物已离开地图，但清理回调异常：{ex}");
        }
        if (pawn.Spawned)
            throw new InvalidOperationException(RimText.Get("未完成的镜像人物仍在地图中，已停止重复生成。"));
        if (map.mapPawns.AllPawnsSpawned.Contains(pawn)) map.mapPawns.DeRegisterPawn(pawn);
    }

    // RegisterPawn is idempotent and fills both the map list and faction list. A
    // notification from a UI mod can throw *after* insertion. Verify the result.
    internal static bool EnsureRegistered(Map map, Pawn pawn)
    {
        if (!ReplicaClientManager.IsReplicaMap(map) || !pawn.Spawned || pawn.Map != map ||
            pawn.Dead || !pawn.IsFreeColonist || pawn.mindState?.Active != true)
            throw new InvalidOperationException(RimText.Get("镜像殖民者缺少有效的地图、玩家派系或活动状态。"));

        bool Listed() => map.mapPawns.AllPawnsSpawned.Contains(pawn) &&
                         map.mapPawns.FreeColonistsSpawned.Contains(pawn);
        if (Listed()) return false;
        try { map.mapPawns.RegisterPawn(pawn); }
        catch (Exception ex) when (Listed())
        {
            RimSphereLog.Warn("REPLICA", $"镜像殖民者登记成功，但更新界面时出现异常：{ex}");
        }
        if (!Listed()) throw new InvalidOperationException(RimText.Get("镜像殖民者未进入地图及玩家派系名册。"));
        return true;
    }

    // A restored pawn has no cached previous stage. 1.7's adult event assumes
    // an actual birthday and reads previousLifeStage even on the first lookup.
    // Keep age calculation and dynamic component creation, skip only this event
    // for all replica pawns (including later OnGUI ColonistBar refreshes).
    internal static bool IsInitialAdultLoad(Pawn pawn, LifeStageDef? previous) =>
        previous == null && pawn != null &&
        (UnpackingReplicaPawns ||
         (loadingColonist != null && ReferenceEquals(pawn, loadingColonist)) ||
         (suppressingAdultLoadPawn != null && ReferenceEquals(pawn, suppressingAdultLoadPawn)) ||
         ReplicaClientManager.IsReplicaMap(pawn.Map) ||
         ReplicaClientManager.TryGetPuppetState(pawn, out _) ||
         Transfer.PawnTransferService.TryGetGuestOwner(pawn.thingIDNumber, out _));

    [HarmonyPatch(typeof(LifeStageWorker_HumanlikeAdult), nameof(LifeStageWorker_HumanlikeAdult.Notify_LifeStageStarted))]
    private static class Patch_InitialAdultLoad
    {
        public static bool Prefix(Pawn __0, LifeStageDef? __1) => !IsInitialAdultLoad(__0, __1);
    }

    // 1.7 re-evaluates dynamic trackers inside AddComponentsForSpawn, immediately
    // before its native validity check, graphics setup and MapPawns.RegisterPawn.
    // Only let an already hydrated, live replica continue past a failed re-evaluation.
    [HarmonyPatch(typeof(PawnComponentsUtility), nameof(PawnComponentsUtility.AddAndRemoveDynamicComponents))]
    private static class Patch_ContinueReplicaSpawn
    {
        public static Exception? Finalizer(Pawn __0, bool __1, Exception? __exception)
        {
            if (__exception == null || !__1 || loadingColonist == null ||
                !ReferenceEquals(__0, loadingColonist) || !ReplicaClientManager.IsReplicaMap(__0.Map) ||
                !ReadyForSpawn(__0)) return __exception;
            RimSphereLog.Warn("REPLICA", $"镜像殖民者 {__0.thingIDNumber} 动态组件复查失败，保留已载入的组件：{__exception}");
            return null;
        }
    }
}
