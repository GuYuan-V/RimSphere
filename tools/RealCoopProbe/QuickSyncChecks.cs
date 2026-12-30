using System.Runtime.CompilerServices;
using RimSphere.Compat.Api;
using RimWorld;
using Verse;

namespace RimSphereLab;

// Only registered when the optional sample is loaded. No extra channels
// compete for CPU or bandwidth during a normal regression or battle run.
public sealed class QuickProbe : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.localprobe.quick";
    public string TargetModPackageId => "rimsphere.example.quicksync";
    internal sealed class Tag { public int Value; }
    internal static readonly ConditionalWeakTable<object, Tag> Values = new();
    internal static readonly Dictionary<Type, Func<object, int, bool>> Writers = [];
    public void Initialize(IRimSphereCompatHost host)
    {
        void Register<T>(string key) where T : class
        {
            var setting = host.Sync<T, int>(key, x => Values.GetOrCreateValue(x).Value,
                (x, v) => Values.GetOrCreateValue(x).Value = v, v => v is >= 0 and <= 20,
                filter: x => (typeof(T) != typeof(Thing) || x is Thing { def.category: ThingCategory.Item }) && Values.TryGetValue(x, out _));
            Writers[typeof(T)] = (o, v) => setting.TryRequest((T)o, v);
        }
        Register<Pawn>("pawn");
        Register<Building_Door>("door");
        Register<CompForbiddable>("component");
        Register<Plant>("plant");
        Register<Thing>("item");
    }
}

internal static partial class Trial
{
    private static int quickStep;
    private static bool? quickRequested;
    private static (Type Type, object Target)[]? quickTargets;
    private static bool CheckQuickSync(Map map)
    {
        quickRequested ??= File.Exists(Path.Combine(run, "workshop.txt")) && File.ReadLines(Path.Combine(run, "workshop.txt"))
            .Any(s => s.Trim().Equals("rimsphere.example.quicksync", StringComparison.OrdinalIgnoreCase));
        if (!quickRequested.Value || quickStep == 3) return true;
        var rally = map.components.SingleOrDefault(c => c.GetType().FullName == "QuickSync.Rally");
        if (rally == null || QuickProbe.Writers.Count != 5)
        {
            Finish("missing sample component or adapter");
            return false;
        }
        var type = rally.GetType();
        string Point() => (string)type.GetField("Point")!.GetValue(rally)!;
        int Count() => (int)type.GetField("Signals")!.GetValue(rally)!;
        bool Choose(string s) => type.GetMethod("Choose")!.Invoke(rally, [s]) is true;
        bool Signal() => type.GetMethod("Signal")!.Invoke(rally, null) is true;
        if (quickTargets == null)
        {
            Thing? plant, item;
            if (owner)
            {
                plant = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).OfType<Plant>()
                    .First(p => p.Spawned && !p.Position.Fogged(map) && p.def.defName != "Plant_Grass" && p.def.plant.harvestedThingDef != null);
                item = map.listerThings.ThingsOfDef(ThingDefOf.Steel).First(i => i.Spawned && !i.Position.Fogged(map));
                File.WriteAllLines(OpsFile("quick-ids"), [plant.thingIDNumber.ToString(), item.thingIDNumber.ToString()]);
                OpsMark("quick-published");
            }
            else
            {
                if (!OpsSeen("quick-published")) return false;
                int[] ids = File.ReadAllLines(OpsFile("quick-ids")).Select(int.Parse).ToArray();
                plant = OpsResolve(ids[0]);
                item = OpsResolve(ids[1]);
                if (plant == null || item == null) return false;
            }
            quickTargets = [(typeof(Pawn), owner ? opsColonist! : OpsResolve(opsColonistId)!),
                (typeof(Building_Door), testDoor!), (typeof(CompForbiddable), testDoor!.GetComp<CompForbiddable>()),
                (typeof(Plant), plant), (typeof(Thing), item)];
            foreach (var target in quickTargets) QuickProbe.Values.GetOrCreateValue(target.Target);
            OpsMark(owner ? "quick-host-ready" : "quick-guest-ready");
        }
        bool Send(int start) => quickTargets!.Select((t, i) => QuickProbe.Writers[t.Type](t.Target, start + i)).All(ok => ok);
        bool Match(int start) => quickTargets!.Select((t, i) => QuickProbe.Values.GetOrCreateValue(t.Target).Value == start + i).All(ok => ok);
        if (owner && quickStep == 0)
        {
            if (!OpsSeen("quick-guest-ready")) return false;
            if (Choose("invalid") || !Choose("东门") || !Signal() || Point() != "东门" || Count() != 1 || !Send(1) || !Match(1))
                Finish("quick authority refused input");
            quickStep++;
            OpsMark("quick-host-sent");
            return false;
        }
        if (!owner && quickStep == 0)
        {
            if (!OpsSeen("quick-host-sent") || Point() != "东门" || Count() != 1 || !Match(1)) return false;
            if (Choose("invalid") || !Choose("基地") || !Signal() || !Send(11) || Point() != "东门" || Count() != 1 || !Match(1))
                Finish("quick guest applied locally or refused request");
            quickStep++;
            OpsMark("quick-guest-sent");
            return false;
        }
        if (!OpsSeen(owner ? "quick-guest-sent" : "quick-host-confirmed") || Point() != "基地" || Count() != 2 || !Match(11)) return false;
        if (owner) OpsMark("quick-host-confirmed");
        Log("OPS_QUICK_SYNC_OK map map-component pawn door thing-comp item plant validation authority action mirror");
        quickStep = 3;
        return true;
    }
}
