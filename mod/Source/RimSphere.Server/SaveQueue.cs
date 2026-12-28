namespace RimSphere.Server;

// Grant before taking a snapshot. A queued player continues playing until their turn.
// Polling also expires disconnected clients and abandoned grants, without a timer thread.
internal sealed class SaveQueue(Func<long>? clock = null)
{
    private sealed class Ticket(ClientSession session, bool automatic)
    {
        internal readonly ClientSession Session = session;
        internal bool Automatic = automatic;
        internal long Expires;
    }

    private readonly List<Ticket> _waiting = new();
    private readonly Dictionary<ClientSession, (long Expires, long Deadline)> _active = new();
    private long _lastAuto = -300000L;
    private int _inBatch;
    internal (int Active, int Waiting) Counts
    {
        get { lock (_waiting) { Expire(Now); return (_active.Count, _waiting.Count); } }
    }

    private void Expire(long now)
    {
        _waiting.RemoveAll(t => t.Expires <= now);
        foreach (var entry in _active)
            if (entry.Value.Expires <= now) _active.Remove(entry.Key);
    }
    private long Now => clock?.Invoke() ?? Environment.TickCount64;

    internal int Request(ClientSession session, bool automatic, int liveOwners, int limit = 1)
    {
        lock (_waiting)
        {
            long now = Now;
            Expire(now);
            if (_active.ContainsKey(session)) return 0;
            var ticket = _waiting.Find(t => t.Session == session);
            if (ticket == null)
            {
                ticket = new(session, automatic);
                _waiting.Add(ticket);
            }
            ticket.Expires = now + 30000;
            ticket.Automatic &= automatic;
            // Spread automatic batches across the five-minute period. Manual requests
            // may use an idle slot between batches, but never bypass the concurrency cap.
            int batches = Math.Max(1, (liveOwners + limit - 1) / limit);
            if (now - _lastAuto >= 300000L / batches) _inBatch = 0;
            bool canStartAuto = _inBatch < limit || liveOwners <= limit;
            int turn = canStartAuto ? 0 : _waiting.FindIndex(t => !t.Automatic);
            if (_active.Count >= limit || turn < 0 || _waiting[turn] != ticket)
                return _waiting.IndexOf(ticket) + 1;
            _waiting.Remove(ticket);
            _active.Add(session, (now + 60000, now + 300000));
            if (ticket.Automatic && _inBatch++ == 0) _lastAuto = now;
            return 0;
        }
    }

    internal bool Renew(ClientSession session)
    {
        lock (_waiting)
        {
            long now = Now;
            if (!_active.TryGetValue(session, out var lease) || now >= lease.Expires) return false;
            _active[session] = (Math.Min(now + 45000, lease.Deadline), lease.Deadline);
            return true;
        }
    }

    internal void Release(ClientSession session)
    {
        lock (_waiting)
        {
            _waiting.RemoveAll(t => t.Session == session);
            _active.Remove(session);
        }
    }
}
