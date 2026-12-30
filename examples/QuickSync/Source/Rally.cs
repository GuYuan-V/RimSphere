using RimSphere.Compat.Api;
using UnityEngine;
using Verse;

namespace QuickSync;

public sealed class Rally : MapComponent
{
    public Rally(Map map) : base(map) { }
    public string Point = "基地";
    public int Signals;

    public bool Choose(string point) => Adapter.Choice?.TryRequest(this, point) == true;
    public bool Signal() => Adapter.Ping?.TryRequest(map, true) == true;

    public override void MapComponentOnGUI()
    {
        if (map != Find.CurrentMap) return;
        if (Widgets.ButtonText(new Rect(12, 160, 135, 30), "集合点 · " + Point))
            Choose(Point == "基地" ? "东门" : "基地");
        if (Widgets.ButtonText(new Rect(12, 192, 135, 30), "集合信号 × " + Signals))
            Signal();
    }
}

public sealed class Adapter : IRimSphereCompatModule
{
    public string ModuleId => "rally";
    public string TargetModPackageId => "rimsphere.example.quicksync";
    internal static IModRequest<Rally, string>? Choice;
    internal static IModRequest<Map, bool>? Ping;

    public void Initialize(IRimSphereCompatHost host)
    {
        Choice = host.Sync<Rally, string>("point", c => c.Point, (c, v) => c.Point = v,
            valid: v => v is "基地" or "东门");
        Ping = host.On<Map, bool>("ping", (m, _) => { m.GetComponent<Rally>().Signals++; return true; },
            valid: v => v);
        host.Mirror<Rally, int>("count", c => c.Signals, (c, v) => c.Signals = v);
    }
}
