# Haymaker VR – Technical Report (Phase 1)

Status legend: **[V]** verified from files/logs on this machine · **[I]** inferred, needs in-game confirmation · **[?]** unknown / blocked.

## 1. Engine and runtime
| Item | Finding |
|---|---|
| Engine | **Unreal Engine 4.27.2** (`++UE4+Release-4.27`, from `Saved/Logs`) **[V]** |
| Not Unity | No UnityPlayer/GameAssembly/Mono/IL2CPP. No managed assemblies **[V]** |
| Binary | `Haymaker/Binaries/Win64/Haymaker-Win64-Shipping.exe` (76 MB, x64, monolithic Shipping). `Haymaker.exe` in the root is the launcher stub (161 KB) **[V]** |
| Content | Single pak `Haymaker/Content/Paks/Haymaker-WindowsNoEditor.pak` (1.03 GB), **pak v11, encrypted index** (footer flag = 1), plus `.sig` file **[V]** |
| Physics | PhysX 3 (engine ships `PhysX3_x64.dll`, APEX, NvCloth). Chaos symbols also linked **[V]** |
| VR | **OpenXR** (UE `OpenXR` plugin; log: `API:OpenXR, "SteamVR/OpenXR : lighthouse"`). OculusVR/OVRPlugin and OpenVR 1.5.17 DLLs also shipped **[V]** |
| Online | `OnlineSubsystemSteam` + Steam SDK 1.64 loaded, AppId 2855020, `OnlineSubsystemNull` **not** present. `SteamSockets` and `IpNetDriver` strings are in the exe **[V]** |
| Net version | `LogNetVersion: Haymaker 1.0.0, EngineNetVer 17, GameNetVer 0`, ProjectVersion 0.1 **[V]** |
| Plugins mounted | ControlRig, FullBodyIK, Niagara, CharacterAI, MotoSynth, OmniConnectSDK, OculusPlatform, OnlineSubsystemSteam, PythonScriptPlugin (editor-only), Oodle, plus game plugins `HmkrMcp`, `HmkrSkinPaint`, `hw_break`, `InnerLoopLLC` **[V]** |

## 2. Game logic is Blueprint
Almost no game code is native. Every gameplay class seen in the logs is a Blueprint inside the encrypted pak **[V]**. Names observed (from 3 gameplay logs):

- **Base kit "VRGK"**: `/Game/VRGK/Blueprints/Player/PlayerCore/BP_VRBasePawn`, `BP_VRGamePawn`, `GamePawns/BP_VRPhysicsPawn`, `BP_VRPhysicsPawn_V2C`; `BP_VRGameModeBase`; `BPC_HandInteraction`, `BPC_VRInventoryItem`, `BP_VRInventorySlot_Box`, `BP_VRMenuPawn`.
- **Player body**: `BP_VRPhysicsPawn_V2C` (physics pawn, "arm health", `TeleportVRPawn`, movement sphere/capsule), hands `BP_PhysVRHand_V2C` / `_Left`, `BP_PlayerCradle`.
- **Enemies**: `BP_Enemy` (state machine: Idle/Attacking/Immobilized/Pathfinding; postures On feet/Pushed/Tumbling/On ground/Getting up/Unconscious/Dead), anim BP `ABP_Enemy_Fighter` (attacks: Punch, Kick).
- **Weapons**: `BP_BrassKnuckles`, `BP_Baton`, `BP_GravityKnife`, `BP_GerberMark2`, `BP_clawhammer`, `BP_SteelPipee`, `BP_SteelBat`, `BP_SledgeHammer`, `BP_Revolver`, `BP_pipebomb`, `BP_BeerBottle`.
- **Misc**: `BP_GameInstance` (level streaming, dead-body ring buffer, analytics), `BP_BuffStation`, `BP_BuffCrushable`, `BPW_ArmBuffFrame`, `BPC_WorldDynamicCollisionSound`, level `/Game/LvBase` (persistent) + streamed sublevels (e.g. `LvAlleyLinear`).

## 3. Mapping to the 15 requested systems
| # | System | What the logs prove | Verified class/function? |
|---|---|---|---|
| 1 | HMD tracking | UE OpenXR; HMD info logged by `BP_GameInstance`/`BP_VRMenuPawn` | Engine `UHeadMountedDisplayFunctionLibrary`/camera **[I]** |
| 2/3 | Hand tracking | `BP_PhysVRHand_V2C(_Left)` are *physics* hands driven toward controllers | Class names **[V]**, component layout **[?]** |
| 4 | Movement | `BP_VRPhysicsPawn_V2C.TeleportVRPawn`, movement root/sphere/capsule | **[V]** names; internals **[?]** |
| 5 | Body/avatar | Same physics pawn; player has per-arm health/durability | **[?]** |
| 6/7 | Punch hit + velocity damage | Enemy logs: `surfacedamage impulse N mapped to N`, `head velocity`, `wep vel / hand vel final calculated`, per-bone hits (`head`, `thigh_r`) | Logic lives in `BP_Enemy` **[V]**; reimplementation hooks **[?]** |
| 8 | Health | Enemy health + player *arm* health ("updating arm health") | **[V]** names |
| 9 | Knockback | `push: stun push velocity override`, `kick push`, `pelvis velocity threshold` | **[V]** |
| 10 | Stun/ragdoll | Postures/CP/CCP ("Man Constraints strength", "muscle tone", lerp strength) = constraint-motor strength driven active ragdoll | **[V]** |
| 11 | Grab | `BPC_HandInteraction` ("hand interaction max distance") | **[V]** name |
| 12 | Weapons | `BPC_VRInventoryItem` store/drop, per-weapon BPs | **[V]** |
| 13 | Enemy physics | `BP_Enemy` + `CharacterMesh0`, bone constraints, `ABP_Enemy_Fighter` | **[V]** |
| 14 | Object physics | `BP_SteelDrum*`, `BP_woodenBox*`, etc., `BPC_WorldDynamicCollisionSound` | **[V]** |
| 15 | Maps | `BP_GameInstance` streams sublevels (`LevelStreamingDynamic`, "loadmap calling delete level trash") on a persistent `/Game/LvBase` | **[V]** |

Not yet confirmed to exist in this build: Hotel / Night Market / Subway / Rooftop level names. Only `LvAlleyLinear` and `LvBase` appear in the available logs.

## 4. Why multiplayer is hard here (verified constraints)
1. **Enemies and player are single-player Blueprints, no replication.** No `ReplicatedUsing`/replicated properties were found in native code; Blueprint replication flags are unknown until the pak is read. UE's native netcode (`IpNetDriver`, `SteamSockets`) is compiled in, but nothing in the game is set up to use it **[V/I]**.
2. **A remote human must be a second physics pawn**, driven by network data, that the existing `BP_Enemy`-style damage code treats as a valid target. The damage code is in Blueprint (hit → velocity → surface damage), so reusing it means either hooking Blueprint functions or reproducing their math **[I]**.
3. **The player pawn is not a character**: it is a physics-driven body with arm health; enemy AI targets "the player" through `BP_GameInstance` ("Failed set specific target ... from Game Instance"), i.e. a single-player assumption **[V]**.
4. **Level streaming is custom** (`BP_GameInstance` manual stream/unload), not UE seamless travel **[V]**.

## 5. Mod-loading options (no established mod loader exists)
| Option | Fit |
|---|---|
| **UE4SS** (RE-UE4SS, UE 4.27 supported; proxy DLL, Lua + C++ mods, Blueprint hooks, UObject/property reflection, SDK/usmap dump) | Best fit. Loads via a proxy DLL (`dwmapi.dll` is imported by the exe **[V]**) placed beside the Shipping exe; removing the DLL uninstalls it. Reflection on live objects works even with an encrypted pak |
| Custom proxy DLL / injector + C++ | Possible, far more work; needs offsets for the shipping build |
| Replacing/adding pak files | Pak is encrypted and has a `.sig`; adding content paks needs the AES key and may be signature-checked **[?]** |
| MelonLoader/BepInEx | Not applicable (Unity-only) |

Safety: this is a single-player-with-Steam game; anti-cheat not found in the install (no EAC/BattlEye files) **[V]**. Mod must be installed as a proxy DLL + a `Mods/` folder and a backup/uninstall script, so original files stay untouched.

## 6. Networking plan (decided, not yet implemented)
- Transport: **Steam Networking Sockets** (P2P via Steam relay, handles NAT traversal) through `steam_api64.dll` already shipped (SDK 1.64). LAN/direct IP: Steam `ISteamNetworkingSockets` direct-IP listen as well.
- Discovery: **Steam lobbies** (`ISteamMatchmaking`) with lobby metadata for name/map/mode/version/password flag/player count; LAN via UDP broadcast.
- Model: listen server, host authoritative for health/damage/ragdoll state; clients send ~30 Hz compressed poses (unreliable) and discrete events (reliable).
- Because Steam App ID 2855020 is the game's, lobbies must be filtered by a mod-specific lobby key to avoid mixing with unrelated entries.

## 7. Blockers / what is NOT yet known
1. **Encrypted pak** — without the AES key (embedded in the exe, recoverable from the user's own installed copy) Blueprint graphs/properties/maps cannot be read offline. UE4SS can still enumerate live UObjects at runtime without the key.
2. **No in-game verification possible from this environment**: no headset, no second client; every gameplay claim above beyond log evidence is **unverified**.
3. Map names for Hotel/Night Market/Subway/Rooftop unconfirmed.

## 8. Immediate next steps
1. Obtain UE4SS (needs your approval to download) and dump live object/class/property info in-game (`BP_VRPhysicsPawn_V2C`, `BP_PhysVRHand_V2C`, `BP_Enemy`, `BP_GameInstance`) → fills every **[?]** above.
2. Build the external networking core (Steam Sockets + lobbies, pose codec, interpolation) as a standalone, unit-testable C++ library — doable and testable without the game.
3. Build the in-game bridge (UE4SS C++ mod) spawning a remote-player proxy pawn and feeding pose data.

---

## Update (2026-12-12): UE4SS working + reflection dump findings

Legend: [V] verified on this install, [I] inferred, [?] unknown.

### UE4SS on Haymaker
- [V] UE4SS v4.0.0 crashed at startup ("ran out of memory allocating ~2.8 TB"). Root cause: Haymaker's engine fork has
  the UE5-style FExec split, so its `FMallocBinned2` vtable is dtor, 4 bool Exec stubs, then `Malloc` at slot 5.
  UE4SS's default layout put `Free` on the game's `Malloc` slot.
- [V] Fix: `ue4ss/VTableLayout.ini` with an `[FMalloc]` section listing three `Exec_*` entries (UE4SS adds one
  implicit slot). With it UE4SS initializes fully, Lua mods load, and the game runs. The installer ships this file.
- [V] Settings in use: `DefaultFNameToStringMethod = Conv_NameToString`, `bUseUObjectArrayCache = false`.

### Reflection dump (dumps/, not shipped)
- [V] 19,976 objects and 602 Blueprint-generated classes; CXX headers, .usmap and .jmap (with Kismet bytecode).
- [V] Player: `BP_VRPhysicsPawn_V2C` -> `BP_VRPhysicsPawn` -> `BP_VRGamePawn` -> `BP_VRBasePawn` -> native
  `/Script/Haymaker.VRPawnBase` (ACharacter). It has `VRCameraComponent`, `HandLeft`/`HandRight` (`VRHandBase` actors),
  `MotionControllerComponentLeft/Right`, plus `GetHealth`/`SetHealth`/`SetCombatantAlive`/`TeleportVRPawn`.
  Blueprint functions: `Player takes damage(Damage, Instigator, Hit Bone, Hit Impulse, Cause)`, `Check for player death`,
  `Undo death`.
- [V] Hands: `BP_PhysVRHand_V2C` -> native `VRHandBase` (`GetSqueezeAmount`, `HasBoneGrip`, `IsHolding`,
  `KickDriveTarget`).
- [V] Enemy: `BP_Enemy` -> native `EnemyBase` -> `AdvancedCharacter`. It has `Take Damage ` (trailing space in the real name),
  `Stun`, `Get Knocked Down`, `External KO`, `OnDamageTaken`, `Do Damage to Player`, and arm IK variables in
  `ABP_Enemy`. Candidate for a future full-body avatar.
- [V] Menu pawn at startup: `BP_VRMenuPawn` (no physics hands). The persistent world is always `/Game/LvBase`, and maps
  stream in.
- [V] Map switching: `BP_GameInstance` `load map ` (`MapNames` enum, 22 values). The display names are stripped in
  shipping. The value-to-level table was decoded from the 22-way Select in the ubergraph bytecode (soft World paths in
  enum order):
  0 LvHome, 1 LvGymHolodeck, 2 LvTrainingDojo, 3 LvHome, 4 Lv_Passthrough, 5 Lv_Rooftop, 6 LvTKOElevator,
  7 LvAlleyLinear, 8 LvStartUp, 9 LvDeath, 10 LvTKOElevatorCovered, 11 LvBrickArena, 12 LvAlleyTutorial,
  13 LvStrippedBar, 14 LvHolodeck, 15 LvOctagon, 16 PunchClub, 17 Lv_PassthroughOctagon, 18 LvNightMarket,
  19 LvSubway, 20 LvHotelLobby, 21 LvHotelRoof.
  [V] 0 = LvHome was confirmed in-game. [I] The rest follow the bytecode order. Loading another map with the headset
  idle stalled the game's own transition, so play-test with an active HMD.
- [V] UI building blocks: `BP_WidgetHolder` (world-space `WidgetComponent`) and `BPW_HmkrButton` (`SetText`,
  `SetBackgroundColor`, `OnClicked`). Native `HmkrButtonBase:HandleButtonClicked` is hookable.

### Mod architecture as built
UE4SS Lua bridge (game thread, per-frame) <-> named pipes (one text frame per tick) <-> `HaymakerMP.Sidecar.exe`.
The sidecar runs networking on its own thread with UDP (LAN/direct) and Steam Networking Sockets P2P with SDR relay,
uses Steam lobbies for the internet browser, and does LAN broadcast discovery. The host's `CombatAuthority` validates
hit claims against rewound pose history.

---

## Update (2026-12-12): 0.2.0 — shared sandbox items, map choice, health/death

### Wire protocol 0.2.0 (incompatible with 0.1.0; the browser flags the mismatch)
- `ServerSettings.PlayersChooseMap`; `MapRequest(32)` client->host. The host switches if allowed, otherwise it only tells its player.
- `PlayerState` and `Welcome` now carry kills/deaths. The host counts a knock-out as kill+death in `CombatAuthority`.
- Objects: `ObjAnnounce(50)` reliable, `ObjState(51)` unreliable and batched (31 B each: f32 position, 4x i16 quaternion,
  i16 velocity in 2 cm/s steps, flags Held/AtRest), `ObjDestroy(52)` reliable.
  - Ids: spawned = `creatorId<<24 | salt<<16 | n`; map-placed = `0xFF<<24 | FNV-1a("World:ActorName") & 0xFFFFFF`.
    Every client computes the same map-item id with no coordination.
  - The host validates id ranges per sender. Limits: 64 items per player, 256 total. Only the creator can delete.
  - Control is last-touch. A held item can't be taken by someone not holding it for 400 ms.
  - The host keeps the latest state of every item for late joiners and clears the table on map change.
- Weapon strikes (`Limb.Weapon`): reach is 130 cm from the nearer hand. Claimed speed is allowed up to 2.5x hand speed (lever).
  Damage is scaled by weapon mass (clamped to 4).

### Game APIs used (verified in the dump; runtime-checked where noted)
- Items: native `/Script/Haymaker.SimpleWeaponBase` (all 22 sandbox weapons derive from it).
  Hand `"Grabbed Actor"` (VRHandBase BP) tells us what's held. `NotifyOnNewObject` catches runtime spawns.
  `bNetStartup`, the `"Spawn Mother"` property and the actor's world separate map/spawner items from sandbox spawns.
- Health/death: `"Player takes damage"`, `SetHealth`, `SetCombatantAlive`, `TeleportVRPawn`, and the
  PlayerCameraManager fade. The game's own death flow (`Deal with game player death` -> LvDeath) is deliberately
  avoided: local health is kept at 1 or above and the host's value drives knock-out/respawn.

### 0.2.0 in-game findings (2026-12-12)
- **Crash fixed:** `UTextRenderComponent::SetText` takes an **FString** in this build (CXXHeaderDump/Engine.hpp),
  not an FText. Passing `FText(...)` from Lua caused an EXCEPTION_ACCESS_VIOLATION inside the game about 30 s
  after hosting, when the wrist HUD first drew. The crash report stack showed only ntdll.
  A per-step breadcrumb file (`diag_trace.flag` -> `trace.txt`) found it at `hud:text`.
  TextRender now gets plain Lua strings. UMG `TextBlock:SetText` still takes FText.
- **Host map fix:** the host now follows `net.map` as well, so choosing a map in Host Settings loads it for the host.
  Confirmed: `load map LvHotelLobby (MapNames 20): ok`.
- **No-headset limit:** with no HMD the persistent world stays `/Game/LvBase` with 0 streaming levels, and
  `IsLevelLoading()` stays true. No player pawn is spawned. So everything that needs the pawn (local damage effects,
  wrist HUD, knock-out screen, respawn teleport, menu item spawn in front of the head) could not be seen here.
- **Verified in game (scripted client against the real game as host):**
  - join, host pose stream, and the client's item spawned in the host's game via `StaticFindObject(class)` + SpawnActor
  - 3 validated punches -> host knock-out (kill feed), respawn at full health, K/D scoreboard

## Update (2026-12-12): 0.3.0 — MMA mode and Steam friends

**MMA (Core/Mma.cs, host-authoritative).** `MmaMatch` runs on the host: a queue of players, red/blue fighters, phases
Waiting → Intro (6 s) → Fighting → RoundBreak (15 s, +25 HP) → Result (8 s). `CombatValidator.CanHit` only allows
hits between the two fighters during Fighting; automatic respawn is off and the match revives fighters at the next
fight. Rounds are judged on damage dealt; decision = rounds won, then total damage, else draw. Winner stays, loser to
the back. Match state goes out reliably on every change and unreliably once a second (`Msg.Match`); corner moves go out
as `Msg.Teleport`. Lua (`mma.lua`) draws a text banner in front of the camera and teleports the local player ±150 cm
along X from its map spawn point.

**Game AI fighters.** Verified in the dumps: `BPO_Settings_C.SetNumberOfEnemies/SetNumberOfFriends(int)` and the
values in `BP_PersistentSaveGame` ("Number of Enemies" 0x170, "Number of Friends" 0x174). With AI off the mod zeroes
them while in an MMA server, writes the originals to `ai_restore.txt`, and restores them on leaving or on the next start.
Observed in game: "AI fighters off (was 1 enemies, 0 friends)" and the restore after a forced kill. Whether the Octagon
then spawns nobody is unverified (needs the map to load, which needs a headset).

**Steam friends (Steam/SteamFriends.cs).** Uses ISteamFriends/ISteamMatchmaking flat API exports confirmed present
in the game's steam_api64 v164. Visibility maps to the lobby type: Public = 2, Friends only = 1, Private = 0
(the old code used 3 "invisible" for private, which still shows in lobby searches; fixed). Friends' servers are found
through `GetFriendGamePlayed` → lobby id → `RequestLobbyData` (callback 505). Invites use `InviteUserToLobby`; incoming
joins come from callbacks 333 (lobby invite / join from the friends list) and 337 (rich presence "+hmp_join steam:<id>").
Rich presence "connect" is only set for Public and Friends-only servers that aren't full. Friends-only admission on the
host: the peer must arrive over Steam P2P (identity from the connection-status callback) and be a Steam friend or a
member of the host's lobby (invited players join the lobby first). LAN/direct-IP peers are refused with a message.

**Verified:** 37/37 unit tests; in-game MMA run (KO, result, rematch, corner message); Steam visibility test with two
sidecars (public listed, friends-only/private not listed, direct-IP refused on friends-only, friends list read).
**Not verified:** anything that needs a second Steam account (friend joins, invites, Join game), and headset-only visuals.
