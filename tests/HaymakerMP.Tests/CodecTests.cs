using System.Numerics;
using HaymakerMP.Core;

namespace HaymakerMP.Tests;

public class CodecTests
{
    static PlayerPose SamplePose(float x = 100, ushort seq = 1, uint t = 1000) => new()
    {
        Seq = seq, TimeMs = t,
        RootPosition = new Vector3(x, -250.5f, 90.25f), RootYawDeg = 123.4f,
        Head = new(new Vector3(x + 5, -250, 260), Quaternion.CreateFromYawPitchRoll(0.3f, 0.1f, -0.2f)),
        LeftHand = new(new Vector3(x + 40, -220, 180), Quaternion.CreateFromYawPitchRoll(1.1f, -0.5f, 0.7f)),
        RightHand = new(new Vector3(x + 45, -280, 175), Quaternion.CreateFromYawPitchRoll(-2.0f, 0.4f, 0.2f)),
        LeftHandVelocity = new Vector3(850, -20, 13), RightHandVelocity = new Vector3(-30, 0, 4),
        Flags = HandFlags.LeftGrip | HandFlags.Blocking | (HandFlags)0xC0, // fourth NPC preset
    };

    static float AngleDeg(Quaternion a, Quaternion b) =>
        2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0, 1)) * 180 / MathF.PI;

    [Fact]
    public void PoseRoundTripWithinPrecision()
    {
        var p = SamplePose();
        p.Bones.Add(new BoneSample(3, new Vector3(110, -240, 150), Quaternion.CreateFromYawPitchRoll(0.5f, 0.5f, 0.5f)));
        var w = new WireWriter(); PoseCodec.Write(w, p);
        Assert.Equal(64 + 11, w.Length);
        var r = new WireReader(w.Span);
        var q = PoseCodec.Read(ref r);
        Assert.Equal(0, r.Remaining);
        Assert.Equal(p.Seq, q.Seq); Assert.Equal(p.TimeMs, q.TimeMs); Assert.Equal(p.Flags, q.Flags);
        Assert.Equal(p.RootPosition, q.RootPosition);
        Assert.True(Vector3.Distance(p.LeftHand.Position, q.LeftHand.Position) < 0.1f);   // 1 mm
        Assert.True(Vector3.Distance(p.Head.Position, q.Head.Position) < 0.1f);
        Assert.True(AngleDeg(p.LeftHand.Rotation, q.LeftHand.Rotation) < 0.3f);
        Assert.True(AngleDeg(p.Head.Rotation, q.Head.Rotation) < 0.3f);
        Assert.True(Vector3.Distance(p.LeftHandVelocity, q.LeftHandVelocity) < 1f);
        Assert.InRange(q.RootYawDeg, 123.3f, 123.5f);
        Assert.Single(q.Bones);
        Assert.True(Vector3.Distance(p.Bones[0].Position, q.Bones[0].Position) < 0.1f);
    }

    [Fact]
    public void QuaternionPackingIsAccurateEverywhere()
    {
        var rng = new Random(7);
        float worst = 0;
        for (int i = 0; i < 20000; i++)
        {
            var q = Quaternion.Normalize(new Quaternion((float)rng.NextDouble() * 2 - 1, (float)rng.NextDouble() * 2 - 1, (float)rng.NextDouble() * 2 - 1, (float)rng.NextDouble() * 2 - 1));
            worst = MathF.Max(worst, AngleDeg(q, PoseCodec.UnpackQuat(PoseCodec.PackQuat(q))));
        }
        Assert.True(worst < 0.35f, $"worst error {worst} deg");
    }

    [Fact]
    public void TruncatedPacketThrowsWireException()
    {
        var w = new WireWriter(); PoseCodec.Write(w, SamplePose());
        var bytes = w.ToArray()[..20];
        Assert.Throws<WireException>(() => { var r = new WireReader(bytes); PoseCodec.Read(ref r); });
    }

    [Fact]
    public void NonFiniteRootRejected()
    {
        var p = SamplePose(); p.RootPosition = new Vector3(float.NaN, 0, 0);
        var w = new WireWriter(); PoseCodec.Write(w, p);
        Assert.Throws<WireException>(() => { var r = new WireReader(w.Span); PoseCodec.Read(ref r); });
    }

    [Fact]
    public void YawWraps() => Assert.InRange(PoseCodec.UnpackYaw(PoseCodec.PackYaw(-10f)), 349.9f, 350.1f);

    [Fact]
    public void InterpolatesBetweenSamplesAndBridgesLoss()
    {
        var buf = new InterpolationBuffer { DelayMs = 100 };
        // 30 Hz stream moving 1 cm/ms in X; packets 3 and 4 lost.
        for (int i = 0; i < 10; i++)
        {
            if (i is 3 or 4) continue;
            buf.Add(SamplePose(x: i * 33, seq: (ushort)(i + 1), t: (uint)(1000 + i * 33)), localNowMs: 5000 + i * 33 + 20);
        }
        // Local time when sample 9 arrived (+20 ms latency). Render time = sender 1000+9*33 - 100 = 1197 -> between samples 5 (1165) and 6 (1198).
        var p = buf.Sample(5000 + 9 * 33 + 20)!;
        Assert.InRange(p.RootPosition.X, 196f, 199f);
        // Inside the lost gap: render ~1110 ms lies between samples 2 (1066) and 5 (1165): smooth, no snap.
        var gap = InterpolationBuffer.Lerp(SamplePose(66, 3, 1066), SamplePose(165, 6, 1165), (1110 - 1066) / 99f);
        Assert.InRange(gap.RootPosition.X, 109f, 111f);
    }

    [Fact]
    public void ExtrapolationIsCappedWhenStreamStops()
    {
        var buf = new InterpolationBuffer { DelayMs = 50, MaxExtrapolationMs = 150 };
        buf.Add(SamplePose(0, 1, 1000), 1000);
        var a = buf.Sample(1000 + 50 + 1000)!;  // 1 s after the last packet
        // Left hand velocity 850 cm/s * 0.15 s * 0.5 damping = ~64 cm max drift.
        Assert.InRange(a.LeftHand.Position.X - 40, 0, 64.5f);
    }

    [Fact]
    public void StaleAndDuplicatePacketsIgnored()
    {
        var buf = new InterpolationBuffer();
        buf.Add(SamplePose(0, 5, 1000), 1000);
        buf.Add(SamplePose(0, 5, 1000), 1001);
        buf.Add(SamplePose(0, 4, 980), 1002);
        Assert.Equal(1, buf.Count);
    }
}
