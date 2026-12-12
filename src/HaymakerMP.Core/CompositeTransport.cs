namespace HaymakerMP.Core;

/// <summary>
/// Lets one host accept LAN/direct-IP (UDP) and Steam P2P players at the same time.
/// Connection ids are remapped as (index &lt;&lt; 24) | innerId. Addresses starting with "steam:" go to
/// the transport registered under that prefix; everything else goes to the default (first) one.
/// </summary>
public sealed class CompositeTransport : ITransport
{
    readonly List<(string prefix, ITransport t)> _inner = new();
    readonly List<TransportEvent> _events = new();

    public CompositeTransport Add(string prefix, ITransport t) { _inner.Add((prefix, t)); return this; }
    public T? Get<T>() where T : class, ITransport => _inner.Select(x => x.t).OfType<T>().FirstOrDefault();

    static int Wrap(int idx, int conn) => (idx << 24) | (conn & 0xFFFFFF);
    (ITransport t, int conn) Unwrap(int c) => (_inner[c >> 24].t, c & 0xFFFFFF);

    public void Listen() { foreach (var (_, t) in _inner) t.Listen(); }

    public int Connect(string address)
    {
        for (int i = 0; i < _inner.Count; i++)
            if (_inner[i].prefix.Length > 0 && address.StartsWith(_inner[i].prefix, StringComparison.OrdinalIgnoreCase))
                return Wrap(i, _inner[i].t.Connect(address));
        int d = _inner.FindIndex(x => x.prefix.Length == 0);
        if (d < 0) throw new ArgumentException($"No transport for address '{address}'.");
        return Wrap(d, _inner[d].t.Connect(address));
    }

    public void Send(int conn, ReadOnlySpan<byte> data, Channel channel) { var (t, c) = Unwrap(conn); t.Send(c, data, channel); }
    public void Disconnect(int conn, string reason) { var (t, c) = Unwrap(conn); t.Disconnect(c, reason); }
    public ConnectionStats Stats(int conn) { var (t, c) = Unwrap(conn); return t.Stats(c); }
    public string? PeerIdentity(int conn) { var (t, c) = Unwrap(conn); return t.PeerIdentity(c); }

    public IReadOnlyList<TransportEvent> Poll(double nowMs)
    {
        _events.Clear();
        for (int i = 0; i < _inner.Count; i++)
            foreach (var e in _inner[i].t.Poll(nowMs))
                _events.Add(e with { Conn = Wrap(i, e.Conn) });
        return _events;
    }

    public void Dispose() { foreach (var (_, t) in _inner) t.Dispose(); }
}
