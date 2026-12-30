using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private delegate bool AnimalIdentity(Pawn pawn, ref BinaryPackReader reader);
    private delegate void AnimalProfile(ref BinaryPackReader reader);

    private static void SingleAnimals(Map map, Pawn trainer)
    {
        var animals = new List<Pawn>();
        Pawn Spawn(string kind, Faction? faction)
        {
            var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(DefDatabase<PawnKindDef>.GetNamed(kind),
                faction, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false,
                fixedBiologicalAge: 5f));
            GenSpawn.Spawn(p, SingleCell(map), map);
            animals.Add(p);
            return p;
        }
        bool Has(Pawn animal, DesignationDef def) => map.designationManager.DesignationOn(animal, def) != null;
        bool Wildlife(Pawn p, DesignationDef def, bool on)
        {
            var cmd = new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.DesignateOrder, Label = "Wildlife", ClickedThingIds = [p.thingIDNumber],
                DefName = def.defName, BoolFlag = on
            };
            var reader = new BinaryPackReader(PacketRegistry.SerializePayload(cmd));
            var decoded = RemoteCommandPacket.Read(ref reader);
            var host = AccessTools.TypeByName("RimSphere.Client.Control.WildlifeOrders");
            return reader.Remaining == 0 && (int)AccessTools.Method(host, "Execute").Invoke(null, [map, decoded])! == 1;
        }
        try
        {
            var wild = Spawn("Muffalo", null);
            var hunt = DesignationDefOf.Hunt;
            var tame = DesignationDefOf.Tame;
            SingleAssert("ANIMAL_HUNT", Wildlife(wild, hunt, true) && Has(wild, hunt));
            SingleAssert("ANIMAL_TAME_REPLACES_HUNT", Wildlife(wild, tame, true) && !Has(wild, hunt) && Has(wild, tame));
            SingleAssert("ANIMAL_TAME_CANCEL", Wildlife(wild, tame, false) && !Has(wild, tame));
            var slaughter = DesignationDefOf.Slaughter;
            var release = DesignationDefOf.ReleaseAnimalToWild;
            bool Order(Pawn p, DesignationDef def, bool on) => PawnOrder(map, p, new()
            {
                Action = ReplicaPawnAction.AnimalDesignation, Value = on ? 1 : 0, DefName = def.defName
            });
            SingleAssert("ANIMAL_NO_WILD_SLAUGHTER", !Order(wild, slaughter, true) && !Has(wild, slaughter));
            wild.SetFaction(Faction.OfPlayer);
            SingleAssert("ANIMAL_STALE_TAME", !Wildlife(wild, tame, true) && !Has(wild, tame));
            SingleAssert("ANIMAL_SLAUGHTER", Order(wild, slaughter, true) && Order(wild, slaughter, true) &&
                map.designationManager.SpawnedDesignationsOfDef(slaughter).Count(d => d.target.Thing == wild) == 1);
            SingleAssert("ANIMAL_RELEASE", Order(wild, release, true) && Has(wild, release) && !Has(wild, slaughter));
            SingleAssert("ANIMAL_SLAUGHTER_REPLACES_RELEASE", Order(wild, slaughter, true) && Has(wild, slaughter) && !Has(wild, release));
            RemoteControlHost.TogglePawnHostLock(wild);
            try
            {
                var cancel = new RemoteCommandPacket { DefName = "Cancel", SenderPlayerId = "probe", MayControlHostPawns = true };
                SingleAssert("ANIMAL_LOCKED_CANCEL", !Order(wild, slaughter, false) &&
                    !(bool)AccessTools.Method(typeof(RemoteControlHost), "ApplyWorkOrder").Invoke(null,
                        [map, wild.Position, cancel, new Designator_Cancel()])! && Has(wild, slaughter));
            }
            finally { RemoteControlHost.TogglePawnHostLock(wild); }
            SingleAssert("ANIMAL_SLAUGHTER_CANCEL", Order(wild, slaughter, false) && !Has(wild, slaughter));
            SingleAssert("ANIMAL_NO_OTHER_ORDERS", !Order(wild, hunt, true) && !Order(trainer, slaughter, true));

            var dog = Spawn("Husky", Faction.OfPlayer);
            var copy = Spawn("Husky", Faction.OfPlayer);
            var obedience = DefDatabase<TrainableDef>.GetNamed("Obedience");
            var haul = DefDatabase<TrainableDef>.GetNamed("Haul");
            dog.training.SetWantedRecursive(obedience, false);
            copy.training.SetWantedRecursive(obedience, false);
            ReplicaPawnEdit Training(string name, int value) =>
                new() { Action = ReplicaPawnAction.TrainAnimal, DefName = name, Value = value };
            var sync = AccessTools.TypeByName("RimSphere.Client.Replica.ReplicaPawnSync");
            var unauthorized = new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.EditPawn, PawnIds = [dog.thingIDNumber], SenderPlayerId = "probe",
                MayControlHostPawns = false, PawnEdit = Training(haul.defName, 1)
            };
            SingleAssert("ANIMAL_DENIED_TRAINING", AccessTools.Method(sync, "Execute").Invoke(null, [map, unauthorized]) is string &&
                !PawnOrder(map, dog, Training("NoSuchTrainable", 1)) && !PawnOrder(map, dog, Training(haul.defName, 9)) &&
                !dog.training.GetWanted(haul));
            SingleAssert("ANIMAL_TRAINING_PREREQUISITES", PawnOrder(map, dog, Training(haul.defName, 1)) &&
                dog.training.GetWanted(haul) && dog.training.GetWanted(obedience));
            void CopyTraining()
            {
                var rows = new ReplicaPawns();
                var row = ManagementPawn(map, dog);
                rows.Rows.Add(row);
                var events = new List<MapDeltaEvent>();
                rows.AddProfileEvents(events);
                row.Profile = [];
                rows.AttachProfile(events.Single());
                var reader = new BinaryPackReader(row.Profile);
                var binding = AccessTools.Constructor(AccessTools.Inner(sync, "Binding"), [typeof(Pawn), typeof(int)])
                    .Invoke([copy, dog.thingIDNumber]);
                if (!AccessTools.Method(sync, "ApplyIdentity").CreateDelegate<AnimalIdentity>()(copy, ref reader))
                    throw new InvalidDataException("Missing animal identity");
                AccessTools.Method(sync, "ApplyProfile").CreateDelegate<AnimalProfile>(binding)(ref reader);
                if (reader.Remaining != 0) throw new InvalidDataException("Trailing animal profile data");
            }
            CopyTraining();
            SingleAssert("ANIMAL_PROFILE_TRAINING_ON", copy.training.GetWanted(haul) && copy.training.GetWanted(obedience));
            dog.training.Train(obedience, trainer, complete: true);
            SingleAssert("ANIMAL_TRAINING_CANCEL", PawnOrder(map, dog, Training(obedience.defName, 0)) &&
                !dog.training.GetWanted(haul) && !dog.training.GetWanted(obedience));
            CopyTraining();
            SingleAssert("ANIMAL_PROFILE_TRAINING_OFF", !copy.training.GetWanted(haul) &&
                !copy.training.GetWanted(obedience) && copy.training.HasLearned(obedience));
        }
        finally
        {
            foreach (var p in animals)
                if (p.Spawned) p.DeSpawn();
        }
    }
}
