namespace RimSphere.Protocol;

public readonly record struct HomeTile(int Layer, int Tile)
{
    public bool Valid => Layer is >= 0 and <= ushort.MaxValue && Tile is >= 0 and <= 0xffffff;
}

public sealed record LandClaim(HomeTile Site, string Name, string Key = "", string Player = "", string Owner = "")
{
    public string Occupied => $"此地已由 {Owner} 的「{Name}」占用，请另选地块。";
}

public enum LandOp : byte { Query, Directory, Register, Release, Reserve, Granted, Denied, Cancel }

// Welcome advertises support. Only subscribers get the extra directory, so
// older clients continue to receive the original settlement list unchanged.
public sealed class LandPacket : IPacket
{
    public const int MaxHomes = 64;
    public PacketType Type => PacketType.Land;
    public PacketChannel Channel => PacketChannel.World;
    public LandOp Op { get; set; }
    public HomeTile Site { get; set; }
    public int Request { get; set; }
    public string Text { get; set; } = "";
    public List<LandClaim> Claims { get; set; } = [];
    public SettlementRegisterPacket? Registration { get; set; }

    public void Write(BinaryPackWriter w)
    {
        w.WriteByte((byte)Op);
        if (Op == LandOp.Query) return;
        if (Op is LandOp.Register or LandOp.Directory)
        {
            w.WriteVarUInt32((uint)Claims.Count);
            foreach (var c in Claims)
            {
                w.WriteVarInt32(c.Site.Layer);
                w.WriteVarInt32(c.Site.Tile);
                w.WriteString(c.Name);
                if (Op != LandOp.Directory) continue;
                w.WriteString(c.Key);
                w.WriteString(c.Player);
                w.WriteString(c.Owner);
            }
            // Registration has an optional trailing world setup, so always write it last.
            if (Op == LandOp.Register) Registration!.Write(w);
            return;
        }
        w.WriteVarInt32(Site.Layer);
        w.WriteVarInt32(Site.Tile);
        w.WriteVarInt32(Request);
        w.WriteString(Text);
    }

    public static LandPacket Read(ref BinaryPackReader r)
    {
        var p = new LandPacket { Op = (LandOp)r.ReadByte() };
        if (p.Op > LandOp.Cancel) throw new InvalidDataException("Unknown land operation");
        if (p.Op == LandOp.Query) return p;
        if (p.Op is LandOp.Directory or LandOp.Register)
        {
            int count = r.ReadListCount();
            if (p.Op == LandOp.Register && count > MaxHomes) throw new InvalidDataException("Too many homes");
            for (int i = 0; i < count; i++)
            {
                var site = new HomeTile(r.ReadVarInt32(), r.ReadVarInt32());
                string name = r.ReadString();
                p.Claims.Add(p.Op == LandOp.Register ? new(site, name)
                    : new(site, name, r.ReadString(), r.ReadString(), r.ReadString()));
            }
            if (p.Op == LandOp.Register) p.Registration = SettlementRegisterPacket.Read(ref r);
        }
        else
        {
            p.Site = new HomeTile(r.ReadVarInt32(), r.ReadVarInt32());
            p.Request = r.ReadVarInt32();
            p.Text = r.ReadString();
        }
        return p;
    }
}
