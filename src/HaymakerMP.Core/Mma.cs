namespace HaymakerMP.Core;

public enum MatchPhase : byte { Waiting = 0, Intro = 1, Fighting = 2, RoundBreak = 3, Result = 4 }

/// <summary>Corner a player is sent to when a fight (or round) starts.</summary>
public enum Corner : byte { Red = 0, Blue = 1, Spectator = 2 }

/// <summary>What everyone sees of the current MMA fight. Broadcast by the host.</summary>
public sealed class MatchState
{
    public const byte None = 255;
    public MatchPhase Phase;
    public byte Round, Rounds;
    public uint MsLeft;                    // time left in the current phase
    public byte Red = None, Blue = None;   // fighters
    public byte RedRounds, BlueRounds;     // rounds won on the judges' cards so far
    public string Result = "";             // last fight's result, e.g. "Alex wins by KO (R2 1:13)"
    public Dictionary<byte, int> Wins = new();
    public List<byte> Queue = new();       // who fights next, in order (fighters first)

    public void Write(WireWriter w)
    {
        w.U8((byte)Phase); w.U8(Round); w.U8(Rounds); w.U32(MsLeft); w.U8(Red); w.U8(Blue);
        w.U8(RedRounds); w.U8(BlueRounds); w.Str(Result, 120);
        w.U8((byte)Math.Min(Wins.Count, 16));
        foreach (var (id, n) in Wins.Take(16)) { w.U8(id); w.U16((ushort)Math.Min(n, ushort.MaxValue)); }
        w.U8((byte)Math.Min(Queue.Count, 16));
        foreach (var id in Queue.Take(16)) w.U8(id);
    }

    public static MatchState Read(ref WireReader r)
    {
        var s = new MatchState
        {
            Phase = (MatchPhase)Math.Min(r.U8(), (byte)4), Round = r.U8(), Rounds = r.U8(), MsLeft = r.U32(), Red = r.U8(), Blue = r.U8(),
            RedRounds = r.U8(), BlueRounds = r.U8(), Result = r.Str(),
        };
        int n = Math.Min(r.U8(), (byte)16);
        for (int i = 0; i < n; i++) { byte id = r.U8(); s.Wins[id] = r.U16(); }
        n = Math.Min(r.U8(), (byte)16);
        for (int i = 0; i < n; i++) s.Queue.Add(r.U8());
        return s;
    }

    public Corner CornerOf(byte id) => id == Red ? Corner.Red : id == Blue ? Corner.Blue : Corner.Spectator;
}

/// <summary>Things the session must do on behalf of the match (heal, move players).</summary>
public sealed class MatchActions
{
    public readonly List<(byte id, float health)> Heal = new();     // set health, stand up (revives knocked-out players)
    public readonly List<(byte id, Corner corner)> Teleport = new();
    public bool Changed;                                             // phase/fighters/score changed: broadcast now
}

/// <summary>
/// MMA rules on the host: one-on-one fights in rounds, everyone else queues and watches.
/// A knock-out ends the fight at once. If the last round ends with both standing, the judges give each
/// round to whoever landed more damage in it; more rounds wins, then more total damage, else a draw.
/// The winner stays on for the next challenger; the loser goes to the back of the queue.
/// </summary>
public sealed class MmaMatch
{
    public int IntroMs = 6000, BreakMs = 15000, ResultMs = 8000;
    public float BreakRecovery = 25f;      // health given back between rounds (capped at full)
    public int Rounds { get; set; } = 3;
    public int RoundMs { get; set; } = 120_000;
    public float FullHealth { get; set; } = 100f;
    public Func<byte, string> NameOf { get; set; } = id => $"#{id}";

    public MatchState State { get; } = new();
    readonly List<byte> _queue = new();
    double _phaseEnds;
    float _roundRed, _roundBlue, _totalRed, _totalBlue;
    double _roundStarted;

    public IReadOnlyList<byte> Queue => _queue;
    public bool IsFighter(byte id) => id == State.Red || id == State.Blue;

    /// <summary>Only the two fighters can hurt each other, and only while a round is on.</summary>
    public bool CanHit(byte attacker, byte target) =>
        State.Phase == MatchPhase.Fighting && IsFighter(attacker) && IsFighter(target) && attacker != target;

    public void AddPlayer(byte id)
    {
        if (!_queue.Contains(id)) _queue.Add(id);
        State.Wins.TryAdd(id, 0);
    }

    public void RemovePlayer(byte id, double now, MatchActions a)
    {
        _queue.Remove(id);
        State.Wins.Remove(id);
        if (IsFighter(id) && State.Phase is MatchPhase.Intro or MatchPhase.Fighting or MatchPhase.RoundBreak)
        {
            byte other = id == State.Red ? State.Blue : State.Red;
            if (id == State.Red) State.Red = MatchState.None; else State.Blue = MatchState.None;
            Finish(other, $"{NameOf(other)} wins: opponent left", now, a);
        }
        else if (IsFighter(id))
        {
            if (id == State.Red) State.Red = MatchState.None; else State.Blue = MatchState.None;
        }
        a.Changed = true;
    }

    public void OnDamage(byte attacker, float damage)
    {
        if (State.Phase != MatchPhase.Fighting) return;
        if (attacker == State.Red) { _roundRed += damage; _totalRed += damage; }
        else if (attacker == State.Blue) { _roundBlue += damage; _totalBlue += damage; }
    }

    public void OnKnockout(byte attacker, byte target, double now, MatchActions a)
    {
        if (State.Phase != MatchPhase.Fighting || !IsFighter(attacker) || !IsFighter(target)) return;
        var t = TimeSpan.FromMilliseconds(Math.Max(0, now - _roundStarted));
        Finish(attacker, $"{NameOf(attacker)} wins by KO (R{State.Round} {(int)t.TotalMinutes}:{t.Seconds:00})", now, a);
    }

    public MatchActions Tick(double now)
    {
        var a = new MatchActions();
        switch (State.Phase)
        {
            case MatchPhase.Waiting:
                if (_queue.Count >= 2) StartFight(now, a);
                break;
            case MatchPhase.Intro:
                if (now >= _phaseEnds) StartRound(now, a);
                break;
            case MatchPhase.Fighting:
                if (now >= _phaseEnds) EndRound(now, a);
                break;
            case MatchPhase.RoundBreak:
                if (now >= _phaseEnds) { State.Round++; StartRound(now, a); a.Teleport.Add((State.Red, Corner.Red)); a.Teleport.Add((State.Blue, Corner.Blue)); }
                break;
            case MatchPhase.Result:
                if (now >= _phaseEnds)
                {
                    // The loser stays down through the result; everyone gets up for the next fight (or now, if there is none).
                    State.Phase = MatchPhase.Waiting; a.Changed = true;
                    if (_queue.Count >= 2) StartFight(now, a);
                    else foreach (var id in _queue) a.Heal.Add((id, FullHealth));
                }
                break;
        }
        State.MsLeft = State.Phase == MatchPhase.Waiting ? 0 : (uint)Math.Max(0, _phaseEnds - now);
        State.Queue = _queue.ToList();
        return a;
    }

    void StartFight(double now, MatchActions a)
    {
        State.Red = _queue[0]; State.Blue = _queue[1];
        State.Round = 1; State.Rounds = (byte)Math.Clamp(Rounds, 1, 9);
        State.RedRounds = State.BlueRounds = 0;
        _totalRed = _totalBlue = 0;
        State.Phase = MatchPhase.Intro; _phaseEnds = now + IntroMs;
        foreach (var id in _queue) a.Heal.Add((id, FullHealth));
        a.Teleport.Add((State.Red, Corner.Red)); a.Teleport.Add((State.Blue, Corner.Blue));
        foreach (var id in _queue.Skip(2)) a.Teleport.Add((id, Corner.Spectator));
        a.Changed = true;
    }

    void StartRound(double now, MatchActions a)
    {
        State.Phase = MatchPhase.Fighting;
        _roundStarted = now; _phaseEnds = now + RoundMs;
        _roundRed = _roundBlue = 0;
        a.Changed = true;
    }

    void EndRound(double now, MatchActions a)
    {
        // Judges: the round goes to whoever did more damage in it (equal = nobody).
        if (_roundRed > _roundBlue) State.RedRounds++;
        else if (_roundBlue > _roundRed) State.BlueRounds++;
        if (State.Round >= State.Rounds) { Decision(now, a); return; }
        State.Phase = MatchPhase.RoundBreak; _phaseEnds = now + BreakMs;
        a.Heal.Add((State.Red, -BreakRecovery)); a.Heal.Add((State.Blue, -BreakRecovery));   // negative = add, capped
        a.Changed = true;
    }

    void Decision(double now, MatchActions a)
    {
        byte winner = MatchState.None;
        if (State.RedRounds != State.BlueRounds) winner = State.RedRounds > State.BlueRounds ? State.Red : State.Blue;
        else if (Math.Abs(_totalRed - _totalBlue) >= 1f) winner = _totalRed > _totalBlue ? State.Red : State.Blue;
        int hi = Math.Max(State.RedRounds, State.BlueRounds), lo = Math.Min(State.RedRounds, State.BlueRounds);
        if (winner == MatchState.None) Finish(MatchState.None, $"Draw ({State.RedRounds}-{State.BlueRounds} on the cards)", now, a);
        else Finish(winner, $"{NameOf(winner)} wins on points ({hi}-{lo})", now, a);
    }

    void Finish(byte winner, string result, double now, MatchActions a)
    {
        byte red = State.Red, blue = State.Blue;
        State.Result = result;
        State.Phase = MatchPhase.Result; _phaseEnds = now + ResultMs;
        if (winner != MatchState.None)
        {
            State.Wins[winner] = State.Wins.GetValueOrDefault(winner) + 1;
            byte loser = winner == red ? blue : red;
            // Winner stays on (front of the queue); loser waits at the back.
            _queue.Remove(winner); _queue.Insert(0, winner);
            if (loser != MatchState.None && _queue.Remove(loser)) _queue.Add(loser);
        }
        else
        {
            // Draw: both go to the back so others get a turn (with two players it's simply a rematch).
            foreach (var id in new[] { red, blue }) if (id != MatchState.None && _queue.Remove(id)) _queue.Add(id);
        }
        a.Changed = true;
    }
}
