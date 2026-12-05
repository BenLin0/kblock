# Automated checks for the Windows kblock (SPEC.md §6, the parts that can be scripted).
# Injects synthetic keys with keybd_event, which go through low-level hooks like real keys.
# Only F23/F24 (unbound) are injected while unlocked; Ctrl+K is injected only while locked,
# so nothing reaches the focused window. The real keyboard is locked for a few seconds.
param([string]$Exe = "$PSScriptRoot\publish\kblock.exe")
$ErrorActionPreference = 'Stop'

Add-Type @'
using System; using System.Runtime.InteropServices;
public static class K {
  [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
  public static void Down(int vk) { keybd_event((byte)vk, 0, 0, UIntPtr.Zero); }
  public static void Up(int vk)   { keybd_event((byte)vk, 0, 2, UIntPtr.Zero); }
  public static bool IsDown(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
}
'@
$LCTRL = 0xA2; $K = 0x4B; $F23 = 0x86; $F24 = 0x87
$log = "$env:LOCALAPPDATA\kblock\kblock.log"
$script:fail = 0
function Check($name, [bool]$ok) {
  if ($ok) { Write-Host "PASS  $name" } else { Write-Host "FAIL  $name" -ForegroundColor Red; $script:fail++ }
}
function LogSince { if (Test-Path $log) { (Get-Content $log -Encoding utf8 | Select-Object -Skip $script:mark) -join "`n" } else { '' } }
function Mark { $script:mark = if (Test-Path $log) { @(Get-Content $log).Count } else { 0 } }
function Swallowed($vk) { [K]::Down($vk); Start-Sleep -Milliseconds 100; $d = [K]::IsDown($vk); [K]::Up($vk); Start-Sleep -Milliseconds 100; -not $d }
function WaitFor($pattern, $seconds) {
  $end = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $end) { if ((LogSince) -match $pattern) { return $true }; Start-Sleep -Milliseconds 100 }
  return $false
}

Get-Process kblock -ErrorAction SilentlyContinue | Stop-Process -Force
$p = $null
try {
  # 1. Start locked
  Mark
  $p = Start-Process $Exe -PassThru
  Check '1  starts and locks once keys are up' (WaitFor 'Keyboard locked' 3)
  Check '1  keys are swallowed while locked' (Swallowed $F24)

  # 6. Second instance refuses
  $err = "$env:TEMP\kblock-test-err.txt"
  $p2 = Start-Process $Exe -PassThru -Wait -RedirectStandardError $err
  Check '6  second copy exits with status 1' ($p2.ExitCode -eq 1)
  Check '6  second copy prints "already running"' ((Get-Content $err -Raw -Encoding utf8) -match 'already running')

  # 4. Holding Ctrl+K does not toggle until both keys are released
  Mark
  [K]::Down($LCTRL); [K]::Down($K); Start-Sleep -Milliseconds 1000
  Check '4  no toggle while Ctrl+K is held' (-not ((LogSince) -match 'unlocked'))
  [K]::Up($K); [K]::Up($LCTRL)
  Check '2  Ctrl+K (released) unlocks' (WaitFor 'Keyboard unlocked' 2)
  Check '2  keys pass through when unlocked' (-not (Swallowed $F24))
  Check '2  Ctrl/K not left stuck' (-not [K]::IsDown($LCTRL) -and -not [K]::IsDown($K))

  # 9. --stop (the "Unlock keyboard" shortcut)
  Mark
  $s = Start-Process $Exe -ArgumentList '--stop' -PassThru -Wait
  Check '9  --stop exits 0' ($s.ExitCode -eq 0)
  Check '9  process exits' ($p.WaitForExit(3000))
  Check '9  log ends with "stopped; keyboard unlocked"' (WaitFor 'stopped; keyboard unlocked' 2)

  # 11. A stuck key is ignored after STALE_SECONDS
  Mark
  $p = Start-Process $Exe -PassThru
  $null = WaitFor 'Keyboard locked' 3
  Mark
  [K]::Down($F23)                                  # never released until the end
  [K]::Down($LCTRL); [K]::Down($K); [K]::Up($K); [K]::Up($LCTRL)
  Start-Sleep -Milliseconds 1500
  Check '11 waits while a key is held' (-not ((LogSince) -match 'unlocked'))
  Check '11 toggles ~3 s later' (WaitFor 'Keyboard unlocked' 4)
  Check '11 logs "ignoring stuck keys"' ((LogSince) -match "ignoring stuck keys \['F23'\]")
  [K]::Up($F23)

  # 12. --unlocked starts unlocked
  Stop-Process -Id $p.Id -Force; $p.WaitForExit()
  Mark
  $p = Start-Process $Exe -ArgumentList '--unlocked' -PassThru
  $null = WaitFor 'keyboard hook installed' 3
  Start-Sleep -Milliseconds 500
  Check '12 --unlocked does not lock' (-not ((LogSince) -match 'Keyboard locked') -and -not (Swallowed $F24))

  # 10. Killed hard while locked: Windows removes the hook
  Stop-Process -Id $p.Id -Force; $p.WaitForExit()
  $p = Start-Process $Exe -PassThru
  $null = WaitFor 'Keyboard locked' 3
  Check '10 locked before kill' (Swallowed $F24)
  Stop-Process -Id $p.Id -Force; $p.WaitForExit()
  Start-Sleep -Milliseconds 300
  Check '10 keyboard works after a hard kill' (-not (Swallowed $F24))

  # --stop with nothing running
  $s = Start-Process $Exe -ArgumentList '--stop' -PassThru -Wait
  Check '   --stop with nothing running exits 1' ($s.ExitCode -eq 1)
}
finally {
  foreach ($vk in $LCTRL, $K, $F23, $F24) { [K]::Up($vk) }
  Get-Process kblock -ErrorAction SilentlyContinue | Stop-Process -Force
}
Write-Host ("`n{0} failure(s)" -f $script:fail)
exit $script:fail
