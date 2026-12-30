namespace RimSphere.Protocol;

// The existing routed colony-panel request/reply works on the initial v6 relay.
// An open dialog gets a fresh ID. Revisions cover player edits AND local edits.
public sealed record TradeLine(string Def, string Label, int Colony, int Trader, int Min, int Max,
    float Buy, float Sell, bool WillTrade, bool Editable, bool Currency,
    string Stuff = "", byte Quality = byte.MaxValue, int HitPoints = -1, float MarketValue = 0f,
    byte PriceTypeBuy = 3, byte PriceTypeSell = 3, int SampleThingId = 0, string KindDef = "",
    byte Gender = 0, bool IsFavor = false);

public sealed class TradePanel
{
    public const string Name = "RimSphere.Trade.1";
    public const int MaxRows = 8192;
    public const int MaxBytes = 1024 * 1024;
    public const int ChunkSize = 12000;
    public const int MaxChunks = (MaxBytes + ChunkSize - 1) / ChunkSize;
    public string Id = "";
    public int Revision;
    public string Settlement = "", Trader = "", Kind = "", Negotiator = "";
    public string TraderKindDef = "", TraderFactionDef = "", TraderFactionName = "";
    public byte TraderFactionRelation = 1;
    public bool CanGift, IsFavorCurrency;
    public int NegotiatorThingId;
    public bool Gifts;
    public int Goodwill;
    public List<TradeLine> Rows = [];
    public int[] Counts = [];

    public static bool CanEdit(ColonyPermissionFlags permissions) =>
        permissions.CanControlHostPawns() && permissions.CanManageBillsAndForbid();

    public static bool IsRequest(RemoteCommandPacket cmd) =>
        cmd.Kind == RemoteCommandKind.RefreshColonyPanels && cmd.DefName == Name;

    public bool Matches(RemoteCommandPacket cmd)
    {
        if (!IsRequest(cmd) || cmd.StuffDefName != Id || Id.Length == 0 ||
            cmd.IntValue != Revision || cmd.PawnIds.Count != 0 || cmd.ClickedThingIds.Count != 0) return false;
        if (cmd.Label is "accept" or "reset" or "gift") return cmd.PackedCells.Count == 0;
        if (cmd.Label != "count" || cmd.PackedCells.Count != 2) return false;
        int index = cmd.PackedCells[0], value = cmd.PackedCells[1];
        return (uint)index < (uint)Rows.Count && Rows[index] is { Editable: true, WillTrade: true } row &&
            (!row.Currency || Gifts) && value >= row.Min && value <= row.Max;
    }

    // A catalog is sent on opening, rejoining or a change of available stock.
    // Ordinary edits transfer only the quantities and the currency balance.
    public byte[] Encode(bool catalog)
    {
        if (Rows.Count != Counts.Length || Rows.Count > MaxRows) throw new InvalidDataException();
        using var w = new BinaryPackWriter();
        w.WriteString(Id);
        w.WriteVarInt32(Revision);
        w.WriteBool(catalog);
        w.WriteVarInt32(Goodwill);
        w.WriteVarInt32(Counts.Length);
        if (catalog)
        {
            w.WriteString(Settlement);
            w.WriteString(Trader);
            w.WriteString(Kind);
            w.WriteString(Negotiator);
            w.WriteBool(Gifts);
            w.WriteString(TraderKindDef);
            w.WriteString(TraderFactionDef);
            w.WriteString(TraderFactionName);
            w.WriteByte(TraderFactionRelation);
            w.WriteBool(CanGift);
            w.WriteBool(IsFavorCurrency);
            w.WriteVarInt32(NegotiatorThingId);
            foreach (var row in Rows)
            {
                w.WriteString(row.Def);
                w.WriteString(row.Label);
                w.WriteVarInt32(row.Colony);
                w.WriteVarInt32(row.Trader);
                w.WriteVarInt32(row.Min);
                w.WriteVarInt32(row.Max);
                w.WriteSingle(row.Buy);
                w.WriteSingle(row.Sell);
                w.WriteBool(row.WillTrade);
                w.WriteBool(row.Editable);
                w.WriteBool(row.Currency);
                w.WriteString(row.Stuff);
                w.WriteByte(row.Quality);
                w.WriteVarInt32(row.HitPoints);
                w.WriteSingle(row.MarketValue);
                w.WriteByte(row.PriceTypeBuy);
                w.WriteByte(row.PriceTypeSell);
                w.WriteVarInt32(row.SampleThingId);
                w.WriteString(row.KindDef);
                w.WriteByte(row.Gender);
                w.WriteBool(row.IsFavor);
                if (w.Length > MaxBytes) throw new InvalidDataException();
            }
        }
        foreach (int count in Counts) w.WriteVarInt32(count);
        if (w.Length > MaxBytes) throw new InvalidDataException();
        return w.ToArray();
    }

    // Decode the trader's rows and the colony's available stock.
    public static TradePanel Decode(ReadOnlySpan<byte> data, TradePanel? prior)
    {
        if (data.Length > MaxBytes) throw new InvalidDataException();
        var r = new BinaryPackReader(data);
        string id = r.ReadString();
        int revision = r.ReadVarInt32();
        bool catalog = r.ReadBool();
        int goodwill = r.ReadVarInt32(), count = r.ReadVarInt32();
        if (!Guid.TryParseExact(id, "N", out _) || revision <= 0 || (uint)count > MaxRows)
            throw new InvalidDataException();
        var p = new TradePanel { Id = id, Revision = revision, Goodwill = goodwill };
        if (catalog)
        {
            p.Settlement = r.ReadString();
            p.Trader = r.ReadString();
            p.Kind = r.ReadString();
            p.Negotiator = r.ReadString();
            p.Gifts = r.ReadBool();
            p.TraderKindDef = r.ReadString();
            p.TraderFactionDef = r.ReadString();
            p.TraderFactionName = r.ReadString();
            p.TraderFactionRelation = r.ReadByte();
            p.CanGift = r.ReadBool();
            p.IsFavorCurrency = r.ReadBool();
            p.NegotiatorThingId = r.ReadVarInt32();
            if (p.TraderFactionRelation > 2) throw new InvalidDataException();
            for (int i = 0; i < count; i++)
            {
                var row = new TradeLine(r.ReadString(), r.ReadString(), r.ReadVarInt32(), r.ReadVarInt32(),
                    r.ReadVarInt32(), r.ReadVarInt32(), r.ReadSingle(), r.ReadSingle(),
                    r.ReadBool(), r.ReadBool(), r.ReadBool(),
                    r.ReadString(), r.ReadByte(), r.ReadVarInt32(), r.ReadSingle(),
                    r.ReadByte(), r.ReadByte(), r.ReadVarInt32(), r.ReadString(),
                    r.ReadByte(), r.ReadBool());
                if (row.Colony < 0 || row.Trader < 0 || row.Min > 0 || row.Max < 0 ||
                    !float.IsFinite(row.Buy) || !float.IsFinite(row.Sell) ||
                    !float.IsFinite(row.MarketValue) || row.MarketValue < 0f || row.Gender > 2)
                    throw new InvalidDataException();
                p.Rows.Add(row);
            }
        }
        else
        {
            if (prior == null || prior.Id != id || prior.Rows.Count != count || revision <= prior.Revision)
                throw new InvalidDataException();
            p.Settlement = prior.Settlement;
            p.Trader = prior.Trader;
            p.Kind = prior.Kind;
            p.Negotiator = prior.Negotiator;
            p.Gifts = prior.Gifts;
            p.TraderKindDef = prior.TraderKindDef;
            p.TraderFactionDef = prior.TraderFactionDef;
            p.TraderFactionName = prior.TraderFactionName;
            p.TraderFactionRelation = prior.TraderFactionRelation;
            p.CanGift = prior.CanGift;
            p.IsFavorCurrency = prior.IsFavorCurrency;
            p.NegotiatorThingId = prior.NegotiatorThingId;
            p.Rows = prior.Rows;
        }
        p.Counts = new int[count];
        for (int i = 0; i < count; i++) p.Counts[i] = r.ReadVarInt32();
        if (r.Remaining != 0) throw new InvalidDataException();
        return p;
    }
}
