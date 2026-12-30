using System.Text;

namespace RimSphere.Protocol;

// v7 uses the existing bounded command and event envelopes. The relay only
// sees a schema key, never a CLR type, field, or method name to invoke.
public enum ModTarget : byte { Map = 1, Pawn, Building, Item, Plant, Global }

public static class ModSync
{
    public const int MaxBytes = 1024;
    public const int MaxGlobalBytes = 16384;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static bool Allowed(ColonyPermissionFlags rights, ModTarget kind) =>
        rights.HasFlag(ColonyPermissionFlags.View) && kind switch
        {
            ModTarget.Pawn => rights.CanControlHostPawns(),
            ModTarget.Building => rights.CanManageTurretsAndComponents(),
            ModTarget.Item or ModTarget.Plant => rights.CanManageBillsAndForbid(),
            ModTarget.Map => rights.CanManageTurretsAndComponents() && rights.CanControlHostPawns()
                && rights.CanManageBillsAndForbid(),
            ModTarget.Global => true,
            _ => false
        };

    private static bool Fields(ModTarget kind, int id, string defName, int slot, string schema, string value)
    {
        int maxBytes = kind == ModTarget.Global ? MaxGlobalBytes : MaxBytes;
        bool targetOk = kind switch
        {
            ModTarget.Map => id == 0 && defName == "Map",
            ModTarget.Global => id == 0 && defName == "Global" && slot == 0,
            _ => id > 0
        };
        if (!Enum.IsDefined(kind) || !targetOk ||
            defName is not { Length: > 0 and <= 256 } || defName.Any(char.IsControl) ||
            (uint)slot > ushort.MaxValue || schema is not { Length: > 0 and <= 128 } ||
            schema.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or ':')) ||
            value is null || value.Length > maxBytes) return false;
        try { return Utf8.GetByteCount(value) <= maxBytes; }
        catch (EncoderFallbackException) { return false; }
    }

    public static bool Valid(RemoteCommandPacket cmd) =>
        cmd.Kind == RemoteCommandKind.ModAction && cmd.ClickedThingIds.Count == 1 &&
        cmd.PawnIds.Count == 0 && cmd.PackedCells.Count == 0 &&
        Fields((ModTarget)cmd.Rotation, cmd.ClickedThingIds[0], cmd.DefName, cmd.IntValue, cmd.StuffDefName, cmd.Label);

    public static bool Valid(MapDeltaEvent ev) => ev.Kind == MapDeltaEventKind.ModState &&
        Fields((ModTarget)ev.Rotation, ev.ThingId, ev.DefName, ev.IntValue, ev.StuffDefName, ev.Label);

    public static RemoteCommandPacket Command(string settlementKey, ModTarget kind, int id, string defName,
        int slot, string schema, string value) => new()
    {
        Kind = RemoteCommandKind.ModAction, RequestId = "mod-" + Guid.NewGuid().ToString("N"),
        SettlementKey = settlementKey, Rotation = (byte)kind, ClickedThingIds = [id],
        DefName = defName, IntValue = slot, StuffDefName = schema, Label = value
    };

    public static MapDeltaEvent State(ModTarget kind, int id, string defName, int slot, string schema, string value) =>
        new() { Kind = MapDeltaEventKind.ModState, Rotation = (byte)kind, ThingId = id,
            DefName = defName, IntValue = slot, StuffDefName = schema, Label = value };
}
