using System.IO.Compression;

namespace RimSphere.Protocol;

[Flags]
public enum ReplicaExtrasFlags : ushort
{
    None = 0,
    HasIdeo = 1,
    HasHistory = 2,
    HasMechanitor = 4,
    HasSemiRandomResearch = 8,
    HasFactionRelations = 16,
    HasGeneData = 32,
    HasGlobalModStates = 64,
    HasItemVisuals = 128
}

public sealed record ReplicaIdeoData(byte[] IdeoXmlBrotli, int IdeoHash, int IdeoLoadId);

public sealed record ReplicaHistoryCurve(string DefName, float[] Samples);

public sealed class ReplicaHistoryData
{
    public float WealthTotal { get; set; }
    public float WealthItems { get; set; }
    public float WealthBuildings { get; set; }
    public float WealthPawns { get; set; }
    public float WealthFloorsOnly { get; set; }
    public List<ReplicaHistoryCurve> Curves { get; } = [];
}

public sealed record ReplicaControlGroupData(
    int Index,
    string WorkModeDef,
    float RechargeMin,
    float RechargeMax,
    List<int> MechIds);

public sealed record ReplicaMechanitorRow(
    int PawnId,
    int TotalBandwidth,
    int UsedBandwidth,
    List<ReplicaControlGroupData> Groups);

public sealed record ReplicaMechState(
    int PawnId,
    int OverseerId,
    float EnergyPct,
    bool AutoRepair);

public sealed class ReplicaMechanitorData
{
    public List<ReplicaMechanitorRow> Mechanitors { get; } = [];
    public List<ReplicaMechState> Mechs { get; } = [];
}

public sealed class ReplicaSemiRandomData
{
    public bool Active { get; set; }
    public bool Rerolled { get; set; }
    public List<string> Offers { get; } = [];
    public List<string> Snoozed { get; } = [];
}

public sealed record ReplicaFactionRelation(
    int LoadId,
    string DefName,
    string Name,
    int Goodwill,
    byte RelationKind,
    string LeaderName,
    int ColorRgb);

public enum ReplicaGeneOwnerKind : byte
{
    Pawn = 0,
    Corpse = 1,
    Genepack = 2,
    GeneBank = 3
}

public sealed class ReplicaGeneEntry
{
    public int ThingId { get; set; }
    public ReplicaGeneOwnerKind Kind { get; set; }
    public string XenotypeDef { get; set; } = string.Empty;
    public string CustomXenotypeName { get; set; } = string.Empty;
    public List<string> Endogenes { get; } = [];
    public List<string> Xenogenes { get; } = [];
    public List<List<string>> ContainedPacks { get; } = [];
}

public sealed record ReplicaGlobalModEntry(string Schema, string JsonPayload);

/// <summary>
/// Optional trailing section (magic 0x7D 0xE7) attached to ReplicaColonyStatus.
/// Each sub-section is gated by a bit flag and costs 0 bytes when unchanged.
/// </summary>
public sealed class ReplicaColonyExtras
{
    public const int MaxIdeoBytes = 64 * 1024;
    public const int MaxCurves = 32;
    public const int MaxSamplesPerCurve = 200;
    public const int MaxMechanitors = 64;
    public const int MaxMechs = 256;
    public const int MaxResearchEntries = 128;
    public const int MaxFactions = 128;
    public const int MaxGeneEntries = 256;
    public const int MaxGenesPerEntry = 128;
    public const int MaxPacksPerBank = 32;
    public const int MaxGlobalModEntries = 32;
    public const int MaxGlobalModBytes = 16384;

    private const byte Marker0 = 0x7D;
    private const byte Marker1 = 0xE7;

    public ReplicaIdeoData? Ideo { get; set; }
    public ReplicaHistoryData? History { get; set; }
    public ReplicaMechanitorData? Mechanitor { get; set; }
    public ReplicaSemiRandomData? SemiRandomResearch { get; set; }
    public List<ReplicaFactionRelation>? Factions { get; set; }
    public List<ReplicaGeneEntry>? Genes { get; set; }
    public List<ReplicaGlobalModEntry>? GlobalModStates { get; set; }
    public List<string>? WrittenGlobalSchemas { get; set; }
    public ReplicaItemVisuals? ItemVisuals { get; set; }

    public bool IsEmpty =>
        Ideo == null &&
        History == null &&
        Mechanitor == null &&
        SemiRandomResearch == null &&
        (Factions == null || Factions.Count == 0) &&
        (Genes == null || Genes.Count == 0) &&
        (GlobalModStates == null || GlobalModStates.Count == 0) &&
        (ItemVisuals == null || ItemVisuals.Rows.Count == 0);

    public static ReplicaColonyExtras? Merge(ReplicaColonyExtras? prior, ReplicaColonyExtras? current)
    {
        if (prior == null) return current;
        if (current == null) return prior;
        return new ReplicaColonyExtras
        {
            Ideo = current.Ideo ?? prior.Ideo,
            History = current.History ?? prior.History,
            Mechanitor = current.Mechanitor ?? prior.Mechanitor,
            SemiRandomResearch = current.SemiRandomResearch ?? prior.SemiRandomResearch,
            Factions = current.Factions is { Count: > 0 } ? current.Factions : prior.Factions,
            Genes = current.Genes is { Count: > 0 } ? current.Genes : prior.Genes,
            GlobalModStates = MergeGlobal(prior.GlobalModStates, current.GlobalModStates),
            ItemVisuals = ReplicaItemVisuals.Merge(prior.ItemVisuals, current.ItemVisuals)
        };
    }

    private static List<ReplicaGlobalModEntry>? MergeGlobal(
        List<ReplicaGlobalModEntry>? prior,
        List<ReplicaGlobalModEntry>? current)
    {
        if (prior == null || prior.Count == 0) return current;
        if (current == null || current.Count == 0) return prior;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in prior) map[e.Schema] = e.JsonPayload;
        foreach (var e in current) map[e.Schema] = e.JsonPayload;
        return map.Select(p => new ReplicaGlobalModEntry(p.Key, p.Value)).ToList();
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    private static void Validate(bool ok, string msg)
    {
        if (!ok) throw new InvalidDataException(msg);
    }

    public static byte[] CompressUtf8(string text)
    {
        byte[] raw = System.Text.Encoding.UTF8.GetBytes(text);
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            brotli.Write(raw, 0, raw.Length);
        return output.ToArray();
    }

    public static string DecompressUtf8(byte[] compressed, int maxBytes = 256 * 1024)
    {
        using var input = new MemoryStream(compressed);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buf = new byte[4096];
        int total = 0;
        int read;
        while ((read = brotli.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InvalidDataException("Decompressed extras payload too large.");
            output.Write(buf, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(output.ToArray());
    }

    // Append colony data after the core frame.
    internal void WriteTail(BinaryPackWriter w, int limit)
    {
        if (IsEmpty) return;

        // Compute which sections fit inside the remaining frame budget.
        int start = w.Length;
        using var body = new BinaryPackWriter(256);
        ReplicaExtrasFlags flags = ReplicaExtrasFlags.None;

        void TryAppend(ReplicaExtrasFlags bit, Action<BinaryPackWriter> writeSection)
        {
            int secStart = body.Length;
            try
            {
                writeSection(body);
                if (start + 4 + body.Length > limit)
                    body.Rewind(secStart);
                else
                    flags |= bit;
            }
            catch
            {
                body.Rewind(secStart);
            }
        }

        if (Ideo != null && Ideo.IdeoXmlBrotli.Length is > 0 and <= MaxIdeoBytes)
        {
            TryAppend(ReplicaExtrasFlags.HasIdeo, bw =>
            {
                bw.WriteBytes(Ideo.IdeoXmlBrotli);
                bw.WriteInt32(Ideo.IdeoHash);
                bw.WriteVarInt32(Ideo.IdeoLoadId);
            });
        }

        if (History != null)
        {
            TryAppend(ReplicaExtrasFlags.HasHistory, bw =>
            {
                bw.WriteSingle(float.IsFinite(History.WealthTotal) ? History.WealthTotal : 0f);
                bw.WriteSingle(float.IsFinite(History.WealthItems) ? History.WealthItems : 0f);
                bw.WriteSingle(float.IsFinite(History.WealthBuildings) ? History.WealthBuildings : 0f);
                bw.WriteSingle(float.IsFinite(History.WealthPawns) ? History.WealthPawns : 0f);
                bw.WriteSingle(float.IsFinite(History.WealthFloorsOnly) ? History.WealthFloorsOnly : 0f);
                int cCount = Math.Min(History.Curves.Count, MaxCurves);
                bw.WriteVarUInt32((uint)cCount);
                for (int i = 0; i < cCount; i++)
                {
                    var c = History.Curves[i];
                    bw.WriteString(Clip(c.DefName, 128));
                    int sCount = Math.Min(c.Samples.Length, MaxSamplesPerCurve);
                    bw.WriteVarUInt32((uint)sCount);
                    for (int j = 0; j < sCount; j++)
                        bw.WriteSingle(float.IsFinite(c.Samples[j]) ? c.Samples[j] : 0f);
                }
            });
        }

        if (Mechanitor != null)
        {
            TryAppend(ReplicaExtrasFlags.HasMechanitor, bw =>
            {
                int mCount = Math.Min(Mechanitor.Mechanitors.Count, MaxMechanitors);
                bw.WriteVarUInt32((uint)mCount);
                for (int i = 0; i < mCount; i++)
                {
                    var m = Mechanitor.Mechanitors[i];
                    bw.WriteVarInt32(m.PawnId);
                    bw.WriteVarInt32(m.TotalBandwidth);
                    bw.WriteVarInt32(m.UsedBandwidth);
                    int gCount = Math.Min(m.Groups.Count, 16);
                    bw.WriteVarUInt32((uint)gCount);
                    for (int g = 0; g < gCount; g++)
                    {
                        var grp = m.Groups[g];
                        bw.WriteVarInt32(grp.Index);
                        bw.WriteString(Clip(grp.WorkModeDef, 128));
                        bw.WriteSingle(float.IsFinite(grp.RechargeMin) ? grp.RechargeMin : 0.05f);
                        bw.WriteSingle(float.IsFinite(grp.RechargeMax) ? grp.RechargeMax : 1f);
                        int idCount = Math.Min(grp.MechIds.Count, MaxMechs);
                        bw.WriteVarUInt32((uint)idCount);
                        for (int k = 0; k < idCount; k++) bw.WriteVarInt32(grp.MechIds[k]);
                    }
                }
                int rCount = Math.Min(Mechanitor.Mechs.Count, MaxMechs);
                bw.WriteVarUInt32((uint)rCount);
                for (int i = 0; i < rCount; i++)
                {
                    var ms = Mechanitor.Mechs[i];
                    bw.WriteVarInt32(ms.PawnId);
                    bw.WriteVarInt32(ms.OverseerId);
                    bw.WriteSingle(float.IsFinite(ms.EnergyPct) ? Math.Clamp(ms.EnergyPct, 0f, 1f) : 0f);
                    bw.WriteBool(ms.AutoRepair);
                }
            });
        }

        if (SemiRandomResearch != null)
        {
            TryAppend(ReplicaExtrasFlags.HasSemiRandomResearch, bw =>
            {
                bw.WriteBool(SemiRandomResearch.Active);
                bw.WriteBool(SemiRandomResearch.Rerolled);
                int oCount = Math.Min(SemiRandomResearch.Offers.Count, MaxResearchEntries);
                bw.WriteVarUInt32((uint)oCount);
                for (int i = 0; i < oCount; i++) bw.WriteString(Clip(SemiRandomResearch.Offers[i], 128));
                int sCount = Math.Min(SemiRandomResearch.Snoozed.Count, MaxResearchEntries);
                bw.WriteVarUInt32((uint)sCount);
                for (int i = 0; i < sCount; i++) bw.WriteString(Clip(SemiRandomResearch.Snoozed[i], 128));
            });
        }

        if (Factions is { Count: > 0 })
        {
            TryAppend(ReplicaExtrasFlags.HasFactionRelations, bw =>
            {
                int fCount = Math.Min(Factions.Count, MaxFactions);
                bw.WriteVarUInt32((uint)fCount);
                for (int i = 0; i < fCount; i++)
                {
                    var f = Factions[i];
                    bw.WriteVarInt32(f.LoadId);
                    bw.WriteString(Clip(f.DefName, 128));
                    bw.WriteString(Clip(f.Name, 128));
                    bw.WriteVarInt32(f.Goodwill);
                    bw.WriteByte(f.RelationKind);
                    bw.WriteString(Clip(f.LeaderName, 128));
                    bw.WriteInt32(f.ColorRgb);
                }
            });
        }

        if (Genes is { Count: > 0 })
        {
            TryAppend(ReplicaExtrasFlags.HasGeneData, bw =>
            {
                int gCount = Math.Min(Genes.Count, MaxGeneEntries);
                bw.WriteVarUInt32((uint)gCount);
                for (int i = 0; i < gCount; i++)
                {
                    var g = Genes[i];
                    bw.WriteVarInt32(g.ThingId);
                    bw.WriteByte((byte)g.Kind);
                    bw.WriteString(Clip(g.XenotypeDef, 128));
                    bw.WriteString(Clip(g.CustomXenotypeName, 128));
                    int eCount = Math.Min(g.Endogenes.Count, MaxGenesPerEntry);
                    bw.WriteVarUInt32((uint)eCount);
                    for (int j = 0; j < eCount; j++) bw.WriteString(Clip(g.Endogenes[j], 128));
                    int xCount = Math.Min(g.Xenogenes.Count, MaxGenesPerEntry);
                    bw.WriteVarUInt32((uint)xCount);
                    for (int j = 0; j < xCount; j++) bw.WriteString(Clip(g.Xenogenes[j], 128));
                    int pCount = Math.Min(g.ContainedPacks.Count, MaxPacksPerBank);
                    bw.WriteVarUInt32((uint)pCount);
                    for (int p = 0; p < pCount; p++)
                    {
                        var pack = g.ContainedPacks[p];
                        int pgCount = Math.Min(pack.Count, MaxGenesPerEntry);
                        bw.WriteVarUInt32((uint)pgCount);
                        for (int j = 0; j < pgCount; j++) bw.WriteString(Clip(pack[j], 128));
                    }
                }
            });
        }

        if (GlobalModStates is { Count: > 0 })
        {
            var valid = GlobalModStates
                .Where(e => e.Schema is { Length: > 0 and <= 128 } &&
                            e.JsonPayload is { Length: > 0 and <= MaxGlobalModBytes } &&
                            System.Text.Encoding.UTF8.GetByteCount(e.JsonPayload) <= MaxGlobalModBytes)
                .Take(MaxGlobalModEntries)
                .ToList();
            if (valid.Count > 0)
            {
                int secStart = body.Length;
                var fitted = new List<ReplicaGlobalModEntry>(valid.Count);
                using var temp = new BinaryPackWriter(256);
                int overhead = start + 4 + secStart + 5;
                foreach (var entry in valid)
                {
                    int entryStart = temp.Length;
                    temp.WriteString(entry.Schema);
                    temp.WriteString(entry.JsonPayload);
                    if (overhead + temp.Length <= limit)
                        fitted.Add(entry);
                    else
                        temp.Rewind(entryStart);
                }
                if (fitted.Count > 0)
                {
                    body.WriteVarUInt32((uint)fitted.Count);
                    var written = new List<string>(fitted.Count);
                    foreach (var entry in fitted)
                    {
                        body.WriteString(entry.Schema);
                        body.WriteString(entry.JsonPayload);
                        written.Add(entry.Schema);
                    }
                    WrittenGlobalSchemas = written;
                    flags |= ReplicaExtrasFlags.HasGlobalModStates;
                }
            }
        }

        if (ItemVisuals is { Rows.Count: > 0 })
        {
            TryAppend(ReplicaExtrasFlags.HasItemVisuals, bw =>
                ReplicaItemVisuals.Write(bw, ItemVisuals, ReplicaItemVisuals.MaxDeltaRows,
                    Math.Min(ReplicaItemVisuals.MaxDeltaBytes, Math.Max(0, limit - start - 4 - body.Length))));
        }

        if (flags == ReplicaExtrasFlags.None || start + 4 + body.Length > limit)
            return;

        w.WriteByte(Marker0);
        w.WriteByte(Marker1);
        w.WriteUInt16((ushort)flags);
        var span = body.WrittenSpan;
        for (int i = 0; i < span.Length; i++) w.WriteByte(span[i]);
    }

    // Read optional colony sections in wire order.
    internal static ReplicaColonyExtras? ReadTail(ref BinaryPackReader r)
    {
        if (r.Remaining < 4) return null;
        var probe = r;
        if (probe.ReadByte() != Marker0 || probe.ReadByte() != Marker1) return null;
        var flags = (ReplicaExtrasFlags)probe.ReadUInt16();
        var extras = new ReplicaColonyExtras();

        if ((flags & ReplicaExtrasFlags.HasIdeo) != 0)
        {
            byte[] xml = probe.ReadBytes();
            Validate(xml.Length is > 0 and <= MaxIdeoBytes, "Invalid ideo payload size.");
            int hash = probe.ReadInt32();
            int loadId = probe.ReadVarInt32();
            extras.Ideo = new ReplicaIdeoData(xml, hash, loadId);
        }

        if ((flags & ReplicaExtrasFlags.HasHistory) != 0)
        {
            var hist = new ReplicaHistoryData
            {
                WealthTotal = probe.ReadSingle(),
                WealthItems = probe.ReadSingle(),
                WealthBuildings = probe.ReadSingle(),
                WealthPawns = probe.ReadSingle(),
                WealthFloorsOnly = probe.ReadSingle()
            };
            int cCount = probe.ReadListCount();
            Validate(cCount <= MaxCurves, "Too many history curves.");
            for (int i = 0; i < cCount; i++)
            {
                string def = probe.ReadString();
                int sCount = probe.ReadListCount();
                Validate(sCount <= MaxSamplesPerCurve, "Too many history samples.");
                float[] samples = new float[sCount];
                for (int j = 0; j < sCount; j++) samples[j] = probe.ReadSingle();
                hist.Curves.Add(new ReplicaHistoryCurve(def, samples));
            }
            extras.History = hist;
        }

        if ((flags & ReplicaExtrasFlags.HasMechanitor) != 0)
        {
            var mechData = new ReplicaMechanitorData();
            int mCount = probe.ReadListCount();
            Validate(mCount <= MaxMechanitors, "Too many mechanitors.");
            for (int i = 0; i < mCount; i++)
            {
                int pawnId = probe.ReadVarInt32();
                int totalBw = probe.ReadVarInt32();
                int usedBw = probe.ReadVarInt32();
                int gCount = probe.ReadListCount();
                Validate(gCount <= 16, "Too many control groups.");
                var groups = new List<ReplicaControlGroupData>(gCount);
                for (int g = 0; g < gCount; g++)
                {
                    int idx = probe.ReadVarInt32();
                    string mode = probe.ReadString();
                    float rMin = probe.ReadSingle();
                    float rMax = probe.ReadSingle();
                    int idCount = probe.ReadListCount();
                    Validate(idCount <= MaxMechs, "Too many mechs in group.");
                    var ids = new List<int>(idCount);
                    for (int k = 0; k < idCount; k++) ids.Add(probe.ReadVarInt32());
                    groups.Add(new ReplicaControlGroupData(idx, mode, rMin, rMax, ids));
                }
                mechData.Mechanitors.Add(new ReplicaMechanitorRow(pawnId, totalBw, usedBw, groups));
            }
            int rCount = probe.ReadListCount();
            Validate(rCount <= MaxMechs, "Too many colony mechs.");
            for (int i = 0; i < rCount; i++)
                mechData.Mechs.Add(new ReplicaMechState(
                    probe.ReadVarInt32(), probe.ReadVarInt32(), probe.ReadSingle(), probe.ReadBool()));
            extras.Mechanitor = mechData;
        }

        if ((flags & ReplicaExtrasFlags.HasSemiRandomResearch) != 0)
        {
            var sr = new ReplicaSemiRandomData
            {
                Active = probe.ReadBool(),
                Rerolled = probe.ReadBool()
            };
            int oCount = probe.ReadListCount();
            Validate(oCount <= MaxResearchEntries, "Too many semi-random offers.");
            for (int i = 0; i < oCount; i++) sr.Offers.Add(probe.ReadString());
            int sCount = probe.ReadListCount();
            Validate(sCount <= MaxResearchEntries, "Too many snoozed projects.");
            for (int i = 0; i < sCount; i++) sr.Snoozed.Add(probe.ReadString());
            extras.SemiRandomResearch = sr;
        }

        if ((flags & ReplicaExtrasFlags.HasFactionRelations) != 0)
        {
            int fCount = probe.ReadListCount();
            Validate(fCount <= MaxFactions, "Too many faction relations.");
            var list = new List<ReplicaFactionRelation>(fCount);
            for (int i = 0; i < fCount; i++)
                list.Add(new ReplicaFactionRelation(
                    probe.ReadVarInt32(), probe.ReadString(), probe.ReadString(),
                    probe.ReadVarInt32(), probe.ReadByte(), probe.ReadString(), probe.ReadInt32()));
            extras.Factions = list;
        }

        if ((flags & ReplicaExtrasFlags.HasGeneData) != 0)
        {
            int gCount = probe.ReadListCount();
            Validate(gCount <= MaxGeneEntries, "Too many gene entries.");
            var list = new List<ReplicaGeneEntry>(gCount);
            for (int i = 0; i < gCount; i++)
            {
                var entry = new ReplicaGeneEntry
                {
                    ThingId = probe.ReadVarInt32(),
                    Kind = (ReplicaGeneOwnerKind)probe.ReadByte(),
                    XenotypeDef = probe.ReadString(),
                    CustomXenotypeName = probe.ReadString()
                };
                int eCount = probe.ReadListCount();
                Validate(eCount <= MaxGenesPerEntry, "Too many endogenes.");
                for (int j = 0; j < eCount; j++) entry.Endogenes.Add(probe.ReadString());
                int xCount = probe.ReadListCount();
                Validate(xCount <= MaxGenesPerEntry, "Too many xenogenes.");
                for (int j = 0; j < xCount; j++) entry.Xenogenes.Add(probe.ReadString());
                int pCount = probe.ReadListCount();
                Validate(pCount <= MaxPacksPerBank, "Too many gene bank packs.");
                for (int p = 0; p < pCount; p++)
                {
                    int pgCount = probe.ReadListCount();
                    Validate(pgCount <= MaxGenesPerEntry, "Too many pack genes.");
                    var pack = new List<string>(pgCount);
                    for (int j = 0; j < pgCount; j++) pack.Add(probe.ReadString());
                    entry.ContainedPacks.Add(pack);
                }
                list.Add(entry);
            }
            extras.Genes = list;
        }

        if ((flags & ReplicaExtrasFlags.HasGlobalModStates) != 0)
        {
            int gCount = probe.ReadListCount();
            Validate(gCount <= MaxGlobalModEntries, "Too many global mod states.");
            var list = new List<ReplicaGlobalModEntry>(gCount);
            for (int i = 0; i < gCount; i++)
            {
                string schema = probe.ReadString();
                string json = probe.ReadString();
                Validate(schema is { Length: > 0 and <= 128 } && json is { Length: > 0 and <= MaxGlobalModBytes },
                    "Invalid global mod state entry.");
                list.Add(new ReplicaGlobalModEntry(schema, json));
            }
            extras.GlobalModStates = list;
        }

        if ((flags & ReplicaExtrasFlags.HasItemVisuals) != 0)
        {
            extras.ItemVisuals = ReplicaItemVisuals.Read(ref probe, ReplicaItemVisuals.MaxDeltaRows, ReplicaItemVisuals.MaxDeltaBytes);
        }

        r = probe;
        return extras.IsEmpty ? null : extras;
    }
}
