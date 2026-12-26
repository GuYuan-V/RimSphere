namespace RimSphere.Protocol;

// Assignment persists while the owner is away. A sleeper can instead occupy a
// medical bed, a different bed, or no bed at all. Never infer one from the other.
public readonly record struct ReplicaBedOwner(int PawnId, string Label);
public sealed record ReplicaBed(int BedId, byte OwnerType, bool Medical, List<ReplicaBedOwner> Owners);
public readonly record struct ReplicaSleeper(
    int PawnId, int BedId, int Slot, byte Posture, byte Facing, bool Asleep, bool Awake);

public sealed class ReplicaSleep
{
    public const int MaxEntries = 8192;
    public const int MaxOwners = 64;
    public List<ReplicaBed> Beds { get; } = new();
    public List<ReplicaSleeper> Sleepers { get; } = new();

    public static void Write(BinaryPackWriter w, ReplicaSleep? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        w.WriteList(value.Beds, static (bw, bed) =>
        {
            bw.WriteVarInt32(bed.BedId);
            bw.WriteByte(bed.OwnerType);
            bw.WriteBool(bed.Medical);
            bw.WriteList(bed.Owners, static (b, owner) =>
            {
                b.WriteVarInt32(owner.PawnId);
                b.WriteString(owner.Label);
            });
        });
        w.WriteList(value.Sleepers, static (bw, p) =>
        {
            bw.WriteVarInt32(p.PawnId);
            bw.WriteVarInt32(p.BedId);
            bw.WriteVarInt32(p.Slot);
            bw.WriteByte(p.Posture);
            bw.WriteByte(p.Facing);
            bw.WriteBool(p.Asleep);
            bw.WriteBool(p.Awake);
        });
    }

    public static ReplicaSleep? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var state = new ReplicaSleep();
        int beds = r.ReadListCount();
        if (beds > MaxEntries) throw new InvalidDataException("Too many replica beds.");
        for (int i = 0; i < beds; i++)
        {
            int id = r.ReadVarInt32();
            byte type = r.ReadByte();
            bool medical = r.ReadBool();
            int count = r.ReadListCount();
            if (id <= 0 || type > 2 || count > MaxOwners)
                throw new InvalidDataException("Invalid replica bed.");
            var owners = new List<ReplicaBedOwner>(count);
            for (int j = 0; j < count; j++)
                owners.Add(new ReplicaBedOwner(r.ReadVarInt32(), r.ReadString()));
            state.Beds.Add(new ReplicaBed(id, type, medical, owners));
        }
        int sleepers = r.ReadListCount();
        if (sleepers > MaxEntries) throw new InvalidDataException("Too many replica sleepers.");
        for (int i = 0; i < sleepers; i++)
        {
            var p = new ReplicaSleeper(r.ReadVarInt32(), r.ReadVarInt32(), r.ReadVarInt32(),
                r.ReadByte(), r.ReadByte(), r.ReadBool(), r.ReadBool());
            if (p.PawnId <= 0 || p.BedId < 0 || p.Slot < -1 || p.Facing > 3 ||
                p.Posture is not (0 or 1 or 3 or 5 or 7))
                throw new InvalidDataException("Invalid resting pawn.");
            state.Sleepers.Add(p);
        }
        return state;
    }
}
