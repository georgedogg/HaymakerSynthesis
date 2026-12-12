namespace HaymakerMP.Core;

public enum Channel : byte { Unreliable = 0, Reliable = 1 }

public enum TransportEventKind { Connected, Disconnected, Data }

public readonly record struct TransportEvent(TransportEventKind Kind, int Conn, byte[]? Data = null, Channel Channel = Channel.Unreliable, string? Reason = null);

public record struct ConnectionStats(double RttMs, double LossPercent, long BytesSent, long BytesReceived);

/// <summary>
/// Message transport between host and clients. Poll-driven and single-threaded by design:
/// the sidecar calls <see cref="Poll"/> from its own network thread, never from the game.
/// Implementations: <see cref="UdpTransport"/> (LAN / direct IP) and the Steam P2P transport.
/// </summary>
public interface ITransport : IDisposable
{
    /// <summary>Start accepting connections (host).</summary>
    void Listen();
    /// <summary>Begin connecting to a host; completion is reported as a Connected event. Returns the conn id.</summary>
    int Connect(string address);
    void Send(int conn, ReadOnlySpan<byte> data, Channel channel);
    void Disconnect(int conn, string reason);
    /// <summary>Process I/O and timers; returns everything that happened since the last call.</summary>
    IReadOnlyList<TransportEvent> Poll(double nowMs);
    ConnectionStats Stats(int conn);
    /// <summary>Who is on the other end: "steam:&lt;id&gt;" (verified by Steam) or "udp:&lt;ip:port&gt;" (unverified). Null if unknown.</summary>
    string? PeerIdentity(int conn) => null;
}
