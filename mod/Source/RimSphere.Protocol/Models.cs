namespace RimSphere.Protocol;

public sealed class NpcFactionDto
{
    public string DefName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public float ColorFromSpectrum { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(DefName);
        w.WriteString(Name);
        w.WriteSingle(ColorFromSpectrum);
    }

    public static NpcFactionDto Read(ref BinaryPackReader r) => new()
    {
        DefName = r.ReadString(),
        Name = r.ReadString(),
        ColorFromSpectrum = r.ReadSingle()
    };
}

public sealed class NpcSettlementDto
{
    public int FactionIndex { get; set; } = -1;
    public string FactionDefName { get; set; } = string.Empty;
    public int TileId { get; set; }
    public int LayerId { get; set; }
    public string Name { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarInt32(FactionIndex);
        w.WriteString(FactionDefName);
        w.WriteVarInt32(TileId);
        w.WriteVarInt32(LayerId);
        w.WriteString(Name);
    }

    public static NpcSettlementDto Read(ref BinaryPackReader r) => new()
    {
        FactionIndex = r.ReadVarInt32(),
        FactionDefName = r.ReadString(),
        TileId = r.ReadVarInt32(),
        LayerId = r.ReadVarInt32(),
        Name = r.ReadString()
    };
}

public sealed class NpcWorldObjectDto
{
    public string DefName { get; set; } = string.Empty;
    public int FactionIndex { get; set; } = -1;
    public string FactionDefName { get; set; } = string.Empty;
    public int TileId { get; set; }
    public int LayerId { get; set; }
    public string Name { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(DefName);
        w.WriteVarInt32(FactionIndex);
        w.WriteString(FactionDefName);
        w.WriteVarInt32(TileId);
        w.WriteVarInt32(LayerId);
        w.WriteString(Name);
    }

    public static NpcWorldObjectDto Read(ref BinaryPackReader r) => new()
    {
        DefName = r.ReadString(),
        FactionIndex = r.ReadVarInt32(),
        FactionDefName = r.ReadString(),
        TileId = r.ReadVarInt32(),
        LayerId = r.ReadVarInt32(),
        Name = r.ReadString()
    };
}

public sealed class WorldParamsDto
{
    public const int MaxNpcFactions = 512;
    public const int MaxNpcSettlements = 4096;
    public const int MaxNpcWorldObjects = 4096;
    private const byte WorldObjectsMagic0 = 0x52; // 'R'
    private const byte WorldObjectsMagic1 = 0x57; // 'W'

    public string WorldName { get; set; } = "RimSphere";
    public string SeedString { get; set; } = "rimsphere";
    public float PlanetCoverage { get; set; } = 0.3f;
    public int Rainfall { get; set; } = 2;
    public int Temperature { get; set; } = 2;
    public int Population { get; set; } = 2;
    public int LandmarkDensity { get; set; } = 2;
    public float Pollution { get; set; } = 0.05f;
    public List<string> FactionDefs { get; set; } = new();
    public List<string> ActiveDlcIds { get; set; } = new();
    // Optional world settings follow the Welcome and SettlementRegister payloads.
    public string StorytellerDefName { get; set; } = string.Empty;
    public string DifficultyDefName { get; set; } = string.Empty;
    public int DefaultMapSize { get; set; } = 0;
    public List<NpcFactionDto> NpcFactions { get; set; } = new();
    public List<NpcSettlementDto> NpcSettlements { get; set; } = new();
    public List<NpcWorldObjectDto> NpcWorldObjects { get; set; } = new();
    public Dictionary<int, string> CustomSettlementDefs { get; set; } = new();

    public void WriteNpcWorldLayout(BinaryPackWriter w)
    {
        var factions = NpcFactions.Take(MaxNpcFactions).ToList();
        var settlements = NpcSettlements.Take(MaxNpcSettlements).ToList();
        w.WriteList(factions, static (bw, f) => f.Write(bw));
        w.WriteList(settlements, static (bw, s) => s.Write(bw));

        var worldObjects = NpcWorldObjects.Take(MaxNpcWorldObjects).ToList();
        var customDefs = CustomSettlementDefs
            .Where(kv => kv.Key >= 0 && kv.Key < settlements.Count && !string.IsNullOrEmpty(kv.Value))
            .OrderBy(kv => kv.Key)
            .ToList();
        if (worldObjects.Count > 0 || customDefs.Count > 0)
        {
            w.WriteByte(WorldObjectsMagic0);
            w.WriteByte(WorldObjectsMagic1);
            w.WriteList(worldObjects, static (bw, o) => o.Write(bw));
            w.WriteList(customDefs, static (bw, kv) =>
            {
                bw.WriteVarInt32(kv.Key);
                bw.WriteString(kv.Value);
            });
        }
    }

    public void ReadNpcWorldLayout(ref BinaryPackReader r)
    {
        if (r.Remaining <= 0) return;
        int fCount = r.ReadListCount();
        if (fCount > MaxNpcFactions) throw new InvalidDataException($"NPC faction count {fCount} exceeds max {MaxNpcFactions}.");
        NpcFactions = new List<NpcFactionDto>(fCount);
        for (int i = 0; i < fCount; i++) NpcFactions.Add(NpcFactionDto.Read(ref r));

        if (r.Remaining <= 0) return;
        int sCount = r.ReadListCount();
        if (sCount > MaxNpcSettlements) throw new InvalidDataException($"NPC settlement count {sCount} exceeds max {MaxNpcSettlements}.");
        NpcSettlements = new List<NpcSettlementDto>(sCount);
        for (int i = 0; i < sCount; i++) NpcSettlements.Add(NpcSettlementDto.Read(ref r));

        NpcWorldObjects = new List<NpcWorldObjectDto>();
        CustomSettlementDefs = new Dictionary<int, string>();
        if (r.Remaining >= 2)
        {
            var peek = r;
            if (peek.ReadByte() == WorldObjectsMagic0 && peek.ReadByte() == WorldObjectsMagic1)
            {
                int oCount = peek.ReadListCount();
                if (oCount > MaxNpcWorldObjects) throw new InvalidDataException($"NPC world object count {oCount} exceeds max {MaxNpcWorldObjects}.");
                NpcWorldObjects = new List<NpcWorldObjectDto>(oCount);
                for (int i = 0; i < oCount; i++) NpcWorldObjects.Add(NpcWorldObjectDto.Read(ref peek));

                if (peek.Remaining > 0)
                {
                    int cCount = peek.ReadListCount();
                    if (cCount > MaxNpcSettlements) throw new InvalidDataException($"Custom settlement def count {cCount} exceeds max {MaxNpcSettlements}.");
                    CustomSettlementDefs = new Dictionary<int, string>(cCount);
                    for (int i = 0; i < cCount; i++)
                    {
                        int idx = peek.ReadVarInt32();
                        string defName = peek.ReadString();
                        if (idx >= 0 && !string.IsNullOrEmpty(defName))
                            CustomSettlementDefs[idx] = defName;
                    }
                }
                r = peek;
            }
        }
    }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(WorldName);
        w.WriteString(SeedString);
        w.WriteSingle(PlanetCoverage);
        w.WriteVarInt32(Rainfall);
        w.WriteVarInt32(Temperature);
        w.WriteVarInt32(Population);
        w.WriteVarInt32(LandmarkDensity);
        w.WriteSingle(Pollution);
        w.WriteList(FactionDefs, static (bw, s) => bw.WriteString(s));
        w.WriteList(ActiveDlcIds, static (bw, s) => bw.WriteString(s));
    }

    public static WorldParamsDto Read(ref BinaryPackReader r)
    {
        var dto = new WorldParamsDto
        {
            WorldName = r.ReadString(),
            SeedString = r.ReadString(),
            PlanetCoverage = r.ReadSingle(),
            Rainfall = r.ReadVarInt32(),
            Temperature = r.ReadVarInt32(),
            Population = r.ReadVarInt32(),
            LandmarkDensity = r.ReadVarInt32(),
            Pollution = r.ReadSingle()
        };

        int fCount = r.ReadListCount();
        dto.FactionDefs = new List<string>(fCount);
        for (int i = 0; i < fCount; i++) dto.FactionDefs.Add(r.ReadString());

        int dlcCount = r.ReadListCount();
        dto.ActiveDlcIds = new List<string>(dlcCount);
        for (int i = 0; i < dlcCount; i++) dto.ActiveDlcIds.Add(r.ReadString());

        return dto;
    }
}

public sealed class PlayerInfoDto
{
    public string PlayerId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public PlayerRole Role { get; set; } = PlayerRole.Player;
    public PlayMode Mode { get; set; } = PlayMode.Independent;
    public bool Online { get; set; }
    public string ActiveColonyKey { get; set; } = string.Empty;
    // A visitor can look back at their own home without leaving the remote session.
    public string HostedHomeKey { get; set; } = string.Empty;
    public int PingMs { get; set; }
    public int Reputation { get; set; } = 100;

    // A host looking back at their own base still has a remote membership.
    // Callers must match the owner ID before using the legacy active-key fallback.
    public bool HostsColony(string ownerId, string key) =>
        Online && PlayerId == ownerId && !string.IsNullOrEmpty(key) &&
        string.Equals(HostedHomeKey.Length > 0 ? HostedHomeKey : ActiveColonyKey, key, StringComparison.OrdinalIgnoreCase);

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(PlayerId);
        w.WriteString(DisplayName);
        w.WriteByte((byte)Role);
        w.WriteByte((byte)Mode);
        w.WriteBool(Online);
        w.WriteString(ActiveColonyKey);
        w.WriteString(HostedHomeKey);
        w.WriteVarInt32(PingMs);
        w.WriteVarInt32(Reputation);
    }

    public static PlayerInfoDto Read(ref BinaryPackReader r) => new()
    {
        PlayerId = r.ReadString(),
        DisplayName = r.ReadString(),
        Role = (PlayerRole)r.ReadByte(),
        Mode = (PlayMode)r.ReadByte(),
        Online = r.ReadBool(),
        ActiveColonyKey = r.ReadString(),
        HostedHomeKey = r.ReadString(),
        PingMs = r.ReadVarInt32(),
        Reputation = r.ReadVarInt32()
    };
}

public sealed class SettlementInfoDto
{
    // The server also stores historic colonies for diplomacy. Joining is only
    // meaningful for the exact colony its connected owner is hosting now.
    public static List<SettlementInfoDto> ActiveHomes(IEnumerable<SettlementInfoDto> rows,
        IEnumerable<PlayerInfoDto> players, string self, bool joinOnly)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return rows.Where(s => s.SettlementKey.Length > 0 && (!joinOnly || s.CoopOpen &&
                !string.Equals(s.OwnerPlayerId, self, StringComparison.OrdinalIgnoreCase)) &&
            players.Any(p => p.HostsColony(s.OwnerPlayerId, s.SettlementKey)) &&
            keys.Add(s.SettlementKey)).OrderBy(s => s.SettlementName).ThenBy(s => s.OwnerName).ToList();
    }
    public string SettlementKey { get; set; } = string.Empty;
    public string OwnerPlayerId { get; set; } = string.Empty;
    public string OwnerName { get; set; } = string.Empty;
    public string SettlementName { get; set; } = string.Empty;
    public int TileId { get; set; }
    public int LayerId { get; set; }
    public int ColonistCount { get; set; }
    public int Wealth { get; set; }
    public int DaysPassed { get; set; }
    public bool CoopOpen { get; set; }
    public bool UnderRaid { get; set; }
    public long ProtectionUntilUnix { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteString(OwnerPlayerId);
        w.WriteString(OwnerName);
        w.WriteString(SettlementName);
        w.WriteVarInt32(TileId);
        w.WriteVarInt32(LayerId);
        w.WriteVarInt32(ColonistCount);
        w.WriteVarInt32(Wealth);
        w.WriteVarInt32(DaysPassed);
        w.WriteBool(CoopOpen);
        w.WriteBool(UnderRaid);
        w.WriteVarInt64(ProtectionUntilUnix);
    }

    public static SettlementInfoDto Read(ref BinaryPackReader r) => new()
    {
        SettlementKey = r.ReadString(),
        OwnerPlayerId = r.ReadString(),
        OwnerName = r.ReadString(),
        SettlementName = r.ReadString(),
        TileId = r.ReadVarInt32(),
        LayerId = r.ReadVarInt32(),
        ColonistCount = r.ReadVarInt32(),
        Wealth = r.ReadVarInt32(),
        DaysPassed = r.ReadVarInt32(),
        CoopOpen = r.ReadBool(),
        UnderRaid = r.ReadBool(),
        ProtectionUntilUnix = r.ReadVarInt64()
    };
}

/// <summary>
/// Compact quantized pawn state (~14-20 bytes per active pawn!) for 10-15Hz replica streams.
/// </summary>
public sealed class CompactPawnDelta
{
    // Native overlay cue only. This is not trading authority or inventory.
    public const byte QuestionMark = 0x40;

    public int ThingId { get; set; }
    public float X { get; set; }
    public float Z { get; set; }
    public byte Rotation { get; set; }
    public byte HealthPercent { get; set; }
    public byte MoodPercent { get; set; } = 100;
    public byte Flags { get; set; } // bits 0..6: drafted, downed, dead, moving, hostile, fire at will, question mark
    public int PathSignature { get; set; }
    // Optional draw-only prefix of the current path. Kept outside the legacy
    // pawn record so snapshots and v6.2 readers retain their wire layout.
    public uint WalkRoute { get; set; }
    public float DestX { get; set; }
    public float DestZ { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarInt32(ThingId);
        w.WriteCoord16(X);
        w.WriteCoord16(Z);
        w.WriteByte(Rotation);
        w.WriteByte(HealthPercent);
        w.WriteByte(MoodPercent);
        w.WriteByte(Flags);
        if ((Flags & 0x08) != 0) // only send path destination when actually moving
        {
            w.WriteVarInt32(PathSignature);
            w.WriteCoord16(DestX);
            w.WriteCoord16(DestZ);
        }
    }

    public static CompactPawnDelta Read(ref BinaryPackReader r)
    {
        var d = new CompactPawnDelta
        {
            ThingId = r.ReadVarInt32(),
            X = r.ReadCoord16(),
            Z = r.ReadCoord16(),
            Rotation = r.ReadByte(),
            HealthPercent = r.ReadByte(),
            MoodPercent = r.ReadByte(),
            Flags = r.ReadByte()
        };

        if ((d.Flags & 0x08) != 0)
        {
            d.PathSignature = r.ReadVarInt32();
            d.DestX = r.ReadCoord16();
            d.DestZ = r.ReadCoord16();
        }

        return d;
    }
}

public enum CombatVisualKind : byte
{
    ProjectileLaunch = 0,
    Explosion = 1,
    MeleeSwing = 2,
    DamagePulse = 3,
    AbilityCast = 4,
    ProjectileFlight = 5,
    ProjectileImpact = 6,
    ProjectileLanding = 7,
    ProjectileEnd = 8,
    InstantBeam = 9
}

/// <summary>
/// A bounded, self-contained segment between two observed host positions. No predicted
/// destination or hit target is transmitted. Lift is the host's screen-space Z offset.
/// </summary>
public sealed class CombatVisualEvent
{
    public const int MaxPerBatch = 128;
    public const int MaxTailTicks = 12;
    public CombatVisualKind Kind { get; set; }
    public string DefName { get; set; } = string.Empty;
    public int SourceThingId { get; set; }
    public float StartX { get; set; }
    public float StartZ { get; set; }
    public float TargetX { get; set; }
    public float TargetZ { get; set; }
    public float Value { get; set; } // speed / radius / damage
    public byte DurationTicks { get; set; }
    public byte AgeTicks { get; set; }
    public float StartLift { get; set; }
    public float TargetLift { get; set; }
    public bool IsSegment => Kind is >= CombatVisualKind.ProjectileFlight and <= CombatVisualKind.InstantBeam;
    public bool IsContact => Kind is CombatVisualKind.ProjectileImpact or CombatVisualKind.ProjectileLanding;

    public CombatVisualEvent? Aged(int elapsed)
    {
        if (elapsed < 0 || elapsed > MaxTailTicks - AgeTicks) return null;
        var copy = (CombatVisualEvent)MemberwiseClone();
        copy.AgeTicks += (byte)elapsed;
        return copy;
    }

    private void Validate()
    {
        if (Kind > CombatVisualKind.InstantBeam || !float.IsFinite(Value) ||
            !float.IsFinite(StartX) || !float.IsFinite(StartZ) || !float.IsFinite(TargetX) ||
            !float.IsFinite(TargetZ) || !float.IsFinite(StartLift) || !float.IsFinite(TargetLift))
            throw new InvalidDataException("Invalid combat visual.");
    }

    public void Write(BinaryPackWriter w)
    {
        Validate();
        w.WriteByte((byte)Kind);
        w.WriteByte(AgeTicks);
        if (IsSegment)
        {
            w.WriteByte(DurationTicks);
            w.WriteUInt16((ushort)(short)MathF.Round(Math.Clamp(StartLift, -256f, 256f) * 64f));
            w.WriteUInt16((ushort)(short)MathF.Round(Math.Clamp(TargetLift, -256f, 256f) * 64f));
        }
        else
        {
            w.WriteString(DefName);
            w.WriteVarInt32(SourceThingId);
            w.WriteSingle(Value);
        }
        w.WriteCoord16(StartX);
        w.WriteCoord16(StartZ);
        w.WriteCoord16(TargetX);
        w.WriteCoord16(TargetZ);
    }

    public static CombatVisualEvent Read(ref BinaryPackReader r)
    {
        var fx = new CombatVisualEvent { Kind = (CombatVisualKind)r.ReadByte(), AgeTicks = r.ReadByte() };
        if (fx.IsSegment)
        {
            fx.DurationTicks = r.ReadByte();
            fx.StartLift = (short)r.ReadUInt16() / 64f;
            fx.TargetLift = (short)r.ReadUInt16() / 64f;
        }
        else
        {
            fx.DefName = r.ReadString();
            fx.SourceThingId = r.ReadVarInt32();
            fx.Value = r.ReadSingle();
        }
        fx.StartX = r.ReadCoord16();
        fx.StartZ = r.ReadCoord16();
        fx.TargetX = r.ReadCoord16();
        fx.TargetZ = r.ReadCoord16();
        fx.Validate();
        return fx;
    }
}

public enum GizmoTargetMode : byte
{
    Immediate = 0,
    Toggle = 1,
    TargetCell = 2,
    TargetThing = 3,
    TargetPawn = 4
}

/// <summary>
/// Generic mod ability/gizmo descriptor projected from host to remote client using local texture paths
/// (zero image bytes sent over network).
/// </summary>
public sealed class RemoteGizmoDescriptor
{
    public const string DraftKey = "draft";
    public const string FireAtWillKey = "fireAtWill";
    public string GizmoKey { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string IconPath { get; set; } = string.Empty;
    public GizmoTargetMode TargetMode { get; set; }
    public bool Disabled { get; set; }
    public string DisabledReason { get; set; } = string.Empty;
    public bool ToggleState { get; set; }
    public float CooldownRemainingPct { get; set; }
    public string HotKeyDefName { get; set; } = string.Empty;
    public string TopRightLabel { get; set; } = string.Empty;
    public float Order { get; set; }
    public bool Shrinkable { get; set; }
    public bool Groupable { get; set; } = true;
    public int GroupKey { get; set; } = -1;
    public int GroupKeyIgnoreContent { get; set; } = -1;
    public uint IconColor { get; set; } = uint.MaxValue;
    public float IconScale { get; set; } = 1f;
    public float IconAngle { get; set; }
    public const int MaxChoices = 64;
    public List<RemoteMenuOptionDto> Choices { get; set; } = [];

    private static List<RemoteMenuOptionDto> ReadChoices(ref BinaryPackReader reader)
    {
        int count = reader.ReadListCount();
        if (count > MaxChoices) throw new InvalidDataException("Too many command choices");
        var result = new List<RemoteMenuOptionDto>(count);
        for (int i = 0; i < count; i++) result.Add(RemoteMenuOptionDto.Read(ref reader));
        return result;
    }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(GizmoKey);
        w.WriteString(Label);
        w.WriteString(Description);
        w.WriteString(IconPath);
        w.WriteByte((byte)TargetMode);
        w.WriteBool(Disabled);
        w.WriteString(DisabledReason);
        w.WriteBool(ToggleState);
        w.WriteSingle(CooldownRemainingPct);
        w.WriteString(HotKeyDefName);
        w.WriteString(TopRightLabel);
        w.WriteSingle(Order);
        w.WriteBool(Shrinkable);
        w.WriteBool(Groupable);
        w.WriteVarInt32(GroupKey);
        w.WriteVarInt32(GroupKeyIgnoreContent);
        w.WriteVarUInt32(IconColor);
        w.WriteSingle(IconScale);
        w.WriteSingle(IconAngle);
        if (Choices.Count > MaxChoices) throw new InvalidDataException("Too many command choices");
        w.WriteList(Choices, static (bw, item) => item.Write(bw));
    }

    public static RemoteGizmoDescriptor Read(ref BinaryPackReader r) => new()
    {
        GizmoKey = r.ReadString(),
        Label = r.ReadString(),
        Description = r.ReadString(),
        IconPath = r.ReadString(),
        TargetMode = (GizmoTargetMode)r.ReadByte(),
        Disabled = r.ReadBool(),
        DisabledReason = r.ReadString(),
        ToggleState = r.ReadBool(),
        CooldownRemainingPct = r.ReadSingle(),
        HotKeyDefName = r.ReadString(),
        TopRightLabel = r.ReadString(),
        Order = r.ReadSingle(),
        Shrinkable = r.ReadBool(),
        Groupable = r.ReadBool(),
        GroupKey = r.ReadVarInt32(),
        GroupKeyIgnoreContent = r.ReadVarInt32(),
        IconColor = r.ReadVarUInt32(),
        IconScale = r.ReadSingle(),
        IconAngle = r.ReadSingle(),
        Choices = ReadChoices(ref r)
    };
}
