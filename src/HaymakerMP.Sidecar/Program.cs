using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using HaymakerMP.Sidecar;
using HaymakerMP.Steam;

// HaymakerMP sidecar: networking process started by the in-game Lua bridge.
// Usage: HaymakerMP.Sidecar.exe --pipe <name> --gamedir <Binaries\Win64> [--moddir <dir>]
// Exits when the game closes its pipe or the game process disappears.

string Arg(string name, string def = "")
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
}

string modDir = Arg("--moddir", AppContext.BaseDirectory);
Log.Init(Path.Combine(modDir, "sidecar.log"));
string pipeName = Arg("--pipe", "HaymakerMP");
string gameDir = Arg("--gamedir", "");
Log.Write($"HaymakerMP sidecar {HaymakerMP.Core.ModInfo.Version} starting; pipe={pipeName} gamedir={gameDir}");

if (args.Contains("--selftest"))
{
    // Used by the installer/troubleshooting: verifies Steam + sockets without the game.
    if (gameDir.Length > 0) SteamClient.UseDllDirectory(gameDir);
    using var svc = new MpService(SidecarConfig.Load(Path.Combine(modDir, "config.json")));
    Console.WriteLine($"steam={(svc.SteamAvailable ? "ok" : "unavailable")} name={svc.LocalName}");
    return 0;
}

if (gameDir.Length > 0) SteamClient.UseDllDirectory(gameDir);
if (args.Contains("--steamtest"))
{
    // Publishes a test lobby, then lists lobbies and checks it is visible. Exit code 0 = pass.
    var steam = SteamClient.TryInit(out var err);
    if (steam == null) { Console.WriteLine("FAIL steam: " + err); return 2; }
    using var dir = new SteamLobbyDirectory(steam) { IncludeOwn = true };
    var sw = Stopwatch.StartNew();
    dir.Publish(new HaymakerMP.Core.ServerInfo { Name = "HMP selftest " + Environment.ProcessId, HostName = steam.PersonaName, Players = 1, MaxPlayers = 4, Map = "LvHotelLobby", Mode = "test", Version = HaymakerMP.Core.ModInfo.Version });
    bool listed = false; double lastRefresh = 0;
    while (sw.ElapsedMilliseconds < 20000 && !listed)
    {
        steam.RunCallbacks(); dir.Poll(sw.ElapsedMilliseconds);
        if (dir.IsPublished && sw.ElapsedMilliseconds - lastRefresh > 3000) { lastRefresh = sw.ElapsedMilliseconds; dir.Refresh(); }
        listed = dir.Servers.Any(x => x.Name == "HMP selftest " + Environment.ProcessId);
        Thread.Sleep(20);
    }
    Console.WriteLine($"published={dir.IsPublished} listed={listed} total={dir.Servers.Count} err={dir.LastError} ping={dir.Servers.FirstOrDefault()?.PingMs} after {sw.ElapsedMilliseconds} ms");
    dir.Unpublish(); steam.RunCallbacks(); steam.Dispose();
    return listed ? 0 : 3;
}
var cfg = SidecarConfig.Load(Path.Combine(modDir, "config.json"));

using var service = new MpService(cfg);
var cts = new CancellationTokenSource();

// Windows 11 no longer lets the game's 1 ms timer resolution apply to other processes: without this, Sleep(2) below
// sleeps ~15.6 ms, which caps the network loop at ~64 Hz, quantizes pose sends (40 Hz became ~32 Hz) and adds up to
// 16 ms of latency to every packet in each direction.
try { WinTimer.timeBeginPeriod(1); } catch (Exception ex) { Log.Write("timeBeginPeriod failed: " + ex.Message); }

// Network thread: ticks transports, Steam callbacks and session at ~500 Hz (cheap when idle).
var net = new Thread(() =>
{
    while (!cts.IsCancellationRequested)
    {
        try { service.Tick(); } catch (Exception ex) { Log.Write("tick: " + ex); }
        Thread.Sleep(2);
    }
}) { IsBackground = true, Name = "net", Priority = ThreadPriority.AboveNormal };
net.Start();

// Watchdog: the game crashing without closing the pipe must not leave us running.
var game = Process.GetProcessesByName("Haymaker-Win64-Shipping").FirstOrDefault();
_ = Task.Run(async () =>
{
    while (!cts.IsCancellationRequested)
    {
        await Task.Delay(2000);
        if (game != null && game.HasExited) { Log.Write("game exited; shutting down"); cts.Cancel(); Environment.Exit(0); }
    }
});

try
{
    using var inPipe = new NamedPipeServerStream(pipeName + "_in", PipeDirection.In, 1, PipeTransmissionMode.Byte);
    using var outPipe = new NamedPipeServerStream(pipeName + "_out", PipeDirection.Out, 1, PipeTransmissionMode.Byte);
    var connectTimeout = Task.Delay(60_000);
    var c1 = inPipe.WaitForConnectionAsync(cts.Token);
    if (await Task.WhenAny(c1, connectTimeout) != c1) { Log.Write("game never connected; exiting"); return 1; }
    await outPipe.WaitForConnectionAsync(cts.Token);
    Log.Write("game connected");

    using var reader = new StreamReader(inPipe, new UTF8Encoding(false));
    using var writer = new StreamWriter(outPipe, new UTF8Encoding(false)) { AutoFlush = false, NewLine = "\n" };
    var frame = new List<string>(16);
    while (!cts.IsCancellationRequested)
    {
        var line = reader.ReadLine();
        if (line == null) break;                       // game closed the pipe
        if (line != ".") { frame.Add(line); continue; }
        var reply = service.HandleFrame(frame);
        frame.Clear();
        writer.Write(reply);
        writer.Write(".\n");
        writer.Flush();
    }
    Log.Write("pipe closed; shutting down");
}
catch (IOException ex) { Log.Write("pipe error: " + ex.Message); }
catch (OperationCanceledException) { }
finally { cts.Cancel(); }
return 0;

static class WinTimer
{
    [System.Runtime.InteropServices.DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint periodMs);
}

static class Log
{
    static StreamWriter? _w;
    static readonly object L = new();
    public static void Init(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 2_000_000) File.Delete(path);
            _w = new StreamWriter(path, append: true) { AutoFlush = true };
        }
        catch { }
    }
    public static void Write(string s) { lock (L) _w?.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {s}"); }
}
