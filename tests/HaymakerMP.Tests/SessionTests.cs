using System.Numerics;
using HaymakerMP.Core;

namespace HaymakerMP.Tests;

/// <summary>End-to-end over real UDP sockets on loopback: one host and several clients in one process.</summary>
[Collection("udp")]
public class SessionTests
{
    static GameSession NewHost(out UdpTransport t, string? password = null, int max = 4)
    {
        t = new UdpTransport(0);
        return GameSession.Host(t, new ServerSettings { Name = "Test Server", MaxPlayers = max }, "HostPlayer", password);
    }

    static GameSession NewClient(UdpTransport host, string name, string? password = null, double loss = 0, int latency = 0)
    {
        var t = new UdpTransport(0) { SimulatedLossPercent = loss, SimulatedLatencyMs = latency };
        return GameSession.Join(t, $"127.0.0.1:{host.LocalPort}", name, password, "Test Server");
    }

    static List<SessionEvent> Pump(IEnumerable<GameSession> sessions, int ms, Func<bool>? until = null)
    {
        var events = new List<SessionEvent>();
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            foreach (var s in sessions)
            {
                s.Update();
                while (s.TryDequeue(out var e)) events.Add(e);
            }
            if (until != null && until()) break;
            Thread.Sleep(2);
        }
        return events;
    }

    static PlayerPose PoseAt(Vector3 root, Vector3? rightHand = null, Vector3? rightVel = null) => new()
    {
        RootPosition = root,
        Head = new(root + new Vector3(0, 0, 170), Quaternion.Identity),
        LeftHand = new(root + new Vector3(20, 25, 120), Quaternion.Identity),
        RightHand = new(rightHand ?? root + new Vector3(20, -25, 120), Quaternion.Identity),
        RightHandVelocity = rightVel ?? Vector3.Zero,
    };

    [Fact]
    public void ClientsJoinSeeEachOtherAndLeave()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        using var b = NewClient(ht, "Bob");
        var all = new[] { host, a, b };
        Pump(all, 3000, () => a.IsActive && b.IsActive && host.Players.Count == 3 && a.Players.Count == 3 && b.Players.Count == 3);
        Assert.True(a.IsActive && b.IsActive);
        Assert.Equal(3, host.Players.Count);
        Assert.Equal(3, b.Players.Count);
        Assert.Contains(a.Players.Values, p => p.Name == "Bob");
        Assert.Contains(b.Players.Values, p => p.Name == "HostPlayer");
        Assert.NotEqual(a.LocalId, b.LocalId);

        // Poses flow host<->clients and client->client (relayed by the host).
        host.SetLocalPose(PoseAt(new Vector3(0, 0, 0)));
        a.SetLocalPose(PoseAt(new Vector3(500, 0, 0)));
        b.SetLocalPose(PoseAt(new Vector3(-500, 0, 0)));
        Pump(all, 600);
        var bSeesA = b.RemotePoses().Single(x => x.player.Id == a.LocalId).pose;
        Assert.InRange(bSeesA.RootPosition.X, 499f, 501f);
        var aSeesHost = a.RemotePoses().Single(x => x.player.Id == 0).pose;
        Assert.InRange(aSeesHost.RootPosition.X, -1f, 1f);
        Assert.Equal(2, host.RemotePoses().Count());

        a.Leave();
        var ev = Pump(all, 1500, () => host.Players.Count == 2 && b.Players.Count == 2);
        Assert.Equal(2, host.Players.Count);
        Assert.Equal(2, b.Players.Count);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.PlayerLeft);
    }

    [Fact]
    public void RejectsWrongPasswordFullServerAndAcceptsCorrectPassword()
    {
        using var host = NewHost(out var ht, password: "hunter2", max: 2);
        using var bad = NewClient(ht, "Mallory", password: "nope");
        var ev = Pump(new[] { host, bad }, 2500);
        Assert.False(bad.IsActive);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.Rejected && e.Text == "Wrong password.");

        using var good = NewClient(ht, "Alice", password: "hunter2");
        Pump(new[] { host, good }, 3000, () => good.IsActive);
        Assert.True(good.IsActive);

        using var late = NewClient(ht, "Carol", password: "hunter2");
        var lateEv = Pump(new[] { host, good, late }, 2000);
        Assert.False(late.IsActive);
        Assert.Contains(lateEv, e => e.Kind == SessionEventKind.Rejected && e.Text == "Server is full.");
    }

    [Fact]
    public void HostStopsAndClientsAreToldWhy()
    {
        var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        Pump(new[] { host, a }, 3000, () => a.IsActive);
        host.Dispose();
        var ev = Pump(new[] { a }, 1500, () => !a.IsActive);
        Assert.False(a.IsActive);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.Disconnected && e.Text!.Contains("Host closed the server"));
    }

    [Fact]
    public void PunchOverNetworkWithPacketLossAppliesDamageExactlyOnce()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice", loss: 25, latency: 40);
        using var b = NewClient(ht, "Bob", loss: 25, latency: 40);
        var all = new[] { host, a, b };
        Pump(all, 6000, () => a.IsActive && b.IsActive && host.Players.Count == 3 && a.Players.Count == 3);
        Assert.True(a.IsActive && b.IsActive);

        // Bob stands at x=60; Alice's right hand moves to Bob's face at 900 cm/s.
        var bobRoot = new Vector3(60, 0, 0);
        var fist = new Vector3(52, 0, 160);
        b.SetLocalPose(PoseAt(bobRoot));
        a.SetLocalPose(PoseAt(Vector3.Zero, rightHand: fist, rightVel: new Vector3(900, 0, 0)));
        Pump(all, 1200);
        var bobAsSeenByAlice = a.RemotePoses().Single(x => x.player.Id == b.LocalId).pose;

        // The game on Alice's PC detects contact and claims the hit (twice, as a buggy/looping client might).
        var claim = new HitClaim { TargetId = b.LocalId, Limb = Limb.RightHand, Zone = HitZone.Head, ImpactPoint = fist, ImpactVelocity = new Vector3(900, 0, 0), TargetTimeMs = bobAsSeenByAlice.TimeMs };
        a.SubmitHit(claim);
        a.SubmitHit(new HitClaim { TargetId = claim.TargetId, Limb = claim.Limb, Zone = claim.Zone, ImpactPoint = fist, ImpactVelocity = claim.ImpactVelocity, TargetTimeMs = claim.TargetTimeMs });
        var ev = Pump(all, 4000, () => b.Players[b.LocalId].Health < 100 && a.Players[b.LocalId].Health < 100);

        float hostHp = host.Players[b.LocalId].Health;
        Assert.True(hostHp < 100, "host did not apply damage");
        Assert.Equal(hostHp, b.Players[b.LocalId].Health);   // victim got the authoritative value
        Assert.Equal(hostHp, a.Players[b.LocalId].Health);   // attacker too
        // Second claim was within the limb cooldown: one damage event per session (host, Alice, Bob) = 3 total.
        ev.AddRange(Pump(all, 800));
        Assert.Equal(3, ev.Count(e => e.Kind == SessionEventKind.Damage && e.Damage!.TargetId == b.LocalId));
        Assert.Equal(hostHp, host.Players[b.LocalId].Health);
    }

    [Fact]
    public void ClientCannotSetHealthOrDamageWithoutValidPose()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Cheater");
        using var b = NewClient(ht, "Victim");
        var all = new[] { host, a, b };
        Pump(all, 3000, () => a.IsActive && b.IsActive && a.Players.Count == 3);
        b.SetLocalPose(PoseAt(new Vector3(1000, 0, 0)));
        a.SetLocalPose(PoseAt(Vector3.Zero));                     // hands nowhere near the victim
        Pump(all, 500);
        a.SubmitHit(new HitClaim { TargetId = b.LocalId, Limb = Limb.RightHand, ImpactPoint = new Vector3(1000, 0, 165), ImpactVelocity = new Vector3(900, 0, 0) });
        Pump(all, 800);
        Assert.Equal(100, host.Players[b.LocalId].Health);
        Assert.Equal(100, b.Players[b.LocalId].Health);
    }
}
