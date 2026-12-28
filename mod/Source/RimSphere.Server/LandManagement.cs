using RimSphere.Protocol;
using RimSphere.Transport;

namespace RimSphere.Server;

public sealed partial class RimSphereServerHost
{
    private EncodedFrame LandDirectory() =>
        FrameCodec.Encode(new LandPacket { Op = LandOp.Directory, Claims = Database.GetLandClaims() });

    private bool ReservedByOther(ClientSession peer, HomeTile site) =>
        _sessionsByPlayerId.Values.Any(p => p != peer && p.PendingLand is { } hold &&
            hold.Site == site && hold.Until > Environment.TickCount64 && p.Connection.IsConnected);

    private void HandleLand(ClientSession peer, LandPacket request)
    {
        if (request.Op is LandOp.Register or LandOp.Release &&
            Config.StrictSaves && BlockedBySavePolicy(peer, request.Registration ?? new SettlementRegisterPacket())) return;
        lock (_streamChanges)
        {
            if (!IsCurrentSession(peer)) return;
            if (request.Op == LandOp.Query)
            {
                if (peer.WantsLand) return;
                peer.WantsLand = true;
                peer.Connection.TryEnqueueEncoded(LandDirectory());
                return;
            }
            if (!peer.WantsLand || peer.Mode != PlayMode.Independent) return;
            switch (request.Op)
            {
                case LandOp.Register when request.Registration is { } reg:
                    RegisterColony(peer, reg, request.Claims);
                    break;
                case LandOp.Reserve:
                    string reason = "";
                    if (!peer.LandRate.TryConsume()) reason = "选址过于频繁，请稍后再试。";
                    else if (!request.Site.Valid) reason = "地块无效。";
                    else if (Database.GetLand(request.Site) is { } existing) reason = existing.Occupied;
                    else if (ReservedByOther(peer, request.Site)) reason = "已有其他玩家正在此地建家，请另选地块。";
                    // A player has only one provisional site. Real ownership starts
                    // when their home is registered in the database.
                    if (reason.Length == 0)
                        peer.PendingLand = (request.Site, request.Request, Environment.TickCount64 + 600_000);
                    peer.Connection.TryEnqueue(new LandPacket
                    {
                        Op = reason.Length == 0 ? LandOp.Granted : LandOp.Denied,
                        Request = request.Request,
                        Site = request.Site,
                        Text = reason
                    });
                    break;
                case LandOp.Cancel:
                    if (peer.PendingLand is { } hold && hold.Request == request.Request && hold.Site == request.Site)
                        peer.PendingLand = null;
                    break;
                case LandOp.Release:
                    if (peer.Hosting?.Key != request.Text || !ReleaseTile(request.Site, peer.PlayerId, request.Text, peer.PlayerId))
                        peer.Connection.TryEnqueue(new ServerNoticePacket
                        {
                            Code = "LAND_RELEASE_DENIED",
                            IsWarning = true,
                            Message = "当前无法释放该地块。请核对归属和战斗状态，必要时联系管理员。"
                        });
                    break;
            }
        }
    }

    private bool ReleaseTile(HomeTile site, string owner, string key, string actor)
    {
        if (_activeBattles.Values.Any(b => b.SettlementKey == key) ||
            !Database.ReleaseLand(site, owner, key, actor, out bool last)) return false;
        if (last)
        {
            if (TryGetLiveHost(key, out var host)) RetireColony(host);
            _settlementOwners.TryRemove(key, out _);
            BroadcastPlayerList();
        }
        BroadcastSettlementList(landChanged: true);
        return true;
    }

    internal (bool, string) AdminReleaseTile(string[] args, string actor)
    {
        if (args.Length != 5 || args[4] != "confirm" || !int.TryParse(args[1], out int layer) ||
            !int.TryParse(args[2], out int tile)) return (false, "用法 /release-tile <图层> <格号> <玩家ID> confirm");
        lock (_streamChanges)
        {
            var site = new HomeTile(layer, tile);
            if (Database.GetLand(site) is not { } h || h.Player != args[3]) return (false, "地块或归属不匹配，请用 /lands 核对。");
            if (_sessionsByPlayerId.ContainsKey(h.Player)) return (false, "请先让该玩家下线并确认已放弃此据点。");
            return ReleaseTile(site, h.Player, h.Key, actor) ? (true, "已释放地块，未改动存档。") : (false, "无法释放，请确认战斗已结束。");
        }
    }
}
