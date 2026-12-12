using System.Numerics;

namespace HaymakerMP.Core;

/// <summary>How a receiver finds the local copy of a networked object.</summary>
public enum ObjKind : byte
{
    /// <summary>Created at runtime (sandbox item spawn): receivers spawn <see cref="NetObject.Ref"/> (a class path).</summary>
    Spawned = 0,
    /// <summary>Placed in the map: every client already has it; <see cref="NetObject.Ref"/> is "Level:ActorName".</summary>
    Level = 1,
}

[Flags]
public enum ObjFlags : byte { None = 0, Held = 1, AtRest = 2 }

/// <summary>Physics state of one object, sent unreliably by whoever currently controls it.</summary>
public struct ObjState
{
    public uint Id;
    public Vector3 Position;       // world cm
    public Quaternion Rotation;
    public Vector3 Velocity;       // cm/s, used for extrapolation and to restore motion on hand-over
    public ObjFlags Flags;

    public const int Size = 4 + 12 + 8 + 6 + 1;   // id, pos f32, rot smallest-three 16-bit x4, vel i16x3, flags

    public void Write(WireWriter w)
    {
        w.U32(Id); Protocol.WriteVec(w, Position);
        var q = Quaternion.Normalize(Rotation);
        if (q.W < 0) q = -q;   // W >= 0 so it can be rebuilt from x, y, z
        w.I16(Pack(q.X)); w.I16(Pack(q.Y)); w.I16(Pack(q.Z)); w.I16(Pack(q.W));
        w.I16(Vel(Velocity.X)); w.I16(Vel(Velocity.Y)); w.I16(Vel(Velocity.Z));
        w.U8((byte)Flags);
    }

    public static ObjState Read(ref WireReader r)
    {
        var s = new ObjState { Id = r.U32(), Position = Protocol.ReadVec(ref r) };
        float x = r.I16() / 32767f, y = r.I16() / 32767f, z = r.I16() / 32767f, wq = r.I16() / 32767f;
        var q = new Quaternion(x, y, z, wq);
        s.Rotation = q.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(q);
        s.Velocity = new Vector3(r.I16() * 2f, r.I16() * 2f, r.I16() * 2f);
        s.Flags = (ObjFlags)r.U8();
        return s;
    }

    static short Pack(float v) => (short)Math.Clamp(MathF.Round(v * 32767f), -32767, 32767);
    static short Vel(float v) => (short)Math.Clamp(MathF.Round(v / 2f), -32767, 32767);   // 2 cm/s steps, +-655 m/s
}

/// <summary>An object every player sees: a sandbox weapon/prop spawned by someone, or a map item someone moved.</summary>
public sealed class NetObject
{
    public uint Id;                // (creatorId << 24) | creator-local counter; unique per session
    public byte Creator;
    public ObjKind Kind;
    public string Ref = "";        // class path (Spawned) or "Level:ActorName" (Level)
    public ObjState Last;          // latest state, so late joiners get it
    public byte Authority;         // player whose updates are currently accepted
    public double LastUpdateMs;

    public void WriteAnnounce(WireWriter w)
    {
        w.U32(Id); w.U8(Creator); w.U8((byte)Kind); w.Str(Ref, 200); w.U8(Authority); Last.Write(w);
    }

    public static NetObject ReadAnnounce(ref WireReader r)
    {
        var o = new NetObject { Id = r.U32(), Creator = r.U8(), Kind = (ObjKind)r.U8(), Ref = r.Str(), Authority = r.U8() };
        o.Last = ObjState.Read(ref r);
        if (o.Kind > ObjKind.Level) throw new WireException("bad object kind");
        return o;
    }
}
