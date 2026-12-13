using System.Globalization;
using System.Numerics;
using System.Text;
using HaymakerMP.Core;

namespace HaymakerMP.Sidecar;

/// <summary>
/// Line protocol between the in-game Lua bridge and the sidecar. One request frame per game tick
/// (lines ending with a "." line) is answered with one reply frame. Strings are percent-encoded so
/// every field is a single space-free token. All numbers use invariant culture.
/// </summary>
public static class Bridge
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static string Enc(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "%";
        var sb = new StringBuilder(s.Length);
        foreach (var b in Encoding.UTF8.GetBytes(s))
            if (b > 0x20 && b < 0x7F && b != '%') sb.Append((char)b); else sb.Append('%').Append(b.ToString("X2"));
        return sb.ToString();
    }

    public static string Dec(string s)
    {
        if (s == "%") return "";
        var bytes = new List<byte>(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '%' && i + 2 < s.Length && byte.TryParse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, C, out var b))
            { bytes.Add(b); i += 2; }
            else bytes.Add((byte)s[i]);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    public static string F(float v) => float.IsFinite(v) ? v.ToString("0.###", C) : "0";
    public static float PF(string s) => float.TryParse(s, NumberStyles.Float, C, out var v) && float.IsFinite(v) ? v : 0;
    public static int PI(string s) => int.TryParse(s, NumberStyles.Integer, C, out var v) ? v : 0;

    /// <summary>Pose field order (shared with Lua): root xyz, yaw, head xyz+quat, lhand xyz+quat, rhand xyz+quat, lvel xyz, rvel xyz, flags.</summary>
    public const int PoseFields = 3 + 1 + 7 + 7 + 7 + 3 + 3 + 1;

    public static PlayerPose ParsePose(string[] t, int at)
    {
        if (t.Length < at + PoseFields) throw new FormatException("short pose");
        int i = at;
        float N() => PF(t[i++]);
        Vector3 V() => new(N(), N(), N());
        Quaternion Q() { var q = new Quaternion(N(), N(), N(), N()); return q.LengthSquared() > 1e-6f ? Quaternion.Normalize(q) : Quaternion.Identity; }
        var p = new PlayerPose { RootPosition = V(), RootYawDeg = N() };
        p.Head = new TrackedTransform(V(), Q());
        p.LeftHand = new TrackedTransform(V(), Q());
        p.RightHand = new TrackedTransform(V(), Q());
        p.LeftHandVelocity = V(); p.RightHandVelocity = V();
        p.Flags = (HandFlags)PI(t[i++]);
        return p;
    }

    public static void AppendPose(StringBuilder sb, PlayerPose p)
    {
        void V(Vector3 v) => sb.Append(' ').Append(F(v.X)).Append(' ').Append(F(v.Y)).Append(' ').Append(F(v.Z));
        void Q(Quaternion q) => sb.Append(' ').Append(F(q.X)).Append(' ').Append(F(q.Y)).Append(' ').Append(F(q.Z)).Append(' ').Append(F(q.W));
        V(p.RootPosition); sb.Append(' ').Append(F(p.RootYawDeg));
        V(p.Head.Position); Q(p.Head.Rotation);
        V(p.LeftHand.Position); Q(p.LeftHand.Rotation);
        V(p.RightHand.Position); Q(p.RightHand.Rotation);
        V(p.LeftHandVelocity); V(p.RightHandVelocity);
        sb.Append(' ').Append((int)p.Flags);
    }

    /// <summary>
    /// Enemy pose line body (after the "EP id" / "EN id" prefix): posture, root xyz, root quat xyzw, bone count,
    /// then per bone: index, xyz, quat xyzw. Positions are world cm.
    /// </summary>
    public static EnemyPose ParseEnemyPose(ushort id, string[] t, int at)
    {
        int i = at;
        float N() => PF(t[i++]);
        var p = new EnemyPose { Id = id, Posture = (Posture)Math.Clamp(PI(t[i++]), 0, 4) };
        p.Root = new Vector3(N(), N(), N());
        p.RootRot = Quat(N(), N(), N(), N());
        int n = Math.Clamp(PI(t[i++]), 0, EnemyPose.MaxBones);
        if (t.Length < i + n * 8) throw new FormatException("short enemy pose");
        for (int k = 0; k < n; k++)
        {
            byte bid = (byte)Math.Clamp(PI(t[i++]), 0, 255);
            var pos = new Vector3(N(), N(), N());
            p.Bones.Add(new BoneSample(bid, pos, Quat(N(), N(), N(), N())));
        }
        return p;
    }

    static Quaternion Quat(float x, float y, float z, float w)
    {
        var q = new Quaternion(x, y, z, w);
        return q.LengthSquared() > 1e-6f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    public static void AppendEnemyPose(StringBuilder sb, EnemyPose p)
    {
        sb.Append(' ').Append((int)p.Posture)
          .Append(' ').Append(F(p.Root.X)).Append(' ').Append(F(p.Root.Y)).Append(' ').Append(F(p.Root.Z))
          .Append(' ').Append(F(p.RootRot.X)).Append(' ').Append(F(p.RootRot.Y)).Append(' ').Append(F(p.RootRot.Z)).Append(' ').Append(F(p.RootRot.W))
          .Append(' ').Append(p.Bones.Count);
        foreach (var b in p.Bones)
            sb.Append(' ').Append(b.BoneId)
              .Append(' ').Append(F(b.Position.X)).Append(' ').Append(F(b.Position.Y)).Append(' ').Append(F(b.Position.Z))
              .Append(' ').Append(F(b.Rotation.X)).Append(' ').Append(F(b.Rotation.Y)).Append(' ').Append(F(b.Rotation.Z)).Append(' ').Append(F(b.Rotation.W));
    }
}
