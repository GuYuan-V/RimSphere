namespace RimSphere.Protocol;

/// <summary>Host work settings and hourly schedules, keyed by remote pawn ID and defName.</summary>
public sealed class ReplicaWorkSchedule
{
    public const int MaxPawns = 512;
    public const int MaxWorkTypes = 512;
    public const int HoursPerDay = 24;
    public const byte Unavailable = byte.MaxValue;
    public const string ChangePriority = "SetNativePriority";
    public const string ChangeMode = "SetPriorityMode";
    public const string ChangeHours = "SetSchedule";

    public sealed record Row(int PawnId, bool Locked, byte[] Priorities, byte[] Hours);

    public bool ManualPriorities { get; init; }
    public List<string> WorkDefs { get; } = new();
    public List<string> TimeDefs { get; } = new();
    public List<Row> Rows { get; } = new();

    public static void Write(BinaryPackWriter w, ReplicaWorkSchedule? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        if (value.Rows.Count > MaxPawns || value.WorkDefs.Count > MaxWorkTypes || value.TimeDefs.Count > Unavailable)
            throw new InvalidDataException("Work schedule exceeds limits.");
        w.WriteBool(value.ManualPriorities);
        w.WriteList(value.WorkDefs, static (bw, name) => bw.WriteString(name));
        w.WriteList(value.TimeDefs, static (bw, name) => bw.WriteString(name));
        w.WriteVarUInt32((uint)value.Rows.Count);
        foreach (var row in value.Rows)
        {
            value.Validate(row);
            w.WriteVarInt32(row.PawnId);
            w.WriteBool(row.Locked);
            foreach (byte p in row.Priorities) w.WriteByte(p);
            foreach (byte t in row.Hours) w.WriteByte(t);
        }
    }

    public static ReplicaWorkSchedule? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var value = new ReplicaWorkSchedule { ManualPriorities = r.ReadBool() };
        ReadDefs(ref r, value.WorkDefs, MaxWorkTypes);
        ReadDefs(ref r, value.TimeDefs, Unavailable);
        int count = r.ReadListCount();
        if (count > MaxPawns) throw new InvalidDataException("Too many work schedules.");
        for (int i = 0; i < count; i++)
        {
            var row = new Row(r.ReadVarInt32(), r.ReadBool(), new byte[value.WorkDefs.Count], new byte[HoursPerDay]);
            for (int j = 0; j < row.Priorities.Length; j++) row.Priorities[j] = r.ReadByte();
            for (int j = 0; j < HoursPerDay; j++) row.Hours[j] = r.ReadByte();
            value.Validate(row);
            value.Rows.Add(row);
        }
        return value;
    }

    private static void ReadDefs(ref BinaryPackReader r, List<string> defs, int limit)
    {
        int count = r.ReadListCount();
        if (count > limit) throw new InvalidDataException("Too many work schedule definitions.");
        for (int i = 0; i < count; i++) defs.Add(r.ReadString());
    }

    private void Validate(Row row)
    {
        if (row.Priorities.Length != WorkDefs.Count || row.Hours.Length != HoursPerDay)
            throw new InvalidDataException("Wrong work schedule row size.");
        foreach (byte t in row.Hours)
            if (t != Unavailable && t >= TimeDefs.Count)
                throw new InvalidDataException("Unknown assignment index.");
    }
}
