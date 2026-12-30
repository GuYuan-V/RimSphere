namespace RimSphere.Protocol;

public static class ProtocolConstants
{
    public const ushort ProtocolVersion = 7;
    public const int DefaultPort = 25670;
    public const int DefaultDirectoryPort = 25672;
    public const int DefaultWebPanelPort = 25673;
    public const string DefaultPublicDirectoryUrl = "";

    /// <summary>Frame safety caps to protect 10+ player public servers from memory abuse.</summary>
    public const int MaxControlPayloadBytes = 256 * 1024;
    public const int MaxBulkPayloadBytes = 512 * 1024;
    public const int MaxListLength = 262144;
    public const int MaxStringLength = 16384;

    /// <summary>Adaptive compression thresholds tuned for low CPU + low bandwidth.</summary>
    public const int DeflateThresholdBytes = 192;
    public const int BrotliThresholdBytes = 2048;

    public const int HeartbeatIntervalMs = 1500;
    public const int ConnectionTimeoutMs = 20000;
}

public enum CompressionKind : byte
{
    None = 0,
    Deflate = 1,
    Brotli = 2
}

public enum PacketChannel : byte
{
    Session = 0,
    World = 1,
    Replica = 2,
    Control = 3,
    Transfer = 4,
    Admin = 5
}

public enum PacketType : ushort
{
    // 0x0001 - 0x00FF: Session & Handshake
    Hello = 0x0001,
    Welcome = 0x0002,
    Reject = 0x0003,
    Ping = 0x0004,
    Pong = 0x0005,
    ServerNotice = 0x0006,
    DisconnectNotice = 0x0007,

    // 0x0100 - 0x01FF: Shared Planet, Diplomacy & Chat
    WorldSnapshot = 0x0100,
    PlayerList = 0x0101,
    SettlementRegister = 0x0102,
    SettlementList = 0x0103,
    ColonyStatsHeartbeat = 0x0104,
    ChatSend = 0x0105,
    ChatBroadcast = 0x0106,
    DiplomacyAction = 0x0107,
    DiplomacyState = 0x0108,
    WorldPointer = 0x0109,
    TravelState = 0x010a,
    Land = 0x010b,
    ExchangePost = 0x0110,
    ExchangeList = 0x0111,
    ExchangeBuy = 0x0112,
    ExchangeCancel = 0x0113,
    ExchangeActionResult = 0x0114,

    // 0x0200 - 0x02FF: On-Demand Live Replica Stream (1-to-N Server Fan-out)
    ReplicaSubscribe = 0x0200,
    ReplicaUnsubscribe = 0x0201,
    ReplicaSnapshotChunk = 0x0202,
    ReplicaDeltaBatch = 0x0203,
    ReplicaCombatVisualBatch = 0x0204,
    ReplicaStreamState = 0x0205,
    CoopSelection = 0x0206,
    ReplicaViewport = 0x0207,

    // 0x0300 - 0x03FF: Remote Control, Co-op & Generic Mod Gizmos
    CoopJoinRequest = 0x0300,
    CoopJoinDecision = 0x0301,
    RemoteCommand = 0x0302,
    RemoteReply = 0x0303,
    RemoteGizmoList = 0x0304,
    PermissionUpdate = 0x0305,
    RemoteLogisticsQuery = 0x0310,
    RemoteLogisticsSnapshot = 0x0311,
    RemoteLogisticsMutate = 0x0312,

    // 0x0400 - 0x04FF: Escrow Anti-Dupe Transfers, Raid Help & PvP
    TransferPrepare = 0x0400,
    TransferResult = 0x0401,
    TransferDeliver = 0x0402,
    TransferAck = 0x0403,
    PawnReturnRequest = 0x0404,
    PawnRevoked = 0x0405,
    ManagedSave = 0x0406,
    LogisticsHistory = 0x0407,
    RaidHelpAlert = 0x0410,
    RaidReinforceRequest = 0x0411,
    SupportControl = 0x0412,
    WarAttackRequest = 0x0420,
    WarBattleStatus = 0x0421,
    WarRetreatRequest = 0x0422,
    WarSettlementReport = 0x0423,
    RansomList = 0x0430,
    RansomAction = 0x0431,

    // 0x0500 - 0x05FF: Public Server Administration
    AdminCommand = 0x0500,
    AdminResponse = 0x0501
}

public enum PlayerRole : byte
{
    Player = 0,
    Moderator = 1,
    Admin = 2,
    SuperAdmin = 3
}

public enum PlayMode : byte
{
    Independent = 0,
    PureCoop = 1
}

public enum RejectReason : byte
{
    Unknown = 0,
    ProtocolMismatch = 1,
    GameVersionMismatch = 2,
    ModMismatch = 3,
    WrongPassword = 4,
    ServerFull = 5,
    Banned = 6,
    AuthFailed = 7,
    InvalidName = 8,
    WorldSeedMismatch = 9,
    DevModeBlocked = 10,
    DuplicateSession = 11
}

public enum DiplomacyRelation : byte
{
    Neutral = 0,
    Ally = 1,
    Hostile = 2
}

public enum ChatChannel : byte
{
    Global = 0,
    Alliance = 1,
    Private = 2,
    System = 3
}

public enum TransferKind : byte
{
    GiftItems = 0,
    ExchangeLot = 1,
    VisitSupportPawns = 2,
    RaidReinforcePawns = 3,
    WarAttackPawns = 4,
    PawnReturn = 5,
    ExchangePawn = 6
}

public enum TransferState : byte
{
    Prepared = 0,
    Locked = 1,
    Delivered = 2,
    Committed = 3,
    Rejected = 4,
    Aborted = 5
}

public enum PawnLocationState : byte
{
    Home = 0,
    InTransit = 1,
    AtRemoteHost = 2,
    Returning = 3,
    Dead = 4,
    Revoked = 5
}
