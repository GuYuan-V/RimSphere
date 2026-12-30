using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    // UI Rethemed - Animals has its own Training handler. It is independent
    // of obedience, the vanilla master and the pawn's bonds.
    private static class ThemedHandler
    {
        internal const string Key = "UIRethemed.Animals.Handler";
        internal static readonly Type? Api = AccessTools.TypeByName("UIRethemed.Animals.AnimalHandlers");
        internal static readonly MethodInfo? Set = Api?.GetMethod("Set", [typeof(Pawn), typeof(Pawn)]);
        private static readonly MethodInfo? Disabled = Api?.GetMethod("Disabled", [typeof(Pawn)]);
        private static readonly FieldInfo? Handler = Api?.Assembly.GetType("UIRethemed.Animals.CompAnimalHandler")
            ?.GetField("handler", BindingFlags.NonPublic | BindingFlags.Instance);
        internal static readonly bool Available = Set?.ReturnType == typeof(void) &&
            Disabled?.ReturnType == typeof(bool) && Handler?.FieldType == typeof(Pawn);
        private static readonly MethodInfo? Dirty = Api?.Assembly.GetType("UIRethemed.Animals.AnimalsData")
            ?.GetMethod("SetDirty", Type.EmptyTypes);

        private static ThingComp? Component(Pawn pet)
        {
            if (!Available || pet.AllComps == null) return null;
            foreach (var comp in pet.AllComps)
                if (comp.GetType() == Handler!.DeclaringType) return comp;
            return null;
        }

        // Reading the public property can clear the handler and issue a
        // message. A capture or a replica refresh must have no such effects.
        internal static Pawn? Read(Pawn pet) => Component(pet) is { } comp ? Handler!.GetValue(comp) as Pawn : null;

        internal static void Restore(Pawn pet, Pawn? handler)
        {
            if (Component(pet) is not { } comp || Handler!.GetValue(comp) == handler) return;
            Handler.SetValue(comp, handler);
            if (Find.CurrentMap == pet.Map) Dirty?.Invoke(null, null);
        }

        internal static string? Apply(Pawn pet, ReplicaPawnEdit edit)
        {
            if (edit.Value != 0 || edit.TargetId < 0 || pet.training == null || Component(pet) == null)
                return RimText.Get("该动物不支持指定驯兽员。");
            Pawn? person = null;
            if (edit.TargetId != 0)
            {
                person = pet.Map.mapPawns.FreeColonistsSpawned.FirstOrDefault(p => p.thingIDNumber == edit.TargetId);
                if (person == null || person.Dead || person.Faction != Faction.OfPlayer || person.Map != pet.Map ||
                    RemoteControlHost.IsPawnLockedToHost(edit.TargetId) ||
                    Transfer.PawnTransferService.TryGetGuestOwner(edit.TargetId, out _) ||
                    Combat.WarClientManager.TryGetInvader(edit.TargetId, out _) ||
                    Disabled!.Invoke(null, [person]) is not false)
                    return RimText.Get("所选殖民者不能担任该动物的驯兽员。");
            }
            Set!.Invoke(null, [pet, person]);
            Dirty?.Invoke(null, null);
            return null;
        }
    }

    [HarmonyPatch]
    private static class AnimalHandlerOrder
    {
        private static bool Prepare() => ThemedHandler.Available;
        private static MethodBase TargetMethod() => ThemedHandler.Set!;
        private static bool Prefix(Pawn __0, Pawn? __1)
        {
            if (!Mirror(__0)) return true;
            if (!ViewingActiveReplica || __0.Map != active) return false;
            int target = 0;
            if (__1 != null)
            {
                if (__1.Map != active || !ReplicaClientManager.TryGetPuppetState(__1, out var state) ||
                    state.RemoteThingId <= 0 || state.LockedToHost) return false;
                target = state.RemoteThingId;
            }
            Send(__0, new() { Action = ReplicaPawnAction.AnimalSetting, DefName = ThemedHandler.Key, TargetId = target });
            return false;
        }
    }

    [HarmonyPatch]
    private static class AnimalHandlerCandidates
    {
        private static readonly MethodInfo? Candidates = ThemedHandler.Api?.GetMethod("Candidates", Type.EmptyTypes);
        private static bool Prepare() => ThemedHandler.Available && Candidates?.ReturnType == typeof(List<Pawn>);
        private static MethodBase TargetMethod() => Candidates!;
        private static void Postfix(List<Pawn> __result)
        {
            if (ViewingActiveReplica)
                __result.RemoveAll(p => p.Map != active || !ReplicaClientManager.TryGetPuppetState(p, out var state) || state.LockedToHost);
            else if (ReplicaClientManager.HasActiveReplica) __result.RemoveAll(Mirror);
        }
    }

    // Vanilla clears through a menu action, while the themed bulk menu
    // directly sets null. Forward only this explicit action, never a null
    // from automatic cleanup when a handler or master leaves the map.
    [HarmonyPatch]
    private static class AnimalThemeClearMaster
    {
        private static readonly Type? Model = ThemedHandler.Api?.Assembly.GetType("UIRethemed.Animals.Animal");
        private static readonly FieldInfo? Pet = Model?.GetField("pawn");
        private static readonly MethodInfo? Change = Model?.Assembly.GetType("UIRethemed.Animals.BatchChanges")
            ?.GetMethod("SetMaster", BindingFlags.NonPublic | BindingFlags.Static, null,
                [typeof(List<>).MakeGenericType(Model), typeof(Pawn)], null);
        private static bool Prepare() => Change?.ReturnType == typeof(void) && Pet?.FieldType == typeof(Pawn);
        private static MethodBase TargetMethod() => Change!;
        private static void Prefix(IEnumerable __0, Pawn? __1)
        {
            if (__1 != null || !ViewingActiveReplica) return;
            foreach (var row in __0)
                if (Pet!.GetValue(row) is Pawn pet && Bindings.TryGetValue(pet, out var b) &&
                    b.Animal?.MasterId > 0 && IsCurrentBinding(b))
                    Send(pet, new() { Action = ReplicaPawnAction.AnimalSetting, DefName = nameof(Pawn_PlayerSettings.Master) });
        }
    }
}
