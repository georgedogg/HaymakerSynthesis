# HaymakerSynthesis — multiplayer PvP for Haymaker (PCVR)

[![Watching](https://img.shields.io/github/watchers/georgedogg/HaymakerSynthesis?style=flat&label=Watching&color=0969da)](https://github.com/georgedogg/HaymakerSynthesis/watchers)
[![Forks](https://img.shields.io/github/forks/georgedogg/HaymakerSynthesis?style=flat&label=Forks&color=8250df)](https://github.com/georgedogg/HaymakerSynthesis/forks)
[![Stars](https://img.shields.io/github/stars/georgedogg/HaymakerSynthesis?style=flat&label=Stars&color=bf8700)](https://github.com/georgedogg/HaymakerSynthesis/stargazers)

An unofficial mod that adds **player-hosted online multiplayer** to [Haymaker](https://store.steampowered.com/app/2855020/)
on Steam. One player hosts from inside the game; friends join from an in-VR server browser and fight each other with
their real fists and the game's weapons.

**[⬇ Download the installer (latest release)](https://github.com/georgedogg/HaymakerSynthesis/releases/latest)**

## Features

- **Host from inside VR** — no dedicated server. Up to 8 players.
- **Server visibility:** Public, Friends only (Steam friends), Private (invite / code / IP), or LAN only. Optional password.
- **Steam integration:** internet play through Steam with no port forwarding, a Friends tab that shows your friends'
  servers, Steam invites, and "Join game" from the Steam friends list.
- **In-VR server browser** with ping, players, map, mode, lock and version, plus Direct Connect (`IP:port` or `steam:<id>`).
- **Two game modes**
  - **Sandbox:** free-for-all on any map, with shared sandbox items (bats, pipes, knives, bottles, guns…) everyone sees.
  - **MMA:** 1-on-1 fights in rounds on the Octagon, with corners, judges' decisions, KOs, a queue of
    challengers (winner stays on) and spectators. The game's own AI fighters can be switched off.
- **Real PvP:** health, damage by speed, body zone and weapon, blocking, stuns, knock-outs and respawn, all checked by
  the host so hits can't be faked. Scoreboard with KOs, downs and fights won.
- **Map choice:** the host picks the map, and can let players change it for everyone.
- **Easy install and uninstall** — one exe that finds the game for you, backs up anything it replaces, and removes
  itself cleanly. No original game file is changed.

## Install

1. Close Haymaker.
2. Download **HaymakerMP-Setup.exe** from [Releases](https://github.com/georgedogg/HaymakerSynthesis/releases/latest)
   and run it. Accept the admin prompt (Steam's library is usually under Program Files).
3. It finds the game automatically; if not, click **Browse** and pick the folder that contains `Haymaker\Binaries`.
4. Click **Install**, then start Haymaker from Steam.

Everyone who plays together needs the **same version** of the mod. To remove it, run the setup again and click
**Uninstall**.

> Windows SmartScreen may warn about an unsigned exe: click **More info → Run anyway**.

## How to play

- **Open the menu:** raise both hands above your head for about a second (desktop: **Ctrl+M**). Poke buttons with
  either hand.
- **Host:** Create Server → pick name, max players, visibility, mode (Sandbox/MMA), map → **Start**.
- **Join:** Server Browser → tap a server → **Join**. Use the **Friends** filter to see servers your Steam friends
  are in. Or accept a Steam invite from a friend while Haymaker is running.
- **Invite:** while hosting, open the menu → **Invite Friends** → **Invite**.
- **Fight:** punch other players for real. At 0 health you're knocked out; in Sandbox you respawn after a few seconds,
  in MMA the fight ends and the next one starts with the winner and the next person in line.

Full player guide, settings and troubleshooting: [docs/README.md](docs/README.md).

## Status — what's tested and what isn't

This was developed without a second VR headset or a second PC, so it has **not yet been play-tested by two people
in VR**. What has been verified:

- 37 automated tests (protocol, hit validation, items, MMA rules, sessions over real UDP with packet loss).
- In the real game: a scripted second player joining, seeing the host, sharing an item, punching the host to a
  knock-out (Sandbox and MMA), the MMA result and rematch, and the respawn.
- Against real Steam: public servers listed worldwide; friends-only and private servers hidden; friends-only refusing
  non-friends; the friends list loading.

Not yet verified: joining as an actual Steam friend / invites (needs two Steam accounts), and everything you only see
with a headset on (your own hit effects, wrist HUD, knock-out screen, MMA banners and corner moves). Please report
what works and what doesn't in [Issues](https://github.com/georgedogg/HaymakerSynthesis/issues).

Known limitations: other players are drawn as simple shapes (not character models); kicks aren't detected; bots,
gunshots and explosions aren't networked; no host migration (the session ends if the host leaves).

## How it works

```
Haymaker (UE 4.27) ── UE4SS Lua mod (mod/HaymakerMP/Scripts) ── named pipe ── C# sidecar (src/)
                         reads VR pose, menu, HUD,                           UDP / LAN discovery /
                         applies damage via game BPs                         Steam P2P + lobbies
```

- **mod/HaymakerMP/Scripts** — Lua running in the game thread through [UE4SS](https://github.com/UE4SS-RE/RE-UE4SS):
  pose capture, avatars, strike detection, VR menu, MMA HUD, shared items.
- **src/HaymakerMP.Core** — protocol, sessions, host-authoritative combat validation (lag-compensated), MMA rules.
- **src/HaymakerMP.Steam** — Steam Networking Sockets, lobbies and friends, called through the game's own `steam_api64.dll`.
- **src/HaymakerMP.Sidecar** — the background process the game talks to. Networking never runs on the VR render thread.
- **src/HaymakerMP.Installer** — the setup exe.
- **tests/**, **tools/** — unit tests, pipe/in-game/Steam test harnesses, release build script.

Technical details and findings: [docs/TECHNICAL_REPORT.md](docs/TECHNICAL_REPORT.md).

## Building from source

Requirements: Windows x64, .NET 10 SDK, and the UE4SS v4.0.0 release extracted to `downloads/ue4ss_4.0.0/x/`.

```powershell
dotnet test tests/HaymakerMP.Tests
powershell -ExecutionPolicy Bypass -File tools/build_release.ps1   # tests, then builds build/release/HaymakerMP-Setup.exe
```

## License

HaymakerSynthesis is free software, licensed under the [GNU General Public License v3.0](LICENSE). You can use,
change and share it, but versions you distribute must also be GPL-3.0 with their source available.
Bundled third-party components keep their own licenses (see below).

## Credits

- [UE4SS](https://github.com/UE4SS-RE/RE-UE4SS) (MIT) — bundled mod loader. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- Haymaker belongs to its developers. This is an unofficial fan mod and contains no game files.
