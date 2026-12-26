using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Control;

public static partial class RemoteControlHost
{
    [ThreadStatic] internal static Pawn? QueueGotoFor;

    private static bool TryAutoGoto(Map map, List<Pawn> pawns, RemoteCommandPacket cmd, List<FloatMenuOption> opts)
    {
        // A disabled interaction still identifies an object. Do not turn a
        // right-click on it into a move merely because walking is available.
        var cell = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
        bool ground = cell.InBounds(map) && cell.Standable(map) && !cell.GetThingList(map).Any(t =>
            t is Pawn or Building or Blueprint or Frame || t.def.category == ThingCategory.Item ||
            t is Plant plant && plant.def.plant?.IsTree == true);
        if (!RemoteGotoInput.ShouldMove(cmd.IntValue, pawns.Count, pawns.Any(p => p.Drafted),
                opts.Where(o => o != null).Select(o => (o.Disabled, o.isGoto, o.autoTakeable)), ground)) return false;

        OrderGoto(map, pawns, cmd);
        return true;
    }

    // Operate on the caller's verified subset, never the host's own selection
    // or its shared drag controller. All destinations are chosen on the host.
    private static void OrderGoto(Map map, List<Pawn> pawns, RemoteCommandPacket cmd)
    {
        if (string.IsNullOrEmpty(cmd.SenderPlayerId) || ReplicaClientManager.IsReplicaMap(map) ||
            cmd.PawnIds.Count is < 1 or > 200 ||
            (cmd.MayControlHostPawns && !string.Equals(ReplicaHostSampler.FriendlyStreamKey(map),
                cmd.SettlementKey, StringComparison.OrdinalIgnoreCase)))
        {
            SendReply(cmd, false, "当前无法在这张地图下达移动命令。");
            return;
        }
        if (!float.IsFinite(cmd.ClickX) || !float.IsFinite(cmd.ClickZ) ||
            cmd.ClickX < 0 || cmd.ClickX >= map.Size.x || cmd.ClickZ < 0 || cmd.ClickZ >= map.Size.z)
        {
            SendReply(cmd, false, "目标坐标超出地图范围。");
            return;
        }
        var clicked = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
        var root = CellFinder.StandableCellNear(clicked, map, 2.9f);
        if (!root.IsValid)
        {
            SendReply(cmd, false, "附近没有可站立的位置。");
            return;
        }
        var used = new HashSet<IntVec3>();
        var orders = new List<(Pawn Pawn, IntVec3 Cell)>();
        foreach (var pawn in pawns.OrderBy(p => cmd.PawnIds.IndexOf(p.thingIDNumber)))
        {
            if (!pawn.Spawned || pawn.Map != map || !pawn.Drafted || pawn.Downed || pawn.Dead ||
                !FloatMenuMakerMap.ShouldGenerateFloatMenuForPawn(pawn).Accepted ||
                !FloatMenuOptionProvider_DraftedMove.PawnCanGoto(pawn, root).Accepted) continue;
            bool Available(IntVec3 c) => !used.Contains(c) && (!ModsConfig.BiotechActive ||
                !pawn.IsColonyMech || MechanitorUtility.InMechanitorCommandRange(pawn, c));
            var dest = RCellFinder.BestOrderedGotoDestNear(root, pawn, Available);
            if (!dest.IsValid || !Available(dest) ||
                !FloatMenuOptionProvider_DraftedMove.PawnCanGoto(pawn, dest).Accepted) continue;
            used.Add(dest);
            orders.Add((pawn, dest));
        }
        if (orders.Count == 0)
        {
            SendReply(cmd, false, "没有能到达该位置的已征召角色。");
            return;
        }
        foreach (var (pawn, dest) in orders)
        {
            var previous = QueueGotoFor;
            try
            {
                QueueGotoFor = cmd.BoolFlag ? pawn : null;
                FloatMenuOptionProvider_DraftedMove.PawnGotoAction(clicked, pawn, dest);
            }
            finally { QueueGotoFor = previous; }
        }
        MarkCommanded(orders.Select(o => o.Pawn), cmd.SenderName);
        RimSphereRuntime.Transport.Send(new RemoteReplyPacket
        {
            RequestId = cmd.RequestId, SettlementKey = cmd.SettlementKey,
            TargetPlayerId = cmd.SenderPlayerId, Success = true,
            PackedGotoCells = orders.Select(o => RemoteCommandPacket.PackCell(o.Cell.x, o.Cell.z)).ToList()
        });
    }
}

public static partial class RemoteControlClient
{
    private static bool HandleGotoFeedback(RemoteReplyPacket reply)
    {
        if (!reply.Success || reply.PackedGotoCells.Count == 0) return false;
        PendingMenus.Remove(reply.RequestId);
        var map = Find.CurrentMap;
        if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(map) ||
            reply.SettlementKey != ReplicaClientManager.ActiveSettlementKey) return true;
        foreach (int packed in reply.PackedGotoCells)
        {
            RemoteCommandPacket.UnpackCell(packed, out int x, out int z);
            var dest = new IntVec3(x, 0, z);
            if (dest.InBounds(map) && !dest.Fogged(map))
                FleckMaker.Static(dest, map, FleckDefOf.FeedbackGoto);
        }
        return true;
    }
}
