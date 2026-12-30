namespace RimSphere.Protocol;

[Flags]
public enum ReplicaQuestFlags : byte
{
    None = 0,
    Dismissed = 1,
    Charity = 2,
    RequiresAccepter = 4,
    InitiallyAccepted = 8,
    CanAccept = 16,
    HasWorldTile = 32
}

public sealed class ReplicaQuestChoice
{
    public int Index { get; set; }
    public bool RequiresAccepter { get; set; }
    public float TotalMarketValue { get; set; }
    public List<string> RewardLines { get; } = [];
    public List<string> RewardDefs { get; } = [];
}

public sealed class ReplicaQuestEntry
{
    public int Id { get; set; }
    public int ParentId { get; set; } = -1;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public byte State { get; set; } // Matches RimWorld.QuestState (0..5)
    public ReplicaQuestFlags Flags { get; set; }
    public int ChallengeRating { get; set; } = 1;
    public int AppearanceTick { get; set; } = -1;
    public int AcceptanceTick { get; set; } = -1;
    public int AcceptanceExpireTick { get; set; } = -1;
    public int CleanupTick { get; set; } = -1;
    public string AccepterName { get; set; } = string.Empty;
    public string UnmetReason { get; set; } = string.Empty;
    public string ActiveExpiryInfo { get; set; } = string.Empty;
    public int JumpCellX { get; set; } = -1;
    public int JumpCellZ { get; set; } = -1;
    public int JumpWorldTileId { get; set; } = -1;
    public List<ReplicaQuestChoice> Choices { get; } = [];
}

/// <summary>
/// Optional read/manage quest list tail section guarded by magic bytes (0x7C 0xE6),
/// orthogonal to Forecast (0x76), Environment (0x7B 0xE5), and WalkRoute (0x71).
/// </summary>
public sealed class ReplicaQuests
{
    public const int MaxQuests = 64;
    public const int MaxChoicesPerQuest = 4;
    public const int MaxRewardLinesPerChoice = 12;
    public const int MaxNameLength = 256;
    public const int MaxDescriptionLength = 3000;
    public const int MaxShortTextLength = 512;

    private const byte Marker0 = 0x7C;
    private const byte Marker1 = 0xE6;

    public List<ReplicaQuestEntry> Quests { get; } = [];

    private static void Validate(bool ok, string msg)
    {
        if (!ok) throw new InvalidDataException(msg);
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    internal void WriteTail(BinaryPackWriter w, int limit)
    {
        int start = w.Length;
        w.WriteByte(Marker0);
        w.WriteByte(Marker1);

        int qCount = Math.Min(Quests.Count, MaxQuests);
        w.WriteVarUInt32((uint)qCount);
        for (int i = 0; i < qCount; i++)
        {
            var q = Quests[i];
            w.WriteVarInt32(q.Id);
            w.WriteVarInt32(q.ParentId);
            w.WriteString(Clip(q.Name, MaxNameLength));
            w.WriteString(Clip(q.Description, MaxDescriptionLength));
            w.WriteByte(q.State);
            var flags = q.Flags & ~ReplicaQuestFlags.HasWorldTile;
            if (q.JumpWorldTileId >= 0) flags |= ReplicaQuestFlags.HasWorldTile;
            w.WriteByte((byte)flags);
            w.WriteVarInt32(Math.Clamp(q.ChallengeRating, 0, 10));
            w.WriteVarInt32(q.AppearanceTick);
            w.WriteVarInt32(q.AcceptanceTick);
            w.WriteVarInt32(q.AcceptanceExpireTick);
            w.WriteVarInt32(q.CleanupTick);
            w.WriteString(Clip(q.AccepterName, MaxNameLength));
            w.WriteString(Clip(q.UnmetReason, MaxShortTextLength));
            w.WriteString(Clip(q.ActiveExpiryInfo, MaxShortTextLength));
            w.WriteVarInt32(q.JumpCellX);
            w.WriteVarInt32(q.JumpCellZ);
            if ((flags & ReplicaQuestFlags.HasWorldTile) != 0)
                w.WriteVarInt32(q.JumpWorldTileId);

            int cCount = Math.Min(q.Choices.Count, MaxChoicesPerQuest);
            w.WriteVarUInt32((uint)cCount);
            for (int c = 0; c < cCount; c++)
            {
                var ch = q.Choices[c];
                w.WriteVarInt32(ch.Index);
                w.WriteBool(ch.RequiresAccepter);
                w.WriteSingle(float.IsFinite(ch.TotalMarketValue) ? ch.TotalMarketValue : 0f);
                int rCount = Math.Min(ch.RewardLines.Count, MaxRewardLinesPerChoice);
                w.WriteVarUInt32((uint)rCount);
                for (int r = 0; r < rCount; r++)
                    w.WriteString(Clip(ch.RewardLines[r], MaxShortTextLength));
                int dCount = Math.Min(ch.RewardDefs.Count, MaxRewardLinesPerChoice);
                w.WriteVarUInt32((uint)dCount);
                for (int d = 0; d < dCount; d++)
                    w.WriteString(Clip(ch.RewardDefs[d], MaxNameLength));
            }
        }

        if (w.Length > limit)
            w.Rewind(start);
    }

    // Decode task entries and their interaction targets.
    internal static ReplicaQuests? ReadTail(ref BinaryPackReader r)
    {
        var probe = r;
        if (probe.Remaining < 3 || probe.ReadByte() != Marker0 || probe.ReadByte() != Marker1)
            return null;

        int qCount = (int)probe.ReadVarUInt32();
        Validate(qCount >= 0 && qCount <= MaxQuests, "Too many quests.");

        var result = new ReplicaQuests();
        for (int i = 0; i < qCount; i++)
        {
            var q = new ReplicaQuestEntry
            {
                Id = probe.ReadVarInt32(),
                ParentId = probe.ReadVarInt32(),
                Name = probe.ReadString(),
                Description = probe.ReadString(),
                State = probe.ReadByte(),
                Flags = (ReplicaQuestFlags)probe.ReadByte(),
                ChallengeRating = Math.Clamp(probe.ReadVarInt32(), 0, 10),
                AppearanceTick = probe.ReadVarInt32(),
                AcceptanceTick = probe.ReadVarInt32(),
                AcceptanceExpireTick = probe.ReadVarInt32(),
                CleanupTick = probe.ReadVarInt32(),
                AccepterName = probe.ReadString(),
                UnmetReason = probe.ReadString(),
                ActiveExpiryInfo = probe.ReadString(),
                JumpCellX = probe.ReadVarInt32(),
                JumpCellZ = probe.ReadVarInt32()
            };
            if ((q.Flags & ReplicaQuestFlags.HasWorldTile) != 0)
                q.JumpWorldTileId = probe.ReadVarInt32();
            Validate(q.Name.Length <= MaxNameLength && q.Description.Length <= MaxDescriptionLength, "Oversized quest text.");

            int cCount = (int)probe.ReadVarUInt32();
            Validate(cCount >= 0 && cCount <= MaxChoicesPerQuest, "Too many quest choices.");
            for (int c = 0; c < cCount; c++)
            {
                var ch = new ReplicaQuestChoice
                {
                    Index = probe.ReadVarInt32(),
                    RequiresAccepter = probe.ReadBool(),
                    TotalMarketValue = probe.ReadSingle()
                };
                int rCount = (int)probe.ReadVarUInt32();
                Validate(rCount >= 0 && rCount <= MaxRewardLinesPerChoice, "Too many quest reward lines.");
                for (int rl = 0; rl < rCount; rl++)
                {
                    string line = probe.ReadString();
                    Validate(line.Length <= MaxShortTextLength, "Oversized quest reward line.");
                    ch.RewardLines.Add(line);
                }
                int dCount = (int)probe.ReadVarUInt32();
                Validate(dCount >= 0 && dCount <= MaxRewardLinesPerChoice, "Too many quest reward defs.");
                for (int dl = 0; dl < dCount; dl++)
                {
                    string defName = probe.ReadString();
                    Validate(defName.Length <= MaxNameLength, "Oversized quest reward def.");
                    ch.RewardDefs.Add(defName);
                }
                q.Choices.Add(ch);
            }

            result.Quests.Add(q);
        }

        r = probe;
        return result;
    }
}
