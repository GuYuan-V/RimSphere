using System.Runtime.CompilerServices;
using HarmonyLib;
using RimSphere.Client.Compat;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    private static readonly AccessTools.FieldRef<Pawn_ApparelTracker, ThingOwner<Apparel>> ApparelOwner =
        AccessTools.FieldRefAccess<Pawn_ApparelTracker, ThingOwner<Apparel>>("wornApparel");
    private static readonly AccessTools.FieldRef<Pawn_EquipmentTracker, ThingOwner<ThingWithComps>> EquipmentOwner =
        AccessTools.FieldRefAccess<Pawn_EquipmentTracker, ThingOwner<ThingWithComps>>("equipment");
    private static readonly AccessTools.FieldRef<Hediff, float> Severity =
        AccessTools.FieldRefAccess<Hediff, float>("severityInt");
    private static readonly AccessTools.FieldRef<Hediff, bool> Visible =
        AccessTools.FieldRefAccess<Hediff, bool>("visible");
    private static readonly AccessTools.FieldRef<Pawn_HealthTracker, PawnHealthState> HealthState =
        AccessTools.FieldRefAccess<Pawn_HealthTracker, PawnHealthState>("healthState");

    internal static void ClearGeneratedGear(Pawn pawn)
    {
        if (pawn.apparel != null) Replace(ApparelOwner(pawn.apparel), []);
        if (pawn.equipment != null) Replace(EquipmentOwner(pawn.equipment), []);
        if (pawn.inventory != null) Replace(pawn.inventory.innerContainer, []);
    }

    // Keep the existing modded instances, colors, quality and comps from Scribe.
    // Newly acquired gear is constructed once, then matched by the host's item ID.
    private static void ApplyEquipment(Binding binding, ReplicaPawnDetails row)
    {
        var pawn = binding.Pawn;
        var unbound = binding.Items.Count == 0 ? Held(pawn).ToList() : null;
        var items = new Dictionary<int, Thing>(row.Held.Count);
        var worn = new List<Apparel>();
        var weapons = new List<ThingWithComps>();
        var carried = new List<Thing>();
        bool inventoryChanged = !binding.InventoryInitialized;
        foreach (var item in row.Held)
        {
            if (items.ContainsKey(item.Id)) continue;
            binding.Items.TryGetValue(item.Id, out var t);
            if (t == null && unbound != null)
            {
                int index = unbound.FindIndex(x => x.Slot == item.Slot && Matches(x.Thing, item));
                if (index >= 0)
                {
                    t = unbound[index].Thing;
                    unbound.RemoveAt(index);
                }
            }
            if (t == null || !Matches(t, item))
            {
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(item.DefName);
                if (def == null || def.category != ThingCategory.Item || def.IsCorpse || def.IsBlueprint ||
                    typeof(MinifiedThing).IsAssignableFrom(def.thingClass)) continue;
                var stuff = def.MadeFromStuff ? DefDatabase<ThingDef>.GetNamedSilentFail(item.Stuff) ??
                    GenStuff.DefaultStuffFor(def) : null;
                t = ThingMaker.MakeThing(def, stuff);
            }
            inventoryChanged |= t.stackCount != item.Count;
            t.stackCount = item.Count;
            if (t.def.useHitPoints && item.HitPoints > 0 && t.HitPoints != item.HitPoints) t.HitPoints = item.HitPoints;
            if (item.Quality <= 6 && t.TryGetComp<CompQuality>() is { } quality && (byte)quality.Quality != item.Quality)
                quality.SetQuality((QualityCategory)item.Quality, null);
            switch (item.Slot)
            {
                case ReplicaHeldSlot.Apparel when t is Apparel apparel && pawn.apparel != null:
                    worn.Add(apparel);
                    if (item.Locked) pawn.apparel.Lock(apparel);
                    else pawn.apparel.Unlock(apparel);
                    break;
                case ReplicaHeldSlot.Equipment when t is ThingWithComps weapon && pawn.equipment != null:
                    weapons.Add(weapon);
                    break;
                case ReplicaHeldSlot.Inventory when pawn.inventory != null:
                    carried.Add(t);
                    break;
                default: continue;
            }
            items[item.Id] = t;
        }
        bool changed = false;
        if (pawn.apparel != null)
        {
            foreach (var old in pawn.apparel.WornApparel)
                if (!worn.Contains(old)) pawn.apparel.Unlock(old);
            changed |= Replace(ApparelOwner(pawn.apparel), worn);
        }
        if (pawn.equipment != null) changed |= Replace(EquipmentOwner(pawn.equipment), weapons);
        if (pawn.inventory != null) inventoryChanged |= Replace(pawn.inventory.innerContainer, carried);
        binding.Items.Clear();
        foreach (var pair in items) binding.Items.Add(pair.Key, pair.Value);
        if (!pawn.Dead) CombatExtendedState.Apply(pawn, row, binding.Items, inventoryChanged || changed);
        binding.InventoryInitialized = true;
        if (changed) Dirty(pawn);

        static bool Matches(Thing t, ReplicaHeldItem item) =>
            !t.Destroyed && t.def.defName == item.DefName && (t.Stuff?.defName ?? "") == item.Stuff;
    }

    // Wear/AddEquipment/Drop can issue jobs, run inventory policies, or spawn
    // ground items. The guest only changes the isolated replica's display lists.
    private static bool Replace<T>(ThingOwner<T> owner, List<T> desired) where T : Thing
    {
        var list = owner.InnerListForReading;
        if (list.SequenceEqual(desired)) return false;
        foreach (Thing old in list)
            if (old.holdingOwner == owner) old.holdingOwner = null;
        list.Clear();
        list.AddRange(desired);
        foreach (Thing next in list) next.holdingOwner = owner;
        return true;
    }

    private static void Dirty(Pawn pawn)
    {
        pawn.Drawer?.renderer?.SetAllGraphicsDirty();
        PortraitsCache.SetDirty(pawn);
    }

    private static readonly ConditionalWeakTable<Pawn, Binding> Fallen = new();

    internal static void ApplyDownedFlag(Pawn pawn, bool downed)
    {
        if (pawn.Dead || pawn.health == null || pawn.Downed == downed) return;
        HealthState(pawn.health) = downed ? PawnHealthState.Down : PawnHealthState.Mobile;
        pawn.health.hediffSet?.DirtyCache();
        Dirty(pawn);
    }

    internal static void ApplyCorpseContents(Pawn pawn, ReplicaPawnDetails row)
    {
        if (!pawn.Dead) return;
        var binding = Fallen.GetValue(pawn, p => new Binding(p, row.PawnId));
        if (row.PawnId != binding.Id) return;
        ApplyHealth(binding, row, corpse: true);
        ApplyEquipment(binding, row);
    }

    private static void ApplyHealth(Binding binding, ReplicaPawnDetails row, bool corpse = false)
    {
        var p = binding.Pawn;
        var set = p.health?.hediffSet;
        if (p.health == null || set == null || p.Dead != corpse) return;
        var unbound = binding.Health.Count == 0 ? set.hediffs.ToList() : null;
        var next = new Dictionary<int, Hediff>(row.Conditions.Count);
        bool changed = p.Downed != row.Downed;
        float damageDelta = 0f;
        foreach (var health in row.Conditions)
        {
            var part = Part(p, health.PartIndex);
            if (health.PartIndex >= 0 && part == null) continue;
            bool existed = binding.Health.TryGetValue(health.Id, out var h) && h != null;
            float prevSeverity = existed ? Severity(h!) : 0f;
            if (h == null && unbound != null)
            {
                h = unbound.FirstOrDefault(x => x.def.defName == health.DefName && x.Part == part);
                if (h != null)
                {
                    unbound.Remove(h);
                    existed = true;
                    prevSeverity = Severity(h);
                }
            }
            if (h == null || h.def.defName != health.DefName || h.Part != part)
            {
                var def = DefDatabase<HediffDef>.GetNamedSilentFail(health.DefName);
                if (def == null) continue;
                h = HediffMaker.MakeHediff(def, p, part);
                existed = false;
                prevSeverity = 0f;
            }
            if (binding.HealthInitialized && !corpse && h is Hediff_Injury && !health.Permanent)
            {
                if (!existed && health.Age < 600 && health.Severity >= 0.5f)
                    damageDelta += health.Severity;
                else if (existed && health.Severity > prevSeverity + 0.5f)
                    damageDelta += health.Severity - prevSeverity;
            }
            // Do not call AddHediff/RemoveHediff, Tend or Severity setters. Their
            // normal simulation side effects include death, spawning drops and AI.
            changed |= Severity(h) != health.Severity || Visible(h) != health.Visible;
            Severity(h) = health.Severity;
            Visible(h) = health.Visible;
            h.ageTicks = health.Age;
            if ((h.sourceDef?.defName ?? "") != health.Source)
                h.sourceDef = health.Source.Length == 0 ? null : DefDatabase<ThingDef>.GetNamedSilentFail(health.Source);
            if (h.TryGetComp<HediffComp_TendDuration>() is { } tend)
            {
                changed |= (tend.tendTicksLeft > 0) != (health.TendTicks > 0) || tend.tendQuality != health.TendQuality;
                tend.tendTicksLeft = health.TendTicks;
                tend.tendQuality = health.TendQuality;
            }
            if (h.TryGetComp<HediffComp_GetsPermanent>() is { } scar) scar.isPermanentInt = health.Permanent;
            next[health.Id] = h;
        }
        bool replaced = !set.hediffs.SequenceEqual(next.Values);
        if (replaced)
        {
            set.hediffs.Clear();
            set.hediffs.AddRange(next.Values);
        }
        binding.Health.Clear();
        foreach (var pair in next) binding.Health.Add(pair.Key, pair.Value);
        if (!corpse) HealthState(p.health) = row.Downed ? PawnHealthState.Down : PawnHealthState.Mobile;
        if (changed || replaced) set.DirtyCache();
        if (replaced) Dirty(p);
        if (binding.HealthInitialized && !corpse && damageDelta >= 0.5f)
            ReplicaDamageNumbers.Emit(p, damageDelta);
        if (!corpse) binding.HealthInitialized = true;
    }

    private static void ApplyBills(Binding binding, ReplicaPawnDetails row)
    {
        var p = binding.Pawn;
        var stack = p.health?.surgeryBills;
        if (stack == null) return;
        var next = new Dictionary<int, Bill_Medical>();
        binding.Suspended.Clear();
        foreach (var op in row.Operations)
        {
            var part = Part(p, op.PartIndex);
            if (op.PartIndex >= 0 && part == null) continue;
            if (!binding.Bills.TryGetValue(op.Id, out var b) || b.recipe.defName != op.Recipe || b.Part != part)
            {
                var recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(op.Recipe);
                if (recipe == null) continue;
                b = new Bill_Medical(recipe, null) { billStack = stack, Part = part };
            }
            b.suspended = binding.Suspended[op.Id] = op.Suspended;
            next[op.Id] = b;
        }
        binding.Bills.Clear();
        foreach (var pair in next) binding.Bills.Add(pair.Key, pair.Value);
        if (stack.Bills.SequenceEqual(next.Values)) return;
        stack.Bills.Clear();
        stack.Bills.AddRange(next.Values);
    }
}
