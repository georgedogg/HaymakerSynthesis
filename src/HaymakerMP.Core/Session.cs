using System.Diagnostics;
using System.Numerics;

namespace HaymakerMP.Core;

public enum SessionEventKind { Connected, Rejected, Disconnected, PlayerJoined, PlayerLeft, Damage, PlayerState, MapChange, HitRejected,
    ObjectAnnounced, ObjectDestroyed, MapRequested, Teleport,
    EnemyAnnounced, EnemyState, EnemyDestroyed, EnemyHit }

public sealed record SessionEvent(SessionEventKind Kind, byte PlayerId = 0, string? Text = null, DamageEvent? Damage = null,
    float Health = 0, Posture Posture = Posture.Standing, HitVerdict Verdict = HitVerdict.Accepted, NetObject? Obj = null, uint ObjId = 0,
    NetEnemy? Enemy = null, EnemyHitEvent? EnemyHit = null);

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
    public int ObjSendHz { get; set; } = 30;
    public int EnemySendHz { get; set; } = 15;
    public const int MaxEnemies = 64;     // enemies + their attack-preview ghosts
    public EnemyConfig EnemyCfg { get; } = new();
    /// <summary>The host's AI enemies (host: announced by the game bridge; client: as the host told us).</summary>
    public IReadOnlyDictionary<ushort, NetEnemy> Enemies => _enemies;
    public const int MaxObjects = 1024, MaxObjectsPerPlayer = 64;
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
    uint _objectSequence;
    // Host compares per client and object. Clients compare only the host's ordered stream.
    readonly Dictionary<(byte, uint), uint> _objectReceived = new();
    bool NewState(byte source, uint id, uint sequence)
    {
        if (_objectReceived.TryGetValue((source, id), out var last) && unchecked((int)(sequence - last)) <= 0) return false;
        _objectReceived[(source, id)] = sequence;
        return true;
    }
    readonly Dictionary<ushort, NetEnemy> _enemies = new();
    readonly Dictionary<ushort, EnemyPose> _outEnemy = new();     // host: newest pose per enemy waiting to go out
    double _lastEnemySent;
    double _lastMatchSent = -1e9;
    // Host: connections that haven't said Hello yet (dropped after HelloTimeoutMs) and rejected ones to close once the
    // Reject message has had time to arrive. Without this a silent or rejected peer holds a transport slot forever (Steam).
    readonly Dictionary<int, double> _pendingConns = new();
    readonly Dictionary<int, double> _kickAt = new();
    public int HelloTimeoutMs { get; set; } = 10_000;
    // Host: hit claims wait here until the attacker's pose stream covers the moment of impact. The claim travels
    // reliably and can overtake the unreliable pose that shows the punch; evaluating at once would rewind to a pose
    // 25+ ms old and reject real hits as LimbNotThere / SpeedImplausible.
    readonly Dictionary<byte, Queue<PendingClaim>> _claimQueue = new();
    public int MaxClaimWaitMs { get; set; } = 150;
    sealed record PendingClaim(HitClaim Claim, ushort EnemyId, bool IsEnemy, double ReceivedMs);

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
        if (IsHost) QueueClaim(0, c, 0, false);
        else if (IsActive) { var w = BeginMessage(Msg.HitClaim); c.Write(w); _transport.Send(_hostConn, w.Span, Channel.Reliable); }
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

    void ClearMapState()
    {
        _objectReceived.Clear(); _objects.Clear(); _outObj.Clear(); _inObj.Clear();
        _enemies.Clear(); _outEnemy.Clear();
        _claimQueue.Clear();
        _localPose = null;
        foreach (var player in _players.Values) player.Buffer.ClearSamples();
        if (Combat != null)
            foreach (var fighter in Combat.Players.Values) fighter.History.Clear();
    }

    public void ChangeMap(string map)
    {
        if (!IsHost || string.IsNullOrWhiteSpace(map)) return;
        Settings.Map = map;
        ClearMapState();
        var w = BeginMessage(Msg.MapChange); w.Str(map, 64); w.U32(++_mapGeneration);
        Broadcast(w, Channel.Reliable);
        _events.Enqueue(new(SessionEventKind.MapChange, Text: map));
    }

    /// <summary>Any player may ask for a map; the host switches if the server allows players to choose.</summary>
    public void RequestMap(string map)
    {
        if (string.IsNullOrWhiteSpace(map)) return;
        if (IsHost) { ChangeMap(map); return; }
        if (!IsActive) return;
        var w = BeginMessage(Msg.MapRequest); w.Str(map, 64);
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
            if (!AcceptAnnounce(o, LocalId))
            {
                if (_objects.TryGetValue(o.Id, out var existing)) _inObj.Add((existing.Last, existing.Authority));
                return;
            }
            var w = BeginMessage(Msg.ObjAnnounce); o.WriteAnnounce(w);
            Broadcast(w, Channel.Reliable);
        }
        else
        {
            _objects[o.Id] = o;
            var w = BeginMessage(Msg.ObjAnnounce); o.WriteAnnounce(w);
            _transport.Send(_hostConn, w.Span, Channel.Reliable);
        }
    }

    /// <summary>Queue the newest state of an object this player is moving (sent at ObjSendHz).</summary>
    public void PublishObjectState(ObjState st)
    {
        if (!IsActive || !_objects.TryGetValue(st.Id, out var o)) return;
        if (IsHost && HeldByOther(o, LocalId, NowMs))
        {
            _inObj.Add((o.Last, o.Authority));
            return;
        }
        bool edge = o.Last.Flags != st.Flags || o.Authority != LocalId;
        o.Last = st; o.Authority = LocalId; o.LastUpdateMs = NowMs;
        if (edge)
        {
            _outObj.Remove(st.Id);
            SendObjStates([st], LocalId, -1, channel: Channel.Reliable);
        }
        else _outObj[st.Id] = st;
    }

    public void DestroyObject(uint id)
    {
        if (!IsActive || !_objects.TryGetValue(id, out var obj) || HeldByOther(obj, LocalId, NowMs)) return;
        _objects.Remove(id);
        _outObj.Remove(id);
        var w = BeginMessage(Msg.ObjDestroy); w.U32(id);
        if (IsHost) Broadcast(w, Channel.Reliable);
        else _transport.Send(_hostConn, w.Span, Channel.Reliable);
    }

    /// <summary>Object states received since the last call (newest per object), with the player controlling each.</summary>
    public List<(ObjState state, byte authority)> DrainObjectStates()
    {
        if (_inObj.Count == 0) return [];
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
            // Second announce of the same map item (two players touched it): keep one record. If the first one is
            // holding it they keep it (nothing is relayed); otherwise the newest mover controls it.
            if (HeldByOther(existing, sender, NowMs)) return false;
            existing.Authority = sender; existing.Last = o.Last; existing.LastUpdateMs = NowMs;
            return true;
        }
        if (_objects.Count >= MaxObjects) return false;
        if (o.Kind == ObjKind.Spawned && _objects.Values.Count(x => x.Creator == sender && x.Kind == ObjKind.Spawned) >= MaxObjectsPerPlayer) return false;
        o.Creator = sender; o.Authority = sender; o.LastUpdateMs = NowMs;
        _objects[o.Id] = o;
        return true;
    }

    /// <summary>How long a holder's claim lasts without updates (a dropped connection releases it).</summary>
    public const int HeldLockMs = 1500;

    /// <summary>Someone other than <paramref name="sender"/> is holding the object right now.</summary>
    static bool HeldByOther(NetObject o, byte sender, double now) =>
        o.Authority != sender && (o.Last.Flags & ObjFlags.Held) != 0 && now - o.LastUpdateMs < HeldLockMs;

    /// <summary>
    /// While one player holds an object nobody else can take it over, not even by grabbing it too: the first
    /// holder keeps it until they let go, so two players grabbing the same item converge on one holder for
    /// everyone (the other player's copy follows the holder as soon as they release theirs).
    /// </summary>
    bool AcceptState(NetObject o, byte sender, ObjState st, double now)
    {
        if (HeldByOther(o, sender, now)) return false;
        o.Last = st; o.Authority = sender; o.LastUpdateMs = now;
        return true;
    }

    void SendObjStates(IEnumerable<ObjState> states, byte authority, int except, int onlyConn = -1, Channel channel = Channel.Unreliable)
    {
        var list = states.ToList();
        const int perPacket = 32;                         // 32 * 31 B + header < 1100 B
        for (int i = 0; i < list.Count; i += perPacket)
        {
            var w = BeginMessage(Msg.ObjState); w.U8(authority); w.U32(++_objectSequence);
            int n = Math.Min(perPacket, list.Count - i); w.U8((byte)n);
            for (int k = 0; k < n; k++) list[i + k].Write(w);
            if (onlyConn >= 0) _transport.Send(onlyConn, w.Span, channel);
            else if (IsHost) Broadcast(w, channel, except);
            else _transport.Send(_hostConn, w.Span, channel);
        }
    }

    // ---------------- AI enemies (host-owned, shown as puppets on clients) ----------------

    /// <summary>Host: a live game enemy exists (or its description changed). Late joiners get it from the table.</summary>
    public bool AnnounceEnemy(EnemyInfo info)
    {
        if (!IsHost || !IsActive) return false;
        if (!_enemies.TryGetValue(info.Id, out var e))
        {
            if (_enemies.Count >= MaxEnemies) return false;
            _enemies[info.Id] = e = new NetEnemy { Info = info };
        }
        else e.Info = info;
        e.LastUpdateMs = NowMs;
        var w = BeginMessage(Msg.EnemyAnnounce); info.Write(w);
        Broadcast(w, Channel.Reliable);
        return true;
    }

    /// <summary>Host: newest pose of an enemy (coalesced and sent at <see cref="EnemySendHz"/>).</summary>
    public void PublishEnemyPose(EnemyPose p)
    {
        if (!IsHost || !IsActive || !_enemies.TryGetValue(p.Id, out var e)) return;
        if (ReferenceEquals(e.Last, p)) p = p.Clone();
        e.Last = p; e.LastUpdateMs = NowMs;
        _outEnemy[p.Id] = p;
    }

    /// <summary>Host: enemy health/posture as the game reports it. Sent reliably when it changes.</summary>
    public void UpdateEnemyState(ushort id, float health, float maxHealth, Posture posture)
    {
        if (!IsHost || !IsActive || !_enemies.TryGetValue(id, out var e)) return;
        if (MathF.Abs(e.Info.Health - health) < 0.25f && e.Info.Posture == posture && MathF.Abs(e.Info.MaxHealth - maxHealth) < 0.25f) return;
        e.Info.Health = health; e.Info.MaxHealth = maxHealth; e.Info.Posture = posture;
        var w = BeginMessage(Msg.EnemyState); w.U16(id); w.F32(health); w.F32(maxHealth); w.U8((byte)posture);
        Broadcast(w, Channel.Reliable);
    }

    /// <summary>Host: the enemy left the game (despawned, body removed).</summary>
    public void DestroyEnemy(ushort id)
    {
        if (!IsHost || !_enemies.Remove(id)) return;
        _outEnemy.Remove(id);
        var w = BeginMessage(Msg.EnemyDestroy); w.U16(id);
        Broadcast(w, Channel.Reliable);
    }

    /// <summary>Client: enemy poses to render now (interpolated ~140 ms behind the host). Host: the poses it published.</summary>
    public IEnumerable<(NetEnemy enemy, EnemyPose pose)> SampleEnemies()
    {
        double now = NowMs;
        foreach (var e in _enemies.Values)
        {
            var p = IsHost ? e.Last : e.Buffer.Sample(now);
            if (p != null) yield return (e, p);
        }
    }

    /// <summary>A punch/weapon strike on a puppet. The host checks it and tells its game to hurt the real enemy.</summary>
    public void SubmitEnemyHit(ushort enemyId, HitClaim c)
    {
        c.ClaimId = ++_claimSeq;
        c.AttackerTimeMs = (uint)NowMs;
        if (IsHost) QueueClaim(0, c, enemyId, true);
        else if (IsActive)
        {
            var w = BeginMessage(Msg.EnemyHit); w.U16(enemyId); c.Write(w);
            _transport.Send(_hostConn, w.Span, Channel.Reliable);
        }
    }

    /// <summary>
    /// Host: the game saw an enemy's hand/foot reach remote player <paramref name="targetId"/>. Applies and broadcasts
    /// the damage like a player hit (attacker id <see cref="EnemyConfig.AttackerId"/>).
    /// </summary>
    public HitVerdict EnemyStrike(ushort enemyId, byte targetId, Limb limb, Vector3 point, Vector3 velocity)
    {
        if (!IsHost || !IsActive) return HitVerdict.UnknownPlayer;
        if (targetId == LocalId) return HitVerdict.SelfHit;                    // the host's own game handles its own player
        if (!_enemies.TryGetValue(enemyId, out var en)) return HitVerdict.UnknownEnemy;
        var (verdict, evt) = EnemyCombat.EvaluateStrike(Combat!, EnemyCfg, en, targetId, limb, point, velocity, NowMs);
        if (evt == null) return verdict;
        if (_players.TryGetValue(targetId, out var tp))
        { tp.Health = evt.NewHealth; tp.Posture = Combat!.Players[targetId].Posture; tp.Deaths = Combat.Players[targetId].Deaths; }
        var w = BeginMessage(Msg.Damage); evt.Write(w);
        Broadcast(w, Channel.Reliable);
        _events.Enqueue(new(SessionEventKind.Damage, evt.TargetId, Damage: evt));
        if (Match != null && evt.KnockedOut) { var a = new MatchActions(); Match.OnKnockout(EnemyConfig.AttackerId, targetId, NowMs, a); ApplyMatch(a, NowMs); }
        return HitVerdict.Accepted;
    }

    void HandleEnemyClaim(byte attacker, ushort enemyId, HitClaim c)
    {
        if (!_enemies.TryGetValue(enemyId, out var en))
        {
            if (attacker == LocalId) _events.Enqueue(new(SessionEventKind.HitRejected, 0, "UnknownEnemy", Verdict: HitVerdict.UnknownEnemy));
            return;
        }
        var (verdict, evt) = EnemyCombat.EvaluateHit(Combat!, EnemyCfg, attacker, c, en, NowMs);
        if (evt == null)
        {
            if (attacker == LocalId) _events.Enqueue(new(SessionEventKind.HitRejected, 0, verdict.ToString(), Verdict: verdict));
            return;
        }
        _events.Enqueue(new(SessionEventKind.EnemyHit, attacker, Enemy: en, EnemyHit: evt));
    }

    void FlushEnemyPoses(double now)
    {
        if (_outEnemy.Count == 0 || !Due(ref _lastEnemySent, now, EnemySendHz)) return;
        foreach (var p in _outEnemy.Values)
        {
            p.TimeMs = (uint)now;                                                // stamp at send time
            var history = _enemies[p.Id].Sent;
            if (history.Count == 8) history.Dequeue();
            history.Enqueue(p);
            var w = BeginMessage(Msg.EnemyPose); p.Write(w);
            Broadcast(w, Channel.Unreliable);
        }
        _outEnemy.Clear();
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
                    else if (IsHost && !_connToPlayer.ContainsKey(ev.Conn)) _pendingConns[ev.Conn] = now;
                    break;
                case TransportEventKind.Disconnected:
                    _pendingConns.Remove(ev.Conn); _kickAt.Remove(ev.Conn);
                    OnDisconnected(ev.Conn, ev.Reason ?? "disconnected");
                    break;
                case TransportEventKind.Data:
                    try { OnData(ev.Conn, ev.Data!); }
                    catch (WireException) { if (IsHost) _transport.Disconnect(ev.Conn, "malformed packet"); }
                    break;
            }
        }

        if (_localPose != null && IsActive && Due(ref _lastPoseSent, now, PoseSendHz))
        {
            _localPose.Seq = ++_poseSeq;
            _localPose.TimeMs = (uint)now;   // stamp at send time; the bridge always hands us the newest pose
            var w = BeginMessage(Msg.Pose);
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

        if (_outObj.Count > 0 && IsActive && Due(ref _lastObjSent, now, ObjSendHz))
        {
            SendObjStates(_outObj.Values, LocalId, except: -1);
            _outObj.Clear();
        }

        if (IsHost && IsActive) FlushEnemyPoses(now);

        if (IsHost)
        {
            ProcessClaims(now);
            HousekeepConnections(now);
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
            var w = BeginMessage(Msg.Teleport); w.U8(id); w.U8((byte)corner);
            Broadcast(w, Channel.Reliable);
            _events.Enqueue(new(SessionEventKind.Teleport, id, corner.ToString(), ObjId: (uint)corner));
        }
        if (a.Changed || now - _lastMatchSent > 1000)
        {
            _lastMatchSent = now;
            MatchViewAtMs = now;
            var w = BeginMessage(Msg.Match); Match!.State.Write(w);
            Broadcast(w, a.Changed ? Channel.Reliable : Channel.Unreliable);
        }
    }

    void SendHello()
    {
        var w = BeginMessage(Msg.Hello);
        w.Str(ModInfo.Version, 16); w.Str(_localName, 64);
        w.U8((byte)(_passwordHash?.Length ?? 0)); if (_passwordHash != null) w.Bytes(_passwordHash);
        _transport.Send(_hostConn, w.Span, Channel.Reliable);
    }

    // Unreliable updates can arrive after reliable travel, even on a return to the same map.
    uint _mapGeneration;
    static bool MapScoped(Msg type) => type is Msg.Pose or Msg.HitClaim or Msg.MapRequest
        or Msg.ObjAnnounce or Msg.ObjState or Msg.ObjDestroy or Msg.EnemyAnnounce
        or Msg.EnemyPose or Msg.EnemyState or Msg.EnemyDestroy or Msg.EnemyHit;

    WireWriter BeginMessage(Msg type)
    {
        var w = Protocol.Begin(type);
        if (MapScoped(type)) w.U32(_mapGeneration);
        return w;
    }

    void OnData(int conn, byte[] data)
    {
        var r = new WireReader(data);
        var type = (Msg)r.U8();
        if (MapScoped(type) && r.U32() != _mapGeneration) return;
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
                if (!p.Buffer.Add(pose, NowMs)) break;
                Combat!.RecordPose(id, pose);
                var w = BeginMessage(Msg.Pose); w.U8(id); PoseCodec.Write(w, pose);
                Broadcast(w, Channel.Unreliable, except: conn);
                break;
            }
            case Msg.HitClaim:
                QueueClaim(id, HitClaim.Read(ref r), 0, false);
                break;
            case Msg.EnemyHit:
            {
                ushort eid = r.U16();
                QueueClaim(id, HitClaim.Read(ref r), eid, true);
                break;
            }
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
                if (!ValidId(o, id)) break;
                if (!AcceptAnnounce(o, id))
                {
                    if (_objects.TryGetValue(o.Id, out var winner))
                        SendObjStates([winner.Last], winner.Authority, -1, conn, Channel.Reliable);
                    break;
                }
                _outObj.Remove(o.Id);
                var w = BeginMessage(Msg.ObjAnnounce); _objects[o.Id].WriteAnnounce(w);
                Broadcast(w, Channel.Reliable, except: conn);
                _events.Enqueue(new(SessionEventKind.ObjectAnnounced, id, Obj: _objects[o.Id]));
                break;
            }
            case Msg.ObjState:
            {
                r.U8();                                     // sender's claimed authority: the host uses the connection instead
                uint seq = r.U32();
                int n = r.U8();
                var relay = new List<ObjState>(n);
                double now = NowMs;
                for (int i = 0; i < n; i++)
                {
                    var st = ObjState.Read(ref r);
                    if (!_objects.TryGetValue(st.Id, out var o) || !NewState(id, st.Id, seq)) continue;
                    bool edge = o.Last.Flags != st.Flags || o.Authority != id;
                    if (!AcceptState(o, id, st, now))
                    {
                        // Correct a predicted grab even if the holder is momentarily stationary.
                        SendObjStates([o.Last], o.Authority, -1, conn, Channel.Reliable);
                        continue;
                    }
                    _outObj.Remove(st.Id);
                    _inObj.Add((st, id));
                    if (edge) SendObjStates([st], id, conn, channel: Channel.Reliable);
                    else relay.Add(st);
                }
                if (relay.Count > 0) SendObjStates(relay, id, except: conn);
                break;
            }
            case Msg.ObjDestroy:
            {
                uint oid = r.U32();
                if (_objects.TryGetValue(oid, out var o) && !HeldByOther(o, id, NowMs) && (o.Creator == id || o.Authority == id || o.Kind == ObjKind.Level))
                {
                    _objects.Remove(oid);
                    var w = BeginMessage(Msg.ObjDestroy); w.U32(oid);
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
            var w = BeginMessage(Msg.Reject); w.Str(reject, 200);
            _transport.Send(conn, w.Span, Channel.Reliable);
            _pendingConns.Remove(conn);
            _kickAt[conn] = NowMs + 2000;   // the client disconnects itself on Reject; close it ourselves if it doesn't
            return;
        }
        if (_connToPlayer.ContainsKey(conn)) return;
        _pendingConns.Remove(conn);
        byte id = 1;
        while (_players.ContainsKey(id)) id++;
        var rp = new RemotePlayer { Id = id, Name = name, Conn = conn, Health = Settings.StartHealth };
        _players[id] = rp; _connToPlayer[conn] = id;
        Combat!.AddPlayer(id);

        var wel = BeginMessage(Msg.Welcome);
        wel.U8(id); Settings.Write(wel); wel.U32(_mapGeneration);
        wel.U8((byte)_players.Count);
        foreach (var p in _players.Values)
        { wel.U8(p.Id); wel.Str(p.Name, 64); wel.F32(p.Health); wel.U8((byte)p.Posture); wel.U16((ushort)p.Kills); wel.U16((ushort)p.Deaths); }
        _transport.Send(conn, wel.Span, Channel.Reliable);
        // Everything already in the world, so the newcomer sees the same items in the same places.
        foreach (var o in _objects.Values)
        {
            var oa = BeginMessage(Msg.ObjAnnounce); o.WriteAnnounce(oa);
            _transport.Send(conn, oa.Span, Channel.Reliable);
        }

        // ... and the enemies already fighting, where they are now.
        foreach (var en in _enemies.Values)
        {
            var ea = BeginMessage(Msg.EnemyAnnounce); en.Info.Write(ea);
            _transport.Send(conn, ea.Span, Channel.Reliable);
            if (en.Last != null) { var ep = BeginMessage(Msg.EnemyPose); en.Last.Write(ep); _transport.Send(conn, ep.Span, Channel.Reliable); }
        }

        var j = BeginMessage(Msg.PlayerJoined); j.U8(id); j.Str(name, 64);
        Broadcast(j, Channel.Reliable, except: conn);
        _events.Enqueue(new(SessionEventKind.PlayerJoined, id, name));
        if (Match != null)
        {
            Match.AddPlayer(id);
            var m = BeginMessage(Msg.Match); Match.State.Write(m);
            _transport.Send(conn, m.Span, Channel.Reliable);
        }
    }

    /// <summary>Steady send pacing: keeps the average rate at <paramref name="hz"/> even when the loop wakes late.</summary>
    static bool Due(ref double last, double now, int hz)
    {
        double interval = 1000.0 / Math.Max(1, hz);
        if (now - last < interval) return false;
        last = Math.Max(last + interval, now - interval);
        return true;
    }

    void HousekeepConnections(double now)
    {
        foreach (var (conn, since) in _pendingConns.ToArray())
            if (now - since > HelloTimeoutMs) { _pendingConns.Remove(conn); _transport.Disconnect(conn, "no hello"); }
        foreach (var (conn, at) in _kickAt.ToArray())
            if (now >= at) { _kickAt.Remove(conn); _transport.Disconnect(conn, "rejected"); }
    }

    void QueueClaim(byte attacker, HitClaim c, ushort enemyId, bool isEnemy)
    {
        if (!_claimQueue.TryGetValue(attacker, out var q)) _claimQueue[attacker] = q = new Queue<PendingClaim>();
        if (q.Count >= 64) return;                                   // flood guard
        q.Enqueue(new PendingClaim(c, enemyId, isEnemy, NowMs));
        ProcessClaims(NowMs);
    }

    /// <summary>Evaluate queued claims in order, each once the attacker's poses reach its time (or it has waited long enough).</summary>
    void ProcessClaims(double now)
    {
        foreach (var (attacker, q) in _claimQueue)
        {
            while (q.Count > 0)
            {
                var pc = q.Peek();
                var latest = Combat!.Players.TryGetValue(attacker, out var st) ? st.History.Latest : null;
                bool covered = latest != null && unchecked((int)(latest.TimeMs - pc.Claim.AttackerTimeMs)) >= 0;
                if (!covered && now - pc.ReceivedMs < MaxClaimWaitMs) break;
                q.Dequeue();
                if (pc.IsEnemy) HandleEnemyClaim(attacker, pc.EnemyId, pc.Claim);
                else HandleClaim(attacker, pc.Claim);
            }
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
        var w = BeginMessage(Msg.Damage); evt.Write(w);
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
        var w = BeginMessage(Msg.PlayerState); w.U8(id); w.F32(health); w.U8((byte)posture); w.U16((ushort)kills); w.U16((ushort)deaths);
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
                LocalId = r.U8(); Settings = ServerSettings.Read(ref r); _mapGeneration = r.U32();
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
                Settings.Map = r.Str(); _mapGeneration = r.U32();
                ClearMapState();
                _events.Enqueue(new(SessionEventKind.MapChange, Text: Settings.Map));
                break;
            }
            case Msg.EnemyAnnounce:
            {
                var info = EnemyInfo.Read(ref r);
                if (!_enemies.TryGetValue(info.Id, out var e))
                {
                    if (_enemies.Count >= MaxEnemies) break;
                    _enemies[info.Id] = e = new NetEnemy { Info = info };
                }
                else e.Info = info;
                e.LastUpdateMs = NowMs;
                _events.Enqueue(new(SessionEventKind.EnemyAnnounced, Enemy: e));
                break;
            }
            case Msg.EnemyPose:
            {
                var p = EnemyPose.Read(ref r);
                if (!_enemies.TryGetValue(p.Id, out var e)) break;
                e.Last = p; e.LastUpdateMs = NowMs;
                e.Buffer.Add(p, NowMs);
                break;
            }
            case Msg.EnemyState:
            {
                ushort eid = r.U16(); float hp = r.F32(), max = r.F32(); var post = (Posture)Math.Min(r.U8(), (byte)4);
                if (!_enemies.TryGetValue(eid, out var e)) break;
                if (float.IsFinite(hp)) e.Info.Health = hp;
                if (float.IsFinite(max) && max > 0) e.Info.MaxHealth = max;
                e.Info.Posture = post;
                _events.Enqueue(new(SessionEventKind.EnemyState, Enemy: e, Health: e.Info.Health, Posture: post));
                break;
            }
            case Msg.EnemyDestroy:
            {
                ushort eid = r.U16();
                if (_enemies.Remove(eid)) _events.Enqueue(new(SessionEventKind.EnemyDestroyed, ObjId: eid));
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
                byte auth = r.U8(); uint seq = r.U32(); int n = r.U8();
                for (int i = 0; i < n; i++)
                {
                    var st = ObjState.Read(ref r);
                    if (!_objects.TryGetValue(st.Id, out var o) || !NewState(0, st.Id, seq) || auth == LocalId) continue;
                    _outObj.Remove(st.Id);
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
        _claimQueue.Remove(id);
        foreach (var key in _objectReceived.Keys.Where(k => k.Item1 == id).ToArray()) _objectReceived.Remove(key);
        foreach (var obj in _objects.Values)
        {
            if (obj.Authority != id || (obj.Last.Flags & ObjFlags.Held) == 0) continue;
            obj.Last.Flags &= ~ObjFlags.Held;
            obj.Authority = 0;
            _inObj.Add((obj.Last, 0));
            SendObjStates([obj.Last], 0, -1, channel: Channel.Reliable);
        }
        var w = BeginMessage(Msg.PlayerLeft); w.U8(id); w.Str(reason, 128);
        Broadcast(w, Channel.Reliable);
        _events.Enqueue(new(SessionEventKind.PlayerLeft, id, reason));
        _players.Remove(id);
        // Items the leaver spawned go with them: otherwise they stay on every screen until the map changes and still
        // count toward the per-player cap of whoever gets this id next. Map items they moved stay where they are.
        foreach (var o in _objects.Values.Where(o => o.Kind == ObjKind.Spawned && o.Creator == id).ToList())
        {
            _objects.Remove(o.Id); _outObj.Remove(o.Id);
            var d = BeginMessage(Msg.ObjDestroy); d.U32(o.Id);
            Broadcast(d, Channel.Reliable);
            _events.Enqueue(new(SessionEventKind.ObjectDestroyed, id, ObjId: o.Id));
        }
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
