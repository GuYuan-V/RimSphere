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
        public bool SelfTend;
        public bool SettingsReady;
        public bool InventoryInitialized;
    }

    private static readonly Dictionary<Pawn, Binding> Bindings = new(ReferenceEqualityComparer.Instance);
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

    private static void CaptureContents(Pawn p, ReplicaPawnDetails row, bool corpse)
    {
        foreach (var (t, slot) in Held(p))
        {
            if (t == null || t.Destroyed || t.stackCount < 1 || t.thingIDNumber <= 0) continue;
            byte quality = t.TryGetQuality(out var q) ? (byte)q : byte.MaxValue;
            row.Held.Add(new(t.thingIDNumber, slot, t.def.defName, t.Stuff?.defName ?? "",
                t.stackCount, t.HitPoints, quality,
                slot == ReplicaHeldSlot.Apparel && t is Apparel a && p.apparel.IsLocked(a)));
            if (row.Held.Count == (corpse ? 128 : 2048)) break;
        }
        IEnumerable<Hediff> conditions = p.health.hediffSet.hediffs;
        if (corpse && p.health.hediffSet.hediffs.Count > 256)
            conditions = conditions.OrderByDescending(h => h is Hediff_MissingPart);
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
            if (row.Conditions.Count == (corpse ? 256 : 2048)) break;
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
        return state;
    }

    public static void Apply(Map map, ReplicaPawns? state)
    {
        if (state == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !ReplicaClientManager.IsReplicaMap(map) || map.Parent != ReplicaClientManager.ActiveParent) return;
        if (active != map) Bindings.Clear();
        // Flush any changes made during OnGUI before a received snapshot overwrites them.
        Tick();
        active = map;
        latest = state;
        CombatExtendedSuppression.Apply(map, state.Suppression);
        var stale = new HashSet<Pawn>(Bindings.Keys, ReferenceEqualityComparer.Instance);
        foreach (var row in state.Rows)
        {
            if (!ReplicaClientManager.TryResolveRemoteThing(row.PawnId, out var thing) || thing is not Pawn p ||
                !p.Spawned || p.Map != map || !ReplicaClientManager.TryGetPuppetState(p, out var puppet) ||
                puppet.RemoteThingId != row.PawnId) continue;
            stale.Remove(p);
            if (!Bindings.TryGetValue(p, out var binding)) Bindings[p] = binding = new Binding(p, row.PawnId);
            if (p.playerSettings != null)
            {
                p.playerSettings.medCare = binding.Care = (MedicalCareCategory)row.Care;
                p.playerSettings.selfTend = binding.SelfTend = row.SelfTend;
                binding.SettingsReady = true;
            }
            try { ApplyEquipment(binding, row); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 镜像装备同步失败：{ex}", 509880); }
            try { ApplyHealth(binding, row); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 镜像伤情同步失败：{ex}", 509881); }
            try { ApplyBills(binding, row); }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] 镜像医疗单同步失败：{ex}", 509882); }
        }
        foreach (Pawn p in stale) Bindings.Remove(p);
    }

    public static void OnBuilt(Map map)
    {
        if (map == active) Apply(map, latest);
        CombatExtendedSuppression.OnBuilt(map);
    }

    public static void Clear()
    {
        CombatExtendedSuppression.Clear();
        Bindings.Clear();
        latest = null;
        active = null;
    }
}
