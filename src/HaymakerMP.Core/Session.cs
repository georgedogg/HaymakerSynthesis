using System.Diagnostics;

namespace HaymakerMP.Core;

public enum SessionEventKind { Connected, Rejected, Disconnected, PlayerJoined, PlayerLeft, Damage, PlayerState, MapChange, HitRejected,
    ObjectAnnounced, ObjectDestroyed, MapRequested, Teleport }

public sealed record SessionEvent(SessionEventKind Kind, byte PlayerId = 0, string? Text = null, DamageEvent? Damage = null,
    float Health = 0, Posture Posture = Posture.Standing, HitVerdict Verdict = HitVerdict.Accepted, NetObject? Obj = null, uint ObjId = 0);

public sealed class RemotePlayer
{
    public byte Id;
    public string Name = "";
    public int Conn = -1;                     // host only: transport connection of this player
    public float Health;
    public Posture Posture;
    public int Kills, Deaths;
    public readonly InterpolationBuffer Buffer = new();
}

/// <summary>
/// Listen-server session. The host is player 0 and plays normally; it owns health/damage/respawn.
/// Clients send poses (unreliable) and hit claims (reliable); the host relays poses and broadcasts
/// authoritative results. If the host leaves the session ends for everyone (no host migration).
/// </summary>
public sealed class GameSession : IDisposable
{
    public bool IsHost { get; }
    public byte LocalId { get; private set; }
    public bool IsActive { get; private set; }
    public ServerSettings Settings { get; private set; }
    public IReadOnlyDictionary<byte, RemotePlayer> Players => _players;
    public CombatAuthority? Combat { get; }
    public int PoseSendHz { get; set; } = 40;
    public int ObjSendHz { get; set; } = 20;
    public const int MaxObjects = 256, MaxObjectsPerPlayer = 64;
    public IReadOnlyDictionary<uint, NetObject> Objects => _objects;
    /// <summary>Host: the MMA rules (null in sandbox mode).</summary>
    public MmaMatch? Match { get; }
    /// <summary>Latest MMA fight state (host: own; client: from the host). Null in sandbox mode.</summary>
    public MatchState? MatchView { get; private set; }
    public double MatchViewAtMs { get; private set; }
    /// <summary>Host: extra admission rule per connection (e.g. friends-only). Returns a reject reason or null.</summary>
    public Func<int, string?>? Admission { get; set; }
    public double NowMs => _clock.Elapsed.TotalMilliseconds;

    readonly ITransport _transport;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Dictionary<byte, RemotePlayer> _players = new();
    readonly Dictionary<int, byte> _connToPlayer = new();
    readonly Queue<SessionEvent> _events = new();
    readonly string _localName;
    readonly byte[]? _passwordHash;
    int _hostConn = -1;
    ushort _poseSeq;
    uint _claimSeq;
    double _lastPoseSent;
    PlayerPose? _localPose;
    readonly Dictionary<uint, NetObject> _objects = new();
    readonly Dictionary<uint, ObjState> _outObj = new();          // local authority states waiting to be sent
    readonly List<(ObjState state, byte authority)> _inObj = new(); // received states for the game
    double _lastObjSent;
    double _lastMatchSent = -1e9;

    GameSession(ITransport t, bool host, ServerSettings settings, string localName, byte[]? passwordHash)
    {
        _transport = t; IsHost = host; Settings = settings; _localName = localName; _passwordHash = passwordHash;
        if (host)
        {
            Combat = new CombatAuthority { Settings = settings };
            Combat.AddPlayer(0);
            _players[0] = new RemotePlayer { Id = 0, Name = localName, Health = settings.StartHealth };
            LocalId = 0; IsActive = true;
            if (settings.GameMode == GameMode.Mma)
            {
                Match = new MmaMatch
                {
                    Rounds = Math.Clamp(settings.MmaRounds, 1, 9), RoundMs = Math.Clamp(settings.MmaRoundSeconds, 30, 600) * 1000,
                    FullHealth = settings.StartHealth, NameOf = id => _players.TryGetValue(id, out var p) ? p.Name : $"#{id}",
                };
                Match.AddPlayer(0);
                Combat.CanHit = Match.CanHit;
                Combat.AutoRespawn = false;
                MatchView = Match.State;
            }
        }
    }

    public static GameSession Host(ITransport t, ServerSettings settings, string localName, string? password)
    {
        settings.MaxPlayers = Math.Clamp(settings.MaxPlayers, 2, ModInfo.MaxPlayersHardLimit);
        settings.HasPassword = !string.IsNullOrEmpty(password);
        settings.HostName = localName;
        var s = new GameSession(t, true, settings, localName, settings.HasPassword ? Protocol.HashPassword(password!, settings.Name) : null);
        t.Listen();
        return s;
    }

    public static GameSession Join(ITransport t, string address, string localName, string? password, string serverName)
    {
        var s = new GameSession(t, false, new ServerSettings(), localName,
            string.IsNullOrEmpty(password) ? null : Protocol.HashPassword(password, serverName));
        s._hostConn = t.Connect(address);
        return s;
    }

    public bool TryDequeue(out SessionEvent e) => _events.TryDequeue(out e!);

    // ---------------- local input (from the game bridge) ----------------

    public void SetLocalPose(PlayerPose p)
    {
        p.TimeMs = (uint)NowMs;
        _localPose = p;
    }

    /// <summary>Report a strike detected by the local game. Host evaluates immediately; clients send a claim.</summary>
    public void SubmitHit(HitClaim c)
    {
        c.ClaimId = ++_claimSeq;
        c.AttackerTimeMs = (uint)NowMs;
        if (IsHost) HandleClaim(0, c);
        else if (IsActive) { var w = Protocol.Begin(Msg.HitClaim); c.Write(w); _transport.Send(_hostConn, w.Span, Channel.Reliable); }
    }

    /// <summary>Remote players' poses for rendering now (interpolated).</summary>
    public IEnumerable<(RemotePlayer player, PlayerPose pose)> RemotePoses()
    {
        double now = NowMs;
        foreach (var p in _players.Values)
        {
            if (p.Id == LocalId) continue;
            var pose = p.Buffer.Sample(now);
            if (pose != null) yield return (p, pose);
        }
    }

    public void ChangeMap(string map)
    {
        if (!IsHost || string.IsNullOrWhiteSpace(map)) return;
        Settings.Map = map;
        _objects.Clear(); _outObj.Clear();        // items belong to the map they were in
        var w = Protocol.Begin(Msg.MapChange); w.Str(map, 64);
        Broadcast(w, Channel.Reliable);
        _events.Enqueue(new(SessionEventKind.MapChange, Text: map));
    }

    /// <summary>Any player may ask for a map; the host switches if the server allows players to choose.</summary>
    public void RequestMap(string map)
    {
        if (string.IsNullOrWhiteSpace(map)) return;
        if (IsHost) { ChangeMap(map); return; }
        if (!IsActive) return;
        var w = Protocol.Begin(Msg.MapRequest); w.Str(map, 64);
        _transport.Send(_hostConn, w.Span, Channel.Reliable);
    }

    // ---------------- networked objects (sandbox items) ----------------

    /// <summary>Id for a map-placed actor: identical on every client because it is derived from the actor's name.</summary>
    public static uint LevelObjectId(string levelRef)
    {
        uint h = 2166136261;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(levelRef)) { h ^= b; h *= 16777619; }
        return 0xFF000000u | (h & 0xFFFFFFu);
    }

    /// <summary>Tell everyone about an object this player created or started moving.</summary>
    public void AnnounceObject(NetObject o)
    {
        if (!IsActive) return;
        o.Creator = LocalId; o.Authority = LocalId; o.LastUpdateMs = NowMs;
        if (!ValidId(o, LocalId)) return;
        if (IsHost)
        {
            if (!AcceptAnnounce(o, LocalId)) return;
            var w = Protocol.Begin(Msg.ObjAnnounce); o.WriteAnnounce(w);
            Broadcast(w, Channel.Reliable);
        }
        else
        {
            _objects[o.Id] = o;
            var w = Protocol.Begin(Msg.ObjAnnounce); o.WriteAnnounce(w);
            _transport.Send(_hostConn, w.Span, Channel.Reliable);
        }
    }

    /// <summary>Queue the newest state of an object this player is moving (sent at ObjSendHz).</summary>
    public void PublishObjectState(ObjState st)
    {
        if (!IsActive || !_objects.TryGetValue(st.Id, out var o)) return;
        o.Last = st; o.Authority = LocalId; o.LastUpdateMs = NowMs;
        _outObj[st.Id] = st;
    }

    public void DestroyObject(uint id)
    {
        if (!IsActive || !_objects.Remove(id)) return;
        _outObj.Remove(id);
        var w = Protocol.Begin(Msg.ObjDestroy); w.U32(id);
        if (IsHost) Broadcast(w, Channel.Reliable);
        else _transport.Send(_hostConn, w.Span, Channel.Reliable);
    }

    /// <summary>Object states received since the last call (newest per object), with the player controlling each.</summary>
    public List<(ObjState state, byte authority)> DrainObjectStates()
    {
        var latest = new Dictionary<uint, (ObjState, byte)>();
        foreach (var e in _inObj) latest[e.state.Id] = e;
        _inObj.Clear();
        return latest.Values.ToList();
    }

    static bool ValidId(NetObject o, byte sender) =>
        o.Kind == ObjKind.Level ? o.Id == LevelObjectId(o.Ref) : (o.Id >> 24) == sender && (o.Id >> 24) != 0xFF;

    bool AcceptAnnounce(NetObject o, byte sender)
    {
        if (_objects.TryGetValue(o.Id, out var existing))
        {
            // Second announce of the same map item (two players grabbed it): keep one record, newest mover controls it.
            existing.Authority = sender; existing.Last = o.Last; existing.LastUpdateMs = NowMs;
            return true;
        }
        if (_objects.Count >= MaxObjects) return false;
        if (o.Kind == ObjKind.Spawned && _objects.Values.Count(x => x.Creator == sender && x.Kind == ObjKind.Spawned) >= MaxObjectsPerPlayer) return false;
        o.Creator = sender; o.Authority = sender; o.LastUpdateMs = NowMs;
        _objects[o.Id] = o;
        return true;
    }

    /// <summary>A held object can't be taken over by someone who isn't holding it.</summary>
    bool AcceptState(NetObject o, byte sender, ObjState st, double now)
    {
        if (o.Authority != sender && (o.Last.Flags & ObjFlags.Held) != 0 && (st.Flags & ObjFlags.Held) == 0 && now - o.LastUpdateMs < 400)
            return false;
        o.Last = st; o.Authority = sender; o.LastUpdateMs = now;
        return true;
    }

    void SendObjStates(IEnumerable<ObjState> states, byte authority, int except, int onlyConn = -1)
    {
        var list = states.ToList();
        const int perPacket = 32;                         // 32 * 31 B + header < 1100 B
        for (int i = 0; i < list.Count; i += perPacket)
        {
            var w = Protocol.Begin(Msg.ObjState); w.U8(authority);
            int n = Math.Min(perPacket, list.Count - i); w.U8((byte)n);
            for (int k = 0; k < n; k++) list[i + k].Write(w);
            if (onlyConn >= 0) _transport.Send(onlyConn, w.Span, Channel.Unreliable);
            else if (IsHost) Broadcast(w, Channel.Unreliable, except);
            else _transport.Send(_hostConn, w.Span, Channel.Unreliable);
        }
    }

    // ---------------- pump ----------------

    public void Update()
    {
        double now = NowMs;
        foreach (var ev in _transport.Poll(now))
        {
            switch (ev.Kind)
            {
                case TransportEventKind.Connected:
                    if (!IsHost && ev.Conn == _hostConn) SendHello();
                    break;
                case TransportEventKind.Disconnected:
                    OnDisconnected(ev.Conn, ev.Reason ?? "disconnected");
                    break;
                case TransportEventKind.Data:
                    try { OnData(ev.Conn, ev.Data!); }
                    catch (WireException) { if (IsHost) _transport.Disconnect(ev.Conn, "malformed packet"); }
                    break;
            }
        }

        if (_localPose != null && IsActive && now - _lastPoseSent >= 1000.0 / PoseSendHz)
        {
            _lastPoseSent = now;
            _localPose.Seq = ++_poseSeq;
            _localPose.TimeMs = (uint)now;   // stamp at send time; the bridge always hands us the newest pose
            var w = Protocol.Begin(Msg.Pose);
            if (IsHost)
            {
                Combat!.RecordPose(0, _localPose);
                w.U8(0); PoseCodec.Write(w, _localPose);
                Broadcast(w, Channel.Unreliable);
            }
            else
            {
                PoseCodec.Write(w, _localPose);
                _transport.Send(_hostConn, w.Span, Channel.Unreliable);
            }
        }

        if (_outObj.Count > 0 && IsActive && now - _lastObjSent >= 1000.0 / ObjSendHz)
        {
            _lastObjSent = now;
            SendObjStates(_outObj.Values, LocalId, except: -1);
            _outObj.Clear();
        }

        if (IsHost)
        {
            foreach (var s in Combat!.Tick(now))
            {
                if (_players.TryGetValue(s.Id, out var rp)) { rp.Health = s.Health; rp.Posture = s.Posture; }
                SendState(s.Id, s.Health, s.Posture, s.Kills, s.Deaths);
            }
            if (Match != null) ApplyMatch(Match.Tick(now), now);
        }
    }

    void ApplyMatch(MatchActions a, double now)
    {
        foreach (var (id, hp) in a.Heal)
        {
            if (!Combat!.Players.TryGetValue(id, out var cs)) continue;
            float target = hp >= 0 ? hp : MathF.Min(Settings.StartHealth, cs.Health + -hp);
            var s = Combat.Revive(id, target)!;
            if (_players.TryGetValue(id, out var rp)) { rp.Health = s.Health; rp.Posture = s.Posture; }
            SendState(id, s.Health, s.Posture, s.Kills, s.Deaths);
        }
        foreach (var (id, corner) in a.Teleport)
        {
            if (!_players.ContainsKey(id)) continue;
            var w = Protocol.Begin(Msg.Teleport); w.U8(id); w.U8((byte)corner);
            Broadcast(w, Channel.Reliable);
            _events.Enqueue(new(SessionEventKind.Teleport, id, corner.ToString(), ObjId: (uint)corner));
        }
        if (a.Changed || now - _lastMatchSent > 1000)
        {
            _lastMatchSent = now;
            MatchViewAtMs = now;
            var w = Protocol.Begin(Msg.Match); Match!.State.Write(w);
            Broadcast(w, a.Changed ? Channel.Reliable : Channel.Unreliable);
        }
    }

    void SendHello()
    {
        var w = Protocol.Begin(Msg.Hello);
        w.Str(ModInfo.Version, 16); w.Str(_localName, 64);
        w.U8((byte)(_passwordHash?.Length ?? 0)); if (_passwordHash != null) w.Bytes(_passwordHash);
        _transport.Send(_hostConn, w.Span, Channel.Reliable);
    }

    void OnData(int conn, byte[] data)
    {
        var r = new WireReader(data);
        var type = (Msg)r.U8();
        if (IsHost) HostReceive(conn, type, ref r);
        else if (conn == _hostConn) ClientReceive(type, ref r);
    }

    // ---------------- host ----------------

    void HostReceive(int conn, Msg type, ref WireReader r)
    {
        if (type == Msg.Hello) { HandleHello(conn, ref r); return; }
        if (!_connToPlayer.TryGetValue(conn, out var id)) return;      // must say Hello first
        switch (type)
        {
            case Msg.Pose:
            {
                var pose = PoseCodec.Read(ref r);
                var p = _players[id];
                p.Buffer.Add(pose, NowMs);
                Combat!.RecordPose(id, pose);
                var w = Protocol.Begin(Msg.Pose); w.U8(id); PoseCodec.Write(w, pose);
                Broadcast(w, Channel.Unreliable, except: conn);
                break;
            }
            case Msg.HitClaim:
                HandleClaim(id, HitClaim.Read(ref r));
                break;
            case Msg.MapRequest:
            {
                var map = r.Str();
                if (map.Length == 0 || map.Length > 64) break;
                _events.Enqueue(new(SessionEventKind.MapRequested, id, map));
                if (Settings.PlayersChooseMap) ChangeMap(map);
                break;
            }
            case Msg.ObjAnnounce:
            {
                var o = NetObject.ReadAnnounce(ref r);
                if (!ValidId(o, id) || !AcceptAnnounce(o, id)) break;
                var w = Protocol.Begin(Msg.ObjAnnounce); _objects[o.Id].WriteAnnounce(w);
                Broadcast(w, Channel.Reliable, except: conn);
                _events.Enqueue(new(SessionEventKind.ObjectAnnounced, id, Obj: _objects[o.Id]));
                break;
            }
            case Msg.ObjState:
            {
                r.U8();                                     // sender's claimed authority: the host uses the connection instead
                int n = r.U8();
                var relay = new List<ObjState>(n);
                double now = NowMs;
                for (int i = 0; i < n; i++)
                {
                    var st = ObjState.Read(ref r);
                    if (_objects.TryGetValue(st.Id, out var o) && AcceptState(o, id, st, now))
                    { relay.Add(st); _inObj.Add((st, id)); }
                }
                if (relay.Count > 0) SendObjStates(relay, id, except: conn);
                break;
            }
            case Msg.ObjDestroy:
            {
                uint oid = r.U32();
                if (_objects.TryGetValue(oid, out var o) && (o.Creator == id || o.Authority == id || o.Kind == ObjKind.Level))
                {
                    _objects.Remove(oid);
                    var w = Protocol.Begin(Msg.ObjDestroy); w.U32(oid);
                    Broadcast(w, Channel.Reliable, except: conn);
                    _events.Enqueue(new(SessionEventKind.ObjectDestroyed, id, ObjId: oid));
                }
                break;
            }
        }
    }

    void HandleHello(int conn, ref WireReader r)
    {
        string ver = r.Str(); string name = Sanitize(r.Str());
        int hl = r.U8(); var hash = r.Bytes(hl).ToArray();
        string? reject = null;
        if (ver != ModInfo.Version) reject = $"Version mismatch: server runs HaymakerMP {ModInfo.Version}, you have {ver}. Install the same version.";
        else if (_players.Count >= Settings.MaxPlayers) reject = "Server is full.";
        else if (_passwordHash != null && !hash.AsSpan().SequenceEqual(_passwordHash)) reject = "Wrong password.";
        else if (Admission?.Invoke(conn) is string why) reject = why;
        if (reject != null)
        {
            var w = Protocol.Begin(Msg.Reject); w.Str(reject, 200);
            _transport.Send(conn, w.Span, Channel.Reliable);
            return; // the client disconnects itself on Reject; transport timeout cleans up otherwise
        }
        if (_connToPlayer.ContainsKey(conn)) return;
        byte id = 1;
        while (_players.ContainsKey(id)) id++;
        var rp = new RemotePlayer { Id = id, Name = name, Conn = conn, Health = Settings.StartHealth };
        _players[id] = rp; _connToPlayer[conn] = id;
        Combat!.AddPlayer(id);

        var wel = Protocol.Begin(Msg.Welcome);
        wel.U8(id); Settings.Write(wel);
        wel.U8((byte)_players.Count);
        foreach (var p in _players.Values)
        { wel.U8(p.Id); wel.Str(p.Name, 64); wel.F32(p.Health); wel.U8((byte)p.Posture); wel.U16((ushort)p.Kills); wel.U16((ushort)p.Deaths); }
        _transport.Send(conn, wel.Span, Channel.Reliable);
        // Everything already in the world, so the newcomer sees the same items in the same places.
        foreach (var o in _objects.Values)
        {
            var oa = Protocol.Begin(Msg.ObjAnnounce); o.WriteAnnounce(oa);
            _transport.Send(conn, oa.Span, Channel.Reliable);
        }

        var j = Protocol.Begin(Msg.PlayerJoined); j.U8(id); j.Str(name, 64);
        Broadcast(j, Channel.Reliable, except: conn);
        _events.Enqueue(new(SessionEventKind.PlayerJoined, id, name));
        if (Match != null)
        {
            Match.AddPlayer(id);
            var m = Protocol.Begin(Msg.Match); Match.State.Write(m);
            _transport.Send(conn, m.Span, Channel.Reliable);
        }
    }

    void HandleClaim(byte attacker, HitClaim c)
    {
        var (verdict, evt) = Combat!.Evaluate(attacker, c, NowMs);
        if (evt == null)
        {
            if (attacker == LocalId) _events.Enqueue(new(SessionEventKind.HitRejected, c.TargetId, verdict.ToString(), Verdict: verdict));
            return;
        }
        if (_players.TryGetValue(evt.TargetId, out var tp))
        { tp.Health = evt.NewHealth; tp.Posture = Combat.Players[evt.TargetId].Posture; tp.Deaths = Combat.Players[evt.TargetId].Deaths; }
        if (_players.TryGetValue(attacker, out var ap)) ap.Kills = Combat.Players[attacker].Kills;
        var w = Protocol.Begin(Msg.Damage); evt.Write(w);
        Broadcast(w, Channel.Reliable);
        _events.Enqueue(new(SessionEventKind.Damage, evt.TargetId, Damage: evt));
        if (Match != null)
        {
            Match.OnDamage(attacker, evt.Damage);
            if (evt.KnockedOut) { var a = new MatchActions(); Match.OnKnockout(attacker, evt.TargetId, NowMs, a); ApplyMatch(a, NowMs); }
        }
    }

    void SendState(byte id, float health, Posture posture, int kills, int deaths)
    {
        var w = Protocol.Begin(Msg.PlayerState); w.U8(id); w.F32(health); w.U8((byte)posture); w.U16((ushort)kills); w.U16((ushort)deaths);
        Broadcast(w, Channel.Reliable);
        _events.Enqueue(new(SessionEventKind.PlayerState, id, Health: health, Posture: posture));
    }

    void Broadcast(WireWriter w, Channel ch, int except = -1)
    {
        foreach (var p in _players.Values)
            if (p.Conn >= 0 && p.Conn != except) _transport.Send(p.Conn, w.Span, ch);
    }

    // ---------------- client ----------------

    void ClientReceive(Msg type, ref WireReader r)
    {
        switch (type)
        {
            case Msg.Welcome:
            {
                LocalId = r.U8(); Settings = ServerSettings.Read(ref r);
                int n = r.U8();
                for (int i = 0; i < n; i++)
                {
                    var p = new RemotePlayer { Id = r.U8(), Name = r.Str(), Health = r.F32(), Posture = (Posture)r.U8(), Kills = r.U16(), Deaths = r.U16() };
                    _players[p.Id] = p;
                }
                IsActive = true;
                _events.Enqueue(new(SessionEventKind.Connected, LocalId, Settings.Name));
                break;
            }
            case Msg.Reject:
            {
                var why = r.Str();
                _events.Enqueue(new(SessionEventKind.Rejected, Text: why));
                _transport.Disconnect(_hostConn, "rejected");
                IsActive = false;
                break;
            }
            case Msg.PlayerJoined:
            {
                var p = new RemotePlayer { Id = r.U8(), Name = r.Str(), Health = Settings.StartHealth };
                _players[p.Id] = p;
                _events.Enqueue(new(SessionEventKind.PlayerJoined, p.Id, p.Name));
                break;
            }
            case Msg.PlayerLeft:
            {
                byte id = r.U8(); var why = r.Str();
                _players.Remove(id);
                _events.Enqueue(new(SessionEventKind.PlayerLeft, id, why));
                break;
            }
            case Msg.Pose:
            {
                byte id = r.U8(); var pose = PoseCodec.Read(ref r);
                if (_players.TryGetValue(id, out var p)) p.Buffer.Add(pose, NowMs);
                break;
            }
            case Msg.Damage:
            {
                var d = DamageEvent.Read(ref r);
                if (_players.TryGetValue(d.TargetId, out var p))
                {
                    p.Health = d.NewHealth;
                    if (d.KnockedOut) { p.Posture = Posture.Dead; p.Deaths++; } else if (d.StunSeconds > 0) p.Posture = Posture.Stunned;
                }
                if (d.KnockedOut && _players.TryGetValue(d.AttackerId, out var a)) a.Kills++;
                _events.Enqueue(new(SessionEventKind.Damage, d.TargetId, Damage: d));
                break;
            }
            case Msg.PlayerState:
            {
                byte id = r.U8(); float h = r.F32(); var post = (Posture)r.U8(); int k = r.U16(), dth = r.U16();
                if (_players.TryGetValue(id, out var p)) { p.Health = h; p.Posture = post; p.Kills = k; p.Deaths = dth; }
                _events.Enqueue(new(SessionEventKind.PlayerState, id, Health: h, Posture: post));
                break;
            }
            case Msg.Match:
                MatchView = MatchState.Read(ref r); MatchViewAtMs = NowMs;
                break;
            case Msg.Teleport:
            {
                byte id = r.U8(); var corner = (Corner)Math.Min(r.U8(), (byte)2);
                _events.Enqueue(new(SessionEventKind.Teleport, id, corner.ToString(), ObjId: (uint)corner));
                break;
            }
            case Msg.MapChange:
            {
                Settings.Map = r.Str();
                _objects.Clear(); _outObj.Clear();
                _events.Enqueue(new(SessionEventKind.MapChange, Text: Settings.Map));
                break;
            }
            case Msg.ObjAnnounce:
            {
                var o = NetObject.ReadAnnounce(ref r);
                o.LastUpdateMs = NowMs;
                _objects[o.Id] = o;
                _events.Enqueue(new(SessionEventKind.ObjectAnnounced, o.Creator, Obj: o));
                break;
            }
            case Msg.ObjState:
            {
                byte auth = r.U8(); int n = r.U8();
                for (int i = 0; i < n; i++)
                {
                    var st = ObjState.Read(ref r);
                    if (auth == LocalId || !_objects.TryGetValue(st.Id, out var o)) continue;
                    o.Last = st; o.Authority = auth; o.LastUpdateMs = NowMs;
                    _inObj.Add((st, auth));
                }
                break;
            }
            case Msg.ObjDestroy:
            {
                uint oid = r.U32();
                if (_objects.Remove(oid)) _events.Enqueue(new(SessionEventKind.ObjectDestroyed, ObjId: oid));
                break;
            }
        }
    }

    void OnDisconnected(int conn, string reason)
    {
        if (!IsHost)
        {
            if (conn != _hostConn) return;
            bool wasActive = IsActive;
            IsActive = false;
            _events.Enqueue(new(SessionEventKind.Disconnected, Text: wasActive ? $"Lost connection to host ({reason})" : $"Could not connect ({reason})"));
            return;
        }
        if (!_connToPlayer.Remove(conn, out var id)) return;
        Combat!.RemovePlayer(id);
        var w = Protocol.Begin(Msg.PlayerLeft); w.U8(id); w.Str(reason, 128);
        Broadcast(w, Channel.Reliable);
        _events.Enqueue(new(SessionEventKind.PlayerLeft, id, reason));
        _players.Remove(id);
        if (Match != null) { var a = new MatchActions(); Match.RemovePlayer(id, NowMs, a); ApplyMatch(a, NowMs); }
    }

    static string Sanitize(string s)
    {
        s = new string(s.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return s.Length == 0 ? "Player" : s.Length > 32 ? s[..32] : s;
    }

    public void Leave(string reason = "left")
    {
        if (IsHost) foreach (var p in _players.Values) { if (p.Conn >= 0) _transport.Disconnect(p.Conn, "Host closed the server"); }
        else if (_hostConn >= 0) _transport.Disconnect(_hostConn, reason);
        IsActive = false;
    }

    public void Dispose() { Leave(); _transport.Dispose(); }
}
