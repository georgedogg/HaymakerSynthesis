# Dumping Haymaker's live classes with UE4SS

UE4SS v4.0.0 (SHA-256 251ad0d1381a241750e036f5918cbf2b5d7ec58ebc608cb2dd09d459d0c81e45) is installed beside `Haymaker-Win64-Shipping.exe`.

1. Launch Haymaker from Steam (SteamVR is fine). Load into a fight (Sandbox) so the player pawn, hands and `BP_Enemy` exist.
2. Look for the UE4SS console window (or `Haymaker/Binaries/Win64/ue4ss/UE4SS.log`). If the game crashes on start, tell me and attach `ue4ss/UE4SS.log`.
3. With the game window focused, press:
   - `Ctrl+J` – dump all objects (`UE4SS_ObjectDump.txt`)
   - `Ctrl+H` – generate C++ headers (`CXXHeaderDump/`)
   - `Ctrl+K` – `.jmap` + `.usmap` dump (no numpad needed)
4. Quit the game. Outputs are in `Haymaker/Binaries/Win64/ue4ss/`. Copy them to `<repo>\dumps\` and tell me.

Uninstall: `powershell -File tools\uninstall_ue4ss.ps1`
