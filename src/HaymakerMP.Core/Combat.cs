using System.Numerics;

namespace HaymakerMP.Core;

/// <summary>
/// Tunables for host-side hit validation and damage. Defaults are a first pass; the damage curve is
/// meant to be re-fitted to Haymaker's own Blueprint values (BP_Enemy surface-damage mapping) once dumped.
/// All distances cm, speeds cm/s.
/// </summary>
public sealed class CombatConfig
{
    public float MinDamageSpeed = 200f;       // 2 m/s: slower contact is a touch, not a strike
    public float MaxHumanLimbSpeed = 2500f;   // 25 m/s: anything faster is rejected as invalid
    public float FullDamageSpeed = 900f;      // 9 m/s: a hard committed punch
    public float MaxBaseDamage = 22f;         // bare-hand punch at FullDamageSpeed to torso
    public float HeadMultiplier = 1.6f, TorsoMultiplier = 1.0f, ArmMultiplier = 0.45f, LegMultiplier = 0.6f;
    public float KickMultiplier = 1.3f;
    public float BlockMultiplier = 0.2f;
    public float BlockRadius = 18f;           // a defender hand this close to the impact point blocks it
    public float HandTolerance = 30f;         // attacker limb must have been within this of the claimed impact
    public float HeadRadius = 25f, BodyRadius = 40f;
    public int MaxRewindMs = 350;             // how far the target is rewound (what the attacker saw)
    public int MaxClaimAgeMs = 1200;          // a claim may arrive this late behind the attacker's newest pose (lost + resent)
    public int LimbCooldownMs = 220;          // one swing produces one hit per target
    public float ImpulsePerSpeed = 6f;        // kg-equivalent; impulse = dir * speed * this
    public float StunDamageThreshold = 18f;
    public float StunSeconds = 1.2f;
    public float WeaponReach = 130f;          // hand-to-impact distance allowed for held weapons
    public float WeaponLever = 2.5f;          // weapon far end vs hand speed
    public float SpeedSlack = 0.6f;           // claimed speed may exceed the host-observed speed by 1/0.6
    public int SpeedWindowBeforeMs = 120;     // host-observed speed = peak over [impact - before, impact + after]: a fist
    public int SpeedWindowAfterMs = 40;       //   is fastest just before contact, not at the interpolated contact instant
    public float TimingSlackMs = 20f;         // hand-position tolerance grows by this much travel at the claimed speed
}

/// <summary>Host-side history of a player's received poses, indexed by the sender's clock.</summary>
public sealed class PoseHistory
{
    readonly PlayerPose[] _ring = new PlayerPose[96];   // ~2-3 s at 30-45 Hz
    int _head, _count;

    internal void Clear() => _head = _count = 0;
    public void Add(PlayerPose p) { _ring[_head] = p; _head = (_head + 1) % _ring.Length; if (_count < _ring.Length) _count++; }

    public PlayerPose? Latest => _count == 0 ? null : _ring[(_head - 1 + _ring.Length) % _ring.Length];

    /// <summary>
    /// Fastest the given hand moved between sender times <paramref name="from"/> and <paramref name="to"/>: the larger of the
    /// reported velocities and the speed implied by consecutive positions (catches a velocity field that lags the motion).
    /// </summary>
    public float PeakHandSpeed(bool left, uint from, uint to)
    {
        float peak = 0;
        PlayerPose? prev = null;
        for (int i = _count - 1; i >= 0; i--)                    // oldest to newest
        {
            var p = _ring[(_head - 1 - i + 2 * _ring.Length) % _ring.Length];
            bool inside = unchecked((int)(p.TimeMs - from)) >= 0 && unchecked((int)(to - p.TimeMs)) >= 0;
            if (inside)
            {
                peak = MathF.Max(peak, (left ? p.LeftHandVelocity : p.RightHandVelocity).Length());
                if (prev != null)
                {
                    int dt = unchecked((int)(p.TimeMs - prev.TimeMs));
                    if (dt >= 5 && dt <= 100)
                    {
                        var a = left ? prev.LeftHand.Position : prev.RightHand.Position;
                        var b = left ? p.LeftHand.Position : p.RightHand.Position;
                        peak = MathF.Max(peak, Vector3.Distance(a, b) * 1000f / dt);
                    }
                }
            }
            prev = p;
        }
        return peak;
    }

    /// <summary>Pose at sender time t (interpolated), or null if t is outside the stored window.</summary>
    public PlayerPose? At(uint t)
    {
        PlayerPose? before = null, after = null;
        for (int i = 0; i < _count; i++)
        {
            var p = _ring[(_head - 1 - i + 2 * _ring.Length) % _ring.Length];
            int d = unchecked((int)(p.TimeMs - t));
            if (d <= 0 && (before == null || unchecked((int)(p.TimeMs - before.TimeMs)) > 0)) before = p;
            if (d >= 0 && (after == null || unchecked((int)(p.TimeMs - after.TimeMs)) < 0)) after = p;
        }
        if (before == null && after == null) return null;
        if (before == null) return unchecked((int)(after!.TimeMs - t)) < 50 ? after : null; // older than history
        if (after == null || before == after) return before;                                 // newest sample (hold)
        float f = (float)unchecked((int)(t - before.TimeMs)) / Math.Max(1, unchecked((int)(after.TimeMs - before.TimeMs)));
        return InterpolationBuffer.Lerp(before, after, f);
    }
}

public sealed class CombatantState
{
    public byte Id;
    public float Health;
    public Posture Posture;
    public bool Alive => Posture != Posture.Dead;
    public double StunUntilMs, RespawnAtMs;
    public uint LastClaimId;
    public int Kills, Deaths;
    public readonly Dictionary<(Limb, byte), double> LastHitAt = new();   // attacker-clock time of the last accepted hit
    public readonly PoseHistory History = new();
}

public enum HitVerdict { Accepted, Duplicate, Cooldown, UnknownPlayer, SelfHit, TargetDead, AttackerDead, PvpDisabled, SpeedImplausible, TooSlow, LimbNotThere, TargetNotThere, TooOld, NotInFight,
    UnknownEnemy, EnemyDead, EnemyNotThere }

/// <summary>
/// Authoritative combat on the host. Clients only claim hits; this class checks each claim against the
/// poses the host itself received (rewound to the claimed times) and is the only place health changes.
/// </summary>
public sealed class CombatAuthority
{
    public CombatConfig Config { get; } = new();
    public ServerSettings Settings { get; set; } = new();
    public Dictionary<byte, CombatantState> Players { get; } = new();
    /// <summary>Optional rule on who may hit whom (MMA: only the two fighters, only during a round).</summary>
    public Func<byte, byte, bool>? CanHit { get; set; }
    /// <summary>False when a game mode decides when knocked-out players get up (MMA).</summary>
    public bool AutoRespawn { get; set; } = true;

    /// <summary>Set health and stand the player up (also revives a knocked-out player).</summary>
    public CombatantState? Revive(byte id, float health)
    {
        if (!Players.TryGetValue(id, out var s)) return null;
        s.Health = Math.Clamp(health, 1, Settings.StartHealth);
        s.Posture = Posture.Standing; s.LastHitAt.Clear(); s.StunUntilMs = 0;
        return s;
    }

    public CombatantState AddPlayer(byte id)
    {
        var s = new CombatantState { Id = id, Health = Settings.StartHealth, Posture = Posture.Standing };
        Players[id] = s;
        return s;
    }

    public void RemovePlayer(byte id) => Players.Remove(id);

    public void RecordPose(byte id, PlayerPose p)
    {
        if (Players.TryGetValue(id, out var s)) s.History.Add(p);
    }

    public (HitVerdict verdict, DamageEvent? evt) Evaluate(byte attackerId, HitClaim c, double hostNowMs)
    {
        var cfg = Config;
        if (!Settings.PvpEnabled) return (HitVerdict.PvpDisabled, null);
        if (!Players.TryGetValue(attackerId, out var atk) || !Players.TryGetValue(c.TargetId, out var tgt)) return (HitVerdict.UnknownPlayer, null);
        if (attackerId == c.TargetId) return (HitVerdict.SelfHit, null);
        if (CanHit != null && !CanHit(attackerId, c.TargetId)) return (HitVerdict.NotInFight, null);
        if (c.ClaimId <= atk.LastClaimId) return (HitVerdict.Duplicate, null);
        atk.LastClaimId = c.ClaimId;
        if (!atk.Alive || atk.Posture == Posture.Ragdoll) return (HitVerdict.AttackerDead, null);
        if (!tgt.Alive) return (HitVerdict.TargetDead, null);

        // Cooldown runs on the attacker's clock: network jitter or a retransmit can't turn one swing into two hits.
        if (atk.LastHitAt.TryGetValue((c.Limb, c.TargetId), out var last) && unchecked((int)(c.AttackerTimeMs - (uint)last)) < cfg.LimbCooldownMs)
            return (HitVerdict.Cooldown, null);

        float speed = c.ImpactVelocity.Length();
        if (!float.IsFinite(speed) || speed > cfg.MaxHumanLimbSpeed) return (HitVerdict.SpeedImplausible, null);
        if (speed < cfg.MinDamageSpeed) return (HitVerdict.TooSlow, null);

        var limbVerdict = CheckAttackerLimb(atk, c, speed);
        if (limbVerdict != null) return (limbVerdict.Value, null);

        // Rewind the target to what the attacker was seeing and check the impact point is on its body.
        var tgtLatest = tgt.History.Latest;
        if (tgtLatest == null) return (HitVerdict.TargetNotThere, null);
        uint tgtTime = unchecked((int)(tgtLatest.TimeMs - c.TargetTimeMs)) > cfg.MaxRewindMs
            ? tgtLatest.TimeMs - (uint)cfg.MaxRewindMs : c.TargetTimeMs;
        var tgtPose = tgt.History.At(tgtTime) ?? tgtLatest;
        var zone = ClassifyZone(tgtPose, c.ImpactPoint, out float distToBody);
        if (distToBody > (zone == HitZone.Head ? cfg.HeadRadius : cfg.BodyRadius)) return (HitVerdict.TargetNotThere, null);

        // Blocking: a defender hand near the impact point absorbs most of it.
        bool blocked = zone is HitZone.Head or HitZone.Torso &&
            (Vector3.Distance(tgtPose.LeftHand.Position, c.ImpactPoint) < cfg.BlockRadius ||
             Vector3.Distance(tgtPose.RightHand.Position, c.ImpactPoint) < cfg.BlockRadius);
        if (blocked) zone = HitZone.Arm;

        float dmg = ComputeDamage(c, zone, speed);
        if (blocked) dmg *= cfg.BlockMultiplier;

        atk.LastHitAt[(c.Limb, c.TargetId)] = c.AttackerTimeMs;
        tgt.Health = MathF.Max(0, tgt.Health - dmg);
        var dir = speed > 0 ? c.ImpactVelocity / speed : Vector3.UnitX;
        var evt = new DamageEvent
        {
            AttackerId = attackerId, TargetId = c.TargetId, Limb = c.Limb, Zone = zone, Damage = dmg, NewHealth = tgt.Health,
            Impulse = dir * speed * cfg.ImpulsePerSpeed * (blocked ? 0.35f : 1f) * (1f + c.WeaponMass * 0.5f),
            ImpactPoint = c.ImpactPoint, Blocked = blocked,
        };
        if (tgt.Health <= 0)
        {
            evt.KnockedOut = true;
            tgt.Posture = Posture.Dead;
            tgt.Deaths++; atk.Kills++;
            tgt.RespawnAtMs = hostNowMs + Settings.RespawnSeconds * 1000;
        }
        else if (!blocked && (dmg >= cfg.StunDamageThreshold || (zone == HitZone.Head && speed >= cfg.FullDamageSpeed * 0.7f)))
        {
            evt.StunSeconds = cfg.StunSeconds;
            tgt.Posture = Posture.Stunned;
            tgt.StunUntilMs = hostNowMs + cfg.StunSeconds * 1000;
        }
        return (HitVerdict.Accepted, evt);
    }

    /// <summary>
    /// Rewind the attacker to the claimed impact time and check the limb was really there, moving about as fast as
    /// claimed. Null = plausible. Shared by player-vs-player and player-vs-enemy hits.
    /// </summary>
    public HitVerdict? CheckAttackerLimb(CombatantState atk, HitClaim c, float speed)
    {
        var cfg = Config;
        var atkLatest = atk.History.Latest;
        if (atkLatest == null) return HitVerdict.LimbNotThere;
        if (unchecked((int)(atkLatest.TimeMs - c.AttackerTimeMs)) > cfg.MaxClaimAgeMs) return HitVerdict.TooOld;
        var atkPose = atk.History.At(c.AttackerTimeMs);
        if (atkPose == null) return HitVerdict.LimbNotThere;
        if (c.Limb is Limb.LeftHand or Limb.RightHand or Limb.Weapon)
        {
            bool left = c.Limb == Limb.LeftHand;
            var hand = left ? atkPose.LeftHand.Position : atkPose.RightHand.Position;
            float lever = 1f;
            if (c.Limb == Limb.Weapon)
            {
                // A weapon can be in either hand; use the one nearer the impact. Its far end moves
                // faster than the hand holding it (lever), so allow up to WeaponLever x hand speed.
                if (Vector3.Distance(atkPose.LeftHand.Position, c.ImpactPoint) < Vector3.Distance(hand, c.ImpactPoint))
                { hand = atkPose.LeftHand.Position; left = true; }
                lever = cfg.WeaponLever;
            }
            // Weapons extend past the hand; a fast fist travels a few cm in the claim's timing uncertainty.
            float reach = (c.Limb == Limb.Weapon ? cfg.WeaponReach : cfg.HandTolerance) + speed / lever * cfg.TimingSlackMs / 1000f;
            if (Vector3.Distance(hand, c.ImpactPoint) > reach) return HitVerdict.LimbNotThere;
            // Host saw this hand move; claimed speed must be roughly consistent with the peak it received around impact.
            float seen = atk.History.PeakHandSpeed(left, c.AttackerTimeMs - (uint)cfg.SpeedWindowBeforeMs, c.AttackerTimeMs + (uint)cfg.SpeedWindowAfterMs);
            if (speed > MathF.Max(seen * lever, cfg.MinDamageSpeed) / cfg.SpeedSlack) return HitVerdict.SpeedImplausible;
        }
        else
        {
            // Kicks/knees: Haymaker infers legs from gestures; we only check the strike was near the attacker's body.
            if (Vector3.Distance(atkPose.RootPosition, c.ImpactPoint) > 160f) return HitVerdict.LimbNotThere;
        }
        return null;
    }

    public float ComputeDamage(HitClaim c, HitZone zone, float speed)
    {
        var cfg = Config;
        // Smooth ramp from MinDamageSpeed to FullDamageSpeed, mildly super-linear beyond.
        float t = (speed - cfg.MinDamageSpeed) / (cfg.FullDamageSpeed - cfg.MinDamageSpeed);
        float baseDmg = t <= 1 ? cfg.MaxBaseDamage * t * t * (3 - 2 * t) : cfg.MaxBaseDamage * MathF.Min(1.5f, MathF.Pow(t, 0.5f));
        // A validated contact at the threshold must survive rounding in the bridge.
        if (speed >= cfg.MinDamageSpeed) baseDmg = MathF.Max(baseDmg, cfg.MaxBaseDamage * 0.10f);
        float zoneMul = zone switch { HitZone.Head => cfg.HeadMultiplier, HitZone.Torso => cfg.TorsoMultiplier, HitZone.Arm => cfg.ArmMultiplier, _ => cfg.LegMultiplier };
        float limbMul = c.Limb is Limb.LeftFoot or Limb.RightFoot or Limb.Knee ? cfg.KickMultiplier : 1f;
        float weaponMul = 1f + MathF.Min(c.WeaponMass, 4f) * 0.35f;
        return baseDmg * zoneMul * limbMul * weaponMul;
    }

    /// <summary>Head = sphere around the HMD; torso = capsule from head down to ~1 m below it.</summary>
    public static HitZone ClassifyZone(PlayerPose p, Vector3 point, out float distance)
    {
        var head = p.Head.Position - new Vector3(0, 0, 8);   // HMD sits in front of/above the skull centre
        float dHead = Vector3.Distance(head, point);
        var neck = head - new Vector3(0, 0, 20);
        var hips = new Vector3(head.X, head.Y, MathF.Max(p.RootPosition.Z, head.Z - 90));
        float dTorso = DistToSegment(point, neck, hips);
        if (dHead <= dTorso) { distance = dHead; return HitZone.Head; }
        distance = dTorso;
        return point.Z < hips.Z + 10 ? HitZone.Leg : HitZone.Torso;
    }

    static float DistToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a; float len2 = ab.LengthSquared();
        float t = len2 < 1e-4f ? 0 : Math.Clamp(Vector3.Dot(p - a, ab) / len2, 0, 1);
        return Vector3.Distance(p, a + ab * t);
    }

    /// <summary>Advance timers (stun recovery, respawn). Returns players whose state changed.</summary>
    public List<CombatantState> Tick(double hostNowMs)
    {
        var changed = new List<CombatantState>();
        foreach (var s in Players.Values)
        {
            if (s.Posture == Posture.Stunned && hostNowMs >= s.StunUntilMs) { s.Posture = Posture.Standing; changed.Add(s); }
            else if (s.Posture == Posture.Dead && AutoRespawn && hostNowMs >= s.RespawnAtMs)
            {
                s.Posture = Posture.Standing; s.Health = Settings.StartHealth; s.LastHitAt.Clear(); changed.Add(s);
            }
        }
        return changed;
    }
}
