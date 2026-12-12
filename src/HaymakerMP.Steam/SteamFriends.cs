using System.Globalization;
using HaymakerMP.Core;
using static HaymakerMP.Steam.SteamNative;

namespace HaymakerMP.Steam;

public sealed record SteamFriend(ulong SteamId, string Name, bool Online, bool InHaymaker, ulong Lobby);

/// <summary>
/// Steam friends integration:
/// - the friends list (for the VR invite page),
/// - servers your friends are in (their lobby, if they made it visible to friends),
/// - "Join game" from the Steam friends list / chat invites (GameLobbyJoinRequested, GameRichPresenceJoinRequested),
/// - rich presence so friends see what you are doing and can join from Steam.
/// Everything runs on the sidecar's network thread.
/// </summary>
public sealed unsafe class SteamFriendsService : IDisposable
{
    readonly SteamClient _steam;
    readonly Dictionary<ulong, (ulong friend, double requested)> _pendingLobbies = new();
    readonly Dictionary<ulong, ServerInfo> _friendServers = new();     // lobby -> row
    ulong _joinedLobby;
    double _now, _lastScan = -1e9;

    /// <summary>Raised with an address ("steam:&lt;id&gt;") when the user accepted an invite or clicked "Join game" in Steam.</summary>
    public event Action<string, string>? JoinRequested;   // (address, friend name)
    public IReadOnlyCollection<ServerInfo> Servers => _friendServers.Values;
    public string? LastError { get; private set; }

    public SteamFriendsService(SteamClient steam)
    {
        _steam = steam;
        steam.Callback += OnCallback;
    }

    public bool IsFriend(ulong steamId) => SteamAPI_ISteamFriends_HasFriend(_steam.Friends, steamId, FriendFlagImmediate);

    public string NameOf(ulong steamId) => FromU8(SteamAPI_ISteamFriends_GetFriendPersonaName(_steam.Friends, steamId)) ?? steamId.ToString(CultureInfo.InvariantCulture);

    public List<SteamFriend> ListFriends()
    {
        var list = new List<SteamFriend>();
        int n = SteamAPI_ISteamFriends_GetFriendCount(_steam.Friends, FriendFlagImmediate);
        for (int i = 0; i < n && i < 500; i++)
        {
            ulong f = SteamAPI_ISteamFriends_GetFriendByIndex(_steam.Friends, i, FriendFlagImmediate);
            if (f == 0) continue;
            bool online = SteamAPI_ISteamFriends_GetFriendPersonaState(_steam.Friends, f) != PersonaOffline;
            FriendGameInfo g;
            bool playing = SteamAPI_ISteamFriends_GetFriendGamePlayed(_steam.Friends, f, &g) && (g.GameId & 0xFFFFFF) == SteamClient.HaymakerAppId;
            list.Add(new SteamFriend(f, NameOf(f), online, playing, playing ? g.Lobby : 0));
        }
        return list.OrderByDescending(x => x.InHaymaker).ThenByDescending(x => x.Online).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Find servers friends are in: ask Steam for each friend's lobby data; rows arrive in <see cref="Servers"/>.</summary>
    public void Refresh()
    {
        _lastScan = _now;
        var seen = new HashSet<ulong>();
        foreach (var f in ListFriends())
        {
            if (!f.InHaymaker || f.Lobby == 0) continue;
            seen.Add(f.Lobby);
            if (SteamAPI_ISteamMatchmaking_RequestLobbyData(_steam.Matchmaking, f.Lobby)) _pendingLobbies[f.Lobby] = (f.SteamId, _now);
            // Shown right away from the friends list; filled in with the server's details when Steam answers.
            if (!_friendServers.ContainsKey(f.Lobby))
                _friendServers[f.Lobby] = new ServerInfo
                {
                    Name = $"{f.Name}'s game", HostName = f.Name, FriendName = f.Name, Address = "lobby:" + f.Lobby,
                    Source = ServerSource.Friends, Version = "", Visibility = ServerVisibility.FriendsOnly, MaxPlayers = 0,
                };
        }
        foreach (var l in _friendServers.Keys.Where(l => !seen.Contains(l)).ToList()) _friendServers.Remove(l);
    }

    public void Poll(double nowMs)
    {
        _now = nowMs;
        if (nowMs - _lastScan > 15000) Refresh();
        foreach (var l in _pendingLobbies.Where(kv => nowMs - kv.Value.requested > 10000).Select(kv => kv.Key).ToList()) _pendingLobbies.Remove(l);
    }

    string Get(ulong lobby, string k)
    {
        fixed (byte* kk = U8(k)) return FromU8(SteamAPI_ISteamMatchmaking_GetLobbyData(_steam.Matchmaking, lobby, kk)) ?? "";
    }

    void OnCallback(int id, nint p)
    {
        switch (id)
        {
            case CB_LobbyDataUpdate:
            {
                var u = *(LobbyDataUpdate*)p;
                if (u.Lobby != u.Member || !_pendingLobbies.Remove(u.Lobby, out var req)) return;   // member updates: not ours
                if (u.Success == 0 || Get(u.Lobby, "hmp") != "1") { _friendServers.Remove(u.Lobby); return; }
                int.TryParse(Get(u.Lobby, "players"), out var players); int.TryParse(Get(u.Lobby, "max"), out var max);
                int.TryParse(Get(u.Lobby, "vis"), out var vis);
                var sid = Get(u.Lobby, "sid");
                _friendServers[u.Lobby] = new ServerInfo
                {
                    Name = Get(u.Lobby, "name"), HostName = Get(u.Lobby, "host"), Players = players, MaxPlayers = max,
                    Map = Get(u.Lobby, "map"), Mode = Get(u.Lobby, "mode"), HasPassword = Get(u.Lobby, "pw") == "1", Version = Get(u.Lobby, "ver"),
                    Address = sid.Length > 0 ? "steam:" + sid : "lobby:" + u.Lobby, PingMs = _steam.EstimatePing(Get(u.Lobby, "loc")),
                    Source = ServerSource.Friends, Visibility = (ServerVisibility)Math.Clamp(vis, 0, 3), FriendName = NameOf(req.friend),
                };
                break;
            }
            case CB_GameLobbyJoinRequested:
            {
                // Accepted a Steam invite, or clicked "Join game" on a friend in a lobby.
                var r = *(GameLobbyJoinRequested*)p;
                Log("Steam join request: lobby " + r.Lobby + " via " + NameOf(r.Friend));
                JoinRequested?.Invoke("lobby:" + r.Lobby, NameOf(r.Friend));
                break;
            }
            case CB_GameRichPresenceJoinRequested:
            {
                // GameRichPresenceJoinRequested_t: friend@0, connect[256]@8 -- our connect string is "+hmp_join steam:<id>".
                ulong friend = *(ulong*)p;
                string connect = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(p + 8) ?? "";
                var addr = connect.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.StartsWith("steam:", StringComparison.Ordinal));
                if (addr != null) JoinRequested?.Invoke(addr, NameOf(friend));
                break;
            }
        }
    }

    /// <summary>Enter a lobby (needed for private-server invites: only members can read where the host is), then report its host.</summary>
    public void ResolveLobby(ulong lobby, Action<string?, string> done)
    {
        LeaveJoinedLobby();
        ulong call = SteamAPI_ISteamMatchmaking_JoinLobby(_steam.Matchmaking, lobby);
        _steam.Await(call, CB_LobbyEnter, sizeof(LobbyEnter), (ptr, failed) =>
        {
            if (failed || ptr == 0) { done(null, "Steam couldn't open that server's lobby."); return; }
            var e = *(LobbyEnter*)ptr;
            if (e.Response != 1) { done(null, $"Couldn't enter that server's lobby (Steam code {e.Response}: full, closed or no longer exists)."); return; }
            _joinedLobby = lobby;
            var sid = Get(lobby, "sid");
            if (sid.Length == 0 || Get(lobby, "hmp") != "1") { LeaveJoinedLobby(); done(null, "That Steam lobby isn't a HaymakerMP server."); return; }
            done("steam:" + sid, Get(lobby, "name"));
        });
    }

    public void LeaveJoinedLobby()
    {
        if (_joinedLobby != 0) { SteamAPI_ISteamMatchmaking_LeaveLobby(_steam.Matchmaking, _joinedLobby); _joinedLobby = 0; }
    }

    /// <summary>What friends see in Steam. A connect string makes "Join game" appear for them (only for servers they may join).</summary>
    public void SetPresence(string status, string? connectAddress)
    {
        SetRp("status", status);
        SetRp("connect", connectAddress == null ? "" : "+hmp_join " + connectAddress);
    }

    public void ClearPresence() => SteamAPI_ISteamFriends_ClearRichPresence(_steam.Friends);

    void SetRp(string k, string v)
    {
        if (v.Length > 250) v = v[..250];
        fixed (byte* kk = U8(k)) fixed (byte* vv = U8(v)) SteamAPI_ISteamFriends_SetRichPresence(_steam.Friends, kk, vv);
    }

    public static Action<string>? Logger;
    static void Log(string s) => Logger?.Invoke(s);

    public void Dispose()
    {
        LeaveJoinedLobby();
        ClearPresence();
        _steam.Callback -= OnCallback;
    }
}
