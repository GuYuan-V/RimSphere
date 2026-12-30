using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    [ThreadStatic] private static BackstoryDef? mihoProbeChildhood;

    // The test supplies only the childhood. HAR must add the actual implant
    // via its normal PawnGenerator.GenerateInitialHediffs postfix.
    private static void SetMihoProbeChildhood(Pawn __0)
    {
        if (mihoProbeChildhood != null && __0.def.defName == "Alien_Miho" &&
            __0.kindDef.defName == "Miho_PlayerColonistNonMagic" && !__0.Spawned)
            __0.story.Childhood = mihoProbeChildhood;
    }

    private static void CheckMihoImplants()
    {
        if (!checkSingle || !Environment.GetCommandLineArgs().Contains("-quicktest") ||
            !ModsConfig.BiotechActive || !ModsConfig.IsActive("miho.fortifiedoutremer") ||
            !ModsConfig.IsActive("erdelf.humanoidalienraces")) return;

        SingleStep("MIHO_IMPLANTS", () =>
        {
            var kind = DefDatabase<PawnKindDef>.GetNamed("Miho_PlayerColonistNonMagic");
            var implant = DefDatabase<HediffDef>.GetNamed("RemoteRepairerImplant");
            var install = DefDatabase<ThingDef>.GetNamed("RemoteRepairer")
                .GetCompProperties<CompProperties_UseEffectInstallImplant>();
            SingleAssert("MIHO_REMOTE_REPAIRER_DEF", install.hediffDef == implant && install.bodyPart?.defName == "Brain");
            var generator = AccessTools.Method(typeof(PawnGenerator), "GenerateInitialHediffs",
                [typeof(Pawn), typeof(PawnGenerationRequest)]);
            var prepare = AccessTools.Method(typeof(Trial), nameof(SetMihoProbeChildhood));
            var harmony = new Harmony("rimsphere.localprobe.miho");
            harmony.Patch(generator, prefix: new HarmonyMethod(prepare));
            try
            {
                Rand.PushState(60251);
                try
                {
                    foreach (var story in new[] { "Miho_Child_TinkerFox", "Miho_Child_TinkerFoxTwo", "Miho_Child_Fox" })
                    {
                        mihoProbeChildhood = DefDatabase<BackstoryDef>.GetNamed(story);
                        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, Faction.OfPlayer,
                            forceGenerateNewPawn: true, canGeneratePawnRelations: false, fixedBiologicalAge: 25f));
                        mihoProbeChildhood = null;
                        try
                        {
                            var found = pawn.health.hediffSet.hediffs.Where(h => h.def == implant).ToArray();
                            var expected = pawn.RaceProps.body.GetPartsWithDef(install.bodyPart).FirstOrDefault();
                            bool ok = story == "Miho_Child_Fox" ? found.Length == 0 :
                                found.Length == 1 && expected != null && found[0].Part == expected &&
                                !pawn.health.hediffSet.PartIsMissing(expected);
                            SingleAssert("MIHO_BRAIN_" + story, ok && pawn.def.defName == "Alien_Miho" &&
                                pawn.story.Childhood?.defName == story && !pawn.Spawned);
                        }
                        finally
                        {
                            if (!pawn.Destroyed && !pawn.Spawned && !Find.WorldPawns.Contains(pawn))
                                Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.Discard);
                        }
                    }
                }
                finally { Rand.PopState(); }
            }
            finally
            {
                mihoProbeChildhood = null;
                harmony.Unpatch(generator, prepare);
            }
        });
    }
}
