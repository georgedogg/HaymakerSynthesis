# Late-injects UE4SS.dll into a running Haymaker (use instead of the dwmapi.dll proxy).
# Usage: launch the game from Steam, then run this; it waits $DelaySeconds after the process starts.
param([int]$DelaySeconds = 40,
      [string]$Dll = 'C:\Program Files (x86)\Steam\steamapps\common\Haymaker\Haymaker\Binaries\Win64\ue4ss\UE4SS.dll')
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class Inj {
  [DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr OpenProcess(uint a, bool b, int pid);
  [DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr VirtualAllocEx(IntPtr h, IntPtr addr, uint sz, uint type, uint prot);
  [DllImport("kernel32.dll", SetLastError=true)] public static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, uint n, out UIntPtr w);
  [DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr CreateRemoteThread(IntPtr h, IntPtr a, uint s, IntPtr start, IntPtr p, uint f, out uint id);
  [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string n);
  [DllImport("kernel32.dll")] public static extern IntPtr GetProcAddress(IntPtr m, string n);
  [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
}
'@
Write-Host 'Waiting for Haymaker-Win64-Shipping...'
do { $p = Get-Process Haymaker-Win64-Shipping -ErrorAction SilentlyContinue; Start-Sleep 1 } until ($p)
Write-Host "Found PID $($p.Id); waiting $DelaySeconds s for the engine to finish loading..."
Start-Sleep $DelaySeconds
$p.Refresh(); if ($p.HasExited) { throw 'Game exited before injection.' }
$h = [Inj]::OpenProcess(0x1F0FFF, $false, $p.Id)
$bytes = [Text.Encoding]::Unicode.GetBytes($Dll + "`0")
$mem = [Inj]::VirtualAllocEx($h, [IntPtr]::Zero, [uint32]$bytes.Length, 0x3000, 0x04)
$w = [UIntPtr]::Zero; [void][Inj]::WriteProcessMemory($h, $mem, $bytes, [uint32]$bytes.Length, [ref]$w)
$ll = [Inj]::GetProcAddress([Inj]::GetModuleHandle('kernel32.dll'), 'LoadLibraryW')
$tid = 0; $t = [Inj]::CreateRemoteThread($h, [IntPtr]::Zero, 0, $ll, $mem, 0, [ref]$tid)
[void][Inj]::WaitForSingleObject($t, 15000)
Write-Host 'Injected UE4SS.dll'
