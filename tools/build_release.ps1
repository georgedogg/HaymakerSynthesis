# Builds the HaymakerMP release: sidecar, payload.zip (UE4SS + config + mod), and HaymakerMP-Setup.exe.
# Usage: powershell -ExecutionPolicy Bypass -File tools\build_release.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$build = Join-Path $root 'build'
$stage = Join-Path $build 'payload'
$ue4ss = Join-Path $root 'downloads\ue4ss_4.0.0\x'     # extracted UE4SS v4.0.0 release (dwmapi.dll + ue4ss\)

if (-not (Test-Path (Join-Path $ue4ss 'ue4ss\UE4SS.dll'))) { throw "UE4SS v4.0.0 not found at $ue4ss" }
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null

Write-Host '== tests'
dotnet test (Join-Path $root 'tests\HaymakerMP.Tests') -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'tests failed' }

Write-Host '== sidecar'
dotnet publish (Join-Path $root 'src\HaymakerMP.Sidecar') -c Release -nologo -v q -o (Join-Path $build 'sidecar')
if ($LASTEXITCODE -ne 0) { throw 'sidecar publish failed' }

Write-Host '== payload'
Copy-Item -Recurse (Join-Path $ue4ss '*') $stage
Copy-Item (Join-Path $root 'ue4ss_config\UE4SS-settings.ini') (Join-Path $stage 'ue4ss\UE4SS-settings.ini') -Force
Copy-Item (Join-Path $root 'ue4ss_config\VTableLayout.ini') (Join-Path $stage 'ue4ss\VTableLayout.ini') -Force
$mod = Join-Path $stage 'ue4ss\Mods\HaymakerMP'
New-Item -ItemType Directory -Force (Join-Path $mod 'Scripts'), (Join-Path $mod 'sidecar') | Out-Null
Copy-Item (Join-Path $root 'mod\HaymakerMP\Scripts\*.lua') (Join-Path $mod 'Scripts')
Remove-Item (Join-Path $mod 'Scripts\diag.lua') -ErrorAction SilentlyContinue
Copy-Item (Join-Path $build 'sidecar\HaymakerMP.Sidecar.exe') (Join-Path $mod 'sidecar')
Copy-Item (Join-Path $root 'mod\HaymakerMP\config.json') $mod
Copy-Item (Join-Path $root 'docs\README.md') (Join-Path $mod 'README.md')
# Enable the mod in UE4SS's mods.txt (the installer merges this into an existing file instead).
$modsTxt = Join-Path $stage 'ue4ss\Mods\mods.txt'
$lines = Get-Content $modsTxt
$k = [Array]::FindIndex([string[]]$lines, [Predicate[string]]{ param($l) $l -match '^\s*Keybinds\s*:' })
$out = @(); for ($i = 0; $i -lt $lines.Count; $i++) { if ($i -eq $k - 1) { $out += 'HaymakerMP : 1' }; $out += $lines[$i] }
Set-Content -Encoding ascii $modsTxt $out

$zip = Join-Path $build 'payload.zip'
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal

Write-Host '== installer'
dotnet publish (Join-Path $root 'src\HaymakerMP.Installer') -c Release -nologo -v q -o (Join-Path $build 'release')
if ($LASTEXITCODE -ne 0) { throw 'installer publish failed' }
Get-ChildItem (Join-Path $build 'release') -Filter '*.pdb' | Remove-Item
$exe = Join-Path $build 'release\HaymakerMP-Setup.exe'
Write-Host ("Built {0} ({1:N1} MB)" -f $exe, ((Get-Item $exe).Length / 1MB))
(Get-FileHash $exe -Algorithm SHA256).Hash | Set-Content (Join-Path $build 'release\HaymakerMP-Setup.exe.sha256')
