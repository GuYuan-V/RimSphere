namespace RimSphere.Protocol;

/// <summary>
/// A growing plant never uses a stack count. A negative value in that slot carries
/// its exact growth and sowing state in both v6 spawn formats. Older clients ignore
/// counts below two. Positive counts from older hosts retain the game's defaults.
/// </summary>
public static class ReplicaPlantState
{
    private const int FullGrowthBits = 0x3f800000; // 1f

    public static int Pack(float growth, bool sown)
    {
        if (!float.IsFinite(growth)) return 1;
        // Positive IEEE floats sort like their bits. Encode backwards from 1f
        // so fully grown wild plants take a single byte in the signed varint.
        int bits = growth <= 0f ? 0 : BitConverter.SingleToInt32Bits(Math.Min(growth, 1f));
        return ~(((FullGrowthBits - bits) << 1) | (sown ? 1 : 0));
    }

    public static bool TryUnpack(int value, out float growth, out bool sown)
    {
        growth = 0f;
        sown = false;
        if (value >= 0 || (~value >> 1) > FullGrowthBits) return false;
        growth = BitConverter.Int32BitsToSingle(FullGrowthBits - (~value >> 1));
        sown = (value & 1) == 0;
        return true;
    }

    // Match RimWorld's sowing / maturity thresholds. HarvestableNow can also
    // switch a plant's graphic inside a size band, including for modded plants.
    public static int VisualStage(float growth, bool harvestable) =>
        (int)(Math.Clamp(growth, 0f, 1f) * 40) |
        (growth < 0.0001f ? 64 : 0) | (growth > 0.999f ? 128 : 0) | (harvestable ? 256 : 0);

    public static float QuantizeWildGrowth(float growth, float minHarvestGrowth = 0f, bool harvestableNow = false)
    {
        if (!float.IsFinite(growth)) return growth;
        if (growth >= 0.999f) return 1f;
        if (growth <= 0.0001f) return 0f;
        float q = MathF.Floor(growth * 64f) / 64f;
        if (q < 0.0001f) q = 1f / 64f;
        if (minHarvestGrowth > 0f)
        {
            if (harvestableNow && q < minHarvestGrowth)
                q = MathF.Min(1f, MathF.Ceiling(minHarvestGrowth * 64f) / 64f);
            else if (!harvestableNow && q >= minHarvestGrowth)
                q = MathF.Max(0f, MathF.Floor(minHarvestGrowth * 64f - 0.0001f) / 64f);
        }
        return Math.Clamp(q, 0f, 1f);
    }
}
