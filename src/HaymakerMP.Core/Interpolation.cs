using System.Numerics;

namespace HaymakerMP.Core;

/// <summary>
/// Snapshot interpolation for one remote player.
/// Samples are time-stamped with the *sender's* clock; we estimate the clock offset from arrivals
/// (min-filtered, so jitter only ever adds delay) and render at (estimatedSenderNow - Delay).
/// Missing packets are bridged by interpolating between neighbours; if the buffer runs dry we
/// extrapolate briefly (<= MaxExtrapolationMs) using hand velocities, then hold.
/// </summary>
public sealed class InterpolationBuffer
{
    /// <summary>Default for new buffers (sidecar config InterpDelayMs).</summary>
    public static int DefaultDelayMs { get; set; } = 90;
    public int DelayMs { get; set; } = DefaultDelayMs;   // ~3-4 packets at 40 Hz
    public int MaxExtrapolationMs { get; set; } = 150;
    public float SnapDistanceCm { get; set; } = 300f;  // larger root jumps are teleports, not motion
    public int Capacity { get; } = 64;

    private readonly List<PlayerPose> _samples = new();
    private double _offsetMs = double.NaN;             // senderTime - localTime (best/min estimate)
    private ushort _lastSeq;
    private bool _hasSeq;

    public int Count => _samples.Count;

    /// <summary>Add a received pose. <paramref name="localNowMs"/> is the receiver clock.</summary>
    public void Add(PlayerPose p, double localNowMs)
    {
        // Drop stale / duplicate packets (seq is 16-bit, compare with wraparound).
        if (_hasSeq && (short)(p.Seq - _lastSeq) <= 0) return;
        _lastSeq = p.Seq; _hasSeq = true;

        double off = p.TimeMs - localNowMs;
        // Track the max offset (= least network delay seen); decay slowly so clock drift is followed.
        _offsetMs = double.IsNaN(_offsetMs) ? off : Math.Max(off, _offsetMs - 0.02);

        int i = _samples.Count;
        while (i > 0 && unchecked((int)(_samples[i - 1].TimeMs - p.TimeMs)) > 0) i--;
        _samples.Insert(i, p);
        if (_samples.Count > Capacity) _samples.RemoveAt(0);
    }

    /// <summary>Returns the pose to render now, or null if nothing has been received.</summary>
    public PlayerPose? Sample(double localNowMs)
    {
        if (_samples.Count == 0) return null;
        double renderT = localNowMs + _offsetMs - DelayMs;

        // Discard samples older than the one just before renderT (keep one for interpolation).
        while (_samples.Count > 2 && _samples[1].TimeMs <= renderT) _samples.RemoveAt(0);

        var a = _samples[0];
        if (renderT <= a.TimeMs || _samples.Count == 1)
        {
            if (renderT <= a.TimeMs) return a;
            return Extrapolate(a, renderT - a.TimeMs);
        }
        var b = _samples[1];
        if (renderT >= b.TimeMs) return Extrapolate(b, renderT - b.TimeMs);

        float t = (float)((renderT - a.TimeMs) / Math.Max(1.0, b.TimeMs - a.TimeMs));
        if (Vector3.Distance(a.RootPosition, b.RootPosition) > SnapDistanceCm) return t < 0.5f ? a : b;
        return Lerp(a, b, t);
    }

    private PlayerPose Extrapolate(PlayerPose p, double aheadMs)
    {
        float dt = (float)Math.Min(aheadMs, MaxExtrapolationMs) / 1000f;
        if (dt <= 0) return p;
        var q = p.Clone();
        // Damped: only half the velocity, so a lost "end of punch" packet doesn't overshoot far.
        q.LeftHand = q.LeftHand with { Position = q.LeftHand.Position + p.LeftHandVelocity * dt * 0.5f };
        q.RightHand = q.RightHand with { Position = q.RightHand.Position + p.RightHandVelocity * dt * 0.5f };
        return q;
    }

    public static PlayerPose Lerp(PlayerPose a, PlayerPose b, float t)
    {
        var r = new PlayerPose
        {
            Seq = b.Seq,
            TimeMs = (uint)(a.TimeMs + (b.TimeMs - a.TimeMs) * t),
            RootPosition = Vector3.Lerp(a.RootPosition, b.RootPosition, t),
            RootYawDeg = LerpAngle(a.RootYawDeg, b.RootYawDeg, t),
            Head = Lerp(a.Head, b.Head, t),
            LeftHand = Lerp(a.LeftHand, b.LeftHand, t),
            RightHand = Lerp(a.RightHand, b.RightHand, t),
            LeftHandVelocity = Vector3.Lerp(a.LeftHandVelocity, b.LeftHandVelocity, t),
            RightHandVelocity = Vector3.Lerp(a.RightHandVelocity, b.RightHandVelocity, t),
            Flags = t < 0.5f ? a.Flags : b.Flags,
        };
        // Bones: interpolate those present in both, otherwise take the nearer sample's.
        var nearer = t < 0.5f ? a : b;
        foreach (var bone in nearer.Bones)
        {
            int ia = a.Bones.FindIndex(x => x.BoneId == bone.BoneId);
            int ib = b.Bones.FindIndex(x => x.BoneId == bone.BoneId);
            if (ia < 0 || ib < 0) { r.Bones.Add(bone); continue; }
            var ba = a.Bones[ia]; var bb = b.Bones[ib];
            r.Bones.Add(new BoneSample(bone.BoneId, Vector3.Lerp(ba.Position, bb.Position, t), Quaternion.Slerp(ba.Rotation, bb.Rotation, t)));
        }
        return r;
    }

    static TrackedTransform Lerp(TrackedTransform a, TrackedTransform b, float t) =>
        new(Vector3.Lerp(a.Position, b.Position, t), Quaternion.Slerp(a.Rotation, b.Rotation, t));

    public static float LerpAngle(float a, float b, float t)
    {
        float d = ((b - a) % 360f + 540f) % 360f - 180f;
        return a + d * t;
    }
}
