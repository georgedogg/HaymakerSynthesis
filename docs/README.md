# HaymakerMP 0.4.2: multiplayer PvP for Haymaker (PCVR)

HaymakerMP adds player-hosted multiplayer to Haymaker (Steam app 2855020). One player hosts a listen server from inside the game. Friends then join through the in-VR server browser: over LAN, over the internet through Steam (no port forwarding), or by direct IP.

## Install

1. Close Haymaker.
2. Run **HaymakerMP-Setup.exe** and accept the admin prompt. Steam's default library is under Program Files, so the installer needs admin rights to write there.
3. The installer finds the game through Steam's registry key, `libraryfolders.vdf` and the app manifest. If it can't, click **Browse** and pick the folder that contains `Haymaker\Binaries`.
4. Click **Install**, then start Haymaker from Steam as usual.

Silent install: `HaymakerMP-Setup.exe --install [gameFolder]`. To uninstall, run `--uninstall [gameFolder]` or use the **Uninstall** button.

### What gets installed

Everything goes into `Haymaker\Binaries\Win64\`. No original game file is modified:

| File | Purpose |
|---|---|
| `dwmapi.dll` | UE4SS proxy loader |
| `ue4ss\` | UE4SS v4.0.0 mod loader |
| `ue4ss\VTableLayout.ini` | Haymaker-specific allocator vtable fix. Without it UE4SS crashes this game at startup. |
| `ue4ss\UE4SS-settings.ini` | Tuned UE4SS settings |
| `ue4ss\Mods\HaymakerMP\` | Lua bridge (`Scripts\`), networking sidecar (`sidecar\HaymakerMP.Sidecar.exe`), `config.json` |

Any file the installer replaces is first copied to `Win64\HaymakerMP_backup\<date-time>\`. Uninstall removes exactly the files it added, puts the backups back, and keeps your `config.json` when you update.

## Playing

All players need **0.4.2**. Open the multiplayer menu and tap **Fighter** to cycle through Street fighter,
MMA, Tank top and Suit. Friends see the selection on your avatar. Your own first-person hands stay unchanged.
The mod remembers the choice in `fighter.txt` when the game directory is writable.

- **Open the multiplayer menu in VR:** raise both hands above your head for about a second. On desktop, use **Ctrl+M**.
- **Press buttons** by poking them with either hand. The game's own menu laser also works where the game provides one.
- **Create Server** has these settings:
  - name
  - max players (2–8)
  - password
  - visibility:
    - **Public**: listed on the internet (Steam) and LAN; anyone can join.
    - **Friends only**: shown only to your Steam friends (Server Browser > Friends, or "Join game" in Steam). Anyone else is refused, including LAN/direct-IP joins, unless you invited them.
    - **Private**: not listed anywhere. People join through your Steam invite, `steam:<your id>` or direct IP.
    - **LAN only**: no Steam at all; LAN listing and direct IP.
  - mode: **Sandbox** (free fight) or **MMA** (see below)
  - PvP on/off
  - friendly fire
  - respawn time
  - map: Hotel, Night Market, Subway, Rooftop, Hotel Roof or Octagon
- **Server Browser:**
  - Columns: name, host, players, ping, map, mode, password lock and version.
  - Version mismatches are shown in red with an explanation.
  - Filters: All / Friends / Internet / LAN, hide full, hide locked, and name search with the on-screen keyboard.
  - **Friends** lists servers your Steam friends are hosting or playing in (public and friends-only).
  - Tap a row, then **Join**. Password-protected servers prompt for the password.
- **Direct Connect:** `IP:port` (default port 27778) or `steam:<SteamID64>`.
- **The host controls the map.** Joining players are moved to the host's map automatically, and **Change Map** moves everyone.
- **If the host leaves, the session ends** for everyone, with a message. There's no host migration.

### Steam friends and invites
- **Invite Friends** (in the menu while in a server) lists your Steam friends, online first, and who is in Haymaker.
  The host can press **Invite** to send a Steam invite.
- A friend accepts the invite (or clicks **Join game** on you in their Steam friends list) and their game joins your
  server. Haymaker must already be running with the mod on their side.
- Your Steam status shows the server you're in, and friends can join from it when the server is Public or Friends only.

### MMA mode
Pick **Mode: MMA** when creating a server. The map defaults to Octagon, and the host sets rounds (1/3/5),
round length (1–5 min) and whether the game's own AI fighters spawn (default Off).
- Fights are **1 on 1**. The first two players fight; everyone else waits in line and watches. Spectators can't hit
  or be hit.
- Each fight starts with a 6 s intro ("ROUND 1 of 3 — A vs B — FIGHT IN 5") and both fighters are moved to opposite
  corners at full health.
- A **knock-out** ends the fight at once. Otherwise each round is scored on damage dealt. Between rounds there's a
  15 s break that restores 25 health. After the last round the winner is whoever won more rounds, then more total
  damage, otherwise a draw.
- The winner stays on and fights the next person in line; the loser goes to the back of the line. The knocked-out
  fighter stays down until the next fight starts.
- If a fighter leaves, the other wins. The **Scores** page shows fights won.
The host picks the starting map when creating the server. While in a server, open the menu and use **Change Map**:
the host can always switch, and other players can too when the host left **Players pick map** on (the default).
Everyone is moved to the new map together. Maps: Hotel Lobby, Night Market, Subway, Rooftop, Hotel Roof, Octagon,
Punch Club, Brick Arena, Bar, Alley, Elevator, Gym, Dojo, Home.

### Sandbox items
Spawn weapons and props with **the game's own sandbox spawn menu**, as usual. In a server they're shared: everyone
sees the same item, and whoever picks it up controls it, so others see it in your hand, swung and thrown. Items lying
in the map are shared the same way once picked up. Items are cleared when the map changes.

### Health, damage and knock-outs
- Everyone starts with 100 health. Your health and score float above your left wrist; other players have a name
  plate and a health bar over their head that turns from green to red.
- You hit other players with your real fists and held weapons at real speed (minimum 2 m/s). Damage scales with
  speed, body zone (head > torso > limbs) and weapon weight; a hand guarding your face blocks most of a hit.
- The **host is authoritative**: your game sends a hit *claim*; the host rewinds both players' recorded poses to
  the moment of impact and checks the fist/weapon was really there at that speed, the target was there, guard,
  cooldown and replay protection, then broadcasts one damage event. Duplicate or forged hits are dropped.
- Damage goes through Haymaker's own *Player takes damage*, so you get the game's hit flash, sounds and
  low-health effects. Hard hits stun briefly.
- At 0 health you're **knocked out**: your view fades to red with "KNOCKED OUT by …" and a countdown, other players see
  your body collapse as a ragdoll, and the game's bots stop targeting you. After the host's respawn time you get
  back up at full health where you entered the map. Knock-outs are announced and counted on the **Scores** page.

## Configuration: `ue4ss\Mods\HaymakerMP\config.json`

| Key | Default | Meaning |
|---|---|---|
| PlayerName | "" | Empty = your Steam name |
| Port | 27778 | UDP port for LAN/direct-IP hosting. LAN discovery uses UDP 27777. |
| EnableSteam / EnableLan | true | Turn transports off |
| PoseSendHz | 40 | Pose updates per second. About 2.6 KB/s per player. |
| InterpDelayMs | 90 | Remote-player smoothing delay (30–300). Raise it on bad connections. |
| DefaultMaxPlayers | 4 | Used when the menu doesn't specify a value |

## Troubleshooting

- **Game won't start after installing:** run the setup and click **Uninstall**, then check that Haymaker starts. Logs are in `Win64\ue4ss\UE4SS.log` and `Win64\ue4ss\Mods\HaymakerMP\sidecar.log`. A game update that changes the engine build can invalidate `VTableLayout.ini`.
- **Menu shows "Starting network…" forever:** check that `sidecar\HaymakerMP.Sidecar.exe` exists and that antivirus didn't quarantine it. `sidecar.log` gives the reason.
- **Internet servers don't appear:** Steam must be running and signed in, and you must start the game from Steam. The sidecar log line `Steam ready as …` confirms it.
- **LAN servers don't appear:** allow `HaymakerMP.Sidecar.exe` through Windows Firewall on private networks (UDP 27777/27778), or use Direct Connect.
- **Version mismatch:** host and players need the same HaymakerMP version. The browser shows both versions.
- **Can't load a map:** map switching uses the game's own `load map` transition, and needs the headset to be active.

## Requirements and dependencies

- Haymaker (Steam, PCVR), current version built on UE 4.27.2
- Windows 10/11 x64. The sidecar and installer are self-contained .NET 10, so no runtime install is needed.
- Steam client running, for internet play
- Bundled: UE4SS v4.0.0 (MIT, github.com/UE4SS-RE/RE-UE4SS)

## Status and known limitations (honest)

**Tested here:**

- Core protocol unit tests (20): codec precision, interpolation under loss, combat validation, and sessions over real UDP with 25% loss and 40 ms latency.
- Two sidecar processes through the real pipe protocol: LAN discovery, password reject, join, smooth pose streaming, one validated punch, leave.
- Real Steam: lobby publish and worldwide listing.
- Inside the real game, with UE4SS loaded:
  - sidecar launch and pipe
  - hosting
  - VR menu widgets spawning
  - an external player joining and their avatar being created and driven, with zero script errors

**Installer tested:** detect, fresh install into the real game folder, update (keeps config.json), and uninstall (restores replaced files, leaves other UE4SS mods in mods.txt) on a scratch copy.

**0.2.0 (maps, shared items, health/death) — tested here:**

- 29 unit tests over real UDP:
  - shared item announce/move/relay, held-item protection, late-joiner snapshot, creator-only delete
  - map-item ids, choosing and locking maps
  - weapon hits, kills/deaths, knock-out and respawn at full health
- In the real game, with no headset connected, a scripted second player joined a host on Hotel Lobby and:
  - received the host's pose
  - had its steel pipe spawned in the host's game ("shared item … BP_SteelPipee_C")
  - landed 3 validated punches
  - knocked the host out (shown in the host's kill feed)
  - saw the host respawn at full health and the scoreboard count the kill and death
  - zero script errors and no crash; a crash in the name-plate/HUD text code was found and fixed in this run

**0.2.0 — not tested (needs a headset on):**

- Without a headset the game stays on its loading level and never finishes streaming a map or spawning your player body. So these have not been seen working:
  - the host-side map change completing
  - an item you spawn from the menu appearing
  - the local hit effects and wrist HP readout
  - the red knock-out screen
  - the respawn teleport
- They use game functions confirmed to exist in the game's files, but they have only run on the network side.

**0.3.0 (MMA mode, Steam friends, visibility) — tested here:**

- 37 unit tests, including the MMA rules (corners, KO, judges' decision, draw, leaving fighter, breaks), match state
  on the wire, spectators being refused hits over real UDP, and friends-only admission.
- In the real game (no headset), hosting an MMA server on Octagon, a scripted second player:
  - got round 1 with the host as red and itself as blue
  - knocked the host out in round 1 ("wins by KO (R1 0:03)"), with the host staying down during the result
  - saw the rematch start and the host get up at full health, and was told to go to its corner
- The game's AI fighter count was switched to 0 for the session and the player's own value was restored on the next
  start after the game was killed mid-session.
- Against real Steam with two sidecars on one account: a Public server appears in the worldwide list; Friends only and
  Private servers don't; a direct-IP join to a friends-only server is refused with the explanation; the friends list
  loads.

**0.3.0 — not tested:**

- Joining a friends-only server as an actual friend, Steam invites, "Join game" from the friends list and the Friends
  tab of the browser. These need two Steam accounts on two PCs, which weren't available.
- The MMA on-screen text, corner teleport and whether the Octagon really spawns no AI with the count at 0 — they need
  a headset (no player body without one). Corners are 1.5 m either side of where you entered the map, not marked
  positions in the cage.

**0.4.2** sends grab and release changes reliably, corrects contested grips, and checks fist movement
between frames. The default interpolation delay is now 60 ms and increases automatically on uneven connections.
Existing installs keep their configured delay when updated through Setup.

**0.4.1** improves movement on jittery connections and rejects outdated poses during hit checks.
Changing maps clears queued hits and old poses. Hosts can return to the starting map using the game menu.
All players need 0.4.1 to play together. Two local sidecars passed travel and rejoin tests.
A two-headset session remains unverified.

**0.4.0:** "Host Online" and "Online Servers" buttons in the game's own Home menu; the host just picks maps in the
game as normal and everyone follows; other players use the game's own character model; the host's enemies are shared
(same enemies, health, knockouts, bodies and attack previews for everyone; enemies can target any player); held,
dropped and thrown items and knocked-over map props are synced, and late joiners see the current state. Verified:
51 tests, and the mod loads and hosts in game with no errors. Not yet verified in a two-player session.

**0.3.1 (fixes after the first real two-headset session):** players were reset every 30 s and couldn't see each
other — the map check never matched how the game loads maps, so it kept reloading the map and hid remote players.
The map is now read from the game's own "Current Level", reloads are capped, and players stay visible. Also: head and
hand tracking read from the camera you actually see through, avatars no longer collide with you, a rebuilt VR menu
(bigger buttons, front-only presses, paging), and the custom Spawn Items page is gone — items from the game's own
sandbox spawn menu are shared. Verified: 37 tests, and the scripts load in game with no errors. Not yet verified in a
two-player session.

**Not yet tested:** a long two-headset match. No second headset or second PC was available during development. Feel, damage tuning and strike detection thresholds need play-testing, and they are easy to adjust in `combat.lua` and the host's `CombatConfig`.

**Limitations:**

- If an NPC mesh or its skeleton cannot be driven, a simpler avatar appears.
- Strikes are detected for hands and hand-held weapons only. Kicks and knees aren't detected yet.
- Steam P2P can't be tested against yourself; use two Steam accounts or PCs.
- There's no host migration.
- The host controls the shared NPCs. Guests see animated copies and send strike reports to the host.
- Gunshots and explosions are not networked. A shot only hits players through the hand/weapon strike check.
- Items placed by a map's own weapon spawner may appear twice: once locally, once shared.
- Steam invites and "Join game" only work while Haymaker is already running; they don't launch the game.
- MMA is one fight at a time (1 on 1). There's no team mode yet.

## Uninstall

Run **HaymakerMP-Setup.exe**, then click **Uninstall**. Or delete `dwmapi.dll` and the `ue4ss` folder from `Haymaker\Binaries\Win64`, which returns the game to stock.
