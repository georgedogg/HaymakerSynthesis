using System.Text;
using System.Text.Json;
using HaymakerMP.Core;
using HaymakerMP.Steam;
using static HaymakerMP.Sidecar.Bridge;

namespace HaymakerMP.Sidecar;

[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[System.Text.Json.Serialization.JsonSerializable(typeof(SidecarConfig))]
public partial class SidecarJson : System.Text.Json.Serialization.JsonSerializerContext { }

public sealed class SidecarConfig
{
    public string PlayerName { get; set; } = "";
    public int Port { get; set; } = 27778;
    public bool EnableSteam { get; set; } = true;
    public bool EnableLan { get; set; } = true;
    public int PoseSendHz { get; set; } = 40;
    public int InterpDelayMs { get; set; } = 60;
    public int DefaultMaxPlayers { get; set; } = 4;

    public static SidecarConfig Load(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize(File.ReadAllText(path), SidecarJson.Default.SidecarConfig) ?? new(); }
        catch (Exception ex) { Log.Write("config.json invalid, using defaults: " + ex.Message); }
        var c = new SidecarConfig();
        try { File.WriteAllText(path, JsonSerializer.Serialize(c, SidecarJson.Default.SidecarConfig)); } catch { }
        return c;
    }
}

/// <summary>
/// The multiplayer state machine behind the pipe. <see cref="Tick"/> runs on the network thread;
/// <see cref="HandleFrame"/> runs on the pipe thread. Both take the same lock, held only briefly.
/// </summary>
public sealed class MpService : IDisposable
{
    readonly object _lock = new();
    readonly SidecarConfig _cfg;
    readonly SteamClient? _steam;
    readonly LanDiscovery _lanBrowse;
    readonly SteamLobbyDirectory? _steamDir;
    readonly SteamFriendsService? _friends;
    bool _wantFriends;
    string _joinAddress = "";
    double _lastPresence = -1e9;
    readonly Dictionary<ushort, double> _enemyOutAt = new();
    readonly Dictionary<ushort, EnemyPose> _enemyOutPose = new();
    LanDiscovery? _lanHost;
    GameSession? _session;
    string _state = "idle";
    string _status = "";
    string _pendingServerName = "";
    double _lastPublish;
    readonly Queue<string> _events = new();
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    double Now => _clock.Elapsed.TotalMilliseconds;

    public string LocalName { get; private set; }
    public bool SteamAvailable => _steam != null;

    public MpService(SidecarConfig cfg)
    {
        _cfg = cfg;
        if (cfg.EnableSteam)
        {
            _steam = SteamClient.TryInit(out var err);
            if (_steam == null) Log.Write("Steam unavailable (LAN/direct IP still work): " + err);
            else
            {
                Log.Write($"Steam ready as {_steam.PersonaName} ({_steam.SteamId})");
                _steamDir = new SteamLobbyDirectory(_steam);
                SteamFriendsService.Logger = Log.Write;
                _friends = new SteamFriendsService(_steam);
                _friends.JoinRequested += (addr, friend) =>
                {
                    Log.Write($"joining from Steam ({friend}): {addr}");
                    _events.Enqueue($"E STEAMJOIN {Enc(friend)}");
                    Join(addr, "", "");
                };
            }
        }
        LocalName = !string.IsNullOrWhiteSpace(cfg.PlayerName) ? cfg.PlayerName : _steam?.PersonaName ?? Environment.UserName;
        _lanBrowse = new LanDiscovery(hosting: false);
    }

    // ------------------------------------------------------------ network thread

    public void Tick()
    {
        lock (_lock)
        {
            double now = Now;
            try { _steam?.RunCallbacks(); } catch (Exception ex) { Log.Write("Steam callbacks: " + ex); }
            _lanBrowse.Poll(now);
            _lanHost?.Poll(now);
            _steamDir?.Poll(now);
            _friends?.Poll(now);
            if (_friends != null && now - _lastPresence > 5000) { _lastPresence = now; UpdatePresence(); }
            if (_session == null) return;
            _session.Update();
            while (_session.TryDequeue(out var e)) OnSessionEvent(e);
            if (_session.IsHost && now - _lastPublish > 2000) { _lastPublish = now; PublishServer(); }
        }
    }

    void OnSessionEvent(SessionEvent e)
    {
        var s = _session!;
        string Name(byte id) => s.Players.TryGetValue(id, out var p) ? p.Name : $"#{id}";
        switch (e.Kind)
        {
            case SessionEventKind.Connected:
                _state = "client"; _status = $"Joined {s.Settings.Name}";
                _events.Enqueue($"E CONN {Enc(s.Settings.Name)} {Enc(s.Settings.Map)} {s.LocalId}");
                break;
            case SessionEventKind.Rejected:
                _events.Enqueue($"E REJECT {Enc(e.Text)}"); EndSession(e.Text ?? "Rejected"); break;
            case SessionEventKind.Disconnected:
                _events.Enqueue($"E DISC {Enc(e.Text)}"); EndSession(e.Text ?? "Disconnected"); break;
            case SessionEventKind.PlayerJoined:
                _events.Enqueue($"E JOIN {e.PlayerId} {Enc(Name(e.PlayerId))}"); break;
            case SessionEventKind.PlayerLeft:
                _events.Enqueue($"E LEFT {e.PlayerId} {Enc(e.Text)}"); break;
            case SessionEventKind.Damage:
                var d = e.Damage!;
                _events.Enqueue($"E DMG {d.AttackerId} {d.TargetId} {(int)d.Limb} {(int)d.Zone} {F(d.Damage)} {F(d.NewHealth)} " +
                    $"{F(d.Impulse.X)} {F(d.Impulse.Y)} {F(d.Impulse.Z)} {F(d.ImpactPoint.X)} {F(d.ImpactPoint.Y)} {F(d.ImpactPoint.Z)} " +
                    $"{(d.Blocked ? 1 : 0)} {(d.KnockedOut ? 1 : 0)} {F(d.StunSeconds)}");
                break;
            case SessionEventKind.PlayerState:
                _events.Enqueue($"E STATE {e.PlayerId} {F(e.Health)} {(int)e.Posture}"); break;
            case SessionEventKind.MapChange:
                _events.Enqueue($"E MAP {Enc(e.Text)}"); break;
            case SessionEventKind.ObjectAnnounced:
            {
                var o = e.Obj!;
                _events.Enqueue($"E OBJ {o.Id} {o.Creator} {(int)o.Kind} {Enc(o.Ref)} {o.Authority} {ObjLine(o.Last)}");
                break;
            }
            case SessionEventKind.ObjectDestroyed:
                _events.Enqueue($"E OBJDEL {e.ObjId}"); break;
            case SessionEventKind.EnemyAnnounced:
            {
                var i = e.Enemy!.Info;
                _events.Enqueue($"E ENEMY {i.Id} {Enc(i.Class)} {Enc(i.Body)} {Enc(i.Head)} {Enc(i.Hair)} {Enc(i.Mats)} {i.Team} {F(i.Scale)} " +
                    $"{F(i.MaxHealth)} {F(i.Health)} {(int)i.Posture} {i.Kind}");
                break;
            }
            case SessionEventKind.EnemyState:
            {
                var i = e.Enemy!.Info;
                _events.Enqueue($"E ENEMYST {i.Id} {F(i.Health)} {F(i.MaxHealth)} {(int)i.Posture}");
                break;
            }
            case SessionEventKind.EnemyDestroyed:
                _enemyOutAt.Remove((ushort)e.ObjId);
                _enemyOutPose.Remove((ushort)e.ObjId);
                _events.Enqueue($"E ENEMYDEL {e.ObjId}"); break;
            case SessionEventKind.EnemyHit:
            {
                var h = e.EnemyHit!;
                _events.Enqueue($"E EHIT {h.EnemyId} {h.AttackerId} {F(h.Damage)} {(int)h.Limb} {(int)h.Zone} {h.Bone} " +
                    $"{F(h.ImpactPoint.X)} {F(h.ImpactPoint.Y)} {F(h.ImpactPoint.Z)} {F(h.Impulse.X)} {F(h.Impulse.Y)} {F(h.Impulse.Z)} {F(h.StunSeconds)}");
                break;
            }
            case SessionEventKind.MapRequested:
                _events.Enqueue($"E MAPREQ {e.PlayerId} {Enc(e.Text)}"); break;
            case SessionEventKind.Teleport:
                _events.Enqueue($"E TP {e.PlayerId} {e.ObjId}"); break;
            case SessionEventKind.HitRejected:
                Log.Write($"hit rejected: {e.Verdict}");
                _events.Enqueue($"E HITREJ {e.Verdict}"); break;
        }
    }

    void EndSession(string why)
    {
        Log.Write("session ended: " + why);
        _session?.Dispose(); _session = null;
        _lanHost?.Dispose(); _lanHost = null;
        _steamDir?.Unpublish();
        _friends?.LeaveJoinedLobby();
        _state = "idle"; _status = why;
        _enemyOutAt.Clear(); _enemyOutPose.Clear();
        _lastPresence = -1e9;
    }

    void PublishServer()
    {
        var s = _session!;
        var info = ServerInfo.From(s.Settings, s.Players.Count, "", ServerSource.Lan);
        var vis = s.Settings.Visibility;
        if (vis is ServerVisibility.Public or ServerVisibility.LanOnly) _lanHost?.Publish(info);
        if (_steamDir != null && vis != ServerVisibility.LanOnly) _steamDir.Publish(info);
    }

    /// <summary>What Steam friends see, and whether they get a "Join game" button.</summary>
    void UpdatePresence()
    {
        var s = _session;
        if (s == null || !s.IsActive) { _friends!.SetPresence("In the menu", null); return; }
        string what = $"{(s.Settings.GameMode == GameMode.Mma ? "MMA" : "Sandbox")} on {s.Settings.Map} ({s.Players.Count}/{s.Settings.MaxPlayers})";
        bool joinable = s.Settings.Visibility is ServerVisibility.Public or ServerVisibility.FriendsOnly && s.Players.Count < s.Settings.MaxPlayers;
        string? addr = s.IsHost ? "steam:" + _steam!.SteamId : (_joinAddress.StartsWith("steam:", StringComparison.Ordinal) ? _joinAddress : null);
        _friends!.SetPresence((s.IsHost ? "Hosting " : "Playing ") + what, joinable ? addr : null);
    }

    /// <summary>Host rule for friends-only servers: Steam players only, and only the host's friends or people the host invited.</summary>
    string? Admit(CompositeTransport t, ServerSettings settings, int conn)
    {
        if (settings.Visibility != ServerVisibility.FriendsOnly) return null;
        var who = t.PeerIdentity(conn);
        if (who == null || !who.StartsWith("steam:", StringComparison.Ordinal) || !ulong.TryParse(who[6..], out var sid))
            return "This server is friends-only. Join it through Steam: Server Browser > Friends, or \"Join game\" in your Steam friends list.";
        if (_friends != null && (_friends.IsFriend(sid) || _steamDir!.IsMember(sid))) return null;
        return "This server is friends-only and you're not on the host's Steam friends list. Ask the host to invite you.";
    }

    // ------------------------------------------------------------ pipe thread

    /// <summary>Process one request frame from the game; returns the reply frame (without the "." terminator).</summary>
    public string HandleFrame(IReadOnlyList<string> lines)
    {
        lock (_lock)
        {
            bool wantList = false;
            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                var t = line.Split(' ');
                try { if (Command(t)) wantList = true; }
                catch (Exception ex) { Log.Write($"bad command '{Trunc(line)}': {ex.Message}"); }
            }
            return Reply(wantList);
        }
    }

    static string Trunc(string s) => s.Length > 80 ? s[..80] + "…" : s;

    bool Command(string[] t)
    {
        switch (t[0])
        {
            case "P":
                _session?.SetLocalPose(ParsePose(t, 1));
                return false;
            case "H":
                if (_session == null) return false;
                _session.SubmitHit(new HitClaim
                {
                    TargetId = (byte)PI(t[1]), Limb = (Limb)PI(t[2]), Zone = (HitZone)PI(t[3]),
                    ImpactPoint = new(PF(t[4]), PF(t[5]), PF(t[6])), ImpactVelocity = new(PF(t[7]), PF(t[8]), PF(t[9])),
                    TargetTimeMs = (uint)PI(t[10]), WeaponMass = t.Length > 11 ? PF(t[11]) : 0,
                });
                return false;
            case "HOST": Host(t); return false;
            case "JOIN": Join(Dec(t[1]), t.Length > 2 ? Dec(t[2]) : "", t.Length > 3 ? Dec(t[3]) : ""); return false;
            case "LEAVE":
                if (_session != null) { _session.Leave("left"); EndSession("Left the server."); }
                return false;
            case "REFRESH": _lanBrowse.Refresh(); _steamDir?.Refresh(); _friends?.Refresh(); return true;
            case "FRIENDS": _wantFriends = true; return false;
            case "INVITE":
            {
                if (_friends == null || _steamDir == null) { _events.Enqueue($"E TOAST {Enc("Steam isn't available.")}"); return false; }
                if (_session?.IsHost != true || !_steamDir.IsPublished) { _events.Enqueue($"E TOAST {Enc("Start hosting (not LAN only) to invite friends.")}"); return false; }
                ulong who = ulong.Parse(t[1]);
                bool ok = _steamDir.Invite(who);
                Log.Write($"invite to {who}: {(ok ? "sent" : "failed")}");
                _events.Enqueue($"E TOAST {Enc(ok ? $"Invite sent to {_friends.NameOf(who)}" : "Steam couldn't send the invite.")}");
                return false;
            }
            case "LIST": return true;
            case "MAP":
                _session?.ChangeMap(Dec(t[1])); return false;
            case "MAPREQ":
                _session?.RequestMap(Dec(t[1])); return false;
            case "OA":
            {
                if (_session == null) return false;
                var o = new NetObject { Id = uint.Parse(t[1]), Kind = (ObjKind)PI(t[2]), Ref = Dec(t[3]) };
                o.Last = ParseObj(t, 4, o.Id);
                _session.AnnounceObject(o);
                return false;
            }
            case "OS":
                _session?.PublishObjectState(ParseObj(t, 2, uint.Parse(t[1])));
                return false;
            case "OD":
                _session?.DestroyObject(uint.Parse(t[1])); return false;
            // ---- AI enemies. Host game -> sidecar: EA announce, EP pose, ES state, ED despawn, EH enemy struck a remote player.
            //      Client game -> sidecar: EC claim that a limb/weapon hit an enemy puppet.
            case "EA":
                // EA id class body head hair mats team scale maxHealth health posture [kind]
                _session?.AnnounceEnemy(new EnemyInfo
                {
                    Id = (ushort)PI(t[1]), Class = Dec(t[2]), Body = Dec(t[3]), Head = Dec(t[4]), Hair = Dec(t[5]), Mats = Dec(t[6]),
                    Team = (byte)Math.Clamp(PI(t[7]), 0, 255), Scale = PF(t[8]), MaxHealth = PF(t[9]), Health = PF(t[10]),
                    Posture = (Posture)Math.Clamp(PI(t[11]), 0, 4), Kind = (byte)Math.Clamp(t.Length > 12 ? PI(t[12]) : 0, 0, 1),
                });
                return false;
            case "EP":
                // EP id posture rootXYZ rootQuatXYZW boneCount { boneIndex xyz quatXYZW }*
                _session?.PublishEnemyPose(ParseEnemyPose((ushort)PI(t[1]), t, 2));
                return false;
            case "ES":
                _session?.UpdateEnemyState((ushort)PI(t[1]), PF(t[2]), PF(t[3]), (Posture)Math.Clamp(PI(t[4]), 0, 4));
                return false;
            case "ED":
                _session?.DestroyEnemy((ushort)PI(t[1])); return false;
            case "EH":
            {
                // EH enemy target limb px py pz vx vy vz
                if (_session == null) return false;
                var v = _session.EnemyStrike((ushort)PI(t[1]), (byte)PI(t[2]), (Limb)PI(t[3]),
                    new(PF(t[4]), PF(t[5]), PF(t[6])), new(PF(t[7]), PF(t[8]), PF(t[9])));
                if (v != HitVerdict.Accepted && v != HitVerdict.Cooldown) Log.Write($"enemy strike not accepted: {v}");
                return false;
            }
            case "EC":
                // EC enemy limb zone px py pz vx vy vz targetTimeMs mass
                if (_session == null) return false;
                _session.SubmitEnemyHit((ushort)PI(t[1]), new HitClaim
                {
                    Limb = (Limb)PI(t[2]), Zone = (HitZone)PI(t[3]),
                    ImpactPoint = new(PF(t[4]), PF(t[5]), PF(t[6])), ImpactVelocity = new(PF(t[7]), PF(t[8]), PF(t[9])),
                    TargetTimeMs = (uint)PI(t[10]), WeaponMass = t.Length > 11 ? PF(t[11]) : 0,
                });
                return false;
            case "RESPAWN":
                // Host-only debug/admin: force everyone to respawn handled by combat authority on death timer.
                return false;
        }
        return false;
    }

    void Host(string[] t)
    {
        if (_session != null) { _session.Leave("host restarting"); EndSession("restart"); }
        var settings = new ServerSettings
        {
            Name = Dec(t[1]), MaxPlayers = PI(t[2]) <= 0 ? _cfg.DefaultMaxPlayers : PI(t[2]),
            Visibility = (ServerVisibility)Math.Clamp(PI(t[4]), 0, 3), PvpEnabled = t[5] == "1", FriendlyFire = t[6] == "1", Map = Dec(t[7]),
            RespawnSeconds = PF(t[8]) <= 0 ? 5 : PF(t[8]),
            PlayersChooseMap = t.Length <= 10 || t[10] != "0",
            GameMode = t.Length > 11 && t[11] == "1" ? GameMode.Mma : GameMode.Sandbox,
            MmaRounds = t.Length > 12 ? Math.Clamp(PI(t[12]), 1, 9) : 3,
            MmaRoundSeconds = t.Length > 13 ? Math.Clamp(PI(t[13]), 30, 600) : 120,
            AiFighters = t.Length > 14 && t[14] == "1",
        };
        if (settings.GameMode == GameMode.Mma) { settings.PvpEnabled = true; settings.Mode = "MMA"; }
        if (_steam == null && settings.Visibility is ServerVisibility.FriendsOnly or ServerVisibility.Private)
        {
            _events.Enqueue($"E REJECT {Enc("Friends-only and private servers need Steam, and Steam isn't available. Use Public or LAN only.")}");
            return;
        }
        if (string.IsNullOrWhiteSpace(settings.Name)) settings.Name = $"{LocalName}'s server";
        var password = Dec(t[3]);
        int port = t.Length > 9 && PI(t[9]) > 0 ? PI(t[9]) : _cfg.Port;

        var composite = new CompositeTransport();
        try
        {
            if (_cfg.EnableLan) composite.Add("", new UdpTransport(port) { MaxPeers = settings.MaxPlayers });
            if (_steam != null && settings.Visibility != ServerVisibility.LanOnly)
                composite.Add("steam:", new SteamTransport(_steam) { MaxPeers = settings.MaxPlayers });
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            composite.Dispose();
            _events.Enqueue($"E REJECT {Enc($"Can't open UDP port {port}: {ex.Message}")}");
            return;
        }
        _session = GameSession.Host(composite, settings, LocalName, password);
        _session.Admission = conn => Admit(composite, settings, conn);
        _session.PoseSendHz = _cfg.PoseSendHz;
        InterpolationBuffer.DefaultDelayMs = Math.Clamp(_cfg.InterpDelayMs, 30, 300);
        if (_cfg.EnableLan && settings.Visibility is ServerVisibility.Public or ServerVisibility.LanOnly)
        {
            try { _lanHost = new LanDiscovery(hosting: true) { GamePort = port }; }
            catch (System.Net.Sockets.SocketException ex) { Log.Write("LAN discovery unavailable: " + ex.Message); }
        }
        _steamDir?.SetVisibility(settings.Visibility);
        _lastPresence = -1e9;
        _state = "host"; _status = $"Hosting {settings.Name}";
        _lastPublish = -1e9;
        Log.Write($"hosting '{settings.Name}' max={settings.MaxPlayers} pw={(settings.HasPassword ? "yes" : "no")} visibility={settings.Visibility} mode={settings.GameMode} port={port} steam={_steam != null}");
        _events.Enqueue($"E HOSTING {Enc(settings.Name)} {port} {Enc(_steam != null ? _steam.SteamId.ToString() : "")}");
    }

    void Join(string address, string password, string serverName)
    {
        if (_session != null) { _session.Leave("switching server"); EndSession("switch"); }
        if (string.IsNullOrWhiteSpace(address)) return;
        if (address.StartsWith("lobby:", StringComparison.Ordinal))
        {
            // A friend's server or an invite: enter its Steam lobby to learn the host, then connect P2P.
            if (_friends == null || !ulong.TryParse(address[6..], out var lobby)) { _events.Enqueue($"E REJECT {Enc("Steam isn't available.")}"); return; }
            _state = "connecting"; _status = "Finding the host through Steam…";
            _friends.ResolveLobby(lobby, (addr, name) =>
            {
                if (addr == null) { _state = "idle"; _status = name; _events.Enqueue($"E REJECT {Enc(name)}"); return; }
                Join(addr, password, name);
            });
            return;
        }
        if (string.IsNullOrEmpty(serverName))
            serverName = AllServers().FirstOrDefault(s => s.Address == address)?.Name ?? "";
        var composite = new CompositeTransport();
        composite.Add("", new UdpTransport(0));
        if (_steam != null) composite.Add("steam:", new SteamTransport(_steam));
        try
        {
            _session = GameSession.Join(composite, address, LocalName, password, serverName);
        }
        catch (Exception ex)
        {
            composite.Dispose();
            _events.Enqueue($"E REJECT {Enc("Bad address: " + ex.Message)}");
            return;
        }
        _session.PoseSendHz = _cfg.PoseSendHz;
        InterpolationBuffer.DefaultDelayMs = Math.Clamp(_cfg.InterpDelayMs, 30, 300);
        _state = "connecting"; _status = $"Connecting to {address}…";
        _pendingServerName = serverName;
        _joinAddress = address;
        _lastPresence = -1e9;
        Log.Write($"joining {address} ('{serverName}')");
    }

    IEnumerable<ServerInfo> AllServers()
    {
        var steam = _steamDir?.Servers ?? (IEnumerable<ServerInfo>)Array.Empty<ServerInfo>();
        var friends = _friends?.Servers ?? (IEnumerable<ServerInfo>)Array.Empty<ServerInfo>();
        // A friend's public server shows once, tagged as a friend's.
        var friendAddr = friends.Select(f => f.Address).ToHashSet();
        return _lanBrowse.Servers.Concat(steam.Where(x => !friendAddr.Contains(x.Address))).Concat(friends);
    }

    readonly StringBuilder _reply = new(4096);
    string Reply(bool wantList)
    {
        var sb = _reply.Clear();
        var s = _session;
        sb.Append("S ").Append(_state).Append(' ').Append(s?.LocalId ?? 0).Append(' ').Append(s?.IsHost == true ? 1 : 0)
          .Append(' ').Append(s?.Players.Count ?? 0).Append(' ').Append(s?.Settings.MaxPlayers ?? 0)
          .Append(' ').Append(Enc(s?.Settings.Map)).Append(' ').Append(Enc(s?.Settings.Name)).Append(' ').Append(Enc(_status))
          .Append(' ').Append(SteamAvailable ? 1 : 0).Append(' ').Append(s?.Settings.PlayersChooseMap == true ? 1 : 0).Append(' ').Append(F(s?.Settings.RespawnSeconds ?? 5))
          .Append(' ').Append((int)(s?.Settings.GameMode ?? GameMode.Sandbox)).Append(' ').Append((int)(s?.Settings.Visibility ?? ServerVisibility.Public))
          .Append(' ').Append(s?.Settings.AiFighters == true ? 1 : 0).Append('\n');
        if (s?.MatchView is { } m)
        {
            double left = Math.Max(0, m.MsLeft - (s.IsHost ? 0 : s.NowMs - s.MatchViewAtMs));
            sb.Append("MT ").Append((int)m.Phase).Append(' ').Append(m.Round).Append(' ').Append(m.Rounds).Append(' ').Append((int)Math.Ceiling(left / 1000))
              .Append(' ').Append(m.Red).Append(' ').Append(m.Blue).Append(' ').Append(m.RedRounds).Append(' ').Append(m.BlueRounds)
              .Append(' ').Append(Enc(m.Result)).Append(' ').Append(Enc(string.Join(",", m.Queue)))
              .Append(' ').Append(Enc(string.Join(",", m.Wins.Select(kv => kv.Key + ":" + kv.Value)))).Append('\n');
        }
        if (s != null)
        {
            foreach (var (p, pose) in s.RemotePoses())
            {
                sb.Append("R ").Append(p.Id).Append(' ').Append(Enc(p.Name)).Append(' ').Append(F(p.Health)).Append(' ')
                  .Append((int)p.Posture).Append(' ').Append(pose.TimeMs);
                AppendPose(sb, pose);
                sb.Append('\n');
            }
            if (s.Players.TryGetValue(s.LocalId, out var me))
                sb.Append("M ").Append(F(me.Health)).Append(' ').Append((int)me.Posture).Append('\n');
            foreach (var p in s.Players.Values)
                sb.Append("K ").Append(p.Id).Append(' ').Append(p.Kills).Append(' ').Append(p.Deaths).Append(' ').Append(Enc(p.Name)).Append('\n');
            foreach (var (st, auth) in s.DrainObjectStates())
                sb.Append("O ").Append(st.Id).Append(' ').Append(auth).Append(' ').Append(ObjLine(st)).Append('\n');
            // Clients get the host's enemies as interpolated pose lines, capped at ~25 per second per enemy.
            if (!s.IsHost)
            {
                double frameTime = s.NowMs;
                foreach (var en in s.Enemies.Values)
                {
                    // Skip bone interpolation and allocations on frames that cannot send a pose.
                    if (_enemyOutAt.TryGetValue(en.Id, out var at) && frameTime - at < 40) continue;
                    var pose = en.Buffer.Sample(frameTime);
                    if (pose == null) continue;
                    _enemyOutAt[en.Id] = frameTime;
                    if (_enemyOutPose.TryGetValue(en.Id, out var prev) && ReferenceEquals(prev, pose)) continue;
                    _enemyOutPose[en.Id] = pose;
                    sb.Append("EN ").Append(en.Id);
                    AppendEnemyPose(sb, pose);
                    sb.Append(' ').Append(pose.TimeMs).Append('\n');
                }
            }
        }
        while (_events.TryDequeue(out var e)) sb.Append(e).Append('\n');
        if (wantList)
        {
            foreach (var i in AllServers().OrderBy(x => x.PingMs < 0 ? 9999 : x.PingMs))
                sb.Append("B ").Append(Enc(i.Address)).Append(' ').Append(Enc(i.Name)).Append(' ').Append(Enc(i.HostName)).Append(' ')
                  .Append(i.Players).Append(' ').Append(i.MaxPlayers).Append(' ').Append(i.PingMs).Append(' ')
                  .Append(Enc(i.Map)).Append(' ').Append(Enc(i.Mode)).Append(' ').Append(i.HasPassword ? 1 : 0).Append(' ')
                  .Append(Enc(i.Version)).Append(' ').Append(i.Compatible ? 1 : 0).Append(' ').Append(i.Source).Append(' ')
                  .Append((int)i.Visibility).Append(' ').Append(Enc(i.FriendName)).Append('\n');
        }
        if (_wantFriends && _friends != null)
        {
            _wantFriends = false;
            foreach (var f in _friends.ListFriends().Take(60))
                sb.Append("F ").Append(f.SteamId).Append(' ').Append(Enc(f.Name)).Append(' ').Append(f.Online ? 1 : 0).Append(' ').Append(f.InHaymaker ? 1 : 0).Append('\n');
            sb.Append("F end\n");
        }
        return sb.ToString();
    }

    // Object state text: px py pz qx qy qz qw vx vy vz flags
    static string ObjLine(ObjState st) =>
        $"{F(st.Position.X)} {F(st.Position.Y)} {F(st.Position.Z)} {st.Rotation.X:0.#####} {st.Rotation.Y:0.#####} {st.Rotation.Z:0.#####} {st.Rotation.W:0.#####} " +
        $"{F(st.Velocity.X)} {F(st.Velocity.Y)} {F(st.Velocity.Z)} {(int)st.Flags}";

    static ObjState ParseObj(string[] t, int i, uint id) => new()
    {
        Id = id,
        Position = new(PF(t[i]), PF(t[i + 1]), PF(t[i + 2])),
        Rotation = new(PF(t[i + 3]), PF(t[i + 4]), PF(t[i + 5]), PF(t[i + 6])),
        Velocity = new(PF(t[i + 7]), PF(t[i + 8]), PF(t[i + 9])),
        Flags = (ObjFlags)PI(t[i + 10]),
    };

    public void Dispose()
    {
        lock (_lock)
        {
            _session?.Dispose(); _session = null;
            _lanHost?.Dispose(); _lanBrowse.Dispose(); _steamDir?.Dispose(); _friends?.Dispose();
            _steam?.Dispose();
        }
    }
}
