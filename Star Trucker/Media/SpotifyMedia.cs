using System.Collections.Concurrent;
using System.Diagnostics;

namespace SpotifyRadio.Media;

/// <summary>
/// Talks to Spotify through Windows' Global System Media Transport Controls (the same thing the
/// volume flyout / media keys use): play, pause, next, previous, and now-playing metadata.
/// All Windows calls run on one dedicated background thread (see WinRtInterop.cs); the public
/// members are safe to call from any thread and never block the game (except PauseAndWait).
/// Song info is polled twice a second.
/// </summary>
public sealed class SpotifyMedia
{
    private const int PollMs = 500;
    private const int RebindMs = 2000;
    private const int CallTimeoutMs = 2000;

    private readonly Action<string> _log;
    private readonly Action<string> _verbose;
    private readonly object _lock = new();
    private readonly BlockingCollection<Action> _commands = new();
    private Thread? _thread;

    // Owned by the worker thread.
    private IntPtr _manager;
    private IntPtr _session;
    private string _sessionId = "";
    private long _nextRebind, _nextRefresh;
    private bool _warnedNoSession, _warnedFetch;

    private volatile bool _hasSession;
    private int _version;

    /// <summary>Text the Windows media session's app id must contain (the CaptureApp setting).</summary>
    public string AppMatch { get; set; } = "Spotify";
    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public bool IsPlaying { get; private set; }
    public bool HasSession => _hasSession;
    /// <summary>Bumped whenever title/artist/playing state changes.</summary>
    public int Version => Volatile.Read(ref _version);

    public SpotifyMedia(Action<string> log, Action<string> verbose)
    {
        _log = log;
        _verbose = verbose;
    }

    public Task InitAsync()
    {
        lock (_lock)
        {
            if (_thread != null) return Task.CompletedTask;
            _thread = new Thread(Run) { IsBackground = true, Name = "SpotifyRadio.Media" };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
        return Task.CompletedTask;
    }

    /// <summary>Kept for compatibility: the worker polls on its own.</summary>
    public void Poll() { }

    public void Play() => Send("play", WinRt.Session_TryPlayAsync);
    public void Pause() => Send("pause", WinRt.Session_TryPauseAsync);
    public void TogglePlayPause() => Send("play/pause", WinRt.Session_TryTogglePlayPauseAsync);
    public void Next() => Send("next", WinRt.Session_TrySkipNextAsync);
    public void Previous() => Send("previous", WinRt.Session_TrySkipPreviousAsync);

    /// <summary>Blocking pause used at game shutdown (so Spotify doesn't resume on the speakers).</summary>
    public void PauseAndWait(int timeoutMs)
    {
        if (_thread == null || !_hasSession) return;
        using var done = new ManualResetEventSlim();
        try
        {
            _commands.Add(() =>
            {
                try { DoCommand("pause", WinRt.Session_TryPauseAsync); }
                finally { done.Set(); }
            });
            done.Wait(timeoutMs);
        }
        catch { /* best effort */ }
    }

    private void Send(string what, int slot)
    {
        InitAsync();
        try { _commands.Add(() => DoCommand(what, slot)); }
        catch { /* shutting down */ }
    }

    // ---------------- worker thread ----------------

    private void Run()
    {
        WinRt.RoInitialize(1); // multithreaded apartment; harmless if already initialised
        var clock = Stopwatch.StartNew();
        while (true)
        {
            long now = clock.ElapsedMilliseconds;
            int wait = (int)Math.Clamp(Math.Min(_nextRefresh, _nextRebind) - now, 0, PollMs);
            if (_commands.TryTake(out var cmd, wait))
            {
                try { cmd(); }
                catch (Exception e) { _log("Media worker error: " + e.Message); }
                _nextRefresh = Math.Min(_nextRefresh, clock.ElapsedMilliseconds + 150); // show the result quickly
                continue;
            }

            now = clock.ElapsedMilliseconds;
            try
            {
                if (now >= _nextRebind)
                {
                    _nextRebind = now + RebindMs;
                    Rebind();
                }
                if (now >= _nextRefresh)
                {
                    _nextRefresh = now + PollMs;
                    Refresh();
                }
            }
            catch (Exception e) { _log("Media worker error: " + e.Message); }
        }
    }

    private bool EnsureManager()
    {
        if (_manager != IntPtr.Zero) return true;
        IntPtr statics = IntPtr.Zero;
        try
        {
            statics = WinRt.GetActivationFactory(WinRt.ManagerClass, WinRt.IID_ManagerStatics);
            var op = WinRt.StartAndWait(statics, WinRt.Statics_RequestAsync, 5000, "RequestAsync");
            _manager = WinRt.ResultPtr(ref op);
            return _manager != IntPtr.Zero;
        }
        catch (Exception e)
        {
            _log("Windows media controls unavailable: " + e.Message);
            _nextRebind = long.MaxValue / 2; // don't retry every 2 s; song info stays off this session
            return false;
        }
        finally { WinRt.Release(ref statics); }
    }

    /// <summary>Finds the first media session whose app id contains AppMatch (e.g. "Spotify.exe").</summary>
    private void Rebind()
    {
        if (!EnsureManager()) return;

        IntPtr found = IntPtr.Zero, vector = IntPtr.Zero;
        string foundId = "";
        try
        {
            WinRt.Check(WinRt.GetPtr(_manager, WinRt.Manager_GetSessions, out vector), "GetSessions");
            WinRt.Check(WinRt.GetInt(vector, WinRt.Vector_Size, out int count), "Sessions.Size");
            for (uint i = 0; i < (uint)count && found == IntPtr.Zero; i++)
            {
                if (WinRt.GetAt(vector, i, out var s) < 0 || s == IntPtr.Zero) continue;
                string id = WinRt.GetString(s, WinRt.Session_SourceAppUserModelId);
                if (id.IndexOf(AppMatch, StringComparison.OrdinalIgnoreCase) >= 0) { found = s; foundId = id; }
                else WinRt.Release(ref s);
            }
        }
        catch (Exception e)
        {
            WinRt.Release(ref found);
            _log("Media session rebind failed: " + e.Message);
            return;
        }
        finally { WinRt.Release(ref vector); }

        // Always take the fresh session object (an app restart replaces it even with the same id).
        WinRt.Release(ref _session);
        _session = found;
        _hasSession = found != IntPtr.Zero;

        if (found != IntPtr.Zero)
        {
            if (foundId != _sessionId) _log("Song info + controls: connected to " + foundId);
            _sessionId = foundId;
            _warnedNoSession = false;
        }
        else
        {
            if (_sessionId.Length > 0 || !_warnedNoSession)
                _log($"No '{AppMatch}' media session yet (song info appears once the app is open).");
            _sessionId = "";
            _warnedNoSession = true;
            Set("", "", false);
        }
    }

    private void Refresh()
    {
        if (_session == IntPtr.Zero) return;
        IntPtr props = IntPtr.Zero, info = IntPtr.Zero;
        try
        {
            var op = WinRt.StartAndWait(_session, WinRt.Session_TryGetMediaPropertiesAsync, CallTimeoutMs, "TryGetMediaPropertiesAsync");
            props = WinRt.ResultPtr(ref op);
            string title = props != IntPtr.Zero ? WinRt.GetString(props, WinRt.Props_Title) : "";
            string artist = props != IntPtr.Zero ? WinRt.GetString(props, WinRt.Props_Artist) : "";

            bool playing = false;
            if (WinRt.GetPtr(_session, WinRt.Session_GetPlaybackInfo, out info) >= 0 && info != IntPtr.Zero &&
                WinRt.GetInt(info, WinRt.Info_PlaybackStatus, out int status) >= 0)
                playing = status == WinRt.PlaybackStatus_Playing;

            Set(title, artist, playing);
            _warnedFetch = false;
        }
        catch (Exception e)
        {
            // Session vanished (app closed); the next rebind picks up the new state.
            if (!_warnedFetch) { _warnedFetch = true; _log("Spotify metadata fetch failed: " + e.Message); }
            _nextRebind = 0;
        }
        finally
        {
            WinRt.Release(ref props);
            WinRt.Release(ref info);
        }
    }

    private void DoCommand(string what, int slot)
    {
        if (_session == IntPtr.Zero) Rebind();
        if (_session == IntPtr.Zero)
        {
            _log($"Media '{what}' ignored: no '{AppMatch}' media session (is it open?)");
            return;
        }
        try
        {
            var op = WinRt.StartAndWait(_session, slot, CallTimeoutMs, what);
            if (!WinRt.ResultBool(ref op)) _log($"Spotify refused media command '{what}'.");
        }
        catch (Exception e)
        {
            _log($"Media command '{what}' failed: {e.Message}");
            _nextRebind = 0;
        }
    }

    private void Set(string title, string artist, bool playing)
    {
        lock (_lock)
        {
            if (title == Title && artist == Artist && playing == IsPlaying) return;
            if (title != Title || artist != Artist)
                _verbose($"Now playing: artist='{artist}' title='{title}' ({(playing ? "playing" : "paused")})");
            else
                _verbose($"Playback: {(playing ? "playing" : "paused")}");
            Title = title;
            Artist = artist;
            IsPlaying = playing;
            Interlocked.Increment(ref _version);
        }
    }
}
