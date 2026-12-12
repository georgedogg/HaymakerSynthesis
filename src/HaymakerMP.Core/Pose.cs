using System.Numerics;

namespace HaymakerMP.Core;

/// <summary>A tracked transform (world space, centimetres - Unreal units).</summary>
public record struct TrackedTransform(Vector3 Position, Quaternion Rotation);

[Flags]
public enum HandFlags : byte
{
    None = 0,
    LeftGrip = 1 << 0,
    RightGrip = 1 << 1,
    LeftTrigger = 1 << 2,
    RightTrigger = 1 << 3,
    Ragdolled = 1 << 4,   // sender's body is currently physics-driven (KO / tumbling)
    Blocking = 1 << 5,    // game reports a guard pose
}

/// <summary>One physics bone of the body (for active-ragdoll replication).</summary>
public record struct BoneSample(byte BoneId, Vector3 Position, Quaternion Rotation);

/// <summary>
/// Complete per-tick state of one VR player as seen by the network.
/// Positions are Unreal world units (cm). Velocities are cm/s.
/// </summary>
public sealed class PlayerPose
{
    public ushort Seq;
    public uint TimeMs;                 // sender clock, monotonic ms
    public Vector3 RootPosition;        // pawn / tracking-origin position
    public float RootYawDeg;            // pawn yaw
    public TrackedTransform Head;
    public TrackedTransform LeftHand;
    public TrackedTransform RightHand;
    public Vector3 LeftHandVelocity;
    public Vector3 RightHandVelocity;
    public HandFlags Flags;
    public List<BoneSample> Bones = new();

    public PlayerPose Clone()
    {
        var p = (PlayerPose)MemberwiseClone();
        p.Bones = new List<BoneSample>(Bones);
        return p;
    }
}

/// <summary>
/// Compact pose encoding. Hands/head are sent relative to the root with 1 mm precision (int16, +-32.7 m),
/// rotations as smallest-three (32 bit, ~0.1 deg), hand velocities as int16 cm/s (+-327 m/s).
/// Base pose = 64 bytes (~2.6 KB/s at 40 Hz); each ragdoll bone adds 11 bytes.
/// </summary>
public static class PoseCodec
{
    public const int MaxBones = 24;

    public static void Write(WireWriter w, PlayerPose p)
    {
        w.U16(p.Seq);
        w.U32(p.TimeMs);
        w.F32(p.RootPosition.X); w.F32(p.RootPosition.Y); w.F32(p.RootPosition.Z);
        w.U16(PackYaw(p.RootYawDeg));
        WriteRel(w, p.Head, p.RootPosition);
        WriteRel(w, p.LeftHand, p.RootPosition);
        WriteRel(w, p.RightHand, p.RootPosition);
        WriteVel(w, p.LeftHandVelocity);
        WriteVel(w, p.RightHandVelocity);
        w.U8((byte)p.Flags);
        int n = Math.Min(p.Bones.Count, MaxBones);
        w.U8((byte)n);
        for (int i = 0; i < n; i++)
        {
            var b = p.Bones[i];
            w.U8(b.BoneId);
            WriteRel(w, new TrackedTransform(b.Position, b.Rotation), p.RootPosition);
        }
    }

    public static PlayerPose Read(ref WireReader r)
    {
        var p = new PlayerPose
        {
            Seq = r.U16(),
            TimeMs = r.U32(),
        };
        p.RootPosition = new Vector3(r.F32(), r.F32(), r.F32());
        if (!float.IsFinite(p.RootPosition.X) || !float.IsFinite(p.RootPosition.Y) || !float.IsFinite(p.RootPosition.Z))
            throw new WireException("non-finite root");
        p.RootYawDeg = UnpackYaw(r.U16());
        p.Head = ReadRel(ref r, p.RootPosition);
        p.LeftHand = ReadRel(ref r, p.RootPosition);
        p.RightHand = ReadRel(ref r, p.RootPosition);
        p.LeftHandVelocity = ReadVel(ref r);
        p.RightHandVelocity = ReadVel(ref r);
        p.Flags = (HandFlags)r.U8();
        int n = r.U8();
        if (n > MaxBones) throw new WireException("too many bones");
        for (int i = 0; i < n; i++)
        {
            byte id = r.U8();
            var t = ReadRel(ref r, p.RootPosition);
            p.Bones.Add(new BoneSample(id, t.Position, t.Rotation));
        }
        return p;
    }

    static void WriteRel(WireWriter w, TrackedTransform t, Vector3 root)
    {
        var d = (t.Position - root) * 10f; // cm -> mm
        w.I16(ClampI16(d.X)); w.I16(ClampI16(d.Y)); w.I16(ClampI16(d.Z));
        w.U32(PackQuat(t.Rotation));
    }

    static TrackedTransform ReadRel(ref WireReader r, Vector3 root)
    {
        var d = new Vector3(r.I16(), r.I16(), r.I16()) / 10f;
        return new TrackedTransform(root + d, UnpackQuat(r.U32()));
    }

    static void WriteVel(WireWriter w, Vector3 v) { w.I16(ClampI16(v.X)); w.I16(ClampI16(v.Y)); w.I16(ClampI16(v.Z)); }
    static Vector3 ReadVel(ref WireReader r) => new(r.I16(), r.I16(), r.I16());

    static short ClampI16(float v) => (short)Math.Clamp(MathF.Round(v), short.MinValue, short.MaxValue);

    public static ushort PackYaw(float deg)
    {
        float n = ((deg % 360f) + 360f) % 360f;
        return (ushort)(MathF.Round(n / 360f * 65536f) % 65536);
    }
    public static float UnpackYaw(ushort v) => v / 65536f * 360f;

    const float QMax = 0.70710678f;

    /// <summary>Smallest-three quaternion: 2-bit index of the dropped component + 3x10 bits.</summary>
    public static uint PackQuat(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        Span<float> c = stackalloc float[] { q.X, q.Y, q.Z, q.W };
        int largest = 0;
        for (int i = 1; i < 4; i++) if (MathF.Abs(c[i]) > MathF.Abs(c[largest])) largest = i;
        float sign = c[largest] < 0 ? -1f : 1f;
        uint packed = (uint)largest << 30;
        int shift = 20;
        for (int i = 0; i < 4; i++)
        {
            if (i == largest) continue;
            float v = c[i] * sign;
            uint qv = (uint)Math.Clamp(MathF.Round((v + QMax) / (2 * QMax) * 1023f), 0, 1023);
            packed |= qv << shift;
            shift -= 10;
        }
        return packed;
    }

    public static Quaternion UnpackQuat(uint packed)
    {
        int largest = (int)(packed >> 30);
        Span<float> c = stackalloc float[4];
        int shift = 20; float sum = 0;
        for (int i = 0; i < 4; i++)
        {
            if (i == largest) continue;
            float v = ((packed >> shift) & 1023) / 1023f * (2 * QMax) - QMax;
            c[i] = v; sum += v * v;
            shift -= 10;
        }
        c[largest] = MathF.Sqrt(MathF.Max(0, 1 - sum));
        return Quaternion.Normalize(new Quaternion(c[0], c[1], c[2], c[3]));
    }
}
