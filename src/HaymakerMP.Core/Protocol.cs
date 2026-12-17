using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace HaymakerMP.Core;

public static class ModInfo
{
    /// <summary>Bump on any wire-format change. Clients with a different value are rejected with a clear message.</summary>
    public const string Version = "0.4.1";
    public const int MaxPlayersHardLimit = 8;
}

public enum Msg : byte
{
    Hello = 1, Welcome = 2, Reject = 3, PlayerJoined = 4, PlayerLeft = 5,
    Pose = 10,
    HitClaim = 20, Damage = 21, PlayerState = 22, Respawn = 23,
    MapChange = 30, Settings = 31, MapRequest = 32, Match = 33, Teleport = 34,
    GrabRequest = 40, GrabState = 41,
    ObjAnnounce = 50, ObjState = 51, ObjDestroy = 52,
    /// <summary>Host-owned AI enemies (see Enemies.cs). Older peers ignore these ids, so no version bump.</summary>
    EnemyAnnounce = 60, EnemyPose = 61, EnemyState = 62, EnemyDestroy = 63, EnemyHit = 64,
}

public enum Limb : byte { LeftHand = 0, RightHand = 1, LeftFoot = 2, RightFoot = 3, Knee = 4, Weapon = 5 }

public enum HitZone : byte { Head = 0, Torso = 1, Arm = 2, Leg = 3 }

public enum Posture : byte { Standing = 0, Stunned = 1, Ragdoll = 2, Down = 3, Dead = 4 }

/// <summary>Who can see and join a server.</summary>
public enum ServerVisibility : byte
{
    Public = 0,       // Steam worldwide list + LAN; anyone may join
    FriendsOnly = 1,  // shown only to the host's Steam friends; only friends (or players the host invited) may join, via Steam
    Private = 2,      // not listed anywhere; join by Steam invite, server code (steam:<id>) or direct IP
    LanOnly = 3,      // LAN list and direct IP only; no Steam
}

public enum GameMode : byte { Sandbox = 0, Mma = 1 }

public sealed class ServerSettings
{
    public string Name = "Haymaker Server";
    public string HostName = "";
    public int MaxPlayers = 4;
    public bool HasPassword;
    public ServerVisibility Visibility = ServerVisibility.Public;
    public bool IsPublic => Visibility == ServerVisibility.Public;
    public bool PvpEnabled = true;
    public bool FriendlyFire = true;     // only meaningful when teams are used
    public string Map = "LvBase";
    public string Mode = "PvP Sandbox";
    public float RespawnSeconds = 5f;
    public float StartHealth = 100f;
    public bool PlayersChooseMap = true;  // clients may switch the map from their menu
    public GameMode GameMode = GameMode.Sandbox;
    public int MmaRounds = 3;             // MMA: rounds per fight (a knock-out ends it early)
    public int MmaRoundSeconds = 120;     // MMA: length of one round
    public bool AiFighters;               // MMA: let the game spawn its own AI fighters (each player sees their own)
    public string Version = ModInfo.Version;

    public void Write(WireWriter w)
    {
        w.Str(Name, 64); w.Str(HostName, 64); w.U8((byte)MaxPlayers); w.Bool(HasPassword); w.U8((byte)Visibility);
        w.Bool(PvpEnabled); w.Bool(FriendlyFire); w.Str(Map, 64); w.Str(Mode, 32); w.F32(RespawnSeconds);
        w.F32(StartHealth); w.Str(Version, 16); w.Bool(PlayersChooseMap);
        w.U8((byte)GameMode); w.U8((byte)MmaRounds); w.U16((ushort)MmaRoundSeconds); w.Bool(AiFighters);
    }

    public static ServerSettings Read(ref WireReader r) => new()
    {
        Name = r.Str(), HostName = r.Str(), MaxPlayers = r.U8(), HasPassword = r.Bool(), Visibility = (ServerVisibility)Math.Min(r.U8(), (byte)3),
        PvpEnabled = r.Bool(), FriendlyFire = r.Bool(), Map = r.Str(), Mode = r.Str(), RespawnSeconds = r.F32(),
        StartHealth = r.F32(), Version = r.Str(), PlayersChooseMap = r.Bool(),
        GameMode = (GameMode)Math.Min(r.U8(), (byte)1), MmaRounds = Math.Clamp((int)r.U8(), 1, 9), MmaRoundSeconds = Math.Clamp((int)r.U16(), 30, 600),
        AiFighters = r.Bool(),
    };

    public ServerSettings Clone() => (ServerSettings)MemberwiseClone();
}

/// <summary>A client's claim that one of its limbs struck another player. The host decides if it counts.</summary>
public sealed class HitClaim
{
    public uint ClaimId;          // strictly increasing per attacker; replays are discarded
    public byte TargetId;
    public Limb Limb;
    public HitZone Zone;
    public Vector3 ImpactPoint;    // world cm
    public Vector3 ImpactVelocity; // attacker limb velocity at impact, cm/s
    public uint AttackerTimeMs;    // attacker clock at impact
    public uint TargetTimeMs;      // target's sender-clock time of the pose the attacker was rendering
    public float WeaponMass;       // 0 = bare hand

    public void Write(WireWriter w)
    {
        w.U32(ClaimId); w.U8(TargetId); w.U8((byte)Limb); w.U8((byte)Zone);
        Vec(w, ImpactPoint); Vec(w, ImpactVelocity); w.U32(AttackerTimeMs); w.U32(TargetTimeMs); w.F32(WeaponMass);
    }

    public static HitClaim Read(ref WireReader r) => new()
    {
        ClaimId = r.U32(), TargetId = r.U8(), Limb = (Limb)r.U8(), Zone = (HitZone)r.U8(),
        ImpactPoint = Protocol.ReadVec(ref r), ImpactVelocity = Protocol.ReadVec(ref r),
        AttackerTimeMs = r.U32(), TargetTimeMs = r.U32(), WeaponMass = r.F32(),
    };

    static void Vec(WireWriter w, Vector3 v) => Protocol.WriteVec(w, v);
}

/// <summary>Authoritative result of a validated hit, broadcast by the host.</summary>
public sealed class DamageEvent
{
    public byte AttackerId, TargetId;
    public Limb Limb; public HitZone Zone;
    public float Damage, NewHealth;
    public Vector3 Impulse;        // to apply at ImpactPoint on the victim's body (UE units: kg*cm/s)
    public Vector3 ImpactPoint;
    public bool Blocked, KnockedOut;
    public float StunSeconds;

    public void Write(WireWriter w)
    {
        w.U8(AttackerId); w.U8(TargetId); w.U8((byte)Limb); w.U8((byte)Zone); w.F32(Damage); w.F32(NewHealth);
        Protocol.WriteVec(w, Impulse); Protocol.WriteVec(w, ImpactPoint); w.Bool(Blocked); w.Bool(KnockedOut); w.F32(StunSeconds);
    }

    public static DamageEvent Read(ref WireReader r) => new()
    {
        AttackerId = r.U8(), TargetId = r.U8(), Limb = (Limb)r.U8(), Zone = (HitZone)r.U8(), Damage = r.F32(), NewHealth = r.F32(),
        Impulse = Protocol.ReadVec(ref r), ImpactPoint = Protocol.ReadVec(ref r), Blocked = r.Bool(), KnockedOut = r.Bool(), StunSeconds = r.F32(),
    };
}

public static class Protocol
{
    public static void WriteVec(WireWriter w, Vector3 v) { w.F32(v.X); w.F32(v.Y); w.F32(v.Z); }

    public static Vector3 ReadVec(ref WireReader r)
    {
        var v = new Vector3(r.F32(), r.F32(), r.F32());
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) throw new WireException("non-finite vector");
        return v;
    }

    /// <summary>Salted hash so the password itself never crosses the wire.</summary>
    public static byte[] HashPassword(string password, string serverName) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("haymakermp|" + serverName + "|" + password));

    public static WireWriter Begin(Msg m) { var w = new WireWriter(); w.U8((byte)m); return w; }
}
