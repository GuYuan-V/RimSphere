namespace RimSphere.Protocol;

// Rows are independent updates. Absence is never a despawn or a reset.
public sealed class ReplicaFields
{
    public readonly record struct Crop(int Id, float Growth, int Age, int Health, bool Sown);
    public readonly record struct Structure(int Id, int Health, byte State, float Target, string CropDef);
    public readonly record struct Room(int Cell, float Degrees);
    public readonly record struct Thought(string Label, float Offset, string Detail);
    public readonly record struct Link(int OtherId, int Opinion, string[] Relations);
    public sealed record Person(int Id, List<Thought> Thoughts, List<Link> Links);
    public readonly record struct Dirt(int Id, int Thickness);

    public List<Crop> Crops { get; } = [];
    public List<Structure> Buildings { get; } = [];
    public List<Room> Rooms { get; } = [];
    public List<Person> People { get; } = [];
    public List<Dirt> Filth { get; } = [];
    public const int MaxComponents = 1536;
    public const int MaxComponentValues = 12;
    public readonly record struct Component(int Id, int Holder, byte Slot, long Schema, int[] Values);
    public List<Component> Components { get; } = [];

    private static void Validate(bool condition)
    {
        if (!condition) throw new InvalidDataException("Invalid field update.");
    }

    private static int Count(ref BinaryPackReader r, int max)
    {
        int n = r.ReadListCount();
        Validate(n <= max);
        return n;
    }

    public static void Write(BinaryPackWriter w, ReplicaFields? data)
    {
        w.WriteBool(data != null);
        if (data == null) return;
        Validate(data.Crops.Count <= 8192 && data.Buildings.Count <= 4096 && data.Rooms.Count <= 2048 &&
                 data.People.Count <= 32 && data.Filth.Count <= 2048);
        w.WriteList(data.Crops, static (s,c) =>
        {
            s.WriteVarInt32(c.Id);
            s.WriteSingle(c.Growth);
            s.WriteVarInt32(c.Age);
            s.WriteVarInt32(c.Health);
            s.WriteBool(c.Sown);
        });
        w.WriteList(data.Buildings, static (s,b) =>
        {
            s.WriteVarInt32(b.Id);
            s.WriteVarInt32(b.Health);
            s.WriteByte(b.State);
            if ((b.State & 16) != 0) s.WriteSingle(b.Target);
            if ((b.State & 32) != 0) s.WriteString(b.CropDef);
        });
        w.WriteList(data.Rooms, static (s,b) => { s.WriteVarInt32(b.Cell); s.WriteSingle(b.Degrees); });
        w.WriteList(data.Filth, static (s,b) => { s.WriteVarInt32(b.Id); s.WriteVarInt32(b.Thickness); });
        Validate(data.Components.Count <= MaxComponents);
        w.WriteList(data.Components, static (s,b) =>
        {
            Validate(b.Id > 0 && b.Holder >= 0 && b.Holder != b.Id && b.Values.Length is > 0 and <= MaxComponentValues);
            s.WriteVarInt32(b.Id);
            s.WriteVarInt32(b.Holder);
            s.WriteByte(b.Slot);
            s.WriteVarInt64(b.Schema);
            s.WriteByte((byte)b.Values.Length);
            foreach (int bits in b.Values) s.WriteInt32(bits);
        });
        w.WriteList(data.People, static (s,p) =>
        {
            Validate(p.Thoughts.Count <= 64 && p.Links.Count <= 64);
            s.WriteVarInt32(p.Id);
            s.WriteList(p.Thoughts, static (t,m) =>
            {
                t.WriteString(m.Label);
                t.WriteSingle(m.Offset);
                t.WriteString(m.Detail);
            });
            s.WriteList(p.Links, static (t,l) =>
            {
                t.WriteVarInt32(l.OtherId);
                t.WriteVarInt32(l.Opinion);
                Validate(l.Relations.Length <= 12);
                t.WriteList(l.Relations, static (o,d) => o.WriteString(d));
            });
        });
    }

    // Decode building settings in the same order as the writer.
    public static ReplicaFields? Read(ref BinaryPackReader r)
    {
        if (!r.ReadBool()) return null;
        var data = new ReplicaFields();
        int n = Count(ref r, 8192);
        for (int i = 0; i < n; i++)
        {
            var c = new Crop(r.ReadVarInt32(), r.ReadSingle(), r.ReadVarInt32(), r.ReadVarInt32(), r.ReadBool());
            Validate(c.Id > 0 && c.Growth is >= 0f and <= 1f && c.Age >= 0);
            data.Crops.Add(c);
        }
        n = Count(ref r, 4096);
        for (int i = 0; i < n; i++)
        {
            int id = r.ReadVarInt32(), hp = r.ReadVarInt32();
            byte state = r.ReadByte();
            float degrees = (state & 16) != 0 ? r.ReadSingle() : 0f;
            string plant = (state & 32) != 0 ? r.ReadString() : "";
            Validate(id > 0 && float.IsFinite(degrees) && plant.Length <= 512);
            data.Buildings.Add(new(id, hp, state, degrees, plant));
        }
        n = Count(ref r, 2048);
        for (int i = 0; i < n; i++)
        {
            var room = new Room(r.ReadVarInt32(), r.ReadSingle());
            Validate(room.Cell >= 0 && float.IsFinite(room.Degrees));
            data.Rooms.Add(room);
        }
        n = Count(ref r, 2048);
        for (int i = 0; i < n; i++)
        {
            var f = new Dirt(r.ReadVarInt32(), r.ReadVarInt32());
            Validate(f.Id > 0 && f.Thickness > 0);
            data.Filth.Add(f);
        }
        n = Count(ref r, MaxComponents);
        for (int i = 0; i < n; i++)
        {
            int id = r.ReadVarInt32(), holder = r.ReadVarInt32();
            byte slot = r.ReadByte();
            long schema = r.ReadVarInt64();
            int fields = r.ReadByte();
            Validate(id > 0 && holder >= 0 && holder != id && fields is > 0 and <= MaxComponentValues);
            var values = new int[fields];
            for (int j = 0; j < fields; j++) values[j] = r.ReadInt32();
            data.Components.Add(new(id, holder, slot, schema, values));
        }
        n = Count(ref r, 32);
        for (int i = 0; i < n; i++)
        {
            var person = new Person(r.ReadVarInt32(), [], []);
            Validate(person.Id > 0);
            int thoughts = Count(ref r, 64);
            for (int j = 0; j < thoughts; j++)
            {
                var m = new Thought(r.ReadString(), r.ReadSingle(), r.ReadString());
                Validate(float.IsFinite(m.Offset) && m.Label.Length <= 256 && m.Detail.Length <= 512);
                person.Thoughts.Add(m);
            }
            int links = Count(ref r, 64);
            for (int j = 0; j < links; j++)
            {
                int other = r.ReadVarInt32(), opinion = r.ReadVarInt32();
                Validate(other > 0 && opinion is >= -100 and <= 100);
                var defs = new string[Count(ref r, 12)];
                for (int k = 0; k < defs.Length; k++) defs[k] = r.ReadString();
                person.Links.Add(new(other, opinion, defs));
            }
            data.People.Add(person);
        }
        return data;
    }
}
