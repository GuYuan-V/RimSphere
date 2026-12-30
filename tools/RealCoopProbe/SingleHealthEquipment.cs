using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    // Called after the visitor was stripped and healed. Use the same pawn pair
    // throughout, so an initially correct snapshot cannot hide a stale binding.
    private static void SingleHealthEquipment(Pawn host, Pawn copy, Action<bool> sync)
    {
        SingleStep("MIRROR_GEAR_CHANGES", () =>
        {
            var rifle = ThingDef.Named("Gun_AssaultRifle");
            var first = (ThingWithComps)ThingMaker.MakeThing(rifle);
            var trousers = (Apparel)ThingMaker.MakeThing(ThingDef.Named("Apparel_Pants"), ThingDefOf.Cloth);
            var food = ThingMaker.MakeThing(ThingDef.Named("MealSurvivalPack"));
            try
            {
                first.TryGetComp<CompQuality>().SetQuality(QualityCategory.Poor, null);
                host.equipment.AddEquipment(first);
                var code = first.TryGetComp<CompBiocodable>();
                code.CodeFor(host);
                host.apparel.Wear(trousers);
                host.apparel.Lock(trousers);
                food.stackCount = 3;
                if (!host.inventory.innerContainer.TryAdd(food)) throw new InvalidOperationException("No meal stack.");
                sync(false);
                var remoteGun = copy.equipment.Primary;
                var remotePants = copy.apparel.WornApparel.Single();
                var remoteFood = copy.inventory.innerContainer.Single();
                SingleAssert("MIRROR_CODED_OWNER", code.CodedPawn == host && remoteGun?.def == rifle &&
                    remoteGun.TryGetComp<CompBiocodable>()?.CodedPawn == copy);
                SingleAssert("MIRROR_LOCKED_PANTS", remotePants.def == trousers.def && copy.apparel.IsLocked(remotePants));

                // A profile-only change must pass the delta filter independently.
                code.UnCode();
                sync(false);
                SingleAssert("MIRROR_UNCODE_SAME_GUN", copy.equipment.Primary == remoteGun &&
                    remoteGun?.TryGetComp<CompBiocodable>() is { Biocoded: false, CodedPawn: null });

                first.HitPoints -= 9;
                trousers.HitPoints -= 3;
                host.apparel.Unlock(trousers);
                food.stackCount = 1;
                sync(false);
                SingleAssert("MIRROR_GEAR_WEAR", copy.equipment.Primary == remoteGun &&
                    remoteGun?.HitPoints == first.HitPoints && copy.apparel.WornApparel.Single() == remotePants &&
                    remotePants.HitPoints == trousers.HitPoints && !copy.apparel.IsLocked(remotePants));
                SingleAssert("MIRROR_FOOD_DECREMENT", copy.inventory.innerContainer.Single() == remoteFood &&
                    remoteFood.def == food.def && remoteFood.stackCount == 1);

                // No intermediate empty row. A same-type replacement has a new
                // remote ID and must not inherit the previous gun's properties.
                host.equipment.DestroyAllEquipment();
                var second = (ThingWithComps)ThingMaker.MakeThing(rifle);
                second.TryGetComp<CompQuality>().SetQuality(QualityCategory.Good, null);
                host.equipment.AddEquipment(second);
                sync(false);
                var next = copy.equipment.Primary;
                SingleAssert("MIRROR_SAME_DEF_SWAP", next != remoteGun && next?.def == rifle &&
                    next.HitPoints == second.HitPoints && next.TryGetComp<CompQuality>().Quality == QualityCategory.Good &&
                    copy.equipment.AllEquipmentListForReading.Count == 1 && remoteGun?.holdingOwner == null);
            }
            finally
            {
                host.equipment.DestroyAllEquipment();
                host.apparel.DestroyAll();
                host.inventory.innerContainer.ClearAndDestroyContents();
                sync(false);
            }
        });

        SingleStep("MIRROR_BILATERAL", () =>
        {
            var parts = host.RaceProps.body.AllParts.Where(p => p.def.defName == "Shoulder").Take(2).ToArray();
            var loss = DefDatabase<HediffDef>.GetNamed("BloodLoss");
            Hediff Cut(int side, float depth)
            {
                var h = HediffMaker.MakeHediff(HediffDefOf.Cut, host, parts[side]);
                h.Severity = depth;
                h.ageTicks = 123 + side;
                h.sourceDef = ThingDef.Named("MeleeWeapon_Knife");
                h.sourceToolLabel = "probe-" + side;
                host.health.AddHediff(h);
                return h;
            }
            Hediff? Wound(int side) => copy.health.hediffSet.hediffs.SingleOrDefault(h =>
                h.def == HediffDefOf.Cut && h.Part == parts[side]);
            static bool Matches(Hediff? h, Hediff expected) => h != null &&
                h.Severity == expected.Severity && h.ageTicks == expected.ageTicks &&
                h.sourceDef == expected.sourceDef && h.sourceToolLabel == expected.sourceToolLabel;
            try
            {
                var a = Cut(0, 2f);
                var b = Cut(1, 4f);
                var blood = HediffMaker.MakeHediff(loss, host);
                blood.Severity = .28f;
                host.health.AddHediff(blood);
                sync(false);
                var left = Wound(0);
                var right = Wound(1);
                SingleAssert("MIRROR_PAIRED_PARTS", Matches(left, a) && Matches(right, b));
                SingleAssert("MIRROR_BLOOD_LOSS", copy.health.hediffSet.GetFirstHediffOfDef(loss)?.Severity == blood.Severity &&
                    host.health.hediffSet.BleedRateTotal > 0 && copy.health.hediffSet.BleedRateTotal == host.health.hediffSet.BleedRateTotal);

                a.Tended(.85f, 1f);
                sync(false);
                var tend = a.TryGetComp<HediffComp_TendDuration>();
                var received = Wound(0)?.TryGetComp<HediffComp_TendDuration>();
                SingleAssert("MIRROR_TEND_ONE_SIDE", Wound(0) == left && Wound(1) == right &&
                    tend.tendTicksLeft > 0 && received?.tendTicksLeft == tend.tendTicksLeft &&
                    received.tendQuality == tend.tendQuality && right?.TryGetComp<HediffComp_TendDuration>()?.tendTicksLeft <= 0 &&
                    copy.health.hediffSet.BleedRateTotal == host.health.hediffSet.BleedRateTotal);

                host.health.RemoveHediff(a);
                blood.Severity = .15f;
                sync(false);
                SingleAssert("MIRROR_PARTIAL_RECOVERY", Wound(0) == null && Wound(1) == right && Matches(right, b) &&
                    copy.health.hediffSet.GetFirstHediffOfDef(loss)?.Severity == blood.Severity &&
                    copy.health.capacities.GetLevel(PawnCapacityDefOf.Manipulation) ==
                        host.health.capacities.GetLevel(PawnCapacityDefOf.Manipulation));
            }
            finally
            {
                host.health.RemoveAllHediffs();
                sync(false);
            }
        });
    }
}
