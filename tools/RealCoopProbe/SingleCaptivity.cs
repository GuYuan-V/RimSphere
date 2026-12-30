using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using ActionKind = RimSphere.Protocol.ReplicaPawnAction;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    // Exercise prisoner and slave interactions on the test map.
    private static void SingleCaptivity(Pawn host, Pawn copy, Action<bool> sync)
    {
        Map map = host.Map;
        var registry = copy.Map.mapPawns;
        var execute = AccessTools.Method(WorkType("ReplicaPawnSync"), "Execute");
        bool Edit(ActionKind action, string name = "", int value = 0, bool permission = true, string role = "prisoner")
        {
            var cmd = new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.EditPawn, PawnIds = [host.thingIDNumber], MayControlHostPawns = permission,
                Label = role, PawnEdit = new() { Action = action, DefName = name, Value = value }
            };
            return execute.Invoke(null, [map, cmd]) == null;
        }
        bool Prisoner() => copy.IsPrisonerOfColony && registry.PrisonersOfColonySpawned.Count(p => p == copy) == 1 &&
            !registry.SlavesOfColonySpawned.Contains(copy);
        void Mode(PrisonerInteractionModeDef mode)
        {
            bool ok = Edit(ActionKind.PrisonerMode, mode.defName);
            sync(false);
            SingleAssert("PRISONER_MODE_" + mode.defName, ok && host.guest.ExclusiveInteractionMode == mode &&
                copy.guest.ExclusiveInteractionMode == mode);
        }

        host.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
        host.guest.Recruitable = true;
        host.guest.will = 3.75f;
        host.guest.resistance = 11.5f;
        host.playerSettings.medCare = MedicalCareCategory.NoMeds;
        sync(false);
        SingleAssert("PRISONER_CAPTURE", Prisoner() && copy.Faction != Faction.OfPlayer);
        SingleStep("MIRROR_EDIT_BINDINGS", () => CheckPawnBinding(copy));
        SingleStep("PRISONER_FOOD_FALLBACK", () => CheckUnmatchedFood(host, copy, sync));
        SingleAssert("PRISONER_RESISTANCE", copy.guest.will == 3.75f && copy.guest.resistance == 11.5f && copy.guest.Recruitable);
        SingleAssert("PRISONER_CARE_INITIAL", copy.playerSettings?.medCare == MedicalCareCategory.NoMeds);
        SingleAssert("PRISONER_DENY_UNAUTHORIZED", !Edit(ActionKind.SetCare, value: 4, permission: false));
        RemoteControlHost.TogglePawnHostLock(host);
        try { SingleAssert("PRISONER_DENY_LOCKED", !Edit(ActionKind.SetCare, value: 4)); }
        finally { RemoteControlHost.TogglePawnHostLock(host); }
        SingleAssert("PRISONER_DENY_SELF_TEND", !Edit(ActionKind.SetSelfTend, value: 1));
        SingleAssert("PRISONER_DENY_WRONG_ROLE", !Edit(ActionKind.SetCare, value: 4, role: "member"));
        SingleAssert("PRISONER_DENY_UNKNOWN", !Edit(ActionKind.PrisonerMode, "Lab_Invalid_Mode"));
        SingleAssert("PRISONER_CARE_COMMAND", Edit(ActionKind.SetCare, value: 4));
        sync(false);
        SingleAssert("PRISONER_CARE_RETURN", (int)host.playerSettings.medCare == 4 && (int?)copy.playerSettings?.medCare == 4);
        SingleStep("PRISONER_SURGERY", () =>
        {
            var medicine = GenSpawn.Spawn(ThingDefOf.MedicineIndustrial, SingleCell(map), map);
            medicine.SetForbidden(false);
            var stack = host.health.surgeryBills;
            int before = stack.Count;
            const string recipe = "Anesthetize";
            bool added = Edit(ActionKind.AddOperation, recipe, before);
            sync(false);
            SingleAssert("PRISONER_SURGERY_ADD", added && stack.Count == before + 1 &&
                copy.health.surgeryBills.Bills.Any(b => b.recipe.defName == recipe));
            if (!added) return;
            int id = ManagementPawn(map, host).Operations.Last(o => o.Recipe == recipe).Id;
            bool Change(ActionKind action) => ManagementOrder(map, new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.EditPawn, PawnIds = [host.thingIDNumber], Label = "prisoner",
                PawnEdit = new() { Action = action, DefName = recipe, TargetId = id, Value = 1 }
            });
            bool suspend = Change(ActionKind.SuspendOperation);
            sync(false);
            SingleAssert("PRISONER_SURGERY_SUSPEND", suspend && stack.Bills.Last().suspended &&
                copy.health.surgeryBills.Bills.Last().suspended);
            bool cancel = Change(ActionKind.CancelOperation);
            sync(false);
            SingleAssert("PRISONER_SURGERY_CANCEL", cancel && stack.Count == before &&
                copy.health.surgeryBills.Bills.All(b => b.recipe.defName != recipe));
            SingleAssert("PRISONER_SURGERY_STALE", !Change(ActionKind.CancelOperation));
        });
        Mode(PrisonerInteractionModeDefOf.ReduceResistance);
        Mode(PrisonerInteractionModeDefOf.AttemptRecruit);
        if (ModsConfig.BiotechActive)
        {
            var option = PrisonerInteractionModeDefOf.HemogenFarm;
            bool Toggle(int value) => Edit(ActionKind.PrisonerOption, option.defName, value);
            int Bills(Pawn pawn) => pawn.BillStack.Bills.Count(b => b.recipe == RecipeDefOf.ExtractHemogenPack);
            SingleAssert("PRISONER_OPTION_BAD_VALUE", !Toggle(2));
            SingleAssert("PRISONER_OPTION_WRONG_KIND", !Edit(ActionKind.PrisonerMode, option.defName));
            if (host.genes?.HasActiveGene(GeneDefOf.Hemogenic) == true)
                SingleAssert("PRISONER_OPTION_HIDDEN", !Toggle(1));
            else
            {
                bool eligible = SanguophageUtility.CanSafelyBeQueuedForHemogenExtraction(host);
                bool enabled = Toggle(1);
                sync(false);
                SingleAssert("PRISONER_OPTION_ON", enabled && host.guest.IsInteractionEnabled(option) &&
                    copy.guest.IsInteractionEnabled(option) && Bills(host) == (eligible ? 1 : 0) && Bills(copy) == Bills(host));
                SingleAssert("PRISONER_OPTION_REPEAT", Toggle(1) && Bills(host) == (eligible ? 1 : 0));
                bool disabled = Toggle(0);
                sync(false);
                SingleAssert("PRISONER_OPTION_OFF", disabled && !host.guest.IsInteractionEnabled(option) &&
                    !copy.guest.IsInteractionEnabled(option) && Bills(host) == 0 && Bills(copy) == 0 &&
                    copy.guest.ExclusiveInteractionMode == PrisonerInteractionModeDefOf.AttemptRecruit);
            }
        }
        if (ModsConfig.IdeologyActive)
        {
            Mode(PrisonerInteractionModeDefOf.ReduceWill);
            Mode(PrisonerInteractionModeDefOf.Enslave);
            if (Find.IdeoManager.classicMode)
                SingleAssert("PRISONER_CONVERT_CLASSIC_DISABLED",
                    !Edit(ActionKind.PrisonerMode, PrisonerInteractionModeDefOf.Convert.defName));
            else
            {
                Mode(PrisonerInteractionModeDefOf.Convert);
                SingleStep("PRISONER_CONVERSION", () => CheckConversionWarden(map, host, copy, sync,
                    name => Edit(ActionKind.ConversionTarget, name)));
            }
        }
        Mode(PrisonerInteractionModeDefOf.Release);
        Mode(PrisonerInteractionModeDefOf.MaintainOnly);
        host.guest.SetGuestStatus(null);
        sync(false);
        SingleAssert("PRISONER_RELEASE", !copy.IsPrisoner && !registry.PrisonersOfColonySpawned.Contains(copy));
        SingleAssert("PRISONER_STALE_EDIT", !Edit(ActionKind.SetCare, value: 1));
        host.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
        sync(true);
        SingleAssert("PRISONER_REJOIN", Prisoner());
        if (ModsConfig.IdeologyActive)
        {
            host.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave);
            host.needs.TryGetNeed<Need_Suppression>().CurLevel = .375f;
            sync(false);
            SingleAssert("SLAVE_CAPTURE", copy.IsSlaveOfColony && registry.SlavesOfColonySpawned.Contains(copy) &&
                !registry.PrisonersOfColonySpawned.Contains(copy));
            SingleAssert("SLAVE_SUPPRESSION", copy.needs.TryGetNeed<Need_Suppression>()?.CurLevel == .375f);
            SingleAssert("SLAVE_STALE_PRISONER_EDIT", !Edit(ActionKind.SetCare, value: 0));
            foreach (var mode in new[] { SlaveInteractionModeDefOf.NoInteraction, SlaveInteractionModeDefOf.Emancipate, SlaveInteractionModeDefOf.Suppress })
            {
                bool ok = Edit(ActionKind.SlaveMode, mode.defName, role: "slave");
                sync(false);
                SingleAssert("SLAVE_MODE_" + mode.defName, ok && host.guest.slaveInteractionMode == mode &&
                    copy.guest.slaveInteractionMode == mode);
            }
            host.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
            sync(false);
            SingleAssert("SLAVE_REIMPRISON", Prisoner() && !copy.IsSlave);
        }
        host.guest.SetGuestStatus(null);
        host.SetFaction(Faction.OfPlayer);
        sync(false);
        SingleAssert("PRISONER_RECRUIT", copy.IsColonist && !copy.IsPrisoner && !copy.IsSlave &&
            !registry.SlavesAndPrisonersOfColonySpawned.Contains(copy));
        host.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
        sync(false);
        SingleAssert("PRISONER_ARREST_SAME_FACTION", Prisoner() && copy.Faction == Faction.OfPlayer);
        SingleAssert("PRISONER_ARREST_DENY_RENAME", !Edit(ActionKind.Rename, "Lab", 1));
        host.guest.SetGuestStatus(null);
        sync(false);
        SingleAssert("PRISONER_RELEASE_SAME_FACTION", !copy.IsPrisoner && !registry.PrisonersOfColonySpawned.Contains(copy));
    }

    private static object ProbeBinding(Pawn copy) =>
        ((System.Collections.IDictionary)AccessTools.Field(WorkType("ReplicaPawnSync"), "Bindings").GetValue(null)!)[copy]!;

    private static void CheckPawnBinding(Pawn copy)
    {
        var binding = ProbeBinding(copy);
        var check = AccessTools.Method(WorkType("ReplicaPawnSync"), "IsCurrentBinding");
        bool Live() => (bool)check.Invoke(null, [binding])!;
        var setKey = AccessTools.PropertySetter(typeof(Viewer), nameof(Viewer.ActiveSettlementKey));
        var setSilent = AccessTools.PropertySetter(typeof(Viewer), nameof(Viewer.IsSilentInspecting));
        string key = Viewer.ActiveSettlementKey;
        bool silent = Viewer.IsSilentInspecting;
        if (!Viewer.TryGetPuppetState(copy, out var puppet)) throw new InvalidOperationException("No mirrored pawn.");
        int id = puppet.RemoteThingId;
        try
        {
            SingleAssert("PAWN_EDIT_CURRENT", Live());
            setKey.Invoke(null, [key + "-other"]);
            SingleAssert("PAWN_EDIT_SWITCH_DENIED", !Live());
            setKey.Invoke(null, [key]);
            setSilent.Invoke(null, [true]);
            SingleAssert("PAWN_EDIT_SILENT_DENIED", !Live());
            setSilent.Invoke(null, [silent]);
            puppet.RemoteThingId = id + 1;
            SingleAssert("PAWN_EDIT_STALE_ID_DENIED", !Live());
        }
        finally
        {
            puppet.RemoteThingId = id;
            setKey.Invoke(null, [key]);
            setSilent.Invoke(null, [silent]);
        }
        SingleAssert("PAWN_EDIT_BINDING_RESTORED", Live());
    }

    private static void CheckUnmatchedFood(Pawn host, Pawn copy, Action<bool> sync)
    {
        var old = host.foodRestriction.CurrentFoodPolicy;
        var local = copy.foodRestriction.CurrentFoodPolicy;
        var alternate = Current.Game.foodRestrictionDatabase.AllFoodRestrictions.First(x => x != local);
        try
        {
            // Same ID as an available policy, different label in the host colony.
            var missing = new FoodPolicy(alternate.id, "Lab-Host-Only");
            host.foodRestriction.CurrentFoodPolicy = missing;
            sync(true);
            var b = ProbeBinding(copy);
            var state = AccessTools.Field(b.GetType(), "Assignments").GetValue(b)!;
            var previous = (Policy?[])AccessTools.Field(state.GetType(), "Previous").GetValue(state)!;
            SingleAssert("POLICY_UNMATCHED_NO_ECHO", previous[0] == local &&
                copy.foodRestriction.CurrentFoodPolicy == local && host.foodRestriction.CurrentFoodPolicy == missing);
            bool ok = ManagementOrder(host.Map, new RemoteCommandPacket
            {
                Kind = RemoteCommandKind.EditPawn, PawnIds = [host.thingIDNumber], Label = "prisoner",
                PawnEdit = new() { Action = ActionKind.AssignPolicy, Value = 0, TargetId = alternate.id,
                    DefName = alternate.label }
            });
            sync(false);
            SingleAssert("POLICY_UNMATCHED_RECOVER", ok && host.foodRestriction.CurrentFoodPolicy == alternate &&
                copy.foodRestriction.CurrentFoodPolicy == alternate);
        }
        finally
        {
            host.foodRestriction.CurrentFoodPolicy = old;
            sync(true);
        }
    }

    private static void CheckConversionWarden(Map map, Pawn host, Pawn copy, Action<bool> sync, Func<string, bool> edit)
    {
        var work = WorkTypeDefOf.Warden;
        var candidates = map.mapPawns.FreeColonistsSpawned.Where(x => x.Ideo != null &&
            x.workSettings?.EverWork == true && !x.WorkTypeIsDisabled(work)).ToList();
        SingleAssert("PRISONER_CONVERSION_UNKNOWN", !edit("Lab-Unknown-Culture"));
        if (candidates.Count == 0)
        {
            SingleAssert("PRISONER_CONVERSION_NO_WARDEN", !edit(Faction.OfPlayer.ideos.PrimaryIdeo.name));
            return;
        }
        var target = candidates[0].Ideo;
        bool manual = Current.Game.playSettings.useWorkPriorities;
        var previous = new Dictionary<Pawn, int>();
        try
        {
            Current.Game.playSettings.useWorkPriorities = true;
            foreach (var pawn in candidates.Where(x => x.Ideo == target))
            {
                previous[pawn] = pawn.workSettings.GetPriority(work);
                pawn.workSettings.SetPriority(work, 0);
            }
            var before = host.guest.ideoForConversion;
            SingleAssert("PRISONER_CONVERSION_NO_WARDEN", !edit(target.name) && host.guest.ideoForConversion == before);
            candidates[0].workSettings.SetPriority(work, 2);
            bool ok = edit(target.name);
            sync(true);
            SingleAssert("PRISONER_CONVERSION_WARDEN", ok &&
                host.guest.ideoForConversion == target && copy.guest.ideoForConversion == target);
        }
        finally
        {
            foreach (var (pawn, priority) in previous) pawn.workSettings.SetPriority(work, priority);
            Current.Game.playSettings.useWorkPriorities = manual;
        }
    }
}
