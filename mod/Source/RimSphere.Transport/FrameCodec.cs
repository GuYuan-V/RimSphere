using System.Buffers.Binary;
using System.IO.Compression;
using RimSphere.Protocol;

namespace RimSphere.Transport;

public readonly record struct EncodedFrame(
    byte[] Buffer,
    int RawPayloadBytes,
    int WireBytes,
    CompressionKind Compression,
    PacketChannel Channel,
    PacketType Type)
{
    // Local queue metadata only. These events cannot be reconstructed from a later position.
    public bool HasOneShotEvents { get; init; }
    internal MotionPayload? Motion { get; init; }
    // Set only on a connection-local copy of an evicted frame, never on a fan-out frame.
    internal List<MotionPayload>? PendingStops { get; init; }
    internal long QueuedAtMs { get; init; }
}

// Keep only the already serialized, bounded input, never a mutable game packet.
internal sealed record MotionPayload(string Settlement, string Target, byte? Speed, byte[] Bytes, bool HasStop)
{
    public bool SameStream(MotionPayload other) =>
        Settlement == other.Settlement && Target == other.Target && Speed == other.Speed;
}

/// <summary>
/// Wire framing with adaptive Deflate/Brotli compression.
/// Header layout (7 bytes):
///   [0..3] Int32 body length (Flags + PacketType + Payload)
///   [4]    Flags: low 4 bits = PacketChannel, high 4 bits = CompressionKind
///   [5..6] UInt16 PacketType
///   [7..]  Payload (raw or compressed)
/// </summary>
public static class FrameCodec
{
    public const int HeaderSize = 7;

    public static EncodedFrame Encode(IPacket packet)
    {
        byte[] raw = PacketRegistry.SerializePayload(packet);
        var frame = EncodeRaw(packet.Channel, packet.Type, raw);
        if (packet is not ReplicaDeltaBatchPacket delta) return frame;
        if (delta.CustomDeltaBlob.Length != 0 || delta.HasRightPanelSync)
            return frame with { HasOneShotEvents = true };
        // Never merge across a world update, combat effect, or page of colony data.
        // Each is a barrier even if the same pawns also moved during that frame.
        if (delta.PawnDeltas.Count != 0 && !delta.HasEnvSync && delta.ColonyStatus == null &&
            delta.Turrets == null && delta.Suppression == null && delta.CombatVisuals.Count == 0 &&
            raw.Length <= 16384)
            return frame with { Motion = new(delta.SettlementKey, delta.TargetViewerId, delta.HostTimeSpeed, raw,
                delta.PawnDeltas.Exists(static p => (p.Flags & 8) == 0)) };
        return frame;
    }

    public static EncodedFrame EncodeRaw(PacketChannel channel, PacketType type, byte[] rawPayload)
    {
        int maxAllowed = channel is PacketChannel.Replica or PacketChannel.Transfer
            ? ProtocolConstants.MaxBulkPayloadBytes
            : ProtocolConstants.MaxControlPayloadBytes;

        if (rawPayload.Length > maxAllowed)
            throw new InvalidDataException($"Packet {type} payload ({rawPayload.Length} B) exceeds cap ({maxAllowed} B).");

        CompressionKind compression = CompressionKind.None;
        byte[] bodyPayload = rawPayload;

        if (rawPayload.Length >= ProtocolConstants.BrotliThresholdBytes)
        {
            // Large battle updates repeat Def names, body parts and inventory
            // records. Keep tiny movement frames on the low-latency path.
            CompressionLevel level = type == PacketType.ReplicaSnapshotChunk ||
                (type == PacketType.ReplicaDeltaBatch && rawPayload.Length >= 8192)
                ? CompressionLevel.Optimal
                : CompressionLevel.Fastest;
            byte[] compressed = CompressBrotli(rawPayload, level);
            if (compressed.Length + 8 < rawPayload.Length)
            {
                compression = CompressionKind.Brotli;
                bodyPayload = compressed;
            }
        }
        else if (rawPayload.Length >= ProtocolConstants.DeflateThresholdBytes)
        {
            byte[] compressed = CompressDeflate(rawPayload);
            if (compressed.Length + 8 < rawPayload.Length)
            {
                compression = CompressionKind.Deflate;
                bodyPayload = compressed;
            }
        }

        int bodyLength = 3 + bodyPayload.Length; // 1B flags + 2B type + payload
        byte[] frame = new byte[4 + bodyLength];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), bodyLength);
        frame[4] = (byte)(((byte)channel & 0x0F) | (((byte)compression & 0x0F) << 4));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(5, 2), (ushort)type);
        Buffer.BlockCopy(bodyPayload, 0, frame, HeaderSize, bodyPayload.Length);

        return new EncodedFrame(frame, rawPayload.Length, frame.Length, compression, channel, type);
    }

    public static async ValueTask<(IPacket Packet, int WireBytes, int RawBytes)?> ReadPacketAsync(
        Stream stream,
        CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false))
            return null;

        int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (bodyLength < 3 || bodyLength > ProtocolConstants.MaxBulkPayloadBytes + 16)
            throw new InvalidDataException($"Invalid frame length: {bodyLength}");

        byte[] body = new byte[bodyLength];
        if (!await ReadExactAsync(stream, body, ct).ConfigureAwait(false))
            return null;

        byte flags = body[0];
        var channel = (PacketChannel)(flags & 0x0F);
        var compression = (CompressionKind)((flags >> 4) & 0x0F);
        var type = (PacketType)BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(1, 2));

        int maxDecompressed = channel is PacketChannel.Replica or PacketChannel.Transfer
            ? ProtocolConstants.MaxBulkPayloadBytes
            : ProtocolConstants.MaxControlPayloadBytes;

        ReadOnlySpan<byte> rawPayload;
        if (compression == CompressionKind.None)
        {
            rawPayload = body.AsSpan(3);
            if (rawPayload.Length > maxDecompressed)
                throw new InvalidDataException("Uncompressed payload exceeds channel limit.");
        }
        else
        {
            using var input = new MemoryStream(body, 3, bodyLength - 3, writable: false);
            using Stream decompressor = compression switch
            {
                CompressionKind.Deflate => new DeflateStream(input, CompressionMode.Decompress),
                CompressionKind.Brotli => new BrotliStream(input, CompressionMode.Decompress),
                _ => throw new InvalidDataException($"Unsupported compression kind: {compression}")
            };
            rawPayload = ReadLimited(decompressor, maxDecompressed);
        }

        IPacket packet = PacketRegistry.DeserializePayload(type, rawPayload);
        return (packet, 4 + bodyLength, rawPayload.Length);
    }

    private static async ValueTask<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static byte[] CompressDeflate(byte[] raw)
    {
        using var ms = new MemoryStream(raw.Length / 2);
        using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            ds.Write(raw, 0, raw.Length);
        }
        return ms.ToArray();
    }

    private static byte[] CompressBrotli(byte[] raw, CompressionLevel level = CompressionLevel.Fastest)
    {
        using var ms = new MemoryStream(raw.Length / 2);
        using (var bs = new BrotliStream(ms, level, leaveOpen: true))
        {
            bs.Write(raw, 0, raw.Length);
        }
        return ms.ToArray();
    }

    /// <summary>Zip-bomb safe bounded decompression for public server hardening.</summary>
    private static ReadOnlySpan<byte> ReadLimited(Stream stream, int maxOutputBytes)
    {
        using var output = new MemoryStream();
        Span<byte> chunk = stackalloc byte[4096];
        int total = 0;
        while (true)
        {
            int read = stream.Read(chunk);
            if (read == 0) break;
            total += read;
            if (total > maxOutputBytes)
                throw new InvalidDataException($"Decompressed payload exceeded limit ({maxOutputBytes} B).");
            output.Write(chunk[..read]);
        }
        return output.GetBuffer().AsSpan(0, total);
    }
}
