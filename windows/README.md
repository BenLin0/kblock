# kblock for Windows

A Windows port of kblock (C#, .NET 10). It follows [SPEC.md](../SPEC.md), using the
mapping in its §8 porting notes. **Ctrl+K** locks and unlocks every keyboard. The
mouse and touchpad keep working.

## Usage

```
kblock              lock as soon as every key is released
kblock --unlocked   start unlocked; Ctrl+K locks (used at login)
kblock --stop       stop the running copy, which unlocks the keyboard
```

Behaviour matches the spec: either Ctrl works, the switch waits until every key is
up, a key held for 3 s or longer is treated as a lost release, and only one copy runs.
A small overlay near the bottom of the screen confirms each change. The log is at
`%LOCALAPPDATA%\kblock\kblock.log`.

### Emergency unlock

- Click **Unlock keyboard** in the Start menu (mouse only). It runs `kblock --stop`.
- Or end `kblock.exe` in Task Manager. Windows removes the keyboard hook when the
  process ends, however it ends.
- **Ctrl+Alt+Del** always works. Windows never lets a hook block it.

## Install

Requires the .NET 10 Desktop Runtime. The .NET 10 SDK includes it.

```powershell
.\install.ps1              # build, install to %LOCALAPPDATA%\Programs\kblock, add shortcuts, start
.\install.ps1 -Uninstall
```

The installer adds three shortcuts: **kblock** in Startup (runs `--unlocked` at
login), and **kblock** and **Unlock keyboard** in the Start menu.

Build only: `dotnet publish -c Release -o publish` produces a single `kblock.exe` of
about 190 KB.

## How it differs from the Linux version

| Linux (spec) | Windows |
|---|---|
| `EVIOCGRAB` on each keyboard device | One low-level keyboard hook (`WH_KEYBOARD_LL`) that swallows keys while locked. It covers every keyboard, including ones plugged in later, so there's no device rescan and no `keyboard <path>` / `dropped` log lines. |
| `EVIOCGKEY` for held keys | `GetAsyncKeyState` plus keys the hook has seen go down. Keys the hook swallows never reach `GetAsyncKeyState`, so the hook has to track them. |
| `flock` on a lock file | A named mutex, `Local\kblock-single-instance` |
| `SIGTERM` / `pkill` | `kblock --stop` sets the named event `Local\kblock-stop`. Ctrl+C in the launching console and logoff also exit cleanly. |
| `notify-send` | A click-through overlay that never takes focus. It is shown even in Do Not Disturb mode. |
| Polls every 2 s | No polling while idle. A 100 ms check runs only while a toggle is waiting for keys to be released, so it costs nothing on battery. |

There is one extra safeguard. A key-up reaches Windows only if its key-down did, so
a key held across a toggle can never get stuck.

### Limitations

- Ctrl+Alt+Del and Win+L can't be blocked. That is by design in Windows.
- Windows doesn't call a low-level hook from a normal process while an
  **administrator** window has focus (for example, an elevated Task Manager or
  terminal). Keys typed into such a window are not blocked.

## Tests

```powershell
.\test.ps1
```

The script automates spec acceptance tests 1, 2, 4, 6, 9, 10, 11 and 12. It injects
synthetic F23, F24 and Ctrl+K key presses, and checks whether each key was swallowed.
The real keyboard is locked for a few seconds during the run. Tests 3, 5, 7, 8 and 13
(right Ctrl, fast repeats, USB plug-in, suspend/resume, notifications) still need a
person at the keyboard.
