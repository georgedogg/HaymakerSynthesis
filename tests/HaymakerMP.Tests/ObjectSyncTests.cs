using System.Numerics;
using HaymakerMP.Core;

namespace HaymakerMP.Tests;

/// <summary>Sandbox items, map choice, kills/deaths: over real UDP loopback, host + clients in one process.</summary>
[Collection("udp")]
public class ObjectSyncTests
{
    static GameSession NewHost(out UdpTransport t, bool playersChooseMap = true)
    {
        t = new UdpTransport(0);
        return GameSession.Host(t, new ServerSettings { Name = "Obj Server", MaxPlayers = 4, PlayersChooseMap = playersChooseMap, Map = "LvSubway" }, "Host", null);
    }

    static GameSession NewClient(UdpTransport host, string name, double loss = 0) =>
        GameSession.Join(new UdpTransport(0) { SimulatedLossPercent = loss }, $"127.0.0.1:{host.LocalPort}", name, null, "Obj Server");

    static List<SessionEvent> Pump(IEnumerable<GameSession> sessions, int ms, Func<bool>? until = null)
    {
        var events = new List<SessionEvent>();
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            foreach (var s in sessions) { s.Update(); while (s.TryDequeue(out var e)) events.Add(e); }
            if (until != null && until()) break;
            Thread.Sleep(2);
        }
        return events;
    }

    static ObjState St(uint id, float x, ObjFlags f = ObjFlags.None) =>
        new() { Id = id, Position = new(x, 10, 100), Rotation = Quaternion.CreateFromYawPitchRoll(0.5f, 0.2f, 0.1f), Velocity = new(300, 0, -50), Flags = f };

    [Fact]
    public void TravelClearsPoseAndCombatHistoryUntilNewInput()
    {
        using var host = NewHost(out var ht);
        using var client = NewClient(ht, "Alice");
        var all = new[] { host, client };
        Pump(all, 3000, () => client.IsActive);
        Assert.True(client.IsActive);
        host.SetLocalPose(new PlayerPose());
        Pump(all, 1000, () => client.RemotePoses().Any());
        Assert.Single(client.RemotePoses());
        Assert.NotNull(host.Combat!.Players[0].History.Latest);
        host.ChangeMap("LvOctagon");
        Pump(all, 300);
        Assert.Equal("LvOctagon", client.Settings.Map);
        Assert.Empty(client.RemotePoses());
        Assert.Null(host.Combat.Players[0].History.Latest);
        host.SetLocalPose(new PlayerPose { RootPosition = new(250, 0, 0) });
        Pump(all, 1000, () => client.RemotePoses().Any());
        Assert.Equal(250f, Assert.Single(client.RemotePoses()).pose.RootPosition.X);
    }

    [Fact]
    public void OldGuestPacketsCannotRepopulateTheNextMap()
    {
        using var host = NewHost(out var ht);
        using var guest = NewClient(ht, "Guest");
        var all = new[] { host, guest };
        Pump(all, 3000, () => guest.IsActive);
        Assert.True(guest.IsActive);
        ht.SimulatedLatencyMs = 90;
        guest.SetLocalPose(new PlayerPose());
        host.ChangeMap("LvOctagon");
        Pump(all, 400);
        Assert.Equal("LvOctagon", guest.Settings.Map);
        Assert.Empty(host.RemotePoses());
        Assert.Null(host.Combat!.Players[guest.LocalId].History.Latest);
        using var late = NewClient(ht, "Late");
        var three = new[] { host, guest, late };
        Pump(three, 3000, () => late.IsActive);
        Assert.True(late.IsActive);
        late.SetLocalPose(new PlayerPose());
        Pump(three, 1000, () => host.RemotePoses().Any());
        Assert.Equal(late.LocalId, Assert.Single(host.RemotePoses()).player.Id);
    }

    [Fact]
    public void StateCodecRoundTrips()
    {
        var w = new WireWriter(); var s = St(7, 123.25f, ObjFlags.Held);
        s.Write(w);
        Assert.Equal(ObjState.Size, w.Length);
        var r = new WireReader(w.ToArray());
        var back = ObjState.Read(ref r);
        Assert.Equal(7u, back.Id);
        Assert.Equal(123.25f, back.Position.X);
        Assert.True(Math.Abs(Quaternion.Dot(s.Rotation, back.Rotation)) > 0.9999f);
        Assert.InRange(back.Velocity.X, 298f, 302f);
        Assert.Equal(ObjFlags.Held, back.Flags);
    }

    [Fact]
    public void LeavingPlayersSpawnedItemsAreRemovedForEveryone()
    {
        using var host = NewHost(out var ht);
        var a = NewClient(ht, "Alice");
        using var b = NewClient(ht, "Bob");
        var all = new[] { host, a, b };
        Pump(all, 3000, () => a.IsActive && b.IsActive && host.Players.Count == 3);
        uint id = ((uint)a.LocalId << 24) | 1;
        a.AnnounceObject(new NetObject { Id = id, Kind = ObjKind.Spawned, Ref = "/Game/External_Content/BP_SteelBat.BP_SteelBat_C", Last = St(id, 0) });
        Pump(all, 2000, () => b.Objects.ContainsKey(id) && host.Objects.ContainsKey(id));
        Assert.True(b.Objects.ContainsKey(id));

        a.Dispose();                                    // Alice quits
        var ev = Pump(new[] { host, b }, 3000, () => !b.Objects.ContainsKey(id) && !host.Objects.ContainsKey(id));
        Assert.False(host.Objects.ContainsKey(id));
        Assert.False(b.Objects.ContainsKey(id));
        Assert.Contains(ev, e => e.Kind == SessionEventKind.ObjectDestroyed && e.ObjId == id);
    }

    [Fact]
    public void TwoPlayersHoldingTheSameItemConvergeOnTheFirstHolder()
    {
        string levelRef = "LvSubway:BP_SteelPipee_C_7";
        uint lid = GameSession.LevelObjectId(levelRef);
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        using var b = NewClient(ht, "Bob");
        var all = new[] { host, a, b };
        Pump(all, 3000, () => a.IsActive && b.IsActive && host.Players.Count == 3);

        // Alice grabs the pipe; a moment later Bob grabs his copy of it too.
        a.AnnounceObject(new NetObject { Id = lid, Kind = ObjKind.Level, Ref = levelRef, Last = St(lid, 1, ObjFlags.Held) });
        Pump(all, 300, () => host.Objects.ContainsKey(lid));
        b.AnnounceObject(new NetObject { Id = lid, Kind = ObjKind.Level, Ref = levelRef, Last = St(lid, -1, ObjFlags.Held) });
        host.DrainObjectStates();
        for (int i = 1; i <= 8; i++)
        {
            a.PublishObjectState(St(lid, i * 10, ObjFlags.Held));
            b.PublishObjectState(St(lid, -i * 10, ObjFlags.Held));
            Pump(all, 50);
        }
        // Everyone sees Alice holding it; Bob's competing states are dropped.
        Assert.Equal(a.LocalId, host.Objects[lid].Authority);
        Assert.DoesNotContain(host.DrainObjectStates(), g => g.authority == b.LocalId);
        Assert.DoesNotContain(a.DrainObjectStates(), g => g.authority == b.LocalId);

        Assert.Equal(a.LocalId, b.Objects[lid].Authority);
        Assert.Contains(b.DrainObjectStates(), g => g.authority == a.LocalId && g.state.Flags == ObjFlags.Held);
        host.PublishObjectState(St(lid, -42, ObjFlags.Held));
        Assert.Contains(host.DrainObjectStates(), g => g.authority == a.LocalId);
        // Even a pause longer than the old 400 ms lease must not allow theft.
        Pump(all, 480);
        b.PublishObjectState(St(lid, -11, ObjFlags.Held));
        Pump(all, 100);
        Assert.Equal(a.LocalId, b.Objects[lid].Authority);
        Assert.Equal(a.LocalId, host.Objects[lid].Authority);

        // Alice lets go: Bob's hold now wins.
        a.PublishObjectState(St(lid, 90, ObjFlags.AtRest));
        Pump(all, 150);
        for (int i = 0; i < 4; i++) { b.PublishObjectState(St(lid, -100 - i, ObjFlags.Held)); Pump(all, 50); }
        Assert.Equal(b.LocalId, host.Objects[lid].Authority);
        Assert.Contains(a.DrainObjectStates(), g => g.authority == b.LocalId);
    }

    [Fact]
    public void SpawnedItemAppearsMovesAndIsDestroyedForEveryone()
    {
        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        using var b = NewClient(ht, "Bob");
        var all = new[] { host, a, b };
        Pump(all, 3000, () => a.IsActive && b.IsActive && host.Players.Count == 3);

        // Alice spawns a bat: Bob and the host get the announce with its class path.
        uint id = ((uint)a.LocalId << 24) | 1;
        a.AnnounceObject(new NetObject { Id = id, Kind = ObjKind.Spawned, Ref = "/Game/External_Content/BP_SteelBat.BP_SteelBat_C", Last = St(id, 0) });
        var ev = Pump(all, 2000, () => b.Objects.ContainsKey(id) && host.Objects.ContainsKey(id));
        Assert.True(b.Objects.ContainsKey(id));
        Assert.Contains(ev, e => e.Kind == SessionEventKind.ObjectAnnounced && e.Obj!.Id == id && e.Obj.Ref.EndsWith("BP_SteelBat_C"));

        // Alice swings it: Bob receives the newest state with Alice as the controller.
        List<(ObjState state, byte authority)> got = new();
        for (int i = 1; i <= 10; i++)
        {
            a.PublishObjectState(St(id, i * 10, ObjFlags.Held));
            Pump(all, 60);
            got.AddRange(b.DrainObjectStates());
        }
        Assert.NotEmpty(got);
        Assert.All(got, g => Assert.Equal(a.LocalId, g.authority));
        Assert.InRange(got[^1].state.Position.X, 80f, 100f);
        Assert.True(got.Select(g => g.state.Position.X).SequenceEqual(got.Select(g => g.state.Position.X).OrderBy(x => x)));

        // Bob can't steal it while Alice holds it.
        b.PublishObjectState(St(id, -500));
        Pump(all, 300);
        Assert.Equal(a.LocalId, host.Objects[id].Authority);
        Assert.DoesNotContain(a.DrainObjectStates(), g => g.state.Position.X < 0);

        // Alice lets go; after the hold window Bob picks it up and takes over.
        a.PublishObjectState(St(id, 200, ObjFlags.AtRest));
        Pump(all, 600);
        b.PublishObjectState(St(id, 210, ObjFlags.Held));
        Pump(all, 300);
        Assert.Equal(b.LocalId, host.Objects[id].Authority);
        Assert.Contains(a.DrainObjectStates(), g => g.authority == b.LocalId && g.state.Position.X == 210);

        // A late joiner gets the item where it is now.
        using var c = NewClient(ht, "Cara");
        var all4 = new[] { host, a, b, c };
        Pump(all4, 3000, () => c.IsActive && c.Objects.ContainsKey(id));
        Assert.True(c.Objects.ContainsKey(id));
        Assert.Equal(210f, c.Objects[id].Last.Position.X);

        // Only the creator (or host) can delete it; Alice clears her items.
        c.DestroyObject(id);   // Cara is not the creator: host ignores it
        Pump(all4, 300);
        Assert.True(host.Objects.ContainsKey(id));
        a.DestroyObject(id);
        Pump(all4, 100);
        Assert.True(host.Objects.ContainsKey(id), "even the creator cannot delete a held weapon");
        b.PublishObjectState(St(id, 210, ObjFlags.AtRest));
        Pump(all4, 1000, () => a.Objects[id].Last.Flags == ObjFlags.AtRest);
        a.DestroyObject(id);
        ev = Pump(all4, 1500, () => !b.Objects.ContainsKey(id) && !c.Objects.ContainsKey(id));
        Assert.False(host.Objects.ContainsKey(id));
        Assert.False(b.Objects.ContainsKey(id));
        Assert.Contains(ev, e => e.Kind == SessionEventKind.ObjectDestroyed && e.ObjId == id);
    }

    [Fact]
    public void MapItemsShareOneIdAndBadIdsAreRefused()
    {
        string levelRef = "LvSubway:BP_SteelPipee_C_3";
        uint lid = GameSession.LevelObjectId(levelRef);
        Assert.Equal(lid, GameSession.LevelObjectId(levelRef));
        Assert.Equal(0xFFu, lid >> 24);

        using var host = NewHost(out var ht);
        using var a = NewClient(ht, "Alice");
        using var b = NewClient(ht, "Bob");
        var all = new[] { host, a, b };
        Pump(all, 3000, () => a.IsActive && b.IsActive && host.Players.Count == 3);

        // Both grab the same pipe from the map: one record, latest mover controls it.
        a.AnnounceObject(new NetObject { Id = lid, Kind = ObjKind.Level, Ref = levelRef, Last = St(lid, 1) });
        Pump(all, 400);
        b.AnnounceObject(new NetObject { Id = lid, Kind = ObjKind.Level, Ref = levelRef, Last = St(lid, 2) });
        Pump(all, 400);
        Assert.Single(host.Objects);
        Assert.Equal(b.LocalId, host.Objects[lid].Authority);

        // Forged ids: claiming someone else's id range, or a level id that doesn't match its name.
        uint forged = ((uint)b.LocalId << 24) | 9;
        a.AnnounceObject(new NetObject { Id = forged, Kind = ObjKind.Spawned, Ref = "/Game/X.X_C", Last = St(forged, 0) });
        a.AnnounceObject(new NetObject { Id = lid ^ 1, Kind = ObjKind.Level, Ref = levelRef, Last = St(lid ^ 1, 0) });
        Pump(all, 500);
        Assert.False(host.Objects.ContainsKey(forged));
        Assert.False(host.Objects.ContainsKey(lid ^ 1));
    }

    [Fact]
    public void PlayersCanChooseTheMapAndItemsAreClearedOnChange()
    {
        using var host = NewHost(out var ht, playersChooseMap: true);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        Assert.True(a.Settings.PlayersChooseMap);
        uint id = ((uint)a.LocalId << 24) | 1;
        a.AnnounceObject(new NetObject { Id = id, Kind = ObjKind.Spawned, Ref = "/Game/A.A_C", Last = St(id, 0) });
        Pump(all, 500, () => host.Objects.ContainsKey(id));

        a.RequestMap("LvHotelLobby");
        var ev = Pump(all, 2000, () => a.Settings.Map == "LvHotelLobby");
        Assert.Equal("LvHotelLobby", host.Settings.Map);
        Assert.Equal("LvHotelLobby", a.Settings.Map);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.MapRequested && e.Text == "LvHotelLobby");
        Assert.Contains(ev, e => e.Kind == SessionEventKind.MapChange);
        Assert.Empty(host.Objects);
        Assert.Empty(a.Objects);
    }

    [Fact]
    public void HostCanLockTheMap()
    {
        using var host = NewHost(out var ht, playersChooseMap: false);
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);
        a.RequestMap("LvNightMarket");
        var ev = Pump(all, 800);
        Assert.Equal("LvSubway", host.Settings.Map);
        Assert.Contains(ev, e => e.Kind == SessionEventKind.MapRequested);   // host is told who asked
        Assert.DoesNotContain(ev, e => e.Kind == SessionEventKind.MapChange);
    }

    [Fact]
    public void KnockoutCountsKillAndDeathAndRespawnsWithFullHealth()
    {
        using var host = NewHost(out var ht);
        host.Combat!.Settings.RespawnSeconds = 1;
        using var a = NewClient(ht, "Alice");
        var all = new[] { host, a };
        Pump(all, 3000, () => a.IsActive);

        // Alice stands 60 cm in front of the host; the host lands head punches until she drops.
        var aliceRoot = new Vector3(60, 0, 0);
        int punches = 0;
        while (host.Players[a.LocalId].Posture != Posture.Dead && punches < 30)
        {
            punches++;
            for (int i = 0; i < 6; i++)
            {
                a.SetLocalPose(Pose(aliceRoot, aliceRoot + new Vector3(20, -25, 120), Vector3.Zero));
                host.SetLocalPose(Pose(Vector3.Zero, new Vector3(52, 0, 160), new Vector3(1200, 0, 0)));
                Pump(all, 30);
            }
            var targetTime = host.RemotePoses().FirstOrDefault(x => x.player.Id == a.LocalId).pose?.TimeMs ?? 0;
            host.SubmitHit(new HitClaim { TargetId = a.LocalId, Limb = Limb.RightHand, Zone = HitZone.Head,
                ImpactPoint = new(52, 0, 160), ImpactVelocity = new(1200, 0, 0), TargetTimeMs = targetTime });
            Pump(all, 260);   // past the per-limb cooldown
        }
        Assert.Equal(Posture.Dead, host.Players[a.LocalId].Posture);
        Pump(all, 800, () => a.Players[0].Kills == 1);
        Assert.Equal(1, host.Players[0].Kills);
        Assert.Equal(1, host.Players[a.LocalId].Deaths);
        Assert.Equal(1, a.Players[0].Kills);
        Assert.Equal(1, a.Players[a.LocalId].Deaths);

        // Respawn timer: back to standing with full health, and Alice is told.
        Pump(all, 2500, () => a.Players[a.LocalId].Posture == Posture.Standing);
        Assert.Equal(Posture.Standing, a.Players[a.LocalId].Posture);
        Assert.Equal(100f, a.Players[a.LocalId].Health);
        Assert.Equal(1, a.Players[a.LocalId].Deaths);
    }

    static PlayerPose Pose(Vector3 root, Vector3 rightHand, Vector3 rightVel) => new()
    {
        RootPosition = root,
        Head = new(root + new Vector3(0, 0, 170), Quaternion.Identity),
        LeftHand = new(root + new Vector3(20, 25, 120), Quaternion.Identity),
        RightHand = new(rightHand, Quaternion.Identity),
        RightHandVelocity = rightVel,
    };
}
