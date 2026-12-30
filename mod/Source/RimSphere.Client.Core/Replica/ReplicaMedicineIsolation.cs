using System.Collections;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimSphere.Client.Replica;

// Smart Medicine caches a pawn even when its stock-up table is empty. Its
// destroy hook doesn't run when we merely close a remote view. These references
// must not outlive the map in either vanilla or managed saves.
[HarmonyPatch]
internal static class ReplicaMedicineIsolation
{
    private const string Stock = "SmartMedicine.SmartMedicineGameComp";
    private const string Care = "SmartMedicine.PriorityCareSettingsComp";
    private const string Surgery = "SmartMedicine.SurgeryUnlimited.SurgeryUnlimitedGameComponent";

    private static bool Prepare() => AccessTools.TypeByName(Stock) != null;

    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (string name in new[] { Stock, Care, Surgery })
            if (AccessTools.TypeByName(name) is { } type &&
                AccessTools.DeclaredMethod(type, nameof(GameComponent.ExposeData)) is { } method)
                yield return method;
    }

    private static Pawn? Subject(object key) => key is Hediff h ? h.pawn : key as Pawn;

    private static void Filter(IDictionary? table, List<Action> restore)
    {
        if (table == null) return;
        foreach (var key in table.Keys.Cast<object>().ToArray())
        {
            if (Subject(key) is not { } pawn || !ReplicaWorldIsolation.Projected(pawn)) continue;
            var value = table[key];
            table.Remove(key);
            if (pawn.Spawned) restore.Add(() => table[key] = value);
        }
    }

    private static void Filter<T>(HashSet<T>? entries, List<Action> restore) where T : class
    {
        if (entries == null) return;
        foreach (var key in entries.ToArray())
        {
            if (Subject(key) is not { } pawn || !ReplicaWorldIsolation.Projected(pawn)) continue;
            entries.Remove(key);
            if (pawn.Spawned) restore.Add(() => entries.Add(key));
        }
    }

    private static void Prefix(object __instance, out List<Action>? __state)
    {
        __state = null;
        if (Scribe.mode != LoadSaveMode.Saving || !ReplicaWorldIsolation.HasVisited) return;
        __state = new List<Action>();
        var type = __instance.GetType();
        object? Field(string name) => AccessTools.Field(type, name)?.GetValue(__instance);
        switch (type.FullName)
        {
            case Stock when Field("settings") is { } wrapper:
                Filter(AccessTools.Property(wrapper.GetType(), "Dictionary")?.GetValue(wrapper) as IDictionary, __state);
                break;
            case Care:
                Filter(Field("hediffCare") as IDictionary, __state);
                Filter(Field("ignoredHediffs") as HashSet<Hediff>, __state);
                break;
            case Surgery:
                Filter(Field("surgeryUnlimited") as HashSet<Pawn>, __state);
                break;
        }
    }

    // Keep active UI settings intact, including on a failed save. Detached
    // projection keys stay removed, without touching anyone in the real world.
    private static void Finalizer(List<Action>? __state)
    {
        if (__state != null) foreach (var restore in __state) restore();
    }
}
