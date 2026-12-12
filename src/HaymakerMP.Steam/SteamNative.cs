using System.Runtime.InteropServices;
using System.Text;

namespace HaymakerMP.Steam;

/// <summary>
/// Minimal P/Invoke over the Steamworks flat API exported by the game's own steam_api64.dll (SDK 1.64).
/// Only the functions this mod needs; layouts verified against Steamworks.NET (Pack 8 on Win64).
/// </summary>
internal static unsafe partial class SteamNative
{
    const string Dll = "steam_api64";

    // ---- init / dispatch ----
    [LibraryImport(Dll)] public static partial int SteamAPI_InitFlat(byte* errMsg1024);
    [LibraryImport(Dll)] public static partial void SteamAPI_Shutdown();
    [LibraryImport(Dll)] public static partial void SteamAPI_ManualDispatch_Init();
    [LibraryImport(Dll)] public static partial int SteamAPI_GetHSteamPipe();
    [LibraryImport(Dll)] public static partial void SteamAPI_ManualDispatch_RunFrame(int pipe);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ManualDispatch_GetNextCallback(int pipe, CallbackMsg* msg);
    [LibraryImport(Dll)] public static partial void SteamAPI_ManualDispatch_FreeLastCallback(int pipe);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool SteamAPI_ManualDispatch_GetAPICallResult(int pipe, ulong call, void* result, int cubResult, int expectedCallback, [MarshalAs(UnmanagedType.U1)] out bool failed);

    // ---- interface accessors ----
    [LibraryImport(Dll)] public static partial nint SteamAPI_SteamMatchmaking_v009();
    [LibraryImport(Dll)] public static partial nint SteamAPI_SteamNetworkingSockets_SteamAPI_v012();
    [LibraryImport(Dll)] public static partial nint SteamAPI_SteamNetworkingUtils_SteamAPI_v004();
    [LibraryImport(Dll)] public static partial nint SteamAPI_SteamUser_v023();
    [LibraryImport(Dll)] public static partial nint SteamAPI_SteamFriends_v018();

    // ---- user / friends ----
    [LibraryImport(Dll)] public static partial ulong SteamAPI_ISteamUser_GetSteamID(nint self);
    [LibraryImport(Dll)] public static partial nint SteamAPI_ISteamFriends_GetPersonaName(nint self);
    [LibraryImport(Dll)] public static partial int SteamAPI_ISteamFriends_GetFriendCount(nint self, int flags);
    [LibraryImport(Dll)] public static partial ulong SteamAPI_ISteamFriends_GetFriendByIndex(nint self, int index, int flags);
    [LibraryImport(Dll)] public static partial nint SteamAPI_ISteamFriends_GetFriendPersonaName(nint self, ulong friend);
    [LibraryImport(Dll)] public static partial int SteamAPI_ISteamFriends_GetFriendPersonaState(nint self, ulong friend);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamFriends_GetFriendGamePlayed(nint self, ulong friend, FriendGameInfo* info);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamFriends_HasFriend(nint self, ulong friend, int flags);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamFriends_SetRichPresence(nint self, byte* key, byte* value);
    [LibraryImport(Dll)] public static partial void SteamAPI_ISteamFriends_ClearRichPresence(nint self);
    [LibraryImport(Dll)] public static partial void SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog(nint self, ulong lobby);

    // ---- matchmaking ----
    [LibraryImport(Dll)] public static partial ulong SteamAPI_ISteamMatchmaking_CreateLobby(nint self, int lobbyType, int maxMembers);
    [LibraryImport(Dll)] public static partial ulong SteamAPI_ISteamMatchmaking_JoinLobby(nint self, ulong lobby);
    [LibraryImport(Dll)] public static partial void SteamAPI_ISteamMatchmaking_LeaveLobby(nint self, ulong lobby);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamMatchmaking_SetLobbyData(nint self, ulong lobby, byte* key, byte* value);
    [LibraryImport(Dll)] public static partial nint SteamAPI_ISteamMatchmaking_GetLobbyData(nint self, ulong lobby, byte* key);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamMatchmaking_SetLobbyJoinable(nint self, ulong lobby, [MarshalAs(UnmanagedType.U1)] bool joinable);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamMatchmaking_SetLobbyMemberLimit(nint self, ulong lobby, int max);
    [LibraryImport(Dll)] public static partial int SteamAPI_ISteamMatchmaking_GetNumLobbyMembers(nint self, ulong lobby);
    [LibraryImport(Dll)] public static partial ulong SteamAPI_ISteamMatchmaking_GetLobbyOwner(nint self, ulong lobby);
    [LibraryImport(Dll)] public static partial void SteamAPI_ISteamMatchmaking_AddRequestLobbyListStringFilter(nint self, byte* key, byte* value, int comparison);
    [LibraryImport(Dll)] public static partial void SteamAPI_ISteamMatchmaking_AddRequestLobbyListDistanceFilter(nint self, int filter);
    [LibraryImport(Dll)] public static partial void SteamAPI_ISteamMatchmaking_AddRequestLobbyListResultCountFilter(nint self, int max);
    [LibraryImport(Dll)] public static partial ulong SteamAPI_ISteamMatchmaking_RequestLobbyList(nint self);
    [LibraryImport(Dll)] public static partial ulong SteamAPI_ISteamMatchmaking_GetLobbyByIndex(nint self, int index);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamMatchmaking_InviteUserToLobby(nint self, ulong lobby, ulong invitee);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamMatchmaking_RequestLobbyData(nint self, ulong lobby);
    [LibraryImport(Dll)] public static partial ulong SteamAPI_ISteamMatchmaking_GetLobbyMemberByIndex(nint self, ulong lobby, int index);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamMatchmaking_SetLobbyType(nint self, ulong lobby, int type);

    // ---- networking sockets ----
    [LibraryImport(Dll)] public static partial uint SteamAPI_ISteamNetworkingSockets_CreateListenSocketP2P(nint self, int virtualPort, int nOptions, nint options);
    [LibraryImport(Dll)] public static partial uint SteamAPI_ISteamNetworkingSockets_ConnectP2P(nint self, SteamNetworkingIdentity* remote, int virtualPort, int nOptions, nint options);
    [LibraryImport(Dll)] public static partial int SteamAPI_ISteamNetworkingSockets_AcceptConnection(nint self, uint conn);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamNetworkingSockets_CloseConnection(nint self, uint conn, int reason, byte* debug, [MarshalAs(UnmanagedType.U1)] bool linger);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamNetworkingSockets_CloseListenSocket(nint self, uint sock);
    [LibraryImport(Dll)] public static partial int SteamAPI_ISteamNetworkingSockets_SendMessageToConnection(nint self, uint conn, void* data, uint cb, int flags, long* outMsgNum);
    [LibraryImport(Dll)] public static partial uint SteamAPI_ISteamNetworkingSockets_CreatePollGroup(nint self);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamNetworkingSockets_SetConnectionPollGroup(nint self, uint conn, uint pollGroup);
    [LibraryImport(Dll)] public static partial int SteamAPI_ISteamNetworkingSockets_ReceiveMessagesOnPollGroup(nint self, uint pollGroup, nint* outMessages, int max);
    [LibraryImport(Dll)] public static partial int SteamAPI_ISteamNetworkingSockets_GetConnectionRealTimeStatus(nint self, uint conn, ConnRealTimeStatus* status, int nLanes, void* lanes);
    [LibraryImport(Dll)] public static partial void SteamAPI_SteamNetworkingMessage_t_Release(nint msg);

    // ---- networking utils ----
    [LibraryImport(Dll)] public static partial void SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(nint self);
    [LibraryImport(Dll)] public static partial float SteamAPI_ISteamNetworkingUtils_GetLocalPingLocation(nint self, PingLocation* result);
    [LibraryImport(Dll)] public static partial void SteamAPI_ISteamNetworkingUtils_ConvertPingLocationToString(nint self, PingLocation* loc, byte* buf, int cb);
    [LibraryImport(Dll)] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SteamAPI_ISteamNetworkingUtils_ParsePingLocationString(nint self, byte* str, PingLocation* result);
    [LibraryImport(Dll)] public static partial int SteamAPI_ISteamNetworkingUtils_EstimatePingTimeFromLocalHost(nint self, PingLocation* remote);

    // ---- structs ----
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct CallbackMsg { public int User; public int Callback; public byte* Param; public int ParamSize; }

    [StructLayout(LayoutKind.Sequential, Size = 136)]
    public struct SteamNetworkingIdentity { public int Type; public int Size; public ulong SteamId64; }

    [StructLayout(LayoutKind.Sequential, Size = 512)]
    public struct PingLocation { public byte First; }

    [StructLayout(LayoutKind.Sequential, Size = 256)]
    public struct ConnRealTimeStatus { public int State; public int Ping; public float QualityLocal; public float QualityRemote; }

    // Callback ids
    public const int CB_SteamAPICallCompleted = 703, CB_LobbyEnter = 504, CB_LobbyDataUpdate = 505, CB_LobbyMatchList = 510, CB_LobbyCreated = 513,
                     CB_ConnStatusChanged = 1221, CB_GameLobbyJoinRequested = 333, CB_GameRichPresenceJoinRequested = 337;

    // EFriendFlags / EPersonaState / ELobbyType
    public const int FriendFlagImmediate = 0x04;
    public const int PersonaOffline = 0;
    public const int LobbyPrivate = 0, LobbyFriendsOnly = 1, LobbyPublic = 2, LobbyInvisible = 3;

    /// <summary>FriendGameInfo_t: CGameID@0 (app id in the low 24 bits), ip@8, gamePort@12, queryPort@14, lobby@16.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct FriendGameInfo { public ulong GameId; public uint GameIp; public ushort GamePort, QueryPort; public ulong Lobby; }
    [StructLayout(LayoutKind.Sequential, Pack = 8)] public struct GameLobbyJoinRequested { public ulong Lobby; public ulong Friend; }
    [StructLayout(LayoutKind.Sequential, Pack = 8)] public struct LobbyDataUpdate { public ulong Lobby; public ulong Member; public byte Success; }

    [StructLayout(LayoutKind.Sequential, Pack = 8)] public struct SteamAPICallCompleted { public ulong Call; public int Callback; public uint ParamSize; }
    [StructLayout(LayoutKind.Sequential, Pack = 8)] public struct LobbyCreated { public int Result; public ulong Lobby; }
    [StructLayout(LayoutKind.Sequential, Pack = 8)] public struct LobbyMatchList { public uint Count; }
    [StructLayout(LayoutKind.Sequential, Pack = 8)] public struct LobbyEnter { public ulong Lobby; public uint Perms; [MarshalAs(UnmanagedType.U1)] public bool Locked; public uint Response; }

    // Connection states
    public const int StateConnecting = 1, StateFindingRoute = 2, StateConnected = 3, StateClosedByPeer = 4, StateProblemLocally = 5;
    public const int SendUnreliableNoNagle = 1, SendReliableNoNagle = 9;

    /// <summary>NUL-terminated UTF-8 bytes for passing to char* parameters.</summary>
    public static byte[] U8(string s) { var b = Encoding.UTF8.GetBytes(s); Array.Resize(ref b, b.Length + 1); return b; }
    public static string? FromU8(nint p) => p == 0 ? null : Marshal.PtrToStringUTF8(p);
}
