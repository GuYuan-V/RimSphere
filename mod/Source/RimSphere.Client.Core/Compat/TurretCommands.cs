using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;
using Flags = RimSphere.Protocol.ReplicaTurrets.Status;
using Row = RimSphere.Protocol.ReplicaTurrets.Row;

namespace RimSphere.Client.Compat;

internal static partial class TurretSync
{
    internal static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        if (cmd.Kind != RemoteCommandKind.EditTurret || cmd.PawnIds.Count != 0 || map.Disposed ||
            ReplicaClientManager.IsReplicaMap(map) || cmd.ClickedThingIds.Count is < 1 or > 2 ||
            cmd.ClickedThingIds[0] <= 0 || (cmd.Label != "target" && cmd.ClickedThingIds.Count != 1))
            return "炮塔指令无效。";
        var building = map.listerBuildings.allBuildingsColonist.FirstOrDefault(b => b.thingIDNumber == cmd.ClickedThingIds[0]);
        if (building is not Building_Turret { Spawned: true } t || t.Map != map || t.def.defName != cmd.DefName ||
            t.Faction != Faction.OfPlayer || Contract(t) is not { } type) return "炮塔不存在或不属于该殖民地。";
        try
        {
            var row = CaptureOne(t, type);
            if (row == null || !row.Flags.HasFlag(Flags.CanHold) || row.Flags.HasFlag(Flags.WorldTarget))
                return "此炮塔暂时只能由房主操作。";
            switch (cmd.Label)
            {
                case "hold":
                    if (row.Flags.HasFlag(Flags.Hold) == cmd.BoolFlag) return null;
                    foreach (var toggle in t.GetGizmos().OfType<Command_Toggle>())
                        if (toggle.Visible && !toggle.Disabled && toggle.hotKey == KeyBindingDefOf.Misc6 &&
                            toggle.defaultLabel == "CommandHoldFire".Translate().ToString() &&
                            toggle.toggleAction is { } action && action.Method.DeclaringType == type &&
                            ReferenceEquals(action.Target, t) && action.GetInvocationList().Length == 1)
                        {
                            action();
                            return Read(t, type, "holdFire") is bool hold && hold == cmd.BoolFlag ? null : "停火状态未改变。";
                        }
                    return "该炮塔不允许切换停火。";
                case "clear":
                    if (!t.ForcedTarget.IsValid) return null;
                    if (row.Forced.ThingId != cmd.IntValue ||
                        (cmd.IntValue == 0 && row.Forced.PackedCell.ToString() != cmd.StuffDefName))
                        return "炮塔目标已改变。";
                    if (!t.GetGizmos().OfType<Command_Action>().Any(c => c.Visible && !c.Disabled &&
                        c.hotKey == KeyBindingDefOf.Misc5 && c.defaultLabel == "CommandStopForceAttack".Translate().ToString()))
                        return "当前不能取消指定目标。";
                    t.OrderAttack(LocalTargetInfo.Invalid);
                    return t.ForcedTarget.IsValid ? "取消指定目标失败。" : null;
                case "target":
                    if (!row.Flags.HasFlag(Flags.CanForce)) return "此炮塔不允许指定目标。";
                    return Attack(t, type, cmd);
                case "shell":
                    if (t is not Building_TurretGun || !row.Flags.HasFlag(Flags.Extract) ||
                        row.Loaded.Length == 0 || row.Loaded != cmd.StuffDefName) return "炮弹已更换或无法取出。";
                    foreach (var c in t.GetGizmos().OfType<Command_Action>())
                        if (c.Visible && !c.Disabled && c.defaultLabel == "CommandExtractShell".Translate().ToString() &&
                            c.action is { } extract && extract.Method.DeclaringType == type &&
                            ReferenceEquals(extract.Target, t) && extract.GetInvocationList().Length == 1)
                        {
                            extract();
                            return null;
                        }
                    return "无法取出炮弹。";
                case "ammo" or "reload" or "fire" or "aim" or "body":
                    return ExecuteCe(t, type, row, cmd);
                default: return "未知炮塔操作。";
            }
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 炮塔指令失败：{e.GetBaseException().Message}", 512642);
            return "炮塔操作未获确认，请检查炮塔状态。";
        }
    }

    private static string? Attack(Building_Turret t, Type type, RemoteCommandPacket cmd)
    {
        var verb = t.AttackVerb;
        if (verb == null || !t.GetGizmos().OfType<Command_VerbTarget>().Any(c =>
                c.Visible && !c.Disabled && c.verb == verb && c.hotKey == KeyBindingDefOf.Misc4))
            return "当前无法指定目标，请检查屋顶和天气。";
        var map = t.Map;
        LocalTargetInfo target;
        if (cmd.ClickedThingIds.Count == 2)
        {
            int id = cmd.ClickedThingIds[1];
            if (id <= 0 || id == t.thingIDNumber ||
                map.listerThings.AllThings.FirstOrDefault(x => x.thingIDNumber == id) is not { Spawned: true } thing ||
                thing.Map != map) return "目标已离开地图。";
            target = new LocalTargetInfo(thing);
        }
        else
        {
            if (!float.IsFinite(cmd.ClickX) || !float.IsFinite(cmd.ClickZ) || cmd.ClickX < 0 || cmd.ClickZ < 0 ||
                cmd.ClickX >= map.Size.x || cmd.ClickZ >= map.Size.z) return "目标超出地图。";
            target = new LocalTargetInfo(new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ));
        }
        if (!target.Cell.InBounds(map) || target.Cell.Fogged(map) || target.Cell == t.Position ||
            !verb.targetParams.CanTarget(target.ToTargetInfo(map), verb) ||
            !verb.ValidateTarget(target, false)) return "炮塔无法瞄准该目标。";
        // CE's OrderAttack clears an existing target if passed an out-of-arc
        // target. Check its arc before touching any existing order.
        if (type != typeof(Building_TurretGun) && Read(t, type, "CompFireArc") is { } arc &&
            arc.GetType().GetMethod("WithinFireArc", [typeof(LocalTargetInfo)])?.Invoke(arc, [target]) is not true)
            return "目标不在炮塔射界内。";
        t.OrderAttack(target);
        return t.ForcedTarget == target ? null : "炮塔未接受目标，请检查射程。";
    }

    private static bool Mirror(Building_Turret t, out Row row)
    {
        row = null!;
        return _built && _map != null && !_map.Disposed && t.Spawned && t.Map == _map &&
            ReferenceEquals(_map.Parent, ReplicaClientManager.ActiveParent) &&
            ReplicaClientManager.TryGetRemoteId(t, out int id) && Latest.TryGetValue(id, out row!) &&
            row.DefName == t.def.defName && (t is not Building_TurretGun) == row.Flags.HasFlag(Flags.CombatExtended);
    }

    private static bool Authorized => ReplicaClientManager.ShouldIsolatePureCoopReplica && RimSphereRuntime.IsConnected &&
        (ReplicaClientManager.CurrentPermissions & ColonyPermissionFlags.BuildAndPlan) != 0;

    private static void Send(Building_Turret t, Row row, string key, string value = "", LocalTargetInfo? target = null)
    {
        if (!Authorized || !Mirror(t, out var latest) || row.Id != latest.Id || Find.CurrentMap != t.Map ||
            !ReplicaClientManager.CurrentReplica(t.Map) ||
            !ReplicaClientManager.TryResolveRemoteThing(row.Id, out var current) || !ReferenceEquals(current, t) ||
            !row.Flags.HasFlag(Flags.CanHold) || row.Flags.HasFlag(Flags.WorldTarget)) return;
        var cmd = new RemoteCommandPacket
        {
            Kind = RemoteCommandKind.EditTurret, RequestId = Guid.NewGuid().ToString("N")[..12],
            SettlementKey = ReplicaClientManager.ActiveSettlementKey, ClickedThingIds = [row.Id],
            Label = key, DefName = row.DefName, StuffDefName = value,
            BoolFlag = key == "hold" && !row.Flags.HasFlag(Flags.Hold),
            IntValue = key == "clear" ? row.Forced.ThingId : 0
        };
        if (target is { } selected)
        {
            if (!selected.IsValid || !selected.Cell.InBounds(t.Map)) return;
            if (selected.HasThing)
            {
                if (selected.Thing.Map != t.Map || !ReplicaClientManager.TryGetRemoteId(selected.Thing, out int id))
                {
                    Messages.Message("所选目标尚未同步。", MessageTypeDefOf.RejectInput, false);
                    return;
                }
                cmd.ClickedThingIds.Add(id);
            }
            cmd.ClickX = selected.Cell.x + .5f;
            cmd.ClickZ = selected.Cell.z + .5f;
        }
        if (!RimSphereRuntime.Transport.Send(cmd))
            Messages.Message("炮塔指令发送失败。", MessageTypeDefOf.RejectInput, false);
    }

    private static string AmmoName(string name) =>
        name.Length == 0 ? "无" : DefDatabase<ThingDef>.GetNamedSilentFail(name)?.LabelCap.ToString() ?? name;

    private static IEnumerable<Gizmo> Buttons(Building_Turret t)
    {
        if (!Mirror(t, out var row) || !row.Flags.HasFlag(Flags.CanHold)) yield break;
        if (t.GetComp<CompFlickable>() is { } flick)
            foreach (var c in flick.CompGetGizmosExtra())
                if (c is Command_Toggle toggle && toggle.hotKey == KeyBindingDefOf.Command_TogglePower) yield return c;
        if (row.Flags.HasFlag(Flags.WorldTarget)) yield break;
        Command Button(Command c, string label, string path, KeyBindingDef? hotkey = null)
        {
            c.defaultLabel = label;
            c.defaultDesc = label;
            c.groupable = false;
            c.icon = ContentFinder<Texture2D>.Get(path, false) ?? TexCommand.FireAtWill;
            c.hotKey = hotkey;
            if (!Authorized) c.Disable("需要共管规划权限。");
            return c;
        }
        if (row.Flags.HasFlag(Flags.CanForce))
            yield return Button(new Command_Action { action = () =>
            {
                var targets = t.AttackVerb?.targetParams;
                if (targets != null) Find.Targeter.BeginTargeting(targets, target => Send(t, row, "target", target: target));
            } }, "CommandSetForceAttackTarget".Translate(), "UI/Commands/Attack", KeyBindingDefOf.Misc4);
        if (row.Forced.PackedCell != 0)
            yield return Button(new Command_Action { action = () => Send(t, row, "clear", row.Forced.PackedCell.ToString()) },
                "CommandStopForceAttack".Translate(), "UI/Commands/Halt", KeyBindingDefOf.Misc5);
        yield return Button(new Command_Toggle { isActive = () => row.Flags.HasFlag(Flags.Hold),
            toggleAction = () => Send(t, row, "hold") }, "CommandHoldFire".Translate(), "UI/Commands/HoldFire", KeyBindingDefOf.Misc6);
        if (row.Flags.HasFlag(Flags.Extract))
        {
            var extract = Button(new Command_Action { action = () => Send(t, row, "shell", row.Loaded) },
                "CommandExtractShell".Translate(), "UI/Commands/Halt");
            if (DefDatabase<ThingDef>.GetNamedSilentFail(row.Loaded)?.uiIcon is { } icon) extract.icon = icon;
            yield return extract;
        }
        if (row.AmmoChoices.Length > 0)
        {
            var choose = Button(new Command_Action { action = () =>
            {
                var options = row.AmmoChoices.Split('|', StringSplitOptions.RemoveEmptyEntries).Take(64)
                    .Select(name => new FloatMenuOption((name == row.Selected ? "✓ " : "") + AmmoName(name),
                        name == row.Selected ? null : () => Send(t, row, "ammo", name))).ToList();
                if (options.Count > 0) Find.WindowStack.Add(new FloatMenu(options));
            } }, "选择弹药", "UI/Buttons/Reload");
            if (row.Flags.HasFlag(Flags.Reloading)) choose.Disable("正在装填。");
            if (row.Selected.Length != 0 && DefDatabase<ThingDef>.GetNamedSilentFail(row.Selected)?.uiIcon is { } icon)
                choose.icon = icon;
            yield return choose;
        }
        if (row.Flags.HasFlag(Flags.CanReload))
        {
            var reload = Button(new Command_Action { action = () => Send(t, row, "reload", row.Selected) },
                "装填", "UI/Buttons/Reload");
            if ((ReplicaClientManager.CurrentPermissions & ColonyPermissionFlags.ControlHostPawns) == 0)
                reload.Disable("需要炮手控制权限。");
            yield return reload;
        }
        if (!row.Flags.HasFlag(Flags.CombatExtended)) yield break;
        foreach (var (flag, key, mode) in new[] { (Flags.CanFireMode, "fire", row.Fire), (Flags.CanAimMode, "aim", row.Aim) })
            if (row.Flags.HasFlag(flag) && mode.Length > 0 && mode.All(c => char.IsLetterOrDigit(c) || c == '_'))
                yield return Button(new Command_Action { action = () => Send(t, row, key, mode) },
                    ("CE_" + mode + "Label").Translate(), "UI/Buttons/" + mode);
        if (row.Flags.HasFlag(Flags.CanTargetMode))
        {
            var (label, path) = row.TargetMode switch
            {
                "head" => ("瞄准头部", "head"), "torso" => ("瞄准躯干", "center"),
                "legs" => ("瞄准腿部", "legs"), "automatic" => ("自动瞄准", "auto"), _ => ("", "")
            };
            if (path.Length != 0)
                yield return Button(new Command_Action { action = () => Send(t, row, "body", row.TargetMode) },
                    label, "UI/Buttons/Targetting/" + path);
        }
    }

    private static IEnumerable<MethodBase> TurretMethods(string name)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic) continue;
            Type?[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { continue; }
            foreach (var type in types)
            {
                if (type == null || type.ContainsGenericParameters || !typeof(Building_Turret).IsAssignableFrom(type) ||
                    (!typeof(Building_TurretGun).IsAssignableFrom(type) && CeType(type, CeTurret) == null)) continue;
                if (AccessTools.DeclaredMethod(type, name, Type.EmptyTypes) is { IsAbstract: false, IsVirtual: true } method)
                    yield return method;
            }
        }
    }

    [HarmonyPatch]
    internal static class Controls
    {
        static IEnumerable<MethodBase> TargetMethods() => TurretMethods(nameof(Building_Turret.GetGizmos));
        static bool Prefix(Building_Turret __instance, ref IEnumerable<Gizmo> __result)
        {
            if (!ReplicaClientManager.IsReplicaMap(__instance.Map)) return true;
            __result = Buttons(__instance);
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Inspect
    {
        static IEnumerable<MethodBase> TargetMethods() => TurretMethods(nameof(Building_Turret.GetInspectString));
        static void Postfix(Building_Turret __instance, ref string __result)
        {
            if (!Mirror(__instance, out var row) || __result?.Contains("【炮塔】") == true) return;
            string state = row.Flags.HasFlag(Flags.Hold) ? "停火" : row.Flags.HasFlag(Flags.Reloading) ? "装填中" :
                row.Flags.HasFlag(Flags.Burst) ? "开火" : row.Warmup > 0 ? $"瞄准 {row.Warmup / 60f:0.0}s" :
                row.Cooldown > 0 ? $"冷却 {row.Cooldown / 60f:0.0}s" : row.Flags.HasFlag(Flags.Active) ? "就绪" : "未激活";
            __result += $"\n【炮塔】{state}  {row.Angle / 10f:0.#}°";
            if (row.Loaded.Length != 0 || row.Capacity > 0)
                __result += $"\n弹药  {AmmoName(row.Loaded)}  {row.Magazine}" + (row.Capacity > 0 ? $"/{row.Capacity}" : "");
            if (row.Selected.Length != 0 && row.Selected != row.Loaded) __result += "\n待装填  " + AmmoName(row.Selected);
        }
    }
}
