using HarmonyLib;
using RimWorld;
using Verse;

namespace RimSphereLab;

internal static partial class Trial
{
    private static bool ThemedAreas => ModsConfig.IsActive("lazyfridaystudio.uirethemed.core");

    // Check the order installed by Harmony, including dependencies and other
    // prefixes. With a late prefix a themed panel can consume the entire event.
    private static bool VerifyThemedRouting()
    {
        var areaWindow = AccessTools.TypeByName("UIRethemed.Core.ManageAreasWindow");
        var copy = AccessTools.DeclaredMethod(areaWindow, "Copy", [typeof(Area)]);
        if (copy == null || Harmony.GetPatchInfo(copy)?.Prefixes.Any(x =>
                x.PatchMethod.DeclaringType == WorkType("Patch_ReplicaThemedAreaCopy")) != true)
            return false;
        void Panel(Type window, string component, string hook)
        {
            if (!ModsConfig.IsActive("lazyfridaystudio.uirethemed." + component)) return;
            var method = AccessTools.DeclaredMethod(window, "DoWindowContents");
            var order = PatchProcessor.GetSortedPatchMethods(method, Harmony.GetPatchInfo(method).Prefixes.ToArray());
            int our = order.FindIndex(x => x.DeclaringType == WorkType(hook));
            int themed = order.FindIndex(x => string.Equals(x.DeclaringType?.Namespace,
                "UIRethemed." + component, StringComparison.OrdinalIgnoreCase));
            Log($"UI_ROUTE {window.Name} replica={our} themed={themed}");
            if (our < 0 || themed <= our)
                throw new InvalidOperationException($"Missing or preempted replica hook on {window.Name}");
        }
        Panel(typeof(MainTabWindow_Work), "work", "ReplicaWorkScheduleSync");
        Panel(typeof(MainTabWindow_Schedule), "schedule", "ReplicaWorkScheduleSync");
        Panel(typeof(MainTabWindow_Quests), "quests", "ReplicaQuestSync+Patch_MirrorQuestsWindow");
        return true;
    }

    private static void CopyThemedArea(Map map, Area_Allowed source)
    {
        var window = AccessTools.TypeByName("UIRethemed.Core.ManageAreasWindow");
        var dialog = AccessTools.Constructor(window, [typeof(Map), typeof(Mod)]).Invoke([map, null]);
        AccessTools.DeclaredMethod(window, "Copy", [typeof(Area)]).Invoke(dialog, [source]);
    }

    private static void CheckLocalThemedCopy(Map map, Area_Allowed source)
    {
        var existing = map.areaManager.AllAreas.ToHashSet();
        try
        {
            CopyThemedArea(map, source);
            var clone = map.areaManager.AllAreas.OfType<Area_Allowed>().Single(a => !existing.Contains(a));
            SingleAssert("THEMED_AREA_LOCAL_COPY", clone.ID != source.ID && source.ActiveCells.Any() &&
                source.ActiveCells.ToHashSet().SetEquals(clone.ActiveCells));
        }
        finally
        {
            foreach (var area in map.areaManager.AllAreas.OfType<Area_Allowed>().Where(a => !existing.Contains(a)).ToArray())
                area.Delete();
        }
    }

    private static IEnumerable<Area_Allowed> ThemedShapes(Map map) =>
        map.areaManager.AllAreas.OfType<Area_Allowed>().Where(a => a[map.Center] &&
            a[map.Center + new IntVec3(2, 0, 1)] && a.ActiveCells.Count() == 2);

    private static void PrepareThemedArea(Map map)
    {
        if (!ThemedAreas) return;
        if (ThemedShapes(map).Any() || !map.areaManager.TryMakeNewAllowed(out var source))
            throw new InvalidOperationException("Cannot prepare distinct test area");
        source[map.Center] = source[map.Center + new IntVec3(2, 0, 1)] = true;
    }

    private static bool RequestThemedCopy(Map map)
    {
        if (!ThemedAreas) return true;
        var source = ThemedShapes(map).SingleOrDefault();
        if (source == null) return false;
        if (!VerifyThemedRouting()) throw new InvalidOperationException("Missing themed area copy patch");
        int count = map.areaManager.AllAreas.Count;
        CopyThemedArea(map, source);
        if (map.areaManager.AllAreas.Count != count)
            throw new InvalidOperationException("Themed area copy created a speculative guest area");
        Log("OPS_THEMED_AREA_REQUEST");
        return true;
    }

    private static bool ConfirmThemedCopy(Map map)
    {
        if (!ThemedAreas) return true;
        if (ThemedShapes(map).Select(a => a.ID).Distinct().Count() != 2) return false;
        Log(owner ? "OPS_THEMED_AREA_HOST_COPY" : "OPS_THEMED_AREA_RETURNED");
        return true;
    }
}
