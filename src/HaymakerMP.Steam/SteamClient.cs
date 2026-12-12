using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using static HaymakerMP.Steam.SteamNative;

namespace HaymakerMP.Steam;

/// <summary>
/// Owns the Steam API in the sidecar process: init (using the game's steam_api64.dll and the
/// SteamAppId inherited from the game), manual callback dispatch, and call-result routing.
/// All methods must be called from the sidecar's single network thread.
/// </summary>
public sealed unsafe class SteamClient : IDisposable
{
    public const uint HaymakerAppId = 2855020;

    public static SteamClient? Instance { get; private set; }
    public ulong SteamId { get; }
    public string PersonaName { get; }
    internal nint Matchmaking { get; }
    internal nint Sockets { get; }
    internal nint Utils { get; }
    internal nint Friends { get; }

    readonly int _pipe;
    readonly Dictionary<ulong, (int expectedCb, int size, Action<nint, bool> done)> _pending = new();
    internal event Action<int, nint>? Callback;   // (callback id, param pointer) for non-call-result callbacks

    static string? _dllDir;

    /// <summary>Point the P/Invoke loader at the game's Binaries/Win64 folder (where steam_api64.dll lives).</summary>
    public static void UseDllDirectory(string dir)
    {
        _dllDir = FindSteamApiDir(dir) ?? dir;
        NativeLibrary.SetDllImportResolver(typeof(SteamClient).Assembly, (name, asm, path) =>
            name == "steam_api64" && _dllDir != null && NativeLibrary.TryLoad(Path.Combine(_dllDir, "steam_api64.dll"), out var h) ? h : 0);
    }

    /// <summary>
    /// Haymaker ships steam_api64.dll under Engine/Binaries/ThirdParty/Steamworks/Steamv164/Win64 (also v151).
    /// Given any folder inside the install, walk up to the root and pick the newest SDK folder.
    /// </summary>
    public static string? FindSteamApiDir(string start)
    {
        for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "steam_api64.dll"))) return d.FullName;
            var sw = Path.Combine(d.FullName, "Engine", "Binaries", "ThirdParty", "Steamworks");
            if (!Directory.Exists(sw)) continue;
            return Directory.GetDirectories(sw, "Steamv*")
                .OrderByDescending(p => int.TryParse(Path.GetFileName(p)[6..], out var v) ? v : 0)
                .Select(p => Path.Combine(p, "Win64"))
                .FirstOrDefault(p => File.Exists(Path.Combine(p, "steam_api64.dll")));
        }
        return null;
    }

    /// <summary>Returns null (with the reason) if Steam isn't running or the app id isn't available.</summary>
    public static SteamClient? TryInit(out string error)
    {
        if (Instance != null) { error = ""; return Instance; }
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamAppId")))
            Environment.SetEnvironmentVariable("SteamAppId", HaymakerAppId.ToString());
        Environment.SetEnvironmentVariable("SteamGameId", Environment.GetEnvironmentVariable("SteamAppId"));
        try
        {
            byte* err = stackalloc byte[1024];
            int r = SteamAPI_InitFlat(err);
            if (r != 0) { error = $"SteamAPI_InitFlat failed ({r}): {Marshal.PtrToStringUTF8((nint)err)}"; return null; }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            error = "steam_api64.dll not usable: " + ex.Message; return null;
        }
        Instance = new SteamClient();
        error = "";
        return Instance;
    }

    SteamClient()
    {
        SteamAPI_ManualDispatch_Init();
        _pipe = SteamAPI_GetHSteamPipe();
        Matchmaking = SteamAPI_SteamMatchmaking_v009();
        Sockets = SteamAPI_SteamNetworkingSockets_SteamAPI_v012();
        Utils = SteamAPI_SteamNetworkingUtils_SteamAPI_v004();
        SteamId = SteamAPI_ISteamUser_GetSteamID(SteamAPI_SteamUser_v023());
        Friends = SteamAPI_SteamFriends_v018();
        PersonaName = FromU8(SteamAPI_ISteamFriends_GetPersonaName(Friends)) ?? "Player";
        SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(Utils);   // start SDR relay discovery early
    }

    internal void Await(ulong call, int expectedCallback, int resultSize, Action<nint, bool> done)
    {
        if (call == 0) { done(0, true); return; }
        _pending[call] = (expectedCallback, resultSize, done);
    }

    /// <summary>Pump Steam callbacks. Call every network tick.</summary>
    public void RunCallbacks()
    {
        SteamAPI_ManualDispatch_RunFrame(_pipe);
        CallbackMsg msg;
        while (SteamAPI_ManualDispatch_GetNextCallback(_pipe, &msg))
        {
            try
            {
                if (msg.Callback == CB_SteamAPICallCompleted)
                {
                    var done = *(SteamAPICallCompleted*)msg.Param;
                    if (_pending.Remove(done.Call, out var p))
                    {
                        var buf = Marshal.AllocHGlobal(Math.Max(p.size, (int)done.ParamSize));
                        try
                        {
                            bool ok = SteamAPI_ManualDispatch_GetAPICallResult(_pipe, done.Call, (void*)buf, (int)done.ParamSize, p.expectedCb, out bool failed);
                            p.done(buf, !ok || failed);
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                }
                else Callback?.Invoke(msg.Callback, (nint)msg.Param);
            }
            finally { SteamAPI_ManualDispatch_FreeLastCallback(_pipe); }
        }
    }

    public string LocalPingLocation()
    {
        PingLocation loc; byte* buf = stackalloc byte[1024];
        if (SteamAPI_ISteamNetworkingUtils_GetLocalPingLocation(Utils, &loc) < 0) return "";
        SteamAPI_ISteamNetworkingUtils_ConvertPingLocationToString(Utils, &loc, buf, 1024);
        return Marshal.PtrToStringUTF8((nint)buf) ?? "";
    }

    public int EstimatePing(string remoteLocation)
    {
        if (string.IsNullOrEmpty(remoteLocation)) return -1;
        PingLocation loc;
        fixed (byte* s = U8(remoteLocation))
            if (!SteamAPI_ISteamNetworkingUtils_ParsePingLocationString(Utils, s, &loc)) return -1;
        return SteamAPI_ISteamNetworkingUtils_EstimatePingTimeFromLocalHost(Utils, &loc);
    }

    public void Dispose()
    {
        if (Instance == this) { Instance = null; SteamAPI_Shutdown(); }
    }
}
