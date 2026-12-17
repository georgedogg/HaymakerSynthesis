using System.Numerics;
using HaymakerMP.Core;

namespace HaymakerMP.Tests;

/// <summary>Behaviour on imperfect links: latency changes, jitter, claims overtaking poses.</summary>
public class NetQualityTests
{
    static PlayerPose Pose(ushort seq, uint t, float x) => new()
    {
        Seq = seq, TimeMs = t, RootPosition = new Vector3(x, 0, 0),
        Head = new(new Vector3(x, 0, 170), Quaternion.Identity),
        LeftHand = new(new Vector3(x, 20, 120), Quaternion.Identity),
        RightHand = new(new Vector3(x, -20, 120), Quaternion.Identity),
    };

    [Fact]
    public void RejectsOldPosesAcrossSequenceWrap()
    {
        var buffer = new InterpolationBuffer();
        Assert.True(buffer.Add(Pose(65535, 100, 0), 100));
        Assert.True(buffer.Add(Pose(0, 125, 1), 125));
        Assert.False(buffer.Add(Pose(65535, 100, 0), 130));
        Assert.False(buffer.Add(Pose(0, 125, 1), 140));
        Assert.Equal(2, buffer.Count);
    }

    [Fact]
    public void FollowsLatencyIncreaseWithinTwoSeconds()
    {
        // 40 Hz stream, 20 ms one-way delay for 3 s, then the route changes to 120 ms (e.g. Steam relay).
        var buf = new InterpolationBuffer { DelayMs = 90, MaxExtrapolationMs = 150 };
        ushort seq = 0; double local = 0; int starved = 0, late = 0;
        for (uint t = 0; t < 8000; t += 25)
        {
            double delay = t < 3000 ? 20 : 120;
            local = t + delay;
            buf.Add(Pose(++seq, t, t * 0.1f), local);
            var p = buf.Sample(local);
            Assert.NotNull(p);
            // "Starved" = rendering at or past the newest sample (holding/extrapolating instead of interpolating).
            if (p!.TimeMs >= t) { if (t > 5500) late++; starved++; }
        }
        Assert.True(late == 0, $"still starved {late} frames 2.5 s after the latency change");
        Assert.True(starved < 60, $"starved {starved} frames in total");
    }

    [Fact]
    public void JitterRaisesRenderDelay()
    {
        var clean = new ClockSync(); var jittery = new ClockSync();
        var rng = new Random(7);
        for (uint t = 0; t < 5000; t += 25)
        {
            clean.Observe(t, t + 20);
            jittery.Observe(t, t + 20 + rng.Next(0, 60));
        }
        Assert.Equal(90, clean.EffectiveDelay(90), 3);
        Assert.True(jittery.EffectiveDelay(90) > 100, $"jittery delay {jittery.EffectiveDelay(90)}");
        Assert.True(jittery.EffectiveDelay(90) <= 300);
    }

    [Fact]
    public void RenderClockSlewsInsteadOfJumping()
    {
        var s = new ClockSync();
        for (uint t = 0; t < 2000; t += 25) s.Observe(t, t + 20);
        double prev = s.RenderTime(2020, 90);
        for (uint t = 2000; t < 4000; t += 25)
        {
            s.Observe(t, t + 80);                       // +60 ms latency step (below the snap threshold)
            double r = s.RenderTime(t + 80, 90);
            double step = r - prev; prev = r;
            Assert.InRange(step, 0, 25 * 1.06 + 60 * 1.06); // monotonic, bounded rate
        }
    }

    [Fact]
    public void PeakSpeedWindowToleratesVelocityThatDropsAtContact()
    {
        var ca = new CombatAuthority();
        ca.AddPlayer(1); ca.AddPlayer(2);
        for (uint t = 1000; t <= 1300; t += 25)
        {
            float k = (t - 1000) / 300f;
            var a = Pose(0, t, 0);
            a.RightHand = new(new Vector3(20 + 32 * k, -10 * (1 - k), 120 + 40 * k), Quaternion.Identity);
            a.RightHandVelocity = new Vector3(t < 1300 ? 900 : 80, 0, 0);   // the game reports the fist already stopped at contact
            ca.RecordPose(1, a);
            ca.RecordPose(2, Pose(0, t + 5000, 60));
        }
        var c = new HitClaim
        {
            ClaimId = 1, TargetId = 2, Limb = Limb.RightHand, ImpactPoint = new Vector3(52, 0, 160),
            ImpactVelocity = new Vector3(900, 0, 0), AttackerTimeMs = 1300, TargetTimeMs = 6290,
        };
        Assert.Equal(HitVerdict.Accepted, ca.Evaluate(1, c, 10_000).verdict);
    }

    [Fact]
    public void FastFistGetsTimingSlackButNotUnlimitedReach()
    {
        HitVerdict Strike(float x)
        {
            var ca = new CombatAuthority();
            ca.AddPlayer(1); ca.AddPlayer(2);
            for (uint t = 1000; t <= 1300; t += 25)
            {
                var a = Pose(0, t, 0);
                a.RightHand = new(new Vector3(20, 0, 160), Quaternion.Identity);
                a.RightHandVelocity = new Vector3(1200, 0, 0);
                ca.RecordPose(1, a);
                ca.RecordPose(2, Pose(0, t + 5000, 75));
            }
            return ca.Evaluate(1, new HitClaim
            {
                ClaimId = 1, TargetId = 2, Limb = Limb.RightHand, ImpactPoint = new Vector3(x, 0, 160),
                ImpactVelocity = new Vector3(1200, 0, 0), AttackerTimeMs = 1300, TargetTimeMs = 6290,
            }, 10_000).verdict;
        }
        // Hand recorded at x=20; 1200 cm/s * 20 ms = 24 cm extra over the 30 cm tolerance.
        Assert.Equal(HitVerdict.Accepted, Strike(70));
        Assert.Equal(HitVerdict.LimbNotThere, Strike(80));
    }

    [Fact]
    public void HostClosesConnectionsThatNeverSayHello()
    {
        var ht = new UdpTransport(0);
        using var host = GameSession.Host(ht, new ServerSettings { Name = "S", MaxPlayers = 4 }, "Host", null);
        host.HelloTimeoutMs = 300;
        using var silent = new UdpTransport(0);           // connects at transport level, never sends Hello
        int conn = silent.Connect($"127.0.0.1:{ht.LocalPort}");
        bool connected = false, dropped = false;
        var end = DateTime.UtcNow.AddMilliseconds(4000);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (DateTime.UtcNow < end && !dropped)
        {
            host.Update();
            foreach (var e in silent.Poll(clock.Elapsed.TotalMilliseconds))
            {
                if (e.Kind == TransportEventKind.Connected) connected = true;
                if (e.Kind == TransportEventKind.Disconnected) dropped = true;
            }
            Thread.Sleep(2);
        }
        Assert.True(connected);
        Assert.True(dropped, "host kept a silent connection open");
    }
}