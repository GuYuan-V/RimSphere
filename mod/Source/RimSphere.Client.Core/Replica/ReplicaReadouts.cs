using HarmonyLib;
using RimSphere.Client.Compat;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>Display-only state for native readouts. The host alone runs jobs and counts storage.</summary>
internal static class ReplicaReadouts
{
    private sealed class CombatInterval { public float Next; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, CombatInterval> Intervals = new();

    public static void CaptureCombat(Map map, ReplicaDeltaBatchPacket batch)
    {
        var interval = Intervals.GetOrCreateValue(map);
        float now = Time.realtimeSinceStartup;
        if (!batch.HasEnvSync && batch.HostTimeSpeed == 0) return;
        if (!batch.HasEnvSync)
            try { batch.Suppression = CombatExtendedSuppression.CaptureChanged(map, now); }
            catch (Exception e) { Log.WarningOnce($"[RimSphere] 压制状态读取失败：{e.Message}", 509552); }
        if (!batch.HasEnvSync && now < interval.Next) return;
        interval.Next = now + 0.15f;
        try { batch.Turrets = TurretSync.Capture(map, false); }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] 炮塔变化读取失败：{e.Message}", 509551); }
    }

    public static void ApplyCombat(Map map, ReplicaDeltaBatchPacket batch)
    {
        if (batch.Turrets != null)
            try { TurretSync.Apply(map, batch.Turrets); }
            catch (Exception e) { Log.WarningOnce($"[RimSphere] 炮塔同步失败：{e.Message}", 509553); }
        if (batch.Suppression != null)
            try { CombatExtendedSuppression.Apply(map, batch.Suppression); }
            catch (Exception e) { Log.WarningOnce($"[RimSphere] 压制状态同步失败：{e.Message}", 509554); }
    }

    private static readonly Dictionary<int, ReplicaColonistStatus> Latest = new();
    private static readonly HashSet<ThingDef> LastNonZeroResources = new();
    private static readonly Dictionary<string, ThingDef?> ResourceDefCache = new(StringComparer.Ordinal);
    private static readonly List<ThingDef> ClearedResources = new();
    private static readonly AccessTools.FieldRef<Pawn_DraftController, bool> Drafted =
        AccessTools.FieldRefAccess<Pawn_DraftController, bool>("draftedInt");
    private static readonly AccessTools.FieldRef<Pawn_DraftController, bool> FireAtWill =
        AccessTools.FieldRefAccess<Pawn_DraftController, bool>("fireAtWillInt");

    public static ReplicaColonyStatus Capture(Map map, bool initial = false) =>
        CaptureWithViews(map, initial, null);

    // Sample the readouts needed by the active map views.
    public static ReplicaColonyStatus CaptureWithViews(Map map, bool initial, ReplicaViewportPolicy? views)
    {
        var status = new ReplicaColonyStatus { Forecast = ExplicitTimingsForecast.Capture(map) };
        foreach (var (def, count) in map.resourceCounter.AllCountedAmounts)
        {
            if (count > 0) status.Resources[def.defName] = count;
            if (status.Resources.Count == 4096) break;
        }
        foreach (Pawn p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
        {
            if (!p.RaceProps.Humanlike) continue;
            try
            {
                string report = p.GetJobReport() ?? string.Empty;
                status.Colonists.Add(new(p.thingIDNumber, Level(p.needs?.food), Level(p.needs?.rest),
                    Level(p.needs?.joy), Activity(p), report.Length > 160 ? report[..160] : report, Badges(p)));
                if (status.Colonists.Count == 512) break;
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 无法读取角色状态：{ex.Message}", 507711); }
        }
        if (initial)
            try { status.Turrets = TurretSync.Capture(map, true); }
            catch (Exception e) { Log.WarningOnce($"[RimSphere] 炮塔快照读取失败：{e.Message}", 509555); }
        try { status.WorkSchedule = ReplicaWorkScheduleSync.Capture(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 工作和作息采集失败：{ex}", 507712); }
        try { status.Research = ReplicaResearchSync.Capture(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 研究采集失败：{ex}", 507713); }
        try { status.Plans = ReplicaPlanSync.Capture(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 规划采集失败：{ex}", 507714); }
        try { status.Zones = ReplicaZoneSync.Capture(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 区域采集失败：{ex}", 507720); }
        try { status.Sleep = ReplicaSleepSync.Capture(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 床位采集失败：{ex}", 507722); }
        try { status.Items = ReplicaItemSync.Capture(map, initial); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 物品采集失败：{ex}", 507723); }
        try { status.Bills = ReplicaBillSync.Capture(map, initial); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 生产清单读取失败：{ex}", 507761); }
        try { status.Pawns = ReplicaPawnSync.Capture(map, initial); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 装备与健康读取失败：{ex}", 507762); }
        try { status.Fields = ReplicaFieldSync.Capture(map, initial); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 作物与建筑读取失败：{ex}", 507763); }
        try { status.Cargo = ReplicaCargoSync.Capture(map, initial); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 特殊物品读取失败：{ex}", 507777); }
        try { status.Environment = ReplicaEnvironmentSync.CaptureWithViews(map, initial, views); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 环境与气体读取失败：{ex}", 507791); }
        try { status.Quests = ReplicaQuestSync.Capture(map, initial); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 任务读取失败：{ex}", 507793); }
        try
        {
            var extras = new ReplicaColonyExtras
            {
                Ideo = ReplicaIdeoSync.Capture(map, initial),
                History = ReplicaHistorySync.Capture(map, initial),
                Mechanitor = ReplicaMechanitorSync.Capture(map, initial),
                SemiRandomResearch = ReplicaResearchSync.CaptureSemiRandom(),
                Factions = ReplicaFactionSync.Capture(map, initial),
                Genes = ReplicaGeneSync.Capture(map, initial),
                GlobalModStates = ModSyncBridge.CaptureGlobals(initial),
                ItemVisuals = initial ? null : ReplicaItemVisualSync.Capture(map, initial: false)
            };
            if (!extras.IsEmpty) status.Extras = extras;
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 扩展殖民地状态采集失败：{ex}", 507795); }
        return status;
    }

    private static byte Level(Need? need) => need == null ? byte.MaxValue :
        (byte)Math.Clamp((int)MathF.Round(100 * need.CurLevelPercentage), 0, 100);

    private static ReplicaBadges? Badges(Pawn pawn)
    {
        try
        {
            var flags = ReplicaBadgeFlags.None;
            if (pawn.IsFormingCaravan()) flags |= ReplicaBadgeFlags.FormingCaravan;
            if (pawn.IsBurning()) flags |= ReplicaBadgeFlags.Burning;
            if (pawn.Inspired) flags |= ReplicaBadgeFlags.Inspired;
            if (pawn.IsSlaveOfColony) flags |= ReplicaBadgeFlags.Slave;
            var ideo = pawn.Ideo;
            var role = ideo?.GetRole(pawn);
            var other = pawn.HasExtraMiniFaction() ? pawn.GetExtraMiniFaction() :
                pawn.HasExtraHomeFaction() ? pawn.GetExtraHomeFaction() : null;
            Color32 color = role != null && ideo != null ? ideo.Color : other?.Color ?? Color.white;
            return new ReplicaBadges(flags, role?.def.defName ?? "", role == null ? "" : ideo?.iconDef?.defName ?? "",
                other?.def.defName ?? "", (color.r << 16) | (color.g << 8) | color.b);
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 读取头像图标失败：{ex.Message}", 507729);
            return null;
        }
    }

    private static ReplicaActivity Activity(Pawn pawn)
    {
        if (pawn.InAggroMentalState) return ReplicaActivity.MentalStateAggro;
        if (pawn.InMentalState) return ReplicaActivity.MentalStateNonAggro;
        if (pawn.InBed() && pawn.CurrentBed()?.Medical == true) return ReplicaActivity.MedicalRest;
        if (pawn.jobs?.curDriver?.asleep == true) return ReplicaActivity.Sleeping;
        var job = pawn.CurJob?.def;
        if (job == JobDefOf.FleeAndCower) return ReplicaActivity.Fleeing;
        if (job == JobDefOf.AttackMelee || job == JobDefOf.AttackStatic ||
            (job == JobDefOf.Wait_Combat && pawn.stances?.curStance is Stance_Busy busy && busy.focusTarg.IsValid))
            return ReplicaActivity.Attacking;
        return pawn.mindState?.IsIdle == true && GenDate.DaysPassed >= 1 ? ReplicaActivity.Idle : ReplicaActivity.None;
    }

    public static void Apply(Map map, ReplicaColonyStatus? status, bool applySummary = true)
    {
        if (status == null) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (status.Forecast != null) ExplicitTimingsForecast.Apply(map, status.Forecast);
        bool updateSummary = applySummary || status.Colonists.Count > 0 || status.Resources.Count > 0;
        if (updateSummary)
        {
            Latest.Clear();
            foreach (var p in status.Colonists) Latest[p.ThingId] = p;
            var totals = map.resourceCounter.AllCountedAmounts;
            // Clear only previously non-zero defs absent from the new snapshot instead of copying
            // all 10k-15k modded ThingDef keys every second.
            ClearedResources.Clear();
            foreach (var prev in LastNonZeroResources)
                if (!status.Resources.ContainsKey(prev.defName))
                    ClearedResources.Add(prev);
            for (int i = 0; i < ClearedResources.Count; i++)
            {
                var def = ClearedResources[i];
                totals[def] = 0;
                LastNonZeroResources.Remove(def);
            }
            foreach (var (name, count) in status.Resources)
            {
                if (!ResourceDefCache.TryGetValue(name, out var def))
                    ResourceDefCache[name] = def = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                if (def == null) continue;
                totals[def] = count;
                if (count > 0) LastNonZeroResources.Add(def);
                else LastNonZeroResources.Remove(def);
            }
        }
        long tSummary = System.Diagnostics.Stopwatch.GetTimestamp();

        if (status.Turrets != null)
            try { TurretSync.Apply(map, status.Turrets); }
            catch (Exception e) { Log.WarningOnce($"[RimSphere] 炮塔快照同步失败：{e.Message}", 509556); }
        try { ReplicaWorkScheduleSync.Apply(map, status.WorkSchedule); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 工作和作息同步失败：{ex}", 507715); }
        try { ReplicaResearchSync.Apply(map, status.Research); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 研究同步失败：{ex}", 507716); }
        long tResearch = System.Diagnostics.Stopwatch.GetTimestamp();
        try { ReplicaPlanSync.Apply(map, status.Plans); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 规划同步失败：{ex}", 507717); }
        try { ReplicaZoneSync.Apply(map, status.Zones); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 区域同步失败：{ex}", 507721); }
        try { ReplicaItemSync.Apply(map, status.Items); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 物品同步失败：{ex}", 507724); }
        long tItems = System.Diagnostics.Stopwatch.GetTimestamp();
        try { ReplicaSleepSync.Apply(map, status.Sleep); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 床位同步失败：{ex}", 507725); }
        try { ReplicaBillSync.Apply(map, status.Bills); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 生产清单同步失败：{ex}", 507764); }
        try { ReplicaPawnSync.Apply(map, status.Pawns); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 装备与健康同步失败：{ex}", 507765); }
        long tPawns = System.Diagnostics.Stopwatch.GetTimestamp();
        try { ReplicaFieldSync.Apply(map, status.Fields); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 作物与建筑同步失败：{ex}", 507766); }
        long tFields = System.Diagnostics.Stopwatch.GetTimestamp();
        try { ReplicaCargoSync.Apply(map, status.Cargo); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 特殊物品同步失败：{ex}", 507778); }
        try { ReplicaEnvironmentSync.Apply(map, status.Environment); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 环境与气体同步失败：{ex}", 507792); }
        try { ReplicaQuestSync.Apply(map, status.Quests); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 任务同步失败：{ex}", 507794); }
        long tEnvCargo = System.Diagnostics.Stopwatch.GetTimestamp();
        if (status.Extras is { } extras)
        {
            try { ReplicaIdeoSync.Apply(map, extras.Ideo); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 文化同步失败：{ex}", 507796); }
            try { ReplicaHistorySync.Apply(map, extras.History); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 财富与历史同步失败：{ex}", 507797); }
            try { ReplicaMechanitorSync.Apply(map, extras.Mechanitor); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 机械师同步失败：{ex}", 507798); }
            try { ReplicaResearchSync.ApplySemiRandom(extras.SemiRandomResearch); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 半随机研究同步失败：{ex}", 507799); }
            try { ReplicaFactionSync.Apply(map, extras.Factions); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 派系关系同步失败：{ex}", 507800); }
            try { ReplicaGeneSync.Apply(map, extras.Genes); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 基因数据同步失败：{ex}", 507801); }
            try { ModSyncBridge.RestoreGlobals(extras.GlobalModStates); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 全局模组状态同步失败：{ex}", 507802); }
            try { Compat.BuiltInAdapters.VFEEmpireCompatModule.RetryPendingColonistLinks(); }
            catch { }
            try { ReplicaItemVisualSync.Apply(map, extras.ItemVisuals); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 物品外观增量同步失败：{ex}", 508915); }
        }
        long tExtras = System.Diagnostics.Stopwatch.GetTimestamp();
        ReplicaFrameMonitor.RecordApplyPhases(t0, tSummary, tResearch, tItems, tPawns, tFields, tEnvCargo, tExtras);

        if (updateSummary)
        {
            foreach (Pawn pawn in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
                if (ReplicaClientManager.TryGetPuppetState(pawn, out var state)) ApplyNeeds(state);
        }
    }

    public static void OnBuilt(Map map)
    {
        try { TurretSync.OnBuilt(map); }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] 炮塔初始化失败：{e.Message}", 509557); }
        try { ReplicaItemSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对物品失败：{ex}", 507726); }
        try { ReplicaSleepSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对床位失败：{ex}", 507727); }
        try { ReplicaZoneSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对货架失败：{ex}", 507767); }
        try { ReplicaBillSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对生产清单失败：{ex}", 507768); }
        try { ReplicaPawnSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对装备与健康失败：{ex}", 507769); }
        try { ReplicaFieldSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对作物与建筑失败：{ex}", 507770); }
        try { ReplicaCargoSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对特殊物品失败：{ex}", 507779); }
        try { ReplicaGeneSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对基因失败：{ex}", 507803); }
        try { ReplicaMechanitorSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对机械师失败：{ex}", 507804); }
        try { ReplicaItemVisualSync.OnBuilt(map); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 首次核对物品外观失败：{ex}", 508916); }
    }

    public static void Clear()
    {
        ExplicitTimingsForecast.Clear();
        Latest.Clear();
        LastNonZeroResources.Clear();
        ClearedResources.Clear();
        ReplicaItemVisualSync.Clear();
        ReplicaWorkScheduleSync.Clear();
        ReplicaResearchSync.Clear();
        ReplicaPlanSync.Clear();
        ReplicaZoneSync.Clear();
        ReplicaItemSync.Clear();
        ReplicaSleepSync.Clear();
        ReplicaBillSync.Clear();
        ReplicaPawnSync.Clear();
        ReplicaFieldSync.Clear();
        ReplicaCargoSync.Clear();
        ReplicaQuestSync.Clear();
        ReplicaIdeoSync.Clear();
        ReplicaHistorySync.Clear();
        ReplicaFactionSync.Clear();
        ReplicaGeneSync.Clear();
        ReplicaMechanitorSync.Clear();
        ModSyncBridge.ClearGlobals();
        TurretSync.Clear();
        ComponentBridge.Clear();
    }

    public static void Bind(ReplicaClientManager.PuppetVisualState state)
    {
        ApplyOrders(state);
        ApplyNeeds(state);
        try { ReplicaWorkScheduleSync.Bind(state); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 初始化工作和作息失败：{ex}", 507718); }
        try { ReplicaPawnSync.Bind(state); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 初始化角色健康失败：{ex}", 507783); }
    }

    public static void ApplyOrders(ReplicaClientManager.PuppetVisualState state)
    {
        if (state.LocalPawn.drafter is not { } drafter) return;
        // The public setters can start/stop real jobs and play sounds on the viewer.
        bool drafted = (state.Flags & 1) != 0;
        Drafted(drafter) = drafted;
        FireAtWill(drafter) = (state.Flags & 0x20) != 0;
        if (!drafted && state.LocalPawn.jobs?.curJob?.def == JobDefOf.Wait_Combat)
            state.LocalPawn.jobs.EndCurrentJob(Verse.AI.JobCondition.InterruptForced, startNewJob: false);
        ReplicaPawnRegistration.EnsureNonNullIdleJob(state.LocalPawn);
    }

    private static void ApplyNeeds(ReplicaClientManager.PuppetVisualState state)
    {
        if (!Latest.TryGetValue(state.RemoteThingId, out var p)) return;
        try
        {
            var needs = state.LocalPawn.needs;
            Set(needs?.food, p.Food);
            Set(needs?.rest, p.Rest);
            Set(needs?.joy, p.Joy);
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 角色需求同步失败：{ex.Message}", 507719); }
        static void Set(Need? need, byte value)
        {
            if (need != null && value <= 100) need.CurLevelPercentage = value / 100f;
        }
    }

    public static bool TryGet(Pawn pawn, out ReplicaColonistStatus status)
    {
        status = default;
        return Latest.Count != 0 && ReplicaClientManager.TryGetPuppetState(pawn, out var state) &&
               Latest.TryGetValue(state.RemoteThingId, out status);
    }
}

[HarmonyPatch(typeof(MainTabsRoot), nameof(MainTabsRoot.SetCurrentTab))]
internal static class Patch_ReplicaPanelOpen
{
    public static void Postfix(MainButtonDef __0)
    {
        if (__0 == null || !RimSphereRuntime.IsConnected || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !ReplicaClientManager.HasActiveReplica) return;
        RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            RequestId = Guid.NewGuid().ToString("N")[..10],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            Kind = RemoteCommandKind.RefreshColonyPanels
        });
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.GetJobReport))]
internal static class Patch_ReplicaJobReport
{
    public static bool Prefix(Pawn __instance, ref string __result)
    {
        if (!ReplicaReadouts.TryGet(__instance, out var status)) return true;
        __result = status.JobReport;
        return false;
    }
}

[HarmonyPatch(typeof(SummaryHealthHandler), nameof(SummaryHealthHandler.SummaryHealthPercent), MethodType.Getter)]
internal static class Patch_ReplicaSummaryHealth
{
    public static bool Prefix(Pawn ___pawn, ref float __result)
    {
        if (ReplicaClientManager.ActiveParent == null ||
            !ReplicaClientManager.TryGetPuppetState(___pawn, out var state)) return true;
        __result = Math.Clamp(state.HealthPercent / 100f, 0f, 1f);
        return false;
    }
}

[HarmonyPatch(typeof(ColonistBarColonistDrawer), "DrawIcons")]
internal static class Patch_ReplicaActivityIcon
{
    private static readonly Dictionary<string, Texture2D?> Icons = new(StringComparer.Ordinal);
    private static readonly Dictionary<ReplicaActivity, string> Activities =
        Enum.GetValues<ReplicaActivity>().ToDictionary(a => a, a => a.ToString());

    private static Texture2D? Icon(string key)
    {
        if (!Icons.TryGetValue(key, out var texture))
            Icons[key] = texture = AccessTools.Field(typeof(ColonistBarColonistDrawer), "Icon_" + key)
                ?.GetValue(null) as Texture2D;
        return texture;
    }

    // Keep the same ordering and sizing as the game's bar. A viewer has no
    // local jobs or ideology assignments to drive these icons reliably.
    public static bool Prefix(Rect __0, Pawn __1)
    {
        if (TravelPortraits.DrawStatus(__0, __1)) return false;
        if (!ReplicaReadouts.TryGet(__1, out var row) || __1.Dead) return true;
        var oldColor = GUI.color;
        try
        {
            var badges = row.Badges;
            var flags = badges?.Flags ?? ReplicaBadgeFlags.None;
            var caravan = (flags & ReplicaBadgeFlags.FormingCaravan) != 0 ? Icon("FormingCaravan") : null;
            var activity = row.Activity != ReplicaActivity.None && Activities.TryGetValue(row.Activity, out var key)
                ? Icon(key) : null;
            var burning = (flags & ReplicaBadgeFlags.Burning) != 0 ? Icon("Burning") : null;
            var inspired = (flags & ReplicaBadgeFlags.Inspired) != 0 ? Icon("Inspired") : null;
            Texture2D? identity = null;
            Color tint = Color.white;
            if ((flags & ReplicaBadgeFlags.Slave) != 0)
                identity = __1.guest?.GetIcon();
            else if (badges is { } b)
            {
                if (b.RoleDef.Length != 0)
                    identity = DefDatabase<PreceptDef>.GetNamedSilentFail(b.RoleDef)?.Icon;
                if (identity == null && b.IdeoIconDef.Length != 0)
                    identity = DefDatabase<IdeoIconDef>.GetNamedSilentFail(b.IdeoIconDef)?.Icon;
                if (identity == null && b.FactionDef.Length != 0)
                    identity = DefDatabase<FactionDef>.GetNamedSilentFail(b.FactionDef)?.FactionIcon;
                tint = new Color32((byte)(b.ColorRgb >> 16), (byte)(b.ColorRgb >> 8), (byte)b.ColorRgb, 255);
            }
            int count = (caravan == null ? 0 : 1) + (activity == null ? 0 : 1) + (burning == null ? 0 : 1)
                + (inspired == null ? 0 : 1) + (identity == null ? 0 : 1);
            if (count == 0) return badges == null;
            float size = Math.Min(20f * Find.ColonistBar.Scale, (__0.width - 2f) / count);
            Rect area = new(__0.x + 1, __0.yMax - size - 1, size, size);
            Draw(caravan, Color.white, RimText.Get("正在组建远行队"));
            Draw(activity, Color.white, row.JobReport);
            Draw(burning, Color.white, RimText.Get("着火"));
            Draw(inspired, Color.white, RimText.Get("灵感"));
            Draw(identity, tint, null);
            return false;

            void Draw(Texture2D? icon, Color color, string? tooltip)
            {
                if (icon == null) return;
                GUI.color = color;
                GUI.DrawTexture(area, icon);
                if (!string.IsNullOrEmpty(tooltip)) TooltipHandler.TipRegion(area, tooltip);
                area.x += size;
            }
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 头像图标显示失败：{ex.Message}", 507730);
            return true;
        }
        finally { GUI.color = oldColor; }
    }
}
