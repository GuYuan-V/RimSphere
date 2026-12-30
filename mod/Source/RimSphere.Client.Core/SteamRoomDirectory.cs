using RimSphere.Transport;
using Steamworks;
using Verse;
using Verse.Steam;

namespace RimSphere.Client;

// Only a directory. Searching reads metadata without joining a lobby. The
// actual connection and all permission checks still go through RimSphere.
// Run on the game thread. RimWorld owns Steam initialization and callbacks.
internal static class SteamRoomDirectory
{
    private const string RoomKey = "rimsphere_room_v1";
    private const int Limit = 50;
    private const int TimeoutMs = 20000;

    private sealed class Listing(LanServerBeacon info)
    {
        internal readonly LanServerBeacon Info = info;
        internal readonly long Deadline = Environment.TickCount64 + TimeoutMs;
        internal ulong Lobby;
        internal long CheckAt;
    }

    private sealed class Query(Action<List<LanServerBeacon>, string> complete)
    {
        internal readonly Action<List<LanServerBeacon>, string> Complete = complete;
        internal readonly long Deadline = Environment.TickCount64 + TimeoutMs;
        internal IDisposable? Callback;
    }

    private static Listing? _listing;
    private static Query? _query;
    internal static string HostStatus { get; private set; } = "";
    internal static bool IsAdvertising => _listing != null;

    private static string? Unavailable()
    {
        // Refuse both manual and automated test profiles, even if the desk
        // closed or the local server stopped listening in the meantime.
        string lab = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RimSphere", "CoopLab") + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(GenFilePaths.SaveDataFolderPath).StartsWith(lab, StringComparison.OrdinalIgnoreCase))
            return RimText.Get("本机测试台不使用 Steam 列表");
        if (!SteamManager.Initialized || !Api.Online()) return RimText.Get("Steam 未登录，可用局域网或直连");
        return null;
    }

    internal static void Advertise(LanServerBeacon info)
    {
        Stop();
        try
        {
            if (!RimSphereRuntime.CanAdvertiseRoom) { HostStatus = RimText.Get("当前不能公开此服"); return; }
            if (Unavailable() is { } reason) { HostStatus = reason; return; }
            // Keep our own validated copy. Never serialize a game or server config.
            if (!PublicRoomListing.TryDecode(PublicRoomListing.Encode(info), out var room))
            {
                HostStatus = RimText.Get("请检查公网地址和端口");
                return;
            }

            HostStatus = RimText.Get("正在登记到 Steam 列表…");
            _listing = new Listing(room);
            Api.Create(_listing);
        }
        catch (Exception) { Withdraw(RimText.Get("Steam 登记失败，仍可直连")); }
    }

    internal static void Stop() => Withdraw("");

    private static void Withdraw(string status)
    {
        var previous = _listing;
        _listing = null;
        HostStatus = status;
        if (previous is { Lobby: not 0 }) Api.Leave(previous.Lobby);
    }

    internal static void Update()
    {
        if (_listing == null && _query == null) return;
        long now = Environment.TickCount64;
        if (_query is { } query && now >= query.Deadline)
            Finish(query, [], RimText.Get("Steam 搜索超时，请刷新重试"));
        if (_listing is not { } listing) return;
        try
        {
            if (!RimSphereRuntime.CanAdvertiseRoom) { Stop(); return; }
            if (listing.Lobby == 0)
            {
                if (now >= listing.Deadline) Withdraw(RimText.Get("Steam 登记超时，请重试"));
                return;
            }
            if (now < listing.CheckAt) return;
            listing.CheckAt = now + 3000;
            if (!SteamManager.Initialized || !Api.Refresh(listing))
                Withdraw(RimText.Get("Steam 列表已断开，请重新登记"));
        }
        catch (Exception) { Withdraw(RimText.Get("Steam 列表不可用，仍可直连")); }
    }

    internal static void Search(Action<List<LanServerBeacon>, string> complete)
    {
        if (_query is { } older) Finish(older, [], RimText.Get("已重新搜索"));
        var query = _query = new Query(complete);
        try
        {
            if (Unavailable() is { } reason) { Finish(query, [], reason); return; }
            Api.Request(query);
        }
        catch (Exception) { Finish(query, [], RimText.Get("Steam 列表不可用，可用局域网或直连")); }
    }

    private static void Finish(Query query, List<LanServerBeacon> rooms, string status)
    {
        if (query != _query) return;
        _query = null;
        query.Callback?.Dispose();
        query.Complete(rooms, status);
    }

    // Keep Steamworks types out of the always-loaded directory state so that
    // missing native libraries do not break the LAN browser or game update.
    private static class Api
    {
        internal static bool Online() => SteamUser.BLoggedOn();

        internal static void Create(Listing listing)
        {
            // The dispatcher retains each result until completion. Never cancel
            // it on Stop or timeout: a late success still needs LeaveLobby.
            var call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypePrivate, 2);
            if (call == SteamAPICall_t.Invalid) { Withdraw(RimText.Get("Steam 登记失败，仍可直连")); return; }
            var callback = CallResult<LobbyCreated_t>.Create((result, failed) =>
            {
                ulong id = result.m_ulSteamIDLobby;
                if (failed || result.m_eResult != EResult.k_EResultOK || id == 0)
                {
                    if (_listing == listing) Withdraw(RimText.Get("Steam 登记失败，仍可直连"));
                    return;
                }
                if (_listing != listing) { Leave(id); return; }
                listing.Lobby = id;
                try
                {
                    var lobby = new CSteamID(id);
                    if (Environment.TickCount64 >= listing.Deadline || !RimSphereRuntime.CanAdvertiseRoom ||
                        !SteamManager.Initialized || !Online() || !Owned(lobby) ||
                        !SteamMatchmaking.SetLobbyData(lobby, RoomKey, PublicRoomListing.Encode(listing.Info)) ||
                        !SteamMatchmaking.SetLobbyData(lobby, PublicRoomListing.MarkerKey, PublicRoomListing.MarkerValue) ||
                        !SteamMatchmaking.SetLobbyType(lobby, ELobbyType.k_ELobbyTypePublic))
                    {
                        Withdraw(RimText.Get("未能公开到 Steam 列表，请重试"));
                        return;
                    }
                    HostStatus = RimText.Get("已登记到 Steam 列表");
                }
                catch (Exception) { Withdraw(RimText.Get("Steam 登记失败，仍可直连")); }
            });
            callback.Set(call);
        }

        private static bool Owned(CSteamID lobby) => lobby.IsValid() && lobby.IsLobby() &&
            SteamMatchmaking.GetLobbyOwner(lobby) == SteamUser.GetSteamID();

        internal static bool Refresh(Listing listing)
        {
            var lobby = new CSteamID(listing.Lobby);
            if (!Online() || !Owned(lobby)) return false;
            int online = RimSphereRuntime.ListedOnlinePlayers;
            if (listing.Info.OnlinePlayers == online) return true;
            listing.Info.OnlinePlayers = online;
            return SteamMatchmaking.SetLobbyData(lobby, RoomKey, PublicRoomListing.Encode(listing.Info));
        }

        internal static void Leave(ulong id)
        {
            if (!SteamManager.Initialized) return;
            var lobby = new CSteamID(id);
            try
            {
                // If other Steam users joined outside of this mod, a simple
                // LeaveLobby could hand public metadata to a new owner.
                if (Owned(lobby))
                {
                    SteamMatchmaking.SetLobbyJoinable(lobby, false);
                    SteamMatchmaking.SetLobbyType(lobby, ELobbyType.k_ELobbyTypePrivate);
                    SteamMatchmaking.DeleteLobbyData(lobby, PublicRoomListing.MarkerKey);
                    SteamMatchmaking.DeleteLobbyData(lobby, RoomKey);
                }
            }
            catch (Exception) { /* Still try to leave on Steam disconnection. */ }
            try { SteamMatchmaking.LeaveLobby(lobby); }
            catch (Exception) { RimSphereLog.Warn("STEAM", "未能确认 Steam 登记已撤销。"); }
        }

        internal static void Request(Query query)
        {
            SteamMatchmaking.AddRequestLobbyListStringFilter(PublicRoomListing.MarkerKey,
                PublicRoomListing.MarkerValue, ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
            SteamMatchmaking.AddRequestLobbyListResultCountFilter(Limit);
            var call = SteamMatchmaking.RequestLobbyList();
            if (call == SteamAPICall_t.Invalid) { Finish(query, [], RimText.Get("Steam 搜索失败")); return; }
            var callback = CallResult<LobbyMatchList_t>.Create((result, failed) =>
            {
                if (_query != query) return;
                if (failed || Environment.TickCount64 >= query.Deadline)
                {
                    Finish(query, [], RimText.Get("Steam 搜索失败，请刷新重试"));
                    return;
                }
                var rooms = new List<LanServerBeacon>();
                var seen = new HashSet<(string, int)>();
                try
                {
                    for (int i = 0; i < Math.Min(result.m_nLobbiesMatching, (uint)Limit); i++)
                    {
                        var lobby = SteamMatchmaking.GetLobbyByIndex(i);
                        if (!lobby.IsValid() || !lobby.IsLobby() ||
                            SteamMatchmaking.GetLobbyData(lobby, PublicRoomListing.MarkerKey) != PublicRoomListing.MarkerValue ||
                            !PublicRoomListing.TryDecode(SteamMatchmaking.GetLobbyData(lobby, RoomKey), out var room) ||
                            !seen.Add((room.HostAddress, room.TcpPort))) continue;
                        rooms.Add(room);
                    }
                }
                catch (Exception) { Finish(query, [], RimText.Get("Steam 列表读取失败")); return; }
                Finish(query, rooms, rooms.Count == 0 ? RimText.Get("Steam 未找到公开服务器") : string.Format(RimText.Get("Steam 找到 {0} 个服务器"), rooms.Count));
            });
            query.Callback = callback;
            callback.Set(call);
        }
    }
}
