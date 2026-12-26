namespace RimSphere.Protocol;

public sealed record ReplicaPlan(string Key, string ColorDef, string Label, bool Hidden, int[] Cells);

/// <summary>RimWorld 1.7 plan groups, with sorted map indices delta-encoded on the wire.</summary>
public sealed class ReplicaPlans
{
    public const int MaxPlans = 8192;
    public const int MaxCells = 1024 * 1024;
    public List<ReplicaPlan> Groups { get; } = new();

    public static void Write(BinaryPackWriter w, ReplicaPlans? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        if (value.Groups.Count > MaxPlans) throw new InvalidDataException("Too many plans.");
        w.WriteVarUInt32((uint)value.Groups.Count);
        int remaining = MaxCells;
        foreach (var group in value.Groups)
        {
            if ((remaining -= group.Cells.Length) < 0) throw new InvalidDataException("Too many plan cells.");
            w.WriteString(group.Key);
            w.WriteString(group.ColorDef);
            w.WriteString(group.Label);
            w.WriteBool(group.Hidden);
            w.WriteVarUInt32((uint)group.Cells.Length);
            int prev = -1;
            foreach (int cell in group.Cells)
            {
                if (cell <= prev || cell >= MaxCells) throw new InvalidDataException("Invalid plan cell order.");
                w.WriteVarUInt32((uint)(cell - prev));
                prev = cell;
            }
        }
    }

    public static ReplicaPlans? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var value = new ReplicaPlans();
        int count = r.ReadListCount();
        if (count > MaxPlans) throw new InvalidDataException("Too many plans.");
        int remaining = MaxCells;
        for (int i = 0; i < count; i++)
        {
            string key = r.ReadString(), color = r.ReadString(), label = r.ReadString();
            bool hidden = r.ReadBool();
            int length = r.ReadListCount();
            if ((remaining -= length) < 0) throw new InvalidDataException("Too many plan cells.");
            int[] cells = new int[length];
            int prev = -1;
            for (int j = 0; j < length; j++)
            {
                uint step = r.ReadVarUInt32();
                if (step == 0 || step > MaxCells - 1 - prev) throw new InvalidDataException("Invalid plan cell index.");
                cells[j] = prev += (int)step;
            }
            value.Groups.Add(new(key, color, label, hidden, cells));
        }
        return value;
    }
}
