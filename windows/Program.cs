// kblock for Windows — lock/unlock every keyboard with Ctrl+K. Mouse and touchpad keep working.
//
// Port of the Linux reference (../examples/python/kblock) following SPEC.md §8:
//   grab          -> a low-level keyboard hook (WH_KEYBOARD_LL) that swallows keys while locked
//   EVIOCGKEY     -> GetAsyncKeyState, plus keys tracked from the hook's own event stream
//                    (a swallowed key never reaches GetAsyncKeyState, so the hook must track it)
//   SIGTERM       -> `kblock --stop` signals a named event (used by the "Unlock keyboard" shortcut)
//
// Usage:  kblock              lock as soon as every key is released
//         kblock --unlocked   start unlocked; Ctrl+K locks (used at login)
//         kblock --stop       stop the running copy, which unlocks the keyboard
//
// Log: %LOCALAPPDATA%\kblock\kblock.log
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KBlock;

static class Program
{
    // --- Constants (SPEC §3) ---
    const int VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_CONTROL = 0x11, VK_K = 0x4B;
    const double STALE_SECONDS = 3;   // a key "held" longer than this is a lost release
    const int CHECK_MS = 100;         // how often to check for "all keys up" while a toggle is pending
    const string STOP_EVENT = @"Local\kblock-stop";
    const string INSTANCE_MUTEX = @"Local\kblock-single-instance";
    static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "kblock", "kblock.log");

    // --- State (SPEC §4.5) ---
    static bool locked;
    static bool pending;
    static bool ctrlDown;
    static Dictionary<int, double> downSince = new();        // vk -> first time seen held (toggle check)
    static readonly Dictionary<int, double> physDown = new(); // vk -> held, from the hook's event stream
    static readonly HashSet<int> delivered = new();           // vks whose key-down reached the system

    static readonly Stopwatch clock = Stopwatch.StartNew();
    static double Now => clock.Elapsed.TotalSeconds;

    static Native.LowLevelKeyboardProc? hookProc;  // kept alive so the GC can't collect the delegate
    static IntPtr hook;
    static System.Windows.Forms.Timer? checkTimer;
    static Osd? osd;
    static bool consoleOut;

    [STAThread]
    static int Main(string[] args)
    {
        consoleOut = Native.AttachConsole(Native.ATTACH_PARENT_PROCESS) || Native.GetStdHandle(Native.STD_OUTPUT_HANDLE) != IntPtr.Zero;

        if (args.Contains("--stop"))
            return StopRunningCopy();

        // Single instance (SPEC §4.1). The kernel releases the mutex if the process dies.
        using var instance = new Mutex(false, INSTANCE_MUTEX, out _);
        bool owned;
        try { owned = instance.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; }  // previous copy crashed: take over
        if (!owned)
        {
            Console.Error.WriteLine("kblock is already running — press Ctrl+K to toggle.");
            return 1;
        }

        using var stop = new EventWaitHandle(false, EventResetMode.AutoReset, STOP_EVENT);
        pending = !args.Contains("--unlocked");

        ApplicationConfiguration.Initialize();
        var ui = osd = new Osd();
        _ = ui.Handle;  // create the window now so it can marshal calls to the UI thread

        checkTimer = new System.Windows.Forms.Timer { Interval = CHECK_MS };
        checkTimer.Tick += (_, _) => CheckToggle();

        // Clean shutdown paths (SPEC [R-20]): --stop, Ctrl+C in the launching console, logoff/shutdown.
        void Quit() { try { ui.BeginInvoke(Application.ExitThread); } catch (InvalidOperationException) { } }
        var stopWait = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => Quit(), null, -1, true);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Quit(); };
        Microsoft.Win32.SystemEvents.SessionEnding += (_, _) => Quit();

        Log("started");
        try
        {
            hookProc = HookCallback;
            hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, hookProc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowsHookEx failed");
            Log("keyboard hook installed (all keyboards)");

            if (pending) checkTimer.Start();
            Application.Run();
        }
        catch (Exception err)
        {
            Log($"error: {err.Message}");
        }
        finally
        {
            // SPEC [R-21]: never leave the keyboard blocked. (Windows also removes the hook if the process dies.)
            locked = false;
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
            stopWait.Unregister(null);
            Log("stopped; keyboard unlocked");
        }
        return 0;
    }

    static int StopRunningCopy()
    {
        try
        {
            using var stop = EventWaitHandle.OpenExisting(STOP_EVENT);
            stop.Set();
            Console.WriteLine("kblock stopped.");
            return 0;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            Console.Error.WriteLine("kblock is not running.");
            return 1;
        }
    }

    // Runs on the UI thread for every key event system-wide. Must stay fast: Windows silently
    // removes a low-level hook that takes too long, so no logging or I/O happens here.
    static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

        int vk = Marshal.ReadInt32(lParam);  // KBDLLHOOKSTRUCT.vkCode
        int msg = (int)wParam;
        bool isDown = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;

        // Track physical key state from the event stream. Windows has no repeat flag in the
        // low-level hook, so a down for a key that is already down is an auto-repeat.
        bool isRepeat = false;
        if (isDown)
        {
            isRepeat = physDown.ContainsKey(vk);
            if (!isRepeat) physDown[vk] = Now;
        }
        else
        {
            physDown.Remove(vk);
        }

        // Hotkey detection from the event stream (SPEC [R-14], [R-15], [R-16]).
        if (vk == VK_LCONTROL || vk == VK_RCONTROL || vk == VK_CONTROL)
        {
            ctrlDown = isDown;
        }
        else if (vk == VK_K && isDown && !isRepeat && ctrlDown)
        {
            pending = true;
            checkTimer?.Start();
        }

        // Swallow or deliver. A key-up reaches the system only if its key-down did, so the
        // desktop never sees a press without its release or a release without its press
        // (SPEC [R-19]), even for keys held across a toggle.
        bool swallow;
        if (isDown)
        {
            swallow = locked || (isRepeat && !delivered.Contains(vk));
            if (!swallow) delivered.Add(vk);
        }
        else
        {
            swallow = !delivered.Remove(vk);
        }

        return swallow ? (IntPtr)1 : Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    // Held keys: the system's view (GetAsyncKeyState) for delivered keys, plus keys the
    // hook has seen go down — swallowed keys never update the system's key state.
    static HashSet<int> KeysDown()
    {
        var down = new HashSet<int>(physDown.Keys);
        for (int vk = 0x08; vk <= 0xFE; vk++)  // skip 0x01-0x07: mouse buttons
        {
            if (vk is 0x10 or 0x11 or 0x12) continue;  // generic Shift/Ctrl/Alt duplicate the L/R codes
            if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0) down.Add(vk);
        }
        return down;
    }

    // SPEC §4.6 steps 3-6, run every CHECK_MS while a toggle is pending (idle otherwise).
    static void CheckToggle()
    {
        if (!pending) { checkTimer!.Stop(); return; }

        var down = KeysDown();
        ctrlDown = down.Contains(VK_LCONTROL) || down.Contains(VK_RCONTROL);
        double now = Now;
        downSince = down.ToDictionary(k => k, k => downSince.TryGetValue(k, out var t) ? t : now);
        bool anyLive = downSince.Values.Any(t => now - t < STALE_SECONDS);
        if (anyLive) return;

        if (down.Count > 0)
        {
            var names = down.Select(k => $"'{(Keys)k}'").OrderBy(s => s, StringComparer.Ordinal);
            Log($"ignoring stuck keys [{string.Join(", ", names)}]");
            // Forget stuck keys in the event-tracked set too, so they can't block the next toggle.
            foreach (var k in down) physDown.Remove(k);
        }
        pending = false;
        checkTimer!.Stop();
        locked = !locked;
        Notify(locked ? "Keyboard locked — Ctrl+K to unlock." : "Keyboard unlocked — Ctrl+K to lock.");
    }

    static void Notify(string msg)
    {
        Log(msg);
        try { osd?.Flash(msg); }
        catch (Exception err) { Log($"notification failed: {err.Message}"); }  // never fatal (SPEC [R-24])
    }

    static void Log(string msg)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}";
        if (consoleOut)
        {
            try { Console.WriteLine(line); } catch (IOException) { }
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, line + Environment.NewLine);
        }
        catch (Exception) { }  // a log write failure is ignored (SPEC [R-22])
    }
}

// On-screen notification: a small click-through overlay near the bottom of the screen that
// never takes focus, shown for 2 seconds. Used instead of a toast, which would need a
// registered app identity and can be hidden by Do Not Disturb.
sealed class Osd : Form
{
    readonly Label label;
    readonly System.Windows.Forms.Timer hideTimer = new() { Interval = 2000 };

    public Osd()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(32, 32, 32);
        Opacity = 0.92;
        AutoScaleMode = AutoScaleMode.Dpi;
        label = new Label
        {
            AutoSize = true,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 13f),
            Padding = new Padding(18, 12, 18, 12),
        };
        Controls.Add(label);
        hideTimer.Tick += (_, _) => { hideTimer.Stop(); Hide(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // topmost | tool window (no Alt+Tab) | no activate | click-through
            cp.ExStyle |= 0x00000008 | 0x00000080 | 0x08000000 | 0x00000020;
            return cp;
        }
    }

    public void Flash(string text)
    {
        label.Text = "⌨  " + text;
        ClientSize = label.PreferredSize;
        var area = Screen.PrimaryScreen!.WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Bottom - Height - 60);
        Show();
        hideTimer.Stop();
        hideTimer.Start();
    }
}

static class Native
{
    public const int WH_KEYBOARD_LL = 13;
    public const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    public const int ATTACH_PARENT_PROCESS = -1;
    public const int STD_OUTPUT_HANDLE = -11;

    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    public static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetStdHandle(int nStdHandle);
}
