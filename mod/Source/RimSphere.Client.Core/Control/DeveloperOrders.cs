using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Control;

// Never run a client's arbitrary debug callback. These orders carry only IDs,
// definition names and bounded parameters, and run in the owner's map scope.
internal static class DeveloperOrders
{
    private static readonly System.Reflection.MethodInfo Offset = AccessTools.Method(typeof(Need), "OffsetDebugPercent");

    internal static void Send(RemoteCommandPacket order)
    {
        var map = Find.CurrentMap;
        if (!RimSphereRuntime.Welcomed || !ReplicaClientManager.CurrentReplica(map) ||
            !UI.CoopAccess.IsManagingColony(ReplicaClientManager.ActiveSettlementKey) ||
            !ReplicaClientManager.CurrentPermissions.HasFlag(ColonyPermissionFlags.DeveloperTools) ||
            (RimSphereRuntime.ServerBlockDevMode && RimSphereRuntime.LocalRole < PlayerRole.Admin))
        {
            Reject(RimText.Get("请让房主在本次共管权限中勾选开发者工具和神之手。"));
            return;
        }
        order.RequestId = Guid.NewGuid().ToString("N")[..10];
        order.SettlementKey = ReplicaClientManager.ActiveSettlementKey;
        if (!order.ValidDeveloperAction() || !RimSphereRuntime.Transport.Send(order))
            Reject(RimText.Get("目标尚未同步或指令无法发送。"));
    }

    internal static void Reject(string reason) => Messages.Message(reason, MessageTypeDefOf.RejectInput, false);

    [HarmonyPatch(typeof(DebugThingPlaceHelper), nameof(DebugThingPlaceHelper.DebugSpawn))]
    private static class Place
    {
        private static bool Prefix(ThingDef __0, IntVec3 __1, int __2, bool __3, ThingStyleDef? __4,
            bool __5, WipeMode? __6)
        {
            if (!ReplicaClientManager.IsReplicaMap(Find.CurrentMap)) return true;
            if (__0 == null || !__1.InBounds(Find.CurrentMap) || __6.HasValue || !__5)
            {
                Reject(RimText.Get("此放置方式涉及覆盖或拆包，请让房主操作。"));
                return false;
            }
            Send(new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.DeveloperSpawn, DefName = __0.defName, StuffDefName = __4?.defName ?? "",
                IntValue = __2 <= 0 ? -1 : __2, BoolFlag = __3,
                PackedCells = [RemoteCommandPacket.PackCell(__1.x, __1.z)]
            });
            return false;
        }
    }

    [HarmonyPatch(typeof(Need), "OffsetDebugPercent")]
    private static class Adjust
    {
        private static bool Prefix(Need __instance, Pawn ___pawn, float __0)
        {
            if (___pawn?.Map == null || !ReplicaClientManager.IsReplicaMap(___pawn.Map)) return true;
            if (___pawn.Map != Find.CurrentMap || !ReplicaClientManager.TryGetRemoteId(___pawn, out int id))
                Reject(RimText.Get("小人尚未同步。"));
            else Send(new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.DeveloperNeed, ClickedThingIds = [id],
                DefName = __instance.def.defName, IntValue = Math.Sign(__0)
            });
            return false;
        }
    }

    internal static string? Execute(Map map, RemoteCommandPacket cmd, bool granted)
    {
        if (!granted || map.Disposed || Find.CurrentMap != map || ReplicaClientManager.IsReplicaMap(map) ||
            !cmd.ValidDeveloperAction()) return RimText.Get("需要房主明确授予本次共管开发者权限。");
        IntVec3 Cell(int packed)
        {
            RemoteCommandPacket.UnpackCell(packed, out int x, out int z);
            return new IntVec3(x, 0, z);
        }
        if (cmd.PackedCells.Any(p => !Cell(p).InBounds(map))) return RimText.Get("目标超出地图。");
        if (cmd.Kind == RemoteCommandKind.DeveloperBuild) return Build(map, cmd, cmd.PackedCells.Select(Cell));
        if (cmd.Kind == RemoteCommandKind.DeveloperSpawn)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(cmd.DefName);
            if (def == null || !DebugThingPlaceHelper.IsDebugSpawnable(def) ||
                (def.category != ThingCategory.Item && !def.Minifiable))
                return RimText.Get("此工具仅支持游戏可生成的物品及可打包建筑。");
            var style = cmd.StuffDefName.Length == 0 ? null : DefDatabase<ThingStyleDef>.GetNamedSilentFail(cmd.StuffDefName);
            if (cmd.StuffDefName.Length > 0 && (style == null ||
                (def.randomStyle?.Any(x => x.StyleDef == style) != true &&
                 !DefDatabase<StyleCategoryDef>.AllDefs.Any(cat => cat.GetStyleForThingDef(def) == style))))
                return RimText.Get("物品样式不匹配。");
            int count = cmd.IntValue == -1 ? def.stackLimit : cmd.IntValue;
            if (count < 1 || count > 10000) return RimText.Get("本次生成数量超出范围。");
            DebugThingPlaceHelper.DebugSpawn(def, Cell(cmd.PackedCells[0]), Math.Min(count, def.stackLimit), cmd.BoolFlag, style);
            return null;
        }
        int id = cmd.ClickedThingIds[0];
        var target = map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == id);
        if (target == null || !target.Spawned || target.Map != map ||
            (target is Pawn && RemoteControlHost.IsPawnLockedToHost(id))) return RimText.Get("目标不存在或已被房主锁定。");
        if (cmd.Kind == RemoteCommandKind.GodHandMove)
            return GodHandBridge.Move(map, target, cmd.DefName, Cell(cmd.PackedCells[0]));
        var need = (target as Pawn)?.needs?.AllNeeds.FirstOrDefault(n => n.def.defName == cmd.DefName);
        if (need == null) return RimText.Get("目标当前没有这项需求。");
        Offset.Invoke(need, [cmd.IntValue * .1f]);
        ReplicaHostSampler.NotifyNeedChanged(map, id, need);
        return null;
    }

    private static string? Build(Map map, RemoteCommandPacket cmd, IEnumerable<IntVec3> cells)
    {
        BuildableDef? def = DefDatabase<ThingDef>.GetNamedSilentFail(cmd.DefName)
            ?? (BuildableDef?)DefDatabase<TerrainDef>.GetNamedSilentFail(cmd.DefName);
        if (def == null || def.blueprintDef == null || def is ThingDef t && (!t.BuildableByPlayer || t.category != ThingCategory.Building))
            return RimText.Get("这个目标不能即时建造。");
        ThingDef? stuff = null;
        if (def.MadeFromStuff)
        {
            stuff = DefDatabase<ThingDef>.GetNamedSilentFail(cmd.StuffDefName);
            if (stuff?.stuffProps == null || !stuff.stuffProps.CanMake(def)) return RimText.Get("材料不适用于该建筑。");
        }
        var designator = new Designator_Build(def);
        AccessTools.Field(typeof(Designator_Build), "stuffDef").SetValue(designator, stuff);
        AccessTools.Field(typeof(Designator_Place), "placingRot").SetValue(designator, new Rot4(cmd.Rotation));
        bool before = DebugSettings.godMode;
        int placed = 0;
        try
        {
            DebugSettings.godMode = true;
            foreach (var cell in cells.Distinct())
            {
                if (!designator.CanDesignateCell(cell).Accepted) continue;
                designator.DesignateSingleCell(cell);
                placed++;
            }
        }
        finally { DebugSettings.godMode = before; }
        return placed == 0 ? RimText.Get("所选位置无法建造。") : null;
    }
}
