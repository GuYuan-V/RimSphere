namespace RimSphere.Protocol;

/// <summary>
/// Run-Length Encoding for uniform grids (terrain, roof, fog).
/// Shrinks 62,500-cell 250x250 grids by ~90%+ before Brotli compression.
/// </summary>
public static class GridRleCodec
{
    public static void WriteUInt16Rle(BinaryPackWriter w, ReadOnlySpan<ushort> values)
    {
        w.WriteVarUInt32((uint)values.Length);
        int i = 0;
        while (i < values.Length)
        {
            ushort val = values[i];
            int run = 1;
            while (i + run < values.Length && values[i + run] == val && run < 65535)
                run++;

            w.WriteVarUInt32(val);
            w.WriteVarUInt32((uint)run);
            i += run;
        }
    }

    public static ushort[] ReadUInt16Rle(ref BinaryPackReader r)
    {
        int total = (int)r.ReadVarUInt32();
        if (total < 0 || total > 262144)
            throw new InvalidDataException($"Invalid RLE grid length: {total}");

        ushort[] result = new ushort[total];
        int pos = 0;
        while (pos < total)
        {
            ushort val = (ushort)r.ReadVarUInt32();
            int run = (int)r.ReadVarUInt32();
            if (run <= 0 || pos + run > total)
                throw new InvalidDataException("Corrupt UInt16 RLE stream.");

            result.AsSpan(pos, run).Fill(val);
            pos += run;
        }
        return result;
    }

    public static void WriteByteRle(BinaryPackWriter w, ReadOnlySpan<byte> values)
    {
        w.WriteVarUInt32((uint)values.Length);
        int i = 0;
        while (i < values.Length)
        {
            byte val = values[i];
            int run = 1;
            while (i + run < values.Length && values[i + run] == val && run < 65535)
                run++;

            w.WriteByte(val);
            w.WriteVarUInt32((uint)run);
            i += run;
        }
    }

    public static byte[] ReadByteRle(ref BinaryPackReader r)
    {
        int total = (int)r.ReadVarUInt32();
        if (total < 0 || total > 262144)
            throw new InvalidDataException($"Invalid byte RLE grid length: {total}");

        byte[] result = new byte[total];
        int pos = 0;
        while (pos < total)
        {
            byte val = r.ReadByte();
            int run = (int)r.ReadVarUInt32();
            if (run <= 0 || pos + run > total)
                throw new InvalidDataException("Corrupt byte RLE stream.");

            result.AsSpan(pos, run).Fill(val);
            pos += run;
        }
        return result;
    }
}

public sealed class CompactThingRecord
{
    public int ThingId { get; set; }
    public ushort DefIdx { get; set; }
    public ushort StuffIdx { get; set; } // 0 = no stuff
    public ushort CellX { get; set; }
    public ushort CellZ { get; set; }
    public byte Rotation { get; set; }
    public int StackCount { get; set; } = 1;
    public int HitPoints { get; set; } = -1;
    public byte Flags { get; set; } // bit0: forbidden, bit1: doorOpen, bit2: blueprint/frame
    public byte FactionTag { get; set; } // 0: none, 1: player/host, 2: ally, 3: hostile
    public string AuthorName { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarInt32(ThingId);
        w.WriteVarUInt32(DefIdx);
        w.WriteVarUInt32(StuffIdx);
        w.WriteVarUInt32(CellX);
        w.WriteVarUInt32(CellZ);
        w.WriteByte(Rotation);
        w.WriteVarInt32(StackCount);
        w.WriteVarInt32(HitPoints);
        w.WriteByte(Flags);
        w.WriteByte(FactionTag);
        w.WriteString(AuthorName);
    }

    public static CompactThingRecord Read(ref BinaryPackReader r) => new()
    {
        ThingId = r.ReadVarInt32(),
        DefIdx = (ushort)r.ReadVarUInt32(),
        StuffIdx = (ushort)r.ReadVarUInt32(),
        CellX = (ushort)r.ReadVarUInt32(),
        CellZ = (ushort)r.ReadVarUInt32(),
        Rotation = r.ReadByte(),
        StackCount = r.ReadVarInt32(),
        HitPoints = r.ReadVarInt32(),
        Flags = r.ReadByte(),
        FactionTag = r.ReadByte(),
        AuthorName = r.ReadString()
    };
}

public sealed class RemoteAlertDto
{
    public string Label { get; set; } = string.Empty;
    public byte Priority { get; set; } // 0=Medium, 1=High, 2=Critical
    public string Explanation { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(Label);
        w.WriteByte(Priority);
        w.WriteString(Explanation);
    }

    public static RemoteAlertDto Read(ref BinaryPackReader r) => new()
    {
        Label = r.ReadString(),
        Priority = r.ReadByte(),
        Explanation = r.ReadString()
    };
}

public sealed class RemoteLetterDto
{
    public int Id { get; set; }
    public string Label { get; set; } = string.Empty;
    public string DefName { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarInt32(Id);
        w.WriteString(Label);
        w.WriteString(DefName);
        w.WriteString(Text);
    }

    public static RemoteLetterDto Read(ref BinaryPackReader r) => new()
    {
        Id = r.ReadVarInt32(),
        Label = r.ReadString(),
        DefName = r.ReadString(),
        Text = r.ReadString()
    };
}

public sealed class CompactPawnLook
{
    public int ThingId { get; set; }
    public ushort KindDefIdx { get; set; }
    public ushort RaceDefIdx { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public byte Gender { get; set; }
    public byte FactionTag { get; set; } // 1=host colonist, 2=ally guest, 3=hostile, 0=neutral/animal
    public string OwnerPlayerId { get; set; } = string.Empty;
    public bool LockedToHost { get; set; }
    public List<ushort> ApparelDefIdxs { get; set; } = new();
    public ushort WeaponDefIdx { get; set; } // 0 = unarmed
    public int DisplayOrder { get; set; }
    public ushort HairDefIdx { get; set; }
    public ushort HeadTypeDefIdx { get; set; }
    public ushort BodyTypeDefIdx { get; set; }
    public uint HairColorRgba { get; set; }
    public uint SkinColorRgba { get; set; }
    public ushort XenotypeDefIdx { get; set; }
    public byte MoodPercent { get; set; } = 100;

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarInt32(ThingId);
        w.WriteVarUInt32(KindDefIdx);
        w.WriteVarUInt32(RaceDefIdx);
        w.WriteString(DisplayName);
        w.WriteByte(Gender);
        w.WriteByte(FactionTag);
        w.WriteString(OwnerPlayerId);
        w.WriteBool(LockedToHost);
        w.WriteList(ApparelDefIdxs, static (bw, idx) => bw.WriteVarUInt32(idx));
        w.WriteVarUInt32(WeaponDefIdx);
        w.WriteVarInt32(DisplayOrder);
        w.WriteVarUInt32(HairDefIdx);
        w.WriteVarUInt32(HeadTypeDefIdx);
        w.WriteVarUInt32(BodyTypeDefIdx);
        w.WriteVarUInt32(HairColorRgba);
        w.WriteVarUInt32(SkinColorRgba);
        w.WriteVarUInt32(XenotypeDefIdx);
        w.WriteByte(MoodPercent);
    }

    public static CompactPawnLook Read(ref BinaryPackReader r)
    {
        var p = new CompactPawnLook
        {
            ThingId = r.ReadVarInt32(),
            KindDefIdx = (ushort)r.ReadVarUInt32(),
            RaceDefIdx = (ushort)r.ReadVarUInt32(),
            DisplayName = r.ReadString(),
            Gender = r.ReadByte(),
            FactionTag = r.ReadByte(),
            OwnerPlayerId = r.ReadString(),
            LockedToHost = r.ReadBool()
        };
        int count = r.ReadListCount();
        p.ApparelDefIdxs = new List<ushort>(count);
        for (int i = 0; i < count; i++) p.ApparelDefIdxs.Add((ushort)r.ReadVarUInt32());
        p.WeaponDefIdx = (ushort)r.ReadVarUInt32();
        p.DisplayOrder = r.ReadVarInt32();
        p.HairDefIdx = (ushort)r.ReadVarUInt32();
        p.HeadTypeDefIdx = (ushort)r.ReadVarUInt32();
        p.BodyTypeDefIdx = (ushort)r.ReadVarUInt32();
        p.HairColorRgba = r.ReadVarUInt32();
        p.SkinColorRgba = r.ReadVarUInt32();
        p.XenotypeDefIdx = (ushort)r.ReadVarUInt32();
        p.MoodPercent = r.ReadByte();
        return p;
    }
}

public sealed class CompactDesignationRecord
{
    public ushort DesignationDefIdx { get; set; }
    public ushort CellX { get; set; }
    public ushort CellZ { get; set; }
    public int TargetThingId { get; set; } // 0 = cell designation
    public string AuthorName { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarUInt32(DesignationDefIdx);
        w.WriteVarUInt32(CellX);
        w.WriteVarUInt32(CellZ);
        w.WriteVarInt32(TargetThingId);
        w.WriteString(AuthorName);
    }

    public static CompactDesignationRecord Read(ref BinaryPackReader r) => new()
    {
        DesignationDefIdx = (ushort)r.ReadVarUInt32(),
        CellX = (ushort)r.ReadVarUInt32(),
        CellZ = (ushort)r.ReadVarUInt32(),
        TargetThingId = r.ReadVarInt32(),
        AuthorName = r.ReadString()
    };
}

/// <summary>
/// Full initial map snapshot using a deduplicated DefTable + RLE terrain/roof/fog grids.
/// Encodes into compact binary and splits into chunks for smooth non-blocking streaming.
/// </summary>
public sealed class MapSnapshotData
{
    public string SettlementKey { get; set; } = string.Empty;
    public string SettlementName { get; set; } = string.Empty;
    public int SizeX { get; set; }
    public int SizeZ { get; set; }
    public float HostSimTime { get; set; }
    public float DayPercent { get; set; }
    public float SunGlow { get; set; } = 1f;
    public int HostTicksGame { get; set; }
    public byte? HostTimeSpeed { get; set; }
    public List<ReplicaWorkProgressDto>? WorkProgress { get; set; }
    public ReplicaColonyStatus? ColonyStatus { get; set; }
    public ReplicaItemVisuals? ItemVisuals { get; set; }
    public int HostGameStartAbsTick { get; set; }
    public float HostTileLong { get; set; }
    public float HostTileLat { get; set; }
    public float HostOutdoorTemp { get; set; } = 21f;
    public string HostWeatherDefName { get; set; } = string.Empty;
    public int HostTileId { get; set; } = -1;
    public int HostLayerId { get; set; }
    public bool HostRenderWorld { get; set; }
    public ushort[] FoundationGrid { get; set; } = Array.Empty<ushort>();

    /// <summary>Index 0 is always empty string "" (means null/none).</summary>
    public List<string> DefTable { get; set; } = new() { string.Empty };

    public ushort[] TerrainGrid { get; set; } = Array.Empty<ushort>();
    public ushort[] RoofGrid { get; set; } = Array.Empty<ushort>();
    public byte[] FogGrid { get; set; } = Array.Empty<byte>();

    public List<CompactThingRecord> Things { get; set; } = new();
    public List<CompactPawnLook> Pawns { get; set; } = new();
    public List<CompactPawnDelta> PawnStates { get; set; } = new();
    public List<CompactDesignationRecord> Designations { get; set; } = new();
    public List<int> ColonistScribeThingIds { get; set; } = new();
    public byte[] ColonistScribeBlob { get; set; } = Array.Empty<byte>();
    public List<RemoteAlertDto> HostAlerts { get; set; } = new();
    public List<RemoteLetterDto> HostLetters { get; set; } = new();

    public ushort InternDef(string? defName, Dictionary<string, ushort> lookup)
    {
        if (string.IsNullOrEmpty(defName)) return 0;
        if (lookup.TryGetValue(defName, out ushort existing)) return existing;
        ushort next = (ushort)DefTable.Count;
        DefTable.Add(defName);
        lookup[defName] = next;
        return next;
    }

    public string ResolveDef(ushort idx) => idx < DefTable.Count ? DefTable[idx] : string.Empty;

    public byte[] Encode()
    {
        using var w = new BinaryPackWriter(16384);
        w.WriteString(SettlementKey);
        w.WriteString(SettlementName);
        w.WriteVarInt32(SizeX);
        w.WriteVarInt32(SizeZ);
        w.WriteSingle(HostSimTime);
        w.WriteSingle(DayPercent);
        w.WriteSingle(SunGlow);
        w.WriteVarInt32(HostTicksGame);
        w.WriteVarInt32(HostGameStartAbsTick);
        w.WriteSingle(HostTileLong);
        w.WriteSingle(HostTileLat);
        w.WriteSingle(HostOutdoorTemp);
        w.WriteString(HostWeatherDefName);
        w.WriteList(DefTable, static (bw, s) => bw.WriteString(s));

        GridRleCodec.WriteUInt16Rle(w, TerrainGrid);
        GridRleCodec.WriteUInt16Rle(w, RoofGrid);
        GridRleCodec.WriteByteRle(w, FogGrid);

        w.WriteList(Things, static (bw, t) => t.Write(bw));
        w.WriteList(Pawns, static (bw, p) => p.Write(bw));
        w.WriteList(PawnStates, static (bw, s) => s.Write(bw));
        w.WriteList(Designations, static (bw, d) => d.Write(bw));
        w.WriteList(ColonistScribeThingIds, static (bw, id) => bw.WriteVarInt32(id));
        w.WriteBytes(ColonistScribeBlob);
        w.WriteList(HostAlerts, static (bw, a) => a.Write(bw));
        w.WriteList(HostLetters, static (bw, l) => l.Write(bw));
        w.WriteBool(HostTimeSpeed.HasValue);
        if (HostTimeSpeed is byte speed) w.WriteByte(speed);
        ReplicaWorkProgressDto.WriteList(w, WorkProgress);
        ReplicaColonyStatus.Write(w, ColonyStatus);
        w.WriteVarInt32(HostTileId);
        w.WriteVarInt32(HostLayerId);
        w.WriteBool(HostRenderWorld);
        GridRleCodec.WriteUInt16Rle(w, FoundationGrid);
        if (ColonyStatus?.Pawns is { } details)
        {
            var profiles = details.Rows.Where(p => p.Profile.Length is > 0 and <= ReplicaPawns.MaxProfileBytes).ToList();
            if (profiles.Count > 0)
            {
                w.WriteByte(0xD3);
                w.WriteList(profiles, static (b, row) => { b.WriteVarInt32(row.PawnId); b.WriteBytes(row.Profile); });
            }
        }
        if (ItemVisuals is { Rows.Count: > 0 } visuals)
        {
            w.WriteByte(0xD4);
            ReplicaItemVisuals.Write(w, visuals, ReplicaItemVisuals.MaxSnapshotRows, ReplicaItemVisuals.MaxSnapshotBytes);
        }
        return w.ToArray();
    }

    // Validate snapshot boundaries before constructing map rows.
    public static MapSnapshotData Decode(ReadOnlySpan<byte> bytes)
    {
        var r = new BinaryPackReader(bytes);
        var snap = new MapSnapshotData
        {
            SettlementKey = r.ReadString(),
            SettlementName = r.ReadString(),
            SizeX = r.ReadVarInt32(),
            SizeZ = r.ReadVarInt32(),
            HostSimTime = r.ReadSingle(),
            DayPercent = r.ReadSingle(),
            SunGlow = r.ReadSingle(),
            HostTicksGame = r.ReadVarInt32(),
            HostGameStartAbsTick = r.ReadVarInt32(),
            HostTileLong = r.ReadSingle(),
            HostTileLat = r.ReadSingle(),
            HostOutdoorTemp = r.ReadSingle(),
            HostWeatherDefName = r.ReadString()
        };

        int defCount = r.ReadListCount();
        snap.DefTable = new List<string>(defCount);
        for (int i = 0; i < defCount; i++) snap.DefTable.Add(r.ReadString());

        snap.TerrainGrid = GridRleCodec.ReadUInt16Rle(ref r);
        snap.RoofGrid = GridRleCodec.ReadUInt16Rle(ref r);
        snap.FogGrid = GridRleCodec.ReadByteRle(ref r);

        int tCount = r.ReadListCount();
        snap.Things = new List<CompactThingRecord>(tCount);
        for (int i = 0; i < tCount; i++) snap.Things.Add(CompactThingRecord.Read(ref r));

        int pCount = r.ReadListCount();
        snap.Pawns = new List<CompactPawnLook>(pCount);
        for (int i = 0; i < pCount; i++) snap.Pawns.Add(CompactPawnLook.Read(ref r));

        int psCount = r.ReadListCount();
        snap.PawnStates = new List<CompactPawnDelta>(psCount);
        for (int i = 0; i < psCount; i++) snap.PawnStates.Add(CompactPawnDelta.Read(ref r));

        int dCount = r.ReadListCount();
        snap.Designations = new List<CompactDesignationRecord>(dCount);
        for (int i = 0; i < dCount; i++) snap.Designations.Add(CompactDesignationRecord.Read(ref r));

        int cidCount = r.ReadListCount();
        snap.ColonistScribeThingIds = new List<int>(cidCount);
        for (int i = 0; i < cidCount; i++) snap.ColonistScribeThingIds.Add(r.ReadVarInt32());

        snap.ColonistScribeBlob = r.ReadBytes();

        int aCount = r.ReadListCount();
        snap.HostAlerts = new List<RemoteAlertDto>(aCount);
        for (int i = 0; i < aCount; i++) snap.HostAlerts.Add(RemoteAlertDto.Read(ref r));

        int lCount = r.ReadListCount();
        snap.HostLetters = new List<RemoteLetterDto>(lCount);
        for (int i = 0; i < lCount; i++) snap.HostLetters.Add(RemoteLetterDto.Read(ref r));
        if (r.ReadBool()) snap.HostTimeSpeed = r.ReadByte();
        snap.WorkProgress = ReplicaWorkProgressDto.ReadList(ref r);
        snap.ColonyStatus = ReplicaColonyStatus.Read(ref r);
        if (r.Remaining > 0)
        {
            snap.HostTileId = r.ReadVarInt32();
            snap.HostLayerId = r.ReadVarInt32();
            snap.HostRenderWorld = r.ReadBool();
            snap.FoundationGrid = GridRleCodec.ReadUInt16Rle(ref r);
            if (r.Remaining > 0)
            {
                var probe = r;
                if (probe.ReadByte() == 0xD3)
                {
                    int count = probe.ReadListCount();
                    if (count > 512) throw new InvalidDataException("Too many pawn profiles.");
                    for (int i = 0; i < count; i++)
                    {
                        int id = probe.ReadVarInt32();
                        byte[] profile = probe.ReadBytes();
                        if (profile.Length > ReplicaPawns.MaxProfileBytes) throw new InvalidDataException("Oversized pawn profile.");
                        if (snap.ColonyStatus?.Pawns?.Rows.Find(p => p.PawnId == id) is { } row) row.Profile = profile;
                    }
                    r = probe;
                }
            }
            if (r.Remaining > 0)
            {
                var probe = r;
                if (probe.ReadByte() == 0xD4)
                {
                    snap.ItemVisuals = ReplicaItemVisuals.Read(ref probe, ReplicaItemVisuals.MaxSnapshotRows, ReplicaItemVisuals.MaxSnapshotBytes);
                    r = probe;
                }
            }
        }

        return snap;
    }

    public static List<ReplicaSnapshotChunkPacket> SplitIntoChunks(
        string settlementKey,
        string targetViewerId,
        uint snapshotId,
        byte[] encodedSnapshot,
        int chunkSize = 128 * 1024)
    {
        int total = Math.Max(1, (encodedSnapshot.Length + chunkSize - 1) / chunkSize);
        var chunks = new List<ReplicaSnapshotChunkPacket>(total);
        for (int i = 0; i < total; i++)
        {
            int offset = i * chunkSize;
            int len = Math.Min(chunkSize, encodedSnapshot.Length - offset);
            byte[] slice = new byte[len];
            if (len > 0) Buffer.BlockCopy(encodedSnapshot, offset, slice, 0, len);

            chunks.Add(new ReplicaSnapshotChunkPacket
            {
                SettlementKey = settlementKey,
                TargetViewerId = targetViewerId,
                SnapshotId = snapshotId,
                ChunkIndex = (ushort)i,
                TotalChunks = (ushort)total,
                ChunkBytes = slice
            });
        }
        return chunks;
    }
}

public enum MapDeltaEventKind : byte
{
    ThingSpawned = 1,
    ThingDespawned = 2,
    ThingUpdated = 3,
    TerrainChanged = 4,
    RoofChanged = 5,
    DesignationAdded = 6,
    DesignationRemoved = 7,
    PawnSpawned = 8,
    PawnDespawned = 9,
    // Same event layout as earlier versions. Older clients skip unknown kinds.
    PawnSelectionPath = 10,
    SoundCue = 11,
    PawnEffect = 12,
    AlertTarget = 13,
    MiningPage = 14,
    PowerDevice = 15,
    PowerCircuit = 16,
    NeedLevel = 17,
    PawnProfile = 18,
    PawnScribeHydrate = 19,
    ColonyFactionName = 20,
    LetterTarget = 21,
    AnimalRoster = 22,
    ModState = 23
}

public sealed class MapDeltaEvent
{
    public MapDeltaEventKind Kind { get; set; }
    public int ThingId { get; set; }
    public string DefName { get; set; } = string.Empty;
    public string StuffDefName { get; set; } = string.Empty;
    public ushort CellX { get; set; }
    public ushort CellZ { get; set; }
    public byte Rotation { get; set; }
    public int IntValue { get; set; } // stack count or hitpoints
    public byte Flags { get; set; } // forbidden / doorOpen
    public string Label { get; set; } = string.Empty; // author or pawn name

    public void Write(BinaryPackWriter w)
    {
        w.WriteByte((byte)Kind);
        w.WriteVarInt32(ThingId);
        w.WriteString(DefName);
        w.WriteString(StuffDefName);
        w.WriteVarUInt32(CellX);
        w.WriteVarUInt32(CellZ);
        w.WriteByte(Rotation);
        w.WriteVarInt32(IntValue);
        w.WriteByte(Flags);
        w.WriteString(Label);
    }

    public static MapDeltaEvent Read(ref BinaryPackReader r) => new()
    {
        Kind = (MapDeltaEventKind)r.ReadByte(),
        ThingId = r.ReadVarInt32(),
        DefName = r.ReadString(),
        StuffDefName = r.ReadString(),
        CellX = (ushort)r.ReadVarUInt32(),
        CellZ = (ushort)r.ReadVarUInt32(),
        Rotation = r.ReadByte(),
        IntValue = r.ReadVarInt32(),
        Flags = r.ReadByte(),
        Label = r.ReadString()
    };

    public static byte[] EncodeList(IReadOnlyList<MapDeltaEvent> events)
    {
        if (events.Count == 0) return Array.Empty<byte>();
        using var w = new BinaryPackWriter(256);
        w.WriteList(events, static (bw, e) => e.Write(bw));
        return w.ToArray();
    }

    public static List<MapDeltaEvent> DecodeList(ReadOnlySpan<byte> blob)
    {
        if (blob.Length == 0) return new List<MapDeltaEvent>();
        var r = new BinaryPackReader(blob);
        int count = r.ReadListCount();
        var list = new List<MapDeltaEvent>(count);
        for (int i = 0; i < count; i++) list.Add(Read(ref r));
        return list;
    }
}
