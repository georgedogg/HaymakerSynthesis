using System.Numerics;
using HaymakerMP.Core;

namespace HaymakerMP.Tests;

/// <summary>MMA rules (pure logic) and an MMA fight over real UDP; server visibility settings and admission.</summary>
[Collection("udp")]
public class MmaTests
{
    static MmaMatch NewMatch(params byte[] players)
    {
        var m = new MmaMatch { IntroMs = 1000, BreakMs = 1000, ResultMs = 1000, Rounds = 3, RoundMs = 10_000, NameOf = id => "P" + id };
        foreach (var p in players) m.AddPlayer(p);
        return m;
    }

    [Fact]
    public void FightStartsWithTwoPlayersInOppositeCorners()
    {
        var m = NewMatch(0);
        Assert.Equal(MatchPhase.Waiting, m.Tick(0).Changed ? m.State.Phase : m.State.Phase);
        m.AddPlayer(1); m.AddPlayer(2);
        var a = m.Tick(10);
        Assert.Equal(MatchPhase.Intro, m.State.Phase);
        Assert.Equal((byte)0, m.State.Red); Assert.Equal((byte)1, m.State.Blue);
        Assert.Contains((0, Corner.Red), a.Teleport.Select(t => ((int)t.id, t.corner)));
        Assert.Contains((1, Corner.Blue), a.Teleport.Select(t => ((int)t.id, t.corner)));
        Assert.Contains((2, Corner.Spectator), a.Teleport.Select(t => ((int)t.id, t.corner)));
        Assert.All(a.Heal, h => Assert.Equal(100f, h.health));
        // Nobody can hit during the intro; then only the two fighters, only each other.
        Assert.False(m.CanHit(0, 1));
        m.Tick(1100);
        Assert.Equal(MatchPhase.Fighting, m.State.Phase);
        Assert.True(m.CanHit(0, 1)); Assert.True(m.CanHit(1, 0));
        Assert.False(m.CanHit(2, 0)); Assert.False(m.CanHit(0, 2)); Assert.False(m.CanHit(0, 0));
    }

    [Fact]
    public void KnockoutEndsTheFightWinnerStaysLoserQueues()
    {
        var m = NewMatch(0, 1, 2);
        m.Tick(0); m.Tick(1000);                 // intro -> round 1
        var a = new MatchActions();
        m.OnKnockout(1, 0, 4500, a);             // blue knocks out red at 0:03.5
        Assert.Equal(MatchPhase.Result, m.State.Phase);
        Assert.Equal("P1 wins by KO (R1 0:03)", m.State.Result);
        Assert.Equal(1, m.State.Wins[1]);
        Assert.Equal(new byte[] { 1, 2, 0 }, m.Queue.ToArray());
        Assert.DoesNotContain(a.Heal, h => h.id == 0);                 // stays down through the result
        var next = m.Tick(5600);                 // result over -> next fight: winner vs next in line
        Assert.Contains(next.Heal, h => h.id == 0 && h.health == 100f); // ...and gets up for it
        Assert.Equal(MatchPhase.Intro, m.State.Phase);
        Assert.Equal((byte)1, m.State.Red); Assert.Equal((byte)2, m.State.Blue);
    }

    [Fact]
    public void JudgesScoreRoundsByDamageAndBreaksRecoverHealth()
    {
        var m = NewMatch(0, 1);
        m.Tick(0); m.Tick(1000);                 // round 1
        m.OnDamage(0, 30); m.OnDamage(1, 10);
        var br = m.Tick(11_100);                 // round 1 over -> break
        Assert.Equal(MatchPhase.RoundBreak, m.State.Phase);
        Assert.Equal(1, m.State.RedRounds);
        Assert.Contains(br.Heal, h => h.id == 0 && h.health == -25f);     // +25 (relative)
        m.Tick(12_200);                          // round 2
        Assert.Equal(2, m.State.Round);
        Assert.Equal(MatchPhase.Fighting, m.State.Phase);
        m.OnDamage(1, 50);
        m.Tick(22_300); m.Tick(23_400);          // round 2 to blue, round 3 starts
        m.OnDamage(0, 5); m.OnDamage(1, 5);      // even round
        m.Tick(33_500);
        Assert.Equal(MatchPhase.Result, m.State.Phase);
        // 1-1 on rounds (round 3 even): blue landed more in total (65 vs 35).
        Assert.Equal("P1 wins on points (1-1)", m.State.Result);
    }

    [Fact]
    public void EvenFightIsADrawAndLeavingFighterLoses()
    {
        var m = NewMatch(0, 1);
        m.Rounds = 1;
        m.Tick(0); m.Tick(1000);
        m.OnDamage(0, 20); m.OnDamage(1, 20);
        m.Tick(11_100);
        Assert.StartsWith("Draw", m.State.Result);

        var m2 = NewMatch(0, 1, 2);
        m2.Tick(0); m2.Tick(1000);
        var a = new MatchActions();
        m2.RemovePlayer(0, 2000, a);
        Assert.Equal(MatchPhase.Result, m2.State.Phase);
        Assert.Equal("P1 wins: opponent left", m2.State.Result);
        Assert.Equal(new byte[] { 1, 2 }, m2.Queue.ToArray());
    }

    [Fact]
    public void MatchStateWireRoundTrips()
    {
        var m = NewMatch(0, 1, 2);
        m.Tick(0);
        m.State.Result = "P1 wins by KO (R1 0:03)"; m.State.Wins[1] = 3;
        var w = new WireWriter(); m.State.Write(w);
        var r = new WireReader(w.ToArray());
        var back = MatchState.Read(ref r);
        Assert.Equal(MatchPhase.Intro, back.Phase);
        Assert.Equal((byte)0, back.Red); Assert.Equal((byte)1, back.Blue);
        Assert.Equal(m.State.Result, back.Result);
        Assert.Equal(3, back.Wins[1]);
        Assert.Equal(new byte[] { 0, 1, 2 }, back.Queue.ToArray());
    }

    [Fact]
    public void SettingsCarryVisibilityAndMode()
    {
        var s = new ServerSettings { Visibility = ServerVisibility.FriendsOnly, GameMode = GameMode.Mma, MmaRounds = 5, MmaRoundSeconds = 180, AiFighters = true };
        var w = new WireWriter(); s.Write(w);
        var r = new WireReader(w.ToArray());
        var b = ServerSettings.Read(ref r);
        Assert.Equal(ServerVisibility.FriendsOnly, b.Visibility);
        Assert.False(b.IsPublic);
        Assert.Equal(GameMode.Mma, b.GameMode);
        Assert.Equal(5, b.MmaRounds); Assert.Equal(180, b.MmaRoundSeconds); Assert.True(b.AiFighters);
    }

    // ---------------------------------------------------------------- over the network

    static List<SessionEvent> Pump(IEnumerable<GameSession> sessions, int ms, Func<bool>? until = null)
    {
        var events = new List<SessionEvent>();
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            foreach (var s in sessions) { s.Update(); while (s.TryDequeue(out var e)) events.Add(e); }
            if (until != null && until()) break;
            Thread.Sleep(2);
        }
        return events;
    }

    static PlayerPose Pose(Vector3 root, Vector3 rightHand, Vector3 rightVel) => new()
    {
        RootPosition = root,
        Head = new(root + new Vector3(0, 0, 170), Quaternion.Identity),
        LeftHand = new(root + new Vector3(20, 25, 120), Quaternion.Identity),
        RightHand = new(rightHand, Quaternion.Identity),
        RightHandVelocity = rightVel,
    };

    [Fact]
    public void FriendsOnlyServerRefusesPlayersTheAdmissionRuleRejects()
    {
        var ht = new UdpTransport(0);
        using var host = GameSession.Host(ht, new ServerSettings { Name = "Friends", Visibility = ServerVisibility.FriendsOnly }, "Host", null);
        host.Admission = conn => "This server is friends-only.";
        using var c = GameSession.Join(new UdpTransport(0), $"127.0.0.1:{ht.LocalPort}", "Stranger", null, "Friends");
        var ev = Pump(new[] { host, c }, 3000, () => !c.IsActive && host.Players.Count == 1 && false);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.Rejected && e.Text == "This server is friends-only.");
        Assert.Single(host.Players);
    }

    [Fact]
    public void MmaFightOverNetworkSpectatorCantHitKnockoutEndsFight()
    {
        var ht = new UdpTransport(0);
        using var host = GameSession.Host(ht, new ServerSettings { Name = "Cage", MaxPlayers = 4, GameMode = GameMode.Mma, MmaRounds = 3, MmaRoundSeconds = 60 }, "Host", null);
        host.Match!.IntroMs = 300; host.Match.ResultMs = 600;
        using var a = GameSession.Join(new UdpTransport(0), $"127.0.0.1:{ht.LocalPort}", "Alice", null, "Cage");
        var all = new List<GameSession> { host, a };
        var ev = Pump(all, 3000, () => a.IsActive && host.Players.Count == 2);

        // Host (red) and Alice (blue) are told where to stand; the fight starts after the intro.
        ev.AddRange(Pump(all, 2000, () => a.MatchView?.Phase == MatchPhase.Fighting));
        Assert.Equal(MatchPhase.Fighting, a.MatchView!.Phase);
        Assert.Equal((byte)0, a.MatchView.Red); Assert.Equal(a.LocalId, a.MatchView.Blue);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.Teleport && e.PlayerId == a.LocalId && e.ObjId == (uint)Corner.Blue);

        // A third player joins mid-fight: they wait in the queue and their punches don't count.
        using var b = GameSession.Join(new UdpTransport(0), $"127.0.0.1:{ht.LocalPort}", "Bob", null, "Cage");
        all.Add(b);
        Pump(all, 3000, () => b.IsActive && b.MatchView != null);
        Assert.Equal(new byte[] { 0, a.LocalId, b.LocalId }, host.Match.Queue.ToArray());
        var bobRoot = new Vector3(-60, 0, 0);
        for (int i = 0; i < 6; i++)
        {
            b.SetLocalPose(Pose(bobRoot, new Vector3(-8, 0, 170), new Vector3(1200, 0, 0)));
            host.SetLocalPose(Pose(Vector3.Zero, new Vector3(20, -25, 120), Vector3.Zero));
            Pump(all, 30);
        }
        var hostTime = b.RemotePoses().FirstOrDefault(x => x.player.Id == 0).pose?.TimeMs ?? 0;
        b.SubmitHit(new HitClaim { TargetId = 0, Limb = Limb.RightHand, Zone = HitZone.Head, ImpactPoint = new(-8, 0, 170), ImpactVelocity = new(1200, 0, 0), TargetTimeMs = hostTime });
        Pump(all, 400);
        Assert.Equal(100f, host.Players[0].Health);

        // The fighters do hurt each other: the host knocks Alice out and the fight ends at once.
        var aliceRoot = new Vector3(60, 0, 0);
        int punches = 0;
        var rejected = new List<HitVerdict>();
        while (host.Players[a.LocalId].Posture != Posture.Dead && punches < 30)
        {
            punches++;
            for (int i = 0; i < 6; i++)
            {
                a.SetLocalPose(Pose(aliceRoot, aliceRoot + new Vector3(20, -25, 120), Vector3.Zero));
                host.SetLocalPose(Pose(Vector3.Zero, new Vector3(52, 0, 160), new Vector3(1200, 0, 0)));
                Pump(all, 30);
            }
            var targetTime = host.RemotePoses().FirstOrDefault(x => x.player.Id == a.LocalId).pose?.TimeMs ?? 0;
            host.SubmitHit(new HitClaim { TargetId = a.LocalId, Limb = Limb.RightHand, Zone = HitZone.Head, ImpactPoint = new(52, 0, 160), ImpactVelocity = new(1200, 0, 0), TargetTimeMs = targetTime });
            foreach (var e in Pump(all, 260)) if (e.Kind == SessionEventKind.HitRejected) rejected.Add(e.Verdict);
        }
        Assert.True(host.Players[a.LocalId].Posture == Posture.Dead, "hits rejected: " + string.Join(",", rejected) + " phase " + host.Match.State.Phase + " red " + host.Match.State.Red + " blue " + host.Match.State.Blue + " alice " + a.LocalId + " bob " + b.LocalId + " round " + host.Match.State.Round);
        Pump(all, 1000, () => b.MatchView?.Phase == MatchPhase.Result);
        Assert.Equal(MatchPhase.Result, b.MatchView!.Phase);
        Assert.StartsWith("Host wins by KO (R1", b.MatchView.Result);
        Assert.Equal(1, b.MatchView.Wins[0]);
        Assert.Equal(new byte[] { 0, b.LocalId, a.LocalId }, host.Match.Queue.ToArray());

        // Alice is stood back up by the match (no respawn timer in MMA); next fight is Host vs Bob.
        Pump(all, 2000, () => a.Players[a.LocalId].Posture == Posture.Standing && a.MatchView?.Blue == b.LocalId);
        Assert.Equal(Posture.Standing, a.Players[a.LocalId].Posture);
        Assert.Equal(100f, a.Players[a.LocalId].Health);
        Assert.Equal(b.LocalId, a.MatchView!.Blue);
    }
}
