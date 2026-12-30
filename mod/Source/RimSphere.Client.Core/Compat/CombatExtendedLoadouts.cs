using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimSphere.Client.Control;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Compat;

// Only the host owns CE's plans and their references. The guest sees names
// and an opaque key. No dialog, job, tracker or loadout is created on either side.
internal static class CombatExtendedLoadouts
{
    private sealed record Api(Type Manager, Type Inventory, FieldInfo Current, PropertyInfo Plans,
        PropertyInfo Assigned, PropertyInfo Default, FieldInfo Id, FieldInfo Label, MethodInfo Set);

    private static readonly Lazy<Api?> Interface = new(() =>
    {
        var ce = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "CombatExtended");
        if (ce?.GetType("CombatExtended.LoadoutManager") is not { } manager ||
            !typeof(GameComponent).IsAssignableFrom(manager) ||
            ce.GetType("CombatExtended.CompInventory") is not { } inventory ||
            ce.GetType("CombatExtended.Loadout") is not { } plan ||
            manager.GetField("_current", BindingFlags.NonPublic | BindingFlags.Static) is not { } current ||
            manager.GetProperty("Loadouts") is not { } plans ||
            manager.GetProperty("AssignedLoadouts") is not { } assigned ||
            manager.GetProperty("DefaultLoadout") is not { } fallback ||
            plan.GetField("uniqueID", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is not { } id ||
            plan.GetField("label") is not { } label ||
            ce.GetType("CombatExtended.Utility_Loadouts")?.GetMethod("SetLoadout", BindingFlags.Public |
                BindingFlags.Static, null, [typeof(Pawn), plan], null) is not { } set || set.ReturnType != typeof(void))
            return null;
        return new(manager, inventory, current, plans, assigned, fallback, id, label, set);
    });

    private sealed record Choice(int Id, string Label, object Plan);
    private sealed record Menu(Map Map, bool Assigned, int Selected, List<Choice> Choices)
    {
        internal string Key = "";

        // CE may reuse the last numeric ID after a plan is deleted. Compare
        // host object identity too, including the original assignment.
        internal bool Matches(Menu other)
        {
            if (Map != other.Map || Assigned != other.Assigned || Selected != other.Selected ||
                Choices.Count != other.Choices.Count) return false;
            for (int i = 0; i < Choices.Count; i++)
            {
                var a = Choices[i];
                var b = other.Choices[i];
                if (a.Id != b.Id || a.Label != b.Label || !ReferenceEquals(a.Plan, b.Plan)) return false;
            }
            return true;
        }
    }

    private static readonly ConditionalWeakTable<Pawn, Menu> Offered = new();

    private static Menu? Read(Pawn pawn, Api api)
    {
        if (!pawn.Spawned || pawn.Dead || pawn.Downed || pawn.Map.Disposed || pawn.Map != Find.CurrentMap ||
            ReplicaClientManager.IsReplicaMap(pawn.Map) || pawn.Faction != Faction.OfPlayer ||
            !pawn.IsFreeNonSlaveColonist || !pawn.IsColonistPlayerControlled || pawn.IsQuestLodger() ||
            pawn.outfits == null || pawn.inventory == null || RemoteControlHost.IsPawnLockedToHost(pawn.thingIDNumber) ||
            !pawn.AllComps.Any(c => api.Inventory.IsInstanceOfType(c) && c.parent == pawn)) return null;

        if (Current.Game.GetComponent(api.Manager) is not { } manager ||
            !ReferenceEquals(manager, api.Current.GetValue(null)) ||
            api.Plans.GetValue(null) is not IList plans || plans.Count is 0 or > RemoteGizmoDescriptor.MaxChoices ||
            api.Assigned.GetValue(null) is not IDictionary assigned) return null;

        // Utility_Loadouts.GetLoadout adds a default assignment as a side effect.
        // A remote inspection must leave an unassigned colonist unmodified.
        bool hasAssignment = assigned.Contains(pawn);
        object? current = hasAssignment ? assigned[pawn] : api.Default.GetValue(null);
        int selected = -1;
        var ids = new HashSet<int>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var choices = new List<Choice>(plans.Count);
        foreach (var plan in plans)
        {
            if (plan == null || api.Id.GetValue(plan) is not int id || id <= 0 || !ids.Add(id) ||
                api.Label.GetValue(plan) is not string label || string.IsNullOrWhiteSpace(label) ||
                label.Length > 128 || label.Any(char.IsControl) || label.IndexOfAny(['<', '>']) >= 0 ||
                !labels.Add(label.Trim())) return null;
            if (ReferenceEquals(current, plan)) selected = choices.Count;
            choices.Add(new(id, label, plan));
        }
        return selected < 0 ? null : new(pawn.Map, hasAssignment, selected, choices);
    }

    internal static RemoteGizmoDescriptor? Describe(Pawn pawn)
    {
        try
        {
            if (Interface.Value is not { } api) return null;
            if (Read(pawn, api) is not { } menu)
            {
                Offered.Remove(pawn);
                return null;
            }
            if (Offered.TryGetValue(pawn, out var previous) && previous.Matches(menu)) menu = previous;
            else
            {
                menu.Key = $"ce:loadout:{pawn.thingIDNumber}:{Guid.NewGuid():N}";
                Offered.Remove(pawn);
                Offered.Add(pawn, menu);
            }
            string name = menu.Choices[menu.Selected].Label;
            var desc = new RemoteGizmoDescriptor
            {
                GizmoKey = menu.Key, TargetMode = GizmoTargetMode.Immediate, Groupable = false,
                Label = RimText.Get("CE 配装"), Description = string.Format(RimText.Get("当前配装  {0}\n选择房主已有的配装方案。装备由人物按正常作息补充。"), name),
                IconPath = "tex:SelectCarriedThing"
            };
            foreach (var choice in menu.Choices)
                desc.Choices.Add(new() { Label = choice.Label, Disabled = desc.Choices.Count == menu.Selected });
            return desc;
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] CE 配装列表不可用：{e.GetBaseException().Message}", 509897);
            return null;
        }
    }

    internal static string? Execute(Pawn pawn, RemoteCommandPacket cmd)
    {
        string stale = RimText.Get("人物或配装方案已变化，请重新选择。");
        try
        {
            if (cmd.Kind != RemoteCommandKind.TriggerGizmo || cmd.PawnIds.Count != 1 ||
                cmd.PawnIds[0] != pawn.thingIDNumber || cmd.ClickedThingIds.Count != 0 ||
                !Offered.TryGetValue(pawn, out var offered) || cmd.Label != offered.Key ||
                cmd.IntValue < 1 || cmd.IntValue > offered.Choices.Count || cmd.IntValue - 1 == offered.Selected ||
                Interface.Value is not { } api) return stale;
            if (Read(pawn, api) is not { } now || !offered.Matches(now))
            {
                Offered.Remove(pawn);
                return stale;
            }
            var target = now.Choices[cmd.IntValue - 1];
            if (target.Label != cmd.DefName) return stale;
            Offered.Remove(pawn);
            api.Set.Invoke(null, [pawn, target.Plan]);
            return api.Assigned.GetValue(null) is IDictionary assigned && ReferenceEquals(assigned[pawn], target.Plan)
                ? null : RimText.Get("房主未能切换配装方案。");
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] CE 配装操作失败：{e.GetBaseException().Message}", 509898);
            return RimText.Get("无法确认配装变更，请由房主检查。");
        }
    }
}
