using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Compat;

internal static partial class WeaponCommands
{
    // Command_Target.action may enumerate the host's selection or open a second
    // targeter. Only the game's single-pawn attack equivalents are dispatched.
    internal static bool IsAttackCommand(Command_Target c) =>
        c.icon == TexCommand.AttackMelee || c.icon == TexCommand.SquadAttack;

    internal static bool IsAttackKey(string key) =>
        key.StartsWith("melee:", StringComparison.Ordinal) || key.StartsWith("weapon:", StringComparison.Ordinal);

    private static int TargetMask(TargetingParameters p) =>
        (p.canTargetLocations ? 1 : 0) | (p.canTargetPawns ? 2 : 0) |
        (p.canTargetBuildings ? 4 : 0) | (p.canTargetItems ? 8 : 0) |
        (p.canTargetPlants ? 16 : 0) | (p.canTargetFires ? 32 : 0) |
        (p.mapObjectTargetsMustBeAutoAttackable ? 64 : 0) | (p.canTargetCorpses ? 128 : 0);

    // The client uses category flags for picking only. The actual target rules,
    // including mod delegates, stay on the host and are checked again on click.
    internal static TargetingParameters? AttackTargets(string key)
    {
        if (key.StartsWith("melee:", StringComparison.Ordinal)) return TargetingParameters.ForAttackAny();
        if (!key.StartsWith("weapon:", StringComparison.Ordinal)) return null;
        var parts = key.Split(':', 4);
        if (parts.Length != 4 || !byte.TryParse(parts[2], out var mask)) return null;
        return new TargetingParameters
        {
            canTargetLocations = (mask & 1) != 0,
            canTargetPawns = (mask & 2) != 0,
            canTargetBuildings = (mask & 4) != 0,
            canTargetItems = (mask & 8) != 0,
            canTargetPlants = (mask & 16) != 0,
            canTargetFires = (mask & 32) != 0,
            mapObjectTargetsMustBeAutoAttackable = (mask & 64) != 0,
            canTargetCorpses = (mask & 128) != 0
        };
    }

    private static bool Equipped(Pawn pawn, Thing source) =>
        source == pawn || (source is ThingWithComps eq && pawn.equipment?.AllEquipmentListForReading.Contains(eq) == true) ||
        (source is Apparel item && pawn.apparel?.WornApparel.Contains(item) == true);

    private static bool DescribeAttack(Pawn pawn, Command c, RemoteGizmoDescriptor desc)
    {
        TargetingParameters? parameters;
        var primary = pawn.equipment?.Primary;
        if (c is Command_Target target && IsAttackCommand(target))
        {
            parameters = target.targetingParams;
            if (parameters == null) return BlockAttack(desc);
            desc.GizmoKey = c.icon == TexCommand.AttackMelee
                ? $"melee:{primary?.thingIDNumber ?? 0}"
                : $"weapon:squad:{TargetMask(parameters)}:{primary?.thingIDNumber ?? 0}";
        }
        else if (c is Command_VerbTarget { verb: { } verb } weapon)
        {
            parameters = verb.targetParams;
            var source = verb.EquipmentSource ?? weapon.ownerThing;
            if (parameters == null || verb.Caster != pawn || verb.verbProps == null ||
                verb.DestinationSelector != null || (source != null && !Equipped(pawn, source)) ||
                (weapon.ownerThing != null && !Equipped(pawn, weapon.ownerThing)) ||
                (!verb.IsMeleeAttack && !verb.verbProps.ai_IsWeapon && source?.def.IsWeapon != true &&
                 verb is not Verb_LaunchProjectile))
                return BlockAttack(desc);
            string kind = verb.IsMeleeAttack ? "melee" : "ranged";
            // Rebuilding this key from the current gizmo rejects delayed clicks
            // after a weapon swap, attack-mode change or a changed verb list.
            desc.GizmoKey = $"weapon:{kind}:{TargetMask(parameters)}:{source?.thingIDNumber ?? 0}:" +
                $"{verb.loadID}:{verb.GetType().FullName}:{desc.GizmoKey}";
            if (weapon.ownerThing is { } owner)
                desc.IconPath = "equipment:" + owner.def.defName;
        }
        else return BlockAttack(desc);
        desc.TargetMode = parameters.canTargetLocations ? GizmoTargetMode.TargetCell :
            TargetMask(parameters) is 2 or 66 ? GizmoTargetMode.TargetPawn : GizmoTargetMode.TargetThing;
        return true;
    }

    private static bool BlockAttack(RemoteGizmoDescriptor desc)
    {
        desc.Disabled = true;
        desc.DisabledReason = RimText.Get("这个指令需要额外操作，请由房主使用。");
        return true;
    }

    private static string? ExecuteAttack(Pawn pawn, Command c, RemoteGizmoDescriptor desc, RemoteCommandPacket cmd)
    {
        // ExecuteTriggerGizmo has already checked ownership, the host lock and
        // the freshly projected command key. Do not accept a verb or order by ID.
        if (cmd.Kind != RemoteCommandKind.TriggerGizmo || cmd.PawnIds.Count != 1 ||
            pawn.thingIDNumber != cmd.PawnIds[0] || !pawn.Spawned || pawn.Dead || pawn.Downed ||
            !pawn.Drafted || pawn.jobs == null || pawn.WorkTagIsDisabled(WorkTags.Violent) ||
            ReplicaClientManager.IsReplicaMap(pawn.Map) || !c.Visible || c.Disabled || desc.Disabled ||
            cmd.Label != desc.GizmoKey || cmd.IntValue != 0 || cmd.ClickedThingIds.Count > 1)
            return RimText.Get("小人当前无法攻击，请检查征召和武器状态。");

        Map map = pawn.Map;
        var weapon = c as Command_VerbTarget;
        var verb = weapon?.verb;
        var parameters = verb?.targetParams ?? (c as Command_Target)?.targetingParams;
        if (parameters == null || !float.IsFinite(cmd.ClickX) || !float.IsFinite(cmd.ClickZ) ||
            cmd.ClickX < 0 || cmd.ClickZ < 0 || cmd.ClickX >= map.Size.x || cmd.ClickZ >= map.Size.z)
            return RimText.Get("请在当前地图选择目标。");
        LocalTargetInfo target;
        if (cmd.ClickedThingIds.Count == 1)
        {
            int id = cmd.ClickedThingIds[0];
            if (id <= 0 || id == pawn.thingIDNumber ||
                map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == id) is not { Spawned: true } thing ||
                thing.Map != map || thing is Pawn { Dead: true })
                return RimText.Get("目标已离开或不可攻击。");
            target = new LocalTargetInfo(thing);
        }
        else
        {
            if (!parameters.canTargetLocations || verb?.IsMeleeAttack == true) return RimText.Get("请选择要攻击的对象。");
            target = new LocalTargetInfo(new IntVec3((int)cmd.ClickX, 0, (int)cmd.ClickZ));
        }
        if (!target.IsValid || !target.Cell.InBounds(map) || target.Cell.Fogged(map) ||
            !parameters.CanTarget(target.ToTargetInfo(map), verb) ||
            (pawn.IsColonyMechPlayerControlled && !MechanitorUtility.InMechanitorCommandRange(pawn, target)))
            return RimText.Get("无法攻击该目标，请重新选择。");

        var before = pawn.CurJob;
        int queued = pawn.jobs.jobQueue.Count;
        if (verb != null)
        {
            if (verb.Caster != pawn || (weapon!.requiresAvailableVerb && !verb.Available()) ||
                !verb.ValidateTarget(target, false) || (!verb.IsMeleeAttack && !verb.CanHitTarget(target)))
                return RimText.Get("武器无法瞄准，请检查射程、视线和弹药。");
            if (verb.IsMeleeAttack && FloatMenuUtility.GetMeleeAttackAction(pawn, target, out var failure) == null)
                return string.IsNullOrEmpty(failure) ? RimText.Get("无法靠近该目标。") : failure;
            // Use the equipped verb's own order hook. CE and other weapon mods
            // keep their jobs, ammunition, warm-up and projectile handling.
            verb.OrderForceTarget(target);
        }
        else if (c is Command_Target attack && IsAttackCommand(attack))
        {
            string reason;
            var order = c.icon == TexCommand.AttackMelee
                ? FloatMenuUtility.GetMeleeAttackAction(pawn, target, out reason)
                : FloatMenuUtility.GetAttackAction(pawn, target, out reason);
            if (order == null) return string.IsNullOrEmpty(reason) ? RimText.Get("当前无法攻击目标。") : reason;
            order();
        }
        else return RimText.Get("攻击方式已改变，请重新选择。");
        return (pawn.CurJob != null && (pawn.CurJob != before || pawn.CurJob.targetA == target)) ||
            pawn.jobs.jobQueue.Count > queued ? null : RimText.Get("小人未接受攻击指令。");
    }
}
