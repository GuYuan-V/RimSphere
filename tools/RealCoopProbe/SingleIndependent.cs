using HarmonyLib;
using RimSphere.Client;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    // Reuse the disposable recruited pawn from SingleCaptivity and a real
    // replica map. No server, user colony or network transport is involved.
    private static void SingleIndependent(Pawn host, Pawn copy, Action<bool> sync)
    {
        if (!checkSingle || !owner || RimSphereRuntime.IsConnected || !Find.TickManager.Paused ||
            host.Map != singleHome || host.Map == copy.Map || copy.Map != Viewer.ActiveMap ||
            !Viewer.IsReplicaMap(copy.Map) || !Viewer.ShouldIsolatePureCoopReplica)
            throw new InvalidOperationException("Independent tests require the offline mirror fixture.");
        var shell = AccessTools.Field(typeof(Viewer), "_shellGame");
        var game = shell.GetValue(null);
        var displayed = Find.CurrentMap;
        var permissions = Viewer.CurrentPermissions;
        var pawnSync = WorkType("ReplicaPawnSync");
        var zoneSync = WorkType("ReplicaZoneSync");
        var zoneMap = AccessTools.Field(zoneSync, "_map");
        var previousZoneMap = zoneMap.GetValue(null);
        var original = host.foodRestriction.CurrentFoodPolicy;
        var local = copy.foodRestriction.CurrentFoodPolicy;
        var other = Current.Game.foodRestrictionDatabase.AllFoodRestrictions.First(x => x != local);
        var missing = new FoodPolicy(other.id, "Lab-Independent-Only");
        bool CanEdit() => (bool)AccessTools.Method(pawnSync, "CanEditBoundPawn").Invoke(null, [ProbeBinding(copy)])!;
        bool AreaControl() => (bool)AccessTools.PropertyGetter(zoneSync, "HasPawnControl").Invoke(null, null)!;
        bool IsMirror(Pawn p) => (bool)AccessTools.Method(pawnSync, "Mirror").Invoke(null, [p])!;
        Action Choose(Pawn p, FoodPolicy food)
        {
            var menu = AccessTools.Method(typeof(PawnColumnWorker_FoodRestriction), "Button_GenerateMenu");
            var choices = (IEnumerable<Widgets.DropdownMenuElement<FoodPolicy>>)menu.Invoke(
                new PawnColumnWorker_FoodRestriction(), [p])!;
            return choices.First(x => x.payload == food).option.action;
        }
        void CheckEditors(bool enabled)
        {
            var stack = new WindowStack();
            Window[] editors = [new Dialog_ManageFoodPolicies(null), new Dialog_ManageApparelPolicies(null),
                new Dialog_ManageDrugPolicies(null), new Dialog_ManageReadingPolicies(null)];
            foreach (var editor in editors)
            {
                stack.Add(editor);
                SingleAssert($"INDEPENDENT_{(enabled ? "HOME" : "REMOTE")}_{editor.GetType().Name}",
                    stack.IsOpen(editor) == enabled);
                stack.TryRemove(editor, doCloseSound: false);
            }
            var otherWindow = Dialog_MessageBox.CreateConfirmation("Lab", () => { });
            stack.Add(otherWindow);
            SingleAssert($"INDEPENDENT_{(enabled ? "HOME" : "REMOTE")}_OTHER_DIALOG", stack.IsOpen(otherWindow));
            stack.TryRemove(otherWindow, doCloseSound: false);
        }
        try
        {
            shell.SetValue(null, null);
            Current.Game.CurrentMap = copy.Map;
            zoneMap.SetValue(null, copy.Map);
            Viewer.CurrentPermissions = ColonyPermissionFlags.DefaultCoopMember;
            host.foodRestriction.CurrentFoodPolicy = missing;
            sync(true);
            var binding = ProbeBinding(copy);
            var state = AccessTools.Field(binding.GetType(), "Assignments").GetValue(binding)!;
            bool Flag(string field) => ((bool[])AccessTools.Field(state.GetType(), field).GetValue(state)!)[0];
            SingleAssert("INDEPENDENT_REMOTE_EDIT", !Viewer.ShouldIsolatePureCoopReplica && IsMirror(copy) &&
                !IsMirror(host) && CanEdit() && AreaControl() &&
                (bool)AccessTools.Field(binding.GetType(), "SettingsReady").GetValue(binding)!);
            CheckEditors(false);
            var fallback = Choose(copy, local);
            var change = Choose(copy, other);
            SingleAssert("INDEPENDENT_NO_POLICY_ECHO", Flag("Unmatched") && !Flag("Reselected") &&
                copy.foodRestriction.CurrentFoodPolicy == local && host.foodRestriction.CurrentFoodPolicy == missing);
            Viewer.CurrentPermissions = ColonyPermissionFlags.View;
            change();
            SingleAssert("INDEPENDENT_VIEW_ONLY", !CanEdit() && !AreaControl() &&
                copy.foodRestriction.CurrentFoodPolicy == local && !Flag("Reselected"));
            Viewer.CurrentPermissions = ColonyPermissionFlags.DefaultCoopMember;
            Current.Game.CurrentMap = host.Map;
            CheckEditors(true);
            change();
            SingleAssert("INDEPENDENT_STALE_MENU", !CanEdit() && !AreaControl() &&
                copy.foodRestriction.CurrentFoodPolicy == local && host.foodRestriction.CurrentFoodPolicy == missing);
            Choose(host, other)();
            SingleAssert("INDEPENDENT_HOME_NATIVE", host.foodRestriction.CurrentFoodPolicy == other &&
                copy.foodRestriction.CurrentFoodPolicy == local && !Flag("Reselected"));
            Current.Game.CurrentMap = copy.Map;
            fallback();
            SingleAssert("INDEPENDENT_RESELECT_FALLBACK", CanEdit() && Flag("Reselected") &&
                copy.foodRestriction.CurrentFoodPolicy == local && host.foodRestriction.CurrentFoodPolicy == other);
            change();
            SingleAssert("INDEPENDENT_CHANGE_POLICY", copy.foodRestriction.CurrentFoodPolicy == other && !Flag("Reselected"));
        }
        finally
        {
            host.foodRestriction.CurrentFoodPolicy = original;
            copy.foodRestriction.CurrentFoodPolicy = local;
            Viewer.CurrentPermissions = permissions;
            zoneMap.SetValue(null, previousZoneMap);
            Current.Game.CurrentMap = displayed;
            shell.SetValue(null, game);
            sync(true);
        }
        SingleAssert("INDEPENDENT_RESTORED", host.foodRestriction.CurrentFoodPolicy == original &&
            Viewer.CurrentPermissions == permissions && Viewer.ShouldIsolatePureCoopReplica && Find.CurrentMap == displayed);
    }
}
