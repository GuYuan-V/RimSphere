namespace RimSphere.Protocol;

public enum SelectionKind : byte { Thing, Zone, Plan }

// A host ID is authoritative. A cell is a lookup hint for static things and an anchor
// for zones/plans, whose replica-side IDs are allocated by the viewer's game.
public readonly record struct SelectionTarget(SelectionKind Kind, int ThingId, ushort X, ushort Z);

public sealed class CoopSelectionPacket : IPacket
{
    public const int MaxTargets = 64;
    public PacketType Type => PacketType.CoopSelection;
    public PacketChannel Channel => PacketChannel.Control;
    public string SettlementKey { get; set; } = string.Empty;
    public string SenderId { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public List<SelectionTarget> Targets { get; } = new();

    public void Write(BinaryPackWriter w)
    {
        if (Targets.Count > MaxTargets) throw new InvalidDataException("Too many selected objects.");
        w.WriteString(SettlementKey);
        w.WriteString(SenderId);
        w.WriteString(SenderName);
        w.WriteVarUInt32((uint)Targets.Count);
        foreach (var target in Targets)
        {
            w.WriteByte((byte)target.Kind);
            w.WriteVarInt32(target.ThingId);
            w.WriteUInt16(target.X);
            w.WriteUInt16(target.Z);
        }
    }

    public static CoopSelectionPacket Read(ref BinaryPackReader r)
    {
        var selection = new CoopSelectionPacket
        {
            SettlementKey = r.ReadString(), SenderId = r.ReadString(), SenderName = r.ReadString()
        };
        int count = r.ReadListCount();
        if (count > MaxTargets) throw new InvalidDataException("Too many selected objects.");
        for (int i = 0; i < count; i++)
        {
            var kind = (SelectionKind)r.ReadByte();
            int id = r.ReadVarInt32();
            if (!Enum.IsDefined(kind) || (kind == SelectionKind.Thing ? id <= 0 : id != 0))
                throw new InvalidDataException("Invalid selected object.");
            selection.Targets.Add(new(kind, id, r.ReadUInt16(), r.ReadUInt16()));
        }
        return selection;
    }
}
