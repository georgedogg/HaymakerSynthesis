using System.Numerics;

namespace HaymakerMP.Core;

/// <summary>
/// The bones streamed for every host-owned AI enemy (Haymaker's BP_Enemy uses the UE mannequin skeleton; every name
/// below is a NameProperty/FName in the dumps). The wire carries the index, so the table may grow at the end.
/// Order matters for the receiver: parents come before children.
/// </summary>
public static class EnemyBones
{
    public static readonly string[] Names =
    {
        "pelvis", "spine_01", "spine_02", "spine_03", "head",
        "upperarm_l", "lowerarm_l", "hand_l", "upperarm_r", "lowerarm_r", "hand_r",
        "thigh_l", "calf_l", "foot_l", "thigh_r", "calf_r", "foot_r",
    };
    public const byte Head = 4, HandL = 7, HandR = 10;

    public static HitZone ZoneOf(byte bone) => bone switch
    {
        4 => HitZone.Head,
        <= 3 => HitZone.Torso,
        <= 10 => HitZone.Arm,
        _ => HitZone.Leg,
    };
}

/// <summary>Everything a client needs to build a puppet of one host enemy (sent reliably, again to late joiners).</summary>
public sealed class EnemyInfo
{
    public ushort Id;
    public string Class = "";    // game class path of the enemy actor, e.g. /Game/Blueprints/BP_Enemy.BP_Enemy_C
    public string Body = "", Head = "", Hair = "";   // skeletal mesh asset paths ("" = none)
    public string Mats = "";     // body material asset paths, ';' separated, slot order
    public byte Team;
    public float Scale = 1f;     // world scale of the enemy's mesh
    public float MaxHealth = 100, Health = 100;
    public Posture Posture;
    /// <summary>0 = a real enemy; 1 = an attack-preview "ghost pose" actor (visual only: never hit, never hits).</summary>
    public byte Kind;
    public const byte KindEnemy = 0, KindGhost = 1;

    public void Write(WireWriter w)
    {
        w.U16(Id); w.Str(Class, 128); w.Str(Body, 128); w.Str(Head, 128); w.Str(Hair, 128); w.Str(Mats, 320);
        w.U8(Team); w.F32(Scale); w.F32(MaxHealth); w.F32(Health); w.U8((byte)Posture); w.U8(Kind);
    }

    public static EnemyInfo Read(ref WireReader r)
    {
        var e = new EnemyInfo
        {
            Id = r.U16(), Class = r.Str(), Body = r.Str(), Head = r.Str(), Hair = r.Str(), Mats = r.Str(),
            Team = r.U8(), Scale = r.F32(), MaxHealth = r.F32(), Health = r.F32(), Posture = (Posture)Math.Min(r.U8(), (byte)4), Kind = Math.Min(r.U8(), KindGhost),
        };
        if (!float.IsFinite(e.Scale) || e.Scale < 0.1f || e.Scale > 10f) e.Scale = 1f;
        if (!float.IsFinite(e.MaxHealth) || e.MaxHealth <= 0) e.MaxHealth = 100;
        if (!float.IsFinite(e.Health)) e.Health = e.MaxHealth;
        return e;
    }

    public EnemyInfo Clone() => (EnemyInfo)MemberwiseClone();
}

/// <summary>One streamed pose of an enemy: actor transform plus <see cref="EnemyBones"/> in world space.</summary>
public sealed class EnemyPose
{
    public ushort Id;
    public uint TimeMs;                 // host clock
    public Vector3 Root;                // actor location, cm
    public Quaternion RootRot = Quaternion.Identity;
    public Posture Posture;
    public List<BoneSample> Bones = new();

    public const int MaxBones = 32;

    public void Write(WireWriter w)
    {
        w.U16(Id); w.U32(TimeMs); Protocol.WriteVec(w, Root); w.U32(PoseCodec.PackQuat(RootRot)); w.U8((byte)Posture);
        int n = Math.Min(Bones.Count, MaxBones);
        w.U8((byte)n);
        for (int i = 0; i < n; i++)
        {
            var b = Bones[i];
            var d = (b.Position - Root) * 2f;               // 0.5 cm steps, +-163 m around the root
            w.U8(b.BoneId); w.I16(Clamp(d.X)); w.I16(Clamp(d.Y)); w.I16(Clamp(d.Z)); w.U32(PoseCodec.PackQuat(b.Rotation));
        }
    }

    public static EnemyPose Read(ref WireReader r)
    {
        var p = new EnemyPose { Id = r.U16(), TimeMs = r.U32(), Root = Protocol.ReadVec(ref r) };
        p.RootRot = PoseCodec.UnpackQuat(r.U32());
        p.Posture = (Posture)Math.Min(r.U8(), (byte)4);
        int n = r.U8();
        if (n > MaxBones) throw new WireException("too many enemy bones");
        for (int i = 0; i < n; i++)
        {
            byte id = r.U8();
            var d = new Vector3(r.I16(), r.I16(), r.I16()) / 2f;
            p.Bones.Add(new BoneSample(id, p.Root + d, PoseCodec.UnpackQuat(r.U32())));
        }
        return p;
    }

    static short Clamp(float v) => (short)Math.Clamp(MathF.Round(v), short.MinValue, short.MaxValue);

    public EnemyPose Clone() { var p = (EnemyPose)MemberwiseClone(); p.Bones = new List<BoneSample>(Bones); return p; }

    public static EnemyPose Lerp(EnemyPose a, EnemyPose b, float t)
    {
        var r = new EnemyPose
        {
            Id = b.Id, TimeMs = (uint)(a.TimeMs + (b.TimeMs - a.TimeMs) * t),
            Root = Vector3.Lerp(a.Root, b.Root, t), RootRot = Quaternion.Slerp(a.RootRot, b.RootRot, t),
            Posture = t < 0.5f ? a.Posture : b.Posture,
        };
        foreach (var bone in (t < 0.5f ? a : b).Bones)
        {
            int ia = a.Bones.FindIndex(x => x.BoneId == bone.BoneId), ib = b.Bones.FindIndex(x => x.BoneId == bone.BoneId);
            if (ia < 0 || ib < 0) { r.Bones.Add(bone); continue; }
            r.Bones.Add(new BoneSample(bone.BoneId, Vector3.Lerp(a.Bones[ia].Position, b.Bones[ib].Position, t),
                Quaternion.Slerp(a.Bones[ia].Rotation, b.Bones[ib].Rotation, t)));
        }
        return r;
    }
}

/// <summary>Snapshot interpolation for one enemy (host clock stamps, receiver-side offset estimate, like the player buffers).</summary>
public sealed class EnemyBuffer
{
    public int DelayMs { get; set; } = 140;          // enemies stream at ~15 Hz: render ~2 snapshots behind
    public float SnapDistanceCm { get; set; } = 400f;
    readonly List<EnemyPose> _s = new();
    double _offset = double.NaN;

    public int Count => _s.Count;

    public void Add(EnemyPose p, double localNowMs)
    {
        if (_s.Count > 1 && unchecked((int)(p.TimeMs - _s[0].TimeMs)) < 0) return;   // older than what we already render from
        double off = p.TimeMs - localNowMs;
        _offset = double.IsNaN(_offset) ? off : Math.Max(off, _offset - 0.02);
        int i = _s.Count;
        while (i > 0 && unchecked((int)(_s[i - 1].TimeMs - p.TimeMs)) > 0) i--;
        if (i > 0 && _s[i - 1].TimeMs == p.TimeMs) return;
        _s.Insert(i, p);
        if (_s.Count > 32) _s.RemoveAt(0);
    }

    public EnemyPose? Sample(double localNowMs)
    {
        if (_s.Count == 0) return null;
        double t = localNowMs + _offset - DelayMs;
        while (_s.Count > 2 && _s[1].TimeMs <= t) _s.RemoveAt(0);
        var a = _s[0];
        if (_s.Count == 1 || t <= a.TimeMs) return a;
        var b = _s[1];
        if (t >= b.TimeMs) return b;                       // no newer data yet: hold (a stopped enemy is the common case)
        if (Vector3.Distance(a.Root, b.Root) > SnapDistanceCm) return t - a.TimeMs < b.TimeMs - t ? a : b;
        return EnemyPose.Lerp(a, b, (float)((t - a.TimeMs) / Math.Max(1.0, b.TimeMs - a.TimeMs)));
    }
}

/// <summary>The session's record of one host enemy (host: authoritative copy; client: what the host told us).</summary>
public sealed class NetEnemy
{
    public EnemyInfo Info = new();
    public EnemyPose? Last;                    // newest pose (host: as published by the game; client: as received)
    public readonly EnemyBuffer Buffer = new();
    public double LastUpdateMs;
    public ushort Id => Info.Id;
    public float Health => Info.Health;
    public Posture Posture => Info.Posture;
    public bool Dead => Info.Posture == Posture.Dead;
    public bool IsGhost => Info.Kind == EnemyInfo.KindGhost;
    internal readonly Dictionary<(byte attacker, Limb limb), double> HitAt = new();
    internal readonly Dictionary<byte, double> StrikeAt = new();
}

/// <summary>An accepted player hit on an enemy: the host's game applies it to the real enemy.</summary>
public sealed class EnemyHitEvent
{
    public ushort EnemyId;
    public byte AttackerId;
    public Limb Limb;
    public HitZone Zone;
    public byte Bone;              // nearest streamed bone to the impact (index into EnemyBones.Names)
    public float Damage;           // in the player-health scale (100 = a full player); Lua rescales to the enemy's max health
    public Vector3 Impulse;        // kg*cm/s, same convention as DamageEvent.Impulse
    public Vector3 ImpactPoint;
    public float StunSeconds;
}

public sealed class EnemyConfig
{
    public float DamageScale = 1f;            // host enemy damage vs the PvP curve
    public float HitRadius = 65f;             // claimed impact may be this far from the nearest streamed bone
    public float RootHitRadius = 130f;        // ... or from the root when no bones were streamed yet
    public int HitCooldownMs = 220;
    public float StrikeDamageScale = 0.7f;    // enemy fist vs player, relative to the PvP curve
    public int StrikeCooldownMs = 700;        // per enemy and target
    public float StrikeMinSpeed = 220f, StrikeMaxSpeed = 3000f;
    public float StrikeReachSlack = 15f;
    public const byte AttackerId = 255;       // DamageEvent.AttackerId used for damage dealt by enemies
}

/// <summary>Host-side validation of players hitting enemies and of enemies hitting remote players.</summary>
public static class EnemyCombat
{
    public static (HitVerdict verdict, EnemyHitEvent? evt) EvaluateHit(CombatAuthority combat, EnemyConfig cfg, byte attackerId,
        HitClaim c, NetEnemy enemy, double nowMs)
    {
        var cc = combat.Config;
        if (!combat.Players.TryGetValue(attackerId, out var atk)) return (HitVerdict.UnknownPlayer, null);
        if (c.ClaimId <= atk.LastClaimId) return (HitVerdict.Duplicate, null);
        atk.LastClaimId = c.ClaimId;
        if (!atk.Alive || atk.Posture == Posture.Ragdoll) return (HitVerdict.AttackerDead, null);
        if (enemy.IsGhost) return (HitVerdict.UnknownEnemy, null);
        if (enemy.Dead) return (HitVerdict.EnemyDead, null);
        if (enemy.HitAt.TryGetValue((attackerId, c.Limb), out var last) && nowMs - last < cfg.HitCooldownMs) return (HitVerdict.Cooldown, null);

        float speed = c.ImpactVelocity.Length();
        if (!float.IsFinite(speed) || speed > cc.MaxHumanLimbSpeed) return (HitVerdict.SpeedImplausible, null);
        if (speed < cc.MinDamageSpeed) return (HitVerdict.TooSlow, null);

        // The attacker's limb must really have been at the claimed point (same rewind as player vs player).
        var latest = atk.History.Latest;
        if (latest == null) return (HitVerdict.LimbNotThere, null);
        if (unchecked((int)(latest.TimeMs - c.AttackerTimeMs)) > cc.MaxRewindMs + 200) return (HitVerdict.TooOld, null);
        var ap = atk.History.At(c.AttackerTimeMs);
        if (ap == null) return (HitVerdict.LimbNotThere, null);
        if (c.Limb is Limb.LeftHand or Limb.RightHand or Limb.Weapon)
        {
            var hand = c.Limb == Limb.LeftHand ? ap.LeftHand.Position : ap.RightHand.Position;
            var vel = c.Limb == Limb.LeftHand ? ap.LeftHandVelocity : ap.RightHandVelocity;
            float lever = 1f;
            if (c.Limb == Limb.Weapon)
            {
                if (Vector3.Distance(ap.LeftHand.Position, c.ImpactPoint) < Vector3.Distance(hand, c.ImpactPoint)) { hand = ap.LeftHand.Position; vel = ap.LeftHandVelocity; }
                lever = cc.WeaponLever;
            }
            if (Vector3.Distance(hand, c.ImpactPoint) > (c.Limb == Limb.Weapon ? cc.WeaponReach : cc.HandTolerance)) return (HitVerdict.LimbNotThere, null);
            if (speed > MathF.Max(vel.Length() * lever, cc.MinDamageSpeed) / cc.SpeedSlack) return (HitVerdict.SpeedImplausible, null);
        }
        else if (Vector3.Distance(ap.RootPosition, c.ImpactPoint) > 160f) return (HitVerdict.LimbNotThere, null);

        // The point must be on the enemy's body as the host last saw it (the client rendered ~140 ms in the past: loose radius).
        byte bone = 0; float dist;
        if (enemy.Last is { Bones.Count: > 0 } lp)
        {
            dist = float.MaxValue;
            foreach (var b in lp.Bones) { float d = Vector3.Distance(b.Position, c.ImpactPoint); if (d < dist) { dist = d; bone = b.BoneId; } }
            if (dist > cfg.HitRadius) return (HitVerdict.EnemyNotThere, null);
        }
        else if (enemy.Last is { } rp) { if (Vector3.Distance(rp.Root, c.ImpactPoint) > cfg.RootHitRadius) return (HitVerdict.EnemyNotThere, null); }
        else return (HitVerdict.EnemyNotThere, null);

        var zone = EnemyBones.ZoneOf(bone);
        float dmg = combat.ComputeDamage(c, zone, speed) * cfg.DamageScale;
        enemy.HitAt[(attackerId, c.Limb)] = nowMs;
        var dir = speed > 0 ? c.ImpactVelocity / speed : Vector3.UnitX;
        var evt = new EnemyHitEvent
        {
            EnemyId = enemy.Id, AttackerId = attackerId, Limb = c.Limb, Zone = zone, Bone = bone, Damage = dmg, ImpactPoint = c.ImpactPoint,
            Impulse = dir * speed * cc.ImpulsePerSpeed * (1f + c.WeaponMass * 0.5f),
            StunSeconds = dmg >= cc.StunDamageThreshold || (zone == HitZone.Head && speed >= cc.FullDamageSpeed * 0.7f) ? cc.StunSeconds : 0f,
        };
        return (HitVerdict.Accepted, evt);
    }

    /// <summary>
    /// The host's game saw an enemy fist/foot reach a remote player's body. Checked against the poses the host holds for that player;
    /// returns the damage event to broadcast (attacker <see cref="EnemyConfig.AttackerId"/>) and updates the player's health.
    /// </summary>
    public static (HitVerdict verdict, DamageEvent? evt) EvaluateStrike(CombatAuthority combat, EnemyConfig cfg, NetEnemy enemy,
        byte targetId, Limb limb, Vector3 point, Vector3 velocity, double nowMs)
    {
        var cc = combat.Config;
        if (!combat.Players.TryGetValue(targetId, out var tgt)) return (HitVerdict.UnknownPlayer, null);
        if (enemy.IsGhost) return (HitVerdict.UnknownEnemy, null);
        if (enemy.Dead) return (HitVerdict.EnemyDead, null);
        if (!tgt.Alive) return (HitVerdict.TargetDead, null);
        if (combat.CanHit != null && !combat.CanHit(EnemyConfig.AttackerId, targetId)) return (HitVerdict.NotInFight, null);
        if (enemy.StrikeAt.TryGetValue(targetId, out var last) && nowMs - last < cfg.StrikeCooldownMs) return (HitVerdict.Cooldown, null);
        float speed = velocity.Length();
        if (!float.IsFinite(speed) || speed > cfg.StrikeMaxSpeed) return (HitVerdict.SpeedImplausible, null);
        if (speed < cfg.StrikeMinSpeed) return (HitVerdict.TooSlow, null);
        var pose = tgt.History.Latest;
        if (pose == null) return (HitVerdict.TargetNotThere, null);
        var zone = CombatAuthority.ClassifyZone(pose, point, out float dist);
        if (dist > (zone == HitZone.Head ? cc.HeadRadius : cc.BodyRadius) + cfg.StrikeReachSlack) return (HitVerdict.TargetNotThere, null);

        float dmg = combat.ComputeDamage(new HitClaim { Limb = limb }, zone, speed) * cfg.StrikeDamageScale;
        enemy.StrikeAt[targetId] = nowMs;
        tgt.Health = MathF.Max(0, tgt.Health - dmg);
        var dir = speed > 0 ? velocity / speed : Vector3.UnitX;
        var evt = new DamageEvent
        {
            AttackerId = EnemyConfig.AttackerId, TargetId = targetId, Limb = limb, Zone = zone, Damage = dmg, NewHealth = tgt.Health,
            Impulse = dir * speed * cc.ImpulsePerSpeed, ImpactPoint = point,
        };
        if (tgt.Health <= 0)
        {
            evt.KnockedOut = true; tgt.Posture = Posture.Dead; tgt.Deaths++;
            tgt.RespawnAtMs = nowMs + combat.Settings.RespawnSeconds * 1000;
        }
        else if (dmg >= cc.StunDamageThreshold)
        {
            evt.StunSeconds = cc.StunSeconds; tgt.Posture = Posture.Stunned; tgt.StunUntilMs = nowMs + cc.StunSeconds * 1000;
        }
        return (HitVerdict.Accepted, evt);
    }
}
