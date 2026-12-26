namespace RimSphere.Protocol;

/// <summary>Friendly colony readout. Safety is safe (0), unsafe soon (1), or unsafe (2).
/// An empty label explicitly removes a previous forecast.</summary>
public sealed record ReplicaThreatForecast(string Label, string Tooltip, byte Safety)
{
    public const int MaxLabelLength = 512;
    public const int MaxTooltipLength = 4096;
    private const byte Marker = 0x76;

    private void Validate()
    {
        if (Safety > 2 || Label is null or { Length: > MaxLabelLength } ||
            Tooltip is null or { Length: > MaxTooltipLength })
            throw new InvalidDataException("Invalid threat forecast.");
    }

    // No presence byte for unmodified streams. Walk hints follow this section.
    internal void WriteTail(BinaryPackWriter w, int limit)
    {
        Validate();
        int start = w.Length;
        w.WriteByte(Marker);
        w.WriteByte(Safety);
        w.WriteString(Label);
        w.WriteString(Tooltip);
        if (w.Length > limit) w.Rewind(start);
    }

    internal static ReplicaThreatForecast? ReadTail(ref BinaryPackReader r)
    {
        var probe = r;
        if (probe.Remaining == 0 || probe.ReadByte() != Marker) return null;
        byte safety = probe.ReadByte();
        var forecast = new ReplicaThreatForecast(probe.ReadString(), probe.ReadString(), safety);
        forecast.Validate();
        r = probe;
        return forecast;
    }
}
