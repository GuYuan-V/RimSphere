namespace RimSphere.Protocol;

// Direction is relative to the player viewing the shipment.
public sealed class LogisticsHistoryRow
{
    public string TransferId { get; set; } = "";
    public string Summary { get; set; } = "";
    public TransferState State { get; set; }
    public TransferKind Kind { get; set; }
    public bool Outgoing { get; set; }
    public string Peer { get; set; } = "";
    public long UpdatedAt { get; set; }
}

public sealed class LogisticsHistoryPacket : IPacket
{
    public PacketType Type => PacketType.LogisticsHistory;
    public PacketChannel Channel => PacketChannel.Transfer;
    public List<LogisticsHistoryRow> Rows { get; set; } = new();

    public void Write(BinaryPackWriter w) => w.WriteList(Rows, static (writer, row) =>
    {
        writer.WriteString(row.TransferId);
        writer.WriteString(row.Summary);
        writer.WriteByte((byte)row.State);
        writer.WriteByte((byte)row.Kind);
        writer.WriteBool(row.Outgoing);
        writer.WriteString(row.Peer);
        writer.WriteVarInt64(row.UpdatedAt);
    });

    public static LogisticsHistoryPacket Read(ref BinaryPackReader r)
    {
        var result = new LogisticsHistoryPacket();
        int count = r.ReadListCount();
        if (count > 30) throw new System.IO.InvalidDataException("物流历史超过 30 条。");
        for (int i = 0; i < count; i++)
            result.Rows.Add(new LogisticsHistoryRow
            {
                TransferId = r.ReadString(), Summary = r.ReadString(),
                State = (TransferState)r.ReadByte(), Kind = (TransferKind)r.ReadByte(),
                Outgoing = r.ReadBool(), Peer = r.ReadString(), UpdatedAt = r.ReadVarInt64()
            });
        return result;
    }
}
