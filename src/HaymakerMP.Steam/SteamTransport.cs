using HaymakerMP.Core;
using static HaymakerMP.Steam.SteamNative;

namespace HaymakerMP.Steam;

/// <summary>
/// ITransport over ISteamNetworkingSockets P2P (identity = SteamID, virtual port 0).
/// Steam handles NAT traversal and falls back to Valve's relay network (SDR), so internet play
/// needs no port forwarding. Address format: "steam:&lt;steamid64&gt;".
/// </summary>
public sealed unsafe class SteamTransport : ITransport
{
    const int VirtualPort = 7;
    readonly SteamClient _steam;
    readonly List<TransportEvent> _events = new();
    readonly Dictionary<uint, int> _hToId = new();
    readonly Dictionary<int, uint> _idToH = new();
    readonly HashSet<int> _connected = new();
    readonly Dictionary<int, ulong> _remoteSid = new();   // Steam-authenticated identity of each connection
    readonly nint* _msgs;
    uint _listen, _pollGroup;
    int _nextId = 1;

    public int MaxPeers { get; set; } = 16;

    public SteamTransport(SteamClient steam)
    {
        _steam = steam;
        _pollGroup = SteamAPI_ISteamNetworkingSockets_CreatePollGroup(steam.Sockets);
        _msgs = (nint*)System.Runtime.InteropServices.NativeMemory.Alloc(64, (nuint)sizeof(nint));
        steam.Callback += OnCallback;
    }

    public void Listen()
    {
        if (_listen == 0) _listen = SteamAPI_ISteamNetworkingSockets_CreateListenSocketP2P(_steam.Sockets, VirtualPort, 0, 0);
    }

    public int Connect(string address)
    {
        var s = address.StartsWith("steam:", StringComparison.OrdinalIgnoreCase) ? address[6..] : address;
        if (!ulong.TryParse(s, out var sid)) throw new ArgumentException($"Bad Steam address '{address}'.");
        var ident = new SteamNetworkingIdentity { Type = 16, Size = 8, SteamId64 = sid };
        uint h = SteamAPI_ISteamNetworkingSockets_ConnectP2P(_steam.Sockets, &ident, VirtualPort, 0, 0);
        return Track(h);
    }

    int Track(uint h)
    {
        int id = _nextId++;
        _hToId[h] = id; _idToH[id] = h;
        SteamAPI_ISteamNetworkingSockets_SetConnectionPollGroup(_steam.Sockets, h, _pollGroup);
        return id;
    }

    // SteamNetConnectionStatusChangedCallback_t (Pack 8): hConn@0, info@8 { identity@8 (steamid@16), userData@144,
    // listenSocket@152, addr@156, popRemote@176, popRelay@180, state@184, endReason@188, endDebug[128]@192 }, oldState@704
    void OnCallback(int id, nint p)
    {
        if (id != CB_ConnStatusChanged) return;
        byte* b = (byte*)p;
        uint h = *(uint*)b;
        uint listenSock = *(uint*)(b + 152);
        int state = *(int*)(b + 184);
        string debug = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)(b + 192)) ?? "";

        if (state == StateConnecting && listenSock != 0 && listenSock == _listen && !_hToId.ContainsKey(h))
        {
            if (_hToId.Count >= MaxPeers || SteamAPI_ISteamNetworkingSockets_AcceptConnection(_steam.Sockets, h) != 1)
            { Close(h, "server busy"); return; }
            int cid = Track(h);
            ulong sid = *(ulong*)(b + 16);                 // info.identity.steamID: authenticated by Steam
            if (*(int*)(b + 8) == 16 && sid != 0) _remoteSid[cid] = sid;
            return;
        }
        if (!_hToId.TryGetValue(h, out var conn)) return;
        if (state == StateConnected && _connected.Add(conn))
            _events.Add(new(TransportEventKind.Connected, conn));
        else if (state is StateClosedByPeer or StateProblemLocally)
        {
            Forget(h, conn);
            Close(h, null);
            _events.Add(new(TransportEventKind.Disconnected, conn, Reason: state == StateClosedByPeer
                ? (string.IsNullOrEmpty(debug) ? "closed by peer" : debug)
                : "connection problem: " + debug));
        }
    }

    void Forget(uint h, int conn) { _hToId.Remove(h); _idToH.Remove(conn); _connected.Remove(conn); _remoteSid.Remove(conn); }

    public string? PeerIdentity(int conn) => _remoteSid.TryGetValue(conn, out var sid) ? "steam:" + sid : null;

    void Close(uint h, string? reason)
    {
        fixed (byte* r = U8(reason ?? "")) SteamAPI_ISteamNetworkingSockets_CloseConnection(_steam.Sockets, h, 1000, r, true);
    }

    public void Send(int conn, ReadOnlySpan<byte> data, Channel channel)
    {
        if (!_idToH.TryGetValue(conn, out var h)) return;
        fixed (byte* d = data)
            SteamAPI_ISteamNetworkingSockets_SendMessageToConnection(_steam.Sockets, h, d, (uint)data.Length,
                channel == Channel.Reliable ? SendReliableNoNagle : SendUnreliableNoNagle, null);
    }

    public void Disconnect(int conn, string reason)
    {
        if (!_idToH.TryGetValue(conn, out var h)) return;
        Forget(h, conn);
        Close(h, reason);
    }

    public IReadOnlyList<TransportEvent> Poll(double nowMs)
    {
        // Steam callbacks were pumped by the owner (SteamClient.RunCallbacks) before this call; they filled _events.
        var result = new List<TransportEvent>(_events);
        _events.Clear();
        int n;
        while ((n = SteamAPI_ISteamNetworkingSockets_ReceiveMessagesOnPollGroup(_steam.Sockets, _pollGroup, _msgs, 64)) > 0)
        {
            for (int i = 0; i < n; i++)
            {
                byte* m = (byte*)_msgs[i];
                // SteamNetworkingMessage_t: pData@0, cbSize@8, conn@12, ..., flags@(see below)
                nint data = *(nint*)m; int size = *(int*)(m + 8); uint h = *(uint*)(m + 12);
                if (_hToId.TryGetValue(h, out var conn))
                {
                    var bytes = new byte[size];
                    new ReadOnlySpan<byte>((void*)data, size).CopyTo(bytes);
                    result.Add(new(TransportEventKind.Data, conn, bytes));
                }
                SteamAPI_SteamNetworkingMessage_t_Release(_msgs[i]);
            }
            if (n < 64) break;
        }
        return result;
    }

    public ConnectionStats Stats(int conn)
    {
        if (!_idToH.TryGetValue(conn, out var h)) return default;
        ConnRealTimeStatus s;
        return SteamAPI_ISteamNetworkingSockets_GetConnectionRealTimeStatus(_steam.Sockets, h, &s, 0, null) == 1
            ? new(s.Ping, (1 - s.QualityLocal) * 100, 0, 0) : default;
    }

    public void Dispose()
    {
        foreach (var h in _hToId.Keys.ToList()) Close(h, "shutdown");
        _hToId.Clear(); _idToH.Clear();
        if (_listen != 0) SteamAPI_ISteamNetworkingSockets_CloseListenSocket(_steam.Sockets, _listen);
        _steam.Callback -= OnCallback;
        System.Runtime.InteropServices.NativeMemory.Free(_msgs);
    }
}
