using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private static ActiveTransporter animalPod = null!;
    private static Pawn podAnimal = null!;
    private static int heldAnimalChecked = -1;
    private const string PodAnimalName = "舱内乌鸦";

    private static void PrepareHeldAnimal(Map map)
    {
        podAnimal = PawnGenerator.GeneratePawn(new PawnGenerationRequest(DefDatabase<PawnKindDef>.GetNamed("Crow"),
            Faction.OfPlayer, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true,
            canGeneratePawnRelations: false, fixedBiologicalAge: 2f, fixedGender: Gender.Female));
        podAnimal.Name = new NameSingle(PodAnimalName);
        animalPod = (ActiveTransporter)ThingMaker.MakeThing(ThingDefOf.ActiveDropPod);
        animalPod.Contents = new ActiveTransporterInfo { openDelay = 60000, leaveSlag = false };
        if (!animalPod.Contents.innerContainer.TryAdd(podAnimal))
            throw new InvalidOperationException("failed to put animal in transporter");
        var cell = GenRadial.RadialCellsAround(opsColonist!.Position, 32, false).First(c => c.InBounds(map) &&
            c.Standable(map) && !c.Fogged(map) && c.GetFirstPawn(map) == null && c.GetEdifice(map) == null);
        GenSpawn.Spawn(animalPod, cell, map);
        if (podAnimal.Spawned || podAnimal.MapHeld != map || !map.mapPawns.ColonyAnimals.Contains(podAnimal) ||
            !AnimalRows(map, out _).Contains(podAnimal))
            throw new InvalidDataException("host Animals table did not list the held animal");
        File.WriteAllText(OpsFile("animal-pod"), podAnimal.thingIDNumber.ToString());
        Log($"ANIMAL_POD_HOST held id={podAnimal.thingIDNumber} age={podAnimal.ageTracker.AgeBiologicalYears}");
    }

    private static void ReleaseHeldAnimal(Map map)
    {
        AccessTools.Method(typeof(ActiveTransporter), "PodOpen").Invoke(animalPod, null);
        if (!podAnimal.Spawned || podAnimal.Map != map || map.mapPawns.ColonyAnimals.Count(p => p == podAnimal) != 1)
            throw new InvalidDataException("released animal did not land exactly once");
        Log($"ANIMAL_POD_HOST landed id={podAnimal.thingIDNumber}");
    }

    private static bool CheckHeldAnimal(Map map, int step)
    {
        int id = int.Parse(File.ReadAllText(OpsFile("animal-pod")));
        var visible = AccessTools.Method(WorkType("ReplicaHeldAnimals"), "Visible");
        ReplicaAnimalEntry[] Rows(Map m) => (ReplicaAnimalEntry[])visible.Invoke(null, [m])!;
        var rows = Rows(map);
        var actual = OpsResolve(id) as Pawn;
        if (Find.Maps.Any(other => other != map && Rows(other).Length != 0))
            throw new InvalidDataException("held animal leaked to another map");
        if (step == 0)
        {
            if (actual != null || map.mapPawns.AllPawns.Any(p => p.Name?.ToStringShort == PodAnimalName))
                throw new InvalidDataException("held animal created a controllable puppet");
            if (rows.Count(r => r.Id == id && r.Held && r.Kind == "Crow" && r.Name == PodAnimalName &&
                r.Gender == (byte)Gender.Female && r.AgeTicks / GenDate.TicksPerYear == 2) != 1) return false;
        }
        else if (rows.Any(r => r.Id == id) || actual == null || !actual.Spawned || actual.Map != map ||
                 map.mapPawns.ColonyAnimals.Count(p => p.Name?.ToStringShort == PodAnimalName) != 1)
            return false;
        if (heldAnimalChecked != step)
        {
            heldAnimalChecked = step;
            Log($"ANIMAL_POD_MATCH step={step} id={id} heldRows={rows.Count(r => r.Id == id)} spawned={actual?.Spawned == true}");
        }
        return true;
    }
}
