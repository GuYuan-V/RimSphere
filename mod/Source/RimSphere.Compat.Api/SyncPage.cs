using System.Runtime.CompilerServices;

namespace RimSphere.Compat.Api;

// One cursor per category and map. Keep only indexes between frames because
// game collections change as pawns die, items merge and buildings disappear.
internal sealed class SyncPage
{
    private int _index, _slot, _reader;

    internal void Visit<T>(CompatRegistry registry, IReadOnlyList<T> targets,
        int objects, int reads, int messages, int bytes,
        Func<T, int> countSlots, Func<T, int, object?> resolve,
        Func<T, object, SyncChannel, string, int> emit)
    {
        // A selective filter should not consume the read/serialization budget.
        // Bound total callback attempts separately. A throwing filter is still
        // charged as a read, so broken adapters cannot flood a capture pass.
        int attempts = 1024;
        for (int left = Math.Min(objects, targets.Count); left > 0 && targets.Count > 0; left--)
        {
            if (_index >= targets.Count) _index = _slot = _reader = 0;
            var root = targets[_index];
            int count = countSlots(root);
            for (; _slot < count; _slot++, _reader = 0)
            {
                if (resolve(root, _slot) is not { } target) continue;
                var readers = registry.ReadersFor(target.GetType());
                while (_reader < readers.Length)
                {
                    if (attempts-- <= 0 || reads <= 0 || messages <= 0 || bytes <= 0) return;
                    var channel = readers[_reader++];
                    bool ok = channel.TrySample(target, out string value, out bool filtered);
                    if (!filtered) reads--;
                    if (!ok) continue;
                    int size = emit(root, target, channel, value);
                    if (size <= 0) continue;
                    bytes -= size;
                    messages--;
                }
            }
            _index++;
            _slot = _reader = 0;
        }
    }
}

// Late join and lost events repair themselves on a later pass. A removed
// object can be collected along with its last per-channel value.
internal sealed class SyncHistory
{
    private readonly ConditionalWeakTable<object, Dictionary<SyncChannel, (string Value, long At)>> _sent = new();

    internal bool ShouldSend(object target, SyncChannel channel, string value, long now)
    {
        var sent = _sent.GetOrCreateValue(target);
        if (sent.TryGetValue(channel, out var old) && old.Value == value && now - old.At < 5000)
            return false;
        sent[channel] = (value, now);
        return true;
    }
}
