using System.Numerics;

namespace HaymakerMP.Core;

/// <summary>
/// Turns arrivals of sender-clock-stamped snapshots into a smooth render clock (in the sender's clock).
/// <list type="bullet">
/// <item>Offset (senderClock - localClock) = the least-delayed arrival over the last 1-2 s. A lasting latency change
/// (Wi-Fi roaming, Steam switching to a relay) is followed within 2 s instead of starving the buffer for a minute.</item>
/// <item>Jitter = how much later than that best arrival packets typically land. On a jittery link the render delay
/// grows above the configured minimum so the buffer doesn't run dry; on a clean link it stays at the minimum.</item>
/// <item>The render time slews toward its target at up to ±5 % playback speed, so corrections never show as jumps.</item>
/// </list>
/// </summary>
public sealed class ClockSync
{
    public double WindowMs { get; set; } = 1000;
    public double MaxSlew { get; set; } = 0.05;
    public double SnapMs { get; set; } = 250;
    public int MaxDelayMs { get; set; } = 300;

    double _cur = double.NegativeInfinity, _prev = double.NegativeInfinity, _bucketStart = double.NaN;
    double _renderOffset = double.NaN, _lastStep = double.NaN;
    uint _lastSenderTime; bool _hasSender;

    /// <summary>Mean lateness of arrivals behind the best one (ms).</summary>
    public double JitterMs { get; private set; }
    /// <summary>Mean spacing of the sender's snapshots (ms).</summary>
    public double IntervalMs { get; private set; } = 25;
    public bool HasData => !double.IsNaN(_renderOffset);
    double TargetOffset => Math.Max(_cur, _prev);

    public void Observe(uint senderTimeMs, double localNowMs)
    {
        // Only in-order data says anything about the current delay: a stale or duplicate packet arriving after a
        // pause would otherwise look like a huge latency jump and drag the render clock seconds into the past.
        if (_hasSender && unchecked((int)(senderTimeMs - _lastSenderTime)) <= 0) return;
        double off = senderTimeMs - localNowMs;
        if (double.IsNaN(_bucketStart) || localNowMs - _bucketStart >= WindowMs)
        {
            bool stale = !double.IsNaN(_bucketStart) && localNowMs - _bucketStart >= 2 * WindowMs;
            _prev = stale ? double.NegativeInfinity : _cur;
            _cur = double.NegativeInfinity; _bucketStart = localNowMs;
        }
        if (off > _cur) _cur = off;
        JitterMs += (Math.Min(TargetOffset - off, 500) - JitterMs) * 0.05;
        if (_hasSender) IntervalMs += (Math.Clamp(unchecked((int)(senderTimeMs - _lastSenderTime)), 5, 500) - IntervalMs) * 0.1;
        _lastSenderTime = senderTimeMs; _hasSender = true;
    }

    /// <summary>Render delay actually used: the configured minimum, raised on jittery links (max <see cref="MaxDelayMs"/>).</summary>
    public double EffectiveDelay(int minDelayMs) =>
        Math.Clamp(Math.Max(minDelayMs, IntervalMs * 1.5 + JitterMs * 3 + 10), minDelayMs, Math.Max(minDelayMs, MaxDelayMs));

    /// <summary>Sender-clock time to render at local time <paramref name="localNowMs"/>.</summary>
    public double RenderTime(double localNowMs, int minDelayMs)
    {
        double target = TargetOffset - EffectiveDelay(minDelayMs);
        if (double.IsNaN(_renderOffset) || Math.Abs(target - _renderOffset) > SnapMs) _renderOffset = target;
        else
        {
            double step = Math.Max(0, localNowMs - _lastStep) * MaxSlew;
            _renderOffset += Math.Clamp(target - _renderOffset, -step, step);
        }
        _lastStep = localNowMs;
        return localNowMs + _renderOffset;
    }
}

/// <summary>
/// Snapshot interpolation for one remote player.
/// Samples are time-stamped with the *sender's* clock; <see cref="ClockSync"/> maps them to a smooth render clock
/// running (adaptive) Delay behind the newest data.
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
    private readonly ClockSync _sync = new();
    private ushort _lastSeq;
    private bool _hasSeq;

    // Keep sequence and clock continuity across travel on the same connection.
    internal void ClearSamples() => _samples.Clear();
    public int Count => _samples.Count;
    public ClockSync Clock => _sync;

    /// <summary>Add a received pose. <paramref name="localNowMs"/> is the receiver clock.</summary>
    public bool Add(PlayerPose p, double localNowMs)
    {
        // Drop stale / duplicate packets (seq is 16-bit, compare with wraparound).
        if (_hasSeq && (short)(p.Seq - _lastSeq) <= 0) return false;
        _lastSeq = p.Seq; _hasSeq = true;

        _sync.Observe(p.TimeMs, localNowMs);

        int i = _samples.Count;
        while (i > 0 && unchecked((int)(_samples[i - 1].TimeMs - p.TimeMs)) > 0) i--;
        _samples.Insert(i, p);
        if (_samples.Count > Capacity) _samples.RemoveAt(0);
        return true;
    }

    /// <summary>Returns the pose to render now, or null if nothing has been received.</summary>
    public PlayerPose? Sample(double localNowMs)
    {
        if (_samples.Count == 0) return null;
        double renderT = _sync.RenderTime(localNowMs, DelayMs);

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
