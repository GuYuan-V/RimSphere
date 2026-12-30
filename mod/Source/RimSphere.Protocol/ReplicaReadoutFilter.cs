namespace RimSphere.Protocol;

/// <summary>
/// Per outgoing friendly stream. Omission is already supported by v6.
/// Keep the world's periodic self-repair while avoiding identical bulk pages
/// behind every second of movement. Never suppress ordered world events.
/// </summary>
public sealed class ReplicaReadoutFilter
{
    private ReplicaItems? _items;
    private ReplicaZones? _zones;
    private ReplicaCargo? _cargo;
    private ReplicaThreatForecast? _forecast;
    private byte[]? _schedule, _plans, _sleep, _research, _nestedFields, _bills;
    private readonly Dictionary<int, ReplicaFields.Structure> _buildings = [];
    private readonly Dictionary<int, ReplicaFields.Dirt> _filth = [];
    private readonly Dictionary<int, ReplicaFields.Room> _rooms = [];
    private readonly Dictionary<int, ReplicaFields.Crop> _crops = [];
    private int _pulse;

    public void Trim(ReplicaColonyStatus status, bool requested)
    {
        int refresh = _pulse++ % 5;
        if (status.Forecast is { } forecast)
        {
            if (!requested && refresh != 0 && forecast == _forecast) status.Forecast = null;
            _forecast = forecast;
        }
        // Keep periodic full coverage. Between repairs both bounds and all
        // rows in the changed interval must be replaced together.
        if (status.Items is { } items)
        {
            if (!requested && refresh != 1)
                status.Items = items.SameContents(_items) ? null : items.ChangedInterval(_items);
            _items = items;
        }
        if (status.Zones is { } zones)
        {
            if (!requested && refresh != 2 && (ReferenceEquals(zones, _zones) || zones.SameAs(_zones)))
                status.Zones = null;
            _zones = zones;
        }
        if (status.Cargo is { } cargo)
        {
            if (!requested && refresh != 3 && _cargo is { } old && old.First == cargo.First && old.Last == cargo.Last
                && old.Rows.SequenceEqual(cargo.Rows)) status.Cargo = null;
            _cargo = cargo;
        }
        if (Same(status.WorkSchedule, ReplicaWorkSchedule.Write, ref _schedule, requested || refresh == 0)) status.WorkSchedule = null;
        if (Same(status.Plans, ReplicaPlans.Write, ref _plans, requested || refresh == 3)) status.Plans = null;
        if (Same(status.Sleep, ReplicaSleep.Write, ref _sleep, requested || refresh == 1)) status.Sleep = null;
        if (Same(status.Research, ReplicaResearch.Write, ref _research, requested || refresh == 4)) status.Research = null;
        // A bill acknowledgement must keep arriving before the five-second edit
        // timeout even if its first frame never arrived. Compare the complete page,
        // revisions included. Pawn pages also repair optimistic care settings and
        // carry weapon/suppression state, so leave those at their original cadence.
        if (status.Bills is { } bills && Same(bills, ReplicaBills.Write, ref _bills,
                requested || refresh == 2 || bills.Tables.Exists(static t => t.AcceptedRequest.Length != 0)))
            status.Bills = null;
        status.Fields = TrimFields(status.Fields, requested || refresh == 4);
    }

    private ReplicaFields? TrimFields(ReplicaFields? fields, bool refresh)
    {
        // Fields are independent upserts. Each page rotates through the host
        // collections. Forget all pages together every five pulses so even pages
        // whose rotation is a multiple of five periodically reach late viewers.
        if (refresh)
        {
            _buildings.Clear();
            _filth.Clear();
            _rooms.Clear();
            _crops.Clear();
            _nestedFields = null;
        }
        if (fields == null) return null;
        var delta = new ReplicaFields();
        // Keep whole component and social records, including nested arrays. Compare
        // the encoded representation because these rows contain mutable lists.
        if (fields.People.Count != 0 || fields.Components.Count != 0)
        {
            delta.People.AddRange(fields.People);
            delta.Components.AddRange(fields.Components);
            if (Same(delta, ReplicaFields.Write, ref _nestedFields, refresh))
            {
                delta.People.Clear();
                delta.Components.Clear();
            }
        }
        else _nestedFields = null;
        AddChanges(fields.Buildings, delta.Buildings, _buildings, static b => b.Id);
        AddChanges(fields.Filth, delta.Filth, _filth, static d => d.Id);
        AddChanges(fields.Rooms, delta.Rooms, _rooms, static r => r.Cell);
        AddChanges(fields.Crops, delta.Crops, _crops, static c => c.Id);
        if (refresh) return fields;
        return delta.Buildings.Count + delta.Filth.Count + delta.Rooms.Count + delta.Crops.Count +
            delta.People.Count + delta.Components.Count == 0 ? null : delta;
    }

    private static void AddChanges<T>(List<T> source, List<T> output, Dictionary<int, T> seen, Func<T, int> key)
        where T : struct, IEquatable<T>
    {
        foreach (var row in source)
        {
            int id = key(row);
            if (seen.TryGetValue(id, out var old) && old.Equals(row)) continue;
            seen[id] = row;
            output.Add(row);
        }
    }

    // Catch-up can span several distinct pages. A room temperature update must
    // not replace the only building repair received before the map was ready.
    internal static ReplicaFields? CarryForward(ReplicaFields? prior, ReplicaFields? current)
    {
        if (prior == null) return current;
        if (current == null || ReferenceEquals(prior, current)) return prior;
        var merged = new ReplicaFields();
        KeepNewest(prior.Buildings, current.Buildings, merged.Buildings, static b => b.Id, 4096);
        KeepNewest(prior.Filth, current.Filth, merged.Filth, static d => d.Id, 2048);
        KeepNewest(prior.Rooms, current.Rooms, merged.Rooms, static r => r.Cell, 2048);
        KeepNewest(prior.Crops, current.Crops, merged.Crops, static c => c.Id, 8192);
        KeepNewest(prior.People, current.People, merged.People, static p => p.Id, 32);
        // A primary weapon can move between holders. Its new holder is part of
        // the value, while several rules can independently refer to one slot.
        KeepNewest(prior.Components, current.Components, merged.Components,
            static c => (c.Id, c.Slot, c.Schema), ReplicaFields.MaxComponents);
        return merged;
    }

    private static void KeepNewest<T, TKey>(List<T> prior, List<T> current, List<T> output,
        Func<T, TKey> key, int limit) where TKey : notnull
    {
        if (prior.Count == 0 || current.Count == 0)
        {
            output.AddRange(prior.Count == 0 ? current : prior);
            return;
        }
        var seen = new HashSet<TKey>();
        // Keep chronological order after resolving duplicates and enforcing
        // the protocol's row limits. Older overflow is repaired on refresh.
        for (int i = current.Count - 1; i >= 0 && output.Count < limit; i--)
            if (seen.Add(key(current[i]))) output.Add(current[i]);
        for (int i = prior.Count - 1; i >= 0 && output.Count < limit; i--)
            if (seen.Add(key(prior[i]))) output.Add(prior[i]);
        output.Reverse();
    }

    private static bool Same<T>(T? current, Action<BinaryPackWriter, T> write, ref byte[]? saved, bool refresh) where T : class
    {
        if (current == null) return false;
        using var writer = new BinaryPackWriter();
        write(writer, current);
        if (saved != null && writer.WrittenSpan.SequenceEqual(saved)) return !refresh;
        if (saved?.Length == writer.WrittenSpan.Length) writer.WrittenSpan.CopyTo(saved);
        else saved = writer.WrittenSpan.ToArray();
        return false;
    }
}
