# Removes exactly what install_ue4ss.ps1 added.
param([string]$Game = 'C:\Program Files (x86)\Steam\steamapps\common\Haymaker\Haymaker\Binaries\Win64')
$ErrorActionPreference = 'Stop'
Remove-Item "$Game\dwmapi.dll" -Force -ErrorAction SilentlyContinue
Remove-Item "$Game\ue4ss" -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "UE4SS removed from $Game (original game files were never modified)."
