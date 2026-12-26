namespace RimSphere.Protocol;

[Flags]
public enum ReplicaResearchFlags : byte
{
    None = 0,
    Current = 1,
    CurrentKnowledge = 2,
    Finished = 4,
    CanStart = 8,
    Hidden = 16
}

public readonly record struct ReplicaResearchProject(
    string DefName, float Progress, int Techprints, ReplicaResearchFlags Flags);

/// <summary>
/// Full, sparse state. An omitted project is locked with zero progress. Def names
/// remain stable when clients load mod definitions in a different order.
/// </summary>
public sealed class ReplicaResearch
{
    public bool GravEngineInspected { get; set; }
    public List<string> VisibleTabs { get; } = new();
    public List<ReplicaResearchProject> Projects { get; } = new();

    public static void Write(BinaryPackWriter w, ReplicaResearch? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        w.WriteBool(value.GravEngineInspected);
        w.WriteList(value.VisibleTabs, static (bw, tab) => bw.WriteString(tab));
        w.WriteList(value.Projects, static (bw, project) =>
        {
            bw.WriteString(project.DefName);
            bw.WriteSingle(project.Progress);
            bw.WriteVarInt32(project.Techprints);
            bw.WriteByte((byte)project.Flags);
        });
    }

    public static ReplicaResearch? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var state = new ReplicaResearch { GravEngineInspected = r.ReadBool() };
        int tabs = r.ReadListCount();
        if (tabs > 1024) throw new InvalidDataException("Too many research tabs.");
        for (int i = 0; i < tabs; i++) state.VisibleTabs.Add(r.ReadString());
        int count = r.ReadListCount();
        if (count > 16384) throw new InvalidDataException("Too many research projects.");
        for (int i = 0; i < count; i++)
        {
            string def = r.ReadString();
            float points = r.ReadSingle();
            int prints = r.ReadVarInt32();
            var flags = (ReplicaResearchFlags)r.ReadByte();
            if (def.Length == 0 || !float.IsFinite(points) || points < 0 || prints < 0)
                throw new InvalidDataException("Invalid research project.");
            state.Projects.Add(new ReplicaResearchProject(def, points, prints, flags));
        }
        return state;
    }
}
