namespace RimSphere.Protocol;

// Action IDs on the wire must stay stable across builds.
public enum DiplomacyActionKind : byte
{
    ProposeAlliance = 1,
    AcceptAlliance = 2,
    DeclineAlliance = 3,
    BreakAlliance = 4,
    DeclareWar = 5,
    ProposePeace = 6,
    AcceptPeace = 7,
    DeclinePeace = 8,
    SetHostile = 9,
    SetPeace = 10
}

// Diplomacy is tracked per player pair.
public sealed class DiplomacyPairDto
{
    public string PlayerA { get; set; } = string.Empty;
    public string PlayerB { get; set; } = string.Empty;
    public DiplomacyRelation Relation { get; set; } = DiplomacyRelation.Neutral;
    public long WarReadyAtUnix { get; set; }
    public long TruceUntilUnix { get; set; }
    public string PendingProposerId { get; set; } = string.Empty;
    public DiplomacyActionKind PendingAction { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(PlayerA);
        w.WriteString(PlayerB);
        w.WriteByte((byte)Relation);
        w.WriteVarInt64(WarReadyAtUnix);
        w.WriteVarInt64(TruceUntilUnix);
        w.WriteString(PendingProposerId);
        w.WriteByte((byte)PendingAction);
    }

    public static DiplomacyPairDto Read(ref BinaryPackReader r) => new()
    {
        PlayerA = r.ReadString(),
        PlayerB = r.ReadString(),
        Relation = (DiplomacyRelation)r.ReadByte(),
        WarReadyAtUnix = r.ReadVarInt64(),
        TruceUntilUnix = r.ReadVarInt64(),
        PendingProposerId = r.ReadString(),
        PendingAction = (DiplomacyActionKind)r.ReadByte()
    };
}

public sealed class DiplomacyActionPacket : IPacket
{
    public PacketType Type => PacketType.DiplomacyAction;
    public PacketChannel Channel => PacketChannel.World;

    public string TargetPlayerId { get; set; } = string.Empty;
    public DiplomacyActionKind Action { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(TargetPlayerId);
        w.WriteByte((byte)Action);
    }

    public static DiplomacyActionPacket Read(ref BinaryPackReader r) => new()
    {
        TargetPlayerId = r.ReadString(),
        Action = (DiplomacyActionKind)r.ReadByte()
    };
}

public sealed class DiplomacyStatePacket : IPacket
{
    public PacketType Type => PacketType.DiplomacyState;
    public PacketChannel Channel => PacketChannel.World;

    public List<DiplomacyPairDto> Pairs { get; set; } = new();

    public void Write(BinaryPackWriter w) => w.WriteList(Pairs, static (bw, p) => p.Write(bw));

    public static DiplomacyStatePacket Read(ref BinaryPackReader r)
    {
        int count = r.ReadListCount();
        var list = new List<DiplomacyPairDto>(count);
        for (int i = 0; i < count; i++) list.Add(DiplomacyPairDto.Read(ref r));
        return new DiplomacyStatePacket { Pairs = list };
    }
}

// The offer records what the seller supplies and requests in return.
public sealed class ExchangeOfferDto
{
    public string TargetPlayerId { get; set; } = string.Empty;
    public string PawnUid { get; set; } = string.Empty;
    public string OfferId { get; set; } = string.Empty;
    public string SellerPlayerId { get; set; } = string.Empty;
    public string SellerName { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public int PriceSilver { get; set; }
    public int MarketValue { get; set; }
    public long CreatedAtUnix { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(OfferId);
        w.WriteString(SellerPlayerId);
        w.WriteString(SellerName);
        w.WriteString(Summary);
        w.WriteVarInt32(PriceSilver);
        w.WriteVarInt32(MarketValue);
        w.WriteVarInt64(CreatedAtUnix);
        w.WriteString(TargetPlayerId);
        w.WriteString(PawnUid);
    }

    public static ExchangeOfferDto Read(ref BinaryPackReader r) => new()
    {
        OfferId = r.ReadString(),
        SellerPlayerId = r.ReadString(),
        SellerName = r.ReadString(),
        Summary = r.ReadString(),
        PriceSilver = r.ReadVarInt32(),
        MarketValue = r.ReadVarInt32(),
        CreatedAtUnix = r.ReadVarInt64(),
        TargetPlayerId = r.ReadString(),
        PawnUid = r.ReadString()
    };
}

public sealed class ExchangePostPacket : IPacket
{
    public string TargetPlayerId { get; set; } = string.Empty;
    public string PawnUid { get; set; } = string.Empty;
    public PacketType Type => PacketType.ExchangePost;
    public PacketChannel Channel => PacketChannel.World;

    public string ClientNonce { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public int PriceSilver { get; set; }
    public int MarketValue { get; set; }
    public byte[] PayloadBlob { get; set; } = Array.Empty<byte>();

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(ClientNonce);
        w.WriteString(Summary);
        w.WriteVarInt32(PriceSilver);
        w.WriteVarInt32(MarketValue);
        w.WriteBytes(PayloadBlob);
        w.WriteString(TargetPlayerId);
        w.WriteString(PawnUid);
    }

    public static ExchangePostPacket Read(ref BinaryPackReader r) => new()
    {
        ClientNonce = r.ReadString(),
        Summary = r.ReadString(),
        PriceSilver = r.ReadVarInt32(),
        MarketValue = r.ReadVarInt32(),
        PayloadBlob = r.ReadBytes(),
        TargetPlayerId = r.ReadString(),
        PawnUid = r.ReadString()
    };
}

public sealed class ExchangeListPacket : IPacket
{
    public PacketType Type => PacketType.ExchangeList;
    public PacketChannel Channel => PacketChannel.World;

    public List<ExchangeOfferDto> Offers { get; set; } = new();

    public void Write(BinaryPackWriter w) => w.WriteList(Offers, static (bw, o) => o.Write(bw));

    public static ExchangeListPacket Read(ref BinaryPackReader r)
    {
        int count = r.ReadListCount();
        var list = new List<ExchangeOfferDto>(count);
        for (int i = 0; i < count; i++) list.Add(ExchangeOfferDto.Read(ref r));
        return new ExchangeListPacket { Offers = list };
    }
}

public sealed class ExchangeBuyPacket : IPacket
{
    public int PriceSilver { get; set; }
    public PacketType Type => PacketType.ExchangeBuy;
    public PacketChannel Channel => PacketChannel.World;

    public string ClientNonce { get; set; } = string.Empty;
    public string OfferId { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(ClientNonce);
        w.WriteString(OfferId);
        w.WriteVarInt32(PriceSilver);
    }

    public static ExchangeBuyPacket Read(ref BinaryPackReader r) => new()
    {
        ClientNonce = r.ReadString(),
        OfferId = r.ReadString(),
        PriceSilver = r.ReadVarInt32()
    };
}

public sealed class ExchangeCancelPacket : IPacket
{
    public PacketType Type => PacketType.ExchangeCancel;
    public PacketChannel Channel => PacketChannel.World;

    public string OfferId { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w) => w.WriteString(OfferId);
    public static ExchangeCancelPacket Read(ref BinaryPackReader r) => new() { OfferId = r.ReadString() };
}

public sealed class ExchangeActionResultPacket : IPacket
{
    public string ClientNonce { get; set; } = string.Empty;
    public PacketType Type => PacketType.ExchangeActionResult;
    public PacketChannel Channel => PacketChannel.World;

    public bool Success { get; set; }
    public string OfferId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int RefundSilver { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteBool(Success);
        w.WriteString(OfferId);
        w.WriteString(Message);
        w.WriteVarInt32(RefundSilver);
        w.WriteString(ClientNonce);
    }

    public static ExchangeActionResultPacket Read(ref BinaryPackReader r) => new()
    {
        Success = r.ReadBool(),
        OfferId = r.ReadString(),
        Message = r.ReadString(),
        RefundSilver = r.ReadVarInt32(),
        ClientNonce = r.ReadString()
    };
}

public sealed class PawnReturnRequestPacket : IPacket
{
    public PacketType Type => PacketType.PawnReturnRequest;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string SettlementKey { get; set; } = string.Empty;
    public string OwnerPlayerId { get; set; } = string.Empty;
    public List<string> PawnUids { get; set; } = new();
    public bool IsEmergencyOfflineRecall { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteString(OwnerPlayerId);
        w.WriteList(PawnUids, static (bw, s) => bw.WriteString(s));
        w.WriteBool(IsEmergencyOfflineRecall);
    }

    public static PawnReturnRequestPacket Read(ref BinaryPackReader r)
    {
        var p = new PawnReturnRequestPacket
        {
            SettlementKey = r.ReadString(),
            OwnerPlayerId = r.ReadString()
        };
        int count = r.ReadListCount();
        p.PawnUids = new List<string>(count);
        for (int i = 0; i < count; i++) p.PawnUids.Add(r.ReadString());
        p.IsEmergencyOfflineRecall = r.ReadBool();
        return p;
    }
}

public sealed class PawnRevokedPacket : IPacket
{
    public PacketType Type => PacketType.PawnRevoked;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string SettlementKey { get; set; } = string.Empty;
    public List<string> PawnUids { get; set; } = new();
    public string Reason { get; set; } = string.Empty;

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteList(PawnUids, static (bw, s) => bw.WriteString(s));
        w.WriteString(Reason);
    }

    public static PawnRevokedPacket Read(ref BinaryPackReader r)
    {
        var p = new PawnRevokedPacket { SettlementKey = r.ReadString() };
        int count = r.ReadListCount();
        p.PawnUids = new List<string>(count);
        for (int i = 0; i < count; i++) p.PawnUids.Add(r.ReadString());
        p.Reason = r.ReadString();
        return p;
    }
}

public sealed class SupportControlPacket : IPacket
{
    public PacketType Type => PacketType.SupportControl;
    public PacketChannel Channel => PacketChannel.Transfer;

    public string TargetSettlementKey { get; set; } = string.Empty;
    public string OwnerPlayerId { get; set; } = string.Empty;
    public List<string> PawnUids { get; set; } = new();
    public bool HostCanControl { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(TargetSettlementKey);
        w.WriteString(OwnerPlayerId);
        w.WriteList(PawnUids, static (bw, s) => bw.WriteString(s));
        w.WriteBool(HostCanControl);
    }

    public static SupportControlPacket Read(ref BinaryPackReader r)
    {
        var p = new SupportControlPacket
        {
            TargetSettlementKey = r.ReadString(),
            OwnerPlayerId = r.ReadString()
        };
        int count = r.ReadListCount();
        p.PawnUids = new List<string>(count);
        for (int i = 0; i < count; i++) p.PawnUids.Add(r.ReadString());
        p.HostCanControl = r.ReadBool();
        return p;
    }
}
