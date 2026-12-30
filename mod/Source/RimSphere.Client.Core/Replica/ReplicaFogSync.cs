using HarmonyLib;
using RimSphere.Protocol;
using Verse;

namespace RimSphere.Client.Replica;

internal static class ReplicaFogSync
{
    // Unfog() also visits every multi-cell object, invokes gameplay callbacks
    // and can reveal adjacent cells. Only update the host-specified cell.
    private static readonly Action<FogGrid, IntVec3> Reveal = AccessTools.MethodDelegate<Action<FogGrid, IntVec3>>(
        AccessTools.Method(typeof(FogGrid), "UnfogWorker"));

    public static byte[] Capture(Map map)
    {
        int count = map.cellIndices.NumGridCells;
        if (count <= 0 || count > ReplicaColonyStatus.MaxFogBytes * 8) return Array.Empty<byte>();
        var mask = new byte[(count + 7) / 8];
        for (int i = 0; i < count; i++)
            if (map.fogGrid.IsFogged(i)) mask[i >> 3] |= (byte)(1 << (i & 7));
        return mask;
    }

    public static void ApplySnapshotFog(Map map, byte[] fogGrid)
    {
        if (map.Disposed || fogGrid == null || fogGrid.Length == 0) return;
        int count = Math.Min(map.cellIndices.NumGridCells, fogGrid.Length);
        int foggedCount = 0;
        for (int i = 0; i < count; i++)
            if (fogGrid[i] != 0) foggedCount++;
        if (foggedCount == 0) return;
        try
        {
            if (foggedCount > count / 2)
            {
                map.fogGrid.Refog(CellRect.WholeMap(map));
                for (int i = 0; i < count; i++)
                {
                    if (fogGrid[i] == 0)
                        Reveal(map.fogGrid, map.cellIndices.IndexToCell(i));
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    if (fogGrid[i] != 0)
                        map.fogGrid.Refog(CellRect.SingleCell(map.cellIndices.IndexToCell(i)));
                }
            }
            ReplicaBandSync.NotifyFogChanged(map);
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 初始战争迷雾应用失败：{ex.Message}", 507729); }
    }

    public static void Apply(Map map, byte[] mask)
    {
        if (map.Disposed || !ReplicaClientManager.IsReplicaMap(map) || map != ReplicaClientManager.ActiveMap) return;
        int count = map.cellIndices.NumGridCells;
        if (mask.Length != (count + 7) / 8) return;
        try
        {
            bool changed = false;
            for (int i = 0; i < count; i++)
            {
                bool fogged = (mask[i >> 3] & (1 << (i & 7))) != 0;
                if (map.fogGrid.IsFogged(i) == fogged) continue;
                changed = true;
                var cell = map.cellIndices.IndexToCell(i);
                if (fogged) map.fogGrid.Refog(CellRect.SingleCell(cell));
                else Reveal(map.fogGrid, cell);
            }
            if (changed) ReplicaBandSync.NotifyFogChanged(map);
        }
        catch (Exception ex) { Log.WarningOnce($"[RimSphere] 探索范围同步失败：{ex}", 507728); }
    }
}
