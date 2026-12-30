namespace RimSphere.Protocol;

[Flags]
public enum ColonyPermissionFlags : uint
{
    None = 0,
    View = 1u << 0,
    ControlOwnGuests = 1u << 1,
    ControlHostPawns = 1u << 2,
    BuildAndPlan = 1u << 3,
    ManageLogistics = 1u << 4,
    SpeedHint = 1u << 5,
    DeveloperTools = 1u << 6,
    RequestGravshipLaunch = 1u << 7,

    // Fine-grained permissions (Round 43 / v6.27)
    ManageResearch = 1u << 8,
    AcceptQuests = 1u << 9,
    CancelQuests = 1u << 10,
    UseShuttle = 1u << 11,
    ShuttleHostileAttack = 1u << 12,
    ManageWorkSchedule = 1u << 13,
    ManageZonesAndStorage = 1u << 14,
    ManageBillsAndForbid = 1u << 15,
    ManageTurretsAndComponents = 1u << 16,

    /// <summary>
    /// Marks explicit fine-grained evaluation so legacy 8-bit masks without this flag
    /// retain umbrella compatibility while granular masks evaluate every bit independently.
    /// </summary>
    Granular = 1u << 24,

    AllGrantableWithoutDev =
        View | ControlOwnGuests | ControlHostPawns | BuildAndPlan | ManageLogistics | SpeedHint |
        RequestGravshipLaunch | ManageResearch | AcceptQuests | CancelQuests | UseShuttle |
        ShuttleHostileAttack | ManageWorkSchedule | ManageZonesAndStorage | ManageBillsAndForbid |
        ManageTurretsAndComponents | Granular,

    DefaultCoopMember =
        View | ControlOwnGuests | ControlHostPawns | BuildAndPlan | ManageLogistics | SpeedHint |
        ManageResearch | AcceptQuests | UseShuttle | ManageWorkSchedule | ManageZonesAndStorage |
        ManageBillsAndForbid | ManageTurretsAndComponents | Granular,

    DefaultAllyVisitor = View | ControlOwnGuests
}

public static class ColonyPermissionHelper
{
    public static bool IsGranular(this ColonyPermissionFlags perms) =>
        (perms & ColonyPermissionFlags.Granular) != 0 || ((uint)perms >> 8) != 0;

    public static bool CanControlHostPawns(this ColonyPermissionFlags perms) =>
        (perms & ColonyPermissionFlags.ControlHostPawns) != 0;

    public static bool CanControlOwnGuests(this ColonyPermissionFlags perms) =>
        (perms & ColonyPermissionFlags.ControlOwnGuests) != 0;

    public static bool CanBuildAndPlan(this ColonyPermissionFlags perms) =>
        (perms & ColonyPermissionFlags.BuildAndPlan) != 0;

    public static bool CanRequestGravshipLaunch(this ColonyPermissionFlags perms) =>
        (perms & ColonyPermissionFlags.RequestGravshipLaunch) != 0;

    public static bool CanManageResearch(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.ManageResearch) != 0
            : (perms & ColonyPermissionFlags.BuildAndPlan) != 0;

    public static bool CanManageTurretsAndComponents(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.ManageTurretsAndComponents) != 0
            : (perms & ColonyPermissionFlags.BuildAndPlan) != 0;

    public static bool CanManageWorkSchedule(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.ManageWorkSchedule) != 0
            : (perms & ColonyPermissionFlags.ManageLogistics) != 0;

    public static bool CanManageZonesAndStorage(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.ManageZonesAndStorage) != 0
            : (perms & ColonyPermissionFlags.ManageLogistics) != 0;

    public static bool CanPlanZones(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.ManageZonesAndStorage) != 0
            : (perms & ColonyPermissionFlags.BuildAndPlan) != 0;

    public static bool CanManageBillsAndForbid(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.ManageBillsAndForbid) != 0
            : (perms & ColonyPermissionFlags.ManageLogistics) != 0;

    public static bool CanAcceptQuests(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.AcceptQuests) != 0
            : (perms & ColonyPermissionFlags.BuildAndPlan) != 0;

    public static bool CanCancelQuests(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.CancelQuests) != 0
            : (perms & ColonyPermissionFlags.BuildAndPlan) != 0;

    public static bool CanUseShuttle(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.UseShuttle) != 0
            : (perms & ColonyPermissionFlags.ControlHostPawns) != 0;

    public static bool CanShuttleAttackOrVisit(this ColonyPermissionFlags perms) =>
        perms.IsGranular()
            ? (perms & ColonyPermissionFlags.ShuttleHostileAttack) != 0
            : (perms & ColonyPermissionFlags.RequestGravshipLaunch) != 0;

    public static bool HasAnyLogisticsPermission(this ColonyPermissionFlags perms) =>
        perms.CanManageWorkSchedule() || perms.CanManageZonesAndStorage() || perms.CanManageBillsAndForbid();

    /// <summary>
    /// Converts a legacy 8-bit umbrella grant into its equivalent explicit granular mask
    /// so editors and UI toggles accurately reflect effective permissions.
    /// </summary>
    public static ColonyPermissionFlags ToGranular(this ColonyPermissionFlags perms)
    {
        if (perms.IsGranular())
            return perms | ColonyPermissionFlags.Granular;

        var result = (perms & (ColonyPermissionFlags.View |
                               ColonyPermissionFlags.ControlOwnGuests |
                               ColonyPermissionFlags.ControlHostPawns |
                               ColonyPermissionFlags.BuildAndPlan |
                               ColonyPermissionFlags.ManageLogistics |
                               ColonyPermissionFlags.SpeedHint |
                               ColonyPermissionFlags.DeveloperTools |
                               ColonyPermissionFlags.RequestGravshipLaunch))
                     | ColonyPermissionFlags.Granular;

        if ((perms & ColonyPermissionFlags.BuildAndPlan) != 0)
            result |= ColonyPermissionFlags.ManageResearch |
                      ColonyPermissionFlags.ManageTurretsAndComponents |
                      ColonyPermissionFlags.AcceptQuests |
                      ColonyPermissionFlags.CancelQuests;
        if ((perms & ColonyPermissionFlags.ManageLogistics) != 0)
            result |= ColonyPermissionFlags.ManageWorkSchedule |
                      ColonyPermissionFlags.ManageZonesAndStorage |
                      ColonyPermissionFlags.ManageBillsAndForbid;
        if ((perms & ColonyPermissionFlags.ControlHostPawns) != 0)
            result |= ColonyPermissionFlags.UseShuttle;
        if ((perms & ColonyPermissionFlags.RequestGravshipLaunch) != 0)
            result |= ColonyPermissionFlags.ShuttleHostileAttack;
        return result;
    }

    /// <summary>
    /// Keeps legacy umbrella bits aligned when toggling granular flags from the editor.
    /// </summary>
    public static ColonyPermissionFlags SyncLegacyBits(this ColonyPermissionFlags perms)
    {
        if (!perms.IsGranular()) return perms;
        bool anyLog = (perms & (ColonyPermissionFlags.ManageWorkSchedule |
                                ColonyPermissionFlags.ManageZonesAndStorage |
                                ColonyPermissionFlags.ManageBillsAndForbid)) != 0;
        if (anyLog) perms |= ColonyPermissionFlags.ManageLogistics;
        else perms &= ~ColonyPermissionFlags.ManageLogistics;
        return perms;
    }
}

public enum RemoteCommandKind : byte
{
    DraftToggle = 1,
    FireAtWillToggle = 2,
    GotoCell = 3,
    FloatMenuQuery = 4,
    FloatMenuInvoke = 5,
    DesignateBuild = 6,
    DesignateOrder = 7,
    ToggleForbid = 8,
    SetWorkPriority = 9,
    QueryGizmos = 10,
    TriggerGizmo = 11,
    SetResearchProject = 12,
    RefreshColonyPanels = 13,
    EditZone = 14,
    EditBill = 15,
    EditPawn = 16,
    EditBed = 17,
    EditGrower = 18,
    EditTurret = 19,
    QueryComponents = 20,
    EditComponent = 21,
    EditTravel = 22,
    EditQuest = 23,
    DeveloperSpawn = 24,
    DeveloperNeed = 25,
    DeveloperBuild = 26,
    GodHandMove = 27,
    ModAction = 28
}

public sealed class RemoteMenuOptionDto
{
    public string Label { get; set; } = string.Empty;
    public bool Disabled { get; set; }
    public int TargetId { get; set; }
    // Display metadata lives in the optional reply tail, never in the base option.
    public int IconThingId { get; set; }
    public string IconDef { get; set; } = string.Empty;
    public string IconPath { get; set; } = string.Empty;
    public int IconColor { get; set; } = -1;
    public int Priority { get; set; }
    public int Order { get; set; }
    public bool IsGoto { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(Label);
        w.WriteBool(Disabled);
        w.WriteVarInt32(TargetId);
    }

    public static RemoteMenuOptionDto Read(ref BinaryPackReader r) => new()
    {
        Label = r.ReadString(),
        Disabled = r.ReadBool(),
        TargetId = r.ReadVarInt32()
    };
}

// The original optional boolean remains 0/1. Only RoomInfo-capable hosts
// receive the additional modes for mixed and coordinates-only viewers.
public enum ReplicaPositionMode : byte
{
    Coordinates = 0,
    AdaptiveRoutes = 1,
    FullRateWithRoutes = 2,
    ViewportCoordinates = 3
}

public sealed class ReplicaStreamStatePacket : IPacket
{
    public PacketType Type => PacketType.ReplicaStreamState;
    public PacketChannel Channel => PacketChannel.Replica;

    public string SettlementKey { get; set; } = string.Empty;
    public int ViewerCount { get; set; }
    public bool ShouldStream { get; set; }
    public bool RequestSnapshot { get; set; }
    public string TargetViewerId { get; set; } = string.Empty;
    public bool IsHostileFoggedViewer { get; set; }
    public ReplicaPositionMode PositionMode { get; set; }
    public int SilentViewerCount { get; set; }
    public bool AllowRouteCadence
    {
        get => PositionMode == ReplicaPositionMode.AdaptiveRoutes;
        set => PositionMode = value ? ReplicaPositionMode.AdaptiveRoutes : ReplicaPositionMode.Coordinates;
    }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteVarInt32(ViewerCount);
        w.WriteBool(ShouldStream);
        w.WriteBool(RequestSnapshot);
        w.WriteString(TargetViewerId);
        w.WriteBool(IsHostileFoggedViewer);
        if (PositionMode != ReplicaPositionMode.Coordinates || SilentViewerCount > 0)
        {
            byte modeByte = (byte)((byte)PositionMode | (SilentViewerCount > 0 ? 0x80 : 0));
            w.WriteByte(modeByte);
            if (SilentViewerCount > 0) w.WriteVarInt32(SilentViewerCount);
        }
    }

    public static ReplicaStreamStatePacket Read(ref BinaryPackReader r)
    {
        var pkt = new ReplicaStreamStatePacket
        {
            SettlementKey = r.ReadString(),
            ViewerCount = r.ReadVarInt32(),
            ShouldStream = r.ReadBool(),
            RequestSnapshot = r.ReadBool(),
            TargetViewerId = r.ReadString(),
            IsHostileFoggedViewer = r.ReadBool()
        };
        if (r.Remaining > 0)
        {
            byte modeByte = r.ReadByte();
            pkt.PositionMode = (modeByte & 0x7F) switch
            {
                1 => ReplicaPositionMode.AdaptiveRoutes,
                2 => ReplicaPositionMode.FullRateWithRoutes,
                3 => ReplicaPositionMode.ViewportCoordinates,
                _ => ReplicaPositionMode.Coordinates
            };
            if ((modeByte & 0x80) != 0 && r.Remaining > 0)
                pkt.SilentViewerCount = Math.Max(0, r.ReadVarInt32());
        }
        return pkt;
    }
}

public sealed class ReplicaSnapshotChunkPacket : IPacket
{
    public PacketType Type => PacketType.ReplicaSnapshotChunk;
    public PacketChannel Channel => PacketChannel.Replica;

    public string SettlementKey { get; set; } = string.Empty;
    public string TargetViewerId { get; set; } = string.Empty;
    public uint SnapshotId { get; set; }
    public ushort ChunkIndex { get; set; }
    public ushort TotalChunks { get; set; }
    public byte[] ChunkBytes { get; set; } = Array.Empty<byte>();
    public bool IsHostileFoggedViewer { get; set; }
    // Older relays re-encode the chunk and strip this optional capability.
    public bool SupportsViewport { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteString(TargetViewerId);
        w.WriteVarUInt32(SnapshotId);
        w.WriteUInt16(ChunkIndex);
        w.WriteUInt16(TotalChunks);
        w.WriteBytes(ChunkBytes);
        w.WriteBool(IsHostileFoggedViewer);
        if (SupportsViewport) w.WriteByte(1);
    }

    public static ReplicaSnapshotChunkPacket Read(ref BinaryPackReader r) => new()
    {
        SettlementKey = r.ReadString(),
        TargetViewerId = r.ReadString(),
        SnapshotId = r.ReadVarUInt32(),
        ChunkIndex = r.ReadUInt16(),
        TotalChunks = r.ReadUInt16(),
        ChunkBytes = r.ReadBytes(),
        IsHostileFoggedViewer = r.ReadBool(),
        SupportsViewport = r.Remaining == 1 && r.ReadByte() == 1
    };
}

/// <summary>Inclusive map cells. An inactive view requests normal map-wide cadence.</summary>
public sealed class ReplicaViewportPacket : IPacket
{
    public PacketType Type => PacketType.ReplicaViewport;
    public PacketChannel Channel => PacketChannel.Replica;
    public string SettlementKey { get; set; } = string.Empty;
    public string ViewerId { get; set; } = string.Empty;
    public uint SnapshotId { get; set; }
    public bool Active { get; set; }
    public ushort MinX { get; set; }
    public ushort MinZ { get; set; }
    public ushort MaxX { get; set; }
    public ushort MaxZ { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteString(ViewerId);
        w.WriteVarUInt32(SnapshotId);
        w.WriteBool(Active);
        if (!Active) return;
        w.WriteUInt16(MinX);
        w.WriteUInt16(MinZ);
        w.WriteUInt16(MaxX);
        w.WriteUInt16(MaxZ);
    }

    public static ReplicaViewportPacket Read(ref BinaryPackReader r)
    {
        var view = new ReplicaViewportPacket
        {
            SettlementKey = r.ReadString(), ViewerId = r.ReadString(),
            SnapshotId = r.ReadVarUInt32(), Active = r.ReadBool()
        };
        if (view.Active)
        {
            view.MinX = r.ReadUInt16();
            view.MinZ = r.ReadUInt16();
            view.MaxX = r.ReadUInt16();
            view.MaxZ = r.ReadUInt16();
        }
        if (r.Remaining != 0) throw new InvalidDataException("Invalid viewport payload.");
        return view;
    }
}

public sealed class CoopJoinRequestPacket : IPacket
{
    public PacketType Type => PacketType.CoopJoinRequest;
    public PacketChannel Channel => PacketChannel.Control;

    public string TargetSettlementKey { get; set; } = string.Empty;
    public string RequesterPlayerId { get; set; } = string.Empty;
    public string RequesterName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    // v6.3 requires an exact one-byte Hello extension. Negotiate the optional
    // mixed layout here, where earlier servers ignore trailing fields.
    public bool SupportsCompactRoutes { get; set; }
    public bool SupportsModAlignList { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(TargetSettlementKey);
        w.WriteString(RequesterPlayerId);
        w.WriteString(RequesterName);
        w.WriteString(Message);
        byte flags = (byte)((SupportsCompactRoutes ? 1 : 0) | (SupportsModAlignList ? 2 : 0));
        if (flags != 0) w.WriteByte(flags);
    }

    public static CoopJoinRequestPacket Read(ref BinaryPackReader r)
    {
        var pkt = new CoopJoinRequestPacket
        {
            TargetSettlementKey = r.ReadString(),
            RequesterPlayerId = r.ReadString(),
            RequesterName = r.ReadString(),
            Message = r.ReadString()
        };
        if (r.Remaining == 1)
        {
            byte flags = r.ReadByte();
            pkt.SupportsCompactRoutes = (flags & 1) != 0;
            pkt.SupportsModAlignList = (flags & 2) != 0;
        }
        return pkt;
    }
}

public sealed class CoopJoinDecisionPacket : IPacket
{
    public PacketType Type => PacketType.CoopJoinDecision;
    public PacketChannel Channel => PacketChannel.Control;

    public string TargetSettlementKey { get; set; } = string.Empty;
    public string RequesterPlayerId { get; set; } = string.Empty;
    public bool Approved { get; set; }
    public ColonyPermissionFlags GrantedPermissions { get; set; }
    public string Reason { get; set; } = string.Empty;
    // A dedicated server's defaults can differ from the save the owner actually loaded.
    public WorldParamsDto? HostWorld { get; set; }
    // Sent on mod-mismatch rejection when the requester opted in via SupportsModAlignList.
    public List<ModDescriptor> HostRequiredMods { get; set; } = new();
    public List<string> BlockedModIds { get; set; } = new();

    private const byte JoinExtMagic0 = 0x7D;
    private const byte JoinExtMagic1 = 0xE7;
    private const byte JoinModMismatchMagic0 = 0x7D;
    private const byte JoinModMismatchMagic1 = 0xE8;
    private const byte JoinNoWorldSentinel = 0xFF;
    private const byte JoinNpcLayoutMagic0 = 0x4E;
    private const byte JoinNpcLayoutMagic1 = 0x4C;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(TargetSettlementKey);
        w.WriteString(RequesterPlayerId);
        w.WriteBool(Approved);
        w.WriteByte((byte)((uint)GrantedPermissions & 0xFFu));
        w.WriteString(Reason);
        if (!Approved)
        {
            if (HostRequiredMods.Count > 0 || BlockedModIds.Count > 0)
            {
                w.WriteByte(JoinModMismatchMagic0);
                w.WriteByte(JoinModMismatchMagic1);
                w.WriteList(HostRequiredMods, static (bw, m) => m.Write(bw, includeContent: true));
                w.WriteList(BlockedModIds, static (bw, id) => bw.WriteString(id));
            }
            return;
        }
        uint ext = (uint)GrantedPermissions >> 8;
        if (HostWorld != null)
        {
            HostWorld.Write(w);
            if (ext != 0)
            {
                w.WriteByte(JoinExtMagic0);
                w.WriteByte(JoinExtMagic1);
                w.WriteVarUInt32(ext);
            }
            if (HostWorld.NpcFactions.Count > 0 || HostWorld.NpcSettlements.Count > 0 || HostWorld.NpcWorldObjects.Count > 0)
            {
                w.WriteByte(JoinNpcLayoutMagic0);
                w.WriteByte(JoinNpcLayoutMagic1);
                HostWorld.WriteNpcWorldLayout(w);
            }
        }
        else if (ext != 0)
        {
            w.WriteByte(JoinNoWorldSentinel);
            w.WriteByte(JoinExtMagic0);
            w.WriteByte(JoinExtMagic1);
            w.WriteVarUInt32(ext);
        }
    }

    // Read the command envelope before the type-specific fields.
    public static CoopJoinDecisionPacket Read(ref BinaryPackReader r)
    {
        var pkt = new CoopJoinDecisionPacket
        {
            TargetSettlementKey = r.ReadString(),
            RequesterPlayerId = r.ReadString(),
            Approved = r.ReadBool(),
            GrantedPermissions = (ColonyPermissionFlags)r.ReadByte(),
            Reason = r.ReadString()
        };
        if (!pkt.Approved)
        {
            if (r.Remaining >= 2)
            {
                var peek = r;
                if (peek.ReadByte() == JoinModMismatchMagic0 && peek.ReadByte() == JoinModMismatchMagic1)
                {
                    r = peek;
                    int modCount = r.ReadListCount();
                    pkt.HostRequiredMods = new List<ModDescriptor>(modCount);
                    for (int i = 0; i < modCount; i++) pkt.HostRequiredMods.Add(ModDescriptor.Read(ref r, includeContent: true));
                    int blockedCount = r.ReadListCount();
                    pkt.BlockedModIds = new List<string>(blockedCount);
                    for (int i = 0; i < blockedCount; i++) pkt.BlockedModIds.Add(r.ReadString());
                }
            }
            return pkt;
        }
        if (r.Remaining > 0)
        {
            bool noWorldExt = false;
            if (r.Remaining >= 4)
            {
                var peek = r;
                if (peek.ReadByte() == JoinNoWorldSentinel &&
                    peek.ReadByte() == JoinExtMagic0 &&
                    peek.ReadByte() == JoinExtMagic1)
                {
                    uint ext = peek.ReadVarUInt32();
                    pkt.GrantedPermissions |= (ColonyPermissionFlags)(ext << 8);
                    r = peek;
                    noWorldExt = true;
                }
            }
            if (!noWorldExt)
            {
                pkt.HostWorld = WorldParamsDto.Read(ref r);
                if (r.Remaining >= 3)
                {
                    var tail = r;
                    if (tail.ReadByte() == JoinExtMagic0 && tail.ReadByte() == JoinExtMagic1)
                    {
                        uint ext = tail.ReadVarUInt32();
                        pkt.GrantedPermissions |= (ColonyPermissionFlags)(ext << 8);
                        r = tail;
                    }
                }
                if (r.Remaining >= 2)
                {
                    var npcTail = r;
                    if (npcTail.ReadByte() == JoinNpcLayoutMagic0 && npcTail.ReadByte() == JoinNpcLayoutMagic1)
                    {
                        pkt.HostWorld.ReadNpcWorldLayout(ref npcTail);
                        r = npcTail;
                    }
                }
            }
        }
        return pkt;
    }
}

public sealed class PermissionUpdatePacket : IPacket
{
    public PacketType Type => PacketType.PermissionUpdate;
    public PacketChannel Channel => PacketChannel.Control;

    public string SettlementKey { get; set; } = string.Empty;
    public string TargetPlayerId { get; set; } = string.Empty; // A specific, currently approved member.
    public ColonyPermissionFlags Permissions { get; set; }
    public List<int> LockedHostPawnIds { get; set; } = new();
    public bool RevokeMembership { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteString(TargetPlayerId);
        w.WriteByte((byte)((uint)Permissions & 0xFFu));
        w.WriteList(LockedHostPawnIds, static (bw, id) => bw.WriteVarInt32(id));
        uint ext = (uint)Permissions >> 8;
        if (RevokeMembership || ext != 0)
        {
            byte tailFlags = (byte)((RevokeMembership ? 1 : 0) | (ext != 0 ? 2 : 0));
            w.WriteByte(tailFlags);
            if (ext != 0) w.WriteVarUInt32(ext);
        }
    }

    public static PermissionUpdatePacket Read(ref BinaryPackReader r)
    {
        var p = new PermissionUpdatePacket
        {
            SettlementKey = r.ReadString(),
            TargetPlayerId = r.ReadString(),
            Permissions = (ColonyPermissionFlags)r.ReadByte()
        };
        int count = r.ReadListCount();
        p.LockedHostPawnIds = new List<int>(count);
        for (int i = 0; i < count; i++) p.LockedHostPawnIds.Add(r.ReadVarInt32());
        if (r.Remaining > 0)
        {
            byte tailFlags = r.ReadByte();
            p.RevokeMembership = (tailFlags & 1) != 0;
            if ((tailFlags & 2) != 0 && r.Remaining > 0)
                p.Permissions |= (ColonyPermissionFlags)(r.ReadVarUInt32() << 8);
        }
        return p;
    }
}

public sealed class RemoteCommandPacket : IPacket
{
    public PacketType Type => PacketType.RemoteCommand;
    public PacketChannel Channel => PacketChannel.Control;

    public string RequestId { get; set; } = string.Empty;
    public string SettlementKey { get; set; } = string.Empty;
    public string SenderPlayerId { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public RemoteCommandKind Kind { get; set; }
    // Always replaced at the relay. Guest ownership alone cannot unlock host pawns.
    public bool MayControlHostPawns { get; set; }
    public List<int> PawnIds { get; set; } = new();
    public float ClickX { get; set; }
    public float ClickZ { get; set; }
    public List<int> ClickedThingIds { get; set; } = new();
    public bool BoolFlag { get; set; }
    public string DefName { get; set; } = string.Empty;
    public string StuffDefName { get; set; } = string.Empty;
    public byte Rotation { get; set; }
    public List<int> PackedCells { get; set; } = new();
    public string Label { get; set; } = string.Empty;
    public int IntValue { get; set; }
    public ReplicaZoneEdit? ZoneEdit { get; set; }
    public ReplicaBillEdit? BillEdit { get; set; }
    public ReplicaPawnEdit? PawnEdit { get; set; }

    public static int PackCell(int x, int z) => (x & 0xFFFF) | ((z & 0xFFFF) << 16);
    public bool IsDeveloperAction => Kind is RemoteCommandKind.DeveloperSpawn or RemoteCommandKind.DeveloperNeed
        or RemoteCommandKind.DeveloperBuild or RemoteCommandKind.GodHandMove;

    // Only concrete, bounded actions. Never accept debug action names or delegates.
    public bool ValidDeveloperAction()
    {
        if (!IsDeveloperAction || DefName.Length is 0 or > 200 || StuffDefName.Length > 200 ||
            Label.Length != 0 || Rotation > 3 || PawnIds.Count != 0) return false;
        return Kind switch
        {
            RemoteCommandKind.DeveloperNeed => ClickedThingIds.Count == 1 && ClickedThingIds[0] > 0 &&
                PackedCells.Count == 0 && IntValue is -1 or 1,
            RemoteCommandKind.DeveloperSpawn => ClickedThingIds.Count == 0 && PackedCells.Count == 1 &&
                (IntValue == -1 || IntValue is >= 1 and <= 10000),
            RemoteCommandKind.DeveloperBuild => ClickedThingIds.Count == 0 && PackedCells.Count is >= 1 and <= 512,
            RemoteCommandKind.GodHandMove => ClickedThingIds.Count == 1 && ClickedThingIds[0] > 0 &&
                PackedCells.Count == 1,
            _ => false
        };
    }
    public static void UnpackCell(int packed, out int x, out int z)
    {
        x = packed & 0xFFFF;
        z = (packed >> 16) & 0xFFFF;
    }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(RequestId);
        w.WriteString(SettlementKey);
        w.WriteString(SenderPlayerId);
        w.WriteString(SenderName);
        w.WriteByte((byte)Kind);
        w.WriteBool(MayControlHostPawns);
        w.WriteList(PawnIds, static (bw, id) => bw.WriteVarInt32(id));
        w.WriteCoord16(ClickX);
        w.WriteCoord16(ClickZ);
        w.WriteList(ClickedThingIds, static (bw, id) => bw.WriteVarInt32(id));
        w.WriteBool(BoolFlag);
        w.WriteString(DefName);
        w.WriteString(StuffDefName);
        w.WriteByte(Rotation);
        w.WriteList(PackedCells, static (bw, c) => bw.WriteInt32(c));
        w.WriteString(Label);
        w.WriteVarInt32(IntValue);
        if (Kind == RemoteCommandKind.EditZone) ReplicaZoneEdit.Write(w, ZoneEdit);
        if (Kind == RemoteCommandKind.EditBill) ReplicaBillEdit.Write(w, BillEdit);
        if (Kind == RemoteCommandKind.EditPawn) ReplicaPawnEdit.Write(w, PawnEdit);
    }

    public static RemoteCommandPacket Read(ref BinaryPackReader r)
    {
        var p = new RemoteCommandPacket
        {
            RequestId = r.ReadString(),
            SettlementKey = r.ReadString(),
            SenderPlayerId = r.ReadString(),
            SenderName = r.ReadString(),
            Kind = (RemoteCommandKind)r.ReadByte(),
            MayControlHostPawns = r.ReadBool()
        };

        int pCount = r.ReadListCount();
        p.PawnIds = new List<int>(pCount);
        for (int i = 0; i < pCount; i++) p.PawnIds.Add(r.ReadVarInt32());

        p.ClickX = r.ReadCoord16();
        p.ClickZ = r.ReadCoord16();

        int cCount = r.ReadListCount();
        p.ClickedThingIds = new List<int>(cCount);
        for (int i = 0; i < cCount; i++) p.ClickedThingIds.Add(r.ReadVarInt32());

        p.BoolFlag = r.ReadBool();
        p.DefName = r.ReadString();
        p.StuffDefName = r.ReadString();
        p.Rotation = r.ReadByte();

        int cellCount = r.ReadListCount();
        p.PackedCells = new List<int>(cellCount);
        for (int i = 0; i < cellCount; i++) p.PackedCells.Add(r.ReadInt32());

        p.Label = r.ReadString();
        p.IntValue = r.ReadVarInt32();
        if (p.Kind == RemoteCommandKind.EditZone) p.ZoneEdit = ReplicaZoneEdit.Read(ref r);
        if (p.Kind == RemoteCommandKind.EditBill) p.BillEdit = ReplicaBillEdit.Read(ref r);
        if (p.Kind == RemoteCommandKind.EditPawn) p.PawnEdit = ReplicaPawnEdit.Read(ref r);
        return p;
    }
}

public sealed class RemoteReplyPacket : IPacket
{
    public PacketType Type => PacketType.RemoteReply;
    public PacketChannel Channel => PacketChannel.Control;

    public string RequestId { get; set; } = string.Empty;
    public string SettlementKey { get; set; } = string.Empty;
    public string TargetPlayerId { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string FloatMenuTitle { get; set; } = string.Empty;
    public string ComponentText { get; set; } = string.Empty;
    public List<RemoteMenuOptionDto> MenuOptions { get; set; } = new();
    public List<RemoteGizmoDescriptor> Gizmos { get; set; } = new();
    public List<int> PackedGotoCells { get; set; } = new();
    private const byte Details = 0x75;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(RequestId);
        w.WriteString(SettlementKey);
        w.WriteString(TargetPlayerId);
        w.WriteBool(Success);
        w.WriteString(Message);
        w.WriteString(FloatMenuTitle);
        w.WriteString(ComponentText);
        w.WriteList(MenuOptions, static (bw, o) => o.Write(bw));
        w.WriteList(Gizmos, static (bw, g) => g.Write(bw));
        if (PackedGotoCells.Count == 0 && MenuOptions.Count == 0) return;
        if (PackedGotoCells.Count > 200) throw new InvalidDataException("Too many movement destinations.");
        w.WriteByte(Details);
        w.WriteList(PackedGotoCells, static (bw, cell) => bw.WriteInt32(cell));
        foreach (var opt in MenuOptions)
        {
            w.WriteVarInt32(opt.IconThingId);
            w.WriteString(opt.IconDef);
            w.WriteString(opt.IconPath);
            w.WriteInt32(opt.IconColor);
            w.WriteVarInt32(opt.Priority);
            w.WriteVarInt32(opt.Order);
            w.WriteBool(opt.IsGoto);
        }
    }

    public static RemoteReplyPacket Read(ref BinaryPackReader r)
    {
        var p = new RemoteReplyPacket
        {
            RequestId = r.ReadString(),
            SettlementKey = r.ReadString(),
            TargetPlayerId = r.ReadString(),
            Success = r.ReadBool(),
            Message = r.ReadString(),
            FloatMenuTitle = r.ReadString(),
            ComponentText = r.ReadString()
        };

        int mCount = r.ReadListCount();
        p.MenuOptions = new List<RemoteMenuOptionDto>(mCount);
        for (int i = 0; i < mCount; i++) p.MenuOptions.Add(RemoteMenuOptionDto.Read(ref r));

        int gCount = r.ReadListCount();
        p.Gizmos = new List<RemoteGizmoDescriptor>(gCount);
        for (int i = 0; i < gCount; i++) p.Gizmos.Add(RemoteGizmoDescriptor.Read(ref r));
        if (r.Remaining != 0 && r.ReadByte() == Details)
        {
            int cells = r.ReadListCount();
            if (cells > 200) throw new InvalidDataException("Too many movement destinations.");
            for (int i = 0; i < cells; i++) p.PackedGotoCells.Add(r.ReadInt32());
            foreach (var opt in p.MenuOptions)
            {
                opt.IconThingId = r.ReadVarInt32();
                opt.IconDef = r.ReadString();
                opt.IconPath = r.ReadString();
                if (opt.IconDef.Length > 512 || opt.IconPath.Length > 512)
                    throw new InvalidDataException("Invalid menu icon identifier.");
                opt.IconColor = r.ReadInt32();
                opt.Priority = r.ReadVarInt32();
                opt.Order = r.ReadVarInt32();
                opt.IsGoto = r.ReadBool();
            }
        }

        return p;
    }
}
