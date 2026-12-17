using System.Numerics;
using HaymakerMP.Core;

namespace HaymakerMP.Tests;

public class CombatTests
{
    // Attacker (1) stands at origin facing +X; target (2) stands 60 cm away. Units: cm.
    static PlayerPose Body(Vector3 root, uint t, Vector3? rightHand = null, Vector3? rightVel = null, Vector3? leftHand = null) => new()
    {
        TimeMs = t, RootPosition = root,
        Head = new(root + new Vector3(0, 0, 170), Quaternion.Identity),
        LeftHand = new(leftHand ?? root + new Vector3(20, 25, 120), Quaternion.Identity),
        RightHand = new(rightHand ?? root + new Vector3(20, -25, 120), Quaternion.Identity),
        RightHandVelocity = rightVel ?? Vector3.Zero,
    };

    static (CombatAuthority ca, CombatantState atk, CombatantState tgt) Setup()
    {
        var ca = new CombatAuthority();
        var atk = ca.AddPlayer(1); var tgt = ca.AddPlayer(2);
        for (uint t = 1000; t <= 1300; t += 25)
        {
            // Right hand swings from the shoulder to the target's face, arriving at t=1300 at 900 cm/s.
            float k = (t - 1000) / 300f;
            ca.RecordPose(1, Body(Vector3.Zero, t, rightHand: new Vector3(20 + 32 * k, -10 * (1 - k), 120 + 40 * k), rightVel: new Vector3(900, 0, 0)));
            ca.RecordPose(2, Body(new Vector3(60, 0, 0), t + 5000));   // target has a different clock
        }
        return (ca, atk, tgt);
    }

    static HitClaim Punch(uint id, float speed = 900, Vector3? point = null) => new()
    {
        ClaimId = id, TargetId = 2, Limb = Limb.RightHand, Zone = HitZone.Head,
        ImpactPoint = point ?? new Vector3(52, 0, 160), ImpactVelocity = new Vector3(speed, 0, 0),
        AttackerTimeMs = 1300, TargetTimeMs = 6290,
    };

    [Fact]
    public void ValidHeadPunchDealsDamageOnce()
    {
        var (ca, _, tgt) = Setup();
        var (v, e) = ca.Evaluate(1, Punch(1), hostNowMs: 10_000);
        Assert.Equal(HitVerdict.Accepted, v);
        Assert.Equal(HitZone.Head, e!.Zone);
        Assert.True(e.Damage > 20, $"damage {e.Damage}");
        Assert.Equal(100 - e.Damage, tgt.Health, 3);
        Assert.True(e.Impulse.X > 0);

        Assert.Equal(HitVerdict.Duplicate, ca.Evaluate(1, Punch(1), 10_010).verdict);      // replayed claim id
        Assert.Equal(HitVerdict.Cooldown, ca.Evaluate(1, Punch(2), 10_050).verdict);       // same swing again
        for (uint t = 1325; t <= 1600; t += 25)                                              // second swing, 300 ms later
            ca.RecordPose(1, Body(Vector3.Zero, t, rightHand: new Vector3(52, 0, 160), rightVel: new Vector3(900, 0, 0)));
        var next = Punch(3); next.AttackerTimeMs = 1600;
        Assert.Equal(HitVerdict.Accepted, ca.Evaluate(1, next, 10_300).verdict);            // next swing
    }

    [Fact]
    public void RejectsImplausibleClaims()
    {
        var (ca, _, _) = Setup();
        Assert.Equal(HitVerdict.SpeedImplausible, ca.Evaluate(1, Punch(1, speed: 4000), 10_000).verdict);
        Assert.Equal(HitVerdict.SpeedImplausible, ca.Evaluate(1, Punch(2, speed: 2000), 10_000).verdict); // host saw 900 cm/s
        Assert.Equal(HitVerdict.TooSlow, ca.Evaluate(1, Punch(3, speed: 100), 10_000).verdict);
        Assert.Equal(HitVerdict.LimbNotThere, ca.Evaluate(1, Punch(4, point: new Vector3(52, 0, 60)), 10_000).verdict);
        var self = Punch(5); self.TargetId = 1;
        Assert.Equal(HitVerdict.SelfHit, ca.Evaluate(1, self, 10_000).verdict);
        var ghost = Punch(6); ghost.TargetId = 9;
        Assert.Equal(HitVerdict.UnknownPlayer, ca.Evaluate(1, ghost, 10_000).verdict);
    }

    [Fact]
    public void ImpactAwayFromTargetBodyRejected()
    {
        var (ca, _, _) = Setup();
        // Hand really was there, but the target (rewound) is 60 cm away: aim at empty air behind the attacker.
        ca.RecordPose(2, Body(new Vector3(400, 0, 0), 6300));
        var c = Punch(1); c.TargetTimeMs = 6300;
        Assert.Equal(HitVerdict.TargetNotThere, ca.Evaluate(1, c, 10_000).verdict);
    }

    [Fact]
    public void GuardingHandBlocksMostDamage()
    {
        var (ca, _, _) = Setup();
        var (_, open) = ca.Evaluate(1, Punch(1), 10_000);
        var (ca2, _, _) = Setup();
        for (uint t = 6000; t <= 6300; t += 25)
            ca2.RecordPose(2, Body(new Vector3(60, 0, 0), t, leftHand: new Vector3(55, 0, 158)));
        var (v, blocked) = ca2.Evaluate(1, Punch(1), 10_000);
        Assert.Equal(HitVerdict.Accepted, v);
        Assert.True(blocked!.Blocked);
        Assert.True(blocked.Damage < open!.Damage * 0.3f);
        Assert.Equal(0, blocked.StunSeconds);
    }

    [Fact]
    public void KnockoutThenRespawn()
    {
        var (ca, _, tgt) = Setup();
        ca.Settings.RespawnSeconds = 3;
        tgt.Health = 5;
        var (_, e) = ca.Evaluate(1, Punch(1), 10_000);
        Assert.True(e!.KnockedOut);
        Assert.Equal(Posture.Dead, tgt.Posture);
        Assert.Equal(HitVerdict.TargetDead, ca.Evaluate(1, Punch(2), 10_500).verdict);
        Assert.Empty(ca.Tick(12_000));
        var changed = ca.Tick(13_001);
        Assert.Single(changed);
        Assert.Equal(Posture.Standing, tgt.Posture);
        Assert.Equal(100, tgt.Health);
    }

    [Fact]
    public void PvpDisabledRejectsEverything()
    {
        var (ca, _, _) = Setup();
        ca.Settings.PvpEnabled = false;
        Assert.Equal(HitVerdict.PvpDisabled, ca.Evaluate(1, Punch(1), 10_000).verdict);
    }

    [Fact]
    public void ThresholdHitsHaveNonzeroDamage()
    {
        var ca = new CombatAuthority();
        Assert.True(ca.ComputeDamage(Punch(1), HitZone.Torso, ca.Config.MinDamageSpeed) >= 1);
    }

    [Fact]
    public void DamageCurveIsMonotonic()
    {
        var ca = new CombatAuthority();
        var c = Punch(1);
        float prev = -1;
        for (float s = 200; s <= 2500; s += 50)
        {
            float d = ca.ComputeDamage(c, HitZone.Torso, s);
            Assert.True(d >= prev, $"{s}: {d} < {prev}");
            prev = d;
        }
        Assert.True(ca.ComputeDamage(c, HitZone.Head, 900) > ca.ComputeDamage(c, HitZone.Arm, 900));
    }

    [Fact]
    public void WeaponHitsReachFurtherAndHitHarderThanFists()
    {
        // A bat tip 70 cm past the hand, moving 2x the hand speed (lever), lands on the target's head.
        var (ca, _, _) = Setup();
        var bat = Punch(1, speed: 1700, point: new Vector3(52, 0, 160));
        bat.Limb = Limb.Weapon; bat.WeaponMass = 1.5f;
        var (v, e) = ca.Evaluate(1, bat, 10_000);
        Assert.Equal(HitVerdict.Accepted, v);
        var (ca2, _, _) = Setup();
        var fist = ca2.Evaluate(1, Punch(1), 10_000).evt!;
        Assert.True(e!.Damage > fist.Damage);

        // Beyond weapon reach, or faster than any lever allows: refused.
        var (ca3, _, _) = Setup();
        var far = Punch(1, speed: 1700, point: new Vector3(52, 0, 160)); far.Limb = Limb.Weapon;
        ca3.RecordPose(1, Body(Vector3.Zero, 1300, rightHand: new Vector3(-150, 0, 120), rightVel: new Vector3(900, 0, 0), leftHand: new Vector3(-150, 0, 120)));
        far.AttackerTimeMs = 1300;
        Assert.Equal(HitVerdict.LimbNotThere, ca3.Evaluate(1, far, 10_000).verdict);
        var ca4 = new CombatAuthority(); ca4.AddPlayer(1); ca4.AddPlayer(2);
        for (uint t = 1000; t <= 1300; t += 25)                 // the hand never moved faster than 300 cm/s around the impact
        {
            ca4.RecordPose(1, Body(Vector3.Zero, t, rightHand: new Vector3(52, 0, 160), rightVel: new Vector3(300, 0, 0)));
            ca4.RecordPose(2, Body(new Vector3(60, 0, 0), t + 5000));
        }
        var silly = Punch(1, speed: 2000); silly.Limb = Limb.Weapon;   // 300 cm/s hand can't swing a 20 m/s bat
        Assert.Equal(HitVerdict.SpeedImplausible, ca4.Evaluate(1, silly, 10_000).verdict);
    }

    [Fact]
    public void WeaponInLeftHandCounts()
    {
        var ca = new CombatAuthority();
        ca.AddPlayer(1); ca.AddPlayer(2);
        for (uint t = 1000; t <= 1300; t += 25)
        {
            ca.RecordPose(1, new PlayerPose
            {
                TimeMs = t, Head = new(new Vector3(0, 0, 170), Quaternion.Identity),
                LeftHand = new(new Vector3(30, 20, 150), Quaternion.Identity), LeftHandVelocity = new Vector3(800, 0, 0),
                RightHand = new(new Vector3(-20, -25, 100), Quaternion.Identity),
            });
            ca.RecordPose(2, Body(new Vector3(60, 0, 0), t + 5000));
        }
        var c = Punch(1, speed: 1500); c.Limb = Limb.Weapon; c.WeaponMass = 1;
        Assert.Equal(HitVerdict.Accepted, ca.Evaluate(1, c, 10_000).verdict);
    }

    [Fact]
    public void KnockoutCountsKillsAndDeaths()
    {
        var (ca, atk, tgt) = Setup();
        tgt.Health = 5;
        var (_, e) = ca.Evaluate(1, Punch(1), 10_000);
        Assert.True(e!.KnockedOut);
        Assert.Equal(1, atk.Kills);
        Assert.Equal(1, tgt.Deaths);
        Assert.Equal(HitVerdict.TargetDead, ca.Evaluate(1, Punch(2), 10_500).verdict);
    }
}
