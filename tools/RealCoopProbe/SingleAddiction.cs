using RimSphere.Client.Transfer;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private static void SingleAddiction()
    {
        static Pawn Colonist() => PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist,
            Faction.OfPlayer, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, forceNoGear: true,
            canGeneratePawnRelations: false, fixedBiologicalAge: 29f));
        static int Errors() => Verse.Log.Messages.Where(m => m.type == LogMessageType.Error).Sum(m => m.repeats);
        static bool Equal(float a, float b) => Math.Abs(a - b) < 0.0001f;

        var first = Colonist();
        var second = Colonist();
        var alcohol = DefDatabase<HediffDef>.GetNamed("AlcoholAddiction");
        if (!first.health.hediffSet.HasHediff(alcohol))
            first.health.AddHediff(alcohol);
        first.needs.AddOrRemoveNeedsAsAppropriate();
        var addiction = (Hediff_Addiction)first.health.hediffSet.GetFirstHediffOfDef(alcohol);
        addiction.Need.CurLevelPercentage = 0.37f;
        first.needs.food.CurLevelPercentage = 0.21f;
        second.needs.food.CurLevelPercentage = 0.67f;
        float food = first.needs.food.CurLevel, otherFood = second.needs.food.CurLevel;
        float chemical = addiction.Need.CurLevel;

        void Check(string prefix, Func<List<Pawn>> unpack)
        {
            int before = Errors();
            var copies = unpack();
            // Scribe can log and recover from a failed need constructor. A non-null
            // pawn alone would miss the error and a silently reset food level.
            SingleAssert(prefix + "_CLEAN_LOAD", before == Errors() &&
                Scribe.mode == LoadSaveMode.Inactive && Current.ProgramState == ProgramState.Playing);
            if (copies.Count != 2 || copies.Any(p => p?.needs?.food == null))
            {
                SingleAssert(prefix + "_FOOD", false);
                return;
            }
            var clone = copies[0];
            var saved = clone.health.hediffSet.GetFirstHediffOfDef(alcohol) as Hediff_Addiction;
            SingleAssert(prefix + "_FOOD", clone.thingIDNumber != first.thingIDNumber &&
                clone.thingIDNumber != copies[1].thingIDNumber &&
                Equal(clone.needs.food.CurLevel, food) && Equal(copies[1].needs.food.CurLevel, otherFood));
            SingleAssert(prefix + "_CHEMICAL", saved?.pawn == clone && saved.Need != null &&
                saved.Need != addiction.Need && Equal(saved.Need.CurLevel, chemical));
            SingleAssert(prefix + "_NORMAL_STAT", Equal(clone.needs.food.MaxLevel,
                clone.GetStatValue(StatDefOf.MaxNutrition, true, 15)));
        }

        byte[] mirror = ScribeTransferPacker.PackReplicaPawns([first, second]);
        Check("ADDICTION_MIRROR", () => ScribeTransferPacker.UnpackReplicaPawns(mirror, Faction.OfPlayer));
        byte[] transfer = ScribeTransferPacker.PackPawns([first, second], out _, out _);
        Check("ADDICTION_TRANSFER", () => ScribeTransferPacker.UnpackPawns(transfer, Faction.OfPlayer));
    }
}
