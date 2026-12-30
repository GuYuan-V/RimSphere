using HarmonyLib;
using RimSphere.Client.Combat;
using RimSphere.Client.Replica;
using RimSphere.Client.Transfer;
using RimSphere.Client.UI;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimSphere.Client.Patches;

[HarmonyPatch(typeof(IncidentWorker_Raid), "TryExecuteWorker")]
public static class Patch_DetectLocalRaid
{
    public static void Postfix(IncidentParms parms, bool __result)
    {
        if (!__result || parms?.target is not Map map) return;
        try
        {
            RaidAidManager.OnLocalRaidExecuted(map, parms);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimSphere.Raid] Raid hook warning: {ex.Message}");
        }
    }
}

/// <summary>
/// Controls local gizmos on hosted visiting/reinforcing pawns:
/// - Always exposes a "Send Guest Home" gizmo.
/// - When HostCanControl == false, replaces actionable commands with a clear read-only status indicator
///   without mutating any shared/cached gizmo instances.
/// </summary>
[HarmonyPatch(typeof(Pawn), nameof(Pawn.GetGizmos))]
public static class Patch_HostedGuestGizmo
{
    internal static bool IsExclusiveLocalGuest(Pawn? pawn, out HostedGuestRecord guest)
    {
        guest = null!;
        if (pawn == null || !RimSphereRuntime.IsConnected || CoopAccess.InRemoteScope ||
            ReplicaClientManager.IsReplicaMap(pawn.Map))
            return false;
        return PawnTransferService.TryGetGuestOwner(pawn.thingIDNumber, out guest) && !guest.HostCanControl;
    }

    public static void Postfix(Pawn __instance, ref IEnumerable<Gizmo> __result)
    {
        if (__instance == null || !RimSphereRuntime.IsConnected || ReplicaClientManager.IsReplicaMap(__instance.Map))
            return;

        if (PawnTransferService.TryGetGuestOwner(__instance.thingIDNumber, out var guest))
        {
            __result = BuildGuestGizmos(__result, guest, allowLocalCommands: guest.HostCanControl || CoopAccess.InRemoteScope);
        }
    }

    private static IEnumerable<Gizmo> BuildGuestGizmos(IEnumerable<Gizmo> existing, HostedGuestRecord guest, bool allowLocalCommands)
    {
        if (allowLocalCommands)
        {
            foreach (var g in existing) yield return g;
        }
        else
        {
            foreach (var g in existing)
            {
                if (g is not Command)
                    yield return g;
            }
            var lockInfo = new Command_Action
            {
                defaultLabel = RimText.Get("原主专属操控"),
                defaultDesc = string.Format(RimText.Get("该支援小人当前仅由 {0} 操控，对方可随时开启共同操控。"), guest.OwnerName),
                icon = TexCommand.ForbidOff
            };
            lockInfo.Disable(string.Format(RimText.Get("当前仅由 {0} 操控"), guest.OwnerName));
            yield return lockInfo;
        }

        yield return new Command_Action
        {
            defaultLabel = string.Format(RimText.Get("送回 {0}"), guest.OwnerName),
            defaultDesc = string.Format(RimText.Get("将 {0} 派来的援军/客人打包送回原殖民地（保留当前伤势、经验、装备与背包战利品）。"), guest.OwnerName),
            icon = TexCommand.Install,
            action = () => PawnTransferService.SendGuestsBackToOwner(guest.OwnerPlayerId, new List<string> { guest.PawnUid })
        };
    }
}

[HarmonyPatch(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions))]
public static class Patch_BlockExclusiveGuestFloatMenu
{
    public static bool Prefix(ref List<Pawn> selectedPawns, ref List<FloatMenuOption> __result, out FloatMenuContext? context)
    {
        context = null;
        if (selectedPawns == null || selectedPawns.Count == 0 || CoopAccess.InRemoteScope ||
            ReplicaClientManager.IsReplicaMap(Find.CurrentMap))
            return true;

        bool hasExclusive = false;
        for (int i = 0; i < selectedPawns.Count; i++)
        {
            if (Patch_HostedGuestGizmo.IsExclusiveLocalGuest(selectedPawns[i], out _))
            {
                hasExclusive = true;
                break;
            }
        }
        if (!hasExclusive) return true;

        var allowed = new List<Pawn>(selectedPawns.Count);
        for (int i = 0; i < selectedPawns.Count; i++)
        {
            if (!Patch_HostedGuestGizmo.IsExclusiveLocalGuest(selectedPawns[i], out _))
                allowed.Add(selectedPawns[i]);
        }

        if (allowed.Count == 0)
        {
            __result = new List<FloatMenuOption>();
            return false;
        }

        selectedPawns = allowed;
        return true;
    }
}

[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob))]
public static class Patch_BlockExclusiveGuestOrderedJob
{
    private static float _lastWarnAt;

    public static bool Prefix(Pawn ___pawn, ref bool __result)
    {
        if (!Patch_HostedGuestGizmo.IsExclusiveLocalGuest(___pawn, out var guest))
            return true;

        if (Time.realtimeSinceStartup - _lastWarnAt > 1.5f)
        {
            _lastWarnAt = Time.realtimeSinceStartup;
            Messages.Message(string.Format(RimText.Get("{0} 当前仅由 {1} 操控。"), ___pawn.LabelShortCap, guest.OwnerName), MessageTypeDefOf.RejectInput, false);
        }
        __result = false;
        return false;
    }
}

[HarmonyPatch(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted), MethodType.Setter)]
public static class Patch_BlockExclusiveGuestDraft
{
    private static float _lastWarnAt;

    public static bool Prefix(Pawn ___pawn)
    {
        if (Event.current == null || ___pawn == null || ___pawn.Dead || ___pawn.Downed || ___pawn.InMentalState)
            return true;
        if (!Patch_HostedGuestGizmo.IsExclusiveLocalGuest(___pawn, out var guest))
            return true;

        if (Time.realtimeSinceStartup - _lastWarnAt > 1.5f)
        {
            _lastWarnAt = Time.realtimeSinceStartup;
            Messages.Message(string.Format(RimText.Get("{0} 当前仅由 {1} 操控（未开启共同操控）。"), ___pawn.LabelShortCap, guest.OwnerName), MessageTypeDefOf.RejectInput, false);
        }
        return false;
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.ExitMap))]
public static class Patch_InvaderPreventAutoExit
{
    public static bool Prefix(Pawn __instance) =>
        __instance == null || !WarClientManager.TryGetInvader(__instance.thingIDNumber, out _) ||
        !WarClientManager.IsDeployedInvader(__instance);
}

[HarmonyPatch(typeof(Pawn_JobTracker), "DetermineNextJob")]
public static class Patch_InvaderDraftedBehavior
{
    private static readonly ThinkNode_QueuedJob QueuedOrders = new();

    public static bool Prefix(
        Pawn_JobTracker __instance,
        Pawn ___pawn,
        ref ThinkTreeDef thinkTree,
        bool ignoreQueue,
        ref ThinkResult __result)
    {
        if (___pawn?.thinker == null || !WarClientManager.TryGetInvader(___pawn.thingIDNumber, out var inv) ||
            !WarClientManager.CanCommandInvader(___pawn))
            return true;

        // RimWorld owns job reservation cleanup and queue ordering. Associate
        // the result with a real node in this pawn's tree for priority checks
        // and save/load (our standalone queue reader has no saved node key).
        thinkTree = ___pawn.thinker.MainThinkTree;
        var source = ___pawn.thinker.MainThinkNodeRoot;
        if (!ignoreQueue && __instance.jobQueue.Count > 0)
        {
            var queued = QueuedOrders.TryIssueJobPackage(___pawn, default);
            if (queued.IsValid)
            {
                __result = new ThinkResult(queued.Job, source, queued.Tag, fromQueue: true);
                return false;
            }
        }

        // Override checks must not consume the queue or replace a forced job.
        if (ignoreQueue && __instance.curJob is { playerForced: true })
        {
            thinkTree = null!;
            __result = ThinkResult.NoJob;
            return false;
        }

        // Expiry must end the job. checkOverrideOnExpire would ask for a new
        // job with ignoreQueue=true, starving Shift orders behind combat AI.
        bool nonCombatant = ___pawn.WorkTagIsDisabled(WorkTags.Violent) ||
                            (___pawn.RaceProps.Animal && ___pawn.RaceProps.packAnimal);

        if (inv.Drafted)
        {
            bool allowAutoAttack = inv.FireAtWill && !nonCombatant;
            Job waitJob = JobMaker.MakeJob(allowAutoAttack ? JobDefOf.Wait_Combat : JobDefOf.Wait);
            waitJob.expiryInterval = 180;
            __result = new ThinkResult(waitJob, source);
            return false;
        }

        if (nonCombatant)
        {
            Job safeWait = JobMaker.MakeJob(JobDefOf.Wait);
            safeWait.expiryInterval = 180;
            __result = new ThinkResult(safeWait, source);
            return false;
        }

        IAttackTarget? best = AttackTargetFinder.BestAttackTarget(
            ___pawn,
            TargetScanFlags.NeedThreat | TargetScanFlags.NeedAutoTargetable | TargetScanFlags.NeedReachable,
            null,
            0f,
            45f);
        if (best?.Thing is Thing target)
        {
            Job atkJob;
            if (___pawn.equipment?.PrimaryEq?.PrimaryVerb is { IsMeleeAttack: false } verb)
            {
                atkJob = verb.CanHitTarget(target)
                    ? JobMaker.MakeJob(JobDefOf.AttackStatic, target)
                    : JobMaker.MakeJob(JobDefOf.Goto, target.Position);
                if (atkJob.def == JobDefOf.Goto)
                {
                    atkJob.expiryInterval = 60;
                    atkJob.locomotionUrgency = LocomotionUrgency.Jog;
                }
                else
                {
                    atkJob.expiryInterval = 120;
                }
            }
            else
            {
                atkJob = JobMaker.MakeJob(JobDefOf.AttackMelee, target);
                atkJob.expiryInterval = 120;
                atkJob.locomotionUrgency = LocomotionUrgency.Sprint;
            }
            __result = new ThinkResult(atkJob, source);
            return false;
        }

        Job idleCombat = JobMaker.MakeJob(JobDefOf.Wait_Combat);
        idleCombat.expiryInterval = 120;
        __result = new ThinkResult(idleCombat, source);
        return false;
    }
}

internal static class PvpNoPauseNotice
{
    private static float _lastWarnAt;

    public static void Warn()
    {
        if (Time.realtimeSinceStartup - _lastWarnAt > 1.5f)
        {
            _lastWarnAt = Time.realtimeSinceStartup;
            Messages.Message(RimText.Get("玩家交战期间禁止暂停游戏！"), MessageTypeDefOf.RejectInput, false);
        }
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.CurTimeSpeed), MethodType.Setter)]
public static class Patch_PvpDefenderNoPause_SetSpeed
{
    public static void Prefix(ref TimeSpeed value)
    {
        if (WarClientManager.IsLocalDefenderInActiveBattle && value == TimeSpeed.Paused)
        {
            value = TimeSpeed.Normal;
            PvpNoPauseNotice.Warn();
        }
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.Pause))]
public static class Patch_PvpDefenderNoPause_Pause
{
    public static bool Prefix()
    {
        if (!WarClientManager.IsLocalDefenderInActiveBattle) return true;
        PvpNoPauseNotice.Warn();
        return false;
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.TogglePaused))]
public static class Patch_PvpDefenderNoPause_TogglePaused
{
    public static bool Prefix(TickManager __instance)
    {
        if (!WarClientManager.IsLocalDefenderInActiveBattle) return true;
        if (__instance.CurTimeSpeed != TimeSpeed.Paused)
        {
            PvpNoPauseNotice.Warn();
            return false;
        }
        return true;
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.Paused), MethodType.Getter)]
public static class Patch_PvpDefenderNoPause_PausedGetter
{
    public static void Postfix(ref bool __result)
    {
        if (__result && WarClientManager.IsLocalDefenderInActiveBattle && !LongEventHandler.ForcePause)
            __result = false;
    }
}

[HarmonyPatch(typeof(TickManager), nameof(TickManager.TickManagerUpdate))]
public static class Patch_PvpDefenderNoPause_Update
{
    public static void Prefix(ref TimeSpeed ___curTimeSpeed)
    {
        if (WarClientManager.IsLocalDefenderInActiveBattle && ___curTimeSpeed == TimeSpeed.Paused)
            ___curTimeSpeed = TimeSpeed.Normal;
    }
}
