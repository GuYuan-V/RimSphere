namespace RimSphere.Protocol;

/// <summary>Display data only. No serialized objects, inventory ownership or job references.</summary>
public sealed class ReplicaCargo
{
    public const int UnsetDeathTick = int.MinValue;
    public enum Kind : byte { Packed, Unfinished, Corpse, Container }
    public sealed record CorpseLook(int PawnId, bool Colonist, string KindDef, string Name, byte Gender,
        int DisplayOrder, string BodyTypeDef, string HeadTypeDef, string HairDef, uint HairColorRgba,
        uint SkinColorRgba, byte RotStage, byte LifeStage, bool HasHead, byte Facing, float Angle);
    public sealed record CorpseStory(string ChildhoodDef = "", string AdulthoodDef = "", string CustomTitle = "",
        string[]? Designations = null)
    {
        public bool Equals(CorpseStory? other) => other != null && ChildhoodDef == other.ChildhoodDef &&
            AdulthoodDef == other.AdulthoodDef && CustomTitle == other.CustomTitle &&
            ((Designations == null || Designations.Length == 0)
                ? (other.Designations == null || other.Designations.Length == 0)
                : (other.Designations != null && Designations.SequenceEqual(other.Designations, StringComparer.Ordinal)));
        public override int GetHashCode()
        {
            var h = new HashCode();
            h.Add(ChildhoodDef);
            h.Add(AdulthoodDef);
            h.Add(CustomTitle);
            if (Designations != null)
                foreach (var d in Designations) h.Add(d, StringComparer.Ordinal);
            return h.ToHashCode();
        }
    }
    public sealed record Row(int Id, Kind Type, ushort X, ushort Z, string DefName, string IconDef,
        string Label, string Detail, bool Forbidden, int Count, int HitPoints, int MaxHitPoints,
        CorpseLook? Corpse = null, uint DrawColorRgba = 0, NativeInfo? Native = null, CorpseStory? Story = null);

    // Only the host's actual inspect text (in Row.Detail), material and detached
    // condition/equipment lists. Never deserialize a live Thing or a mod type.
    public sealed record NativeInfo(string StuffDef = "", byte Quality = 255, int DeathTick = UnsetDeathTick,
        float RotProgress = -1f, long AgeTicks = -1, ReplicaPawnDetails? Body = null)
    {
        public bool Equals(NativeInfo? other) => other != null && StuffDef == other.StuffDef &&
            Quality == other.Quality && DeathTick == other.DeathTick && RotProgress == other.RotProgress &&
            AgeTicks == other.AgeTicks && (ReferenceEquals(Body, other.Body) ||
            (Body != null && other.Body != null && Body.PawnId == other.Body.PawnId &&
            Body.Held.SequenceEqual(other.Body.Held) && Body.Conditions.SequenceEqual(other.Body.Conditions)));
        public override int GetHashCode() => HashCode.Combine(StuffDef, Quality, DeathTick, RotProgress, AgeTicks, Body?.PawnId);
    }
    public const int MaxRows = 512;
    public const int MaxBytes = 32 * 1024;
    public long Revision { get; init; }
    public int First { get; init; } = 1;
    public int Last { get; private set; } = int.MaxValue;
    public int Next => Last == int.MaxValue ? 1 : Last + 1;
    public List<Row> Rows { get; } = new();

    private static void WriteRow(BinaryPackWriter w, Row row)
    {
        w.WriteVarInt32(row.Id);
        w.WriteByte((byte)row.Type);
        w.WriteUInt16(row.X);
        w.WriteUInt16(row.Z);
        w.WriteString(row.DefName);
        w.WriteString(row.IconDef);
        w.WriteString(row.Label);
        w.WriteString(row.Detail);
        w.WriteBool(row.Forbidden);
        w.WriteVarInt32(row.Count);
        w.WriteVarInt32(row.HitPoints);
        w.WriteVarInt32(row.MaxHitPoints);
    }

    private static void Validate(Row row, int previous)
    {
        if (row.Id <= previous || row.Type > Kind.Container || row.DefName.Length is 0 or > 256 ||
            row.IconDef.Length > 256 || row.Label.Length > 180 || row.Detail.Length > 2048 || row.Count <= 0)
            throw new InvalidDataException("Invalid special item.");
        if (row.Corpse is { } c && (row.Type != Kind.Corpse || c.PawnId < 1 ||
            c.KindDef.Length > 256 || c.Name.Length > 180 || c.BodyTypeDef.Length > 256 ||
            c.HeadTypeDef.Length > 256 || c.HairDef.Length > 256 || c.Gender > 2 ||
            c.RotStage > 2 || c.Facing > 3 || !float.IsFinite(c.Angle) || Math.Abs(c.Angle) > 360f))
            throw new InvalidDataException("Invalid corpse appearance.");
        if (row.Native is { } n && (row.Type is not (Kind.Packed or Kind.Corpse) ||
            n.StuffDef.Length > 256 || (n.Quality > 6 && n.Quality != 255) ||
            !float.IsFinite(n.RotProgress) || n.RotProgress < -1 || n.AgeTicks is < -1 or > 6000000000000 ||
            n.Body != null && (row.Corpse?.PawnId != n.Body.PawnId || n.Body.Operations.Count > 0 ||
                n.Body.CombatWeapon != null || n.Body.Held.Count > 128 || n.Body.Conditions.Count > 256)))
            throw new InvalidDataException("Invalid inspected cargo.");
        if (row.Story is { } s && (row.Type != Kind.Corpse ||
            s.ChildhoodDef.Length > 256 || s.AdulthoodDef.Length > 256 || s.CustomTitle.Length > 180 ||
            (s.Designations != null && (s.Designations.Length > 16 || s.Designations.Any(d => d is not { Length: > 0 and <= 128 })))))
            throw new InvalidDataException("Invalid corpse story.");
    }

    // Keep the v6 cargo rows intact. At the end of colony status, before the optional
    // walk hints, old readers ignore unknown tail markers. Never send texture paths.
    private const byte VisualMarker = 0x74;
    private static void WriteVisual(BinaryPackWriter w, Row row)
    {
        w.WriteVarInt32(row.Id);
        w.WriteInt32(unchecked((int)row.DrawColorRgba));
        w.WriteBool(row.Corpse != null);
        if (row.Corpse is not { } c) return;
        w.WriteVarInt32(c.PawnId);
        w.WriteBool(c.Colonist);
        w.WriteString(c.KindDef);
        w.WriteString(c.Name);
        w.WriteByte(c.Gender);
        w.WriteVarInt32(c.DisplayOrder);
        w.WriteString(c.BodyTypeDef);
        w.WriteString(c.HeadTypeDef);
        w.WriteString(c.HairDef);
        w.WriteInt32(unchecked((int)c.HairColorRgba));
        w.WriteInt32(unchecked((int)c.SkinColorRgba));
        w.WriteByte(c.RotStage);
        w.WriteByte(c.LifeStage);
        w.WriteBool(c.HasHead);
        w.WriteByte(c.Facing);
        w.WriteSingle(c.Angle);
    }

    private const byte InspectMarker = 0x77;
    private static void WriteInspection(BinaryPackWriter w, int id, NativeInfo info)
    {
        w.WriteVarInt32(id);
        w.WriteString(info.StuffDef);
        w.WriteByte(info.Quality);
        w.WriteVarInt32(info.DeathTick);
        w.WriteSingle(info.RotProgress);
        w.WriteVarInt64(info.AgeTicks);
        ReplicaPawns.Write(w, info.Body == null ? null : new ReplicaPawns { Rows = { info.Body } });
    }

    private const byte StoryMarker = 0x78;
    private static void WriteStory(BinaryPackWriter w, int id, CorpseStory story)
    {
        w.WriteVarInt32(id);
        w.WriteString(story.ChildhoodDef);
        w.WriteString(story.AdulthoodDef);
        w.WriteString(story.CustomTitle);
        var des = story.Designations;
        int len = des?.Length ?? 0;
        w.WriteVarUInt32((uint)len);
        for (int i = 0; i < len; i++) w.WriteString(des![i]);
    }

    internal bool TryWriteVisuals(BinaryPackWriter w, int limit)
    {
        int count = Rows.Count(x => x.Corpse != null || x.DrawColorRgba != 0);
        int start = w.Length;
        if (count > 0)
        {
            w.WriteByte(VisualMarker);
            w.WriteVarUInt32((uint)count);
            foreach (var row in Rows)
                if (row.Corpse != null || row.DrawColorRgba != 0) WriteVisual(w, row);
        }
        int inspections = Rows.Count(x => x.Native != null);
        if (inspections > 0)
        {
            w.WriteByte(InspectMarker);
            w.WriteVarUInt32((uint)inspections);
            foreach (var row in Rows)
                if (row.Native != null) WriteInspection(w, row.Id, row.Native);
        }
        int stories = Rows.Count(x => x.Story != null);
        if (stories > 0)
        {
            w.WriteByte(StoryMarker);
            w.WriteVarUInt32((uint)stories);
            foreach (var row in Rows)
                if (row.Story != null) WriteStory(w, row.Id, row.Story);
        }
        if (w.Length <= limit && w.Length - start <= MaxBytes) return true;
        w.Rewind(start);
        return false;
    }

    internal void ReadVisuals(ref BinaryPackReader r)
    {
        ReadAppearance(ref r);
        var probe = r;
        if (probe.Remaining > 0 && probe.ReadByte() == InspectMarker)
        {
            int count = probe.ReadListCount(), index = 0;
            if (count > Rows.Count) throw new InvalidDataException("Too many cargo inspections.");
            for (int i = 0; i < count; i++)
            {
                int id = probe.ReadVarInt32();
                while (index < Rows.Count && Rows[index].Id < id) index++;
                if (index == Rows.Count || Rows[index].Id != id)
                    throw new InvalidDataException("Unknown cargo inspection.");
                var info = new NativeInfo(probe.ReadString(), probe.ReadByte(), probe.ReadVarInt32(),
                    probe.ReadSingle(), probe.ReadVarInt64());
                var bodyHeader = probe;
                if (bodyHeader.ReadBool() && bodyHeader.ReadListCount() != 1)
                    throw new InvalidDataException("Invalid corpse count.");
                var details = ReplicaPawns.Read(ref probe);
                if (details != null)
                {
                    if (details.Rows.Count != 1 || details.Suppression != null)
                        throw new InvalidDataException("Invalid corpse contents.");
                    info = info with { Body = details.Rows[0] };
                }
                var row = Rows[index] with { Native = info };
                Validate(row, 0);
                if (r.Remaining - probe.Remaining > MaxBytes)
                    throw new InvalidDataException("Oversized cargo inspections.");
                Rows[index++] = row;
            }
            r = probe;
        }
        ReadStories(ref r);
    }

    private void ReadStories(ref BinaryPackReader r)
    {
        var probe = r;
        if (probe.Remaining == 0 || probe.ReadByte() != StoryMarker) return;
        int count = probe.ReadListCount(), index = 0;
        if (count > Rows.Count) throw new InvalidDataException("Too many corpse stories.");
        for (int i = 0; i < count; i++)
        {
            int id = probe.ReadVarInt32();
            while (index < Rows.Count && Rows[index].Id < id) index++;
            if (index == Rows.Count || Rows[index].Id != id)
                throw new InvalidDataException("Unknown corpse story.");
            string childhood = probe.ReadString();
            string adulthood = probe.ReadString();
            string title = probe.ReadString();
            int desCount = probe.ReadListCount();
            if (desCount > 16) throw new InvalidDataException("Too many corpse designations.");
            string[]? des = desCount == 0 ? null : new string[desCount];
            for (int j = 0; j < desCount; j++) des![j] = probe.ReadString();
            var row = Rows[index] with { Story = new CorpseStory(childhood, adulthood, title, des) };
            Validate(row, 0);
            if (r.Remaining - probe.Remaining > MaxBytes)
                throw new InvalidDataException("Oversized corpse stories.");
            Rows[index++] = row;
        }
        r = probe;
    }

    private void ReadAppearance(ref BinaryPackReader r)
    {
        var probe = r;
        if (probe.Remaining == 0 || probe.ReadByte() != VisualMarker) return;
        int count = probe.ReadListCount(), index = 0;
        if (count > Rows.Count) throw new InvalidDataException("Too many cargo appearances.");
        for (int i = 0; i < count; i++)
        {
            int id = probe.ReadVarInt32();
            while (index < Rows.Count && Rows[index].Id < id) index++;
            if (index == Rows.Count || Rows[index].Id != id)
                throw new InvalidDataException("Unknown cargo appearance.");
            uint color = unchecked((uint)probe.ReadInt32());
            CorpseLook? corpse = null;
            if (probe.ReadBool())
                corpse = new CorpseLook(probe.ReadVarInt32(), probe.ReadBool(), probe.ReadString(),
                    probe.ReadString(), probe.ReadByte(), probe.ReadVarInt32(), probe.ReadString(),
                    probe.ReadString(), probe.ReadString(), unchecked((uint)probe.ReadInt32()),
                    unchecked((uint)probe.ReadInt32()), probe.ReadByte(), probe.ReadByte(),
                    probe.ReadBool(), probe.ReadByte(), probe.ReadSingle());
            var row = Rows[index] with { Corpse = corpse, DrawColorRgba = color };
            Validate(row, 0);
            if (r.Remaining - probe.Remaining > MaxBytes)
                throw new InvalidDataException("Oversized cargo appearances.");
            Rows[index++] = row;
        }
        r = probe;
    }

    public static ReplicaCargo Page(long revision, int first, IEnumerable<Row> sorted) =>
        Page(revision, first, sorted, MaxBytes);

    public static ReplicaCargo Page(long revision, int first, IEnumerable<Row> sorted, int targetBytes)
    {
        if (targetBytes is < 1 or > MaxBytes) throw new ArgumentOutOfRangeException(nameof(targetBytes));
        if (first <= 0 || revision <= 0) throw new InvalidDataException("Invalid special item interval.");
        var result = new ReplicaCargo { Revision = revision, First = first };
        int previous = first - 1;
        using var w = new BinaryPackWriter();
        foreach (var row in sorted)
        {
            Validate(row, previous);
            var item = row;
            int before = w.Length;
            WriteRow(w, row);
            if (row.Corpse != null || row.DrawColorRgba != 0) WriteVisual(w, row);
            if (row.Native != null)
            {
                int infoStart = w.Length;
                WriteInspection(w, row.Id, row.Native);
                // An exceptionally large modded inventory must not trap the
                // paging cursor on this one body forever.
                if (w.Length - before > MaxBytes && row.Native.Body != null)
                {
                    w.Rewind(infoStart);
                    item = row with { Native = row.Native with { Body = null } };
                    WriteInspection(w, row.Id, item.Native);
                }
            }
            if (row.Story != null) WriteStory(w, row.Id, row.Story);
            // Never split an inspection record, lose a removal in a gap, or
            // leave the cursor stuck on an unusually large modded corpse.
            if (w.Length > MaxBytes || (w.Length > targetBytes && result.Rows.Count > 0) || result.Rows.Count >= MaxRows)
            {
                result.Last = row.Id - 1;
                break;
            }
            result.Rows.Add(item);
            previous = row.Id;
        }
        return result;
    }

    public static void Write(BinaryPackWriter w, ReplicaCargo? value)
    {
        w.WriteBool(value != null);
        if (value == null) return;
        if (value.Revision < 1 || value.First < 1 || value.Last < value.First || value.Rows.Count > MaxRows)
            throw new InvalidDataException("Invalid special item page.");
        w.WriteVarInt64(value.Revision);
        w.WriteVarInt32(value.First);
        w.WriteVarInt32(value.Last);
        w.WriteVarUInt32((uint)value.Rows.Count);
        int start = w.Length, previous = value.First - 1;
        foreach (var row in value.Rows)
        {
            Validate(row, previous);
            WriteRow(w, row);
            previous = row.Id;
            if (previous > value.Last || w.Length - start > MaxBytes) throw new InvalidDataException("Special item page too large.");
        }
    }

    public static ReplicaCargo? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var result = new ReplicaCargo { Revision = r.ReadVarInt64(), First = r.ReadVarInt32(), Last = r.ReadVarInt32() };
        int count = r.ReadListCount();
        if (result.Revision < 1 || result.First < 1 || result.Last < result.First || count > MaxRows)
            throw new InvalidDataException("Invalid special item page.");
        int remaining = r.Remaining, previous = result.First - 1;
        for (int i = 0; i < count; i++)
        {
            var row = new Row(r.ReadVarInt32(), (Kind)r.ReadByte(), r.ReadUInt16(), r.ReadUInt16(),
                r.ReadString(), r.ReadString(), r.ReadString(), r.ReadString(), r.ReadBool(),
                r.ReadVarInt32(), r.ReadVarInt32(), r.ReadVarInt32());
            Validate(row, previous);
            if (row.Id > result.Last || remaining - r.Remaining > MaxBytes) throw new InvalidDataException("Special item page too large.");
            previous = row.Id;
            result.Rows.Add(row);
        }
        return result;
    }
}
