using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using Verse;

namespace RimSphere.Client.Compat;

// Discoveries stores its unlocks globally, even for an independent player
// visiting a friend's map. A successful discovery clears the selection and
// queues a reselect after the tutorial window closes.
internal static class DiscoveriesCompat
{
    private const string Package = "ferny.discoveries";

    internal static void Install(Harmony harmony)
    {
        if (!ModsConfig.IsActive(Package)) return;
        // DiscoveryTracker builds a research cache in its static constructor.
        // Allow the Def databases to finish loading before Harmony touches it.
        LongEventHandler.ExecuteWhenFinished(() =>
        {
            try
            {
                var pack = LoadedModManager.RunningModsListForReading.FirstOrDefault(p =>
                    string.Equals(p.PackageIdPlayerFacing, Package, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.PackageId, Package, StringComparison.OrdinalIgnoreCase));
                var target = pack?.assemblies.loadedAssemblies
                    .Select(a => a.GetType("Discoveries.DiscoveryTracker"))
                    .FirstOrDefault(t => t != null)?
                    .GetMethod("TryDiscover", BindingFlags.Public | BindingFlags.Static, null,
                        [typeof(Thing), typeof(bool)], null);
                if (target?.ReturnType != typeof(bool))
                {
                    Log.WarningOnce("[RimSphere] 未找到 Discoveries 的发现方法，镜像发现隔离未启用。", 506341);
                    return;
                }
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(DiscoveriesCompat), nameof(BeforeDiscovery)));
            }
            catch (Exception e)
            {
                Log.WarningOnce($"[RimSphere] Discoveries 兼容初始化失败：{e.GetBaseException().Message}", 506342);
            }
        });
    }

    private static bool BeforeDiscovery(Thing? __0, ref bool __result)
    {
        if (!ReplicaClientManager.CurrentReplica(__0?.MapHeld)) return true;
        __result = false;
        return false;
    }
}
