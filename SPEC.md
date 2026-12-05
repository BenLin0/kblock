# kblock — Specification

A small background program that **locks and unlocks every keyboard** on a Linux
desktop with a single hotkey, **Ctrl+K**. While locked, no key press reaches the
desktop or any application; the mouse and touchpad keep working. The typical use
is cleaning the keyboard, or letting a child or pet near a laptop without it
typing.

This document describes the behaviour of the reference implementation
(`examples/python/kblock`, Python 3 + `python-evdev`) in enough detail to rebuild it
in any language (C, C#, Go, Rust, Python, …). Section numbers in the form
**[R-n]** are requirements; a conforming implementation must meet all of them.

---

## 1. Platform and prerequisites

| Item | Requirement |
|---|---|
| OS | Linux with the **evdev** input subsystem (`/dev/input/event*`). Works the same under X11 and Wayland because it sits below the display server. |
| Permissions | The running user must be able to open `/dev/input/event*` read-only — normally by being in the `input` group. No root is needed. |
| Kernel APIs used | `open()`, `read()` of `struct input_event`, `ioctl EVIOCGRAB` (exclusive grab), `ioctl EVIOCGKEY` (current key state bitmap), `ioctl EVIOCGBIT` (capabilities), `ioctl EVIOCGNAME` (device name), `poll`/`select`/`epoll`. |
| Optional | `notify-send` (libnotify) for desktop notifications. Its absence must not break the program. |

Any language that can call `ioctl` on a file descriptor can implement this
(C# via P/Invoke to libc, Go via `golang.org/x/sys/unix`, Rust via `nix`/`evdev`
crate, Python via `python-evdev`).

### How the lock works (one sentence)

Locking = taking an **exclusive grab** (`EVIOCGRAB`, argument 1) on every
keyboard device, so the kernel delivers that device's events only to kblock and
not to the desktop; unlocking = releasing the grab (`EVIOCGRAB`, argument 0).
kblock still receives the events of a grabbed device, which is how it sees
Ctrl+K while locked.

---

## 2. Command line

```
kblock [--unlocked]
```

| Invocation | Behaviour |
|---|---|
| `kblock` | Start, and **lock** as soon as every key is released (so the Enter key used to launch it is released to the terminal first). |
| `kblock --unlocked` | Start **unlocked** and wait for Ctrl+K. Used for login autostart. |

- **[R-1]** Any other arguments are ignored.
- **[R-2]** The program runs in the foreground until terminated; it does not daemonize itself.

---

## 3. Constants

| Name | Value | Meaning |
|---|---|---|
| `HOTKEY` | Ctrl + K | Either `KEY_LEFTCTRL` (29) or `KEY_RIGHTCTRL` (97), plus `KEY_K` (37). |
| `RESCAN_SECONDS` | 2 | Maximum wait in the event loop; also how often new keyboards are picked up. |
| `STALE_SECONDS` | 3 | A key reported "down" for at least this long is treated as a lost release and ignored. |
| `LOG` | `~/.cache/kblock.log` | Append-only log file. |
| `LOCK_FILE` | `$XDG_RUNTIME_DIR/kblock.lock`, or `/tmp/kblock.lock` if the variable is unset | Single-instance lock. |

---

## 4. Requirements

### 4.1 Single instance

- **[R-3]** At startup, open (create/truncate) `LOCK_FILE` for writing and take a
  **non-blocking exclusive `flock`** on it.
- **[R-4]** If the lock is already held, print to **stderr**
  `kblock is already running — press Ctrl+K to toggle.` and exit with status **1**.
- **[R-5]** Keep the file open (and locked) for the life of the process. Do not
  delete it on exit; the kernel releases `flock` when the process dies, so a
  crash never leaves a stale lock.

### 4.2 Keyboard discovery

- **[R-6]** A *keyboard* is any `/dev/input/event*` device whose `EV_KEY`
  capability bitmap includes `KEY_A` (30). This includes laptop keyboards, USB
  and Bluetooth keyboards, and some combo devices; it excludes mice, touchpads,
  power buttons and lid switches.
- **[R-7]** Devices that cannot be opened (permissions, race with removal) are
  silently skipped. Non-keyboards are closed immediately.
- **[R-8]** Each newly found keyboard is opened, registered with the poller,
  logged as `keyboard <path> (<device name>)`, and then **set to the current lock
  state** (grabbed if locked, not grabbed if unlocked).
- **[R-9]** Rescan for new keyboards after **every** loop iteration (so at
  least every `RESCAN_SECONDS`). This re-attaches keyboards that disappear and
  reappear after suspend/resume or replug, and locks them if kblock is locked.
- **[R-10]** Devices are keyed by path. A path already being tracked is not
  reopened.

### 4.3 Dropping devices

A device is **dropped** when any operation on it fails (read, key-state query,
grab, ungrab). Dropping means:

1. Log `dropped <path>: <reason>` — reasons are
   `read failed: <error>`, `read keys failed: <error>`,
   `grab failed: <error>`, `ungrab failed: <error>`.
2. Remove it from the tracked set and from the grabbed set.
3. Unregister it from the poller.
4. Close it, ignoring errors (closing also releases any grab).

- **[R-11]** A dropped device is rediscovered by the next rescan if it still
  exists, and its grab is retried then.
- **[R-12]** An `EAGAIN`/"would block" from a non-blocking read is **not** an
  error; it just means no more events.

### 4.4 Grab bookkeeping

- **[R-13]** Track which device paths are currently grabbed. `set_grab(dev, want)`
  does nothing if the device is already in the wanted state; otherwise it issues
  `EVIOCGRAB` with 1 or 0 and updates the set, or drops the device on failure.

### 4.5 State

| Variable | Initial value | Meaning |
|---|---|---|
| `locked` | `false` | Whether keyboards are currently grabbed. |
| `pending` | `true` unless `--unlocked` was given | A toggle has been requested and is waiting for all keys to be up. |
| `ctrl_down` | `false` | Whether a Ctrl key is held, as seen in the event stream. |
| `down_since` | empty map | key code → monotonic time it was first observed held. |

### 4.6 Main loop

Repeat forever:

1. **Wait for input.** Poll all tracked keyboards for readability with a
   timeout of `RESCAN_SECONDS`.

2. **Read events** from every readable device, draining all available events.
   For each `EV_KEY` event (ignore all other types):
   - If the code is a Ctrl key: `ctrl_down = (value != 0)` (press=1 or repeat=2
     → true, release=0 → false).
   - Else if the code is `KEY_K`, `value == 1` (initial press only, **not**
     auto-repeat) and `ctrl_down` is true: set `pending = true`.

   - **[R-14]** The hotkey must be detected from the **event stream**, not from
     a key-state snapshot, so a quick tap that is fully released before the
     snapshot is still caught.
   - **[R-15]** The hotkey is detected on all keyboards, whether locked or not.
     When unlocked, the Ctrl+K press is *not* swallowed; the focused application
     also sees it.
   - **[R-16]** Ctrl state is shared across keyboards (Ctrl on one keyboard + K
     on another counts).

3. **Snapshot held keys.** Query `EVIOCGKEY` on every tracked keyboard and take
   the union of keys reported down (`down`). Drop any device whose query fails.
   - **[R-17]** Held keys come from the **kernel**, not from counting
     press/release events. Event counting drifts; the kernel state is the truth.

4. **Resync Ctrl:** `ctrl_down = down contains LEFTCTRL or RIGHTCTRL`.

5. **Age the held keys.** With `now` = monotonic clock:
   `down_since = { k: down_since.get(k, now) for k in down }` — keys keep their
   first-seen time, new keys get `now`, released keys are forgotten.
   `live = { k in down_since : now − down_since[k] < STALE_SECONDS }`.
   - **[R-18]** Rationale: some laptop keyboards lose key-release events, so
     the kernel reports a key as held forever. Without this rule kblock would
     wait forever and never toggle.

6. **Toggle when safe.** If `pending` and `live` is empty:
   - If `down` is non-empty, log
     `ignoring stuck keys [<sorted key names>]` (e.g. `['KEY_BACKSLASH', 'KEY_Q']`).
   - `pending = false`; `locked = !locked`.
   - `set_grab(dev, locked)` for every tracked keyboard.
   - Notify (log **and** desktop notification):
     - locked → `Keyboard locked — Ctrl+K to unlock.`
     - unlocked → `Keyboard unlocked — Ctrl+K to lock.`

   - **[R-19]** **Never grab or ungrab while a real key is held.** If the
     desktop sees a press without its matching release (because the release
     went to the grab, or vice versa), it treats the key as stuck — auto-repeat
     runs, and libinput's *disable-while-typing* also disables the touchpad,
     leaving the user with no input at all. Waiting until all keys are up
     (including the Ctrl and K of the hotkey itself) prevents this.

7. **Rescan** for new keyboards (§4.2).

### 4.7 Shutdown

- **[R-20]** `SIGTERM` and `SIGINT` (Ctrl+C in a terminal) both cause a clean
  exit with status 0.
- **[R-21]** On any exit path (signal, exception), **ungrab every keyboard**,
  close the lock file, and log `stopped; keyboard unlocked`. The keyboard must
  never stay grabbed after the process ends. (The kernel also releases grabs
  when the fd closes, so even `SIGKILL` is safe.)

### 4.8 Logging

- **[R-22]** Every log line has the form `YYYY-MM-DD HH:MM:SS <message>` in
  local time. It is written to **stdout** (flushed immediately) and **appended**
  to `LOG`. Failure to write the log file is silently ignored.
- **[R-23]** Messages, verbatim:

| When | Message |
|---|---|
| Startup (after single-instance check) | `started` |
| Keyboard attached | `keyboard <path> (<name>)` |
| Device dropped | `dropped <path>: <reason>` |
| Toggle with stuck keys | `ignoring stuck keys [<names>]` |
| Toggled | `Keyboard locked — Ctrl+K to unlock.` / `Keyboard unlocked — Ctrl+K to lock.` |
| Notification hung | `notify-send timed out` |
| Exit | `stopped; keyboard unlocked` |

### 4.9 Desktop notification

- **[R-24]** Run
  `notify-send -t 2000 -i input-keyboard kblock "<message>"`
  with stderr discarded, a **5-second timeout**, and its exit status ignored.
  If it times out, log `notify-send timed out` and continue. A missing
  `notify-send` must not crash the program.

---

## 5. Desktop integration

Two `.desktop` files complete the feature. Paths are for the reference install;
adjust `Exec=` to wherever the program is installed.

### 5.1 Autostart (start unlocked at login)

`~/.config/autostart/kblock.desktop`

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

### 5.2 Emergency unlock (mouse-clickable)

`~/.local/share/applications/kblock-unlock.desktop` — appears in the app
launcher as **Unlock keyboard**. Because the keyboard may be locked, this must
be reachable with the mouse alone.

```ini
[Desktop Entry]
Type=Application
Name=Unlock keyboard
Comment=Stop kblock and release the keyboard
Exec=pkill -TERM -f .local/bin/kblock
Icon=input-keyboard
Terminal=false
```

- **[R-25]** The `pkill` pattern must match the installed program's command
  line. Sending `SIGTERM` triggers the clean shutdown of [R-21].

---

## 6. Acceptance tests

Manual checks on a real machine (the user in the `input` group):

| # | Steps | Expected |
|---|---|---|
| 1 | Run `kblock` in a terminal. | After Enter is released: notification "Keyboard locked…". Typing does nothing; mouse/touchpad still work. |
| 2 | While locked, press Ctrl+K and release. | After both keys are up: "Keyboard unlocked…". Typing works. No key is stuck, no auto-repeat, touchpad works. |
| 3 | Unlocked, press Ctrl+K with the right Ctrl. | Locks (either Ctrl works). |
| 4 | Hold Ctrl+K and keep holding. | Nothing toggles until both keys are released. |
| 5 | Hold Ctrl, press K repeatedly fast. | Each press sets the request; one toggle happens per "all keys up" moment. Auto-repeat of K does not trigger. |
| 6 | Run a second `kblock` while one is running. | Second exits with status 1 and the "already running" message on stderr. |
| 7 | Locked; plug in a USB keyboard. | Within ~2 s it is logged and also locked. |
| 8 | Locked; suspend and resume. | Keyboards may be logged as dropped, then re-attached and still locked. |
| 9 | Locked; click **Unlock keyboard** in the app launcher. | Process exits; log ends with `stopped; keyboard unlocked`; typing works. |
| 10 | Locked; `kill -9` the process from another session. | Kernel releases the grab; typing works. |
| 11 | Simulate a stuck key (a key the kernel reports held with no release, e.g. via a uinput test device that never sends the release), then Ctrl+K. | Toggle happens ~3 s later; log shows `ignoring stuck keys [...]`. |
| 12 | `kblock --unlocked` | Starts unlocked; only Ctrl+K locks. |
| 13 | Uninstall `notify-send` (or remove it from `PATH`), toggle. | Toggle still works; messages still logged. |

---

## 7. Non-goals

- No GUI, tray icon, config file, or custom hotkey.
- No per-keyboard selection — all keyboards lock together.
- No password to unlock; Ctrl+K is enough. It protects against accidental input, not against an attacker.
- Mice, touchpads and other pointer devices are never grabbed.

---

## 8. Porting notes (other operating systems — informative only)

The design maps to other platforms, but the mechanism differs:

| Platform | Equivalent of "grab" | Equivalent of EVIOCGKEY |
|---|---|---|
| Windows (C#, C++) | Low-level keyboard hook `SetWindowsHookEx(WH_KEYBOARD_LL)` that returns non-zero to swallow keys while locked, but still inspects them for Ctrl+K. | `GetAsyncKeyState` for each virtual key. |
| macOS | `CGEventTap` at `kCGHIDEventTap` returning `NULL` for key events while locked (needs Accessibility permission). | `CGEventSourceKeyState`. |

The rules that matter on every platform: detect the hotkey from the event
stream ([R-14]), switch only when no real key is held ([R-19]), ignore keys held
longer than `STALE_SECONDS` ([R-18]), always release on exit ([R-21]), and
provide a mouse-only way to stop the program ([R-25]).
