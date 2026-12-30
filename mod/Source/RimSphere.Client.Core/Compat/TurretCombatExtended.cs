using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using RimSphere.Client.Control;
using RimSphere.Protocol;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Row = RimSphere.Protocol.ReplicaTurrets.Row;
using Flags = RimSphere.Protocol.ReplicaTurrets.Status;

namespace RimSphere.Client.Compat;

internal static partial class TurretSync
{
    private const string CeAmmo = "CombatExtended.CompAmmoUser";
    private const string CeModes = "CombatExtended.CompFireModes";
    private const string CeReload = "CombatExtended.Command_Reload";
    private static readonly ConditionalWeakTable<Def, string> AmmoSets = new();

    private static ThingComp? Component(ThingWithComps gun, string name)
    {
        foreach (var c in gun.AllComps)
            if (CeType(c.GetType(), name) != null && c.parent == gun) return c;
        return null;
    }

    // Command_Reload groups by ammo class. Never map an ambiguous class to
    // only one of several distinct ammunition defs.
    private static string Choices(Def set)
    {
        if (Read(set, set.GetType(), "ammoTypes") is not IEnumerable links) return "";
        var unique = new Dictionary<Def, string>();
        foreach (object link in links)
        {
            if (Read(link, link.GetType(), "ammo") is not ThingDef ammo ||
                Read(ammo, ammo.GetType(), "ammoClass") is not Def category ||
                ammo.defName.Contains('|')) continue;
            if (!unique.TryAdd(category, ammo.defName)) unique[category] = "";
        }
        string names = string.Join("|", unique.Values.Where(n => n.Length > 0).Take(64));
        return names.Length <= 4096 ? names : "";
    }

    private static Row CaptureCe(Building_Turret t, Type type, ThingWithComps? gun, Row row, bool own)
    {
        Flags flags = row.Flags;
        if (Read(t, type, "isReloading") is true) flags |= Flags.Reloading;
        if (Read(t, type, "targetingWorldMap") is true ||
            Read(t, type, "globalTargetInfo") is GlobalTargetInfo { IsValid: true }) flags |= Flags.WorldTarget;
        ushort angle = Read(t, type, "NonSnapTurretRot") is float heading ? Angle(heading) : row.Angle;
        if (gun == null || CombatExtendedState.Capture(gun) is not { } weapon)
            return row with { NonSnapAngle = angle, Flags = flags };
        string choices = "";
        int capacity = 0;
        if (Component(gun, CeAmmo) is { } user && CeType(user.GetType(), CeAmmo) is { } a &&
            Read(user, a, "turret") == t)
        {
            if (Read(user, a, "MagSize") is int size) capacity = Math.Max(0, size);
            if (own && Read(user, a, "UseAmmo") is true && Read(user, a, "CurAmmoSet") is Def set)
                choices = AmmoSets.GetValue(set, Choices);
            if (own && flags.HasFlag(Flags.Manned) && !flags.HasFlag(Flags.Reloading) &&
                capacity > 0 && (weapon.Magazine < capacity || weapon.SelectedAmmo != weapon.LoadedAmmo))
                flags |= Flags.CanReload;
        }
        if (own && Component(gun, CeModes) is { } modes && CeType(modes.GetType(), CeModes) is { } m)
        {
            if (Read(modes, m, "AvailableFireModes") is ICollection { Count: > 1 }) flags |= Flags.CanFireMode;
            if (Read(modes, m, "AvailableAimModes") is ICollection { Count: > 1 }) flags |= Flags.CanAimMode;
            if (weapon.AimMode != "SuppressFire" && (Read(t, type, "mannableComp") != null ||
                Read(modes, m, "HandLing") is float handling && handling > 2.45f)) flags |= Flags.CanTargetMode;
        }
        return row with { Flags = flags, NonSnapAngle = angle, Magazine = Math.Max(0, weapon.Magazine),
            Capacity = capacity, Loaded = weapon.LoadedAmmo, Selected = weapon.SelectedAmmo, AmmoChoices = choices,
            Fire = weapon.FireMode, Aim = weapon.AimMode, TargetMode = weapon.TargetMode };
    }

    private static void ApplyCe(Building_Turret t, Type type, Row row)
    {
        Set(t, type, "isReloading", row.Flags.HasFlag(Flags.Reloading));
        Set(t, type, "NonSnapTurretRot", row.NonSnapAngle / 10f);
        if (Read(t, type, "gunInt") is not ThingWithComps gun) return;
        if (Component(gun, CeAmmo) is { } user && CeType(user.GetType(), CeAmmo) is { } a &&
            Read(user, a, "turret") == t && Member(a, "currentAmmoInt") is FieldInfo current &&
            current.FieldType.FullName == "CombatExtended.AmmoDef" &&
            Member(a, "selectedAmmo") is FieldInfo selected && selected.FieldType == current.FieldType)
        {
            bool Resolve(string name, out ThingDef? ammo)
            {
                ammo = name.Length == 0 ? null : DefDatabase<ThingDef>.GetNamedSilentFail(name);
                return name.Length == 0 || current.FieldType.IsInstanceOfType(ammo);
            }
            if (Resolve(row.Loaded, out var loaded) && Resolve(row.Selected, out var next))
            {
                Set(user, a, "currentAmmoInt", loaded);
                Set(user, a, "selectedAmmo", next);
                Set(user, a, "curMagCountInt", row.Magazine);
            }
        }
        if (Component(gun, CeModes) is { } modes && CeType(modes.GetType(), CeModes) is { } m)
        {
            void Mode(string name, string value)
            {
                if (value.Length > 0 && Member(m, name) is FieldInfo field && field.FieldType.IsEnum &&
                    Enum.IsDefined(field.FieldType, value)) Set(modes, m, name, Enum.Parse(field.FieldType, value));
            }
            Mode("currentFireModeInt", row.Fire);
            Mode("currentAimModeInt", row.Aim);
            Mode("targetMode", row.TargetMode);
        }
    }

    private static string? ExecuteCe(Building_Turret t, Type type, Row row, RemoteCommandPacket cmd)
    {
        string stale = RimText.Get("炮塔弹药或可用操作已变化，请重新选择。");
        if (type == typeof(Building_TurretGun) || Read(t, type, "gunInt") is not ThingWithComps gun ||
            !row.Flags.HasFlag(Flags.CanHold)) return stale;
        if (cmd.Label is "ammo" or "reload")
        {
            if (Component(gun, CeAmmo) is not { } ammo || CeType(ammo.GetType(), CeAmmo) is not { } a ||
                Read(ammo, a, "turret") != t || row.Flags.HasFlag(Flags.Reloading)) return stale;
            var command = t.GetGizmos().OfType<Command_Action>().FirstOrDefault(c =>
                c.GetType().FullName == CeReload && c.GetType().Assembly == type.Assembly &&
                c.Visible && !c.Disabled && ReferenceEquals(Read(c, c.GetType(), "compAmmo"), ammo));
            if (command == null) return stale;
            if (cmd.Label == "reload")
            {
                if (!row.Flags.HasFlag(Flags.CanReload) || cmd.StuffDefName != row.Selected ||
                    !cmd.MayControlHostPawns || Read(t, type, "mannableComp") is not CompMannable { ManningPawn: { } pawn } ||
                    pawn.Faction != Faction.OfPlayer || RemoteControlHost.IsPawnLockedToHost(pawn.thingIDNumber) ||
                    Transfer.PawnTransferService.TryGetGuestOwner(pawn.thingIDNumber, out _))
                    return RimText.Get("需要可操控的炮手且弹匣需要装填。");
                if (command.action?.Target != ammo || command.action.Method.Name != "SyncedTryForceReload" ||
                    command.action.GetInvocationList().Length != 1) return stale;
                var old = pawn.CurJob;
                command.action();
                return Read(t, type, "isReloading") is true || pawn.CurJob != old
                    ? null : RimText.Get("CE 未开始装填，请检查弹药供应和炮手状态。");
            }
            if (!row.AmmoChoices.Split('|').Contains(cmd.StuffDefName) || cmd.StuffDefName.Length == 0 ||
                DefDatabase<ThingDef>.GetNamedSilentFail(cmd.StuffDefName) is not { } chosen ||
                Read(chosen, chosen.GetType(), "ammoClass") is not Def category) return stale;
            if (row.Selected == cmd.StuffDefName) return null;
            // Build a fresh single-turret menu, without the local user's grouped selection.
            var build = command.GetType().GetMethod("BuildAmmoOptions", BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            if (build?.Invoke(command, null) is not List<FloatMenuOption> options) return stale;
            var matches = options.Where(o => o.Label == category.LabelCap.ToString()).ToArray();
            if (matches is not [{ Disabled: false, action: { } action }]) return stale;
            action();
            return ReferenceEquals(Read(ammo, a, "selectedAmmo"), chosen) ? null : stale;
        }
        if (Component(gun, CeModes) is not { } modes) return stale;
        var (method, current) = cmd.Label switch
        {
            "fire" => ("ToggleFireMode", row.Fire),
            "aim" => ("ToggleAimMode", row.Aim),
            "body" => ("ChangeTargetMode", row.TargetMode),
            _ => ("", "")
        };
        if (current.Length == 0 || cmd.StuffDefName != current) return stale;
        foreach (var command in t.GetGizmos().OfType<Command_Action>())
            if (command.Visible && !command.Disabled && command.action is { } action &&
                ReferenceEquals(action.Target, modes) && action.Method.Name == method &&
                action.Method.DeclaringType?.FullName == CeModes && action.GetInvocationList().Length == 1)
            {
                action();
                return null;
            }
        return stale;
    }
}
