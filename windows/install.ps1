# Install kblock for the current user (no admin needed).
#   .\install.ps1              build, copy to %LOCALAPPDATA%\Programs\kblock, add shortcuts
#   .\install.ps1 -Uninstall   remove everything (the log in %LOCALAPPDATA%\kblock is kept)
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'

$dest     = "$env:LOCALAPPDATA\Programs\kblock"
$exe      = "$dest\kblock.exe"
$startup  = [Environment]::GetFolderPath('Startup')
$programs = [Environment]::GetFolderPath('Programs')
$links = @{
  "$startup\kblock.lnk"           = @('--unlocked', 'Keyboard lock; Ctrl+K toggles')          # start at login, unlocked
  "$programs\kblock.lnk"          = @('',           'Lock the keyboard now; Ctrl+K toggles')
  "$programs\Unlock keyboard.lnk" = @('--stop',     'Stop kblock and release the keyboard')   # mouse-only escape
}

if (Get-Process kblock -ErrorAction SilentlyContinue) {
  if (Test-Path $exe) { & $exe --stop | Out-Null; Start-Sleep -Milliseconds 500 }
  Get-Process kblock -ErrorAction SilentlyContinue | Stop-Process -Force
}

if ($Uninstall) {
  $links.Keys | Where-Object { Test-Path $_ } | Remove-Item
  if (Test-Path $dest) { Remove-Item -Recurse -Force $dest }
  Write-Host 'kblock removed.'
  return
}

dotnet publish "$PSScriptRoot\kblock.csproj" -c Release -o "$PSScriptRoot\publish" --nologo -v quiet
if ($LASTEXITCODE) { throw 'build failed' }
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item "$PSScriptRoot\publish\kblock.exe" $exe -Force

$shell = New-Object -ComObject WScript.Shell
foreach ($path in $links.Keys) {
  $lnk = $shell.CreateShortcut($path)
  $lnk.TargetPath  = $exe
  $lnk.Arguments   = $links[$path][0]
  $lnk.Description = $links[$path][1]
  $lnk.IconLocation = "$env:SystemRoot\System32\main.cpl,0"   # keyboard icon (Main Control Panel applet)
  $lnk.Save()
}

Start-Process $exe -ArgumentList '--unlocked'
Write-Host "Installed to $exe and started (unlocked). Press Ctrl+K to lock or unlock."
Write-Host "Start menu: 'kblock' (lock now) and 'Unlock keyboard' (stop). Starts at login."
