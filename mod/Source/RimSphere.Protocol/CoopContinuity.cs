namespace RimSphere.Protocol;

// Only the host keeps this book, in memory, for the current game and server.
// The join message correlates a single approved visit across v6 transports.
// It does not replace login, a server-confirmed grant, or the server's join checks.
public sealed class CoopContinuity
{
    public const int GraceMs = 30_000;
    public const string Start = "visit/";
    public const string Resume = "resume/";
    private record Visit(string Key, Guid Id, ColonyPermissionFlags Grant, long Until);
    private readonly Dictionary<string, Visit> _visits = new(StringComparer.OrdinalIgnoreCase);

    public void Clear() => _visits.Clear();
    public void Forget(string player) => _visits.Remove(player);
    public void Prune(long now)
    {
        foreach (var pair in _visits)
            if (pair.Value.Until <= now) Forget(pair.Key);
    }

    public void Requested(CoopJoinRequestPacket request, long now)
    {
        Forget(request.RequesterPlayerId);
        if (request.Message.StartsWith(Start, StringComparison.Ordinal) &&
            Guid.TryParseExact(request.Message[Start.Length..], "N", out var id) && id != Guid.Empty)
            _visits[request.RequesterPlayerId] = new(request.TargetSettlementKey, id, 0, now + 300_000);
    }

    public void Suspend(string player)
    {
        if (_visits.TryGetValue(player, out var visit))
            _visits[player] = visit with { Grant = 0 };
    }

    public void Confirm(PermissionUpdatePacket grant)
    {
        if (!_visits.TryGetValue(grant.TargetPlayerId, out var visit)) return;
        if (grant.SettlementKey != visit.Key || grant.RevokeMembership ||
            !grant.Permissions.HasFlag(ColonyPermissionFlags.View))
            Forget(grant.TargetPlayerId);
        else
            _visits[grant.TargetPlayerId] = visit with
            {
                Grant = grant.Permissions & ~ColonyPermissionFlags.DeveloperTools, Until = long.MaxValue
            };
    }

    public void Interrupted(string player, long now)
    {
        if (_visits.TryGetValue(player, out var visit) && visit.Until == long.MaxValue)
            _visits[player] = visit with { Until = now + GraceMs };
    }

    public ColonyPermissionFlags Take(CoopJoinRequestPacket request, long now)
    {
        if (!_visits.TryGetValue(request.RequesterPlayerId, out var visit) ||
            visit.Until == long.MaxValue || visit.Until <= now || visit.Grant == 0 ||
            visit.Key != request.TargetSettlementKey || request.Message != Resume + visit.Id.ToString("N"))
            return ColonyPermissionFlags.None;
        // No second approval until the server confirms this one.
        _visits[request.RequesterPlayerId] = visit with { Grant = 0 };
        return visit.Grant;
    }
}

public static class ReconnectPolicy
{
    // Only a previously welcomed session may start the retry loop.
    public static int DelaySeconds(bool welcomed, int attempts) =>
        !welcomed && attempts == 0 ? 0 : attempts switch { 0 => 1, 1 => 2, 2 => 4, 3 => 7, 4 => 10, _ => 0 };
}
