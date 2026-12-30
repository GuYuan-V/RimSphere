using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    private static Building_Door? testDoor;
    private static Pawn? testWild;
    private static int doorHuntStep;
    private static bool awaitingDoorHunt;
    private static readonly string[] DoorHuntActions =
        ["DOOR_ON", "DOOR_OFF", "HUNT_ON", "HUNT_OFF", "TAME_ON", "TAME_OFF"];

    private static void PrepareDoorHunt(Map map, Func<IntVec3> spot)
    {
        testDoor = (Building_Door)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Door"), ThingDefOf.WoodLog);
        testDoor.SetFactionDirect(Faction.OfPlayer);
        GenSpawn.Spawn(testDoor, spot(), map, Rot4.North);
        testWild = PawnGenerator.GeneratePawn(new PawnGenerationRequest(DefDatabase<PawnKindDef>.GetNamed("Muffalo"),
            null, PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false,
            fixedBiologicalAge: 5f));
        GenSpawn.Spawn(testWild, spot(), map);
        File.WriteAllLines(OpsFile("door-hunt-ids"), [testDoor.thingIDNumber.ToString(), testWild.thingIDNumber.ToString()]);
    }

    // File markers only coordinate the two probes. Each peer checks its own
    // actual building and both designations before moving to the next action.
    private static bool CheckDoorHunt(Map map)
    {
        if (doorHuntStep == DoorHuntActions.Length) return true;
        if (!owner && (testDoor == null || testWild == null))
        {
            var ids = File.ReadAllLines(OpsFile("door-hunt-ids"));
            testDoor = OpsResolve(int.Parse(ids[0])) as Building_Door;
            testWild = OpsResolve(int.Parse(ids[1])) as Pawn;
        }
        if (testDoor is not { Spawned: true } door || testWild is not { Spawned: true } wild ||
            door.Map != map || wild.Map != map || wild.Faction != null) return false;
        bool Matches(int step) => door.HoldOpen == (step == 0) &&
            (map.designationManager.DesignationOn(wild, DesignationDefOf.Hunt) != null) == (step == 2) &&
            (map.designationManager.DesignationOn(wild, DesignationDefOf.Tame) != null) == (step == 4);

        string action = DoorHuntActions[doorHuntStep];
        if (owner)
        {
            if (!OpsSeen("guest-" + action) || !Matches(doorHuntStep)) return false;
            OpsMark("host-" + action);
        }
        else if (!awaitingDoorHunt)
        {
            if (!Matches(doorHuntStep - 1)) return false;
            if (doorHuntStep < 2)
            {
                var control = door.GetGizmos().OfType<Command_Toggle>().Single(g => g.icon == TexCommand.HoldOpen);
                if (!control.Visible || control.Disabled) { Finish("door toggle unavailable"); return false; }
                control.toggleAction();
            }
            else
            {
                PawnColumnWorker_Designator column = doorHuntStep < 4 ? new PawnColumnWorker_Hunt() : new PawnColumnWorker_Tame();
                AccessTools.Method(typeof(PawnColumnWorker_Designator), "SetValue")
                    .Invoke(column, [wild, doorHuntStep % 2 == 0, null]);
            }
            if (!Matches(doorHuntStep - 1)) { Finish("local mutation " + action); return false; }
            awaitingDoorHunt = true;
            OpsMark("guest-" + action);
            return false;
        }
        else
        {
            if (!OpsSeen("host-" + action) || !Matches(doorHuntStep)) return false;
            Log("OPS_ROUNDTRIP_" + action);
            awaitingDoorHunt = false;
        }
        doorHuntStep++;
        return doorHuntStep == DoorHuntActions.Length;
    }

    private static IntVec3 WallProbeCell()
    {
        RemoteCommandPacket.UnpackCell(opsBpCellPacked, out int x, out int z);
        return new IntVec3(x, 0, z);
    }

    private static Blueprint_Build? WallBlueprintAt(Map map, IntVec3 cell) =>
        cell.GetThingList(map).OfType<Blueprint_Build>().SingleOrDefault(b =>
            b.def.entityDefToBuild?.defName == "Wall" && b.stuffToUse == ThingDefOf.WoodLog);

    private static bool ConstructionCleared(Map map, IntVec3 cell) =>
        !cell.GetThingList(map).Any(t => t is Blueprint_Build or Frame || t.def.defName == "Wall");

    private static void GuestPlaceWall(Map map)
    {
        var cell = WallProbeCell();
        var tool = new Designator_Build(DefDatabase<ThingDef>.GetNamed("Wall"));
        AccessTools.Field(typeof(Designator_Build), "stuffDef").SetValue(tool, ThingDefOf.WoodLog);
        bool god = DebugSettings.godMode;
        try
        {
            DebugSettings.godMode = false;
            tool.DesignateSingleCell(cell);
            if (!ConstructionCleared(map, cell)) Finish("blueprint created locally");
        }
        finally { DebugSettings.godMode = god; }
    }

    private static bool GuestCancelWall(Map map)
    {
        var bp = WallBlueprintAt(map, WallProbeCell());
        if (bp == null || !Viewer.TryGetRemoteId(bp, out int id)) return false;
        if (id != int.Parse(File.ReadAllText(OpsFile("bp-id")))) { Finish("wrong blueprint"); return false; }
        Log("OPS_BLUEPRINT_GUEST_VISIBLE");
        new Designator_Cancel().DesignateThing(bp);
        if (!bp.Spawned) { Finish("blueprint cancelled locally"); return false; }
        return true;
    }
}
