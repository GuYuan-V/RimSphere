using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Synchronizes Biotech Mechanitor state (overseer relations, control groups, work modes,
/// recharge thresholds, bandwidth, colony mech energy &amp; auto-repair) between Host and replicas.
/// Forwards control-group work mode and mech auto-repair changes from authorized clients to Host.
/// </summary>
internal static class ReplicaMechanitorSync
{
    internal const string SchemaWorkMode = "rimsphere.mech.workmode";
    internal const string SchemaAutoRepair = "rimsphere.mech.autorepair";
    internal const string SchemaAssignGroup = "rimsphere.mech.assigngroup";
    internal const string SchemaRecharge = "rimsphere.mech.recharge";

    private sealed class HostState
    {
        public ulong LastSig;
        public float NextCheckAt;
    }

    private static readonly ConditionalWeakTable<Map, HostState> HostStates = new();
    private static readonly Dictionary<int, bool> LastAppliedAutoRepair = new();
    private static ReplicaMechanitorData? _cachedData;
    private static float _lastMechPollAt;
    [ThreadStatic] private static bool _applyingFromHost;

    private static readonly AccessTools.FieldRef<MechanitorControlGroup, MechWorkModeDef>? WorkModeRef =
        SafeFieldRef<MechanitorControlGroup, MechWorkModeDef>("workMode");
    private static readonly AccessTools.FieldRef<MechanitorControlGroup, List<AssignedMech>>? GroupMechsRef =
        SafeFieldRef<MechanitorControlGroup, List<AssignedMech>>("assignedMechs");

    private static AccessTools.FieldRef<T, V>? SafeFieldRef<T, V>(string field) where T : class
    {
        try { return AccessTools.FieldRefAccess<T, V>(field); }
        catch { return null; }
    }

    internal static void ResetHostMap(Map? map)
    {
        if (map != null) HostStates.Remove(map);
    }

    // Capture mech control groups and their assignments.
    internal static ReplicaMechanitorData? Capture(Map map, bool initial)
    {
        if (!ModsConfig.BiotechActive || map == null || map.Disposed ||
            ReplicaClientManager.IsReplicaMap(map) || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !map.IsPlayerHome)
            return null;

        var state = HostStates.GetValue(map, static _ => new HostState());
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (!initial && now < state.NextCheckAt) return null;
        state.NextCheckAt = now + 2.0f;

        var data = new ReplicaMechanitorData();
        ulong sig = 14695981039346656037UL;

        foreach (var p in map.mapPawns.FreeColonistsSpawned)
        {
            if (p?.mechanitor == null || !MechanitorUtility.IsMechanitor(p)) continue;
            if (data.Mechanitors.Count >= ReplicaColonyExtras.MaxMechanitors) break;

            var groups = new List<ReplicaControlGroupData>();
            var rawGroups = p.mechanitor.controlGroups;
            if (rawGroups != null)
            {
                for (int i = 0; i < rawGroups.Count && i < 16; i++)
                {
                    var grp = rawGroups[i];
                    if (grp == null) continue;
                    var mechIds = new List<int>();
                    if (grp.MechsForReading != null)
                        foreach (var m in grp.MechsForReading)
                            if (m != null && mechIds.Count < ReplicaColonyExtras.MaxMechs)
                                mechIds.Add(m.thingIDNumber);
                    string modeDef = grp.WorkMode?.defName ?? string.Empty;
                    float rMin = grp.mechRechargeThresholds.min;
                    float rMax = grp.mechRechargeThresholds.max;
                    groups.Add(new ReplicaControlGroupData(grp.Index, modeDef, rMin, rMax, mechIds));
                    sig = Mix(sig, grp.Index);
                    sig = MixStr(sig, modeDef);
                    sig = Mix(sig, (int)MathF.Round(rMin * 100f));
                    sig = Mix(sig, (int)MathF.Round(rMax * 100f));
                    sig = Mix(sig, mechIds.Count);
                }
            }
            int totalBw = p.mechanitor.TotalBandwidth;
            int usedBw = p.mechanitor.UsedBandwidth;
            data.Mechanitors.Add(new ReplicaMechanitorRow(p.thingIDNumber, totalBw, usedBw, groups));
            sig = Mix(sig, p.thingIDNumber);
            sig = Mix(sig, totalBw);
            sig = Mix(sig, usedBw);
        }

        foreach (var p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
        {
            if (p == null || !p.IsColonyMech) continue;
            if (data.Mechs.Count >= ReplicaColonyExtras.MaxMechs) break;
            int overseerId = p.GetOverseer()?.thingIDNumber ?? 0;
            float energyPct = p.needs?.energy?.CurLevelPercentage ?? 1f;
            bool autoRepair = p.GetComp<CompMechRepairable>()?.autoRepair ?? false;
            data.Mechs.Add(new ReplicaMechState(p.thingIDNumber, overseerId, energyPct, autoRepair));
            sig = Mix(sig, p.thingIDNumber);
            sig = Mix(sig, overseerId);
            sig = Mix(sig, (int)MathF.Round(energyPct * 100f));
            sig = Mix(sig, autoRepair ? 1 : 0);
        }

        if (data.Mechanitors.Count == 0 && data.Mechs.Count == 0) return null;
        if (!initial && sig == state.LastSig) return null;
        state.LastSig = sig;
        return data;
    }

    internal static void Clear()
    {
        _cachedData = null;
        LastAppliedAutoRepair.Clear();
    }

    internal static void OnBuilt(Map map)
    {
        if (_cachedData != null) Apply(map, _cachedData);
    }

    // Resolve mech references after the pawns exist.
    internal static void Apply(Map map, ReplicaMechanitorData? data)
    {
        if (!ModsConfig.BiotechActive || data == null || map == null || map.Disposed ||
            !ReplicaClientManager.IsReplicaMap(map))
            return;
        _cachedData = data;

        bool prev = _applyingFromHost;
        _applyingFromHost = true;
        try
        {
            // 1. Bind mechanitor trackers and control groups.
            foreach (var row in data.Mechanitors)
            {
                if (!ReplicaClientManager.TryResolveRemoteThing(row.PawnId, out var t) || t is not Pawn mechMaster)
                    continue;
                mechMaster.mechanitor ??= new Pawn_MechanitorTracker(mechMaster);
                var cgList = mechMaster.mechanitor.controlGroups;
                if (cgList == null) continue;
                while (cgList.Count < row.Groups.Count)
                    cgList.Add(new MechanitorControlGroup(mechMaster.mechanitor));

                foreach (var gd in row.Groups)
                {
                    var grp = cgList.FirstOrDefault(c => c != null && c.Index == gd.Index)
                        ?? (gd.Index >= 1 && gd.Index <= cgList.Count ? cgList[gd.Index - 1] : null);
                    if (grp == null) continue;
                    if (!string.IsNullOrEmpty(gd.WorkModeDef) &&
                        DefDatabase<MechWorkModeDef>.GetNamedSilentFail(gd.WorkModeDef) is { } modeDef &&
                        WorkModeRef != null)
                        WorkModeRef(grp) = modeDef;
                    grp.mechRechargeThresholds = new FloatRange(gd.RechargeMin, gd.RechargeMax);
                    if (GroupMechsRef != null)
                    {
                        var assigned = GroupMechsRef(grp);
                        if (assigned != null)
                        {
                            assigned.Clear();
                            foreach (int mid in gd.MechIds)
                                if (ReplicaClientManager.TryResolveRemoteThing(mid, out var mt) && mt is Pawn mp)
                                    assigned.Add(new AssignedMech(mp));
                        }
                    }
                }
            }

            // 2. Bind colony mech overseer relations, energy & auto-repair.
            foreach (var ms in data.Mechs)
            {
                if (!ReplicaClientManager.TryResolveRemoteThing(ms.PawnId, out var t) || t is not Pawn mech)
                    continue;
                if (mech.needs?.energy != null)
                    mech.needs.energy.CurLevelPercentage = Math.Clamp(ms.EnergyPct, 0f, 1f);
                if (mech.GetComp<CompMechRepairable>() is { } rep)
                {
                    rep.autoRepair = ms.AutoRepair;
                    LastAppliedAutoRepair[ms.PawnId] = ms.AutoRepair;
                }

                if (ms.OverseerId > 0 &&
                    ReplicaClientManager.TryResolveRemoteThing(ms.OverseerId, out var ot) && ot is Pawn overseer)
                {
                    overseer.mechanitor ??= new Pawn_MechanitorTracker(overseer);
                    if (mech.relations != null && overseer.relations != null && mech.GetOverseer() != overseer)
                    {
                        var old = mech.GetOverseer();
                        if (old != null) old.relations?.RemoveDirectRelation(PawnRelationDefOf.Overseer, mech);
                        if (!overseer.relations.DirectRelationExists(PawnRelationDefOf.Overseer, mech))
                            overseer.relations.AddDirectRelation(PawnRelationDefOf.Overseer, mech);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 同步机械师与机械族状态失败：{ex}", 508261);
        }
        finally { _applyingFromHost = prev; }
    }

    // Validate control-group edits on the host.
    internal static bool TryHandleHostAction(Map map, RemoteCommandPacket cmd)
    {
        if (!ModsConfig.BiotechActive || cmd.StuffDefName is not (SchemaWorkMode or SchemaAutoRepair or SchemaAssignGroup or SchemaRecharge))
            return false;
        if (map.Disposed || ReplicaClientManager.IsReplicaMap(map) ||
            !UI.CoopAccess.TryGetMemberPermissions(cmd.SenderPlayerId, cmd.SettlementKey, out var rights) ||
            !rights.CanControlHostPawns())
            return true;

        int pawnId = cmd.ClickedThingIds.Count > 0 ? cmd.ClickedThingIds[0] : 0;
        if (pawnId <= 0 || Control.RemoteControlHost.IsPawnLockedToHost(pawnId)) return true;

        if (cmd.StuffDefName == SchemaWorkMode)
        {
            var master = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.thingIDNumber == pawnId);
            var mode = DefDatabase<MechWorkModeDef>.GetNamedSilentFail(cmd.DefName);
            if (master?.mechanitor?.controlGroups is { } groups && mode != null)
            {
                var grp = groups.FirstOrDefault(g => g != null && g.Index == cmd.IntValue)
                    ?? (cmd.IntValue >= 1 && cmd.IntValue <= groups.Count ? groups[cmd.IntValue - 1] : null);
                if (grp != null)
                {
                    grp.SetWorkMode(mode);
                    ReplicaHostSampler.RequestPanelRefresh(map);
                }
            }
            return true;
        }

        if (cmd.StuffDefName == SchemaAutoRepair)
        {
            var mech = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer)
                .FirstOrDefault(p => p.thingIDNumber == pawnId && p.IsColonyMech);
            if (mech?.GetComp<CompMechRepairable>() is { } rep)
            {
                rep.autoRepair = cmd.BoolFlag;
                ReplicaHostSampler.RequestPanelRefresh(map);
            }
            return true;
        }

        if (cmd.StuffDefName == SchemaAssignGroup)
        {
            var mech = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer)
                .FirstOrDefault(p => p.thingIDNumber == pawnId && p.IsColonyMech);
            if (mech?.GetOverseer() is { mechanitor.controlGroups: { } groups })
            {
                var grp = groups.FirstOrDefault(g => g != null && g.Index == cmd.IntValue)
                    ?? (cmd.IntValue >= 1 && cmd.IntValue <= groups.Count ? groups[cmd.IntValue - 1] : null);
                if (grp != null)
                {
                    grp.Assign(mech);
                    ReplicaHostSampler.RequestPanelRefresh(map);
                }
            }
            return true;
        }

        if (cmd.StuffDefName == SchemaRecharge)
        {
            var master = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.thingIDNumber == pawnId);
            if (master?.mechanitor?.controlGroups is { } groups)
            {
                var grp = groups.FirstOrDefault(g => g != null && g.Index == cmd.IntValue)
                    ?? (cmd.IntValue >= 1 && cmd.IntValue <= groups.Count ? groups[cmd.IntValue - 1] : null);
                if (grp != null)
                {
                    float rMin = Math.Clamp(cmd.ClickX, 0f, 1f);
                    float rMax = Math.Clamp(cmd.ClickZ, rMin, 1f);
                    grp.mechRechargeThresholds = new FloatRange(rMin, rMax);
                    ReplicaHostSampler.RequestPanelRefresh(map);
                }
            }
            return true;
        }
        return false;
    }

    [HarmonyPatch(typeof(MechanitorControlGroup), nameof(MechanitorControlGroup.Assign), typeof(Pawn))]
    private static class Patch_ReplicaControlGroupAssign
    {
        private static bool Prepare() => AccessTools.TypeByName("RimWorld.MechanitorControlGroup") != null;

        private static bool Prefix(MechanitorControlGroup __instance, Pawn __0)
        {
            if (_applyingFromHost) return false;
            if (__0 == null || !ReplicaClientManager.IsReplicaMap(__0.Map))
                return true;
            if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(__0.Map))
                return false;
            if (!ReplicaClientManager.CurrentPermissions.CanControlHostPawns())
            {
                Messages.Message(RimText.Get("没有操控机械师控制组的权限。"), MessageTypeDefOf.RejectInput, false);
                return false;
            }
            if (!ReplicaClientManager.TryGetRemoteId(__0, out int mechId)) return false;
            RimSphereRuntime.Transport.Send(new RemoteCommandPacket
            {
                RequestId = Guid.NewGuid().ToString("N")[..10],
                SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                Kind = RemoteCommandKind.ModAction,
                Rotation = (byte)ModTarget.Pawn,
                ClickedThingIds = [mechId],
                DefName = "Assign",
                IntValue = __instance.Index,
                StuffDefName = SchemaAssignGroup,
                Label = "{}"
            });
            return false;
        }
    }

    [HarmonyPatch(typeof(MainTabWindow_Mechs), nameof(MainTabWindow_Mechs.DoWindowContents))]
    private static class Patch_ReplicaMechsTabAutoRepair
    {
        private static bool Prepare() => AccessTools.TypeByName("RimWorld.MainTabWindow_Mechs") != null;

        private static void Postfix()
        {
            if (!ModsConfig.BiotechActive || !ReplicaClientManager.CurrentReplica(Find.CurrentMap) ||
                Find.CurrentMap is not { } map) return;
            var ev = UnityEngine.Event.current;
            if (ev == null || ev.rawType is not (UnityEngine.EventType.MouseDown or UnityEngine.EventType.MouseUp or UnityEngine.EventType.KeyDown))
                return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now - _lastMechPollAt < 0.15f) return;
            _lastMechPollAt = now;

            bool allowed = RimSphereRuntime.IsConnected && ReplicaClientManager.CurrentPermissions.CanControlHostPawns();
            foreach (var p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
            {
                if (p == null || !p.IsColonyMech || p.GetComp<CompMechRepairable>() is not { } rep) continue;
                if (!ReplicaClientManager.TryGetRemoteId(p, out int mechId)) continue;
                if (!LastAppliedAutoRepair.TryGetValue(mechId, out bool prev) || prev == rep.autoRepair) continue;
                if (!allowed)
                {
                    rep.autoRepair = prev;
                    continue;
                }
                LastAppliedAutoRepair[mechId] = rep.autoRepair;
                RimSphereRuntime.Transport.Send(new RemoteCommandPacket
                {
                    RequestId = Guid.NewGuid().ToString("N")[..10],
                    SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                    Kind = RemoteCommandKind.ModAction,
                    Rotation = (byte)ModTarget.Pawn,
                    ClickedThingIds = [mechId],
                    DefName = "AutoRepair",
                    BoolFlag = rep.autoRepair,
                    StuffDefName = SchemaAutoRepair,
                    Label = "{}"
                });
            }
        }
    }

    [HarmonyPatch(typeof(MechanitorControlGroup), nameof(MechanitorControlGroup.SetWorkMode), typeof(MechWorkModeDef))]
    private static class Patch_ReplicaControlGroupWorkMode
    {
        private static bool Prepare() => AccessTools.TypeByName("RimWorld.MechanitorControlGroup") != null;

        private static bool Prefix(MechanitorControlGroup __instance, MechWorkModeDef __0)
        {
            if (_applyingFromHost || __0 == null || __instance?.Tracker?.Pawn is not { } pawn ||
                !ReplicaClientManager.IsReplicaMap(pawn.Map))
                return true;
            if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(pawn.Map))
                return false;
            if (!ReplicaClientManager.CurrentPermissions.CanControlHostPawns())
            {
                Messages.Message(RimText.Get("没有操控机械师控制组的权限。"), MessageTypeDefOf.RejectInput, false);
                return false;
            }
            if (!ReplicaClientManager.TryGetRemoteId(pawn, out int remoteId)) return false;
            RimSphereRuntime.Transport.Send(new RemoteCommandPacket
            {
                RequestId = Guid.NewGuid().ToString("N")[..10],
                SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                Kind = RemoteCommandKind.ModAction,
                Rotation = (byte)ModTarget.Pawn,
                ClickedThingIds = [remoteId],
                DefName = __0.defName,
                IntValue = __instance.Index,
                StuffDefName = SchemaWorkMode,
                Label = "{}"
            });
            return false;
        }
    }

    [HarmonyPatch(typeof(Dialog_RechargeSettings), nameof(Dialog_RechargeSettings.DoWindowContents))]
    private static class Patch_ReplicaRechargeSettings
    {
        private static readonly System.Reflection.FieldInfo? ControlGroupField =
            AccessTools.Field(typeof(Dialog_RechargeSettings), "controlGroup");

        private static bool Prepare() => AccessTools.TypeByName("Verse.Dialog_RechargeSettings") != null && ControlGroupField != null;

        private static void Prefix(Dialog_RechargeSettings __instance, out (MechanitorControlGroup? Group, FloatRange Before) __state)
        {
            var grp = ControlGroupField?.GetValue(__instance) as MechanitorControlGroup;
            __state = (grp, grp?.mechRechargeThresholds ?? default);
        }

        private static void Postfix((MechanitorControlGroup? Group, FloatRange Before) __state)
        {
            if (_applyingFromHost || __state.Group is not { } grp) return;
            var after = grp.mechRechargeThresholds;
            if (MathF.Abs(after.min - __state.Before.min) < 0.0001f && MathF.Abs(after.max - __state.Before.max) < 0.0001f)
                return;
            if (grp.Tracker?.Pawn is not { } pawn || !ReplicaClientManager.IsReplicaMap(pawn.Map))
                return;
            if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(pawn.Map) ||
                !ReplicaClientManager.CurrentPermissions.CanControlHostPawns())
            {
                grp.mechRechargeThresholds = __state.Before;
                Messages.Message(RimText.Get("没有操控机械师控制组的权限。"), MessageTypeDefOf.RejectInput, false);
                return;
            }
            if (!ReplicaClientManager.TryGetRemoteId(pawn, out int remoteId))
            {
                grp.mechRechargeThresholds = __state.Before;
                return;
            }
            float rMin = Math.Clamp(after.min, 0f, 1f);
            float rMax = Math.Clamp(after.max, rMin, 1f);
            RimSphereRuntime.Transport.Send(new RemoteCommandPacket
            {
                RequestId = Guid.NewGuid().ToString("N")[..10],
                SettlementKey = ReplicaClientManager.ActiveSettlementKey,
                Kind = RemoteCommandKind.ModAction,
                Rotation = (byte)ModTarget.Pawn,
                ClickedThingIds = [remoteId],
                DefName = "Recharge",
                IntValue = grp.Index,
                ClickX = rMin,
                ClickZ = rMax,
                StuffDefName = SchemaRecharge,
                Label = "{}"
            });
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
