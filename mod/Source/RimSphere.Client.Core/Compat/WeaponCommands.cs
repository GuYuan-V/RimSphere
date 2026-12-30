using System.Reflection;
using RimSphere.Protocol;
using Verse;

namespace RimSphere.Client.Compat;

// Only the host asks the actual equipped weapon for its current options.
// No incoming class names, method names or executable delegates are accepted.
internal static partial class WeaponCommands
{
    private const string Reload = "CombatExtended.Command_Reload";
    private const string Switch = "Fortified.Command_AmmoSwitch";
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static object? Read(object o, string name) => o.GetType().GetField(name, Instance)?.GetValue(o)
        ?? o.GetType().GetProperty(name, Instance)?.GetValue(o);

    private static ThingComp? FireModes(Command c)
    {
        if (c is not Command_Action { action: { } action } ||
            action.Target is not ThingComp comp || comp.GetType().FullName != "CombatExtended.CompFireModes" ||
            action.GetInvocationList().Length != 1 ||
            action.Method.Name is not ("ToggleFireMode" or "ToggleAimMode" or "ChangeTargetMode")) return null;
        return comp;
    }

    public static bool Describe(Pawn pawn, Command c, RemoteGizmoDescriptor desc)
    {
        if (c is Command_Target or Command_VerbTarget) return DescribeAttack(pawn, c, desc);
        string? type = c.GetType().FullName;
        var mode = FireModes(c);
        if (type is not (Reload or Switch) && mode == null) return false;
        desc.Groupable = false;
        desc.TargetMode = GizmoTargetMode.Immediate;
        try
        {
            var weapon = pawn.equipment?.Primary;
            if (weapon == null) return Block(desc);
            if (mode != null)
            {
                if (mode.parent != weapon) return Block(desc);
                var method = ((Command_Action)c).action.Method.Name;
                desc.GizmoKey = $"ce:mode:{weapon.thingIDNumber}:{method}:{desc.Label}";
                return true;
            }
            var (key, options) = Build(pawn, c);
            if (key == null || options == null || options.Count is 0 or > RemoteGizmoDescriptor.MaxChoices)
                return Block(desc);
            desc.GizmoKey = key;
            if (type == Reload && Read(c, "compAmmo") is ThingComp ammo)
            {
                if (string.IsNullOrWhiteSpace(desc.Label)) desc.Label = RimText.Get("选择弹药");
                if (Read(ammo, "MagSize") is int size && size > 0 && Read(ammo, "CurMagCount") is int count)
                    desc.TopRightLabel = $"{count}/{size}";
                if (Read(ammo, "CurrentAmmo") is ThingDef loaded) desc.Description += RimText.Get("\n当前弹药  ") + loaded.LabelCap;
                if (Read(ammo, "SelectedAmmo") is ThingDef selected) desc.Description += RimText.Get("\n选择弹药  ") + selected.LabelCap;
            }
            foreach (var item in options)
            {
                if (string.IsNullOrEmpty(item.Label) || item.Label.Length > 256) return Block(desc);
                desc.Choices.Add(new() { Label = item.Label, Disabled = item.Disabled || item.action == null });
            }
            return true;
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] {type} 弹药菜单不兼容，已保留房主操作。{e.GetBaseException().Message}", 508122);
            return Block(desc);
        }
    }

    private static bool Block(RemoteGizmoDescriptor desc)
    {
        desc.Disabled = true;
        desc.DisabledReason = RimText.Get("无法确认武器或弹药选项，请由房主操作。");
        desc.Choices.Clear();
        return true;
    }

    private static (string? Key, List<FloatMenuOption>? Options) Build(Pawn pawn, Command c)
    {
        var type = c.GetType();
        var gun = pawn.equipment?.Primary;
        if (gun == null) return default;
        if (type.FullName == Reload && Read(c, "compAmmo") is ThingComp ammo && ammo.parent == gun &&
            ReferenceEquals(Read(ammo, "Wielder"), pawn))
        {
            var loaded = Read(ammo, "CurrentAmmo") as Def;
            var selected = Read(ammo, "SelectedAmmo") as Def;
            var build = type.GetMethod("BuildAmmoOptions", Instance, null, Type.EmptyTypes, null);
            return ($"ce:reload:{gun.thingIDNumber}:{loaded?.defName}:{selected?.defName}",
                build?.Invoke(c, null) as List<FloatMenuOption>);
        }
        if (type.FullName == Switch && Read(c, "comp") is ThingComp comp && comp.parent == gun &&
            ReferenceEquals(Read(c, "user"), pawn) && Read(comp, "HasAnyAmmoOption") is true &&
            comp.GetType().GetMethod("PlayerCanSwitch", BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy,
                null, [typeof(Thing)], null)?.Invoke(null, [pawn]) is true)
        {
            var commands = Array.CreateInstance(type, 1);
            commands.SetValue(c, 0);
            var build = comp.GetType().GetMethod("GetSwitchMenuOptions", Instance, null,
                [typeof(IReadOnlyList<>).MakeGenericType(type)], null);
            return ($"fort:ammo:{gun.thingIDNumber}:{Read(comp, "SelectedIndex")}:{Read(comp, "SwitchingToIndex")}",
                build?.Invoke(comp, [commands]) as List<FloatMenuOption>);
        }
        return default;
    }

    internal static bool Matches(string key) => IsAttackKey(key) || key.StartsWith("ce:reload:", StringComparison.Ordinal) ||
        key.StartsWith("ce:mode:", StringComparison.Ordinal) || key.StartsWith("fort:ammo:", StringComparison.Ordinal);

    internal static string? Execute(Pawn pawn, Command c, RemoteGizmoDescriptor desc, RemoteCommandPacket cmd)
    {
        if (IsAttackKey(desc.GizmoKey)) return ExecuteAttack(pawn, c, desc, cmd);
        string stale = RimText.Get("武器或可用弹药已变化，请重新选择。");
        if (desc.Disabled || desc.GizmoKey != cmd.Label || c.Disabled || cmd.ClickedThingIds.Count > 0) return stale;
        if (FireModes(c) is { } mode)
        {
            if (cmd.IntValue != 0 || mode.parent != pawn.equipment?.Primary) return stale;
            ((Command_Action)c).action();
            return null;
        }
        var (key, options) = Build(pawn, c);
        if (key != cmd.Label || options == null || cmd.IntValue <= 0 || cmd.IntValue > options.Count ||
            options.Count != desc.Choices.Count) return stale;
        var choice = options[cmd.IntValue - 1];
        if (choice.Disabled || choice.action == null || choice.Label != cmd.DefName ||
            options.Count(x => x.Label == cmd.DefName) != 1) return stale;
        choice.action();
        return null;
    }
}
