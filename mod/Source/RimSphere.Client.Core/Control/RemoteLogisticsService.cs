using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Control;

/// <summary>
/// Advanced Co-op Remote Logistics: lets authorized co-op members query and edit
/// host colony Work Priority Matrices, Workbench Bills (all Mods), and Storage Priorities.
/// </summary>
public static class RemoteLogisticsService
{
    public static RemoteLogisticsSnapshotPacket? LatestWorkSnapshot { get; private set; }

    public static void RequestWorkMatrix(string settlementKey)
    {
        if (!RimSphereRuntime.IsConnected || string.IsNullOrEmpty(settlementKey)) return;
        RimSphereRuntime.Transport.Send(new RemoteLogisticsQueryPacket
        {
            RequestId = Guid.NewGuid().ToString("N")[..10],
            SettlementKey = settlementKey,
            Kind = LogisticsKind.WorkPriorities
        });
    }

    public static void SendWorkPriorityChange(string settlementKey, int remotePawnId, string workTypeDefName, int newPriority)
    {
        if (!RimSphereRuntime.IsConnected) return;
        RimSphereRuntime.Transport.Send(new RemoteLogisticsMutatePacket
        {
            SettlementKey = settlementKey,
            Kind = LogisticsKind.WorkPriorities,
            PawnId = remotePawnId,
            Action = "SetWork",
            DefName = workTypeDefName,
            IntValue = Math.Clamp(newPriority, 0, 4)
        });
    }

    // Collect logistics data for the requested colony.
    public static void OnHostQuery(RemoteLogisticsQueryPacket query)
    {
        Map? map = ReplicaHostSampler.ResolveHostedMap(query.SettlementKey);
        if (map == null || map.Disposed) return;

        var snap = new RemoteLogisticsSnapshotPacket
        {
            RequestId = query.RequestId,
            SettlementKey = query.SettlementKey,
            TargetPlayerId = query.SenderPlayerId,
            Kind = query.Kind,
            TargetThingId = query.TargetThingId
        };

        if (query.Kind == LogisticsKind.WorkPriorities)
        {
            var workTypes = DefDatabase<WorkTypeDef>.AllDefsListForReading
                .Where(w => w.visible)
                .OrderByDescending(w => w.naturalPriority)
                .ToList();

            foreach (var wt in workTypes)
            {
                snap.WorkTypeDefs.Add(wt.defName);
                snap.WorkTypeLabels.Add(wt.pawnLabel ?? wt.labelShort ?? wt.defName);
            }

            foreach (Pawn p in map.mapPawns.FreeColonistsSpawned)
            {
                if (p.workSettings?.EverWork != true) continue;
                var row = new RemoteWorkRowDto
                {
                    PawnId = p.thingIDNumber,
                    PawnName = p.LabelShortCap ?? "Colonist"
                };
                foreach (var wt in workTypes)
                {
                    row.Priorities.Add(p.WorkTypeIsDisabled(wt) ? (byte)255 : (byte)p.workSettings.GetPriority(wt));
                }
                snap.WorkRows.Add(row);
            }
        }
        else if (query.Kind == LogisticsKind.WorkbenchBills)
        {
            if (map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == query.TargetThingId) is IBillGiver giver && giver.BillStack != null)
            {
                for (int i = 0; i < giver.BillStack.Count; i++)
                {
                    Bill b = giver.BillStack[i];
                    int repeat = b is Bill_Production bp ? bp.repeatCount : 1;
                    snap.Bills.Add(new RemoteBillDto
                    {
                        BillIndex = i,
                        RecipeDefName = b.recipe?.defName ?? string.Empty,
                        Label = b.LabelCap,
                        Suspended = b.suspended,
                        RepeatCount = repeat
                    });
                }
            }
        }
        else if (query.Kind == LogisticsKind.StoragePriority)
        {
            if (map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == query.TargetThingId) is IStoreSettingsParent store)
                snap.StoragePriority = (int)store.GetStoreSettings().Priority;
        }

        RimSphereRuntime.Transport.Send(snap);
    }

    public static void OnHostMutate(RemoteLogisticsMutatePacket mut)
    {
        Map? map = ReplicaHostSampler.ResolveHostedMap(mut.SettlementKey);
        if (map == null || map.Disposed) return;

        try
        {
            if (mut.Kind == LogisticsKind.WorkPriorities && mut.Action == "SetWork")
            {
                WorkTypeDef? wt = DefDatabase<WorkTypeDef>.GetNamedSilentFail(mut.DefName);
                Pawn? pawn = map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.thingIDNumber == mut.PawnId);
                if (wt != null && pawn?.workSettings?.EverWork == true && !pawn.WorkTypeIsDisabled(wt)
                    && !RemoteControlHost.IsPawnLockedToHost(mut.PawnId))
                {
                    Current.Game.playSettings.useWorkPriorities = true;
                    Replica.ReplicaWorkScheduleSync.SetHostPrioritySafe(pawn, wt, mut.IntValue);
                }
            }
            else if (mut.Kind == LogisticsKind.WorkbenchBills &&
                     map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == mut.TargetThingId) is IBillGiver giver &&
                     giver.BillStack != null)
            {
                switch (mut.Action)
                {
                    case "ToggleSuspend" when mut.IntValue >= 0 && mut.IntValue < giver.BillStack.Count:
                        giver.BillStack[mut.IntValue].suspended = !giver.BillStack[mut.IntValue].suspended;
                        break;
                    case "DeleteBill" when mut.IntValue >= 0 && mut.IntValue < giver.BillStack.Count:
                        giver.BillStack.Delete(giver.BillStack[mut.IntValue]);
                        break;
                    case "AddBill":
                        RecipeDef? recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(mut.DefName);
                        if (recipe != null)
                            giver.BillStack.AddBill(recipe.MakeNewBill());
                        break;
                }
            }
            else if (mut.Kind == LogisticsKind.StoragePriority &&
                     map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == mut.TargetThingId) is IStoreSettingsParent store)
            {
                store.GetStoreSettings().Priority = (StoragePriority)Math.Clamp(mut.IntValue, 0, 5);
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimSphere.Logistics] Mutate {mut.Kind}/{mut.Action} warning: {ex.Message}");
        }
    }

    public static void OnClientSnapshot(RemoteLogisticsSnapshotPacket snap)
    {
        if (snap.Kind == LogisticsKind.WorkPriorities)
            LatestWorkSnapshot = snap;
    }
}
