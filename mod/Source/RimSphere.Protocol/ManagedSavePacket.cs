using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;

namespace RimSphere.Protocol;

public enum SaveOp : byte
{
    Query, Empty, Pending, Available, Upload, Next, Chunk, Download, Loaded, Ready, Saved, Denied, Review, Reserve, Automatic, Queued, Granted, Cancel
}

// Only one unacknowledged chunk in flight. Saves never use the UDP preview channel.
public sealed class ManagedSavePacket : IPacket
{
    public PacketType Type => PacketType.ManagedSave;
    public PacketChannel Channel => PacketChannel.Transfer;
    public SaveOp Op { get; init; }
    public long Version { get; init; }
    public int Offset { get; init; }
    public int Total { get; init; }
    public string Digest { get; init; } = "";
    public string Message { get; init; } = "";
    public byte[] Data { get; init; } = [];
    public const int ChunkSize = 192 * 1024;
    public const int MaxBytes = 32 * 1024 * 1024;
    public const int MaxRaw = 256 * 1024 * 1024;
    public const int ChallengeLength = 16;
    public const int ProofLength = 32;

    public static byte[] ComputeCacheProof(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> packed)
    {
        if (nonce.Length != ChallengeLength || packed.Length is < 1 or > MaxBytes)
            throw new InvalidDataException("联机存档校验参数无效。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(nonce);
        hash.AppendData(packed);
        return hash.GetHashAndReset();
    }

    public void Write(BinaryPackWriter w)
    {
        w.WriteByte((byte)Op);
        w.WriteVarInt64(Version);
        w.WriteVarInt32(Offset);
        w.WriteVarInt32(Total);
        w.WriteString(Digest);
        w.WriteString(Message);
        w.WriteBytes(Data);
    }

    public static ManagedSavePacket Read(ref BinaryPackReader r)
    {
        var result = new ManagedSavePacket
        {
            Op = (SaveOp)r.ReadByte(),
            Version = r.ReadVarInt64(),
            Offset = r.ReadVarInt32(),
            Total = r.ReadVarInt32(),
            Digest = r.ReadString(),
            Message = r.ReadString(),
            Data = r.ReadBytes()
        };
        if (result.Data.Length > ChunkSize || result.Digest.Length > 64 || result.Message.Length > 512 ||
            result.Total is < 0 or > MaxBytes || result.Offset is < 0 or > MaxBytes || r.Remaining != 0)
            throw new InvalidDataException("联机存档数据超限。");
        return result;
    }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static byte[] Pack(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length is < 1 or > MaxRaw) throw new InvalidDataException("原始存档大小超限。");
        using var packed = new MemoryStream();
        using (var zip = new GZipStream(packed, CompressionLevel.Fastest, true)) input.CopyTo(zip);
        if (packed.Length > MaxBytes) throw new InvalidDataException("压缩存档超过 32 MiB。");
        return packed.ToArray();
    }

    // Inspect only the two game fields. The server never instantiates mod types or runs Scribe.
    public static (string Guid, long Tick) Inspect(byte[] bytes, Stream? output = null)
    {
        if (bytes.Length is < 1 or > MaxBytes) throw new InvalidDataException();
        using var input = new MemoryStream(bytes, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var bounded = new BoundedReader(gzip, output);
        using var xml = XmlReader.Create(bounded, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxRaw
        });
        string[] stack = new string[5];
        string? id = null;
        long tick = -1;
        while (xml.Read())
        {
            if (xml.NodeType != XmlNodeType.Element || xml.Depth >= stack.Length) continue;
            stack[xml.Depth] = xml.Name;
            if (stack[0] != "savegame" || stack[1] != "game") continue;
            if (xml.Depth == 3 && stack[2] == "tickManager" && xml.Name == "ticksGame")
            {
                if (tick >= 0 || !long.TryParse(xml.ReadString(), out tick) || tick < 0) throw new InvalidDataException();
            }
            if (xml.Depth == 4 && stack[2] == "components" && stack[3] == "li" && xml.Name == "rimsphere_saveGuid")
            {
                if (id != null) throw new InvalidDataException();
                id = xml.ReadString();
            }
        }
        if (id is not { Length: > 0 and <= 64 } || tick < 0) throw new InvalidDataException("缺少星环存档标识或游戏时间。");
        return (id, tick);
    }

    private sealed class BoundedReader(Stream source, Stream? output) : Stream
    {
        private int _read;
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = source.Read(buffer, offset, count);
            _read += n;
            if (_read > MaxRaw) throw new InvalidDataException("存档解压超限。");
            output?.Write(buffer, offset, n);
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
