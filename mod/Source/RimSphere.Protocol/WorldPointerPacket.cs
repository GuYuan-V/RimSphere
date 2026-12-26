namespace RimSphere.Protocol;

// After Welcome advertises this feature, send TileId = -1 once to opt in.
// Subsequent clears hide the cursor without cancelling the subscription.
public sealed class WorldPointerPacket : IPacket
{
    public PacketType Type => PacketType.WorldPointer;
    public PacketChannel Channel => PacketChannel.World;
    public string SenderId { get; set; } = string.Empty;
    public int TileId { get; set; } = -1;
    public int LayerId { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SenderId);
        w.WriteVarInt32(TileId);
        w.WriteVarInt32(LayerId);
    }

    public static WorldPointerPacket Read(ref BinaryPackReader r)
    {
        var packet = new WorldPointerPacket
        {
            SenderId = r.ReadString(),
            TileId = r.ReadVarInt32(),
            LayerId = r.ReadVarInt32()
        };
        if (r.Remaining != 0) throw new InvalidDataException("Unexpected world cursor data.");
        return packet;
    }
}
