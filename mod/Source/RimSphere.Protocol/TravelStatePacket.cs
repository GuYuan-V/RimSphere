namespace RimSphere.Protocol;

public enum TravelKind : byte { Boarded, Flight, Caravan }

public sealed class TravelGroupDto
{
    public TravelKind Kind { get; set; }
    public int Id { get; set; }
    public int Version { get; set; }
    public string Label { get; set; } = "";
    public string Inspect { get; set; } = "";
    public int TileId { get; set; }
    public int LayerId { get; set; }
    public int Destination { get; set; } = -1;
    public int DestinationLayer { get; set; }
    public int LandingCell { get; set; } = -1;
    public byte Progress { get; set; }
    public string ShuttleDef { get; set; } = "";
    public int Fuel { get; set; }
    public int Capacity { get; set; }
    public bool Locked { get; set; }
    public List<CompactPawnLook> Pawns { get; set; } = new();

    internal void Write(BinaryPackWriter w)
    {
        w.WriteByte((byte)Kind);
        w.WriteVarInt32(Id);
        w.WriteVarInt32(Version);
        w.WriteString(Label);
        w.WriteString(Inspect);
        w.WriteVarInt32(TileId);
        w.WriteVarInt32(LayerId);
        w.WriteVarInt32(Destination);
        w.WriteVarInt32(DestinationLayer);
        w.WriteInt32(LandingCell);
        w.WriteByte(Progress);
        w.WriteString(ShuttleDef);
        w.WriteVarInt32(Fuel);
        w.WriteVarInt32(Capacity);
        w.WriteBool(Locked);
        w.WriteList(Pawns, static (writer, pawn) => pawn.Write(writer));
    }

    internal static TravelGroupDto Read(ref BinaryPackReader r)
    {
        var g = new TravelGroupDto
        {
            Kind = (TravelKind)r.ReadByte(), Id = r.ReadVarInt32(), Version = r.ReadVarInt32(),
            Label = r.ReadString(), Inspect = r.ReadString(),
            TileId = r.ReadVarInt32(), LayerId = r.ReadVarInt32(),
            Destination = r.ReadVarInt32(), DestinationLayer = r.ReadVarInt32(),
            LandingCell = r.ReadInt32(), Progress = r.ReadByte(), ShuttleDef = r.ReadString(),
            Fuel = r.ReadVarInt32(), Capacity = r.ReadVarInt32(), Locked = r.ReadBool()
        };
        int n = r.ReadListCount();
        if ((byte)g.Kind > (byte)TravelKind.Caravan || g.Id < 0 || g.TileId < 0 || g.LayerId < 0 ||
            g.Destination < -1 || g.DestinationLayer < 0 || n > TravelStatePacket.MaxPawns ||
            g.Label.Length > 160 || g.Inspect.Length > 1024 || g.ShuttleDef.Length > 256 ||
            g.Progress > 100 || g.Fuel < 0 || g.Capacity < 0)
            throw new InvalidDataException("Invalid travel group.");
        for (int i = 0; i < n; i++) g.Pawns.Add(CompactPawnLook.Read(ref r));
        return g;
    }
}

// A complete replacement, including empty lists on disembarkation. An opt-in is
// sent only to a relay advertising travel, independently of world cursor sharing.
public sealed class TravelStatePacket : IPacket
{
    public const int MaxGroups = 128, MaxPawns = 512, MaxDefs = 4096;
    public PacketType Type => PacketType.TravelState;
    public PacketChannel Channel => PacketChannel.World;
    public string SettlementKey { get; set; } = "";
    public bool Subscribe { get; set; }
    public List<string> DefTable { get; set; } = new() { "" };
    public List<TravelGroupDto> Groups { get; set; } = new();

    public void Write(BinaryPackWriter w)
    {
        w.WriteString(SettlementKey);
        w.WriteBool(Subscribe);
        if (Subscribe) return;
        w.WriteList(DefTable, static (writer, def) => writer.WriteString(def));
        w.WriteList(Groups, static (writer, group) => group.Write(writer));
    }

    public static TravelStatePacket Read(ref BinaryPackReader r)
    {
        var p = new TravelStatePacket { SettlementKey = r.ReadString(), Subscribe = r.ReadBool() };
        if (!p.Subscribe)
        {
            int defs = r.ReadListCount();
            if (defs is < 1 or > MaxDefs) throw new InvalidDataException("Invalid travel def count.");
            p.DefTable.Clear();
            for (int i = 0; i < defs; i++)
            {
                string def = r.ReadString();
                if (def.Length > 256 || (i == 0 && def.Length != 0)) throw new InvalidDataException("Invalid travel def.");
                p.DefTable.Add(def);
            }
            int count = r.ReadListCount();
            if (count > MaxGroups) throw new InvalidDataException("Too many travel groups.");
            var groups = new HashSet<(TravelKind, int)>();
            var pawns = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                var g = TravelGroupDto.Read(ref r);
                if (!groups.Add((g.Kind, g.Id))) throw new InvalidDataException("Repeated travel group.");
                foreach (var pawn in g.Pawns)
                    if (pawn.ThingId <= 0 || !pawns.Add(pawn.ThingId) || pawns.Count > MaxPawns ||
                        pawn.ApparelDefIdxs.Count > 128 || pawn.DisplayName.Length > 256 ||
                        pawn.Gender > 2 || pawn.FactionTag != 1 || pawn.MoodPercent > 100 ||
                        pawn.KindDefIdx >= defs || pawn.RaceDefIdx >= defs || pawn.HairDefIdx >= defs ||
                        pawn.HeadTypeDefIdx >= defs || pawn.BodyTypeDefIdx >= defs ||
                        pawn.XenotypeDefIdx >= defs || pawn.WeaponDefIdx >= defs ||
                        pawn.ApparelDefIdxs.Any(d => d >= defs))
                        throw new InvalidDataException("Invalid passenger.");
                p.Groups.Add(g);
            }
        }
        if (r.Remaining != 0) throw new InvalidDataException("Unexpected travel data.");
        return p;
    }

    public static bool IsValidArrivalMode(string mode) => mode is ""
        or "AttackEdge" or "AttackCenter"
        or "VisitSettlement" or "TradeSettlement"
        or "SiteEdge" or "SiteCenter"
        or "VisitSpace";

    public static bool ValidOrder(RemoteCommandPacket cmd) =>
        cmd.Kind == RemoteCommandKind.EditTravel && cmd.RequestId.Length is > 0 and <= 80 &&
        cmd.ClickedThingIds.Count == 1 && cmd.ClickedThingIds[0] >= 0 && cmd.PawnIds.Count == 0 &&
        cmd.PackedCells.Count == 5 && cmd.PackedCells[0] >= 0 && cmd.PackedCells[3] >= 0 &&
        cmd.PackedCells[4] >= 0 && cmd.Rotation <= 3 && cmd.StuffDefName.Length <= 32 &&
        cmd.DefName is "Boarded" or "Caravan" && cmd.Label switch
        {
            "Move" => cmd.DefName == "Caravan" && cmd.IntValue >= 0 && cmd.StuffDefName.Length == 0,
            "LaunchFromCaravan" => cmd.DefName == "Caravan" && cmd.IntValue >= 0 && IsValidArrivalMode(cmd.StuffDefName),
            "LaunchFromMap" => cmd.DefName == "Boarded" && cmd.IntValue >= 0 && IsValidArrivalMode(cmd.StuffDefName),
            "Board" => cmd.DefName == "Boarded" && cmd.IntValue > 0 && cmd.PackedCells[2] == -1 && cmd.StuffDefName.Length == 0,
            "RefuelFromCargo" => (cmd.IntValue == -1 || cmd.IntValue > 0) && cmd.StuffDefName.Length == 0,
            "Stop" => cmd.DefName == "Caravan" && cmd.IntValue == -1 && cmd.StuffDefName.Length == 0,
            "Unload" => cmd.DefName == "Boarded" && cmd.IntValue == -1 && cmd.StuffDefName.Length == 0,
            _ => false
        };
}
