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
        if (pawns.Count > 0 && pawns.All(p => Combat.WarClientManager.TryGetDeployedInvader(p, out _)) &&
            cmd.ClickedThingIds.Count == 0 && ground &&
            pawns.Any(p => Combat.WarClientManager.TryGetInvader(p.thingIDNumber, out var inv) && inv.Drafted))
        {
            OrderGoto(map, pawns, cmd);
            return true;
        }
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
            SendReply(cmd, false, RimText.Get("当前无法在这张地图下达移动命令。"));
            return;
        }
        if (!float.IsFinite(cmd.ClickX) || !float.IsFinite(cmd.ClickZ) ||
            cmd.ClickX < 0 || cmd.ClickX >= map.Size.x || cmd.ClickZ < 0 || cmd.ClickZ >= map.Size.z)
        {
            SendReply(cmd, false, RimText.Get("目标坐标超出地图范围。"));
            return;
        }
        var clicked = new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ);
        var root = CellFinder.StandableCellNear(clicked, map, 2.9f);
        if (!root.IsValid)
        {
            SendReply(cmd, false, RimText.Get("附近没有可站立的位置。"));
            return;
        }
        var used = new HashSet<IntVec3>();
        var orders = new List<(Pawn Pawn, IntVec3 Cell)>();
        foreach (var pawn in pawns.OrderBy(p => cmd.PawnIds.IndexOf(p.thingIDNumber)))
        {
            bool isInvader = Combat.WarClientManager.TryGetDeployedInvader(pawn, out _);
            if (!pawn.Spawned || pawn.Map != map || pawn.Downed || pawn.Dead ||
                pawn.IsPrisoner || pawn.InMentalState || pawn.jobs == null) continue;
            if (isInvader)
            {
                if (!Combat.WarClientManager.CanCommandInvader(pawn) ||
                    !pawn.CanReach(root, Verse.AI.PathEndMode.OnCell, Danger.Deadly)) continue;
                bool InvaderCellAvailable(IntVec3 c) =>
                    c.InBounds(map) && !used.Contains(c) && c.Standable(map) &&
                    pawn.CanReach(c, Verse.AI.PathEndMode.OnCell, Danger.Deadly);
                var invDest = RCellFinder.BestOrderedGotoDestNear(root, pawn, InvaderCellAvailable);
                if (!invDest.IsValid || !InvaderCellAvailable(invDest))
                {
                    invDest = IntVec3.Invalid;
                    foreach (var nearby in GenRadial.RadialCellsAround(root, 4f, true))
                    {
                        if (!InvaderCellAvailable(nearby)) continue;
                        invDest = nearby;
                        break;
                    }
                    if (!invDest.IsValid) continue;
                }
                var job = JobMaker.MakeJob(JobDefOf.Goto, invDest);
                job.playerForced = true;
                job.locomotionUrgency = Verse.AI.LocomotionUrgency.Sprint;
                if (!pawn.jobs.TryTakeOrderedJob(job, Verse.AI.JobTag.DraftedOrder, requestQueueing: cmd.BoolFlag))
                    continue;
                used.Add(invDest);
                orders.Add((pawn, invDest));
                continue;
            }
            if (!pawn.Drafted ||
                !FloatMenuMakerMap.ShouldGenerateFloatMenuForPawn(pawn).Accepted ||
                !FloatMenuOptionProvider_DraftedMove.PawnCanGoto(pawn, root).Accepted) continue;
            bool Available(IntVec3 c) => c.InBounds(map) && c.Standable(map) && !used.Contains(c) && (!ModsConfig.BiotechActive ||
                !pawn.IsColonyMech || MechanitorUtility.InMechanitorCommandRange(pawn, c));
            var dest = RCellFinder.BestOrderedGotoDestNear(root, pawn, Available);
            if (!dest.IsValid || !Available(dest) ||
                !FloatMenuOptionProvider_DraftedMove.PawnCanGoto(pawn, dest).Accepted) continue;
            var previous = QueueGotoFor;
            try
            {
                QueueGotoFor = cmd.BoolFlag ? pawn : null;
                FloatMenuOptionProvider_DraftedMove.PawnGotoAction(clicked, pawn, dest);
            }
            finally { QueueGotoFor = previous; }
            // PawnGotoAction is void. Only acknowledge an actual destination,
            // including vanilla's "already there" and Shift-queued cases.
            bool MovingTo(Verse.AI.Job? j) => j?.def == JobDefOf.Goto && j.targetA.Cell == dest;
            if (pawn.Position != dest && !MovingTo(pawn.CurJob) &&
                !pawn.jobs.jobQueue.Any(q => MovingTo(q.job))) continue;
            used.Add(dest);
            orders.Add((pawn, dest));
        }
        if (orders.Count == 0)
        {
            SendReply(cmd, false, RimText.Get("没有角色接受该移动命令，请检查控制权限和目标位置。"));
            return;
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
