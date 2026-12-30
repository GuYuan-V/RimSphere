using HarmonyLib;
using RimWorld;
using Verse;

namespace RimSphere.Client.Compat;

// HAR looks for a surgery recipe to choose a forced hediff's part. The two
// Miho tinker childhoods grant a self-installed Biotech implant instead.
// Supply its normal installation site before HediffMaker and PostAdd run.
[HarmonyPatch(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.AddHediff),
    typeof(HediffDef), typeof(BodyPartRecord), typeof(DamageInfo?), typeof(DamageWorker.DamageResult))]
internal static class MihoTinkerImplants
{
    private static bool Prepare() => ModsConfig.BiotechActive &&
        ModsConfig.IsActive("miho.fortifiedoutremer") && ModsConfig.IsActive("erdelf.humanoidalienraces");

    private static void Prefix(Pawn ___pawn, HediffDef __0, ref BodyPartRecord? __1)
    {
        if (__1 != null || __0?.defName != "RemoteRepairerImplant" || __0.defaultInstallPart != null ||
            ___pawn?.def?.defName != "Alien_Miho" ||
            ___pawn.story?.Childhood?.defName is not ("Miho_Child_TinkerFox" or "Miho_Child_TinkerFoxTwo") ||
            !PawnGenerator.IsBeingGenerated(___pawn)) return;

        var install = DefDatabase<ThingDef>.GetNamedSilentFail("RemoteRepairer")?
            .GetCompProperties<CompProperties_UseEffectInstallImplant>();
        if (install?.hediffDef != __0 || install.bodyPart?.defName != "Brain") return;
        var part = ___pawn.RaceProps.body?.GetPartsWithDef(install.bodyPart).FirstOrDefault();
        if (part != null && ___pawn.health?.hediffSet?.PartIsMissing(part) == false) __1 = part;
    }
}
