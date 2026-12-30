namespace RimSphere.Protocol;

public interface IPacket
{
    PacketType Type { get; }
    PacketChannel Channel { get; }
    void Write(BinaryPackWriter w);
}

public sealed class HelloPacket : IPacket
{
    public PacketType Type => PacketType.Hello;
    public PacketChannel Channel => PacketChannel.Session;

    public ushort ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public string GameVersion { get; set; } = string.Empty;
    public string PlayerId { get; set; } = string.Empty;
    public string AuthToken { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public PlayMode RequestedMode { get; set; } = PlayMode.Independent;
    public string SaveGuid { get; set; } = string.Empty;
    public long SaveTicksGame { get; set; }
    public bool DevModeEnabled { get; set; }
    public List<ModDescriptor> ActiveMods { get; set; } = new();
    public bool SupportsMotionPreview { get; set; }
    public bool SupportsWalkRoutes { get; set; }
    public bool SupportsRoomInfo { get; set; }
    public bool SupportsWorldSetup { get; set; }
    public bool SupportsManagedSaves { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteUInt16(ProtocolVersion);
        w.WriteString(GameVersion);
        w.WriteString(PlayerId);
        w.WriteString(AuthToken);
        w.WriteString(DisplayName);
        w.WriteString(Password);
        w.WriteByte((byte)RequestedMode);
        w.WriteString(SaveGuid);
        w.WriteVarInt64(SaveTicksGame);
        w.WriteBool(DevModeEnabled);
        w.WriteList(ActiveMods, (bw, m) => m.Write(bw, ProtocolVersion >= 5));
        if (ProtocolVersion >= 6 && (SupportsMotionPreview || SupportsRoomInfo || SupportsWorldSetup || SupportsManagedSaves))
        {
            // New peers can request route hints over TCP without also enabling UDP.
            int format = SupportsMotionPreview ? (SupportsWalkRoutes ? 2 : 1) : (SupportsWalkRoutes ? 3 : 0);
            w.WriteByte((byte)(format | (SupportsManagedSaves ? 0x20 : 0) | (SupportsRoomInfo ? 0x80 : 0) | (SupportsWorldSetup ? 0x40 : 0)));
        }
    }

    public static HelloPacket Read(ref BinaryPackReader r)
    {
        var p = new HelloPacket
        {
            ProtocolVersion = r.ReadUInt16(),
            GameVersion = r.ReadString(),
            PlayerId = r.ReadString(),
            AuthToken = r.ReadString(),
            DisplayName = r.ReadString(),
            Password = r.ReadString(),
            RequestedMode = (PlayMode)r.ReadByte(),
            SaveGuid = r.ReadString(),
            SaveTicksGame = r.ReadVarInt64(),
            DevModeEnabled = r.ReadBool()
        };

        int modCount = r.ReadListCount();
        p.ActiveMods = new List<ModDescriptor>(modCount);
        for (int i = 0; i < modCount; i++) p.ActiveMods.Add(ModDescriptor.Read(ref r, p.ProtocolVersion >= 5));
        if (p.ProtocolVersion >= 6 && r.Remaining == 1)
        {
            byte format = r.ReadByte();
            p.SupportsRoomInfo = (format & 0x80) != 0;
            p.SupportsWorldSetup = (format & 0x40) != 0;
            p.SupportsManagedSaves = (format & 0x20) != 0;
            format &= 0x1f;
            p.SupportsMotionPreview = format is 1 or 2;
            p.SupportsWalkRoutes = format == 2 || (p.SupportsRoomInfo && format == 3);
        }
        return p;
    }
}

public sealed class WelcomePacket : IPacket
{
    public PacketType Type => PacketType.Welcome;
    public PacketChannel Channel => PacketChannel.Session;

    public string ServerName { get; set; } = string.Empty;
    public string AssignedPlayerId { get; set; } = string.Empty;
    public string IssuedAuthToken { get; set; } = string.Empty;
    public PlayerRole Role { get; set; } = PlayerRole.Player;
    public WorldParamsDto WorldParams { get; set; } = new();
    public List<ModDescriptor> ServerRequiredMods { get; set; } = new();
    public int AllowedClientOptionalModCount { get; set; }
    public long ServerUnixTime { get; set; }
    public byte[] MotionTicket { get; set; } = [];
    public string ServerDescription { get; set; } = "";
    public int ServerCapacity { get; set; }
    public bool RequiresPassword { get; set; }
    public bool SupportsWorldPointer { get; set; }
    public bool SupportsTravel { get; set; }
    public bool ManagedSaves { get; set; }
    public bool SupportsLand { get; set; }
    public bool ServerBlockDevMode { get; set; }
    public bool ServerAllowPvpWar { get; set; } = true;
    public bool WorldNeedsSetup { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(ServerName);
        w.WriteString(AssignedPlayerId);
        w.WriteString(IssuedAuthToken);
        w.WriteByte((byte)Role);
        WorldParams.Write(w);
        w.WriteList(ServerRequiredMods, static (bw, m) => m.Write(bw));
        w.WriteVarInt32(AllowedClientOptionalModCount);
        w.WriteVarInt64(ServerUnixTime);
        bool hasWorldExtras = !string.IsNullOrEmpty(WorldParams.StorytellerDefName) ||
                              !string.IsNullOrEmpty(WorldParams.DifficultyDefName) ||
                              WorldParams.DefaultMapSize > 0 ||
                              WorldParams.NpcFactions.Count > 0 ||
                              WorldParams.NpcSettlements.Count > 0;
        bool includeInfo = ServerCapacity > 0 || ServerDescription.Length > 0 || RequiresPassword ||
                           SupportsWorldPointer || SupportsTravel || ServerBlockDevMode ||
                           !ServerAllowPvpWar ||
                           WorldNeedsSetup || hasWorldExtras || ManagedSaves || SupportsLand;
        if (MotionTicket.Length > 0 || includeInfo) w.WriteBytes(MotionTicket);
        if (includeInfo)
        {
            w.WriteString(ServerDescription);
            w.WriteVarInt32(ServerCapacity);
            w.WriteBool(RequiresPassword);
            // Keep the existing Hello byte (including motion negotiation) unchanged.
            // Older room-info clients ignore the optional capability byte here.
            byte flags = (byte)((SupportsWorldPointer ? 1 : 0) |
                                (SupportsTravel ? 2 : 0) |
                                (ServerBlockDevMode ? 4 : 0) |
                                (WorldNeedsSetup ? 8 : 0) |
                                (hasWorldExtras ? 16 : 0) | (ManagedSaves ? 32 : 0) | (SupportsLand ? 64 : 0) |
                                (!ServerAllowPvpWar ? 128 : 0));
            if (flags != 0)
            {
                w.WriteByte(flags);
                if (hasWorldExtras)
                {
                    w.WriteString(WorldParams.StorytellerDefName ?? string.Empty);
                    w.WriteString(WorldParams.DifficultyDefName ?? string.Empty);
                    w.WriteVarInt32(WorldParams.DefaultMapSize);
                    if (WorldParams.NpcFactions.Count > 0 || WorldParams.NpcSettlements.Count > 0)
                        WorldParams.WriteNpcWorldLayout(w);
                }
            }
        }
    }

    public static WelcomePacket Read(ref BinaryPackReader r)
    {
        var p = new WelcomePacket
        {
            ServerName = r.ReadString(),
            AssignedPlayerId = r.ReadString(),
            IssuedAuthToken = r.ReadString(),
            Role = (PlayerRole)r.ReadByte(),
            WorldParams = WorldParamsDto.Read(ref r)
        };

        int modCount = r.ReadListCount();
        p.ServerRequiredMods = new List<ModDescriptor>(modCount);
        for (int i = 0; i < modCount; i++) p.ServerRequiredMods.Add(ModDescriptor.Read(ref r));
        p.AllowedClientOptionalModCount = r.ReadVarInt32();
        p.ServerUnixTime = r.ReadVarInt64();
        if (r.Remaining is > 0 and <= 262144)
        {
            p.MotionTicket = r.ReadBytes();
            if (p.MotionTicket.Length > 64) throw new InvalidDataException("Invalid motion ticket");
            if (r.Remaining > 0)
            {
                p.ServerDescription = r.ReadString();
                p.ServerCapacity = r.ReadVarInt32();
                p.RequiresPassword = r.ReadBool();
                if (r.Remaining >= 1)
                {
                    byte flags = r.ReadByte();
                    p.SupportsWorldPointer = (flags & 1) != 0;
                    p.SupportsTravel = (flags & 2) != 0;
                    p.ManagedSaves = (flags & 32) != 0;
                    p.SupportsLand = (flags & 64) != 0;
                    p.ServerBlockDevMode = (flags & 4) != 0;
                    p.WorldNeedsSetup = (flags & 8) != 0;
                    p.ServerAllowPvpWar = (flags & 128) == 0;
                    if ((flags & 16) != 0 && r.Remaining > 0)
                    {
                        p.WorldParams.StorytellerDefName = r.ReadString();
                        p.WorldParams.DifficultyDefName = r.ReadString();
                        p.WorldParams.DefaultMapSize = r.ReadVarInt32();
                        if (r.Remaining > 0)
                            p.WorldParams.ReadNpcWorldLayout(ref r);
                    }
                }
            }
        }
        return p;
    }
}

public sealed class RejectPacket : IPacket
{
    public PacketType Type => PacketType.Reject;
    public PacketChannel Channel => PacketChannel.Session;

    public RejectReason Reason { get; set; }
    public string Detail { get; set; } = string.Empty;
    public List<ModDescriptor> ServerRequiredMods { get; set; } = new();
    public List<string> BlockedModIds { get; set; } = new();

    public void Write(BinaryPackWriter w)
    {
        w.WriteByte((byte)Reason);
        w.WriteString(Detail);
        w.WriteList(ServerRequiredMods, static (bw, m) => m.Write(bw));
        if (BlockedModIds.Count > 0)
            w.WriteList(BlockedModIds, static (bw, id) => bw.WriteString(id));
    }

    public static RejectPacket Read(ref BinaryPackReader r)
    {
        var p = new RejectPacket
        {
            Reason = (RejectReason)r.ReadByte(),
            Detail = r.ReadString()
        };

        int count = r.ReadListCount();
        p.ServerRequiredMods = new List<ModDescriptor>(count);
        for (int i = 0; i < count; i++) p.ServerRequiredMods.Add(ModDescriptor.Read(ref r));
        if (r.Remaining > 0)
        {
            int bCount = r.ReadListCount();
            p.BlockedModIds = new List<string>(bCount);
            for (int i = 0; i < bCount; i++) p.BlockedModIds.Add(r.ReadString());
        }
        return p;
    }
}

public sealed class PingPacket : IPacket
{
    public PacketType Type => PacketType.Ping;
    public PacketChannel Channel => PacketChannel.Session;
    public long TimestampMs { get; set; }
    public int ReportedPingMs { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarInt64(TimestampMs);
        w.WriteVarInt32(ReportedPingMs);
    }

    public static PingPacket Read(ref BinaryPackReader r) => new()
    {
        TimestampMs = r.ReadVarInt64(),
        ReportedPingMs = r.ReadVarInt32()
    };
}

public sealed class PongPacket : IPacket
{
    public PacketType Type => PacketType.Pong;
    public PacketChannel Channel => PacketChannel.Session;
    public long EchoTimestampMs { get; set; }

    public void Write(BinaryPackWriter w) => w.WriteVarInt64(EchoTimestampMs);
    public static PongPacket Read(ref BinaryPackReader r) => new() { EchoTimestampMs = r.ReadVarInt64() };
}

public sealed class ServerNoticePacket : IPacket
{
    public PacketType Type => PacketType.ServerNotice;
    public PacketChannel Channel => PacketChannel.Session;
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool IsWarning { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(Code);
        w.WriteString(Message);
        w.WriteBool(IsWarning);
    }

    public static ServerNoticePacket Read(ref BinaryPackReader r) => new()
    {
        Code = r.ReadString(),
        Message = r.ReadString(),
        IsWarning = r.ReadBool()
    };
}

public sealed class PlayerListPacket : IPacket
{
    public PacketType Type => PacketType.PlayerList;
    public PacketChannel Channel => PacketChannel.World;
    public List<PlayerInfoDto> Players { get; set; } = new();

    public void Write(BinaryPackWriter w) => w.WriteList(Players, static (bw, p) => p.Write(bw));

    public static PlayerListPacket Read(ref BinaryPackReader r)
    {
        int count = r.ReadListCount();
        var list = new List<PlayerInfoDto>(count);
        for (int i = 0; i < count; i++) list.Add(PlayerInfoDto.Read(ref r));
        return new PlayerListPacket { Players = list };
    }
}

public sealed class SettlementRegisterPacket : IPacket
{
    public PacketType Type => PacketType.SettlementRegister;
    public PacketChannel Channel => PacketChannel.World;

    public string SettlementKey { get; set; } = string.Empty;
    public string SettlementName { get; set; } = string.Empty;
    public int TileId { get; set; }
    public int LayerId { get; set; }
    public bool CoopOpen { get; set; }
    public bool MapChanged { get; set; }
    public WorldParamsDto? WorldSetup { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteString(SettlementName);
        w.WriteVarInt32(TileId);
        w.WriteVarInt32(LayerId);
        w.WriteBool(CoopOpen);
        if (MapChanged || WorldSetup != null)
        {
            w.WriteBool(MapChanged);
            if (WorldSetup != null)
            {
                WorldSetup.Write(w);
                w.WriteString(WorldSetup.StorytellerDefName ?? string.Empty);
                w.WriteString(WorldSetup.DifficultyDefName ?? string.Empty);
                w.WriteVarInt32(WorldSetup.DefaultMapSize);
                if (WorldSetup.NpcFactions.Count > 0 || WorldSetup.NpcSettlements.Count > 0)
                    WorldSetup.WriteNpcWorldLayout(w);
            }
        }
    }

    public static SettlementRegisterPacket Read(ref BinaryPackReader r)
    {
        var p = new SettlementRegisterPacket
        {
            SettlementKey = r.ReadString(),
            SettlementName = r.ReadString(),
            TileId = r.ReadVarInt32(),
            LayerId = r.ReadVarInt32(),
            CoopOpen = r.ReadBool(),
            MapChanged = r.Remaining > 0 && r.ReadBool()
        };
        if (r.Remaining > 0)
        {
            var setup = WorldParamsDto.Read(ref r);
            setup.StorytellerDefName = r.ReadString();
            setup.DifficultyDefName = r.ReadString();
            setup.DefaultMapSize = r.ReadVarInt32();
            if (r.Remaining > 0)
                setup.ReadNpcWorldLayout(ref r);
            p.WorldSetup = setup;
        }
        return p;
    }
}

public sealed class SettlementListPacket : IPacket
{
    public PacketType Type => PacketType.SettlementList;
    public PacketChannel Channel => PacketChannel.World;
    public List<SettlementInfoDto> Settlements { get; set; } = new();

    public void Write(BinaryPackWriter w) => w.WriteList(Settlements, static (bw, s) => s.Write(bw));

    public static SettlementListPacket Read(ref BinaryPackReader r)
    {
        int count = r.ReadListCount();
        var list = new List<SettlementInfoDto>(count);
        for (int i = 0; i < count; i++) list.Add(SettlementInfoDto.Read(ref r));
        return new SettlementListPacket { Settlements = list };
    }
}

public sealed class ColonyStatsHeartbeatPacket : IPacket
{
    public PacketType Type => PacketType.ColonyStatsHeartbeat;
    public PacketChannel Channel => PacketChannel.World;

    public string SettlementKey { get; set; } = string.Empty;
    public int ColonistCount { get; set; }
    public int Wealth { get; set; }
    public int DaysPassed { get; set; }
    public long SaveTicksGame { get; set; }
    public bool CoopOpen { get; set; }
    public bool UnderRaid { get; set; }
    public string VisitingKey { get; set; } = string.Empty;
    public bool AtHome { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteVarInt32(ColonistCount);
        w.WriteVarInt32(Wealth);
        w.WriteVarInt32(DaysPassed);
        w.WriteVarInt64(SaveTicksGame);
        w.WriteBool(CoopOpen);
        w.WriteBool(UnderRaid);
        w.WriteString(VisitingKey);
        w.WriteBool(AtHome);
    }

    public static ColonyStatsHeartbeatPacket Read(ref BinaryPackReader r) => new()
    {
        SettlementKey = r.ReadString(),
        ColonistCount = r.ReadVarInt32(),
        Wealth = r.ReadVarInt32(),
        DaysPassed = r.ReadVarInt32(),
        SaveTicksGame = r.ReadVarInt64(),
        CoopOpen = r.ReadBool(),
        UnderRaid = r.ReadBool(),
        VisitingKey = r.ReadString(),
        AtHome = r.ReadBool()
    };
}

public sealed class ChatSendPacket : IPacket
{
    public PacketType Type => PacketType.ChatSend;
    public PacketChannel Channel => PacketChannel.World;

    public ChatChannel ChatChannel { get; set; } = ChatChannel.Global;
    public string TargetPlayerId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteByte((byte)ChatChannel);
        w.WriteString(TargetPlayerId);
        w.WriteString(Text);
    }

    public static ChatSendPacket Read(ref BinaryPackReader r) => new()
    {
        ChatChannel = (ChatChannel)r.ReadByte(),
        TargetPlayerId = r.ReadString(),
        Text = r.ReadString()
    };
}

public sealed class ChatBroadcastPacket : IPacket
{
    public PacketType Type => PacketType.ChatBroadcast;
    public PacketChannel Channel => PacketChannel.World;

    public ChatChannel ChatChannel { get; set; }
    public string SenderId { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public string TargetPlayerId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public long UnixTime { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteByte((byte)ChatChannel);
        w.WriteString(SenderId);
        w.WriteString(SenderName);
        w.WriteString(TargetPlayerId);
        w.WriteString(Text);
        w.WriteVarInt64(UnixTime);
    }

    public static ChatBroadcastPacket Read(ref BinaryPackReader r) => new()
    {
        ChatChannel = (ChatChannel)r.ReadByte(),
        SenderId = r.ReadString(),
        SenderName = r.ReadString(),
        TargetPlayerId = r.ReadString(),
        Text = r.ReadString(),
        UnixTime = r.ReadVarInt64()
    };
}

public sealed class ReplicaSubscribePacket : IPacket
{
    public PacketType Type => PacketType.ReplicaSubscribe;
    public PacketChannel Channel => PacketChannel.Replica;
    public string TargetSettlementKey { get; set; } = string.Empty;
    public bool RequestControl { get; set; }
    public bool SilentSpectate { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(TargetSettlementKey);
        w.WriteBool(RequestControl);
        if (SilentSpectate) w.WriteByte(1);
    }

    public static ReplicaSubscribePacket Read(ref BinaryPackReader r) => new()
    {
        TargetSettlementKey = r.ReadString(),
        RequestControl = r.ReadBool(),
        SilentSpectate = r.Remaining == 1 && r.ReadByte() == 1
    };
}

public sealed class ReplicaUnsubscribePacket : IPacket
{
    public PacketType Type => PacketType.ReplicaUnsubscribe;
    public PacketChannel Channel => PacketChannel.Replica;
    public string TargetSettlementKey { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w) => w.WriteString(TargetSettlementKey);
    public static ReplicaUnsubscribePacket Read(ref BinaryPackReader r) => new() { TargetSettlementKey = r.ReadString() };
}

/// <summary>
/// Server-fanned delta batch: host sends ONCE to server, server relays to N viewers so host upload never spikes.
/// </summary>
public sealed class ReplicaDeltaBatchPacket : IPacket
{
    public PacketType Type => PacketType.ReplicaDeltaBatch;
    public PacketChannel Channel => PacketChannel.Replica;

    // Local client monotonic time on decode. Never sent or trusted from the wire.
    public long ReceivedAtMs { get; set; }

    public string SettlementKey { get; set; } = string.Empty;
    public string TargetViewerId { get; set; } = string.Empty; // empty = fan-out to friendly viewers; set = fog-clipped stream for specific attacker
    public uint Sequence { get; set; }
    public float HostSimTime { get; set; }
    public bool HasEnvSync { get; set; }
    public int HostTicksGame { get; set; }
    public byte? HostTimeSpeed { get; set; }
    public long HostFrameMs { get; set; }
    public List<ReplicaWorkProgressDto>? WorkProgress { get; set; }
    public ReplicaTurrets? Turrets { get; set; }
    public ReplicaSuppression? Suppression { get; set; }
    public ReplicaColonyStatus? ColonyStatus { get; set; }
    public int HostGameStartAbsTick { get; set; }
    public float HostOutdoorTemp { get; set; }
    public string HostWeatherDefName { get; set; } = string.Empty;
    public bool HasRightPanelSync { get; set; }
    public List<RemoteAlertDto> HostAlerts { get; set; } = new();
    public List<RemoteLetterDto> HostLetters { get; set; } = new();
    public List<CompactPawnDelta> PawnDeltas { get; set; } = new();
    public List<CombatVisualEvent> CombatVisuals { get; set; } = new();
    public byte[] CustomDeltaBlob { get; set; } = Array.Empty<byte>();

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteString(TargetViewerId);
        w.WriteVarUInt32(Sequence);
        w.WriteSingle(HostSimTime);
        w.WriteBool(HasEnvSync);
        if (HasEnvSync)
        {
            w.WriteVarInt32(HostTicksGame);
            w.WriteVarInt32(HostGameStartAbsTick);
            w.WriteSingle(HostOutdoorTemp);
            w.WriteString(HostWeatherDefName);
        }
        w.WriteBool(HasRightPanelSync);
        if (HasRightPanelSync)
        {
            w.WriteList(HostAlerts, static (bw, a) => a.Write(bw));
            w.WriteList(HostLetters, static (bw, l) => l.Write(bw));
        }
        w.WriteList(PawnDeltas, static (bw, p) => p.Write(bw));
        if (CombatVisuals.Count > CombatVisualEvent.MaxPerBatch) throw new InvalidDataException("Too many combat visuals.");
        w.WriteList(CombatVisuals, static (bw, e) => e.Write(bw));
        w.WriteBytes(CustomDeltaBlob);
        w.WriteVarInt64(HostFrameMs);
        w.WriteBool(HostTimeSpeed.HasValue);
        if (HostTimeSpeed is byte speed)
        {
            w.WriteByte(speed);
            if (!HasEnvSync) w.WriteVarInt32(HostTicksGame);
        }
        ReplicaWorkProgressDto.WriteList(w, WorkProgress);
        int combat = w.Length;
        ReplicaTurrets.Write(w, Turrets);
        ReplicaSuppression.Write(w, Suppression);
        if (w.Length >= ProtocolConstants.MaxBulkPayloadBytes)
        {
            w.Rewind(combat);
            ReplicaTurrets.Write(w, null);
            ReplicaSuppression.Write(w, null);
        }
        ReplicaColonyStatus.Write(w, ColonyStatus, ProtocolConstants.MaxBulkPayloadBytes);
        if (TargetViewerId.Length == 0 && HostTimeSpeed is > 0)
            ReplicaWalkRoute.WriteTail(w, PawnDeltas);
    }

    public static ReplicaDeltaBatchPacket Read(ref BinaryPackReader r)
    {
        var p = new ReplicaDeltaBatchPacket
        {
            SettlementKey = r.ReadString(),
            TargetViewerId = r.ReadString(),
            Sequence = r.ReadVarUInt32(),
            HostSimTime = r.ReadSingle()
        };

        p.HasEnvSync = r.ReadBool();
        if (p.HasEnvSync)
        {
            p.HostTicksGame = r.ReadVarInt32();
            p.HostGameStartAbsTick = r.ReadVarInt32();
            p.HostOutdoorTemp = r.ReadSingle();
            p.HostWeatherDefName = r.ReadString();
        }

        p.HasRightPanelSync = r.ReadBool();
        if (p.HasRightPanelSync)
        {
            int aCount = r.ReadListCount();
            p.HostAlerts = new List<RemoteAlertDto>(aCount);
            for (int i = 0; i < aCount; i++) p.HostAlerts.Add(RemoteAlertDto.Read(ref r));

            int lCount = r.ReadListCount();
            p.HostLetters = new List<RemoteLetterDto>(lCount);
            for (int i = 0; i < lCount; i++) p.HostLetters.Add(RemoteLetterDto.Read(ref r));
        }

        int pawnCount = r.ReadListCount();
        p.PawnDeltas = new List<CompactPawnDelta>(pawnCount);
        for (int i = 0; i < pawnCount; i++) p.PawnDeltas.Add(CompactPawnDelta.Read(ref r));

        int fxCount = r.ReadListCount();
        if (fxCount > CombatVisualEvent.MaxPerBatch) throw new InvalidDataException("Too many combat visuals.");
        p.CombatVisuals = new List<CombatVisualEvent>(fxCount);
        for (int i = 0; i < fxCount; i++) p.CombatVisuals.Add(CombatVisualEvent.Read(ref r));

        p.CustomDeltaBlob = r.ReadBytes();
        p.HostFrameMs = r.ReadVarInt64();
        if (r.ReadBool())
        {
            p.HostTimeSpeed = r.ReadByte();
            if (!p.HasEnvSync) p.HostTicksGame = r.ReadVarInt32();
        }
        p.WorkProgress = ReplicaWorkProgressDto.ReadList(ref r);
        p.Turrets = ReplicaTurrets.Read(ref r);
        p.Suppression = ReplicaSuppression.Read(ref r);
        p.ColonyStatus = ReplicaColonyStatus.Read(ref r);
        if (r.Remaining > 0 && p.TargetViewerId.Length == 0 && p.HostTimeSpeed is > 0)
            ReplicaWalkRoute.ReadTail(ref r, p.PawnDeltas);
        return p;
    }
}

public sealed class TransferPreparePacket : IPacket
{
    public PacketType Type => PacketType.TransferPrepare;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string ClientNonce { get; set; } = string.Empty;
    public TransferKind Kind { get; set; }
    public string TargetPlayerId { get; set; } = string.Empty;
    public string TargetSettlementKey { get; set; } = string.Empty;
    public List<string> PawnUids { get; set; } = new();
    public int DeclaredMarketValue { get; set; }
    public string Summary { get; set; } = string.Empty;
    public byte[] PayloadBlob { get; set; } = Array.Empty<byte>();
    public bool HostCanControl { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(ClientNonce);
        w.WriteByte((byte)Kind);
        w.WriteString(TargetPlayerId);
        w.WriteString(TargetSettlementKey);
        w.WriteList(PawnUids, static (bw, id) => bw.WriteString(id));
        w.WriteVarInt32(DeclaredMarketValue);
        w.WriteString(Summary);
        w.WriteBytes(PayloadBlob);
        w.WriteBool(HostCanControl);
    }

    public static TransferPreparePacket Read(ref BinaryPackReader r)
    {
        var p = new TransferPreparePacket
        {
            ClientNonce = r.ReadString(),
            Kind = (TransferKind)r.ReadByte(),
            TargetPlayerId = r.ReadString(),
            TargetSettlementKey = r.ReadString()
        };
        int count = r.ReadListCount();
        p.PawnUids = new List<string>(count);
        for (int i = 0; i < count; i++) p.PawnUids.Add(r.ReadString());
        p.DeclaredMarketValue = r.ReadVarInt32();
        p.Summary = r.ReadString();
        p.PayloadBlob = r.ReadBytes();
        p.HostCanControl = r.Remaining > 0 && r.ReadBool();
        return p;
    }
}

public sealed class TransferResultPacket : IPacket
{
    public PacketType Type => PacketType.TransferResult;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string ClientNonce { get; set; } = string.Empty;
    public string TransferId { get; set; } = string.Empty;
    public TransferState State { get; set; }
    public string Reason { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(ClientNonce);
        w.WriteString(TransferId);
        w.WriteByte((byte)State);
        w.WriteString(Reason);
    }

    public static TransferResultPacket Read(ref BinaryPackReader r) => new()
    {
        ClientNonce = r.ReadString(),
        TransferId = r.ReadString(),
        State = (TransferState)r.ReadByte(),
        Reason = r.ReadString()
    };
}

public sealed class TransferDeliverPacket : IPacket
{
    public PacketType Type => PacketType.TransferDeliver;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string TransferId { get; set; } = string.Empty;
    public TransferKind Kind { get; set; }
    public string FromPlayerId { get; set; } = string.Empty;
    public string FromPlayerName { get; set; } = string.Empty;
    public string TargetSettlementKey { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<string> PawnUids { get; set; } = new();
    public byte[] PayloadBlob { get; set; } = Array.Empty<byte>();
    public bool HostCanControl { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(TransferId);
        w.WriteByte((byte)Kind);
        w.WriteString(FromPlayerId);
        w.WriteString(FromPlayerName);
        w.WriteString(Summary);
        w.WriteList(PawnUids, static (bw, s) => bw.WriteString(s));
        w.WriteBytes(PayloadBlob);
        w.WriteBool(HostCanControl);
        w.WriteString(TargetSettlementKey);
    }

    public static TransferDeliverPacket Read(ref BinaryPackReader r)
    {
        var p = new TransferDeliverPacket
        {
            TransferId = r.ReadString(),
            Kind = (TransferKind)r.ReadByte(),
            FromPlayerId = r.ReadString(),
            FromPlayerName = r.ReadString(),
            Summary = r.ReadString()
        };
        int count = r.ReadListCount();
        p.PawnUids = new List<string>(count);
        for (int i = 0; i < count; i++) p.PawnUids.Add(r.ReadString());
        p.PayloadBlob = r.ReadBytes();
        p.HostCanControl = r.Remaining > 0 && r.ReadBool();
        p.TargetSettlementKey = r.Remaining > 0 ? r.ReadString() : "";
        return p;
    }
}

public sealed class TransferAckPacket : IPacket
{
    public PacketType Type => PacketType.TransferAck;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string TransferId { get; set; } = string.Empty;
    public bool Accepted { get; set; }
    public string Detail { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(TransferId);
        w.WriteBool(Accepted);
        w.WriteString(Detail);
    }

    public static TransferAckPacket Read(ref BinaryPackReader r) => new()
    {
        TransferId = r.ReadString(),
        Accepted = r.ReadBool(),
        Detail = r.ReadString()
    };
}

public sealed class RaidHelpAlertPacket : IPacket
{
    public PacketType Type => PacketType.RaidHelpAlert;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string AlertId { get; set; } = string.Empty;
    public string HostPlayerId { get; set; } = string.Empty;
    public string HostPlayerName { get; set; } = string.Empty;
    public string SettlementKey { get; set; } = string.Empty;
    public string SettlementName { get; set; } = string.Empty;
    public string EnemyFactionLabel { get; set; } = string.Empty;
    public float ThreatPoints { get; set; }
    public bool AllowDropPodAid { get; set; } = true;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(AlertId);
        w.WriteString(HostPlayerId);
        w.WriteString(HostPlayerName);
        w.WriteString(SettlementKey);
        w.WriteString(SettlementName);
        w.WriteString(EnemyFactionLabel);
        w.WriteSingle(ThreatPoints);
        w.WriteBool(AllowDropPodAid);
    }

    public static RaidHelpAlertPacket Read(ref BinaryPackReader r) => new()
    {
        AlertId = r.ReadString(),
        HostPlayerId = r.ReadString(),
        HostPlayerName = r.ReadString(),
        SettlementKey = r.ReadString(),
        SettlementName = r.ReadString(),
        EnemyFactionLabel = r.ReadString(),
        ThreatPoints = r.ReadSingle(),
        AllowDropPodAid = r.ReadBool()
    };
}

public sealed class AdminCommandPacket : IPacket
{
    public PacketType Type => PacketType.AdminCommand;
    public PacketChannel Channel => PacketChannel.Admin;
    public string RequestId { get; set; } = string.Empty;
    public string CommandLine { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(RequestId);
        w.WriteString(CommandLine);
    }

    public static AdminCommandPacket Read(ref BinaryPackReader r) => new()
    {
        RequestId = r.ReadString(),
        CommandLine = r.ReadString()
    };
}

public sealed class AdminResponsePacket : IPacket
{
    public PacketType Type => PacketType.AdminResponse;
    public PacketChannel Channel => PacketChannel.Admin;
    public string RequestId { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public string Output { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(RequestId);
        w.WriteBool(Ok);
        w.WriteString(Output);
    }

    public static AdminResponsePacket Read(ref BinaryPackReader r) => new()
    {
        RequestId = r.ReadString(),
        Ok = r.ReadBool(),
        Output = r.ReadString()
    };
}

public static class PacketRegistry
{
    public static byte[] SerializePayload(IPacket packet)
    {
        using var w = new BinaryPackWriter(256);
        packet.Write(w);
        return w.ToArray();
    }

    // Resolve the packet type before interpreting the payload.
    public static IPacket DeserializePayload(PacketType type, ReadOnlySpan<byte> payload)
    {
        var r = new BinaryPackReader(payload);
        return type switch
        {
            PacketType.ManagedSave => ManagedSavePacket.Read(ref r),
            PacketType.Hello => HelloPacket.Read(ref r),
            PacketType.Welcome => WelcomePacket.Read(ref r),
            PacketType.Reject => RejectPacket.Read(ref r),
            PacketType.Ping => PingPacket.Read(ref r),
            PacketType.Pong => PongPacket.Read(ref r),
            PacketType.ServerNotice => ServerNoticePacket.Read(ref r),
            PacketType.PlayerList => PlayerListPacket.Read(ref r),
            PacketType.SettlementRegister => SettlementRegisterPacket.Read(ref r),
            PacketType.SettlementList => SettlementListPacket.Read(ref r),
            PacketType.Land => LandPacket.Read(ref r),
            PacketType.ColonyStatsHeartbeat => ColonyStatsHeartbeatPacket.Read(ref r),
            PacketType.ChatSend => ChatSendPacket.Read(ref r),
            PacketType.ChatBroadcast => ChatBroadcastPacket.Read(ref r),
            PacketType.DiplomacyAction => DiplomacyActionPacket.Read(ref r),
            PacketType.DiplomacyState => DiplomacyStatePacket.Read(ref r),
            PacketType.WorldPointer => WorldPointerPacket.Read(ref r),
            PacketType.TravelState => TravelStatePacket.Read(ref r),
            PacketType.ExchangePost => ExchangePostPacket.Read(ref r),
            PacketType.LogisticsHistory => LogisticsHistoryPacket.Read(ref r),
            PacketType.ExchangeList => ExchangeListPacket.Read(ref r),
            PacketType.ExchangeBuy => ExchangeBuyPacket.Read(ref r),
            PacketType.ExchangeCancel => ExchangeCancelPacket.Read(ref r),
            PacketType.ExchangeActionResult => ExchangeActionResultPacket.Read(ref r),
            PacketType.ReplicaSubscribe => ReplicaSubscribePacket.Read(ref r),
            PacketType.ReplicaUnsubscribe => ReplicaUnsubscribePacket.Read(ref r),
            PacketType.ReplicaSnapshotChunk => ReplicaSnapshotChunkPacket.Read(ref r),
            PacketType.ReplicaDeltaBatch => ReplicaDeltaBatchPacket.Read(ref r),
            PacketType.ReplicaStreamState => ReplicaStreamStatePacket.Read(ref r),
            PacketType.ReplicaViewport => ReplicaViewportPacket.Read(ref r),
            PacketType.CoopJoinRequest => CoopJoinRequestPacket.Read(ref r),
            PacketType.CoopJoinDecision => CoopJoinDecisionPacket.Read(ref r),
            PacketType.RemoteCommand => RemoteCommandPacket.Read(ref r),
            PacketType.CoopSelection => CoopSelectionPacket.Read(ref r),
            PacketType.RemoteReply => RemoteReplyPacket.Read(ref r),
            PacketType.PermissionUpdate => PermissionUpdatePacket.Read(ref r),
            PacketType.RemoteLogisticsQuery => RemoteLogisticsQueryPacket.Read(ref r),
            PacketType.RemoteLogisticsSnapshot => RemoteLogisticsSnapshotPacket.Read(ref r),
            PacketType.RemoteLogisticsMutate => RemoteLogisticsMutatePacket.Read(ref r),
            PacketType.TransferPrepare => TransferPreparePacket.Read(ref r),
            PacketType.TransferResult => TransferResultPacket.Read(ref r),
            PacketType.TransferDeliver => TransferDeliverPacket.Read(ref r),
            PacketType.TransferAck => TransferAckPacket.Read(ref r),
            PacketType.PawnReturnRequest => PawnReturnRequestPacket.Read(ref r),
            PacketType.PawnRevoked => PawnRevokedPacket.Read(ref r),
            PacketType.SupportControl => SupportControlPacket.Read(ref r),
            PacketType.RaidHelpAlert => RaidHelpAlertPacket.Read(ref r),
            PacketType.WarAttackRequest => WarAttackRequestPacket.Read(ref r),
            PacketType.WarBattleStatus => WarBattleStatusPacket.Read(ref r),
            PacketType.WarRetreatRequest => WarRetreatRequestPacket.Read(ref r),
            PacketType.WarSettlementReport => WarSettlementReportPacket.Read(ref r),
            PacketType.RansomList => RansomListPacket.Read(ref r),
            PacketType.RansomAction => RansomActionPacket.Read(ref r),
            PacketType.AdminCommand => AdminCommandPacket.Read(ref r),
            PacketType.AdminResponse => AdminResponsePacket.Read(ref r),
            _ => throw new InvalidDataException($"Unknown packet type: 0x{(ushort)type:X4}")
        };
    }
}
