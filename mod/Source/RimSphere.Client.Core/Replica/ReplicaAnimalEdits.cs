using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    // The vanilla menu enumerates all player maps, including the visitor's
    // own colony. Keep the original skill checks and restrict the candidates.
    [HarmonyPatch(typeof(TrainableUtility), "MasterSelectButton_GenerateMenu")]
    private static class AnimalMasterMenu
    {
        private static void Postfix(Pawn __0, ref IEnumerable<Widgets.DropdownMenuElement<Pawn>> __result)
        {
            if (Mirror(__0))
                __result = ReplicaChoices(__0, __result);
            else if (ReplicaClientManager.HasActiveReplica)
                __result = __result.Where(entry => !Mirror(entry.payload));
        }

        private static IEnumerable<Widgets.DropdownMenuElement<Pawn>> ReplicaChoices(Pawn pet,
            IEnumerable<Widgets.DropdownMenuElement<Pawn>> choices)
        {
            foreach (var entry in choices)
            {
                if (entry.payload != null)
                {
                    if (entry.payload.Map == pet.Map && ReplicaClientManager.TryGetPuppetState(entry.payload, out _))
                        yield return entry;
                    continue;
                }
                // A missing mirror is not an unassignment. Only a deliberate
                // "none" menu selection should clear a master, even if away.
                int previous = Bindings.TryGetValue(pet, out var b) ? b.Animal?.MasterId ?? 0 : 0;
                if (entry.option?.action != null)
                    entry.option.action = () =>
                    {
                        if (previous > 0 && Bindings.TryGetValue(pet, out var current) &&
                            current.Animal?.MasterId == previous && IsCurrentBinding(current))
                            Send(pet, new() { Action = ReplicaPawnAction.AnimalSetting,
                                DefName = nameof(Pawn_PlayerSettings.Master), TargetId = 0 });
                    };
                yield return entry;
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.Master), MethodType.Setter)]
    private static class AnimalMasterOrder
    {
        private static bool Prefix(Pawn ___pawn, Pawn? __0)
        {
            if (!Mirror(___pawn)) return true;
            if (!ViewingActiveReplica || ___pawn.Map != active || __0 == null || ___pawn.playerSettings.Master == __0)
                return false;
            if (__0.Map != active || !ReplicaClientManager.TryGetPuppetState(__0, out var puppet) ||
                puppet.RemoteThingId <= 0 || puppet.LockedToHost)
            {
                Messages.Message(RimText.Get("所选主人不在当前殖民地或已被锁定。"), MessageTypeDefOf.RejectInput, false);
                return false;
            }
            Send(___pawn, new() { Action = ReplicaPawnAction.AnimalSetting, DefName = nameof(Pawn_PlayerSettings.Master), TargetId = puppet.RemoteThingId });
            return false;
        }
    }

    // These two native checkboxes write public fields rather than setters.
    // Send only the changed field so simultaneous users don't overwrite both.
    private static void PollAnimalSettings(Pawn p, Pawn_PlayerSettings settings, AnimalState state)
    {
        Poll(nameof(settings.followDrafted), ref settings.followDrafted, ref state.FollowDrafted);
        Poll(nameof(settings.followFieldwork), ref settings.followFieldwork, ref state.FollowFieldwork);

        void Poll(string name, ref bool value, ref bool baseline)
        {
            if (value == baseline) return;
            if (Send(p, new() { Action = ReplicaPawnAction.AnimalSetting, DefName = name, Value = value ? 1 : 0 }))
                baseline = value;
            else value = baseline;
        }
    }

    // Odyssey exposes each checkbox when that particular skill is learned.
    // Obedience and master assignment are independent of both work types.
    private static bool CanUseAnimalWork(Pawn animal, bool dig) =>
        ModsConfig.OdysseyActive && (dig ? TrainableDefOf.Dig : TrainableDefOf.Forage) is { } skill &&
        animal.training?.HasLearned(skill) == true;

    [HarmonyPatch]
    private static class AnimalWorkOrder
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(PawnColumnWorker_AnimalDig), "SetValue");
            yield return AccessTools.DeclaredMethod(typeof(PawnColumnWorker_AnimalForage), "SetValue");
        }

        // Send the requested value directly from the column. Keep the old
        // mirror value until the host returns its authoritative profile.
        private static bool Prefix(PawnColumnWorker_Checkbox __instance, Pawn __0, bool __1)
        {
            if (!Mirror(__0)) return true;
            bool dig = __instance is PawnColumnWorker_AnimalDig;
            if (ViewingActiveReplica && __0.Map == active && __0.playerSettings is { } settings &&
                CanUseAnimalWork(__0, dig) && (dig ? settings.animalDig : settings.animalForage) != __1)
                Send(__0, new() { Action = ReplicaPawnAction.AnimalSetting,
                    DefName = dig ? nameof(settings.animalDig) : nameof(settings.animalForage), Value = __1 ? 1 : 0 });
            return false;
        }
    }

    // Both the training tab and the animals table (including shift-click)
    // call this setter. Only the host runs its prerequisite recursion.
    [HarmonyPatch(typeof(Pawn_TrainingTracker), nameof(Pawn_TrainingTracker.SetWantedRecursive))]
    private static class TrainingOrder
    {
        private static bool Prefix(Pawn_TrainingTracker __instance, TrainableDef __0, bool __1)
        {
            var animal = __instance.pawn;
            if (animal?.Map == null || !ReplicaClientManager.IsReplicaMap(animal.Map)) return true;
            if (Mirror(animal) && ViewingActiveReplica && animal.Map == active
                && __instance.GetWanted(__0) != __1)
                Send(animal, new() { Action = ReplicaPawnAction.TrainAnimal, DefName = __0.defName, Value = __1 ? 1 : 0 });
            return false;
        }
    }

    internal static void SendAnimalDesignation(Pawn p, DesignationDef designation, bool enabled)
    {
        if (!Mirror(p) || !ViewingActiveReplica || p.Map != active) return;
        Send(p, new() { Action = ReplicaPawnAction.AnimalDesignation, DefName = designation.defName, Value = enabled ? 1 : 0 });
    }

    internal static bool CanEditAnimal(Pawn p, RemoteCommandPacket cmd) =>
        cmd.MayControlHostPawns && !string.IsNullOrEmpty(cmd.SenderPlayerId) &&
        p.Spawned && !p.Dead && p.IsAnimal && p.Faction == Faction.OfPlayer &&
        (p.HomeFaction == null || p.HomeFaction == Faction.OfPlayer) &&
        !RemoteControlHost.IsPawnLockedToHost(p.thingIDNumber) &&
        !Transfer.PawnTransferService.TryGetGuestOwner(p.thingIDNumber, out _) &&
        !Combat.WarClientManager.TryGetInvader(p.thingIDNumber, out _);

    // Forward animal-table edits using the host's animal ID.
    private static string? EditAnimal(Pawn animal, RemoteCommandPacket cmd, ReplicaPawnEdit edit)
    {
        if (!CanEditAnimal(animal, cmd) || animal.Map != Find.CurrentMap || animal.Position.Fogged(animal.Map) ||
            edit.Value is not (0 or 1) || string.IsNullOrEmpty(edit.DefName) || edit.DefName.Length > 256)
            return RimText.Get("该动物不属于本殖民地、已锁定，或指令无效。");
        bool enabled = edit.Value == 1;
        if (edit.Action == ReplicaPawnAction.AnimalSetting)
        {
            if (animal.playerSettings is not { } settings) return RimText.Get("该动物没有可用的设置。");
            if (edit.DefName == ThemedHandler.Key) return ThemedHandler.Apply(animal, edit);
            if (edit.DefName is nameof(settings.animalDig) or nameof(settings.animalForage))
            {
                bool dig = edit.DefName == nameof(settings.animalDig);
                if (edit.TargetId != 0 || !CanUseAnimalWork(animal, dig))
                    return RimText.Get("该动物目前不能执行此工作。");
                if (dig) settings.animalDig = enabled;
                else settings.animalForage = enabled;
                return null;
            }
            if (animal.training?.HasLearned(TrainableDefOf.Obedience) != true)
                return RimText.Get("该动物尚未学会服从。");
            switch (edit.DefName)
            {
                case nameof(settings.followDrafted) when edit.TargetId == 0:
                    settings.followDrafted = enabled;
                    return null;
                case nameof(settings.followFieldwork) when edit.TargetId == 0:
                    settings.followFieldwork = enabled;
                    return null;
                case nameof(settings.Master) when edit.Value == 0 && edit.TargetId >= 0:
                    Pawn? master = null;
                    if (edit.TargetId != 0)
                    {
                        master = animal.Map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.thingIDNumber == edit.TargetId);
                        if (master == null || master.Dead || master.Map != animal.Map || master.Faction != Faction.OfPlayer ||
                            RemoteControlHost.IsPawnLockedToHost(edit.TargetId) ||
                            Transfer.PawnTransferService.TryGetGuestOwner(edit.TargetId, out _) ||
                            Combat.WarClientManager.TryGetInvader(edit.TargetId, out _) ||
                            !TrainableUtility.CanBeMaster(master, animal)) return RimText.Get("所选殖民者不能成为该动物的主人。");
                    }
                    settings.Master = master;
                    return null;
                default:
                    return RimText.Get("无效的动物设置。");
            }
        }
        if (edit.Action == ReplicaPawnAction.TrainAnimal)
        {
            var skill = DefDatabase<TrainableDef>.GetNamedSilentFail(edit.DefName);
            if (skill == null || animal.training == null ||
                !animal.training.CanAssignToTrain(skill, out var visible).Accepted || !visible)
                return RimText.Get("该动物无法接受此训练。");
            if (animal.training.GetWanted(skill) != enabled)
                animal.training.SetWantedRecursive(skill, enabled);
            return null;
        }

        var designation = edit.DefName == DesignationDefOf.Slaughter.defName ? DesignationDefOf.Slaughter :
            edit.DefName == DesignationDefOf.ReleaseAnimalToWild.defName ? DesignationDefOf.ReleaseAnimalToWild : null;
        if (designation == null || !animal.RaceProps.IsFlesh) return RimText.Get("无效的动物指令。");
        var manager = animal.Map.designationManager;
        var existing = manager.DesignationOn(animal, designation);
        if (!enabled)
        {
            if (existing != null) manager.RemoveDesignation(existing);
            return null;
        }
        if (existing != null) return null;
        Designator tool = designation == DesignationDefOf.Slaughter ?
            new Designator_Slaughter() : new Designator_ReleaseAnimalToWild();
        if (!tool.CanDesignateThing(animal).Accepted) return RimText.Get("该动物目前无法接受此指令。");
        tool.DesignateThing(animal);
        if (designation == DesignationDefOf.Slaughter)
        {
            SlaughterDesignatorUtility.CheckWarnAboutBondedAnimal(animal);
            SlaughterDesignatorUtility.CheckWarnAboutVeneratedAnimal(animal);
        }
        return null;
    }
}
