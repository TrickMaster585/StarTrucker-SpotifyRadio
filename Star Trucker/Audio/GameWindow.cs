using System.Runtime.InteropServices;

namespace SpotifyRadio.Audio;

/// <summary>
/// Is the game the window the player is using? (Focus hand-back, rows 30, 38.) Plain Win32, so it works on the
/// engine's own thread even when Unity stops ticking, for exclusive full screen and windowed / borderless alike.
/// The game window is found by our process id + Unity's window class (not Process.MainWindowHandle, which can
/// pick the MelonLoader console), and found again if it goes away. Use from one thread only.
/// No game window (e.g. outside the game) = focused, so nothing is ever handed back by mistake.
/// </summary>
public sealed class GameWindow
{
    public const string UnityWindowClass = "UnityWndClass";

    private readonly int _pid;
    private readonly string _class;
    private readonly EnumWindowsProc _onWindow;
    private readonly char[] _classBuf = new char[256]; // window class names can be up to 256 chars
    private IntPtr _hwnd, _found, _foundHidden;
    private long _nextFind;
    private bool _focused = true;

    public GameWindow() : this(Environment.ProcessId, UnityWindowClass) { }

    public GameWindow(int pid, string windowClass)
    {
        _pid = pid;
        _class = windowClass;
        _onWindow = OnWindow;
    }

    /// <summary>The window found (IntPtr.Zero if none).</summary>
    public IntPtr Handle => _hwnd;
    public bool Found => _hwnd != IntPtr.Zero;

    /// <summary>True while the game window is the active, not minimised window (or no game window exists).</summary>
    public bool IsFocused() => _focused = Read(_focused);

    /// <summary>
    /// A one-off read with no earlier answer to fall back on (the pause menu opening): no foreground window (a switch in
    /// progress) counts as NOT focused; minimised is not focused either.
    /// </summary>
    public bool IsFocusedNow() => _focused = Read(previous: false);

    private bool Read(bool previous)
    {
        if (_hwnd == IntPtr.Zero || !IsWindow(_hwnd)) Find();
        if (_hwnd == IntPtr.Zero) return true;
        IntPtr fg = GetForegroundWindow();
        IntPtr root = fg == IntPtr.Zero ? IntPtr.Zero : GetAncestor(fg, GA_ROOTOWNER);
        return Decide(previous, IsIconic(_hwnd), fg, _hwnd, root);
    }

    /// <summary>
    /// The focus rule, pure (offline-checked). Minimised = not focused; no foreground window (a switch in progress,
    /// the lock screen) keeps the last answer; otherwise focused when the foreground window is the game or a window
    /// the game owns (a dialog). No game window = focused.
    /// </summary>
    public static bool Decide(bool previous, bool gameIconic, IntPtr foreground, IntPtr game, IntPtr foregroundRootOwner)
    {
        if (game == IntPtr.Zero) return true;
        if (gameIconic) return false;
        if (foreground == IntPtr.Zero) return previous;
        return foreground == game || foregroundRootOwner == game;
    }

    private void Find()
    {
        long now = Environment.TickCount64;
        if (_hwnd == IntPtr.Zero && now < _nextFind) return; // not there yet: look again every 2 s
        _hwnd = _found = _foundHidden = IntPtr.Zero;
        try { EnumWindows(_onWindow, IntPtr.Zero); }
        catch { /* no window station (service, tests): treat as not found */ }
        _hwnd = _found != IntPtr.Zero ? _found : _foundHidden;
        _nextFind = now + 2000;
    }

    private bool OnWindow(IntPtr hwnd, IntPtr _)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid != (uint)_pid) return true;
        int n = GetClassNameW(hwnd, _classBuf, _classBuf.Length);
        if (n <= 0 || !_class.AsSpan().SequenceEqual(_classBuf.AsSpan(0, n))) return true;
        if (IsWindowVisible(hwnd)) { _found = hwnd; return false; } // the visible one wins; stop looking
        if (_foundHidden == IntPtr.Zero) _foundHidden = hwnd;
        return true;
    }

    private const uint GA_ROOTOWNER = 3;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hwnd, [Out] char[] buf, int max);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
}

/// <summary>
/// When to hand the music app back and when to take it over again (pure, offline-checked). The game must be
/// unfocused for <see cref="TicksToHandBack"/> checks in a row before we let go (a short blip changes nothing);
/// the first focused check after a hand-back takes over again.
/// </summary>
public sealed class FocusTracker
{
    public enum Step { Keep, HandBack, StayHandedBack, TakeOver }

    private int _unfocused;
    private volatile bool _handedBack;

    public int TicksToHandBack { get; init; } = 2;
    /// <summary>The app is handed back (read from the capture thread too).</summary>
    public bool HandedBack => _handedBack;

    public Step Next(bool focused)
    {
        if (focused)
        {
            _unfocused = 0;
            if (!_handedBack) return Step.Keep;
            _handedBack = false;
            return Step.TakeOver;
        }
        if (_handedBack) return Step.StayHandedBack;
        if (++_unfocused < TicksToHandBack) return Step.Keep;
        _handedBack = true;
        return Step.HandBack;
    }

    /// <summary>Station on / off: start afresh. <paramref name="handedBack"/>: the station starts while the game is not
    /// focused, so it starts handed back (no duck, no capture) and the first focused check takes over.</summary>
    public void Reset(bool handedBack = false)
    {
        _unfocused = 0;
        _handedBack = handedBack;
    }
}
