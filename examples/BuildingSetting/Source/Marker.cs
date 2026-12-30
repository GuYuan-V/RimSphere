using RimSphere.Compat.Api;
using RimWorld;
using Verse;

namespace RimSphereExample;

public sealed class MarkerProperties : CompProperties
{
    public MarkerProperties() => compClass = typeof(HeaterMarker);
}

public sealed class MarkerAdapter : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.example.heater";
    public string TargetModPackageId => "rimsphere.example.buildingsetting";
    internal static IBuildingSetting<HeaterMarker>? Marker;

    public void Initialize(IRimSphereCompatHost host)
    {
        if (host is not IBuildingSettingsHost sdk) return;
        Marker = sdk.RegisterBuildingSetting<HeaterMarker>("inspection", version: 1, min: 0, max: 2,
            read: c => c.Status,
            trySet: (c, desired) =>
            {
                // 只在房主或单机执行。自己的游戏规则也必须在这里检查。
                if (c.parent.def.defName != "Heater" || c.parent.Faction != Faction.OfPlayer) return false;
                c.Status = desired;
                return true;
            },
            applyReplica: (c, value) => c.Status = value);
    }
}

public sealed class HeaterMarker : ThingComp
{
    internal int Status;
    private string Label => Status switch { 1 => "待检查", 2 => "已检查", _ => "无标记" };

    public override void PostExposeData()
    {
        base.PostExposeData();
        Scribe_Values.Look(ref Status, "rimSphereExampleInspection");
    }

    public override string CompInspectStringExtra() => "检查标记　" + Label;

    public override IEnumerable<Gizmo> CompGetGizmosExtra()
    {
        if (parent.Faction != Faction.OfPlayer || MarkerAdapter.Marker is not { } setting) yield break;
        yield return new Command_Action
        {
            defaultLabel = "检查标记　" + Label,
            defaultDesc = "依次切换无标记、待检查和已检查。同步后显示房主确认的标记。",
            icon = parent.def.uiIcon,
            groupable = false,
            // 发送目标值。即使发送失败，镜像端也不能自行修改 Status。
            action = () => setting.TryRequest(this, (Status + 1) % 3)
        };
    }
}
