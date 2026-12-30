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

    public static ulong ComputePawnSignature(ReplicaPawnDetails row) => ComputePawnSignature(row, false);

    public static ulong ComputePawnSignature(ReplicaPawnDetails row, bool combatOnly)
    {
        ulong hash = ComputeHealthSignature(row.Downed, row.Care, row.Conditions);
        // A prisoner's surgery queue changes independently of wounds and gear.
        // Hash in order, including the transition back to an empty queue.
        HashInt(ref hash, row.Operations.Count);
        foreach (var op in row.Operations)
        {
            HashInt(ref hash, op.Id);
            HashString(ref hash, op.Recipe);
            HashInt(ref hash, op.PartIndex);
            HashByte(ref hash, op.Suspended ? (byte)1 : (byte)0);
        }
        foreach (var item in row.Held)
        {
            HashInt(ref hash, item.Id);
            HashByte(ref hash, (byte)item.Slot);
            HashString(ref hash, item.DefName);
            HashString(ref hash, item.Stuff);
            HashInt(ref hash, item.Count);
            HashInt(ref hash, item.HitPoints);
            HashByte(ref hash, item.Quality);
            HashByte(ref hash, item.Locked ? (byte)1 : (byte)0);
        }
        foreach (var h in row.Conditions)
        {
            HashInt(ref hash, BitConverter.SingleToInt32Bits(h.TendQuality));
            if (!combatOnly) HashInt(ref hash, (int)MathF.Round(h.Severity * 1000f));
        }
        if (row.CombatWeapon is { } weapon)
        {
            HashInt(ref hash, weapon.WeaponId);
            HashInt(ref hash, weapon.Magazine);
            HashString(ref hash, weapon.DefName);
            HashString(ref hash, weapon.LoadedAmmo);
            HashString(ref hash, weapon.SelectedAmmo);
            HashString(ref hash, weapon.FireMode);
            HashString(ref hash, weapon.AimMode);
            HashString(ref hash, weapon.TargetMode);
        }
        if (!combatOnly)
            foreach (byte b in row.Profile) HashByte(ref hash, b);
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
