using System.Collections;
using System.Reflection;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Compat;

/// <summary>Optional VEF 1.7 bridge. Never invoke the command's DoAction, which reads
/// Event.current and begins targeting on the host's screen.</summary>
internal static class VanillaExpandedAbilities
{
    private const string CommandType = "VEF.Abilities.Command_Ability";
    private static string Unsupported => RimText.Get("此 VEF 技能需要额外操作，请由房主施放。");
    private static string Incompatible => RimText.Get("当前 VEF 技能接口不兼容，请由房主施放。");
    private sealed record Cast(ITargetingSource Source, string Mode, MethodInfo CreateJob, object Comp);

    private static object? Field(object value, string name) => value.GetType().GetField(name)?.GetValue(value);

    internal static bool Describe(Pawn pawn, Command command, RemoteGizmoDescriptor desc)
    {
        Type? type = command.GetType();
        while (type != null && type.FullName != CommandType) type = type.BaseType;
        if (type == null) return false;
        try
        {
            string? error = Inspect(pawn, command, desc, out _);
            if (error != null)
            {
                desc.Disabled = true;
                desc.DisabledReason = error;
            }
        }
        catch
        {
            desc.Disabled = true;
            desc.DisabledReason = Incompatible;
        }
        return true;
    }

    private static string? Inspect(Pawn pawn, Command command, RemoteGizmoDescriptor desc, out Cast? cast)
    {
        cast = null;
        Type type = command.GetType();
        if (type.FullName != CommandType || type.Assembly.GetName().Name != "VEF" ||
            Field(command, "pawn") != pawn || Field(command, "ability") is not ITargetingSource source ||
            source.GetType().Assembly != type.Assembly || source.CasterPawn != pawn ||
            Field(source, "def") is not Def def || def.GetType().FullName != "VEF.Abilities.AbilityDef" ||
            string.IsNullOrEmpty(def.defName)) return Incompatible;

        desc.GizmoKey = "vef:" + def.defName;
        desc.Groupable = false;
        if (Field(def, "iconPath") is string { Length: > 0 } icon) desc.IconPath = icon;
        if (Field(def, "targetCount") is not 1 || Field(def, "worldTargeting") is not false ||
            Field(def, "hasAoE") is not false || Field(def, "jobDef") != null ||
            Field(def, "targetModes") is not IList { Count: 1 } modes ||
            Field(def, "targetingParametersList") is not IList { Count: 1 } ||
            source.DestinationSelector != null || source.MultiSelect) return Unsupported;
        string mode = modes[0]?.ToString() ?? string.Empty;
        switch (mode)
        {
            case "Self": desc.TargetMode = GizmoTargetMode.Immediate; break;
            case "Location": desc.TargetMode = GizmoTargetMode.TargetCell; break;
            case "Pawn":
            case "Humanlike": desc.TargetMode = GizmoTargetMode.TargetPawn; break;
            case "Thing": desc.TargetMode = GizmoTargetMode.TargetThing; break;
            default: return Unsupported;
        }
        if (Field(source, "currentTargetingIndex") is not -1) return RimText.Get("房主正在为该技能选择目标。");
        Type ability = source.GetType();
        const string baseType = "VEF.Abilities.Ability";
        if (command is not Command_Action { action: { } action } || action.Target != source ||
            action.Method.Name != "DoAction" || action.GetInvocationList().Length != 1 ||
            ability.GetMethod("CreateCastJob", [typeof(LocalTargetInfo)]) is not { } create ||
            ability.GetMethods().Any(m => m.Name is "DoAction" or "DoTargeting" or "CreateCastJob" or
                "PreCast" or "OrderForceTarget" or "ModifyTargets" && m.DeclaringType?.FullName != baseType))
            return Unsupported;

        // In particular AbilityExtension_ConfirmationMessage opens a modal in PreCast.
        if (ability.GetProperty("AbilityModExtensions")?.GetValue(source) is not IEnumerable extensions)
            return Incompatible;
        foreach (object ext in extensions)
            if (ext.GetType().Assembly != type.Assembly ||
                ext.GetType().GetMethod("PreCast")?.DeclaringType?.FullName != "VEF.Abilities.AbilityExtension_AbilityMod")
                return Unsupported;
        if (ability.GetProperty("Comp")?.GetValue(source) is not ThingComp comp || comp.parent != pawn ||
            comp.GetType().GetField("currentlyCasting") == null) return Incompatible;
        if (Field(source, "cooldown") is int until && until > Find.TickManager.TicksGame &&
            ability.GetMethod("GetCooldownForPawn", Type.EmptyTypes)?.Invoke(source, null) is int duration && duration > 0)
            desc.CooldownRemainingPct = Math.Clamp((float)(until - Find.TickManager.TicksGame) / duration, 0, 1);
        cast = new(source, mode, create, comp);
        return null;
    }

    internal static string? Execute(Pawn pawn, Command command, RemoteGizmoDescriptor desc, RemoteCommandPacket cmd)
    {
        if (cmd.Kind != RemoteCommandKind.TriggerGizmo || cmd.PawnIds.Count != 1 ||
            cmd.PawnIds[0] != pawn.thingIDNumber || !pawn.Spawned || pawn.Dead || pawn.Downed ||
            pawn.jobs == null || Replica.ReplicaClientManager.IsReplicaMap(pawn.Map)) return RimText.Get("技能施放者不可用。");
        if (desc.Disabled || command.Disabled || !command.Visible) return RimText.Get("技能当前不可用。");
        try
        {
            string? error = Inspect(pawn, command, desc, out var cast);
            if (error != null || cast == null || desc.GizmoKey != cmd.Label) return error ?? RimText.Get("技能已经变化，请重新选择。");
            var source = cast.Source;
            var enabled = source.GetType().GetMethod("IsEnabledForPawn", [typeof(string).MakeByRefType()]);
            if (enabled?.Invoke(source, [null]) is not true) return RimText.Get("技能冷却中或施放条件未满足。");
            var map = pawn.Map;
            LocalTargetInfo target;
            if (cast.Mode == "Self")
            {
                if (cmd.ClickedThingIds.Count != 0) return RimText.Get("此技能只能对自己施放。");
                target = new LocalTargetInfo(pawn);
            }
            else
            {
                if (cast.Mode == "Location")
                {
                    if (cmd.ClickedThingIds.Count != 0 || !float.IsFinite(cmd.ClickX) || !float.IsFinite(cmd.ClickZ) ||
                        cmd.ClickX < 0 || cmd.ClickZ < 0 || cmd.ClickX >= map.Size.x || cmd.ClickZ >= map.Size.z)
                        return RimText.Get("请选择有效的地图格。");
                    target = new LocalTargetInfo(new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ));
                }
                else
                {
                    if (cmd.ClickedThingIds is not [> 0]) return RimText.Get("请选择一个已同步的目标。");
                    var thing = map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == cmd.ClickedThingIds[0]);
                    if (thing == null || !thing.Spawned || thing.Map != map ||
                        (thing is Pawn) != (cast.Mode is "Pawn" or "Humanlike") ||
                        (cast.Mode == "Humanlike" && thing.def.race?.Humanlike != true))
                        return RimText.Get("所选技能目标已离开地图或类型不符。");
                    target = new LocalTargetInfo(thing);
                }
                if (!target.Cell.InBounds(map) || target.Cell.Fogged(map) ||
                    !source.targetParams.CanTarget(target.ToTargetInfo(map)) || !source.ValidateTarget(target, false))
                    return RimText.Get("技能目标无效，请检查射程、视线和目标类型。");
            }
            // VEF runs the normal Valid/PreCast checks and queues its own warmup job.
            // Directly calling Cast or StartAbilityJob would bypass those checks.
            var before = pawn.CurJob;
            try
            {
                cast.CreateJob.Invoke(source, [target]);
            }
            finally
            {
                // VEF decrements this on failed validation, even outside its targeter.
                if (Field(source, "currentTargetingIndex") is int index && index < -1)
                    source.GetType().GetField("currentTargetingIndex")!.SetValue(source, -1);
            }
            return pawn.CurJob != null && pawn.CurJob != before && ReferenceEquals(Field(cast.Comp, "currentlyCasting"), source)
                ? null : RimText.Get("VEF 未接受本次施放，请检查技能条件。");
        }
        catch
        {
            return Incompatible;
        }
    }
}
