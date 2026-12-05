# kblock

Lock and unlock **every keyboard** on a Linux desktop with **Ctrl+K**. While
locked, no key press reaches the desktop or any application; the **mouse and
touchpad keep working**. Handy for wiping the keyboard, or when a child or pet
gets near the laptop.

Works on X11 and Wayland, because it uses the kernel's evdev input layer
instead of the display server.

**Windows:** see [windows/README.md](windows/README.md) for a C# port.

## Usage

```bash
kblock              # lock as soon as all keys are released (after the Enter you just typed)
kblock --unlocked   # start unlocked; press Ctrl+K to lock (used at login)
```

- **Ctrl+K** (left or right Ctrl) toggles locked ↔ unlocked.
- The switch happens only once **every key is released**, so no key is left
  "stuck" on the desktop.
- A desktop notification confirms each change.
- Only one copy runs at a time; a second launch exits with
  `kblock is already running — press Ctrl+K to toggle.`

### Emergency unlock

Open **Unlock keyboard** from the app launcher with the mouse. It stops kblock
(`pkill -TERM -f .local/bin/kblock`), which releases every keyboard. Killing the
process in any other way also releases the keyboard, because the kernel drops the
grab when the process ends.

## Install

Requirements: Linux, Python 3, [`python-evdev`](https://python-evdev.readthedocs.io/),
and optionally `notify-send` (libnotify) for notifications.

```bash
sudo apt install python3-evdev libnotify-bin
sudo usermod -aG input "$USER"     # read /dev/input/event* without root; log out and back in
install -m 755 examples/python/kblock ~/.local/bin/kblock
```

Start it at login (unlocked) — `~/.config/autostart/kblock.desktop`:

```ini
[Desktop Entry]
Type=Application
Name=kblock
Comment=Keyboard lock; Ctrl+K toggles
Exec=/home/<user>/.local/bin/kblock --unlocked
Icon=input-keyboard
Terminal=false
X-GNOME-Autostart-enabled=true
```

Emergency unlock launcher — `~/.local/share/applications/kblock-unlock.desktop`:

```ini
[Desktop Entry]
Type=Application
Name=Unlock keyboard
Comment=Stop kblock and release the keyboard
Exec=pkill -TERM -f .local/bin/kblock
Icon=input-keyboard
Terminal=false
```

## How it works

- **Lock** = an exclusive grab (`EVIOCGRAB`) on every input device that has an
  `A` key. The kernel then sends those keyboards' events only to kblock, which
  still watches for Ctrl+K. **Unlock** = release the grab.
- Keyboards that appear later (USB replug, resume from suspend) are picked up
  within 2 seconds and given the current lock state.
- Held keys are read from the kernel (`EVIOCGKEY`). A key reported as held for
  3 s or longer counts as a lost release (some laptop keyboards drop them) and
  doesn't block a toggle.
- On exit (SIGTERM, Ctrl+C) every keyboard is released.

## Files

| Path | Purpose |
|---|---|
| `examples/python/kblock` | Reference implementation (Python 3 + python-evdev), in this repo |
| `~/.local/bin/kblock` | The installed program |
| `~/.cache/kblock.log` | Log, with timestamped lines (also printed to stdout) |
| `$XDG_RUNTIME_DIR/kblock.lock` | Lock file that keeps only one copy running |

## Reimplementing

[SPEC.md](SPEC.md) is a full specification that doesn't depend on any language:
requirements, the main loop step by step, exact log messages, acceptance tests,
and porting notes for Windows and macOS.
`examples/python/kblock` is the reference implementation it was written from.
