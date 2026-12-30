using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static class ReplicaPlanSync
{
    private static readonly AccessTools.FieldRef<Designator_Plan_Add, ColorDef> ToolColor =
        AccessTools.FieldRefAccess<Designator_Plan_Add, ColorDef>("colorDef");
    private static readonly Action<Plan, ColorDef> SetColor =
        AccessTools.PropertySetter(typeof(Plan), nameof(Plan.Color)).CreateDelegate<Action<Plan, ColorDef>>();
    private static readonly Dictionary<string, Plan> Local = new(StringComparer.Ordinal);
    private static bool _applying;

    public static void Clear() => Local.Clear();

    public static ReplicaPlans Capture(Map map)
    {
        var result = new ReplicaPlans();
        foreach (Plan plan in map.planManager.AllPlans)
        {
            if (plan.CellCount == 0 || plan.Color == null) continue;
            if (result.Groups.Count == ReplicaPlans.MaxPlans || map.cellIndices.NumGridCells > ReplicaPlans.MaxCells)
                throw new InvalidOperationException("Map exceeds replica planning limits.");
            var cells = new int[plan.CellCount];
            int i = 0;
            // Enumerating a plan avoids shuffling the host's cell list via Plan.Cells.
            foreach (IntVec3 c in plan) cells[i++] = map.cellIndices.CellToIndex(c);
            Array.Sort(cells);
            result.Groups.Add(new(plan.GetUniqueLoadID(), plan.Color.defName, plan.RenamableLabel, plan.Hidden, cells));
        }
        return result;
    }

    public static void Apply(Map map, ReplicaPlans? state)
    {
        if (state == null || !ReplicaClientManager.IsReplicaMap(map)) return;
        _applying = true;
        try
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in state.Groups)
            {
                if (group.Cells.Length == 0 || group.Cells[^1] >= map.cellIndices.NumGridCells) continue;
                var color = DefDatabase<ColorDef>.GetNamedSilentFail(group.ColorDef);
                if (color == null || !live.Add(group.Key)) continue;
                if (!Local.TryGetValue(group.Key, out var plan) || plan.CellCount == 0)
                    Local[group.Key] = plan = new Plan(color, map.planManager);
                if (plan.Color != color) SetColor(plan, color);
                if (plan.Hidden != group.Hidden) plan.Hidden = group.Hidden;
                plan.label = group.Label;
                foreach (int index in group.Cells)
                {
                    IntVec3 cell = map.cellIndices.IndexToCell(index);
                    var old = map.planManager.PlanAt(cell);
                    if (old == plan) continue;
                    old?.RemoveCell(cell);
                    plan.AddCell(cell);
                }
                if (plan.CellCount > group.Cells.Length)
                    foreach (var c in plan.Cells.ToArray())
                        if (Array.BinarySearch(group.Cells, map.cellIndices.CellToIndex(c)) < 0) plan.RemoveCell(c);
            }
            foreach (var (id, old) in Local.ToArray())
            {
                if (live.Contains(id)) continue;
                if (old.CellCount > 0) old.Delete(false);
                Local.Remove(id);
            }
        }
        finally { _applying = false; }
    }

    public static string SelectedColor(Designator tool) =>
        tool is Designator_Plan_Add add ? ToolColor(add)?.defName ?? string.Empty : string.Empty;

    // Native plan gizmos bypass the designator. Keep edits on the host and wait for its response.
    internal static bool Forward(Plan plan, string action, string value = "")
    {
        if (_applying || !ReplicaClientManager.IsReplicaMap(plan.planManager?.map)) return true;
        string? key = Local.FirstOrDefault(pair => pair.Value == plan).Key;
        if (key == null || !RimSphereRuntime.IsConnected) return false;
        RimSphereRuntime.Transport.Send(new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.DesignateOrder, DefName = action, Label = key, StuffDefName = value,
            RequestId = Guid.NewGuid().ToString("N")[..10], SettlementKey = ReplicaClientManager.ActiveSettlementKey
        });
        return false;
    }

    // Apply planning tools to the host map.
    public static bool Execute(Map map, RemoteCommandPacket cmd)
    {
        if (cmd.DefName is not ("PlanAdd" or "PlanRemove"))
        {
            var plan = map.planManager.AllPlans.FirstOrDefault(p => p.GetUniqueLoadID() == cmd.Label);
            if (plan == null) return false;
            switch (cmd.DefName)
            {
                case "PlanDelete": plan.Delete(false); break;
                case "PlanHidden": plan.Hidden = cmd.StuffDefName == "1"; break;
                case "PlanName":
                    if (cmd.StuffDefName.Length is 0 or > 80 || cmd.StuffDefName.Any(char.IsControl)) return false;
                    plan.RenamableLabel = cmd.StuffDefName;
                    break;
                case "PlanColor":
                    var newColor = Designator_Plan_Add.Colors.FirstOrDefault(c => c.defName == cmd.StuffDefName);
                    if (newColor == null) return false;
                    SetColor(plan, newColor);
                    plan.CheckContiguous();
                    break;
                default: return false;
            }
            return true;
        }

        var color = Designator_Plan_Add.Colors.FirstOrDefault(c => c.defName == cmd.StuffDefName)
                    ?? Designator_Plan_Add.Colors.FirstOrDefault();
        bool add = cmd.DefName == "PlanAdd";
        if (add && color == null) return false;
        var changed = new HashSet<Plan>();
        foreach (int packed in cmd.PackedCells.Take(1024))
        {
            RemoteCommandPacket.UnpackCell(packed, out int x, out int z);
            var cell = new IntVec3(x, 0, z);
            if (!cell.InBounds(map)) continue;
            var old = map.planManager.PlanAt(cell);
            if (old != null)
            {
                if (add && old.Color == color) continue;
                changed.Add(old);
                old.RemoveCell(cell);
                PlanAttributionTracker.RemovePlanCell(map, cell);
            }
            if (!add) continue;
            Plan? target = null;
            foreach (var offset in GenAdj.CardinalDirections)
            {
                var neighbor = cell + offset;
                if (!neighbor.InBounds(map)) continue;
                Plan? other = map.planManager.PlanAt(neighbor);
                if (other == null || other.Color != color || other == target) continue;
                if (target == null) target = other;
                else target.MergeIn(other);
            }
            target ??= new Plan(color!, map.planManager);
            target.AddCell(cell);
            changed.Add(target);
            PlanAttributionTracker.RecordPlanCell(map, cell, cmd.SenderName);
        }
        foreach (var plan in changed)
            if (plan.CellCount > 0) plan.CheckContiguous();
        return true;
    }
}

[HarmonyPatch(typeof(Plan), nameof(Plan.Delete), new[] { typeof(bool) })]
internal static class Patch_ReplicaPlanDelete
{
    public static bool Prefix(Plan __instance) => ReplicaPlanSync.Forward(__instance, "PlanDelete");
}

[HarmonyPatch(typeof(Plan), nameof(Plan.Hidden), MethodType.Setter)]
internal static class Patch_ReplicaPlanHidden
{
    public static bool Prefix(Plan __instance, bool __0) => ReplicaPlanSync.Forward(__instance, "PlanHidden", __0 ? "1" : "0");
}

[HarmonyPatch(typeof(Plan), nameof(Plan.Color), MethodType.Setter)]
internal static class Patch_ReplicaPlanColor
{
    public static bool Prefix(Plan __instance, ColorDef __0) => ReplicaPlanSync.Forward(__instance, "PlanColor", __0?.defName ?? "");
}

[HarmonyPatch(typeof(Plan), nameof(Plan.RenamableLabel), MethodType.Setter)]
internal static class Patch_ReplicaPlanName
{
    public static bool Prefix(Plan __instance, string __0) => ReplicaPlanSync.Forward(__instance, "PlanName", __0 ?? "");
}
