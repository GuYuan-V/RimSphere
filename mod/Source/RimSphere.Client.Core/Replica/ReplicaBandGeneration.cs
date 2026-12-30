using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimSphere.Client.Replica;

public static partial class ReplicaClientManager
{
    // The temporary settlement created by Game.InitNewGame is not the host's
    // colony. AASB otherwise stacks floors and carves caves on this small map.
    // Skip only its layout choice, leaving its setup/cleanup and real maps alone.
    [HarmonyPatch]
    private static class ReplicaBandGeneration
    {
        private static MethodBase? TargetMethod() => AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "AsAboveSoBelow")?
            .GetType("AsAboveSoBelow.ABBandedGeneration")?
            .GetMethod("LayoutFor", BindingFlags.Static | BindingFlags.NonPublic, null,
                new[] { typeof(MapParent), typeof(IntVec3), typeof(MapGeneratorDef), typeof(bool),
                    typeof(IEnumerable<GenStepWithParams>) }, null);

        private static bool Prepare() => TargetMethod() is MethodInfo method &&
            method.ReturnType.FullName == "AsAboveSoBelow.ABBandPlan" && !method.ReturnType.IsValueType;

        private static bool Prefix(MapParent __0)
        {
            if (__0 is not LiveReplicaMapParent &&
                !(__0 is Settlement && _bootstrappingPureCoopPlay && ShouldIsolatePureCoopReplica))
                return true;

            // Null is AASB's normal opt-out for unbanded maps.
            RimSphereLog.Info("COMPAT", "共管临时地图跳过 As Above, So Below 的本地楼层生成。");
            return false;
        }
    }
}
