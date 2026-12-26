namespace RimSphere.Protocol;

/// <summary>Selection lines are visual only. They never supply the movement predictor.</summary>
public sealed class ReplicaSelectionPath
{
    public readonly record struct Cell(int X, int Z);
    public const int MaxNodes = 2048;
    private Cell[]? _cells;
    private int _destination, _first;
    private uint _prefix;
    private int _x, _z;
    private Cell[]? _short;
    private bool _drafted, _received;

    // Label uses one ASCII character per adjacent step. The first cell and
    // destination signature use the existing cell and integer event fields.
    public static char Step(int dx, int dz) =>
        dx is < -1 or > 1 || dz is < -1 or > 1 || (dx | dz) == 0 ? '\0' : (char)('5' + dx + dz * 3);

    public void Receive(MapDeltaEvent path, int width, int height)
    {
        _cells = null;
        _prefix = 0;
        _received = true;
        _first = 0;
        if (path.Flags != 1 || path.Label.Length >= MaxNodes ||
            path.CellX >= width || path.CellZ >= height) return;
        int x = path.CellX, z = path.CellZ;
        var points = new Cell[path.Label.Length + 1];
        points[0] = new(x, z);
        for (int i = 0; i < path.Label.Length; i++)
        {
            int n = path.Label[i] - '1';
            if (n is < 0 or > 8 or 4) return;
            x += n % 3 - 1;
            z += n / 3 - 1;
            if ((uint)x >= width || (uint)z >= height) return;
            points[i + 1] = new(x, z);
        }
        _cells = points;
        _destination = path.IntValue;
    }

    public void Observe(CompactPawnDelta pawn)
    {
        bool walking = (pawn.Flags & 14) == 8;
        bool drafted = (pawn.Flags & 1) != 0;
        // The host may already have assigned a civilian job in this same
        // frame. A fresh route is valid, a cached drafted route is not.
        if (!walking || pawn.PathSignature != _destination || (_drafted && !drafted && !_received))
            _cells = null;
        _drafted = drafted;
        _received = false;
        _prefix = walking ? pawn.WalkRoute : 0;
        _x = (int)pawn.X;
        _z = (int)pawn.Z;
    }

    public ReadOnlySpan<Cell> Remaining(float x, float z, bool visible = true)
    {
        if (_cells != null)
        {
            // Follow the pawn while hidden too: the bounded search in Advance
            // must not fall a screen behind when a long path is shown again.
            _first = Advance(_cells, _first, x, z);
            return visible ? _cells.AsSpan(_first) : [];
        }
        if (!visible) return [];
        // A previous-version host, or the first frames after selecting, can
        // still show the confirmed short prefix. Never draw through walls to
        // the job destination just because we know the destination cell.
        uint route = _prefix;
        if (!ReplicaWalkRoute.TryStart(ref route, _x, _z, out int a, out int b)) return [];
        _short ??= new Cell[7];
        _short[0] = new(a, b);
        int count = 1;
        while (route != 0 && ReplicaWalkRoute.TryNext(ref route, ref a, ref b))
            _short[count++] = new(a, b);
        var cells = _short.AsSpan(0, count);
        return cells[Advance(cells, 0, x, z)..];
    }

    // Use the rendered position, which may lag the host or advance slightly
    // beyond its last sample. Never reintroduce steps already walked.
    private static int Advance(ReadOnlySpan<Cell> cells, int first, float x, float z)
    {
        if (first >= cells.Length) return first;
        int end = Math.Min(cells.Length, first + 24);
        for (int i = first; i < end; i++)
        {
            var p = cells[i];
            if (p.X != (int)x || p.Z != (int)z) continue;
            float dx = x - p.X - .5f, dz = z - p.Z - .5f;
            if (dx * dx + dz * dz <= .01f) return i + 1;
            if (i + 1 < cells.Length && dx * (cells[i + 1].X - p.X) + dz * (cells[i + 1].Z - p.Z) > .03f)
                return i + 1;
            return i;
        }
        return first;
    }
}
