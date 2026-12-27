namespace RimSphere.Protocol;

public static class ReplicaSnapshotPolicy
{
    public static bool IsDecorativeWildGroundcover(
        bool isPlant,
        bool isSown,
        bool isTree,
        bool harvestable,
        bool hasHarvestThing,
        bool warnIfMarkedForCut,
        bool standable,
        int pathCost,
        float fillPercent,
        bool blocksWindOrLight,
        bool hasSpecialComp,
        bool hasDesignation,
        bool isBurning) =>
        isPlant
        && !isSown
        && !isTree
        && !harvestable
        && !hasHarvestThing
        && !warnIfMarkedForCut
        && standable
        && pathCost <= 0
        && fillPercent < 0.25f
        && !blocksWindOrLight
        && !hasSpecialComp
        && !hasDesignation
        && !isBurning;

    public static void SortThingsForCompression(List<CompactThingRecord> things)
    {
        if (things.Count <= 1) return;
        things.Sort(static (a, b) =>
        {
            int cmp = a.DefIdx.CompareTo(b.DefIdx);
            if (cmp != 0) return cmp;
            cmp = a.CellZ.CompareTo(b.CellZ);
            if (cmp != 0) return cmp;
            cmp = a.CellX.CompareTo(b.CellX);
            return cmp != 0 ? cmp : a.ThingId.CompareTo(b.ThingId);
        });
    }

    public static ulong ComputeHealthSignature(bool downed, byte care, IReadOnlyList<ReplicaCondition> conditions)
    {
        ulong hash = 14695981039346656037UL;
        HashByte(ref hash, downed ? (byte)1 : (byte)0);
        HashByte(ref hash, care);
        HashInt(ref hash, conditions.Count);
        for (int i = 0; i < conditions.Count; i++)
        {
            ReplicaCondition c = conditions[i];
            HashInt(ref hash, c.Id);
            HashString(ref hash, c.DefName);
            HashInt(ref hash, c.PartIndex);
            int sevBucket = float.IsFinite(c.Severity) ? (int)MathF.Round(c.Severity * 20f) : 0;
            HashInt(ref hash, sevBucket);
            HashByte(ref hash, c.TendTicks > 0 ? (byte)1 : (byte)0);
            HashByte(ref hash, c.Permanent ? (byte)1 : (byte)0);
            HashByte(ref hash, c.Visible ? (byte)1 : (byte)0);
            HashString(ref hash, c.Source);
        }
        return hash;
    }

    private static void HashByte(ref ulong hash, byte b)
    {
        hash ^= b;
        hash *= 1099511628211UL;
    }

    private static void HashInt(ref ulong hash, int value)
    {
        unchecked
        {
            HashByte(ref hash, (byte)value);
            HashByte(ref hash, (byte)(value >> 8));
            HashByte(ref hash, (byte)(value >> 16));
            HashByte(ref hash, (byte)(value >> 24));
        }
    }

    private static void HashString(ref ulong hash, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            HashInt(ref hash, 0);
            return;
        }
        HashInt(ref hash, value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            HashByte(ref hash, (byte)ch);
            HashByte(ref hash, (byte)(ch >> 8));
        }
    }

    public sealed class NonPlayerHealthFilter
    {
        private readonly Dictionary<int, ulong> _sent = new();
        private int _pulse;

        public bool AdvancePulse() => (_pulse++ % 5) == 0;

        public bool IsTracked(int pawnId) => _sent.ContainsKey(pawnId);

        public bool ShouldEmit(int pawnId, bool hasHealthOrDownedOrPrisoner, ulong signature, bool refreshPulse)
        {
            if (!hasHealthOrDownedOrPrisoner)
                return _sent.Remove(pawnId);
            if (_sent.TryGetValue(pawnId, out ulong prev) && prev == signature && !refreshPulse)
                return false;
            _sent[pawnId] = signature;
            return true;
        }

        public void PruneMissing(HashSet<int> aliveIds)
        {
            if (_sent.Count == 0) return;
            List<int>? stale = null;
            foreach (int id in _sent.Keys)
            {
                if (!aliveIds.Contains(id))
                    (stale ??= new List<int>()).Add(id);
            }
            if (stale == null) return;
            for (int i = 0; i < stale.Count; i++)
                _sent.Remove(stale[i]);
        }
    }
}
