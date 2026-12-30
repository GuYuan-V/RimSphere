using System.Reflection;
using System.Runtime.CompilerServices;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;
using static RimSphere.Compat.Api.BuildingSetting;

namespace RimSphere.Client.Compat;

// Rules come only from installed Defs. No CLR types, member names, arbitrary
// objects or setters can be supplied by a packet.
public sealed class ComponentSyncDef : Def
{
    public string component = "";
    public List<string> fields = [];
    public List<ComponentToggleBinding> switches = [];
}

public sealed class ComponentToggleBinding
{
    public string button = "";
    public string state = "";
}

internal static class ComponentFields
{
    private sealed record Switch(FieldInfo Button, FieldInfo State);
    private sealed record Rule(long Schema, FieldInfo[] Fields, Switch[] Switches);
    private sealed class Cursor { public int People, Buildings, NonColonistBuildings, Items; }
    private static readonly ConditionalWeakTable<Map, Cursor> Cursors = new();
    private static readonly Dictionary<Type, Rule[]> Rules = new();

    private static Rule[] For(Type actual)
    {
        if (Rules.TryGetValue(actual, out var found)) return found;
        var result = new List<Rule>();
        foreach (var def in DefDatabase<ComponentSyncDef>.AllDefsListForReading)
        {
            Type? type = actual;
            while (type != null && type != typeof(ThingComp) && type.FullName != def.component) type = type.BaseType;
            if (type == null || type == typeof(ThingComp)) continue;
            if (def.fields == null || def.fields.Count is 0 or > ReplicaFields.MaxComponentValues ||
                def.fields.Distinct().Count() != def.fields.Count) continue;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic;
            var fields = new List<FieldInfo>();
            long schema = Tag(Tag(1469598103934665603L, actual.FullName!), def.defName);
            foreach (string name in def.fields)
            {
                if (string.IsNullOrEmpty(name) || type.GetField(name, flags) is not { IsInitOnly: false } f ||
                    (f.FieldType != typeof(bool) && f.FieldType != typeof(int) && f.FieldType != typeof(float))) break;
                schema = Tag(Tag(schema, name), f.FieldType.FullName!);
                fields.Add(f);
            }
            if (fields.Count == def.fields.Count)
            {
                var switches = new List<Switch>();
                foreach (var entry in (def.switches ?? []).Take(12))
                {
                    if (entry == null || string.IsNullOrEmpty(entry.button) ||
                        type.GetField(entry.button, flags) is not { } field || field.FieldType != typeof(Command_Action) ||
                        fields.Find(f => f.Name == entry.state && f.FieldType == typeof(bool)) is not { } state) continue;
                    switches.Add(new(field, state));
                }
                result.Add(new(schema, fields.ToArray(), switches.ToArray()));
            }
            else Log.WarningOnce($"[RimSphere] 跳过当前模组版本不支持的同步规则 {def.defName}。", def.defName.GetHashCode());
        }
        return Rules[actual] = result.ToArray();
    }

    // Some mods keep a Command_Action instance on the component and use it
    // as an on/off switch. Require an explicit local pairing with a bool.
    internal static bool MatchSwitch(ThingComp owner, Command_Action button, out string name, out bool value)
    {
        name = "";
        value = false;
        foreach (var rule in For(owner.GetType()))
            foreach (var entry in rule.Switches)
            {
                if (!ReferenceEquals(entry.Button.GetValue(owner), button)) continue;
                if (name.Length != 0) return false;
                name = entry.Button.Name;
                value = entry.State.GetValue(owner) is true;
            }
        return name.Length != 0;
    }

    private static void Sample(ThingWithComps owner, int holder, ReplicaFields data, int limit)
    {
        if (owner.thingIDNumber <= 0 || owner.Destroyed || owner.def == null) return;
        var comps = owner.AllComps;
        for (int i = 0; i < comps.Count && i <= byte.MaxValue; i++)
        {
            var comp = comps[i];
            if (comp == null || comp.parent != owner) continue;
            if (RimSphereMod.Compat.HasBuildingSettings && owner is Building building)
                BuildingSettingsBridge.Capture(building, comp, (byte)i, data, limit);
            foreach (var rule in For(comp.GetType()))
            {
                if (data.Components.Count >= limit) return;
                int[] values = new int[rule.Fields.Length];
                bool valid = true;
                for (int n = 0; n < values.Length; n++)
                {
                    switch (rule.Fields[n].GetValue(comp))
                    {
                        case bool b: values[n] = b ? 1 : 0; break;
                        case float f when float.IsFinite(f): values[n] = BitConverter.SingleToInt32Bits(f); break;
                        case int value: values[n] = value; break;
                        default: valid = false; break;
                    }
                }
                if (valid) data.Components.Add(new(owner.thingIDNumber, holder, (byte)i,
                    Tag(rule.Schema, owner.def.defName), values));
            }
        }
    }

    internal static void Capture(Map map, ReplicaFields data, bool initial)
    {
        var c = initial ? new Cursor() : Cursors.GetOrCreateValue(map);
        int cap = initial ? ReplicaFields.MaxComponents : 768;
        Visit(map.mapPawns.AllPawnsSpawned, ref c.People, 128, cap / 4);
        Visit(map.listerBuildings.allBuildingsColonist, ref c.Buildings, 768, cap * 5 / 8);
        Visit(map.listerBuildings.allBuildingsNonColonist, ref c.NonColonistBuildings, 512, cap * 7 / 8);
        Visit(map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver), ref c.Items, 512, cap);

        void Visit<T>(IReadOnlyList<T> all, ref int start, int batch, int limit) where T : Thing
        {
            int count = Math.Min(all.Count, initial ? batch * 4 : batch);
            for (int n = 0; n < count && data.Components.Count < limit; n++)
            {
                if (start >= all.Count) start = 0;
                if (all[start++] is not ThingWithComps obj || !obj.Spawned || obj.Map != map ||
                    (obj is not (Building or Pawn) && !ReplicaItemSync.Eligible(obj))) continue;
                Sample(obj, 0, data, limit);
                if (obj is Pawn pawn && pawn.equipment?.Primary is { } primary)
                    Sample(primary, pawn.thingIDNumber, data, limit);
            }
        }
    }

    internal static void Apply(Map map, ReplicaFields data)
    {
        if (data.Components.Count == 0 || !ReplicaClientManager.CurrentReplica(map) ||
            (!ReplicaClientManager.ShouldIsolatePureCoopReplica &&
             !UI.CoopAccess.IsManagingColony(ReplicaClientManager.ActiveSettlementKey))) return;
        foreach (var row in data.Components)
        {
            if (!ReplicaClientManager.TryResolveRemoteThing(row.Holder == 0 ? row.Id : row.Holder, out var local) ||
                local is not ThingWithComps obj || !obj.Spawned || obj.Map != map) continue;
            if (row.Holder != 0)
            {
                if (obj is not Pawn pawn || ReplicaPawnSync.BoundPrimary(pawn, row.Id) is not { } primary) continue;
                obj = primary;
            }
            else if (obj is not (Building or Pawn) && !ReplicaItemSync.Eligible(obj)) continue;
            Restore(obj, row);
        }
    }

    private static void Restore(ThingWithComps owner, ReplicaFields.Component row)
    {
        if (owner.Destroyed || owner.def == null || row.Slot >= owner.AllComps.Count) return;
        var comp = owner.AllComps[row.Slot];
        if (comp == null || comp.parent != owner) return;
        if (RimSphereMod.Compat.HasBuildingSettings && owner is Building b)
            BuildingSettingsBridge.Restore(b, comp, row);
        foreach (var rule in For(comp.GetType()))
        {
            if (Tag(rule.Schema, owner.def.defName) != row.Schema || row.Values.Length != rule.Fields.Length) continue;
            // Validate the entire row before updating any part of the local display.
            for (int i = 0; i < row.Values.Length; i++)
            {
                var type = rule.Fields[i].FieldType;
                if (type == typeof(bool) && row.Values[i] is not (0 or 1)) return;
                if (type == typeof(float) && !float.IsFinite(BitConverter.Int32BitsToSingle(row.Values[i]))) return;
            }
            for (int i = 0; i < row.Values.Length; i++)
            {
                var field = rule.Fields[i];
                int bits = row.Values[i];
                object value = field.FieldType == typeof(bool) ? (object)(bits != 0) :
                    field.FieldType == typeof(float) ? (object)BitConverter.Int32BitsToSingle(bits) : bits;
                if (!Equals(field.GetValue(comp), value)) field.SetValue(comp, value);
            }
            return;
        }
    }
}
