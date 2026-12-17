using System.Net;
using System.Net.Sockets;

namespace HaymakerMP.Core;

/// <summary>
/// UDP transport for LAN and direct-IP play. One socket; per-peer reliable-ordered channel
/// (per-message ack + retransmit, in-order delivery) and an unreliable channel.
/// Internet play through NAT should use the Steam transport (relay), not this one.
/// </summary>
public sealed class UdpTransport : ITransport
{
    const ushort Magic = 0x4D48; // "HM"
    const ushort ProtocolVersion = 1;
    enum Pkt : byte { Connect = 1, Accept = 2, Unrel = 4, Rel = 5, Ack = 6, Ping = 7, Pong = 8, Bye = 9 }

    public int TimeoutMs { get; set; } = 10_000;
    public int ConnectTimeoutMs { get; set; } = 6_000;
    public int MaxPeers { get; set; } = 16;
    /// <summary>Reliable messages further ahead of the next expected one are not buffered (bounds memory per peer).</summary>
    const int ReceiveWindow = 1024;
    /// <summary>Test hooks: drop this % of outgoing datagrams / delay them.</summary>
    public double SimulatedLossPercent { get; set; }
    public int SimulatedLatencyMs { get; set; }

    readonly Socket _sock;
    readonly Random _rng = new();
    readonly Dictionary<int, Peer> _peers = new();
    readonly Dictionary<EndPoint, Peer> _byEp = new();
    readonly List<TransportEvent> _events = new();
    readonly List<(double at, byte[] data, EndPoint ep)> _delayed = new();
    readonly byte[] _rx = new byte[65536];                   // max UDP payload: an oversized datagram must not stall the receive loop
    bool _listening;
    int _nextId = 1;
    double _now;

    public int LocalPort => ((IPEndPoint)_sock.LocalEndPoint!).Port;

    public UdpTransport(int port = 0)
    {
        _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
        // Windows: stop ICMP "port unreachable" from surfacing as receive errors.
        if (OperatingSystem.IsWindows()) _sock.IOControl(unchecked((int)0x9800000C), new byte[4], null);
        _sock.Bind(new IPEndPoint(IPAddress.Any, port));
    }

    sealed class Peer
    {
        public int Id; public EndPoint Ep = null!; public uint Token; public uint Nonce;
        public bool Connected; public bool Outgoing;
        public double Created, LastRecv, LastSend, LastPing, LastConnectTry;
        public ushort NextRelSeq, ExpectSeq;
        public readonly Dictionary<ushort, (byte[] pkt, double first, double last, int tries)> Unacked = new();
        public readonly Dictionary<ushort, byte[]> OutOfOrder = new();
        public double Rtt = 100, RttVar = 50; public bool HasRtt;
        public long Sent, Retransmits, BytesSent, BytesRecv;
        /// <summary>RFC 6298 retransmission timeout (before per-packet backoff).</summary>
        public double Rto => Math.Clamp(Rtt + 4 * RttVar, 40, 600);
        public void RttSample(double ms)
        {
            if (ms < 0 || ms > 5000) return;
            if (!HasRtt) { Rtt = ms; RttVar = ms / 2; HasRtt = true; return; }
            RttVar = RttVar * 0.75 + Math.Abs(Rtt - ms) * 0.25;
            Rtt = Rtt * 0.875 + ms * 0.125;
        }
    }

    public void Listen() => _listening = true;

    public int Connect(string address)
    {
        var ep = ParseEndPoint(address);
        var p = new Peer { Id = _nextId++, Ep = ep, Nonce = (uint)_rng.Next(1, int.MaxValue), Outgoing = true, Created = _now, LastRecv = _now };
        _peers[p.Id] = p; _byEp[ep] = p;
        SendConnect(p);
        return p.Id;
    }

    public static IPEndPoint ParseEndPoint(string address)
    {
        int i = address.LastIndexOf(':');
        if (i <= 0) throw new FormatException($"expected host:port, got '{address}'");
        var host = address[..i]; var port = int.Parse(address[(i + 1)..]);
        if (!IPAddress.TryParse(host, out var ip))
            ip = Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        return new IPEndPoint(ip, port);
    }

    public void Send(int conn, ReadOnlySpan<byte> data, Channel channel)
    {
        if (!_peers.TryGetValue(conn, out var p) || !p.Connected) return;
        var w = Header(channel == Channel.Reliable ? Pkt.Rel : Pkt.Unrel, p.Token);
        if (channel == Channel.Reliable)
        {
            ushort seq = p.NextRelSeq++;
            w.U16(seq); w.Bytes(data);
            var pkt = w.ToArray();
            p.Unacked[seq] = (pkt, _now, _now, 0);
            Raw(p, pkt);
        }
        else { w.Bytes(data); Raw(p, w.ToArray()); }
    }

    public void Disconnect(int conn, string reason)
    {
        if (!_peers.TryGetValue(conn, out var p)) return;
        var w = Header(Pkt.Bye, p.Token); w.Str(reason, 128);
        var pkt = w.ToArray();
        for (int i = 0; i < 3; i++) RawNow(pkt, p.Ep); // best effort, unreliable
        Drop(p, reason, notify: false);
    }

    public string? PeerIdentity(int conn) => _peers.TryGetValue(conn, out var p) ? "udp:" + p.Ep : null;

    public ConnectionStats Stats(int conn) => _peers.TryGetValue(conn, out var p)
        ? new(p.Rtt, p.Sent == 0 ? 0 : 100.0 * p.Retransmits / p.Sent, p.BytesSent, p.BytesRecv)
        : default;

    public IReadOnlyList<TransportEvent> Poll(double nowMs)
    {
        _now = nowMs;
        _events.Clear();
        FlushDelayed();
        while (true)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try
            {
                if (_sock.Available == 0) break;
                n = _sock.ReceiveFrom(_rx, ref from);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset) { continue; }
            catch (SocketException) { break; }
            try { Handle(_rx.AsSpan(0, n), from); }
            catch (WireException) { /* malformed datagram: ignore */ }
        }
        Timers();
        return _events.ToArray();
    }

    void Handle(ReadOnlySpan<byte> d, EndPoint from)
    {
        var r = new WireReader(d);
        if (r.U16() != Magic) return;
        var type = (Pkt)r.U8();
        uint token = r.U32();
        _byEp.TryGetValue(from, out var p);

        if (type == Pkt.Connect)
        {
            uint nonce = r.U32(); ushort ver = r.U16();
            if (!_listening || ver != ProtocolVersion) return;
            if (p == null)
            {
                if (_peers.Count >= MaxPeers) return;
                p = new Peer { Id = _nextId++, Ep = from, Nonce = nonce, Token = (uint)_rng.Next(1, int.MaxValue), Connected = true, Created = _now, LastRecv = _now };
                _peers[p.Id] = p; _byEp[from] = p;
                _events.Add(new(TransportEventKind.Connected, p.Id));
            }
            if (p.Nonce != nonce) return; // different client reusing the endpoint before timeout
            var w = Header(Pkt.Accept, 0); w.U32(nonce); w.U32(p.Token);
            Raw(p, w.ToArray());
            return;
        }
        if (p == null) return;

        if (type == Pkt.Accept)
        {
            uint nonce = r.U32(); uint tok = r.U32();
            if (!p.Outgoing || nonce != p.Nonce || p.Connected) return;
            p.Token = tok; p.Connected = true; p.LastRecv = _now;
            _events.Add(new(TransportEventKind.Connected, p.Id));
            return;
        }
        if (token != p.Token || !p.Connected) return;
        p.LastRecv = _now; p.BytesRecv += d.Length;

        switch (type)
        {
            case Pkt.Unrel:
                _events.Add(new(TransportEventKind.Data, p.Id, r.Bytes(r.Remaining).ToArray(), Channel.Unreliable));
                break;
            case Pkt.Rel:
            {
                ushort seq = r.U16();
                short ahead = (short)(seq - p.ExpectSeq);
                if (ahead >= ReceiveWindow) break;                      // too far ahead: no ack, so the sender retransmits it later
                var ack = Header(Pkt.Ack, p.Token); ack.U16(seq); Raw(p, ack.ToArray());   // also re-ack duplicates (their ack was lost)
                if (ahead < 0) break;                                   // duplicate
                var payload = r.Bytes(r.Remaining).ToArray();
                if (ahead > 0) { p.OutOfOrder.TryAdd(seq, payload); break; }
                Deliver(p, payload);
                while (p.OutOfOrder.Remove(p.ExpectSeq, out var next)) Deliver(p, next);
                break;
            }
            case Pkt.Ack:
            {
                ushort seq = r.U16();
                if (p.Unacked.Remove(seq, out var u) && u.tries == 0)
                    p.RttSample(_now - u.first);                         // Karn: only un-retransmitted samples
                break;
            }
            case Pkt.Ping:
            { var w = Header(Pkt.Pong, p.Token); w.U32(r.U32()); Raw(p, w.ToArray()); break; }
            case Pkt.Pong:
            {
                p.RttSample(unchecked((uint)_now - r.U32()));
                break;
            }
            case Pkt.Bye:
                Drop(p, "remote: " + r.Str(), notify: true);
                break;
        }
    }

    void Deliver(Peer p, byte[] payload)
    {
        p.ExpectSeq++;
        _events.Add(new(TransportEventKind.Data, p.Id, payload, Channel.Reliable));
    }

    void Timers()
    {
        foreach (var p in _peers.Values.ToArray())
        {
            if (!p.Connected)
            {
                if (_now - p.Created > ConnectTimeoutMs) { Drop(p, "connect timeout", true); continue; }
                if (_now - p.LastConnectTry > 250) SendConnect(p);
                continue;
            }
            if (_now - p.LastRecv > TimeoutMs) { Drop(p, "timed out", true); continue; }
            double rto = p.Rto;
            foreach (var (seq, u) in p.Unacked.ToArray())
            {
                if (_now - u.first > TimeoutMs) { Drop(p, "reliable delivery failed", true); goto next; }
                // Gentle linear backoff (1x, 1.5x, 2x, ... capped 3x): a lossy link isn't flooded with copies, but a
                // twice-lost hit claim still arrives within a few hundred ms (exponential backoff made it seconds).
                if (_now - u.last > rto * Math.Min(1 + 0.5 * u.tries, 3))
                { p.Unacked[seq] = (u.pkt, u.first, _now, u.tries + 1); p.Retransmits++; Raw(p, u.pkt); }
            }
            if (_now - p.LastPing > 1000)
            {
                p.LastPing = _now;
                var w = Header(Pkt.Ping, p.Token); w.U32((uint)_now); Raw(p, w.ToArray());
            }
            next:;
        }
    }

    void SendConnect(Peer p)
    {
        p.LastConnectTry = _now;
        var w = Header(Pkt.Connect, 0); w.U32(p.Nonce); w.U16(ProtocolVersion);
        Raw(p, w.ToArray());
    }

    void Drop(Peer p, string reason, bool notify)
    {
        _peers.Remove(p.Id); _byEp.Remove(p.Ep);
        if (notify) _events.Add(new(TransportEventKind.Disconnected, p.Id, Reason: reason));
    }

    static WireWriter Header(Pkt t, uint token)
    {
        var w = new WireWriter(64); w.U16(Magic); w.U8((byte)t); w.U32(token); return w;
    }

    void Raw(Peer p, byte[] pkt)
    {
        p.LastSend = _now; p.Sent++; p.BytesSent += pkt.Length;
        if (SimulatedLossPercent > 0 && _rng.NextDouble() * 100 < SimulatedLossPercent) return;
        if (SimulatedLatencyMs > 0) { _delayed.Add((_now + SimulatedLatencyMs, pkt, p.Ep)); return; }
        RawNow(pkt, p.Ep);
    }

    void FlushDelayed()
    {
        for (int i = 0; i < _delayed.Count;)
        {
            if (_delayed[i].at <= _now) { RawNow(_delayed[i].data, _delayed[i].ep); _delayed.RemoveAt(i); }
            else i++;
        }
    }

    void RawNow(byte[] pkt, EndPoint ep)
    {
        try { _sock.SendTo(pkt, ep); } catch (SocketException) { }
    }

    public void Dispose() => _sock.Dispose();
}
