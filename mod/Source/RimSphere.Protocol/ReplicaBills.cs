namespace RimSphere.Protocol;

/// <summary>Independent worktables. An omitted table is unchanged, an explicit empty list clears one.</summary>
public sealed partial class ReplicaBills
{
    public const int MaxTables = 512;
    public const int MaxTableBytes = 48 * 1024;
    public const int MaxPageBytes = 72 * 1024;
    public const int MaxBills = 15;

    public sealed record Table(int ThingId, long Revision, string AcceptedRequest, byte[] Data)
    {
        public int SizeBound => Data.Length + 22 + AcceptedRequest.Length * 4;
        internal bool Valid => ThingId > 0 && Revision > 0 && AcceptedRequest.Length <= 64 &&
            Data.Length is > 0 and <= MaxTableBytes;
    }

    public List<Table> Tables { get; } = new();

    public static void Write(BinaryPackWriter w, ReplicaBills? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        if (value.Tables.Count > MaxTables) throw new InvalidDataException("Too many worktables.");
        int start = w.Length;
        w.WriteVarUInt32((uint)value.Tables.Count);
        foreach (var table in value.Tables)
        {
            if (!table.Valid) throw new InvalidDataException("Invalid worktable.");
            w.WriteVarInt32(table.ThingId);
            w.WriteVarInt64(table.Revision);
            w.WriteString(table.AcceptedRequest);
            w.WriteBytes(table.Data);
            if (w.Length - start > MaxPageBytes) throw new InvalidDataException("Worktable page too large.");
        }
    }

    public static ReplicaBills? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        int start = r.Remaining;
        int count = r.ReadListCount();
        if (count > MaxTables) throw new InvalidDataException("Too many worktables.");
        var packet = new ReplicaBills();
        var seen = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            var table = new Table(r.ReadVarInt32(), r.ReadVarInt64(), r.ReadString(), r.ReadBytes());
            if (!table.Valid || !seen.Add(table.ThingId) || start - r.Remaining > MaxPageBytes)
                throw new InvalidDataException("Invalid worktable page.");
            packet.Tables.Add(table);
        }
        return packet;
    }
}

/// <summary>One atomic, version-checked edit. Existing bills retain their host IDs.</summary>
public sealed class ReplicaBillEdit
{
    public int ThingId { get; init; }
    public long BaseRevision { get; init; }
    public byte[] Data { get; init; } = [];
    public bool Valid => ThingId > 0 && BaseRevision > 0 && Data.Length is > 0 and <= ReplicaBills.MaxTableBytes;

    // A duplicate acknowledgement is harmless. Any other delayed request must be based on
    // the exact current version to keep a stale list from overwriting another player's change.
    public enum Result { Apply, Duplicate, Outdated }
    public Result Check(ReplicaBills.Table current, string token) =>
        !Valid || ThingId != current.ThingId || string.IsNullOrEmpty(token) ? Result.Outdated :
        token == current.AcceptedRequest ? Result.Duplicate :
        BaseRevision == current.Revision ? Result.Apply : Result.Outdated;

    public static void Write(BinaryPackWriter w, ReplicaBillEdit? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        if (!value.Valid) throw new InvalidDataException("Invalid bill edit.");
        w.WriteVarInt32(value.ThingId);
        w.WriteVarInt64(value.BaseRevision);
        w.WriteBytes(value.Data);
    }

    public static ReplicaBillEdit? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var edit = new ReplicaBillEdit
        {
            ThingId = r.ReadVarInt32(), BaseRevision = r.ReadVarInt64(), Data = r.ReadBytes()
        };
        if (!edit.Valid) throw new InvalidDataException("Invalid bill edit.");
        return edit;
    }
}
