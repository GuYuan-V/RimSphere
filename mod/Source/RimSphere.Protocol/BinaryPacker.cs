using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace RimSphere.Protocol;

/// <summary>
/// Allocation-frugal compact binary writer using LEB128 VarInt, ZigZag signed ints,
/// and 1/64-cell quantized coordinates to minimize network bandwidth.
/// </summary>
public sealed class BinaryPackWriter : IDisposable
{
    private byte[] _buffer;
    private int _position;

    public BinaryPackWriter(int initialCapacity = 256)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(64, initialCapacity));
        _position = 0;
    }

    public int Length => _position;

    internal void Rewind(int position)
    {
        if ((uint)position > (uint)_position) throw new ArgumentOutOfRangeException(nameof(position));
        _position = position;
    }

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _position);

    public byte[] ToArray() => _buffer.AsSpan(0, _position).ToArray();

    private void EnsureCapacity(int additional)
    {
        int needed = _position + additional;
        if (needed <= _buffer.Length) return;

        int newSize = Math.Max(_buffer.Length * 2, needed);
        byte[] next = ArrayPool<byte>.Shared.Rent(newSize);
        _buffer.AsSpan(0, _position).CopyTo(next);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
    }

    public void WriteByte(byte value)
    {
        EnsureCapacity(1);
        _buffer[_position++] = value;
    }

    public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public void WriteUInt16(ushort value)
    {
        EnsureCapacity(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_position, 2), value);
        _position += 2;
    }

    public void WriteInt32(int value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    public void WriteInt64(long value)
    {
        EnsureCapacity(8);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_position, 8), value);
        _position += 8;
    }

    public void WriteSingle(float value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteSingleLittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    /// <summary>Unsigned LEB128 VarInt (1-5 bytes).</summary>
    public void WriteVarUInt32(uint value)
    {
        EnsureCapacity(5);
        while (value >= 0x80)
        {
            _buffer[_position++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }
        _buffer[_position++] = (byte)value;
    }

    /// <summary>ZigZag signed VarInt so small negative/positive deltas take 1 byte.</summary>
    public void WriteVarInt32(int value)
    {
        uint zigzag = (uint)((value << 1) ^ (value >> 31));
        WriteVarUInt32(zigzag);
    }

    public void WriteVarInt64(long value)
    {
        ulong zigzag = (ulong)((value << 1) ^ (value >> 63));
        EnsureCapacity(10);
        while (zigzag >= 0x80)
        {
            _buffer[_position++] = (byte)((zigzag & 0x7F) | 0x80);
            zigzag >>= 7;
        }
        _buffer[_position++] = (byte)zigzag;
    }

    /// <summary>
    /// Quantizes RimWorld map coordinate [0..1023.98] to ushort (1/64 cell precision = 0.0156 cell).
    /// Halves coordinate bandwidth vs 32-bit float.
    /// </summary>
    public void WriteCoord16(float coord)
    {
        float clamped = Math.Clamp(coord, 0f, 1023.984375f);
        ushort q = (ushort)MathF.Round(clamped * 64f);
        WriteUInt16(q);
    }

    public void WriteString(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            WriteVarUInt32(0);
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        EnsureCapacity(5 + maxBytes);
        int byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount > ProtocolConstants.MaxStringLength)
            throw new InvalidDataException($"String length {byteCount} exceeds max {ProtocolConstants.MaxStringLength}.");

        WriteVarUInt32((uint)byteCount);
        EnsureCapacity(byteCount);
        Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_position, byteCount));
        _position += byteCount;
    }

    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length > ProtocolConstants.MaxBulkPayloadBytes)
            throw new InvalidDataException($"Byte payload {data.Length} exceeds max {ProtocolConstants.MaxBulkPayloadBytes}.");

        WriteVarUInt32((uint)data.Length);
        if (data.Length == 0) return;
        EnsureCapacity(data.Length);
        data.CopyTo(_buffer.AsSpan(_position, data.Length));
        _position += data.Length;
    }

    public void WriteList<T>(IReadOnlyList<T>? list, Action<BinaryPackWriter, T> writeItem)
    {
        if (list == null || list.Count == 0)
        {
            WriteVarUInt32(0);
            return;
        }

        if (list.Count > ProtocolConstants.MaxListLength)
            throw new InvalidDataException($"List count {list.Count} exceeds max {ProtocolConstants.MaxListLength}.");

        WriteVarUInt32((uint)list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            writeItem(this, list[i]);
        }
    }

    public void Dispose()
    {
        byte[]? buf = Interlocked.Exchange(ref _buffer!, null);
        if (buf != null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}

/// <summary>
/// Bounds-checked compact binary reader that rejects malformed or DoS-sized inputs safely.
/// </summary>
public ref struct BinaryPackReader
{
    private readonly ReadOnlySpan<byte> _span;
    private int _position;

    public BinaryPackReader(ReadOnlySpan<byte> span)
    {
        _span = span;
        _position = 0;
    }

    public int Remaining => _span.Length - _position;

    private ReadOnlySpan<byte> Slice(int count)
    {
        if (count < 0 || _position + count > _span.Length)
            throw new InvalidDataException($"Unexpected end of packet: need {count} bytes, remaining {Remaining}.");

        var slice = _span.Slice(_position, count);
        _position += count;
        return slice;
    }

    public byte ReadByte() => Slice(1)[0];

    public bool ReadBool() => ReadByte() != 0;

    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Slice(2));

    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Slice(4));

    public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Slice(8));

    public float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(Slice(4));

    public uint ReadVarUInt32()
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            if (shift >= 35)
                throw new InvalidDataException("Malformed VarUInt32.");

            byte b = ReadByte();
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;

            shift += 7;
        }
    }

    public int ReadVarInt32()
    {
        uint zigzag = ReadVarUInt32();
        return (int)((zigzag >> 1) ^ (uint)-(int)(zigzag & 1));
    }

    public long ReadVarInt64()
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            if (shift >= 70)
                throw new InvalidDataException("Malformed VarInt64.");

            byte b = ReadByte();
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                break;

            shift += 7;
        }

        return (long)((result >> 1) ^ (ulong)-(long)(result & 1));
    }

    public float ReadCoord16() => ReadUInt16() / 64f;

    public string ReadString()
    {
        uint byteCount = ReadVarUInt32();
        if (byteCount == 0) return string.Empty;
        if (byteCount > ProtocolConstants.MaxStringLength)
            throw new InvalidDataException($"String length {byteCount} exceeds limit.");

        return Encoding.UTF8.GetString(Slice((int)byteCount));
    }

    public byte[] ReadBytes()
    {
        uint length = ReadVarUInt32();
        if (length == 0) return Array.Empty<byte>();
        if (length > ProtocolConstants.MaxBulkPayloadBytes)
            throw new InvalidDataException($"Byte payload length {length} exceeds limit.");

        return Slice((int)length).ToArray();
    }

    public List<T> ReadList<T>(Func<BinaryPackReader, (T Item, int Consumed)> _) =>
        throw new NotSupportedException("Use ReadListCount() + loop with ref BinaryPackReader.");

    public int ReadListCount()
    {
        uint count = ReadVarUInt32();
        if (count > ProtocolConstants.MaxListLength)
            throw new InvalidDataException($"List count {count} exceeds limit.");
        return (int)count;
    }
}
