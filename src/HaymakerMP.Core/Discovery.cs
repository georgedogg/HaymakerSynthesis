using System.Net;
using System.Net.Sockets;

namespace HaymakerMP.Core;

public enum ServerSource { Lan, Steam, Direct, Friends }

/// <summary>One row of the server browser.</summary>
public sealed record ServerInfo
{
    public string Name { get; init; } = "";
    public string HostName { get; init; } = "";
    public int Players { get; init; }
    public int MaxPlayers { get; init; }
    public string Map { get; init; } = "";
    public string Mode { get; init; } = "";
    public bool HasPassword { get; init; }
    public string Version { get; init; } = "";
    public string Address { get; init; } = "";    // "ip:port" for LAN/direct, "steam:<lobbyId>" for Steam
    public int PingMs { get; init; } = -1;
    public ServerSource Source { get; init; }
    public ServerVisibility Visibility { get; init; }
    public string FriendName { get; init; } = "";  // Friends source: which friend is in it
    public bool Compatible => Version == ModInfo.Version;
    public bool Full => Players >= MaxPlayers;

    public static ServerInfo From(ServerSettings s, int players, string address, ServerSource src) => new()
    {
        Name = s.Name, HostName = s.HostName, Players = players, MaxPlayers = s.MaxPlayers, Map = s.Map, Mode = s.Mode,
        HasPassword = s.HasPassword, Version = s.Version, Address = address, Source = src, Visibility = s.Visibility,
    };
}

/// <summary>Where servers are announced and found (LAN broadcast, Steam lobbies).</summary>
public interface IServerDirectory : IDisposable
{
    /// <summary>Host side: advertise (or update) this server. Call again whenever player count/map changes.</summary>
    void Publish(ServerInfo info);
    void Unpublish();
    /// <summary>Browser side: start a fresh query. Results accumulate in <see cref="Servers"/>.</summary>
    void Refresh();
    void Poll(double nowMs);
    IReadOnlyList<ServerInfo> Servers { get; }
}

/// <summary>
/// LAN discovery: browsers broadcast a query on UDP <see cref="DiscoveryPort"/>; hosts answer with their info.
/// Ping is measured from the query/response round trip. Entries not re-confirmed within 6 s disappear.
/// </summary>
public sealed class LanDiscovery : IServerDirectory
{
    public const int DiscoveryPort = 27777;
    const uint QueryMagic = 0x51504D48, ReplyMagic = 0x52504D48; // "HMPQ" / "HMPR"

    readonly Socket? _hostSock;      // bound to DiscoveryPort while hosting
    readonly Socket _browseSock;     // ephemeral port for queries
    readonly Dictionary<string, (ServerInfo info, double seen)> _found = new();
    readonly byte[] _rx = new byte[1500];
    ServerInfo? _published;
    double _now, _queryAt, _lastAutoRefresh;
    uint _queryId;

    public int GamePort { get; set; }
    public IReadOnlyList<ServerInfo> Servers => _found.Values.Select(v => v.info).OrderBy(s => s.PingMs).ToList();

    public LanDiscovery(bool hosting)
    {
        _browseSock = NewSock(0);
        _browseSock.EnableBroadcast = true;
        if (hosting) _hostSock = NewSock(DiscoveryPort);
    }

    static Socket NewSock(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        if (OperatingSystem.IsWindows()) s.IOControl(unchecked((int)0x9800000C), new byte[4], null);
        s.Bind(new IPEndPoint(IPAddress.Any, port));
        return s;
    }

    public void Publish(ServerInfo info) => _published = info;
    public void Unpublish() => _published = null;

    public void Refresh()
    {
        _queryId++;
        _queryAt = _now;
        var w = new WireWriter(16); w.U32(QueryMagic); w.U32(_queryId);
        foreach (var bc in BroadcastAddresses())
            try { _browseSock.SendTo(w.ToArray(), new IPEndPoint(bc, DiscoveryPort)); } catch (SocketException) { }
    }

    public void Poll(double nowMs)
    {
        _now = nowMs;
        if (nowMs - _lastAutoRefresh > 3000) { _lastAutoRefresh = nowMs; Refresh(); }  // keeps the list live
        if (_hostSock != null) Drain(_hostSock, HandleQuery);
        Drain(_browseSock, HandleReply);
        foreach (var k in _found.Where(kv => nowMs - kv.Value.seen > 6000).Select(kv => kv.Key).ToList()) _found.Remove(k);
    }

    void Drain(Socket s, Action<ReadOnlySpan<byte>, IPEndPoint> handler)
    {
        while (true)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try { if (s.Available == 0) return; n = s.ReceiveFrom(_rx, ref from); }
            catch (SocketException) { return; }
            try { handler(_rx.AsSpan(0, n), (IPEndPoint)from); } catch (WireException) { }
        }
    }

    void HandleQuery(ReadOnlySpan<byte> d, IPEndPoint from)
    {
        var r = new WireReader(d);
        if (r.U32() != QueryMagic || _published == null) return;
        uint qid = r.U32();
        var i = _published;
        var w = new WireWriter(); w.U32(ReplyMagic); w.U32(qid); w.U16((ushort)GamePort);
        w.Str(i.Name, 64); w.Str(i.HostName, 64); w.U8((byte)i.Players); w.U8((byte)i.MaxPlayers);
        w.Str(i.Map, 64); w.Str(i.Mode, 32); w.Bool(i.HasPassword); w.Str(i.Version, 16);
        try { _hostSock!.SendTo(w.ToArray(), from); } catch (SocketException) { }
    }

    void HandleReply(ReadOnlySpan<byte> d, IPEndPoint from)
    {
        var r = new WireReader(d);
        if (r.U32() != ReplyMagic) return;
        uint qid = r.U32(); int port = r.U16();
        var info = new ServerInfo
        {
            Name = r.Str(), HostName = r.Str(), Players = r.U8(), MaxPlayers = r.U8(), Map = r.Str(), Mode = r.Str(),
            HasPassword = r.Bool(), Version = r.Str(), Address = $"{from.Address}:{port}", Source = ServerSource.Lan,
            PingMs = qid == _queryId ? (int)(_now - _queryAt) : -1,
        };
        if (info.PingMs < 0 && _found.TryGetValue(info.Address, out var old)) info = info with { PingMs = old.info.PingMs };
        _found[info.Address] = (info, _now);
    }

    static IEnumerable<IPAddress> BroadcastAddresses()
    {
        yield return IPAddress.Broadcast;
        yield return IPAddress.Loopback;      // same-PC testing
        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var ip = ua.Address.GetAddressBytes(); var m = ua.IPv4Mask.GetAddressBytes();
                var b = new byte[4];
                for (int k = 0; k < 4; k++) b[k] = (byte)(ip[k] | ~m[k]);
                yield return new IPAddress(b);
            }
        }
    }

    public void Dispose() { _hostSock?.Dispose(); _browseSock.Dispose(); }
}
