using System.Runtime.CompilerServices;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

// Per friendly stream. Keep only a detached copy until the reliable queue
// accepts it. Weak keys avoid keeping dismissed letters or their targets alive.
internal sealed class HostLetterOutbox
{
    private readonly ConditionalWeakTable<Letter, object> _seen = new();
    private readonly Queue<RemoteLetterDto> _pending = new();
    private static readonly object Seen = new();
    internal bool Pending => _pending.Count != 0;

    internal void Clear()
    {
        _seen.Clear();
        _pending.Clear();
    }

    internal void Capture(Letter letter)
    {
        if (letter == null || _seen.TryGetValue(letter, out _)) return;
        if (Read(letter) is { } copy && _seen.TryAdd(letter, Seen)) _pending.Enqueue(copy);
    }

    // Some mods insert directly into the stack, bypassing ReceiveLetter.
    internal void CheckOpenStack()
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica || Find.LetterStack?.LettersListForReading is not { } stack) return;
        for (int i = 0; i < stack.Count; ++i) Capture(stack[i]);
    }

    internal List<RemoteLetterDto> Snapshot(bool otherViewers)
    {
        var result = new List<RemoteLetterDto>();
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica || Find.LetterStack?.LettersListForReading is not { } stack)
            return result;
        // A new viewer gets open letters only. Do not drain the arrivals still
        // awaiting delivery to viewers who joined before this snapshot.
        for (int i = 0; i < stack.Count; ++i)
        {
            var letter = stack[i];
            if (letter == null || Read(letter) is not { } copy) continue;
            result.Add(copy);
            // A mod may insert directly between two samples. A new viewer's
            // snapshot must not consume a delivery owed to existing viewers.
            if (_seen.TryAdd(letter, Seen) && otherViewers) _pending.Enqueue(copy);
        }
        return result;
    }

    internal void CopyBatchTo(List<RemoteLetterDto> target)
    {
        foreach (var letter in _pending)
        {
            target.Add(letter);
            if (target.Count >= 12) break;
        }
    }

    internal void Accept(int count)
    {
        for (int i = 0; i < count; ++i) _pending.Dequeue();
    }

    // Optional navigation uses the existing ordered map-event channel. The
    // snapshot/letter layout stays readable by clients without jump support.
    internal static void AppendTargets(Map map, List<RemoteLetterDto> mail, List<MapDeltaEvent> events)
    {
        if (mail.Count == 0 || Find.LetterStack?.LettersListForReading is not { } open) return;
        var ids = mail.Select(dto => dto.Id).ToHashSet();
        foreach (var letter in open)
        {
            if (letter == null || !ids.Contains(letter.ID) ||
                letter.lookTargets?.PrimaryTarget is not { IsValid: true } target || target.Map != map) continue;
            var cell = target.Cell;
            if (!cell.InBounds(map) || cell.Fogged(map) || target.Thing is Pawn p && p.IsHiddenFromPlayer()) continue;
            events.Add(new MapDeltaEvent
            {
                Kind = MapDeltaEventKind.LetterTarget, IntValue = letter.ID,
                ThingId = target.Thing?.thingIDNumber ?? 0, CellX = (ushort)cell.x, CellZ = (ushort)cell.z
            });
        }
    }

    private static RemoteLetterDto? Read(Letter letter)
    {
        try
        {
            string label = letter.Label.Resolve() ?? "";
            if (label.Length == 0) return null;
            string text = letter is ChoiceLetter choice ? choice.Text.Resolve() ?? "" : "";
            return new RemoteLetterDto
            {
                Id = letter.ID,
                Label = label.Length > 512 ? label[..512] : label,
                DefName = letter.def?.defName ?? "NeutralEvent",
                Text = text.Length > 600 ? text[..600] : text
            };
        }
        catch
        {
            // A modded letter may not have a resolvable label until the next tick.
            return null;
        }
    }
}
