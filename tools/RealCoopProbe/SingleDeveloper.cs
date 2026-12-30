using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    // Exercise developer tools in an isolated save.
    private static void SingleDeveloper(Map map, Pawn colonist)
    {
        var type = typeof(RemoteControlHost).Assembly.GetType("RimSphere.Client.Control.DeveloperOrders", true)!;
        var execute = AccessTools.Method(type, "Execute");
        string? Apply(RemoteCommandPacket cmd, bool granted = true)
        {
            var r = new BinaryPackReader(PacketRegistry.SerializePayload(cmd));
            return (string?)execute.Invoke(null, [map, RemoteCommandPacket.Read(ref r), granted]);
        }
        var at = SingleCell(map, 3, requireWallSupport: true);
        int Cell(int offset) => RemoteCommandPacket.PackCell(at.x + offset, at.z);
        var spawn = new RemoteCommandPacket { Kind = RemoteCommandKind.DeveloperSpawn, DefName = "Steel",
            PackedCells = [Cell(0)], IntValue = 25, BoolFlag = true };
        SingleAssert("DEV_DENY", Apply(spawn, false) != null && !at.GetThingList(map).Any());
        SingleAssert("DEV_STACK", Apply(spawn) == null && at.GetThingList(map).Any(t => t.def == ThingDefOf.Steel && t.stackCount == 25));
        Thing steel = at.GetThingList(map).First(t => t.def == ThingDefOf.Steel);
        var need = colonist.needs.food;
        var orig = need.CurLevelPercentage;
        var cmd = new RemoteCommandPacket { Kind = RemoteCommandKind.DeveloperNeed, ClickedThingIds = [colonist.thingIDNumber],
            DefName = need.def.defName, IntValue = 1 };
        need.CurLevelPercentage = .5f;
        SingleAssert("DEV_NEED_PLUS", Apply(cmd) == null && Math.Abs(need.CurLevelPercentage - .6f) < .001f);
        cmd.IntValue = -1;
        SingleAssert("DEV_NEED_MINUS", Apply(cmd) == null && Math.Abs(need.CurLevelPercentage - .5f) < .001f);
        bool locked = RemoteControlHost.IsPawnLockedToHost(colonist.thingIDNumber);
        if (!locked) RemoteControlHost.TogglePawnHostLock(colonist);
        try { SingleAssert("DEV_PAWN_LOCK", Apply(cmd) != null && Math.Abs(need.CurLevelPercentage - .5f) < .001f); }
        finally { if (!locked) RemoteControlHost.TogglePawnHostLock(colonist); need.CurLevelPercentage = orig; }
        var instant = new RemoteCommandPacket { Kind = RemoteCommandKind.DeveloperBuild, DefName = "Wall",
            PackedCells = [Cell(2)], StuffDefName = ThingDefOf.WoodLog.defName };
        bool god = DebugSettings.godMode;
        string? build = Apply(instant);
        var wall = (at + IntVec3.East * 2).GetEdifice(map);
        if (build != null || wall == null) Log($"DEV_WALL_RESULT {build} terrain={(at + IntVec3.East * 2).GetTerrain(map).defName}");
        SingleAssert("DEV_INSTANT_WALL", build == null && wall?.def.defName == "Wall" && wall.Stuff == ThingDefOf.WoodLog);
        SingleAssert("DEV_SCOPE", god == DebugSettings.godMode);
        wall?.Destroy();
        bool installed = AccessTools.TypeByName("GodHandMod.GodHandInput") is { };
        var move = new RemoteCommandPacket { Kind = RemoteCommandKind.GodHandMove, ClickedThingIds = [steel.thingIDNumber],
            DefName = steel.def.defName, PackedCells = [Cell(1)] };
        SingleAssert("DEV_HAND_DENIED", Apply(move, false) != null && steel.Position == at);
        var speed = Find.TickManager.CurTimeSpeed;
        try
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            string? reason = Apply(move);
            if (reason != null) Log("HAND_RESULT " + reason);
            if (!installed) SingleAssert("DEV_HAND_ABSENT", reason != null && steel.Position == at);
            else
            {
                SingleAssert("DEV_HAND_ITEM", reason == null && steel.Position == at + IntVec3.East);
                move.ClickedThingIds = [colonist.thingIDNumber];
                move.DefName = colonist.def.defName;
                move.PackedCells = [Cell(2)];
                string? pawnResult = Apply(move);
                if (pawnResult != null) Log("HAND_PAWN_RESULT " + pawnResult);
                SingleAssert("DEV_HAND_PAWN", pawnResult == null && colonist.Position == at + IntVec3.East * 2);
                SingleAssert("DEV_HAND_INPUT_RELEASED",
                    AccessTools.Property(AccessTools.TypeByName("GodHandMod.GodHandInput"), "IsVirtual").GetValue(null) is false);
            }
        }
        finally { Find.TickManager.CurTimeSpeed = speed; if (steel.Spawned) steel.Destroy(); }
    }
}
