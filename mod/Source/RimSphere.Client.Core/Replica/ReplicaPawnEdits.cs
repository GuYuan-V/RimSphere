using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.AI;
using ActionKind = RimSphere.Protocol.ReplicaPawnAction;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    // An independent player can visit a replica while keeping a real home map
    // in this same game. Only intercept pawns that actually belong to a replica.
    private static bool Mirror(Pawn? p) => p?.Spawned == true && ReplicaClientManager.IsReplicaMap(p.Map);

    private static bool ViewingActiveReplica => !ReplicaClientManager.IsSilentInspecting &&
        active != null && active == Find.CurrentMap && ReplicaClientManager.CurrentReplica(active);

    // While switching colonies the old map and its delayed UI callbacks can
    // still be alive. Pawn IDs are scoped to the source colony.
    private static bool IsCurrentBinding(Binding binding) =>
        ViewingActiveReplica && Mirror(binding.Pawn) && binding.Pawn.Map == active &&
        ReplicaClientManager.TryGetPuppetState(binding.Pawn, out var puppet) && puppet.RemoteThingId == binding.Id;

    private static bool CanEditBoundPawn(Binding binding) => IsCurrentBinding(binding) &&
        ReplicaClientManager.CurrentPermissions.CanControlHostPawns() &&
        ReplicaClientManager.TryGetPuppetState(binding.Pawn, out var puppet) && !puppet.LockedToHost;

    private static bool Send(Pawn p, ReplicaPawnEdit edit)
    {
        if (!RimSphereRuntime.IsConnected || !Bindings.TryGetValue(p, out var binding) || !CanEditBoundPawn(binding))
        {
            Messages.Message(RimText.Get("人物未同步或没有操作权限。"), MessageTypeDefOf.RejectInput, false);
            return false;
        }
        return RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            RequestId = Guid.NewGuid().ToString("N")[..10],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey,
            Kind = RemoteCommandKind.EditPawn, PawnIds = new() { binding.Id }, PawnEdit = edit, Label = Role(p)
        });
    }

    // These controls write fields directly, including a delayed dropdown action.
    // Update the baseline in both directions so a received value is never echoed.
    public static void Tick()
    {
        if (!ViewingActiveReplica) return;
        foreach (var b in Bindings.Values)
        {
            Pawn p = b.Pawn;
            if (!IsCurrentBinding(b)) continue;
            if (b.Guest != null) PollCaptivity(p, b.Guest);
            if (b.Assignments != null && b.SettingsReady) PollAssignments(p, b.Assignments);
            if (b.SettingsReady && p.playerSettings is { } settings)
            {
                if (b.Animal != null) PollAnimalSettings(p, settings, b.Animal);
                if (settings.medCare != b.Care)
                {
                    if (Send(p, new() { Action = ActionKind.SetCare, Value = (byte)settings.medCare }))
                        b.Care = settings.medCare;
                    else settings.medCare = b.Care;
                }
                if (!p.IsPrisoner && settings.selfTend != b.SelfTend)
                {
                    if (Send(p, new() { Action = ActionKind.SetSelfTend, Value = settings.selfTend ? 1 : 0 }))
                        b.SelfTend = settings.selfTend;
                    else settings.selfTend = b.SelfTend;
                }
            }
            if (b.NameReady)
            {
                string currentName = EncodePawnName(p);
                if (currentName.Length > 0 && currentName != b.NameKey)
                {
                    int kind = p.Name is NameTriple ? 2 : 1;
                    if (Send(p, new() { Action = ActionKind.Rename, Value = kind, DefName = currentName }))
                        b.NameKey = currentName;
                    else ApplyEncodedPawnName(p, b.NameKey);
                }
            }
            foreach (var (id, bill) in b.Bills)
            {
                if (!b.Suspended.TryGetValue(id, out bool old) || bill.suspended == old) continue;
                if (Send(p, new() { Action = ActionKind.SuspendOperation, TargetId = id,
                    DefName = bill.recipe.defName, Value = bill.suspended ? 1 : 0 }))
                    b.Suspended[id] = bill.suspended;
                else bill.suspended = old;
            }
        }
    }

    private static void SendItem(Pawn pawn, Thing item, ActionKind action)
    {
        if (Bindings.TryGetValue(pawn, out var binding))
            foreach (var (id, t) in binding.Items)
                if (ReferenceEquals(t, item))
                {
                    var held = Held(pawn).FirstOrDefault(x => ReferenceEquals(x.Thing, item));
                    if (held.Thing == null) break;
                    Send(pawn, new() { Action = action, TargetId = id, DefName = item.def.defName, Value = (int)held.Slot });
                    return;
                }
        Messages.Message(RimText.Get("该物品已变更，请等待装备栏刷新。"), MessageTypeDefOf.RejectInput, false);
    }

    [HarmonyPatch(typeof(ITab_Pawn_Gear), "InterfaceDrop")]
    private static class Drop
    {
        public static bool Prefix(ITab_Pawn_Gear __instance, Thing __0)
        {
            if (!ReplicaClientManager.IsReplicaMap(Find.CurrentMap)) return true;
            var pawn = AccessTools.PropertyGetter(typeof(ITab_Pawn_Gear), "SelPawnForGear").Invoke(__instance, null) as Pawn;
            if (pawn == null || !Mirror(pawn)) return true;
            SendItem(pawn, __0, ActionKind.Drop);
            return false;
        }
    }

    [HarmonyPatch(typeof(FoodUtility), nameof(FoodUtility.IngestFromInventoryNow))]
    private static class Ingest
    {
        public static bool Prefix(Pawn __0, Thing __1)
        {
            if (!Mirror(__0)) return true;
            SendItem(__0, __1, ActionKind.Consume);
            return false;
        }
    }

    [HarmonyPatch(typeof(HealthCardUtility), nameof(HealthCardUtility.CreateSurgeryBill))]
    private static class AddSurgery
    {
        public static bool Prefix(Pawn __0, RecipeDef __1, BodyPartRecord? __2, List<Thing>? __3, ref Bill_Medical __result)
        {
            if (!Mirror(__0)) return true;
            // Some callers set properties on the returned bill. Keep the stub
            // detached so they cannot mutate the host-projected surgery queue.
            __result = new Bill_Medical { recipe = __1, billStack = __0.BillStack, Part = __2 };
            if (__3 is { Count: > 0 })
                Messages.Message(RimText.Get("需要指定特殊材料的手术请由房主安排。"), MessageTypeDefOf.RejectInput, false);
            else Send(__0, new() { Action = ActionKind.AddOperation, DefName = __1.defName,
                PartIndex = Index(__0, __2), Value = __0.BillStack.Count });
            return false;
        }
    }

    // Xenogerm.SetTargetPawn mutates the material, deletes an old bill and sends
    // a letter after confirmation. A def name does not identify the chosen genes.
    [HarmonyPatch(typeof(Xenogerm), nameof(Xenogerm.SetTargetPawn))]
    private static class UniqueImplant
    {
        public static bool Prefix(Pawn __0)
        {
            if (!Mirror(__0)) return true;
            Messages.Message(RimText.Get("请房主选择并安排具体的异种胚种植入。"), MessageTypeDefOf.RejectInput, false);
            return false;
        }
    }

    private static bool EditBill(BillStack stack, Bill bill, ActionKind action, int offset = 0)
    {
        if (stack.billGiver is not Pawn p || !Mirror(p) || bill is not Bill_Medical) return true;
        if (Bindings.TryGetValue(p, out var b))
            foreach (var (id, candidate) in b.Bills)
                if (ReferenceEquals(candidate, bill))
                {
                    Send(p, new() { Action = action, TargetId = id, DefName = bill.recipe.defName, Value = offset });
                    break;
                }
        return false;
    }

    [HarmonyPatch(typeof(BillStack), nameof(BillStack.Delete))]
    private static class DeleteSurgery
    {
        public static bool Prefix(BillStack __instance, Bill __0) => EditBill(__instance, __0, ActionKind.CancelOperation);
    }

    [HarmonyPatch(typeof(BillStack), nameof(BillStack.Reorder))]
    private static class MoveSurgery
    {
        public static bool Prefix(BillStack __instance, Bill __0, int __1) =>
            EditBill(__instance, __0, ActionKind.MoveOperation, __1);
    }

    // The relay checks permissions, then RemoteControlHost checks the current
    // settlement and owner/lock. Re-resolve every item and bill on the host.
    public static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (map.Disposed || ReplicaClientManager.IsReplicaMap(map) || cmd.PawnIds.Count != 1 || cmd.PawnEdit is not { } edit)
            return RimText.Get("无效的人物操作。");
        Pawn? p = PrisonerForEdit(map, cmd) ?? map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer)
            .FirstOrDefault(x => x.thingIDNumber == cmd.PawnIds[0] && x.Spawned && !x.Dead && !x.IsPrisoner);
        if (p == null || p.Map != map) return RimText.Get("该人物已离开殖民地。");
        if (!string.IsNullOrEmpty(cmd.Label) && cmd.Label != Role(p)) return RimText.Get("该人物身份已改变。");
        switch (edit.Action)
        {
            case ActionKind.TrainAnimal:
            case ActionKind.AnimalDesignation:
            case ActionKind.AnimalSetting:
                return EditAnimal(p, cmd, edit);
            case ActionKind.AssignPolicy:
            case ActionKind.HostilityResponse:
            case ActionKind.InventoryStock:
                return AssignPolicy(p, edit);
            case ActionKind.PrisonerMode:
            case ActionKind.PrisonerOption:
            case ActionKind.SlaveMode:
            case ActionKind.ConversionTarget:
                return SetInteraction(p, edit);
            case ActionKind.SetCare:
                if (p.playerSettings == null || edit.Value is < 0 or > 4 || !p.RaceProps.IsFlesh)
                    return RimText.Get("无法设置医疗等级。");
                p.playerSettings.medCare = (MedicalCareCategory)edit.Value;
                return null;
            case ActionKind.SetSelfTend:
                if (p.playerSettings == null || !p.RaceProps.Humanlike || edit.Value is < 0 or > 1 ||
                    (edit.Value == 1 && p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor)))
                    return RimText.Get("该人物无法自我治疗。");
                p.playerSettings.selfTend = edit.Value == 1;
                return null;
            case ActionKind.Drop:
            case ActionKind.Consume:
                return ExecuteHeld(p, edit);
            case ActionKind.AddOperation:
                return Schedule(p, edit);
            case ActionKind.Rename:
                if (edit.Value is not (1 or 2) || string.IsNullOrEmpty(edit.DefName) || edit.DefName.Length > 200)
                    return RimText.Get("名称格式无效。");
                return ApplyEncodedPawnName(p, edit.DefName) ? null : RimText.Get("名称格式无效。");
        }
        var stack = p.health?.surgeryBills;
        var bill = stack?.Bills.OfType<Bill_Medical>()
            .FirstOrDefault(x => BillId(x) == edit.TargetId && x.recipe.defName == edit.DefName);
        if (stack == null || bill == null) return RimText.Get("该手术已改变或结束。");
        switch (edit.Action)
        {
            case ActionKind.CancelOperation:
                stack.Delete(bill);
                break;
            case ActionKind.SuspendOperation when edit.Value is 0 or 1:
                bill.suspended = edit.Value == 1;
                break;
            case ActionKind.MoveOperation when edit.Value is -1 or 1:
                if ((uint)(stack.IndexOf(bill) + edit.Value) >= (uint)stack.Count) return RimText.Get("手术顺序已变化。");
                stack.Reorder(bill, edit.Value);
                break;
            default: return RimText.Get("不支持的人物操作。");
        }
        return null;
    }

    private static string? ExecuteHeld(Pawn p, ReplicaPawnEdit edit)
    {
        if (!p.IsColonistPlayerControlled || p.Downed || p.InMentalState || p.CarriedBy != null)
            return RimText.Get("该人物目前无法操作装备。");
        var (thing, slot) = Held(p).FirstOrDefault(x =>
            x.Thing.thingIDNumber == edit.TargetId && x.Thing.def.defName == edit.DefName);
        if (thing == null || thing.Destroyed || (int)slot != edit.Value) return RimText.Get("该物品已不在原处。");
        if (edit.Action == ActionKind.Consume)
        {
            if (slot != ReplicaHeldSlot.Inventory || !FoodUtility.WillIngestFromInventoryNow(p, thing))
                return RimText.Get("当前无法食用或服用该物品。");
            FoodUtility.IngestFromInventoryNow(p, thing);
            return null;
        }
        if ((p.IsQuestLodger() && (slot == ReplicaHeldSlot.Inventory || !EquipmentUtility.QuestLodgerCanUnequip(thing, p))) ||
            (slot != ReplicaHeldSlot.Inventory && p.kindDef.destroyGearOnDrop) || thing.def.destroyOnDrop ||
            (thing is Apparel a && p.apparel?.IsLocked(a) == true))
            return RimText.Get("该物品被锁定或无法丢弃。");
        if (slot == ReplicaHeldSlot.Inventory)
            return p.inventory.innerContainer.TryDrop(thing, p.Position, p.Map, ThingPlaceMode.Near, out _) ?
                null : RimText.Get("附近没有可放置物品的位置。");
        var job = slot == ReplicaHeldSlot.Apparel ? JobDefOf.RemoveApparel : JobDefOf.DropEquipment;
        return p.jobs.TryTakeOrderedJob(JobMaker.MakeJob(job, thing), JobTag.Misc) ? null : RimText.Get("房主无法安排卸下装备。");
    }

    private static string? Schedule(Pawn p, ReplicaPawnEdit edit)
    {
        var stack = p.health?.surgeryBills;
        if (p.health == null || stack == null || stack.Count != edit.Value || stack.Count >= BillStack.MaxCount)
            return RimText.Get("手术列表已变化或已满，请刷新后再试。");
        var recipe = p.def.AllRecipes.FirstOrDefault(x => x.defName == edit.DefName);
        var part = Part(p, edit.PartIndex);
        if (recipe == null || !recipe.AvailableNow || !recipe.Worker.AvailableReport(p).Accepted ||
            recipe.Worker is Recipe_ImplantXenogerm || recipe.targetsBodyPart != (part != null) ||
            (part == null && edit.PartIndex != -1) ||
            (part != null && (!recipe.Worker.GetPartsToApplyOn(p, recipe).Contains(part) || !recipe.AvailableOnNow(p, part))) ||
            (part == null && recipe.addsHediff != null && p.health.hediffSet.HasHediff(recipe.addsHediff)))
            return RimText.Get("房主当前无法为该部位安排这项手术。");
        if (recipe.PotentiallyMissingIngredients(null, p.Map).Any()) return RimText.Get("房主缺少该手术所需材料。");
        HealthCardUtility.CreateSurgeryBill(p, recipe, part, sendMessages: false);
        return null;
    }

    private static string SanitizeNamePart(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string clean = text.Replace("\r", "").Replace("\n", "").Trim();
        return clean.Length <= 32 ? clean : clean[..32];
    }

    internal static string EncodePawnName(Pawn p)
    {
        if (p.Name is NameTriple nt)
            return $"2\n{SanitizeNamePart(nt.First)}\n{SanitizeNamePart(nt.Nick)}\n{SanitizeNamePart(nt.Last)}\n{SanitizeNamePart(p.story?.title)}";
        if (p.Name is NameSingle ns)
            return $"1\n{SanitizeNamePart(ns.Name)}\n{(ns.Numerical ? "1" : "0")}";
        return "";
    }

    internal static bool ApplyEncodedPawnName(Pawn p, string encoded)
    {
        if (string.IsNullOrEmpty(encoded) || encoded.Length > 200) return false;
        string[] parts = encoded.Split('\n');
        Name? next = null;
        string? title = null;
        if (parts[0] == "1" && parts.Length >= 2)
        {
            string s = SanitizeNamePart(parts[1]);
            bool numerical = parts.Length > 2 && parts[2] == "1";
            if (s.Length == 0) return false;
            next = new NameSingle(s, numerical);
        }
        else if (parts[0] == "2" && parts.Length >= 4)
        {
            string first = SanitizeNamePart(parts[1]);
            string nick = SanitizeNamePart(parts[2]);
            string last = SanitizeNamePart(parts[3]);
            if (first.Length == 0 && nick.Length == 0 && last.Length == 0) return false;
            next = new NameTriple(first, nick, last);
            if (parts.Length > 4) title = SanitizeNamePart(parts[4]);
        }
        if (next == null || !next.IsValid) return false;
        p.Name = next;
        if (p.story != null && title != null)
            p.story.title = title.Length > 0 ? title : null;
        if (p.DevelopmentalStage.Baby()) p.babyNamingDeadline = -1;
        try
        {
            PortraitsCache.SetDirty(p);
            if (Find.UIRoot is UIRoot_Play play) play.mapUI?.colonistBar?.MarkColonistsDirty();
        }
        catch { }
        return true;
    }
}
