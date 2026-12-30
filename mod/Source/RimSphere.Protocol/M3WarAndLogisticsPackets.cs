namespace RimSphere.Protocol;

public enum WarBattlePhase : byte
{
    None = 0,
    Active = 1,
    DefenderDisconnectedGrace = 2,
    AttackerDisconnectedGrace = 3,
    EndedAttackerRetreated = 4,
    EndedAttackerDefeated = 5,
    EndedDefenderForfeitCombatLog = 6,
    EndedAdminAborted = 7
}

public enum RansomActionKind : byte
{
    Create = 1,
    Pay = 2,
    ReleaseFree = 3
}

public enum LogisticsKind : byte
{
    WorkPriorities = 1,
    WorkbenchBills = 2,
    StoragePriority = 3
}

public sealed class WarAttackRequestPacket : IPacket
{
    public PacketType Type => PacketType.WarAttackRequest;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string ClientNonce { get; set; } = string.Empty;
    public string TargetPlayerId { get; set; } = string.Empty;
    public string TargetSettlementKey { get; set; } = string.Empty;
    public List<string> PawnUids { get; set; } = new();
    public int DeclaredMarketValue { get; set; }
    public string Summary { get; set; } = string.Empty;
    public byte[] PayloadBlob { get; set; } = Array.Empty<byte>();

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(ClientNonce);
        w.WriteString(TargetPlayerId);
        w.WriteString(TargetSettlementKey);
        w.WriteList(PawnUids, static (bw, s) => bw.WriteString(s));
        w.WriteVarInt32(DeclaredMarketValue);
        w.WriteString(Summary);
        w.WriteBytes(PayloadBlob);
    }

    public static WarAttackRequestPacket Read(ref BinaryPackReader r)
    {
        var p = new WarAttackRequestPacket
        {
            ClientNonce = r.ReadString(),
            TargetPlayerId = r.ReadString(),
            TargetSettlementKey = r.ReadString()
        };
        int count = r.ReadListCount();
        p.PawnUids = new List<string>(count);
        for (int i = 0; i < count; i++) p.PawnUids.Add(r.ReadString());
        p.DeclaredMarketValue = r.ReadVarInt32();
        p.Summary = r.ReadString();
        p.PayloadBlob = r.ReadBytes();
        return p;
    }
}

public sealed class WarBattleStatusPacket : IPacket
{
    public PacketType Type => PacketType.WarBattleStatus;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string BattleId { get; set; } = string.Empty;
    public WarBattlePhase Phase { get; set; }
    public string AttackerPlayerId { get; set; } = string.Empty;
    public string AttackerName { get; set; } = string.Empty;
    public string DefenderPlayerId { get; set; } = string.Empty;
    public string DefenderName { get; set; } = string.Empty;
    public string TargetSettlementKey { get; set; } = string.Empty;
    public int GraceSecondsRemaining { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<string> DeadPawnUids { get; set; } = new();
    public List<string> CapturedPawnUids { get; set; } = new();

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(BattleId);
        w.WriteByte((byte)Phase);
        w.WriteString(AttackerPlayerId);
        w.WriteString(AttackerName);
        w.WriteString(DefenderPlayerId);
        w.WriteString(DefenderName);
        w.WriteString(TargetSettlementKey);
        w.WriteVarInt32(GraceSecondsRemaining);
        w.WriteString(Summary);
        if (DeadPawnUids.Count > 0 || CapturedPawnUids.Count > 0)
        {
            w.WriteList(DeadPawnUids, static (bw, s) => bw.WriteString(s));
            w.WriteList(CapturedPawnUids, static (bw, s) => bw.WriteString(s));
        }
    }

    // Decode the battle outcome and participating sides.
    public static WarBattleStatusPacket Read(ref BinaryPackReader r)
    {
        var p = new WarBattleStatusPacket
        {
            BattleId = r.ReadString(),
            Phase = (WarBattlePhase)r.ReadByte(),
            AttackerPlayerId = r.ReadString(),
            AttackerName = r.ReadString(),
            DefenderPlayerId = r.ReadString(),
            DefenderName = r.ReadString(),
            TargetSettlementKey = r.ReadString(),
            GraceSecondsRemaining = r.ReadVarInt32(),
            Summary = r.ReadString()
        };
        if (r.Remaining > 0)
        {
            int cDead = r.ReadListCount();
            for (int i = 0; i < cDead; i++) p.DeadPawnUids.Add(r.ReadString());
        }
        if (r.Remaining > 0)
        {
            int cCap = r.ReadListCount();
            for (int i = 0; i < cCap; i++) p.CapturedPawnUids.Add(r.ReadString());
        }
        return p;
    }
}

public sealed class WarRetreatRequestPacket : IPacket
{
    public PacketType Type => PacketType.WarRetreatRequest;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string BattleId { get; set; } = string.Empty;
    public List<string> PawnUids { get; set; } = new();

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(BattleId);
        w.WriteList(PawnUids, static (bw, s) => bw.WriteString(s));
    }

    public static WarRetreatRequestPacket Read(ref BinaryPackReader r)
    {
        var p = new WarRetreatRequestPacket { BattleId = r.ReadString() };
        int count = r.ReadListCount();
        p.PawnUids = new List<string>(count);
        for (int i = 0; i < count; i++) p.PawnUids.Add(r.ReadString());
        return p;
    }
}

public sealed class WarSettlementReportPacket : IPacket
{
    public PacketType Type => PacketType.WarSettlementReport;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string BattleId { get; set; } = string.Empty;
    public WarBattlePhase FinalPhase { get; set; }
    public List<string> ExtractedPawnUids { get; set; } = new();
    public List<string> DeadPawnUids { get; set; } = new();
    public List<string> CapturedPawnUids { get; set; } = new();
    public string Summary { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(BattleId);
        w.WriteByte((byte)FinalPhase);
        w.WriteList(ExtractedPawnUids, static (bw, s) => bw.WriteString(s));
        w.WriteList(DeadPawnUids, static (bw, s) => bw.WriteString(s));
        w.WriteList(CapturedPawnUids, static (bw, s) => bw.WriteString(s));
        w.WriteString(Summary);
    }

    public static WarSettlementReportPacket Read(ref BinaryPackReader r)
    {
        var p = new WarSettlementReportPacket
        {
            BattleId = r.ReadString(),
            FinalPhase = (WarBattlePhase)r.ReadByte()
        };
        int c1 = r.ReadListCount();
        for (int i = 0; i < c1; i++) p.ExtractedPawnUids.Add(r.ReadString());
        int c2 = r.ReadListCount();
        for (int i = 0; i < c2; i++) p.DeadPawnUids.Add(r.ReadString());
        int c3 = r.ReadListCount();
        for (int i = 0; i < c3; i++) p.CapturedPawnUids.Add(r.ReadString());
        p.Summary = r.ReadString();
        return p;
    }
}

public sealed class RansomOfferDto
{
    public string RansomId { get; set; } = string.Empty;
    public string CaptorPlayerId { get; set; } = string.Empty;
    public string CaptorName { get; set; } = string.Empty;
    public string OwnerPlayerId { get; set; } = string.Empty;
    public string PawnUid { get; set; } = string.Empty;
    public string PawnName { get; set; } = string.Empty;
    public int RansomSilver { get; set; }
    public long ExpiresAtUnix { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(RansomId);
        w.WriteString(CaptorPlayerId);
        w.WriteString(CaptorName);
        w.WriteString(OwnerPlayerId);
        w.WriteString(PawnUid);
        w.WriteString(PawnName);
        w.WriteVarInt32(RansomSilver);
        w.WriteVarInt64(ExpiresAtUnix);
    }

    public static RansomOfferDto Read(ref BinaryPackReader r) => new()
    {
        RansomId = r.ReadString(),
        CaptorPlayerId = r.ReadString(),
        CaptorName = r.ReadString(),
        OwnerPlayerId = r.ReadString(),
        PawnUid = r.ReadString(),
        PawnName = r.ReadString(),
        RansomSilver = r.ReadVarInt32(),
        ExpiresAtUnix = r.ReadVarInt64()
    };
}

public sealed class RansomListPacket : IPacket
{
    public PacketType Type => PacketType.RansomList;
    public PacketChannel Channel => PacketChannel.Transfer;

    public List<RansomOfferDto> Ransoms { get; set; } = new();

    public void Write(BinaryPackWriter w) => w.WriteList(Ransoms, static (bw, x) => x.Write(bw));

    public static RansomListPacket Read(ref BinaryPackReader r)
    {
        int count = r.ReadListCount();
        var list = new List<RansomOfferDto>(count);
        for (int i = 0; i < count; i++) list.Add(RansomOfferDto.Read(ref r));
        return new RansomListPacket { Ransoms = list };
    }
}

public sealed class RansomActionPacket : IPacket
{
    public PacketType Type => PacketType.RansomAction;
    public PacketChannel Channel => PacketChannel.Transfer;

    public RansomActionKind Action { get; set; }
    public string RansomId { get; set; } = string.Empty;
    public string OwnerPlayerId { get; set; } = string.Empty;
    public string PawnUid { get; set; } = string.Empty;
    public string PawnName { get; set; } = string.Empty;
    public int RansomSilver { get; set; }
    public byte[] PawnPayloadBlob { get; set; } = Array.Empty<byte>();

    public void Write(BinaryPackWriter w)
    {
        w.WriteByte((byte)Action);
        w.WriteString(RansomId);
        w.WriteString(OwnerPlayerId);
        w.WriteString(PawnUid);
        w.WriteString(PawnName);
        w.WriteVarInt32(RansomSilver);
        w.WriteBytes(PawnPayloadBlob);
    }

    public static RansomActionPacket Read(ref BinaryPackReader r) => new()
    {
        Action = (RansomActionKind)r.ReadByte(),
        RansomId = r.ReadString(),
        OwnerPlayerId = r.ReadString(),
        PawnUid = r.ReadString(),
        PawnName = r.ReadString(),
        RansomSilver = r.ReadVarInt32(),
        PawnPayloadBlob = r.ReadBytes()
    };
}

public sealed class RemoteWorkRowDto
{
    public int PawnId { get; set; }
    public string PawnName { get; set; } = string.Empty;
    public List<byte> Priorities { get; set; } = new(); // 0..4, 255 = disabled

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarInt32(PawnId);
        w.WriteString(PawnName);
        w.WriteList(Priorities, static (bw, b) => bw.WriteByte(b));
    }

    public static RemoteWorkRowDto Read(ref BinaryPackReader r)
    {
        var row = new RemoteWorkRowDto
        {
            PawnId = r.ReadVarInt32(),
            PawnName = r.ReadString()
        };
        int c = r.ReadListCount();
        row.Priorities = new List<byte>(c);
        for (int i = 0; i < c; i++) row.Priorities.Add(r.ReadByte());
        return row;
    }
}

public sealed class RemoteBillDto
{
    public int BillIndex { get; set; }
    public string RecipeDefName { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public bool Suspended { get; set; }
    public int RepeatCount { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteVarInt32(BillIndex);
        w.WriteString(RecipeDefName);
        w.WriteString(Label);
        w.WriteBool(Suspended);
        w.WriteVarInt32(RepeatCount);
    }

    public static RemoteBillDto Read(ref BinaryPackReader r) => new()
    {
        BillIndex = r.ReadVarInt32(),
        RecipeDefName = r.ReadString(),
        Label = r.ReadString(),
        Suspended = r.ReadBool(),
        RepeatCount = r.ReadVarInt32()
    };
}

public sealed class RemoteLogisticsQueryPacket : IPacket
{
    public PacketType Type => PacketType.RemoteLogisticsQuery;
    public PacketChannel Channel => PacketChannel.Control;

    public string RequestId { get; set; } = string.Empty;
    public string SettlementKey { get; set; } = string.Empty;
    public string SenderPlayerId { get; set; } = string.Empty;
    public LogisticsKind Kind { get; set; }
    public int TargetThingId { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(RequestId);
        w.WriteString(SettlementKey);
        w.WriteString(SenderPlayerId);
        w.WriteByte((byte)Kind);
        w.WriteVarInt32(TargetThingId);
    }

    public static RemoteLogisticsQueryPacket Read(ref BinaryPackReader r) => new()
    {
        RequestId = r.ReadString(),
        SettlementKey = r.ReadString(),
        SenderPlayerId = r.ReadString(),
        Kind = (LogisticsKind)r.ReadByte(),
        TargetThingId = r.ReadVarInt32()
    };
}

public sealed class RemoteLogisticsSnapshotPacket : IPacket
{
    public PacketType Type => PacketType.RemoteLogisticsSnapshot;
    public PacketChannel Channel => PacketChannel.Control;

    public string RequestId { get; set; } = string.Empty;
    public string SettlementKey { get; set; } = string.Empty;
    public string TargetPlayerId { get; set; } = string.Empty;
    public LogisticsKind Kind { get; set; }
    public int TargetThingId { get; set; }
    public List<string> WorkTypeDefs { get; set; } = new();
    public List<string> WorkTypeLabels { get; set; } = new();
    public List<RemoteWorkRowDto> WorkRows { get; set; } = new();
    public List<RemoteBillDto> Bills { get; set; } = new();
    public int StoragePriority { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(RequestId);
        w.WriteString(SettlementKey);
        w.WriteString(TargetPlayerId);
        w.WriteByte((byte)Kind);
        w.WriteVarInt32(TargetThingId);
        w.WriteList(WorkTypeDefs, static (bw, s) => bw.WriteString(s));
        w.WriteList(WorkTypeLabels, static (bw, s) => bw.WriteString(s));
        w.WriteList(WorkRows, static (bw, row) => row.Write(bw));
        w.WriteList(Bills, static (bw, b) => b.Write(bw));
        w.WriteVarInt32(StoragePriority);
    }

    // Rebuild the logistics view from its bounded row counts.
    public static RemoteLogisticsSnapshotPacket Read(ref BinaryPackReader r)
    {
        var p = new RemoteLogisticsSnapshotPacket
        {
            RequestId = r.ReadString(),
            SettlementKey = r.ReadString(),
            TargetPlayerId = r.ReadString(),
            Kind = (LogisticsKind)r.ReadByte(),
            TargetThingId = r.ReadVarInt32()
        };
        int wc = r.ReadListCount();
        for (int i = 0; i < wc; i++) p.WorkTypeDefs.Add(r.ReadString());
        int wl = r.ReadListCount();
        for (int i = 0; i < wl; i++) p.WorkTypeLabels.Add(r.ReadString());
        int wr = r.ReadListCount();
        for (int i = 0; i < wr; i++) p.WorkRows.Add(RemoteWorkRowDto.Read(ref r));
        int bc = r.ReadListCount();
        for (int i = 0; i < bc; i++) p.Bills.Add(RemoteBillDto.Read(ref r));
        p.StoragePriority = r.ReadVarInt32();
        return p;
    }
}

public sealed class RemoteLogisticsMutatePacket : IPacket
{
    public PacketType Type => PacketType.RemoteLogisticsMutate;
    public PacketChannel Channel => PacketChannel.Control;

    public string SettlementKey { get; set; } = string.Empty;
    public string SenderPlayerId { get; set; } = string.Empty;
    public LogisticsKind Kind { get; set; }
    public int PawnId { get; set; }
    public int TargetThingId { get; set; }
    public string Action { get; set; } = string.Empty; // "SetWork", "AddBill", "ToggleSuspend", "DeleteBill", "SetStoragePriority"
    public string DefName { get; set; } = string.Empty;
    public int IntValue { get; set; }
    public bool BoolFlag { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteString(SenderPlayerId);
        w.WriteByte((byte)Kind);
        w.WriteVarInt32(PawnId);
        w.WriteVarInt32(TargetThingId);
        w.WriteString(Action);
        w.WriteString(DefName);
        w.WriteVarInt32(IntValue);
        w.WriteBool(BoolFlag);
    }

    public static RemoteLogisticsMutatePacket Read(ref BinaryPackReader r) => new()
    {
        SettlementKey = r.ReadString(),
        SenderPlayerId = r.ReadString(),
        Kind = (LogisticsKind)r.ReadByte(),
        PawnId = r.ReadVarInt32(),
        TargetThingId = r.ReadVarInt32(),
        Action = r.ReadString(),
        DefName = r.ReadString(),
        IntValue = r.ReadVarInt32(),
        BoolFlag = r.ReadBool()
    };
}
