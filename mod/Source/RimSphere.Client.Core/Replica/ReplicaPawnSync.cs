using HarmonyLib;
using RimSphere.Client.Compat;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

// The initial deep pawn remains intact. Subsequent updates reconcile individual
// inventory entries, health conditions and bills, never serialize an entire pawn.
internal static partial class ReplicaPawnSync
{
    private sealed class Binding(Pawn pawn, int id)
    {
        public readonly Pawn Pawn = pawn;
        public readonly int Id = id;
        public readonly Dictionary<int, Thing> Items = new();
        public readonly Dictionary<int, Hediff> Health = new();
        public readonly Dictionary<int, Bill_Medical> Bills = new();
        public readonly Dictionary<int, bool> Suspended = new();
        public MedicalCareCategory Care;
        public GuestState? Guest;
        public AssignmentState? Assignments;
        public AnimalState? Animal;
        public bool SelfTend;
        public bool SettingsReady;
        public string NameKey = "";
        public bool NameReady;
        public bool InventoryInitialized;
        public bool HealthInitialized;
        public Dictionary<PawnCapacityDef, float>? Capacities;
        public float Pain = -1, Bleed = -1;
        public ulong LastRowHash;
        public int LastProfileLen = -1;
    }

    private static ulong ComputeApplyHash(ReplicaPawnDetails row)
    {
        ulong h = 14695981039346656037UL;
        void Mix(ulong v) { h = (h ^ v) * 1099511628211UL; }
        void MixStr(string s) { for (int i = 0; i < s.Length; i++) Mix(s[i]); Mix(0xFF); }
        Mix(row.Care);
        Mix(row.SelfTend ? 1UL : 0UL);
        Mix(row.Downed ? 1UL : 0UL);
        Mix((ulong)row.Held.Count);
        for (int i = 0; i < row.Held.Count; i++)
        {
            var it = row.Held[i];
            Mix((ulong)it.Id); Mix((ulong)it.Slot); Mix((ulong)it.Count); Mix((ulong)it.HitPoints);
            Mix(it.Quality); Mix(it.Locked ? 1UL : 0UL); MixStr(it.DefName); MixStr(it.Stuff);
        }
        Mix((ulong)row.Conditions.Count);
        for (int i = 0; i < row.Conditions.Count; i++)
        {
            var c = row.Conditions[i];
            Mix((ulong)c.Id); Mix((ulong)c.PartIndex); Mix((ulong)BitConverter.SingleToInt32Bits(c.Severity));
            Mix((ulong)c.Age); Mix((ulong)c.TendTicks); Mix((ulong)BitConverter.SingleToInt32Bits(c.TendQuality));
            Mix((c.Permanent ? 1UL : 0UL) | (c.Visible ? 2UL : 0UL)); MixStr(c.DefName); MixStr(c.Source);
        }
        Mix((ulong)row.Operations.Count);
        for (int i = 0; i < row.Operations.Count; i++)
        {
            var op = row.Operations[i];
            Mix((ulong)op.Id); Mix((ulong)op.PartIndex); Mix(op.Suspended ? 1UL : 0UL); MixStr(op.Recipe);
        }
        if (row.CombatWeapon is { } w)
        {
            Mix((ulong)w.WeaponId); Mix((ulong)w.Magazine); MixStr(w.LoadedAmmo); MixStr(w.SelectedAmmo);
            MixStr(w.FireMode); MixStr(w.AimMode); MixStr(w.TargetMode);
        }
        var prof = row.Profile;
        Mix((ulong)prof.Length);
        for (int i = 0; i < prof.Length; i++) Mix(prof[i]);
        return h;
    }

    private static readonly Dictionary<Pawn, Binding> Bindings = new(ReferenceEqualityComparer.Instance);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, ReplicaSnapshotPolicy.NonPlayerHealthFilter> NonPlayerHealthTrackers = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, ReplicaCrowd> Crowds = new();
    internal static bool HasCrowd(Map map) => Crowds.TryGetValue(map, out _);
    // A healthy released animal still needs a final identity update, including
    // an explicitly cleared name. Avoid streaming profiles for all wildlife.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, object> FormerPets = new();
    private static readonly object PetMarker = new();
    private static readonly Dictionary<int, ReplicaPawnDetails> LatestRows = new();
    internal static ThingWithComps? BoundPrimary(Pawn pawn, int id) =>
        Bindings.TryGetValue(pawn, out var binding) && binding.Items.TryGetValue(id, out var item) &&
        pawn.equipment?.Primary is { } gun && ReferenceEquals(item, gun) ? gun : null;
    private static readonly AccessTools.FieldRef<Bill, int> BillId = AccessTools.FieldRefAccess<Bill, int>("loadID");
    private static Map? active;
    private static ReplicaPawns? latest;

    private static int Index(Pawn p, BodyPartRecord? part) =>
        part == null ? -1 : p.RaceProps.body.AllParts.IndexOf(part);

    private static BodyPartRecord? Part(Pawn p, int index) =>
        index >= 0 && index < p.RaceProps.body.AllParts.Count ? p.RaceProps.body.AllParts[index] : null;

    private static IEnumerable<(Thing Thing, ReplicaHeldSlot Slot)> Held(Pawn p)
    {
        if (p.apparel != null)
            foreach (var t in p.apparel.WornApparel) yield return (t, ReplicaHeldSlot.Apparel);
        if (p.equipment != null)
            foreach (var t in p.equipment.AllEquipmentListForReading) yield return (t, ReplicaHeldSlot.Equipment);
        if (p.inventory?.innerContainer != null)
            foreach (var t in p.inventory.innerContainer) yield return (t, ReplicaHeldSlot.Inventory);
    }

    internal static ReplicaPawnDetails CaptureCorpseContents(Pawn pawn)
    {
        var row = new ReplicaPawnDetails { PawnId = pawn.thingIDNumber };
        CaptureContents(pawn, row, corpse: true);
        return row;
    }

    private static void CaptureContents(Pawn p, ReplicaPawnDetails row, bool corpse, bool visitor = false, bool deferProfile = false)
    {
        foreach (var (t, slot) in Held(p))
        {
            if (t == null || t.Destroyed || t.stackCount < 1 || t.thingIDNumber <= 0) continue;
            byte quality = t.TryGetQuality(out var q) ? (byte)q : byte.MaxValue;
            row.Held.Add(new(t.thingIDNumber, slot, t.def.defName, t.Stuff?.defName ?? "",
                t.stackCount, t.HitPoints, quality,
                slot == ReplicaHeldSlot.Apparel && t is Apparel a && p.apparel.IsLocked(a)));
            if (row.Held.Count == (corpse ? 128 : visitor ? 256 : 2048)) break;
        }
        CaptureConditionsOnly(p, row, corpse ? 256 : visitor ? 128 : 2048, corpse);
        if (!corpse && !deferProfile) CaptureProfile(p, row, visitor);
    }

    private static void CaptureConditionsOnly(Pawn p, ReplicaPawnDetails row, int maxCount, bool corpse = false)
    {
        IEnumerable<Hediff> conditions = p.health.hediffSet.hediffs;
        if (p.health.hediffSet.hediffs.Count > maxCount)
        {
            conditions = corpse
                ? conditions.OrderByDescending(h => h is Hediff_MissingPart)
                : conditions
                    .OrderByDescending(h => h is Hediff_MissingPart)
                    .ThenByDescending(h => h.Bleeding)
                    .ThenByDescending(h => h.Visible);
        }
        foreach (Hediff h in conditions)
        {
            var tend = h.TryGetComp<HediffComp_TendDuration>();
            float severity = h.Severity;
            int id = h.loadID > 0 ? h.loadID : -1 - row.Conditions.Count;
            row.Conditions.Add(new(id, h.def.defName, Index(p, h.Part),
                float.IsFinite(severity) ? severity : 0f, h.ageTicks, tend?.tendTicksLeft ?? -1,
                tend != null && float.IsFinite(tend.tendQuality) ? tend.tendQuality : 0f,
                h.TryGetComp<HediffComp_GetsPermanent>()?.isPermanentInt == true,
                h.Visible, h.sourceDef?.defName ?? ""));
            if (row.Conditions.Count == maxCount) break;
        }
    }

    public static ReplicaPawns Capture(Map map, bool initial)
    {
        var state = new ReplicaPawns();
        if (ReplicaClientManager.IsReplicaMap(map)) return state;
        state.Suppression = CombatExtendedSuppression.Capture(map, initial);
        foreach (Pawn p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
        {
            if (!p.Spawned || p.Dead || p.health == null) continue;
            if (p.IsAnimal) FormerPets.TryAdd(p, PetMarker);
            try
            {
                var row = new ReplicaPawnDetails
                {
                    PawnId = p.thingIDNumber,
                    Care = (byte)(p.playerSettings?.medCare ?? MedicalCareCategory.NoMeds),
                    SelfTend = p.playerSettings?.selfTend ?? false,
                    Downed = p.Downed
                };
                CaptureContents(p, row, corpse: false);
                row.CombatWeapon = CombatExtendedState.Capture(p.equipment?.Primary);
                if (p.health.surgeryBills != null)
                    foreach (Bill b in p.health.surgeryBills.Bills)
                        if (b is Bill_Medical bill && bill.recipe != null && row.Operations.Count < 128)
                            row.Operations.Add(new(BillId(bill), bill.recipe.defName, Index(p, bill.Part), bill.suspended));
                state.Rows.Add(row);
                if (state.Rows.Count == 512) break;
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法读取人物 {p.thingIDNumber} 的装备和医疗信息：{ex}", 509900 + p.thingIDNumber);
            }
        }
        if (state.Rows.Count < 512 && map.mapPawns?.AllPawnsSpawned is { Count: > 0 } allPawns)
            CaptureNonPlayerHealth(map, allPawns, state, initial);
        return state;
    }

    // Capture injuries and conditions for visitors and enemies.
    private static void CaptureNonPlayerHealth(Map map, IReadOnlyList<Pawn> allPawns, ReplicaPawns state, bool initial)
    {
        var nonPlayers = new List<Pawn>();
        for (int i = 0; i < allPawns.Count; i++)
        {
            Pawn p = allPawns[i];
            if (p != null && p.Spawned && !p.Dead && p.health?.hediffSet != null && p.Faction != Faction.OfPlayer)
                nonPlayers.Add(p);
        }
        int humans = initial ? 0 : nonPlayers.Count(p => p.RaceProps.Humanlike && !p.IsPrisonerOfColony && !p.IsSlaveOfColony);
        if (nonPlayers.Count > 1 && humans < 64)
        {
            nonPlayers.Sort(static (a, b) =>
            {
                int cmp = b.IsPrisonerOfColony.CompareTo(a.IsPrisonerOfColony);
                if (cmp != 0) return cmp;
                cmp = b.Downed.CompareTo(a.Downed);
                if (cmp != 0) return cmp;
                cmp = b.HostileTo(Faction.OfPlayer).CompareTo(a.HostileTo(Faction.OfPlayer));
                if (cmp != 0) return cmp;
                return b.RaceProps.Humanlike.CompareTo(a.RaceProps.Humanlike);
            });
        }

        if (initial)
        {
            foreach (Pawn p in nonPlayers)
            {
                if (state.Rows.Count >= 512) break;
                bool hasRelevant = NeedsDetails(p);
                if (!hasRelevant) continue;
                try
                {
                    state.Rows.Add(BuildNonPlayerHealthRow(p, hasRelevant));
                }
                catch (Exception ex)
                {
                    Log.WarningOnce($"[RimSphere] 无法读取非玩家角色 {p.thingIDNumber} 的健康信息：{ex}", 509950 + p.thingIDNumber);
                }
            }
            return;
        }

        ReplicaCrowd? crowd = null;
        if (humans >= 64)
        {
            crowd = Crowds.GetOrCreateValue(map);
            crowd.Begin(Environment.TickCount64, humans, ReplicaPawns.ProfileBudget - state.Rows.Sum(r => r.Profile.Length));
            // Rotate oldest first. A continuous stream of new wounds on one
            // group must not prevent other visitors from ever getting a name.
            nonPlayers.Sort((a, b) => crowd.LastSent(a.thingIDNumber).CompareTo(crowd.LastSent(b.thingIDNumber)));
        }
        else if (Crowds.Remove(map)) NonPlayerHealthTrackers.Remove(map);
        var tracker = NonPlayerHealthTrackers.GetOrCreateValue(map);
        bool refresh = tracker.AdvancePulse();
        var aliveIds = new HashSet<int>(nonPlayers.Count);
        var scheduled = crowd == null ? null : new HashSet<int>(humans);
        foreach (Pawn p in nonPlayers)
        {
            int id = p.thingIDNumber;
            bool paced = crowd != null && p.RaceProps.Humanlike && !p.IsPrisonerOfColony && !p.IsSlaveOfColony;
            if (paced) scheduled!.Add(id);
            else aliveIds.Add(id);
            if (state.Rows.Count >= 512) continue;
            bool hasRelevant = NeedsDetails(p);
            if (!hasRelevant && !tracker.IsTracked(id)) continue;
            try
            {
                ReplicaPawnDetails row = BuildNonPlayerHealthRow(p, hasRelevant, paced);
                if (paced)
                {
                    // The full identity contains exact age ticks, skill XP and needs.
                    // Sending those for a whole army on every hit starves the stream.
                    // Detect combat changes *before* constructing the expensive profile.
                    ulong combat = ReplicaSnapshotPolicy.ComputePawnSignature(row, combatOnly: true);
                    int faction = p.Faction?.loadID ?? -1;
                    bool focused = ReplicaHostSampler.IsViewerSelection(map, id) || Find.Selector?.IsSelected(p) == true;
                    if (!crowd!.ShouldSend(id, combat, faction, p.Downed || p.health.hediffSet.BleedRateTotal > 0, focused)) continue;
                    CaptureProfile(p, row, visitor: true);
                    state.Rows.Add(row);
                    crowd.Commit(id, combat, faction, row.Profile.Length, row.Held.Count, row.Conditions.Count);
                    continue;
                }
                ulong sig = ReplicaSnapshotPolicy.ComputePawnSignature(row);
                if (tracker.ShouldEmit(id, hasRelevant, sig, refresh) && state.Rows.Count < 512)
                    state.Rows.Add(row);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法读取非玩家角色 {id} 的健康变化：{ex}", 509950 + id);
            }
        }
        tracker.PruneMissing(aliveIds);
        crowd?.Prune(scheduled!);
    }

    private static bool NeedsDetails(Pawn p) =>
        (p.IsAnimal && FormerPets.TryGetValue(p, out _)) ||
        p.Faction != null || p.RaceProps.Humanlike || p.health.hediffSet.hediffs.Count > 0 || p.Downed || p.IsPrisonerOfColony ||
        p.equipment?.Primary != null || p.apparel?.WornApparel.Count > 0 || p.inventory?.innerContainer.Count > 0;

    private static ReplicaPawnDetails BuildNonPlayerHealthRow(Pawn p, bool hasRelevant, bool deferProfile = false)
    {
        bool prisoner = p.IsPrisonerOfColony;
        var row = new ReplicaPawnDetails
        {
            PawnId = p.thingIDNumber,
            Care = prisoner ? (byte)(p.playerSettings?.medCare ?? MedicalCareCategory.NoMeds) : (byte)0,
            SelfTend = false,
            Downed = p.Downed
        };
        if (hasRelevant)
        {
            CaptureContents(p, row, corpse: false, visitor: true, deferProfile);
            row.CombatWeapon = CombatExtendedState.Capture(p.equipment?.Primary);
        }
        if (prisoner && p.health.surgeryBills != null)
        {
            foreach (Bill b in p.health.surgeryBills.Bills)
                if (b is Bill_Medical bill && bill.recipe != null && row.Operations.Count < 64)
                    row.Operations.Add(new(BillId(bill), bill.recipe.defName, Index(p, bill.Part), bill.suspended));
        }
        return row;
    }

    public static void Apply(Map map, ReplicaPawns? state)
    {
        if (state == null || !ReplicaClientManager.IsReplicaMap(map) || map.Parent != ReplicaClientManager.ActiveParent) return;
        if (active != map)
        {
            Bindings.Clear();
            LatestRows.Clear();
        }
        // Flush explicit edits before the next host snapshot replaces them.
        // Tick checks both the displayed map and the active subscription.
        if (active == map) Tick();
        active = map;
        latest = state;
        CombatExtendedSuppression.Apply(map, state.Suppression);
        foreach (var row in state.Rows)
        {
            LatestRows[row.PawnId] = row;
            ApplyRow(map, row);
        }
        List<Pawn>? deadBindings = null;
        foreach (var kv in Bindings)
        {
            Pawn p = kv.Key;
            if (p.Destroyed || !p.Spawned || p.Map != map)
                (deadBindings ??= new List<Pawn>()).Add(p);
        }
        if (deadBindings != null)
        {
            for (int i = 0; i < deadBindings.Count; i++)
            {
                if (Bindings[deadBindings[i]].Animal != null) ClearAnimalLinks(Bindings[deadBindings[i]]);
                Bindings.Remove(deadBindings[i]);
            }
        }
        ResolveAnimalLinks(map);
    }

    // Resolve the host pawn before applying this sample.
    private static void ApplyRow(Map map, ReplicaPawnDetails row)
    {
        if (!ReplicaClientManager.TryResolveRemoteThing(row.PawnId, out var thing) || thing is not Pawn p ||
            !p.Spawned || p.Map != map || !ReplicaClientManager.TryGetPuppetState(p, out var puppet) ||
            puppet.RemoteThingId != row.PawnId) return;
        if (!Bindings.TryGetValue(p, out var binding)) Bindings[p] = binding = new Binding(p, row.PawnId);
        ulong rowHash = ComputeApplyHash(row);
        if (binding.InventoryInitialized && binding.HealthInitialized &&
            binding.LastRowHash == rowHash && binding.LastProfileLen == row.Profile.Length)
        {
            binding.SettingsReady = !ReplicaClientManager.IsSilentInspecting &&
                (p.Faction == Faction.OfPlayer || p.IsPrisonerOfColony) && p.playerSettings != null &&
                ReplicaClientManager.CurrentReplica(map);
            binding.NameReady = row.Profile.Length > 0 && p.Faction == Faction.OfPlayer &&
                !p.IsPrisoner && binding.SettingsReady;
            return;
        }
        bool isPlayer = p.Faction == Faction.OfPlayer;
        binding.Guest = null;
        binding.Assignments = null;
        binding.SettingsReady = binding.NameReady = false;
        var profile = new BinaryPackReader(row.Profile);
        bool hasProfile = false;
        try { hasProfile = row.Profile.Length > 0 && ApplyIdentity(p, ref profile); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 访客资料读取失败：{ex}", 509885); }
        if (isPlayer || row.Held.Count > 0 || binding.InventoryInitialized || hasProfile)
        {
            try { ApplyEquipment(binding, row); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 镜像装备同步失败：{ex}", 509880); }
        }
        try { ApplyHealth(binding, row); }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 镜像伤情同步失败：{ex}", 509881); }
        if (hasProfile)
        {
            try { ApplyProfile(binding, ref profile); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 人物附加状态读取失败：{ex}", 509883); }
        }
        else
        {
            binding.Pain = binding.Bleed = -1;
            binding.Capacities = null;
        }
        // Identity and guest status may both change in this very packet.
        isPlayer = p.Faction == Faction.OfPlayer;
        bool managed = isPlayer || p.IsPrisonerOfColony;
        if (managed && p.playerSettings != null)
        {
            p.playerSettings.medCare = binding.Care = (MedicalCareCategory)row.Care;
            p.playerSettings.selfTend = binding.SelfTend = !p.IsPrisoner && row.SelfTend;
            binding.SettingsReady = !ReplicaClientManager.IsSilentInspecting && ReplicaClientManager.CurrentReplica(map);
            binding.NameReady = hasProfile && isPlayer && !p.IsPrisoner && binding.SettingsReady;
            if (binding.NameReady) binding.NameKey = EncodePawnName(p);
        }
        if (managed || row.Operations.Count > 0 || binding.Bills.Count > 0)
        {
            try { ApplyBills(binding, row); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 镜像医疗单同步失败：{ex}", 509882); }
        }
        binding.LastRowHash = rowHash;
        binding.LastProfileLen = row.Profile.Length;
    }

    public static void Bind(ReplicaClientManager.PuppetVisualState state)
    {
        if (active != null && !active.Disposed && LatestRows.TryGetValue(state.RemoteThingId, out var row))
        {
            ApplyRow(active, row);
            ResolveAnimalLinks(active, state.RemoteThingId);
        }
    }

    internal static void ForgetAnimal(Pawn pet, int id)
    {
        if (Bindings.TryGetValue(pet, out var binding) && binding.Animal != null) ClearAnimalLinks(binding);
        LatestRows.Remove(id);
    }

    public static void OnBuilt(Map map)
    {
        if (map == active)
        {
            foreach (var row in LatestRows.Values)
                ApplyRow(map, row);
            ResolveAnimalLinks(map);
        }
        CombatExtendedSuppression.OnBuilt(map);
    }

    public static void Clear()
    {
        animalTableDirty = false;
        CombatExtendedSuppression.Clear();
        Bindings.Clear();
        LatestRows.Clear();
        latest = null;
        active = null;
    }
}
