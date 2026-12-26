namespace RimSphere.Protocol;

/// <summary>
/// PawnSpawned events carry a two-bit faction tag and the same host-relative
/// hostility bit as CompactPawnDelta. A tag of 3 alone doesn't imply hostility
/// for prisoners or other non-combatants from an enemy faction.
/// </summary>
public static class ReplicaHostilityFlags
{
    public const byte Hostile = 0x10;
    public static bool IsHostile(byte flags) => (flags & Hostile) != 0;
    public static byte FactionTag(byte spawnFlags) => (byte)(spawnFlags & 3);
    public static byte PackSpawn(byte factionTag, bool hostile) =>
        (byte)(FactionTag(factionTag) | (hostile ? Hostile : 0));
}
