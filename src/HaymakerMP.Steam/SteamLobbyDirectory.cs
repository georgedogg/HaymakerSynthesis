using System.Globalization;
using HaymakerMP.Core;
using static HaymakerMP.Steam.SteamNative;

namespace HaymakerMP.Steam;

/// <summary>
/// Internet server list via Steam lobbies. The host creates a lobby (public, friends-only or invisible)
/// whose metadata describes the server; browsers query lobbies tagged hmp=1. Joining connects by P2P to
/// the host SteamID stored in the lobby, so no lobby membership is needed.
/// </summary>
public sealed unsafe class SteamLobbyDirectory : IServerDirectory
{
    readonly SteamClient _steam;
    readonly List<ServerInfo> _servers = new();
    ulong _lobby;
    bool _creating, _querying;
    ServerInfo? _published;
    ServerVisibility _visibility = ServerVisibility.Public;
    double _now, _queryAt, _lastAuto = -1e9;

    public IReadOnlyList<ServerInfo> Servers => _servers;
    public string? LastError { get; private set; }
    public bool IncludeOwn { get; set; }   // diagnostics only
    public bool IsPublished => _lobby != 0;
    public ulong Lobby => _lobby;

    public SteamLobbyDirectory(SteamClient steam) => _steam = steam;

    /// <summary>
    /// Public: in everyone's Steam list. Friends only: friends see it (browser Friends tab, Steam friends list "Join game"),
    /// strangers don't. Private: nobody sees it; invited players and anyone with the server code can join.
    /// (Invisible lobbies, type 3, are NOT used: Steam still returns them in searches.)
    /// </summary>
    public void SetVisibility(ServerVisibility v)
    {
        _visibility = v;
        if (_lobby != 0) SteamAPI_ISteamMatchmaking_SetLobbyType(_steam.Matchmaking, _lobby, LobbyType(v));
    }

    static int LobbyType(ServerVisibility v) => v switch
    {
        ServerVisibility.Public => LobbyPublic, ServerVisibility.FriendsOnly => LobbyFriendsOnly, _ => LobbyPrivate,
    };

    /// <summary>True if this Steam user is in our lobby (they accepted an invite or joined it from the friends list).</summary>
    public bool IsMember(ulong steamId)
    {
        if (_lobby == 0) return false;
        int n = SteamAPI_ISteamMatchmaking_GetNumLobbyMembers(_steam.Matchmaking, _lobby);
        for (int i = 0; i < n; i++) if (SteamAPI_ISteamMatchmaking_GetLobbyMemberByIndex(_steam.Matchmaking, _lobby, i) == steamId) return true;
        return false;
    }

    /// <summary>Send a Steam invite for this server to a friend (shows in their Steam chat).</summary>
    public bool Invite(ulong friend) => _lobby != 0 && SteamAPI_ISteamMatchmaking_InviteUserToLobby(_steam.Matchmaking, _lobby, friend);

    public void Publish(ServerInfo info)
    {
        _published = info;
        if (_lobby != 0) { WriteData(); return; }
        if (_creating) return;
        _creating = true;
        // ELobbyType: 0 private, 1 friends only, 2 public, 3 invisible
        ulong call = SteamAPI_ISteamMatchmaking_CreateLobby(_steam.Matchmaking, LobbyType(_visibility), Math.Max(2, info.MaxPlayers) + 8);
        _steam.Await(call, CB_LobbyCreated, sizeof(LobbyCreated), (p, failed) =>
        {
            _creating = false;
            if (failed || p == 0) { LastError = "Steam lobby creation failed."; return; }
            var r = *(LobbyCreated*)p;
            if (r.Result != 1) { LastError = $"Steam lobby creation failed (EResult {r.Result})."; return; }
            _lobby = r.Lobby;
            if (_published == null) { Unpublish(); return; }
            WriteData();
        });
    }

    void WriteData()
    {
        var i = _published!;
        Set("hmp", "1"); Set("ver", i.Version); Set("name", i.Name); Set("host", i.HostName);
        Set("players", i.Players.ToString(CultureInfo.InvariantCulture)); Set("max", i.MaxPlayers.ToString(CultureInfo.InvariantCulture));
        Set("map", i.Map); Set("mode", i.Mode); Set("pw", i.HasPassword ? "1" : "0"); Set("vis", ((int)i.Visibility).ToString(CultureInfo.InvariantCulture));
        Set("sid", _steam.SteamId.ToString(CultureInfo.InvariantCulture)); Set("loc", _steam.LocalPingLocation());
        // The lobby is only a signpost (play runs over P2P); room above MaxPlayers lets invitees enter it to read the address.
        SteamAPI_ISteamMatchmaking_SetLobbyMemberLimit(_steam.Matchmaking, _lobby, Math.Max(2, i.MaxPlayers) + 8);
        SteamAPI_ISteamMatchmaking_SetLobbyJoinable(_steam.Matchmaking, _lobby, i.Players < i.MaxPlayers);
    }

    void Set(string k, string v)
    {
        fixed (byte* kk = U8(k)) fixed (byte* vv = U8(v)) SteamAPI_ISteamMatchmaking_SetLobbyData(_steam.Matchmaking, _lobby, kk, vv);
    }

    string Get(ulong lobby, string k)
    {
        fixed (byte* kk = U8(k)) return FromU8(SteamAPI_ISteamMatchmaking_GetLobbyData(_steam.Matchmaking, lobby, kk)) ?? "";
    }

    public void Unpublish()
    {
        _published = null;
        if (_lobby != 0) { SteamAPI_ISteamMatchmaking_LeaveLobby(_steam.Matchmaking, _lobby); _lobby = 0; }
    }

    public void Refresh()
    {
        if (_querying) return;
        _querying = true; _queryAt = _now;
        fixed (byte* k = U8("hmp")) fixed (byte* v = U8("1"))
            SteamAPI_ISteamMatchmaking_AddRequestLobbyListStringFilter(_steam.Matchmaking, k, v, 0);
        SteamAPI_ISteamMatchmaking_AddRequestLobbyListDistanceFilter(_steam.Matchmaking, 3);   // worldwide
        SteamAPI_ISteamMatchmaking_AddRequestLobbyListResultCountFilter(_steam.Matchmaking, 100);
        ulong call = SteamAPI_ISteamMatchmaking_RequestLobbyList(_steam.Matchmaking);
        _steam.Await(call, CB_LobbyMatchList, sizeof(LobbyMatchList), (p, failed) =>
        {
            _querying = false;
            if (failed || p == 0) { LastError = "Steam server list request failed."; return; }
            uint count = ((LobbyMatchList*)p)->Count;
            _servers.Clear();
            for (int idx = 0; idx < count; idx++)
            {
                ulong l = SteamAPI_ISteamMatchmaking_GetLobbyByIndex(_steam.Matchmaking, idx);
                if (l == 0 || (l == _lobby && !IncludeOwn)) continue;
                var sid = Get(l, "sid");
                if (sid.Length == 0) continue;
                var vis = Get(l, "vis");
                if (vis.Length > 0 && vis != "0") continue;      // only public servers belong in the worldwide list
                int.TryParse(Get(l, "players"), out var players); int.TryParse(Get(l, "max"), out var max);
                _servers.Add(new ServerInfo
                {
                    Name = Get(l, "name"), HostName = Get(l, "host"), Players = players, MaxPlayers = max,
                    Map = Get(l, "map"), Mode = Get(l, "mode"), HasPassword = Get(l, "pw") == "1", Version = Get(l, "ver"),
                    Address = "steam:" + sid, PingMs = _steam.EstimatePing(Get(l, "loc")), Source = ServerSource.Steam,
                });
            }
        });
    }

    public void Poll(double nowMs)
    {
        _now = nowMs;
        if (nowMs - _lastAuto > 15000) { _lastAuto = nowMs; Refresh(); }
        if (_querying && nowMs - _queryAt > 10000) _querying = false;   // lost call result; allow retry
    }

    public void Dispose() => Unpublish();
}
