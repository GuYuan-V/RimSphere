using System.Reflection;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using Verse;

namespace RimSphere.Client.Compat;

// This adapter only inspects actual local CE components. The fixed field list
// mirrors their saved state. No assembly load, remote method or Scribe payload.
internal static class CombatExtendedState
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                                        BindingFlags.DeclaredOnly;
    private const string AmmoUser = "CombatExtended.CompAmmoUser";
    private const string FireModes = "CombatExtended.CompFireModes";
    private const string Inventory = "CombatExtended.CompInventory";

    private static ThingComp? Find(ThingWithComps owner, string name, out Type componentType)
    {
        foreach (var comp in owner.AllComps)
        {
            // A third-party weapon may subclass CE's comp. Use only the members
            // declared on the CE type, including its private base fields.
            for (var type = comp?.GetType(); type != null && type != typeof(ThingComp); type = type.BaseType)
            {
                if (type.FullName != name || type.Assembly.GetName().Name != "CombatExtended") continue;
                componentType = type;
                return comp;
            }
        }
        componentType = null!;
        return null;
    }

    private static bool AmmoFields(Type type, out FieldInfo count, out FieldInfo current, out FieldInfo selected)
    {
        count = type.GetField("curMagCountInt", Fields)!;
        current = type.GetField("currentAmmoInt", Fields)!;
        selected = type.GetField("selectedAmmo", Fields)!;
        return count?.FieldType == typeof(int) && current?.FieldType.FullName == "CombatExtended.AmmoDef" &&
               typeof(ThingDef).IsAssignableFrom(current.FieldType) && selected?.FieldType == current.FieldType;
    }

    public static ReplicaCombatWeapon? Capture(ThingWithComps? gun)
    {
        if (gun == null || gun.thingIDNumber <= 0) return null;
        int magazine = -1;
        string loaded = "", next = "", fire = "", aim = "", target = "";
        try
        {
            if (Find(gun, AmmoUser, out var type) is { } ammo &&
                AmmoFields(type, out var count, out var current, out var selected))
            {
                loaded = (current.GetValue(ammo) as ThingDef)?.defName ?? "";
                next = (selected.GetValue(ammo) as ThingDef)?.defName ?? "";
                magazine = (int)count.GetValue(ammo)!;
            }
            if (Find(gun, FireModes, out var modesType) is { } modes)
            {
                fire = Mode("currentFireModeInt");
                aim = Mode("currentAimModeInt");
                target = Mode("targetMode");
                string Mode(string name) => modesType.GetField(name, Fields)?.GetValue(modes) is Enum value
                    ? Enum.GetName(value.GetType(), value) ?? "" : "";
            }
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] CE 武器状态读取失败：{ex.Message}", 509890); }
        if (magazine < 0 && fire.Length == 0 && aim.Length == 0 && target.Length == 0) return null;
        return new(gun.thingIDNumber, gun.def.defName, magazine, loaded, next, fire, aim, target);
    }

    // Restore weapon state after the pawn's equipment is available.
    public static void Apply(Pawn pawn, ReplicaPawnDetails row, IReadOnlyDictionary<int, Thing> items,
        bool inventoryChanged)
    {
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || !pawn.Spawned ||
            pawn.Map != ReplicaClientManager.ActiveMap || !ReplicaClientManager.IsReplicaMap(pawn.Map)) return;

        if (row.CombatWeapon is { } state && state.Matches(row.Held) &&
            items.TryGetValue(state.WeaponId, out var bound) && pawn.equipment?.Primary is { } gun &&
            ReferenceEquals(bound, gun) && gun.def.defName == state.DefName)
        {
            try
            {
                if (state.Magazine >= 0 && Find(gun, AmmoUser, out var type) is { } ammo &&
                    AmmoFields(type, out var count, out var current, out var selected))
                {
                    // Never resolve unknown def names by constructing a type.
                    // Preserve all three previous values if either def is unavailable.
                    if (Resolve(state.LoadedAmmo, out var loaded) && Resolve(state.SelectedAmmo, out var next))
                    {
                        inventoryChanged |= Set(ammo, current, loaded);
                        inventoryChanged |= Set(ammo, selected, next);
                        inventoryChanged |= Set(ammo, count, state.Magazine);
                    }
                    bool Resolve(string name, out ThingDef? def)
                    {
                        def = name.Length == 0 ? null : DefDatabase<ThingDef>.GetNamedSilentFail(name);
                        return name.Length == 0 || current.FieldType.IsInstanceOfType(def);
                    }
                }
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] CE 弹药状态刷新失败：{ex.Message}", 509891); }

            try
            {
                if (Find(gun, FireModes, out var type) is { } modes)
                {
                    SetMode("currentFireModeInt", state.FireMode);
                    SetMode("currentAimModeInt", state.AimMode);
                    SetMode("targetMode", state.TargetMode);
                    void SetMode(string name, string value)
                    {
                        if (value.Length > 0 && type.GetField(name, Fields) is { } field &&
                            field.FieldType.IsEnum && Enum.IsDefined(field.FieldType, value))
                            Set(modes, field, Enum.Parse(field.FieldType, value));
                    }
                }
            }
            catch (Exception ex) { Log.WarningOnce($"[RimSphere] CE 射击模式刷新失败：{ex.Message}", 509892); }
        }

        if (!inventoryChanged) return;
        try
        {
            // Directly replacing held lists bypasses normal inventory callbacks.
            // Refresh CE's weight, bulk and ammo caches once after all edits.
            if (Find(pawn, Inventory, out var type) is { } inventory &&
                type.GetMethod("UpdateInventory", Fields, Type.EmptyTypes) is { IsPublic: true } refresh &&
                refresh.ReturnType == typeof(void))
                refresh.Invoke(inventory, null);
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] CE 物品缓存刷新失败：{ex.Message}", 509893); }
    }

    private static bool Set(ThingComp comp, FieldInfo field, object? value)
    {
        if (Equals(field.GetValue(comp), value)) return false;
        field.SetValue(comp, value);
        return true;
    }
}
