# Installs UE4SS next to the Haymaker Shipping exe. Reversible: run uninstall_ue4ss.ps1.
param([string]$Game = 'C:\Program Files (x86)\Steam\steamapps\common\Haymaker\Haymaker\Binaries\Win64',
      [string]$Src  = "$PSScriptRoot\..\downloads\ue4ss_4.0.0\x")
$ErrorActionPreference = 'Stop'
if (-not (Test-Path "$Game\Haymaker-Win64-Shipping.exe")) { throw "Shipping exe not found in $Game" }
if (Test-Path "$Game\dwmapi.dll") { throw "dwmapi.dll already exists in $Game; refusing to overwrite" }
if (Test-Path "$Game\ue4ss")      { throw "ue4ss folder already exists in $Game; refusing to overwrite" }
Copy-Item "$Src\dwmapi.dll" "$Game\dwmapi.dll"
Copy-Item "$Src\ue4ss" "$Game\ue4ss" -Recurse
# manifest so uninstall removes exactly what we added
@('dwmapi.dll','ue4ss') | Set-Content "$PSScriptRoot\installed_manifest.txt"
Write-Host "UE4SS installed to $Game"
