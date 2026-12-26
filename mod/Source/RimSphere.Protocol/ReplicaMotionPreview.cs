namespace RimSphere.Protocol;

// Optional, server-to-viewer only. A preview can move an existing drawing, never
// spawn a pawn, deliver orders, change factions, set speed or advance game time.
public sealed class ReplicaMotionPreview
{
    public readonly record struct Point(int Id, float X, float Z)
    {
        public uint WalkRoute { get; init; }
        public Point(int id, float x, float z, uint walkRoute) : this(id, x, z) => WalkRoute = walkRoute;
    }
    public readonly string Settlement;
    public readonly uint Snapshot;
    public readonly long HostMs, ReceivedMs;
    public readonly Point[] Points;
    public bool HasWalkRoutes { get; private init; }
    private const int MaxPoints = 112;
    private const int MaxBytes = 1050;
    private const byte RouteFlag = 0x80;
    // A zero-length routed packet was invalid in v6.3. Use that reserved
    // marker followed by a plain count only for mixed coordinate/route parts.
    private const byte MixedMarker = RouteFlag;
    private const int MaxParts = 12; // Bound each frame to the receiver's preview queue.

    private ReplicaMotionPreview(string key, uint snapshot, long hostMs, long receivedMs, Point[] points) =>
        (Settlement, Snapshot, HostMs, ReceivedMs, Points) = (key, snapshot, hostMs, receivedMs, points);

    private static bool WriteHeader(BinaryPackWriter w, ReplicaDeltaBatchPacket frame, uint snapshot)
    {
        if (frame.PawnDeltas.Count == 0 || frame.HostFrameMs <= 0 ||
            frame.HostTimeSpeed is not (> 0 and <= 4) || snapshot == 0 ||
            frame.TargetViewerId.Length != 0 || frame.SettlementKey.Length is 0 or > 128) return false;
        w.WriteString(frame.SettlementKey);
        w.WriteVarUInt32(snapshot);
        w.WriteVarInt64(frame.HostFrameMs);
        return true;
    }

    // Keep the v6.2 wire format and entry point for viewers advertising format 1.
    public static byte[]? Encode(ReplicaDeltaBatchPacket frame, uint snapshot)
    {
        using var w = new BinaryPackWriter(256);
        if (frame.PawnDeltas.Count > MaxPoints || !WriteHeader(w, frame, snapshot)) return null;
        w.WriteByte((byte)frame.PawnDeltas.Count);
        foreach (var p in frame.PawnDeltas)
        {
            if (p.ThingId <= 0) return null;
            w.WriteVarInt32(p.ThingId);
            w.WriteCoord16(p.X);
            w.WriteCoord16(p.Z);
        }
        return w.Length <= MaxBytes ? w.ToArray() : null;
    }

    // Parts have independent headers and disjoint pawn sets. Losing one must
    // never delay the others. Mark the layout before any points so a truncated
    // route packet cannot be interpreted as an old coordinates-only packet.
    public static List<byte[]>? EncodeWithRoutes(ReplicaDeltaBatchPacket frame, uint snapshot) =>
        EncodeParts(frame, snapshot, compact: false);

    public static List<byte[]>? EncodeCompact(ReplicaDeltaBatchPacket frame, uint snapshot) =>
        EncodeParts(frame, snapshot, compact: true);

    private static uint Route(CompactPawnDelta p) => (p.Flags & 14) == 8 ? p.WalkRoute : 0;

    private static List<byte[]>? EncodeParts(ReplicaDeltaBatchPacket frame, uint snapshot, bool compact)
    {
        using var w = new BinaryPackWriter(256);
        if (frame.PawnDeltas.Count > MaxPoints * MaxParts || !WriteHeader(w, frame, snapshot)) return null;
        int header = w.Length;
        List<byte[]> parts = new(1);
        int index = 0;
        while (index < frame.PawnDeltas.Count)
        {
            if (parts.Count == MaxParts) return null;
            w.Rewind(header);
            // Size this part before writing. Never split one pawn or pay for a
            // second datagram header just to separate the two movement modes.
            int first = index, size = header + 1;
            bool routed = false, plain = false;
            while (index < frame.PawnDeltas.Count && index - first < MaxPoints)
            {
                var p = frame.PawnDeltas[index];
                if (p.ThingId <= 0) return null;
                bool hasRoute = !compact || Route(p) != 0;
                int idBytes = System.Numerics.BitOperations.Log2((uint)p.ThingId << 1) / 7 + 1;
                int next = size + idBytes + 4 + (hasRoute ? 4 : 0);
                if (next + ((routed || hasRoute) && (plain || !hasRoute) ? 1 : 0) > MaxBytes) break;
                size = next;
                routed |= hasRoute;
                plain |= !hasRoute;
                index++;
            }
            if (index == first) return null;
            bool mixed = plain && routed;
            if (mixed) w.WriteByte(MixedMarker);
            w.WriteByte((byte)((routed && !mixed ? RouteFlag : 0) | (index - first)));
            for (int i = first; i < index; i++)
            {
                var p = frame.PawnDeltas[i];
                uint route = Route(p);
                // Positive ZigZag IDs always leave bit 0 clear. Using it as the
                // route-present flag costs no additional bytes for any ID size.
                w.WriteVarUInt32(((uint)p.ThingId << 1) | (mixed && route != 0 ? 1u : 0u));
                w.WriteCoord16(p.X);
                w.WriteCoord16(p.Z);
                if (!compact || route != 0) w.WriteInt32(unchecked((int)route));
            }
            parts.Add(w.ToArray());
        }
        return parts;
    }

    public static ReplicaMotionPreview? Decode(ReadOnlySpan<byte> payload, long now)
    {
        if (payload.Length is 0 or > MaxBytes) return null;
        try
        {
            var r = new BinaryPackReader(payload);
            string key = r.ReadString();
            uint snapshot = r.ReadVarUInt32();
            long hostMs = r.ReadVarInt64();
            byte count = r.ReadByte();
            bool mixed = count == MixedMarker;
            bool routes = (count & RouteFlag) != 0;
            int n = mixed ? r.ReadByte() : count & ~RouteFlag;
            if (key.Length is 0 or > 128 || snapshot == 0 || hostMs <= 0 ||
                n is 0 or > MaxPoints || n * (routes && !mixed ? 9 : 5) > r.Remaining) return null;
            var points = new Point[n];
            int routeCount = 0;
            for (int i = 0; i < n; i++)
            {
                uint packed = r.ReadVarUInt32();
                int id = (int)(packed >> 1);
                bool marked = (packed & 1) != 0;
                if (id <= 0 || (marked && !mixed)) return null;
                float x = r.ReadCoord16(), z = r.ReadCoord16();
                uint route = (mixed ? marked : routes) ? unchecked((uint)r.ReadInt32()) : 0;
                if (marked && route == 0) return null;
                if (route != 0) routeCount++;
                points[i] = new(id, x, z, route);
            }
            if (mixed && (routeCount == 0 || routeCount == n)) return null;
            return r.Remaining == 0 ? new(key, snapshot, hostMs, now, points) { HasWalkRoutes = routes } : null;
        }
        catch (InvalidDataException) { return null; }
    }

    public bool Matches(string key, uint snapshot) =>
        Snapshot == snapshot && StringComparer.OrdinalIgnoreCase.Equals(Settlement, key);
}
