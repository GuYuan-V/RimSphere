using HarmonyLib;
using RimSphere.Protocol;
using RimSphere.Transport;

namespace RimSphereLab;

internal static partial class Trial
{
    private static void MeasureTraffic(Harmony patch)
    {
        if (!owner) return;
        File.WriteAllText(Path.Combine(folder, "traffic.csv"),"ms,seq,wire,raw,speed,points,rows,profileBytes,customBytes,visuals,env\n");
        File.WriteAllText(Path.Combine(folder, "sections.csv"),"ms,seq,wire,cargo,items,pawns,fields,environment,fog,quests\n");
        File.WriteAllText(Path.Combine(folder, "events.csv"),"ms,seq,kind,count,bytes\n");
        patch.Patch(AccessTools.Method(typeof(FrameCodec),nameof(FrameCodec.Encode)),
            postfix: new HarmonyMethod(typeof(Trial),nameof(OnEncoded)));
    }
    // Only counters, never payloads. Observe the sender before relay thinning.
    private static void OnEncoded(IPacket __0, EncodedFrame __result)
    {
        if (__0 is not ReplicaDeltaBatchPacket batch) return;
        var rows = batch.ColonyStatus?.Pawns?.Rows;
        if (rows == null && batch.CustomDeltaBlob.Length > 0)
        {
            using var events = new BinaryPackWriter();
            var counts = new List<string>();
            foreach (var kind in MapDeltaEvent.DecodeList(batch.CustomDeltaBlob).GroupBy(e => e.Kind))
            {
                int before = events.Length;
                foreach (var item in kind) item.Write(events);
                counts.Add(string.Join(",", Now, batch.Sequence, kind.Key, kind.Count(), events.Length - before));
            }
            File.AppendAllLines(Path.Combine(folder, "events.csv"), counts);
        }
        if (batch.HasEnvSync && batch.ColonyStatus is { } s)
        {
            using var w = new BinaryPackWriter();
            int Bytes(ReplicaColonyStatus section)
            {
                int start = w.Length;
                ReplicaColonyStatus.Write(w, section);
                return w.Length - start;
            }
            File.AppendAllText(Path.Combine(folder, "sections.csv"), string.Join(",", Now,batch.Sequence,__result.WireBytes,
                Bytes(new() { Cargo=s.Cargo }), Bytes(new() { Items=s.Items }), Bytes(new() { Pawns=s.Pawns }),
                Bytes(new() { Fields=s.Fields }), Bytes(new() { Environment=s.Environment }),s.FogMask.Length,
                Bytes(new() { Quests=s.Quests })) + "\n");
        }
        File.AppendAllText(Path.Combine(folder, "traffic.csv"), string.Join(",", Now,batch.Sequence,
            __result.WireBytes,__result.RawPayloadBytes,batch.HostTimeSpeed,batch.PawnDeltas.Count,rows?.Count ?? 0,
            rows?.Sum(row => row.Profile.Length) ?? 0,batch.CustomDeltaBlob.Length,batch.CombatVisuals.Count,
            batch.HasEnvSync ? 1 : 0) + "\n");
    }
}
