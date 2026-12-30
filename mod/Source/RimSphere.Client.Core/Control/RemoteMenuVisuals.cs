using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Control;

// Reuse the local content database and mirrored things. No textures, arbitrary
// callbacks or client-supplied action indices are transported.
internal static class RemoteMenuVisuals
{
    private static readonly AccessTools.FieldRef<FloatMenuOption, ThingDef> ShownItem =
        AccessTools.FieldRefAccess<FloatMenuOption, ThingDef>("shownItem");
    private static readonly AccessTools.FieldRef<FloatMenuOption, Texture2D> Texture =
        AccessTools.FieldRefAccess<FloatMenuOption, Texture2D>("iconTex");

    internal static RemoteMenuOptionDto Capture(FloatMenuOption option, int target)
    {
        Color32 color = option.iconColor;
        var dto = new RemoteMenuOptionDto
        {
            Label = option.Label, Disabled = option.Disabled, TargetId = target,
            IconThingId = option.iconThing?.thingIDNumber ?? 0, IsGoto = option.isGoto,
            Priority = (int)option.Priority, Order = option.orderInPriority,
            IconColor = color.r << 24 | color.g << 16 | color.b << 8 | color.a
        };
        string def = ShownItem(option)?.defName ?? "";
        if (def.Length <= 512) dto.IconDef = def;
        if (Texture(option) is { } icon)
        {
            string path = RemoteGizmoIcons.Identify(icon);
            if (path.Length <= 512) dto.IconPath = path;
        }
        return dto;
    }

    internal static FloatMenuOption Make(RemoteMenuOptionDto dto, Action? action)
    {
        int c = dto.IconColor;
        Color color = new Color32((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c);
        var result = new FloatMenuOption(RimText.Received(dto.Label), action);
        if (dto.IconDef.Length > 0 && DefDatabase<ThingDef>.GetNamedSilentFail(dto.IconDef) is { } def)
            result = new FloatMenuOption(RimText.Received(dto.Label), action, def);
        else if (dto.IconPath.Length > 0 && RemoteGizmoIcons.TryResolve(dto.IconPath) is Texture2D icon)
            result = new FloatMenuOption(RimText.Received(dto.Label), action, icon, color);
        else if (ReplicaClientManager.TryResolveRemoteThing(dto.IconThingId > 0 ? dto.IconThingId : dto.TargetId,
                     out var thing) && thing.Spawned && thing.Map == Find.CurrentMap)
            result = new FloatMenuOption(RimText.Received(dto.Label), action, thing, color);
        if (action != null) result.Priority = (MenuOptionPriority)dto.Priority;
        result.orderInPriority = dto.Order;
        result.isGoto = dto.IsGoto;
        return result;
    }
}
