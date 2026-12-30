using RimSphere.Client.Compat;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Control;

public static partial class RemoteControlClient
{
    // One targeting cursor for multiple identical buttons. Each pawn still
    // sends its own opaque key and passes the host's individual lock check.
    private sealed class ProjectedAttack : Command_Action
    {
        private readonly Pawn _pawn;
        private readonly RemoteGizmoDescriptor _desc;
        private readonly Action<float, float, int> _send;
        private readonly ThingWithComps? _owner;
        private readonly List<ProjectedAttack> _group = [];

        internal ProjectedAttack(Pawn pawn, RemoteGizmoDescriptor desc, Action<float, float, int> send)
        {
            _pawn = pawn;
            _desc = desc;
            _send = send;
            action = Pick;
            if (desc.IconPath.StartsWith("equipment:", StringComparison.Ordinal) &&
                pawn.equipment?.Primary is { } owner && owner.def.defName == desc.IconPath["equipment:".Length..])
                _owner = owner;
        }

        public override string TopRightLabel => _desc.TopRightLabel;

        public override void DrawIcon(Rect rect, Material buttonMat, GizmoRenderParms parms)
        {
            if (_owner is { Destroyed: false })
                Widgets.ThingIcon(rect, _owner, 1f, null, false, iconDrawScale * 0.85f, parms.lowLight);
            else base.DrawIcon(rect, buttonMat, parms);
        }

        public override bool GroupsWith(Gizmo other) => other is ProjectedAttack attack &&
            _desc.IconPath == attack._desc.IconPath && _desc.TargetMode == attack._desc.TargetMode &&
            base.GroupsWith(other);

        public override bool InheritInteractionsFrom(Gizmo other) => false;

        public override void ProcessGroupInput(Event ev, List<Gizmo> group)
        {
            foreach (var item in group)
                if (item is ProjectedAttack attack && attack != this && !attack.Disabled) _group.Add(attack);
        }

        private void Pick()
        {
            if (Disabled || !_pawn.Spawned || !ReplicaClientManager.CurrentReplica(_pawn.Map) ||
                WeaponCommands.AttackTargets(_desc.GizmoKey) is not { } parameters) return;
            _group.Clear();
            _group.Add(this);
            Find.Targeter.BeginTargeting(parameters, target =>
            {
                if (!target.IsValid || !ReplicaClientManager.CurrentReplica(Find.CurrentMap)) return;
                int id = 0;
                if (target.HasThing && (!target.Thing.Spawned || target.Thing.Map != Find.CurrentMap ||
                    !ReplicaClientManager.TryGetRemoteId(target.Thing, out id)))
                {
                    Messages.Message(RimText.Get("所选目标尚未同步，请重新选择。"), MessageTypeDefOf.RejectInput, false);
                    return;
                }
                foreach (var attack in _group)
                {
                    if (!Find.Selector.IsSelected(attack._pawn) || target.Thing == attack._pawn) continue;
                    attack._send(target.Cell.x + 0.5f, target.Cell.z + 0.5f, id);
                }
            });
        }
    }
}
