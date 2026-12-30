namespace RimSphere.Protocol;

[Flags]
public enum ReplicaEnvironmentFlags : byte
{
    None = 0,
    GasFull = 1,
    GasDelta = 2,
    SnowFull = 4,
    SnowDelta = 8,
    SandFull = 16,
    SandDelta = 32,
    PollutionFull = 64,
    PollutionDelta = 128
}

[Flags]
public enum ReplicaEnvironmentFlags2 : byte
{
    None = 0,
    HasConditions = 1,
    HasMapComponents = 2,
    HasFlecks = 4,
    HasVisualThings = 8,
    HasVisualRemovals = 16,
    VisualFull = 32,
    HasModStateComponents = 64
}

[Flags]
public enum ReplicaVisualThingFlags : byte
{
    None = 0,
    HasColor = 1,
    OrbitalBeam = 2,
    Skyfaller = 4
}

public readonly record struct ReplicaVisualThing(
    int ThingId,
    string DefName,
    float X,
    float Z,
    float Width,
    float Height,
    float Rotation,
    uint ColorRgba,
    ReplicaVisualThingFlags Flags);

public readonly record struct GasCell(int Cell, uint Packed);
public readonly record struct DepthCell(int Cell, byte Level);
public readonly record struct PollutionCell(int Cell, bool Polluted);
public sealed record ReplicaGameCondition(string DefName, int TicksLeft, bool Permanent);
public sealed record ReplicaModMapComponent(string TypeName, string XmlPayload);
public readonly record struct ReplicaFleckEvent(
    string DefName,
    float X,
    float Z,
    float Scale,
    float Rotation,
    float VelocityAngle,
    float VelocitySpeed,
    uint ColorRgba);

/// <summary>
/// Optional visual-environment sync section appended with a 2-byte magic marker so older
/// snapshots/frames and WalkRoute (0x71) / ThreatForecast (0x76) remain unaffected.
/// Covers GasGrid (BlindSmoke, ToxGas, RotStink, DeadlifeDust), SnowGrid, SandGrid,
/// PollutionGrid, and active GameConditions.
/// </summary>
public sealed class ReplicaEnvironment
{
    public const int MaxCells = 262144;
    public const int MaxGasFull = 65536;
    public const int MaxGasDelta = 8192;
    public const int MaxDepthDelta = 4096;
    public const int MaxPollutionDelta = 4096;
    public const int MaxConditions = 32;
    public const int MaxMapComponents = 16;
    public const int MaxMapComponentXmlLength = 16384;
    public const int MaxModStateComponents = 8;
    public const int MaxModStateXmlLength = 24576;
    public const int MaxFlecks = 32;
    public const int MaxVisualThings = 48;
    public const int MaxVisualRemovals = 64;
    public const int MaxDefNameLength = 256;

    /// <summary>
    /// Quantize an 8-bit gas channel into 9 centered visual levels (0 stays 0) so thin cells
    /// don't bias upward and fade speed matches the host without churning every diffusion tick.
    /// </summary>
    public static byte QuantizeGasChannel(byte b) =>
        b == 0 ? (byte)0
        : b < 16 ? (byte)8
        : b >= 240 ? (byte)255
        : (byte)((b + 16) & 0xE0);

    public static uint QuantizeGas(uint packed)
    {
        if (packed == 0) return 0;
        uint s = QuantizeGasChannel((byte)(packed & 0xFFu));
        uint t = QuantizeGasChannel((byte)((packed >> 8) & 0xFFu));
        uint r = QuantizeGasChannel((byte)((packed >> 16) & 0xFFu));
        uint d = QuantizeGasChannel((byte)((packed >> 24) & 0xFFu));
        return s | (t << 8) | (r << 16) | (d << 24);
    }

    private const byte Marker0 = 0x7B;
    private const byte Marker1 = 0xE5;

    public ReplicaEnvironmentFlags Flags { get; set; }
    public ReplicaEnvironmentFlags2 Flags2 { get; set; }
    public List<GasCell> GasCells { get; } = [];
    public byte[] SnowFullGrid { get; set; } = [];
    public List<DepthCell> SnowDeltas { get; } = [];
    public byte[] SandFullGrid { get; set; } = [];
    public List<DepthCell> SandDeltas { get; } = [];
    public byte[] PollutionFullMask { get; set; } = [];
    public List<PollutionCell> PollutionDeltas { get; } = [];
    public List<ReplicaGameCondition> Conditions { get; } = [];
    public List<ReplicaModMapComponent> MapComponents { get; } = [];
    public List<ReplicaModMapComponent> ModStateComponents { get; } = [];
    public List<ReplicaFleckEvent> Flecks { get; } = [];
    public List<ReplicaVisualThing> VisualThings { get; } = [];
    public List<int> RemovedVisualIds { get; } = [];

    public bool IsEmpty => Flags == ReplicaEnvironmentFlags.None && Flags2 == ReplicaEnvironmentFlags2.None;

    private static void Validate(bool ok, string msg)
    {
        if (!ok) throw new InvalidDataException(msg);
    }

    // Encode environmental changes independently of pawn motion.
    internal void WriteTail(BinaryPackWriter w, int limit)
    {
        if (IsEmpty) return;
        int start = w.Length;
        w.WriteByte(Marker0);
        w.WriteByte(Marker1);
        w.WriteByte((byte)Flags);
        w.WriteByte((byte)Flags2);

        bool gasFull = (Flags & ReplicaEnvironmentFlags.GasFull) != 0;
        bool gasDelta = (Flags & ReplicaEnvironmentFlags.GasDelta) != 0;
        if (gasFull || gasDelta)
        {
            Validate(!(gasFull && gasDelta), "Cannot set both GasFull and GasDelta.");
            int max = gasFull ? MaxGasFull : MaxGasDelta;
            Validate(GasCells.Count <= max, "Too many gas cells.");
            var sorted = IsSorted(GasCells) ? GasCells : GasCells.OrderBy(c => c.Cell).ToList();
            w.WriteVarUInt32((uint)sorted.Count);
            int prev = 0;
            for (int i = 0; i < sorted.Count; i++)
            {
                var gc = sorted[i];
                Validate(gc.Cell >= 0 && gc.Cell < MaxCells && (i == 0 || gc.Cell > prev), "Invalid gas cell index.");
                w.WriteVarUInt32((uint)(i == 0 ? gc.Cell : gc.Cell - prev));
                w.WriteInt32(unchecked((int)gc.Packed));
                prev = gc.Cell;
            }
        }

        if ((Flags & ReplicaEnvironmentFlags.SnowFull) != 0)
        {
            Validate(SnowFullGrid.Length <= MaxCells, "Oversized snow grid.");
            GridRleCodec.WriteByteRle(w, SnowFullGrid);
        }
        else if ((Flags & ReplicaEnvironmentFlags.SnowDelta) != 0)
        {
            WriteDepthDeltas(w, SnowDeltas);
        }

        if ((Flags & ReplicaEnvironmentFlags.SandFull) != 0)
        {
            Validate(SandFullGrid.Length <= MaxCells, "Oversized sand grid.");
            GridRleCodec.WriteByteRle(w, SandFullGrid);
        }
        else if ((Flags & ReplicaEnvironmentFlags.SandDelta) != 0)
        {
            WriteDepthDeltas(w, SandDeltas);
        }

        if ((Flags & ReplicaEnvironmentFlags.PollutionFull) != 0)
        {
            Validate(PollutionFullMask.Length <= (MaxCells + 7) / 8, "Oversized pollution mask.");
            GridRleCodec.WriteByteRle(w, PollutionFullMask);
        }
        else if ((Flags & ReplicaEnvironmentFlags.PollutionDelta) != 0)
        {
            Validate(PollutionDeltas.Count <= MaxPollutionDelta, "Too many pollution deltas.");
            var sorted = IsSorted(PollutionDeltas) ? PollutionDeltas : PollutionDeltas.OrderBy(c => c.Cell).ToList();
            w.WriteVarUInt32((uint)sorted.Count);
            int prev = 0;
            for (int i = 0; i < sorted.Count; i++)
            {
                var pc = sorted[i];
                Validate(pc.Cell >= 0 && pc.Cell < MaxCells && (i == 0 || pc.Cell > prev), "Invalid pollution cell index.");
                w.WriteVarUInt32((uint)(i == 0 ? pc.Cell : pc.Cell - prev));
                w.WriteBool(pc.Polluted);
                prev = pc.Cell;
            }
        }

        if ((Flags2 & ReplicaEnvironmentFlags2.HasConditions) != 0)
        {
            Validate(Conditions.Count <= MaxConditions, "Too many game conditions.");
            w.WriteVarUInt32((uint)Conditions.Count);
            foreach (var c in Conditions)
            {
                Validate(c.DefName is { Length: > 0 and <= MaxDefNameLength }, "Invalid game condition defName.");
                w.WriteString(c.DefName);
                w.WriteVarInt32(Math.Max(0, c.TicksLeft));
                w.WriteBool(c.Permanent);
            }
        }

        if ((Flags2 & ReplicaEnvironmentFlags2.HasMapComponents) != 0)
        {
            Validate(MapComponents.Count <= MaxMapComponents, "Too many map components.");
            w.WriteVarUInt32((uint)MapComponents.Count);
            foreach (var mc in MapComponents)
            {
                Validate(mc.TypeName is { Length: > 0 and <= MaxDefNameLength }, "Invalid map component typeName.");
                Validate(mc.XmlPayload is { Length: > 0 and <= MaxMapComponentXmlLength }, "Invalid map component XML length.");
                w.WriteString(mc.TypeName);
                w.WriteString(mc.XmlPayload);
            }
        }

        if ((Flags2 & ReplicaEnvironmentFlags2.HasFlecks) != 0)
        {
            Validate(Flecks.Count <= MaxFlecks, "Too many flecks.");
            w.WriteVarUInt32((uint)Flecks.Count);
            foreach (var f in Flecks)
            {
                Validate(f.DefName is { Length: > 0 and <= MaxDefNameLength }, "Invalid fleck defName.");
                w.WriteString(f.DefName);
                ushort qx = (ushort)Math.Clamp((int)MathF.Round(f.X * 64f), 0, 65535);
                ushort qz = (ushort)Math.Clamp((int)MathF.Round(f.Z * 64f), 0, 65535);
                ushort qs = (ushort)Math.Clamp((int)MathF.Round(Math.Max(0f, f.Scale) * 100f), 0, 65535);
                byte qRot = (byte)(Math.Clamp((int)MathF.Round(((f.Rotation % 360f) + 360f) % 360f * (256f / 360f)), 0, 255));
                byte qVelA = (byte)(Math.Clamp((int)MathF.Round(((f.VelocityAngle % 360f) + 360f) % 360f * (256f / 360f)), 0, 255));
                byte qVelS = (byte)Math.Clamp((int)MathF.Round(Math.Max(0f, f.VelocitySpeed) * 10f), 0, 255);
                w.WriteUInt16(qx);
                w.WriteUInt16(qz);
                w.WriteUInt16(qs);
                w.WriteByte(qRot);
                w.WriteByte(qVelA);
                w.WriteByte(qVelS);
                w.WriteInt32(unchecked((int)f.ColorRgba));
            }
        }

        if ((Flags2 & ReplicaEnvironmentFlags2.HasVisualThings) != 0)
        {
            Validate(VisualThings.Count <= MaxVisualThings, "Too many visual things.");
            var defTable = new List<string>(Math.Min(VisualThings.Count, MaxVisualThings));
            var defIndexMap = new Dictionary<string, byte>(StringComparer.Ordinal);
            for (int i = 0; i < VisualThings.Count; i++)
            {
                string defName = VisualThings[i].DefName;
                Validate(defName is { Length: > 0 and <= MaxDefNameLength }, "Invalid visual thing defName.");
                if (!defIndexMap.ContainsKey(defName))
                {
                    defIndexMap[defName] = (byte)defTable.Count;
                    defTable.Add(defName);
                }
            }
            w.WriteVarUInt32((uint)defTable.Count);
            for (int i = 0; i < defTable.Count; i++)
                w.WriteString(defTable[i]);

            w.WriteVarUInt32((uint)VisualThings.Count);
            for (int i = 0; i < VisualThings.Count; i++)
            {
                var vt = VisualThings[i];
                byte defIdx = defIndexMap[vt.DefName];
                byte r = (byte)((vt.ColorRgba >> 24) & 0xFFu);
                byte g = (byte)((vt.ColorRgba >> 16) & 0xFFu);
                byte b = (byte)((vt.ColorRgba >> 8) & 0xFFu);
                byte a = (byte)(vt.ColorRgba & 0xFFu);
                var wireFlags = vt.Flags & ~ReplicaVisualThingFlags.HasColor;
                if (r != 255 || g != 255 || b != 255)
                    wireFlags |= ReplicaVisualThingFlags.HasColor;

                w.WriteVarInt32(vt.ThingId);
                w.WriteByte(defIdx);
                w.WriteByte((byte)wireFlags);
                w.WriteUInt16((ushort)Math.Clamp((int)MathF.Round(vt.X * 64f), 0, 65535));
                w.WriteUInt16((ushort)Math.Clamp((int)MathF.Round(vt.Z * 64f), 0, 65535));
                w.WriteUInt16((ushort)Math.Clamp((int)MathF.Round(Math.Max(0f, vt.Width) * 64f), 0, 65535));
                w.WriteUInt16((ushort)Math.Clamp((int)MathF.Round(Math.Max(0f, vt.Height) * 64f), 0, 65535));
                w.WriteByte((byte)Math.Clamp((int)MathF.Round((((vt.Rotation % 360f) + 360f) % 360f) * (256f / 360f)), 0, 255));
                w.WriteByte(a);
                if ((wireFlags & ReplicaVisualThingFlags.HasColor) != 0)
                {
                    w.WriteByte(r);
                    w.WriteByte(g);
                    w.WriteByte(b);
                }
            }
        }

        if ((Flags2 & ReplicaEnvironmentFlags2.HasVisualRemovals) != 0)
        {
            Validate(RemovedVisualIds.Count <= MaxVisualRemovals, "Too many visual removals.");
            w.WriteVarUInt32((uint)RemovedVisualIds.Count);
            for (int i = 0; i < RemovedVisualIds.Count; i++)
                w.WriteVarInt32(RemovedVisualIds[i]);
        }

        if ((Flags2 & ReplicaEnvironmentFlags2.HasModStateComponents) != 0)
        {
            Validate(ModStateComponents.Count <= MaxModStateComponents, "Too many mod state components.");
            w.WriteVarUInt32((uint)ModStateComponents.Count);
            foreach (var mc in ModStateComponents)
            {
                Validate(mc.TypeName is { Length: > 0 and <= MaxDefNameLength }, "Invalid mod state component typeName.");
                Validate(mc.XmlPayload is { Length: > 0 and <= MaxModStateXmlLength }, "Invalid mod state component XML length.");
                w.WriteString(mc.TypeName);
                w.WriteString(mc.XmlPayload);
            }
        }

        if (w.Length > limit)
            w.Rewind(start);
    }

    // Validate section sizes before allocating rows.
    internal static ReplicaEnvironment? ReadTail(ref BinaryPackReader r)
    {
        var probe = r;
        if (probe.Remaining < 4 || probe.ReadByte() != Marker0 || probe.ReadByte() != Marker1)
            return null;

        var env = new ReplicaEnvironment
        {
            Flags = (ReplicaEnvironmentFlags)probe.ReadByte(),
            Flags2 = (ReplicaEnvironmentFlags2)probe.ReadByte()
        };

        bool gasFull = (env.Flags & ReplicaEnvironmentFlags.GasFull) != 0;
        bool gasDelta = (env.Flags & ReplicaEnvironmentFlags.GasDelta) != 0;
        if (gasFull || gasDelta)
        {
            Validate(!(gasFull && gasDelta), "Cannot set both GasFull and GasDelta.");
            int max = gasFull ? MaxGasFull : MaxGasDelta;
            int count = (int)probe.ReadVarUInt32();
            Validate(count >= 0 && count <= max, "Too many gas cells.");
            int prev = 0;
            for (int i = 0; i < count; i++)
            {
                int delta = (int)probe.ReadVarUInt32();
                int cell = i == 0 ? delta : checked(prev + delta);
                Validate(cell >= 0 && cell < MaxCells && (i == 0 || cell > prev), "Invalid gas cell index.");
                uint packed = unchecked((uint)probe.ReadInt32());
                env.GasCells.Add(new GasCell(cell, packed));
                prev = cell;
            }
        }

        if ((env.Flags & ReplicaEnvironmentFlags.SnowFull) != 0)
            env.SnowFullGrid = GridRleCodec.ReadByteRle(ref probe);
        else if ((env.Flags & ReplicaEnvironmentFlags.SnowDelta) != 0)
            ReadDepthDeltas(ref probe, env.SnowDeltas);

        if ((env.Flags & ReplicaEnvironmentFlags.SandFull) != 0)
            env.SandFullGrid = GridRleCodec.ReadByteRle(ref probe);
        else if ((env.Flags & ReplicaEnvironmentFlags.SandDelta) != 0)
            ReadDepthDeltas(ref probe, env.SandDeltas);

        if ((env.Flags & ReplicaEnvironmentFlags.PollutionFull) != 0)
            env.PollutionFullMask = GridRleCodec.ReadByteRle(ref probe);
        else if ((env.Flags & ReplicaEnvironmentFlags.PollutionDelta) != 0)
        {
            int count = (int)probe.ReadVarUInt32();
            Validate(count >= 0 && count <= MaxPollutionDelta, "Too many pollution deltas.");
            int prev = 0;
            for (int i = 0; i < count; i++)
            {
                int delta = (int)probe.ReadVarUInt32();
                int cell = i == 0 ? delta : checked(prev + delta);
                Validate(cell >= 0 && cell < MaxCells && (i == 0 || cell > prev), "Invalid pollution cell index.");
                env.PollutionDeltas.Add(new PollutionCell(cell, probe.ReadBool()));
                prev = cell;
            }
        }

        if ((env.Flags2 & ReplicaEnvironmentFlags2.HasConditions) != 0)
        {
            int count = (int)probe.ReadVarUInt32();
            Validate(count >= 0 && count <= MaxConditions, "Too many game conditions.");
            for (int i = 0; i < count; i++)
            {
                string def = probe.ReadString();
                Validate(def.Length is > 0 and <= MaxDefNameLength, "Invalid game condition defName.");
                int ticks = Math.Max(0, probe.ReadVarInt32());
                bool perm = probe.ReadBool();
                env.Conditions.Add(new ReplicaGameCondition(def, ticks, perm));
            }
        }

        if ((env.Flags2 & ReplicaEnvironmentFlags2.HasMapComponents) != 0)
        {
            int count = (int)probe.ReadVarUInt32();
            Validate(count >= 0 && count <= MaxMapComponents, "Too many map components.");
            for (int i = 0; i < count; i++)
            {
                string typeName = probe.ReadString();
                string xml = probe.ReadString();
                Validate(typeName.Length is > 0 and <= MaxDefNameLength, "Invalid map component typeName.");
                Validate(xml.Length is > 0 and <= MaxMapComponentXmlLength, "Invalid map component XML length.");
                env.MapComponents.Add(new ReplicaModMapComponent(typeName, xml));
            }
        }

        if ((env.Flags2 & ReplicaEnvironmentFlags2.HasFlecks) != 0)
        {
            int count = (int)probe.ReadVarUInt32();
            Validate(count >= 0 && count <= MaxFlecks, "Too many flecks.");
            for (int i = 0; i < count; i++)
            {
                string def = probe.ReadString();
                Validate(def.Length is > 0 and <= MaxDefNameLength, "Invalid fleck defName.");
                float x = probe.ReadUInt16() / 64f;
                float z = probe.ReadUInt16() / 64f;
                float scale = probe.ReadUInt16() / 100f;
                float rot = probe.ReadByte() * (360f / 256f);
                float velA = probe.ReadByte() * (360f / 256f);
                float velS = probe.ReadByte() / 10f;
                uint colorRgba = unchecked((uint)probe.ReadInt32());
                env.Flecks.Add(new ReplicaFleckEvent(def, x, z, scale, rot, velA, velS, colorRgba));
            }
        }

        if ((env.Flags2 & ReplicaEnvironmentFlags2.HasVisualThings) != 0)
        {
            int defCount = (int)probe.ReadVarUInt32();
            Validate(defCount >= 0 && defCount <= MaxVisualThings, "Too many visual thing defs.");
            var defTable = new List<string>(defCount);
            for (int i = 0; i < defCount; i++)
            {
                string def = probe.ReadString();
                Validate(def.Length is > 0 and <= MaxDefNameLength, "Invalid visual thing defName.");
                defTable.Add(def);
            }
            int count = (int)probe.ReadVarUInt32();
            Validate(count >= 0 && count <= MaxVisualThings, "Too many visual things.");
            for (int i = 0; i < count; i++)
            {
                int thingId = probe.ReadVarInt32();
                byte defIdx = probe.ReadByte();
                Validate(defIdx < defTable.Count, "Invalid visual thing def index.");
                var wireFlags = (ReplicaVisualThingFlags)probe.ReadByte();
                float x = probe.ReadUInt16() / 64f;
                float z = probe.ReadUInt16() / 64f;
                float w = probe.ReadUInt16() / 64f;
                float h = probe.ReadUInt16() / 64f;
                float rot = probe.ReadByte() * (360f / 256f);
                byte ca = probe.ReadByte();
                byte cr = 255, cg = 255, cb = 255;
                if ((wireFlags & ReplicaVisualThingFlags.HasColor) != 0)
                {
                    cr = probe.ReadByte();
                    cg = probe.ReadByte();
                    cb = probe.ReadByte();
                }
                uint colorRgba = ((uint)cr << 24) | ((uint)cg << 16) | ((uint)cb << 8) | ca;
                env.VisualThings.Add(new ReplicaVisualThing(thingId, defTable[defIdx], x, z, w, h, rot, colorRgba, wireFlags));
            }
        }

        if ((env.Flags2 & ReplicaEnvironmentFlags2.HasVisualRemovals) != 0)
        {
            int count = (int)probe.ReadVarUInt32();
            Validate(count >= 0 && count <= MaxVisualRemovals, "Too many visual removals.");
            for (int i = 0; i < count; i++)
                env.RemovedVisualIds.Add(probe.ReadVarInt32());
        }

        if ((env.Flags2 & ReplicaEnvironmentFlags2.HasModStateComponents) != 0)
        {
            int count = (int)probe.ReadVarUInt32();
            Validate(count >= 0 && count <= MaxModStateComponents, "Too many mod state components.");
            for (int i = 0; i < count; i++)
            {
                string typeName = probe.ReadString();
                string xml = probe.ReadString();
                Validate(typeName.Length is > 0 and <= MaxDefNameLength, "Invalid mod state component typeName.");
                Validate(xml.Length is > 0 and <= MaxModStateXmlLength, "Invalid mod state component XML length.");
                env.ModStateComponents.Add(new ReplicaModMapComponent(typeName, xml));
            }
        }

        r = probe;
        return env;
    }

    // Carry forward unchanged regions between samples.
    internal static ReplicaEnvironment? Merge(ReplicaEnvironment? prior, ReplicaEnvironment? next, bool playback = false)
    {
        if (prior == null || prior.IsEmpty) return next;
        if (next == null || next.IsEmpty) return prior;

        var merged = new ReplicaEnvironment();

        // Gas
        bool pGasFull = (prior.Flags & ReplicaEnvironmentFlags.GasFull) != 0;
        bool pGasDelta = (prior.Flags & ReplicaEnvironmentFlags.GasDelta) != 0;
        bool nGasFull = (next.Flags & ReplicaEnvironmentFlags.GasFull) != 0;
        bool nGasDelta = (next.Flags & ReplicaEnvironmentFlags.GasDelta) != 0;
        if (nGasFull)
        {
            merged.Flags |= ReplicaEnvironmentFlags.GasFull;
            merged.GasCells.AddRange(next.GasCells);
        }
        else if (pGasFull && nGasDelta)
        {
            merged.Flags |= ReplicaEnvironmentFlags.GasFull;
            var map = new Dictionary<int, uint>(prior.GasCells.Count + next.GasCells.Count);
            foreach (var gc in prior.GasCells) map[gc.Cell] = gc.Packed;
            foreach (var gc in next.GasCells)
            {
                if (gc.Packed == 0) map.Remove(gc.Cell);
                else map[gc.Cell] = gc.Packed;
            }
            foreach (var kv in map.OrderBy(k => k.Key).Take(MaxGasFull))
                merged.GasCells.Add(new GasCell(kv.Key, kv.Value));
        }
        else if (pGasFull)
        {
            merged.Flags |= ReplicaEnvironmentFlags.GasFull;
            merged.GasCells.AddRange(prior.GasCells);
        }
        else if (pGasDelta || nGasDelta)
        {
            merged.Flags |= ReplicaEnvironmentFlags.GasDelta;
            var map = new Dictionary<int, uint>(prior.GasCells.Count + next.GasCells.Count);
            foreach (var gc in prior.GasCells) map[gc.Cell] = gc.Packed;
            foreach (var gc in next.GasCells) map[gc.Cell] = gc.Packed;
            foreach (var kv in map.OrderBy(k => k.Key).Take(MaxGasDelta))
                merged.GasCells.Add(new GasCell(kv.Key, kv.Value));
        }

        // Snow
        MergeDepth(
            (prior.Flags & ReplicaEnvironmentFlags.SnowFull) != 0, prior.SnowFullGrid,
            (prior.Flags & ReplicaEnvironmentFlags.SnowDelta) != 0, prior.SnowDeltas,
            (next.Flags & ReplicaEnvironmentFlags.SnowFull) != 0, next.SnowFullGrid,
            (next.Flags & ReplicaEnvironmentFlags.SnowDelta) != 0, next.SnowDeltas,
            ReplicaEnvironmentFlags.SnowFull, ReplicaEnvironmentFlags.SnowDelta,
            merged, static (m, g) => m.SnowFullGrid = g, static m => m.SnowDeltas);

        // Sand
        MergeDepth(
            (prior.Flags & ReplicaEnvironmentFlags.SandFull) != 0, prior.SandFullGrid,
            (prior.Flags & ReplicaEnvironmentFlags.SandDelta) != 0, prior.SandDeltas,
            (next.Flags & ReplicaEnvironmentFlags.SandFull) != 0, next.SandFullGrid,
            (next.Flags & ReplicaEnvironmentFlags.SandDelta) != 0, next.SandDeltas,
            ReplicaEnvironmentFlags.SandFull, ReplicaEnvironmentFlags.SandDelta,
            merged, static (m, g) => m.SandFullGrid = g, static m => m.SandDeltas);

        // Pollution
        bool pPolFull = (prior.Flags & ReplicaEnvironmentFlags.PollutionFull) != 0;
        bool pPolDelta = (prior.Flags & ReplicaEnvironmentFlags.PollutionDelta) != 0;
        bool nPolFull = (next.Flags & ReplicaEnvironmentFlags.PollutionFull) != 0;
        bool nPolDelta = (next.Flags & ReplicaEnvironmentFlags.PollutionDelta) != 0;
        if (nPolFull)
        {
            merged.Flags |= ReplicaEnvironmentFlags.PollutionFull;
            merged.PollutionFullMask = (byte[])next.PollutionFullMask.Clone();
        }
        else if (pPolFull && nPolDelta)
        {
            merged.Flags |= ReplicaEnvironmentFlags.PollutionFull;
            var mask = (byte[])prior.PollutionFullMask.Clone();
            foreach (var pc in next.PollutionDeltas)
            {
                int byteIdx = pc.Cell >> 3;
                if ((uint)byteIdx < (uint)mask.Length)
                {
                    byte bit = (byte)(1 << (pc.Cell & 7));
                    if (pc.Polluted) mask[byteIdx] |= bit;
                    else mask[byteIdx] &= (byte)~bit;
                }
            }
            merged.PollutionFullMask = mask;
        }
        else if (pPolFull)
        {
            merged.Flags |= ReplicaEnvironmentFlags.PollutionFull;
            merged.PollutionFullMask = (byte[])prior.PollutionFullMask.Clone();
        }
        else if (pPolDelta || nPolDelta)
        {
            merged.Flags |= ReplicaEnvironmentFlags.PollutionDelta;
            var map = new Dictionary<int, bool>(prior.PollutionDeltas.Count + next.PollutionDeltas.Count);
            foreach (var pc in prior.PollutionDeltas) map[pc.Cell] = pc.Polluted;
            foreach (var pc in next.PollutionDeltas) map[pc.Cell] = pc.Polluted;
            foreach (var kv in map.OrderBy(k => k.Key).Take(MaxPollutionDelta))
                merged.PollutionDeltas.Add(new PollutionCell(kv.Key, kv.Value));
        }

        // Conditions
        if ((next.Flags2 & ReplicaEnvironmentFlags2.HasConditions) != 0)
        {
            merged.Flags2 |= ReplicaEnvironmentFlags2.HasConditions;
            merged.Conditions.AddRange(next.Conditions);
        }
        else if ((prior.Flags2 & ReplicaEnvironmentFlags2.HasConditions) != 0)
        {
            merged.Flags2 |= ReplicaEnvironmentFlags2.HasConditions;
            merged.Conditions.AddRange(prior.Conditions);
        }

        // Visual mod MapComponents (upsert by TypeName)
        bool pMc = (prior.Flags2 & ReplicaEnvironmentFlags2.HasMapComponents) != 0;
        bool nMc = (next.Flags2 & ReplicaEnvironmentFlags2.HasMapComponents) != 0;
        if (pMc || nMc)
        {
            var byType = new Dictionary<string, ReplicaModMapComponent>(StringComparer.Ordinal);
            foreach (var mc in prior.MapComponents) byType[mc.TypeName] = mc;
            foreach (var mc in next.MapComponents) byType[mc.TypeName] = mc;
            if (byType.Count > 0)
            {
                merged.Flags2 |= ReplicaEnvironmentFlags2.HasMapComponents;
                foreach (var mc in byType.Values.Take(MaxMapComponents))
                    merged.MapComponents.Add(mc);
            }
        }

        // Flecks (keep newest MaxFlecks)
        bool pFl = (prior.Flags2 & ReplicaEnvironmentFlags2.HasFlecks) != 0;
        bool nFl = (next.Flags2 & ReplicaEnvironmentFlags2.HasFlecks) != 0;
        if (pFl || nFl)
        {
            var all = new List<ReplicaFleckEvent>(prior.Flecks.Count + next.Flecks.Count);
            all.AddRange(prior.Flecks);
            all.AddRange(next.Flecks);
            if (all.Count > 0)
            {
                merged.Flags2 |= ReplicaEnvironmentFlags2.HasFlecks;
                int skip = Math.Max(0, all.Count - MaxFlecks);
                for (int i = skip; i < all.Count; i++)
                    merged.Flecks.Add(all[i]);
            }
        }

        // Visual things & removals (Mote / Skyfaller / CompOrbitalBeam / Ethereal)
        bool pVisFull = (prior.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0;
        bool nVisFull = (next.Flags2 & ReplicaEnvironmentFlags2.VisualFull) != 0;
        bool pVis = pVisFull || (prior.Flags2 & (ReplicaEnvironmentFlags2.HasVisualThings | ReplicaEnvironmentFlags2.HasVisualRemovals)) != 0;
        bool nVis = nVisFull || (next.Flags2 & (ReplicaEnvironmentFlags2.HasVisualThings | ReplicaEnvironmentFlags2.HasVisualRemovals)) != 0;
        if (nVisFull)
        {
            merged.Flags2 |= ReplicaEnvironmentFlags2.VisualFull;
            if (next.VisualThings.Count > 0)
            {
                merged.Flags2 |= ReplicaEnvironmentFlags2.HasVisualThings;
                foreach (var vt in next.VisualThings.Take(MaxVisualThings))
                    merged.VisualThings.Add(vt);
            }
            if (next.RemovedVisualIds.Count > 0)
            {
                merged.Flags2 |= ReplicaEnvironmentFlags2.HasVisualRemovals;
                foreach (var id in next.RemovedVisualIds.Take(MaxVisualRemovals))
                    merged.RemovedVisualIds.Add(id);
            }
        }
        else if (pVisFull)
        {
            merged.Flags2 |= ReplicaEnvironmentFlags2.VisualFull;
            var byId = new Dictionary<int, ReplicaVisualThing>(prior.VisualThings.Count + next.VisualThings.Count);
            foreach (var vt in prior.VisualThings) byId[vt.ThingId] = vt;
            foreach (var id in next.RemovedVisualIds) byId.Remove(id);
            foreach (var vt in next.VisualThings) byId[vt.ThingId] = vt;
            if (byId.Count > 0)
            {
                merged.Flags2 |= ReplicaEnvironmentFlags2.HasVisualThings;
                foreach (var vt in byId.Values.Take(MaxVisualThings))
                    merged.VisualThings.Add(vt);
            }
        }
        else if (pVis || nVis)
        {
            var byId = new Dictionary<int, ReplicaVisualThing>(prior.VisualThings.Count + next.VisualThings.Count);
            foreach (var vt in prior.VisualThings) byId[vt.ThingId] = vt;
            foreach (var id in next.RemovedVisualIds) byId.Remove(id);
            var nextUpserted = new HashSet<int>();
            foreach (var vt in next.VisualThings)
            {
                byId[vt.ThingId] = vt;
                nextUpserted.Add(vt.ThingId);
            }

            var removedSet = new HashSet<int>();
            foreach (var id in prior.RemovedVisualIds)
                if (!nextUpserted.Contains(id)) removedSet.Add(id);
            foreach (var id in next.RemovedVisualIds)
                if (!nextUpserted.Contains(id)) removedSet.Add(id);

            if (byId.Count > 0)
            {
                merged.Flags2 |= ReplicaEnvironmentFlags2.HasVisualThings;
                foreach (var vt in byId.Values.Take(MaxVisualThings))
                    merged.VisualThings.Add(vt);
            }
            if (removedSet.Count > 0)
            {
                merged.Flags2 |= ReplicaEnvironmentFlags2.HasVisualRemovals;
                foreach (var id in removedSet.Take(MaxVisualRemovals))
                    merged.RemovedVisualIds.Add(id);
            }
        }

        // Generic mod quest/progression GameComponent & WorldComponent states (upsert by TypeName)
        bool pMs = (prior.Flags2 & ReplicaEnvironmentFlags2.HasModStateComponents) != 0;
        bool nMs = (next.Flags2 & ReplicaEnvironmentFlags2.HasModStateComponents) != 0;
        if (pMs || nMs)
        {
            var byType = new Dictionary<string, ReplicaModMapComponent>(StringComparer.Ordinal);
            foreach (var mc in prior.ModStateComponents) byType[mc.TypeName] = mc;
            foreach (var mc in next.ModStateComponents) byType[mc.TypeName] = mc;
            if (byType.Count > 0)
            {
                merged.Flags2 |= ReplicaEnvironmentFlags2.HasModStateComponents;
                foreach (var mc in byType.Values.Take(playback ? 128 : MaxModStateComponents))
                    merged.ModStateComponents.Add(mc);
            }
        }

        return merged.IsEmpty ? null : merged;
    }

    private static void MergeDepth(
        bool pFull, byte[] pGrid, bool pDelta, List<DepthCell> pDeltas,
        bool nFull, byte[] nGrid, bool nDelta, List<DepthCell> nDeltas,
        ReplicaEnvironmentFlags fullFlag, ReplicaEnvironmentFlags deltaFlag,
        ReplicaEnvironment merged, Action<ReplicaEnvironment, byte[]> setGrid, Func<ReplicaEnvironment, List<DepthCell>> getDeltas)
    {
        if (nFull)
        {
            merged.Flags |= fullFlag;
            setGrid(merged, (byte[])nGrid.Clone());
        }
        else if (pFull && nDelta)
        {
            merged.Flags |= fullFlag;
            var grid = (byte[])pGrid.Clone();
            foreach (var dc in nDeltas)
                if ((uint)dc.Cell < (uint)grid.Length) grid[dc.Cell] = dc.Level;
            setGrid(merged, grid);
        }
        else if (pFull)
        {
            merged.Flags |= fullFlag;
            setGrid(merged, (byte[])pGrid.Clone());
        }
        else if (pDelta || nDelta)
        {
            merged.Flags |= deltaFlag;
            var map = new Dictionary<int, byte>(pDeltas.Count + nDeltas.Count);
            foreach (var dc in pDeltas) map[dc.Cell] = dc.Level;
            foreach (var dc in nDeltas) map[dc.Cell] = dc.Level;
            var outList = getDeltas(merged);
            foreach (var kv in map.OrderBy(k => k.Key).Take(MaxDepthDelta))
                outList.Add(new DepthCell(kv.Key, kv.Value));
        }
    }

    private static bool IsSorted(List<GasCell> list)
    {
        for (int i = 1; i < list.Count; i++)
            if (list[i].Cell <= list[i - 1].Cell) return false;
        return true;
    }

    private static bool IsSorted(List<DepthCell> list)
    {
        for (int i = 1; i < list.Count; i++)
            if (list[i].Cell <= list[i - 1].Cell) return false;
        return true;
    }

    private static bool IsSorted(List<PollutionCell> list)
    {
        for (int i = 1; i < list.Count; i++)
            if (list[i].Cell <= list[i - 1].Cell) return false;
        return true;
    }

    private static void WriteDepthDeltas(BinaryPackWriter w, List<DepthCell> list)
    {
        Validate(list.Count <= MaxDepthDelta, "Too many depth deltas.");
        var sorted = IsSorted(list) ? list : list.OrderBy(c => c.Cell).ToList();
        w.WriteVarUInt32((uint)sorted.Count);
        int prev = 0;
        for (int i = 0; i < sorted.Count; i++)
        {
            var dc = sorted[i];
            Validate(dc.Cell >= 0 && dc.Cell < MaxCells && dc.Level <= 15 && (i == 0 || dc.Cell > prev), "Invalid depth cell.");
            w.WriteVarUInt32((uint)(i == 0 ? dc.Cell : dc.Cell - prev));
            w.WriteByte(dc.Level);
            prev = dc.Cell;
        }
    }

    private static void ReadDepthDeltas(ref BinaryPackReader probe, List<DepthCell> target)
    {
        int count = (int)probe.ReadVarUInt32();
        Validate(count >= 0 && count <= MaxDepthDelta, "Too many depth deltas.");
        int prev = 0;
        for (int i = 0; i < count; i++)
        {
            int delta = (int)probe.ReadVarUInt32();
            int cell = i == 0 ? delta : checked(prev + delta);
            byte level = probe.ReadByte();
            Validate(cell >= 0 && cell < MaxCells && level <= 15 && (i == 0 || cell > prev), "Invalid depth cell.");
            target.Add(new DepthCell(cell, level));
            prev = cell;
        }
    }
}
