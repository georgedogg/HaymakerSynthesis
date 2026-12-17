using System.Numerics;
using HaymakerMP.Core;

namespace HaymakerMP.Tests;

/// <summary>Host-owned AI enemies: wire format, host -> client relay, late joiners, claims on puppets, enemy strikes on remote players.</summary>
[Collection("udp")]
public class EnemyTests
{
    static GameSession NewHost(out UdpTransport t)
    {
        t = new UdpTransport(0);
        return GameSession.Host(t, new ServerSettings { Name = "Enemy Server", MaxPlayers = 4, Map = "LvBrickArena" }, "Host", null);
    }

    static GameSession NewClient(UdpTransport host, string name) =>
        GameSession.Join(new UdpTransport(0), $"127.0.0.1:{host.LocalPort}", name, null, "Enemy Server");

    static List<SessionEvent> Pump(IEnumerable<GameSession> sessions, int ms, Func<bool>? until = null, List<SessionEvent>? sink = null)
    {
        var events = sink ?? new List<SessionEvent>();
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            foreach (var s in sessions) { s.Update(); while (s.TryDequeue(out var e)) events.Add(e); }
            if (until != null && until()) break;
            Thread.Sleep(2);
        }
        return events;
    }

    static EnemyInfo Info(ushort id) => new()
    {
        Id = id, Class = "/Game/Blueprints/BP_Enemy.BP_Enemy_C", Body = "/Game/Chars/SK_Body", Head = "/Game/Chars/SK_Head", Hair = "",
        Mats = "/Game/Chars/M_Skin;/Game/Chars/M_Shirt", Team = 1, Scale = 1.05f, MaxHealth = 120, Health = 120, Posture = Posture.Standing,
    };

    /// <summary>A standing enemy at (x, 0): pelvis 100, head 170 (bone index 4), hands at chest height.</summary>
    static EnemyPose StandingPose(ushort id, float x, Posture posture = Posture.Standing)
    {
        var p = new EnemyPose { Id = id, Root = new(x, 0, 90), RootRot = Quaternion.CreateFromYawPitchRoll(0.4f, 0, 0), Posture = posture };
        var rot = Quaternion.CreateFromYawPitchRoll(0.4f, 0.1f, 0f);
        for (byte b = 0; b < EnemyBones.Names.Length; b++)
        {
            float z = b switch { 0 => 100, 1 => 115, 2 => 130, 3 => 145, 4 => 170, <= 10 => 135, _ => 40 };
            p.Bones.Add(new BoneSample(b, new Vector3(x + (b % 3) * 5, (b % 2) * 12 - 6, z), rot));
        }
        return p;
    }

    static Vector3 BonePos(EnemyPose p, byte bone) => p.Bones.First(b => b.BoneId == bone).Position;

    static PlayerPose Pose(Vector3 root, Vector3 rightHand, Vector3 rightVel) => new()
    {
        RootPosition = root,
        Head = new(root + new Vector3(0, 0, 170), Quaternion.Identity),
        LeftHand = new(root + new Vector3(20, 25, 120), Quaternion.Identity),
        RightHand = new(rightHand, Quaternion.Identity),
        RightHandVelocity = rightVel,
    };

    [Fact]
    public void InfoAndPoseCodecRoundTrip()
    {
        var info = Info(300); info.Hair = "/Game/Chars/SK_Hair";
        var w = new WireWriter(); info.Write(w);
        var r = new WireReader(w.ToArray());
        var back = EnemyInfo.Read(ref r);
        Assert.Equal(300, back.Id);
        Assert.Equal(info.Class, back.Class); Assert.Equal(info.Body, back.Body); Assert.Equal(info.Head, back.Head);
        Assert.Equal(info.Hair, back.Hair); Assert.Equal(info.Mats, back.Mats);
        Assert.Equal(1.05f, back.Scale); Assert.Equal(120f, back.MaxHealth); Assert.Equal(Posture.Standing, back.Posture);
        Assert.Equal(EnemyInfo.KindEnemy, back.Kind);

        var pose = StandingPose(300, 250, Posture.Ragdoll); pose.TimeMs = 123456;
        w = new WireWriter(); pose.Write(w);
        Assert.True(w.Length < 260, $"pose packet is {w.Length} bytes");     // one enemy per datagram, with room to spare
        r = new WireReader(w.ToArray());
        var got = EnemyPose.Read(ref r);
        Assert.Equal(300, got.Id); Assert.Equal(123456u, got.TimeMs); Assert.Equal(Posture.Ragdoll, got.Posture);
        Assert.Equal(pose.Root, got.Root);
        Assert.Equal(pose.Bones.Count, got.Bones.Count);
        for (int i = 0; i < pose.Bones.Count; i++)
        {
            Assert.Equal(pose.Bones[i].BoneId, got.Bones[i].BoneId);
            Assert.True(Vector3.Distance(pose.Bones[i].Position, got.Bones[i].Position) <= 0.5f);          // 0.5 cm steps
            Assert.True(MathF.Abs(Quaternion.Dot(pose.Bones[i].Rotation, got.Bones[i].Rotation)) > 0.9995f);
        }
        Assert.True(MathF.Abs(Quaternion.Dot(pose.RootRot, got.RootRot)) > 0.9995f);
    }

    [Fact]
    public void MalformedEnemyDataIsRejected()
    {
        var w = new WireWriter();
        w.U16(1); w.U32(0); w.F32(float.NaN); w.F32(0); w.F32(0);
        var bad = w.ToArray();
        Assert.Throws<WireException>(() => { var r = new WireReader(bad); EnemyPose.Read(ref r); });

        w = new WireWriter();
        w.U16(1); w.U32(0); Protocol.WriteVec(w, Vector3.Zero); w.U32(0); w.U8(0); w.U8(200);   // 200 bones
        var many = w.ToArray();
        Assert.Throws<WireException>(() => { var r = new WireReader(many); EnemyPose.Read(ref r); });

        // Out-of-range scale/health in an announce are repaired, not trusted.
        var i = Info(2); i.Scale = 99; i.MaxHealth = -5;
        w = new WireWriter(); i.Write(w);
        var rd = new WireReader(w.ToArray());
        var fixedInfo = EnemyInfo.Read(ref rd);
        Assert.Equal(1f, fixedInfo.Scale); Assert.Equal(100f, fixedInfo.MaxHealth);
    }

    [Fact]
    public void BoneTableMatchesZones()
    {
        Assert.True(EnemyBones.Names.Length <= EnemyPose.MaxBones);
        Assert.Equal("head", EnemyBones.Names[EnemyBones.Head]);
        Assert.Equal("hand_l", EnemyBones.Names[EnemyBones.HandL]);
        Assert.Equal("hand_r", EnemyBones.Names[EnemyBones.HandR]);
        Assert.Equal(HitZone.Head, EnemyBones.ZoneOf(EnemyBones.Head));
        Assert.Equal(HitZone.Torso, EnemyBones.ZoneOf(0));
        Assert.Equal(HitZone.Arm, EnemyBones.ZoneOf(EnemyBones.HandR));
        Assert.Equal(HitZone.Leg, EnemyBones.ZoneOf(13));
        Assert.Equal(EnemyBones.Names.Length, EnemyBones.Names.Distinct().Count());
    }

    [Fact]
    public void BufferInterpolatesBetweenHostSnapshots()
    {
        var buf = new EnemyBuffer { DelayMs = 100 };
        var a = StandingPose(1, 0); a.TimeMs = 1000;
        var b = StandingPose(1, 100); b.TimeMs = 1100;
        buf.Add(a, 5000); buf.Add(b, 5100);
        // Receiver clock 5150: render time = 1150 - 100 = 1050: halfway between the two snapshots.
        var mid = buf.Sample(5150)!;
        Assert.InRange(mid.Root.X, 45f, 55f);
        Assert.InRange(BonePos(mid, EnemyBones.Head).X, 45f, 60f);
        // Nothing newer: holds the last snapshot instead of flying off.
        Assert.Equal(100f, buf.Sample(9000)!.Root.X);
        // Duplicate/old data is ignored.
        buf.Add(a, 9100);
        Assert.Equal(100f, buf.Sample(9200)!.Root.X);
        // A teleport (spawn elsewhere) snaps rather than sliding across the map.
        var far = StandingPose(1, 5000); far.TimeMs = 2000;
        var buf2 = new EnemyBuffer { DelayMs = 100 };
        buf2.Add(a, 5000); buf2.Add(far, 5100);
        Assert.Equal(0f, buf2.Sample(4600)!.Root.X);       // render time 1400: nearer the old spot
        Assert.Equal(5000f, buf2.Sample(4800)!.Root.X);    // render time 1600: nearer the new one, never in between
    }

    [Fact]
    public void AnnouncePoseStateAndDespawnReachEveryClient()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        using var b = NewClient(ht, "Bob");
        var all = new[] { host, a, b };
        Pump(all, 3000, () => a.IsActive && b.IsActive && host.Players.Count == 3);

        Assert.True(host.AnnounceEnemy(Info(1)));
        var ev = Pump(all, 2000, () => a.Enemies.ContainsKey(1) && b.Enemies.ContainsKey(1));
        Assert.Equal(1.05f, a.Enemies[1].Info.Scale);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.EnemyAnnounced && e.Enemy!.Info.Class.EndsWith("BP_Enemy_C"));

        // Stream a walking enemy at ~60 Hz from the game; clients receive at the capped rate and interpolate.
        var seen = new List<float>();
        for (int i = 0; i < 40; i++)
        {
            host.PublishEnemyPose(StandingPose(1, i * 5f));
            Pump(all, 16);
            foreach (var (en, pose) in a.SampleEnemies()) { Assert.Equal(1, en.Id); seen.Add(pose.Root.X); }
        }
        Pump(all, 400);
        Assert.NotEmpty(seen);
        Assert.True(seen.Count(x => x > 0) > 0);
        var last = b.Enemies[1].Last!;
        Assert.InRange(last.Root.X, 100f, 195f);                       // newest snapshot that crossed the wire
        Assert.Equal(EnemyBones.Names.Length, last.Bones.Count);
        Assert.Single(host.Enemies);
        Assert.True(seen.Zip(seen.Skip(1), (p, q) => q >= p - 0.01f).All(ok => ok), "interpolated positions never go backwards while it walks forward");

        // Health/posture changes are reliable events; unchanged values are not re-sent.
        host.UpdateEnemyState(1, 70, 120, Posture.Stunned);
        ev = Pump(all, 2000, () => a.Enemies[1].Health == 70 && b.Enemies[1].Health == 70);
        Assert.Equal(Posture.Stunned, a.Enemies[1].Posture);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.EnemyState && e.Health == 70 && e.Posture == Posture.Stunned);
        host.UpdateEnemyState(1, 70, 120, Posture.Stunned);
        Assert.DoesNotContain(Pump(all, 300), e => e.Kind == SessionEventKind.EnemyState);

        host.UpdateEnemyState(1, 0, 120, Posture.Dead);
        Pump(all, 1500, () => a.Enemies[1].Dead);
        Assert.True(a.Enemies[1].Dead);

        // Despawn removes it everywhere.
        host.DestroyEnemy(1);
        ev = Pump(all, 2000, () => a.Enemies.Count == 0 && b.Enemies.Count == 0);
        Assert.Empty(a.Enemies); Assert.Empty(b.Enemies); Assert.Empty(host.Enemies);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.EnemyDestroyed && e.ObjId == 1);
    }

    [Fact]
    public void ClientsCannotAnnounceEnemiesAndOnlyTheHostOwnsThem()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        Assert.False(a.AnnounceEnemy(Info(9)));
        a.PublishEnemyPose(StandingPose(9, 0));
        a.UpdateEnemyState(9, 1, 1, Posture.Dead);
        a.DestroyEnemy(9);
        Pump(all, 300);
        Assert.Empty(host.Enemies); Assert.Empty(a.Enemies);

        host.AnnounceEnemy(Info(3));
        Pump(all, 1500, () => a.Enemies.ContainsKey(3));
        a.DestroyEnemy(3);                                 // not the host: nothing happens
        Pump(all, 300);
        Assert.True(host.Enemies.ContainsKey(3));

        for (ushort i = 10; i < 10 + GameSession.MaxEnemies + 5; i++) host.AnnounceEnemy(Info(i));
        Assert.True(host.Enemies.Count <= GameSession.MaxEnemies);
    }

    [Fact]
    public void LateJoinerGetsCurrentEnemiesAndMapChangeClearsThem()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        host.AnnounceEnemy(Info(1)); host.AnnounceEnemy(Info(2));
        host.PublishEnemyPose(StandingPose(1, 321)); host.PublishEnemyPose(StandingPose(2, -40));
        host.UpdateEnemyState(2, 15, 120, Posture.Down);
        Pump(all, 600);

        using var c = NewClient(ht, "Cara");
        var all3 = new[] { host, a, c };
        Pump(all3, 3000, () => c.IsActive && c.Enemies.Count == 2 && c.Enemies.Values.All(e => e.Last != null));
        Assert.Equal(2, c.Enemies.Count);
        Assert.InRange(c.Enemies[1].Last!.Root.X, 320f, 322f);
        Assert.InRange(c.Enemies[2].Last!.Root.X, -41f, -39f);
        Assert.Equal(15f, c.Enemies[2].Health);
        Assert.Equal(Posture.Down, c.Enemies[2].Posture);

        host.ChangeMap("LvAlleyLinear");
        Assert.Empty(host.Enemies);
        Pump(all3, 1500, () => a.Enemies.Count == 0 && c.Enemies.Count == 0);
        Assert.Empty(a.Enemies); Assert.Empty(c.Enemies);
    }

    [Fact]
    public void MovingEnemyUsesTheGuestsRenderedSnapshotWithinRewindLimit()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        host.AnnounceEnemy(Info(1));
        var first = StandingPose(1, 100);
        var head = BonePos(first, EnemyBones.Head);
        a.SetLocalPose(Pose(head - new Vector3(60, 0, 170), head, new Vector3(800, 0, 0)));
        host.PublishEnemyPose(first);
        Pump(all, 1000, () => a.SampleEnemies().Any());
        var viewed = Assert.Single(a.SampleEnemies()).pose;
        Assert.NotEqual(0u, viewed.TimeMs);
        host.PublishEnemyPose(StandingPose(1, 220));
        Pump(all, 85);
        void Punch() => a.SubmitEnemyHit(1, new HitClaim { Limb = Limb.RightHand,
            ImpactPoint = head, ImpactVelocity = new(800, 0, 0), TargetTimeMs = viewed.TimeMs });
        Punch();
        Assert.Contains(Pump(all, 420), e => e.Kind == SessionEventKind.EnemyHit);
        Punch();
        Assert.DoesNotContain(Pump(all, 200), e => e.Kind == SessionEventKind.EnemyHit);
    }

    [Fact]
    public void ClientPunchOnPuppetBecomesAHostEnemyHit()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);

        var pose = StandingPose(1, 100);
        host.AnnounceEnemy(Info(1));
        host.PublishEnemyPose(pose);
        Pump(all, 400, () => a.Enemies.ContainsKey(1));
        var head = BonePos(pose, EnemyBones.Head);

        // Alice punches the puppet's head at 12 m/s.
        for (int i = 0; i < 6; i++) { a.SetLocalPose(Pose(head - new Vector3(60, 0, 170), head, new Vector3(1200, 0, 0))); Pump(all, 30); }
        a.SubmitEnemyHit(1, new HitClaim { Limb = Limb.RightHand, Zone = HitZone.Head, ImpactPoint = head, ImpactVelocity = new(1200, 0, 0) });
        var sink = new List<SessionEvent>();
        Pump(all, 1500, () => sink.Any(e => e.Kind == SessionEventKind.EnemyHit), sink);
        var hit = Assert.Single(sink, e => e.Kind == SessionEventKind.EnemyHit).EnemyHit!;
        Assert.Equal(1, hit.EnemyId); Assert.Equal(a.LocalId, hit.AttackerId);
        Assert.Equal(HitZone.Head, hit.Zone); Assert.Equal(EnemyBones.Head, hit.Bone);
        Assert.True(hit.Damage > 5f, $"damage {hit.Damage}");
        Assert.True(hit.Impulse.X > 0 && MathF.Abs(hit.Impulse.Y) < 1f);
        Assert.Equal(1.2f, hit.StunSeconds);                   // a hard head shot stuns

        // The same swing reported again is a duplicate/cooldown, not a second hit.
        a.SubmitEnemyHit(1, new HitClaim { Limb = Limb.RightHand, Zone = HitZone.Head, ImpactPoint = head, ImpactVelocity = new(1200, 0, 0) });
        Assert.DoesNotContain(Pump(all, 150), e => e.Kind == SessionEventKind.EnemyHit);
        // After the cooldown a new punch counts.
        Pump(all, 300);
        for (int i = 0; i < 3; i++) { a.SetLocalPose(Pose(head - new Vector3(60, 0, 170), head, new Vector3(1200, 0, 0))); Pump(all, 30); }
        a.SubmitEnemyHit(1, new HitClaim { Limb = Limb.RightHand, Zone = HitZone.Head, ImpactPoint = head, ImpactVelocity = new(1200, 0, 0) });
        sink.Clear();
        Pump(all, 1500, () => sink.Any(e => e.Kind == SessionEventKind.EnemyHit), sink);
        Assert.Contains(sink, e => e.Kind == SessionEventKind.EnemyHit);
    }

    [Fact]
    public void ImplausibleOrMisplacedEnemyClaimsAreRefused()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        var pose = StandingPose(1, 100);
        host.AnnounceEnemy(Info(1)); host.PublishEnemyPose(pose);
        Pump(all, 400, () => a.Enemies.ContainsKey(1));
        var head = BonePos(pose, EnemyBones.Head);

        void Stand(Vector3 hand) { for (int i = 0; i < 6; i++) { a.SetLocalPose(Pose(hand - new Vector3(60, 0, 170), hand, new Vector3(1200, 0, 0))); Pump(all, 30); } }
        List<SessionEvent> Claim(ushort enemy, Vector3 at, Vector3 vel, Limb limb = Limb.RightHand)
        {
            a.SubmitEnemyHit(enemy, new HitClaim { Limb = limb, Zone = HitZone.Torso, ImpactPoint = at, ImpactVelocity = vel });
            return Pump(all, 400);
        }

        // Hand nowhere near the claimed point (Alice's hand is at the head, she claims a hit 3 m away).
        Stand(head);
        Assert.DoesNotContain(Claim(1, head + new Vector3(300, 0, 0), new(1200, 0, 0)), e => e.Kind == SessionEventKind.EnemyHit);
        // Her hand is at the claimed point but the enemy is not there.
        var far = head + new Vector3(0, 400, 0);
        Stand(far);
        Assert.DoesNotContain(Claim(1, far, new(1200, 0, 0)), e => e.Kind == SessionEventKind.EnemyHit);
        // A tap is not a strike; a superhuman speed is refused.
        Stand(head);
        Assert.DoesNotContain(Claim(1, head, new(60, 0, 0)), e => e.Kind == SessionEventKind.EnemyHit);
        Assert.DoesNotContain(Claim(1, head, new(9000, 0, 0)), e => e.Kind == SessionEventKind.EnemyHit);
        // Unknown enemy id.
        Assert.DoesNotContain(Claim(77, head, new(1200, 0, 0)), e => e.Kind == SessionEventKind.EnemyHit);
        // Dead enemies can't be hit again.
        host.UpdateEnemyState(1, 0, 120, Posture.Dead);
        Pump(all, 600, () => a.Enemies[1].Dead);
        Stand(head);
        Assert.DoesNotContain(Claim(1, head, new(1200, 0, 0)), e => e.Kind == SessionEventKind.EnemyHit);
        // ... and a normal hit on a living one still goes through (control).
        host.UpdateEnemyState(1, 50, 120, Posture.Standing);
        Pump(all, 600, () => !a.Enemies[1].Dead);
        Stand(head);
        Assert.Contains(Claim(1, head, new(1200, 0, 0)), e => e.Kind == SessionEventKind.EnemyHit);
    }

    [Fact]
    public void HostPunchesOnEnemiesAreCheckedToo()
    {
        using var host = NewHost(out var ht);
        var all = new[] { host };
        Pump(all, 100);
        var pose = StandingPose(1, 100);
        host.AnnounceEnemy(Info(1)); host.PublishEnemyPose(pose);
        var head = BonePos(pose, EnemyBones.Head);
        for (int i = 0; i < 6; i++) { host.SetLocalPose(Pose(head - new Vector3(60, 0, 170), head, new Vector3(1000, 0, 0))); Pump(all, 30); }
        host.SubmitEnemyHit(1, new HitClaim { Limb = Limb.RightHand, Zone = HitZone.Head, ImpactPoint = head, ImpactVelocity = new(1000, 0, 0) });
        Assert.Contains(Pump(all, 200), e => e.Kind == SessionEventKind.EnemyHit && e.EnemyHit!.AttackerId == 0);
    }

    [Fact]
    public void EnemyStrikeDamagesRemotePlayersThroughTheNormalDamagePath()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        using var b = NewClient(ht, "Bob");
        var all = new[] { host, a, b };
        Pump(all, 3000, () => a.IsActive && b.IsActive && host.Players.Count == 3);
        host.AnnounceEnemy(Info(1));
        host.PublishEnemyPose(StandingPose(1, 0));
        Pump(all, 400, () => a.Enemies.ContainsKey(1));

        // Alice stands in front of the enemy; the host's game reports its fist reaching her face.
        var root = new Vector3(60, 0, 0);
        for (int i = 0; i < 6; i++) { a.SetLocalPose(Pose(root, root + new Vector3(0, 0, 100), Vector3.Zero)); Pump(all, 30); }
        var face = root + new Vector3(-10, 0, 165);
        Assert.Equal(HitVerdict.Accepted, host.EnemyStrike(1, a.LocalId, Limb.RightHand, face, new(900, 0, 0)));
        var ev = Pump(all, 1500, () => a.Players[a.LocalId].Health < 100 && b.Players[a.LocalId].Health < 100);
        float hp = host.Players[a.LocalId].Health;
        Assert.InRange(hp, 1f, 99f);
        Assert.Equal(hp, a.Players[a.LocalId].Health);
        Assert.Equal(hp, b.Players[a.LocalId].Health);
        var dmg = ev.First(e => e.Kind == SessionEventKind.Damage && e.Damage!.TargetId == a.LocalId && e.PlayerId == a.LocalId).Damage!;
        Assert.Equal(EnemyConfig.AttackerId, dmg.AttackerId);
        Assert.Equal(HitZone.Head, dmg.Zone);
        Assert.True(dmg.Damage > 3f);
        // Alice (the victim) was told through the same event her avatar code already handles.
        Assert.Contains(ev, e => e.Kind == SessionEventKind.Damage && e.Damage!.AttackerId == 255);

        // Rules: a second swing inside the cooldown is ignored; a miss is refused; the host's own pawn and unknown ids are not ours to hurt.
        Assert.Equal(HitVerdict.Cooldown, host.EnemyStrike(1, a.LocalId, Limb.RightHand, face, new(900, 0, 0)));
        Pump(all, 800);
        Assert.Equal(HitVerdict.TargetNotThere, host.EnemyStrike(1, a.LocalId, Limb.RightHand, root + new Vector3(0, 300, 165), new(900, 0, 0)));
        Assert.Equal(HitVerdict.TooSlow, host.EnemyStrike(1, a.LocalId, Limb.RightHand, face, new(20, 0, 0)));
        Assert.Equal(HitVerdict.SelfHit, host.EnemyStrike(1, host.LocalId, Limb.RightHand, face, new(900, 0, 0)));
        Assert.Equal(HitVerdict.UnknownEnemy, host.EnemyStrike(55, a.LocalId, Limb.RightHand, face, new(900, 0, 0)));
        Assert.Equal(HitVerdict.UnknownPlayer, host.EnemyStrike(1, 9, Limb.RightHand, face, new(900, 0, 0)));
        // A dead enemy does not hit anyone.
        host.UpdateEnemyState(1, 0, 120, Posture.Dead);
        Assert.Equal(HitVerdict.EnemyDead, host.EnemyStrike(1, a.LocalId, Limb.RightHand, face, new(900, 0, 0)));
    }

    [Fact]
    public void EnemyStrikesEventuallyKnockAPlayerOut()
    {
        using var host = NewHost(out var ht);
        host.Combat!.Settings.RespawnSeconds = 30;
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        host.AnnounceEnemy(Info(1));
        var root = new Vector3(60, 0, 0);
        for (int i = 0; i < 6; i++) { a.SetLocalPose(Pose(root, root + new Vector3(0, 0, 100), Vector3.Zero)); Pump(all, 30); }
        var face = root + new Vector3(-10, 0, 165);
        for (int n = 0; n < 40 && host.Players[a.LocalId].Posture != Posture.Dead; n++)
        {
            host.EnemyStrike(1, a.LocalId, Limb.RightHand, face, new(1500, 0, 0));
            Pump(all, 720);                                     // past the strike cooldown
        }
        Assert.Equal(Posture.Dead, host.Players[a.LocalId].Posture);
        Pump(all, 1500, () => a.Players[a.LocalId].Posture == Posture.Dead);
        Assert.Equal(Posture.Dead, a.Players[a.LocalId].Posture);
        Assert.Equal(1, host.Players[a.LocalId].Deaths);
        Assert.Equal(0, host.Players[0].Kills);                 // enemies are not players: no kill credit for anyone
        Assert.Equal(HitVerdict.TargetDead, host.EnemyStrike(1, a.LocalId, Limb.RightHand, face, new(1500, 0, 0)));
    }

    [Fact]
    public void AttackPreviewGhostsAreSharedButCannotBeHitOrHit()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        var gi = Info(40); gi.Kind = EnemyInfo.KindGhost; gi.Team = 0;
        var pose = StandingPose(40, 100);
        host.AnnounceEnemy(gi); host.PublishEnemyPose(pose);
        Pump(all, 1500, () => a.Enemies.ContainsKey(40) && a.Enemies[40].Last != null);
        Assert.True(a.Enemies[40].IsGhost);
        var head = BonePos(pose, EnemyBones.Head);
        for (int i = 0; i < 6; i++) { a.SetLocalPose(Pose(head - new Vector3(60, 0, 170), head, new Vector3(1200, 0, 0))); Pump(all, 30); }
        a.SubmitEnemyHit(40, new HitClaim { Limb = Limb.RightHand, Zone = HitZone.Head, ImpactPoint = head, ImpactVelocity = new(1200, 0, 0) });
        Assert.DoesNotContain(Pump(all, 400), e => e.Kind == SessionEventKind.EnemyHit);
        Pump(all, 100);
        Assert.Equal(HitVerdict.UnknownEnemy, host.EnemyStrike(40, a.LocalId, Limb.RightHand, head, new(900, 0, 0)));
        host.DestroyEnemy(40);                                   // the preview ended
        Pump(all, 1500, () => a.Enemies.Count == 0);
        Assert.Empty(a.Enemies);
    }

    [Fact]
    public void ABodyAtRestStaysUntilTheHostClearsIt()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        host.AnnounceEnemy(Info(1));
        host.UpdateEnemyState(1, 0, 120, Posture.Dead);
        for (int i = 0; i < 5; i++) { host.PublishEnemyPose(StandingPose(1, 100 + i, Posture.Dead)); Pump(all, 80); }
        Pump(all, 300);
        // The game stops streaming the resting body; the last pose keeps being shown, also to someone who joins later.
        Pump(all, 1500);
        Assert.True(a.Enemies[1].Dead);
        Assert.Equal(Posture.Dead, a.SampleEnemies().Single().pose.Posture);
        using var c = NewClient(ht, "Cara");
        var all3 = new[] { host, a, c };
        Pump(all3, 3000, () => c.IsActive && c.Enemies.TryGetValue(1, out var e) && e.Last != null);
        Assert.True(c.Enemies[1].Dead);
        Assert.Equal(Posture.Dead, c.SampleEnemies().Single().pose.Posture);
        // "Clear bodies": the host's game removes it, everyone follows.
        host.DestroyEnemy(1);
        Pump(all3, 1500, () => a.Enemies.Count == 0 && c.Enemies.Count == 0);
        Assert.Empty(a.Enemies); Assert.Empty(c.Enemies);
    }
}
