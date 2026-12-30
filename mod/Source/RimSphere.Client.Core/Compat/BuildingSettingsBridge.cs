using System.Runtime.CompilerServices;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using RimSphere.Protocol;
using RimSphere.Transport;
using RimWorld;
using Verse;

namespace RimSphere.Client.Compat;

// EditComponent already authenticates the sender on the server, checks live
// colony membership and resolves a single visible player building on its host.
internal sealed class BuildingSettingsBridge : IBuildingSettingTransport
{
    private static readonly ConditionalWeakTable<Map, TokenBucketRateLimiter> Limits = new();

    public bool Supports(Type type) => type.IsSubclassOf(typeof(ThingComp)) && !type.IsAbstract && !type.ContainsGenericParameters;

    private static bool Eligible(Building b) => b is not Building_Turret && b.Spawned && !b.Destroyed &&
        b.Faction == Faction.OfPlayer && b.Map is { Disposed: false } map && !b.Position.Fogged(map);

    public bool Request(BuildingSetting setting, object component, int desired)
    {
        if (!UnityData.IsInMainThread || ReplicaFieldSync.Restoring || component is not ThingComp comp ||
            comp.parent is not Building b || !Eligible(b) || b.Map != Find.CurrentMap) return false;
        int slot = b.AllComps.IndexOf(comp);
        if ((uint)slot > byte.MaxValue || !ReferenceEquals(b.AllComps[slot], comp)) return false;
        if (ReplicaClientManager.IsReplicaMap(b.Map))
            return ComponentBridge.Send(b, setting.Command((byte)slot, b.def.defName), false, desired);
        if (!setting.TrySet(comp, desired)) return false;
        if (b.Spawned && RimSphereRuntime.IsConnected) ReplicaHostSampler.RequestPanelRefresh(b.Map);
        return true;
    }

    internal static string? Execute(Building b, RemoteCommandPacket cmd)
    {
        if (!UI.CoopAccess.TryGetMemberPermissions(cmd.SenderPlayerId, cmd.SettlementKey, out var grant) ||
            !grant.CanManageTurretsAndComponents() || !Eligible(b) || ReplicaClientManager.IsReplicaMap(b.Map))
            return RimText.Get("建筑操作权限已变更或目标不可用。");
        if (!Limits.GetValue(b.Map, static _ => new TokenBucketRateLimiter(32, 64)).TryConsume())
            return RimText.Get("模组建筑操作过于频繁，请稍后重试。");
        string mismatch = RimText.Get("找不到建筑设置，请核对双方的模组版本。");
        if (!BuildingSetting.TryGetSlot(cmd.Label, out byte slot) ||
            slot >= b.AllComps.Count || b.AllComps[slot] is not { } comp || comp.parent != b ||
            RimSphereMod.Compat.SettingsFor(comp.GetType()) is not { } settings) return mismatch;
        foreach (var setting in settings)
            if (setting.Command(slot, b.def.defName) == cmd.Label)
                return setting.TrySet(comp, cmd.IntValue) ? null : RimText.Get("房主拒绝了此设置，请检查数值和建筑状态。");
        return mismatch;
    }

    internal static void Capture(Building b, ThingComp comp, byte slot, ReplicaFields data, int limit)
    {
        if (RimSphereMod.Compat.SettingsFor(comp.GetType()) is not { } settings || !Eligible(b)) return;
        foreach (var setting in settings)
        {
            if (data.Components.Count >= limit) return;
            if (setting.TryRead(comp, out int value))
                data.Components.Add(new(b.thingIDNumber, 0, slot, setting.Schema(b.def.defName), [value]));
        }
    }

    internal static void Restore(Building b, ThingComp comp, ReplicaFields.Component row)
    {
        if (row.Holder != 0 || row.Values.Length != 1 ||
            RimSphereMod.Compat.SettingsFor(comp.GetType()) is not { } settings || !Eligible(b)) return;
        foreach (var setting in settings)
            if (setting.Schema(b.def.defName) == row.Schema)
            {
                setting.ApplyReplica(comp, row.Values[0]);
                return;
            }
    }
}
