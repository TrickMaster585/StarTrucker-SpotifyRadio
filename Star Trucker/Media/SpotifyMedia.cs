using System.Collections.Concurrent;
using System.Diagnostics;

namespace SpotifyRadio.Media;

/// <summary>
/// Talks to Spotify through Windows' Global System Media Transport Controls (the same thing the
/// volume flyout / media keys use): play, pause, next, previous, and now-playing metadata.
/// All Windows calls run on one dedicated background thread (see WinRtInterop.cs); the public
/// members are safe to call from any thread and never block the game (except PauseAndWait, at game close).
/// Song info is polled twice a second. Play and pause go by wanted state (<see cref="Want"/>, <see cref="PlayGoal"/>, row 69):
/// a command is sent only when the app reads otherwise, never two within a second, checked and retried once; a pause or
/// play the player makes after that is left alone.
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

    private volatile string[] _appMatch = { "Spotify" };

    // Play / pause by wanted state (row 69). _goal: worker thread only. _wanted / _wantId: the last Want, for PlayingOrWanted.
    private readonly PlayGoal _goal = new();
    private readonly object _wantLock = new();
    private int _wantId;
    private bool? _wanted;
    private bool _wantedTook; // the app read back as _wanted (Matched) since the last Want / command sent

    /// <summary>Texts one of which the Windows media session's app id must contain (from the music app setting).</summary>
    public string[] AppMatch { get => _appMatch; set => _appMatch = value.Length > 0 ? value : new[] { "Spotify" }; }

    /// <summary>Name of the music app for log lines and the display (set by the mod: Config.AppName).</summary>
    public Func<string> AppName { get; set; } = () => "The music app";

    /// <summary>What the app's Windows media controls offer right now (read twice a second). True until first read.</summary>
    public bool NextEnabled => _nextEnabled;
    public bool PreviousEnabled => _previousEnabled;
    /// <summary>True once PlaybackInfo.Controls has been read from a session.</summary>
    public bool ControlsKnown => _controlsKnown;
    private volatile bool _nextEnabled = true, _previousEnabled = true, _controlsKnown;

    /// <summary>The note the stereo display shows when a skip can't work; SkipNoteVersion goes up each time one is raised.</summary>
    public const string SkipNoteText = "NO SKIP IN THIS APP";
    public const int SkipWaitMs = 3000;
    private int _skipNoteVersion;
    public int SkipNoteVersion => Volatile.Read(ref _skipNoteVersion);

    // Next sent and waiting for the song to change (worker thread only).
    private long _skipDeadline;
    private string _skipWhat = "", _skipTitleKey = "";
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>App ids of all media sessions seen at the last check (for the in-game app list).</summary>
    public string[] SeenSessionIds { get; private set; } = Array.Empty<string>();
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

    public void Next() => Send("next", WinRt.Session_TrySkipNextAsync);
    public void Previous() => Send("previous", WinRt.Session_TrySkipPreviousAsync);

    /// <summary>Switch to another app's media session (queued after any command already sent, e.g. a pause for the old app).</summary>
    public void SetApp(string[] matches)
    {
        InitAsync();
        try
        {
            _commands.Add(() =>
            {
                FinishBeforeSwitch();
                AppMatch = matches;
                _sessionId = "";
                _skipDeadline = 0;
                WinRt.Release(ref _session); // a session of the old app is never "ours" for the new one
                Rebind();
                _nextRefresh = 0;
            });
        }
        catch { /* shutting down */ }
    }

    /// <summary>
    /// Blocking pause used at game shutdown (so the app doesn't play on in the PC speakers): with the station on, and also
    /// with it already off while its Pause is still pending (<see cref="PausePending"/>: radio off, then quit within a second;
    /// the worker dies with the game, so the queued Pause would be lost). The pause goal is carried out the usual way (after
    /// the settle of a command sent just before, only if the app reads as playing), but only within
    /// <paramref name="timeoutMs"/>. It stays a single Pause, not a checked retry: the game thread waits here while the game
    /// closes, and a retry needs a full settle (PlayGoal.SettleMs) after the first Pause before the read that would call for
    /// it, on top of up to one settle of a command sent just before. That would hold up quitting for 2 s or more.
    /// </summary>
    public void PauseAndWait(int timeoutMs)
    {
        if (_thread == null || !_hasSession) return;
        var done = new ManualResetEventSlim(); // not disposed: the worker may still set it after a timeout
        long until = _clock.ElapsedMilliseconds + timeoutMs - 100; // the worker's last call ends before the game stops waiting
        int id;
        lock (_wantLock) { id = ++_wantId; _wanted = false; _wantedTook = false; }
        try
        {
            _commands.Add(() =>
            {
                try
                {
                    // A Pause already pending (station off) keeps its own budget; anything else becomes a Pause now.
                    if (_goal.Goal != false) _goal.Set(false, id, "the game is closing", _clock.ElapsedMilliseconds);
                    RunGoalNow(until);
                }
                finally { done.Set(); }
            });
            done.Wait(timeoutMs);
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// A Pause the mod wants is not settled yet: queued, being carried out, or watched for up to PlayGoal.WatchMs after it
    /// took (until it is done, given up or replaced).
    /// </summary>
    public bool PausePending
    {
        get { lock (_wantLock) return _wanted == false; }
    }

    /// <summary>
    /// A Pause the mod wants has not been read back as paused yet (queued, waiting out a settle, or sent and not landed).
    /// The engine keeps the app's level down after the station goes off while this holds (HoldDuck).
    /// </summary>
    public bool PauseNotLanded
    {
        get { lock (_wantLock) return _wanted == false && !_wantedTook; }
    }

    /// <summary>
    /// The mod wants the app playing (<paramref name="play"/>) or paused; <paramref name="why"/> is for the log ("station on").
    /// Non-blocking. The worker reads the app's real state and sends Play / Pause only when it is not already so (PlayGoal):
    /// never a toggle, never two commands within PlayGoal.SettleMs, one retry if the first did not take.
    /// </summary>
    public void Want(bool play, string why)
    {
        InitAsync();
        int id;
        lock (_wantLock) { id = ++_wantId; _wanted = play; _wantedTook = false; }
        try { _commands.Add(() => _goal.Set(play, id, why, _clock.ElapsedMilliseconds)); }
        catch { /* shutting down */ }
    }

    /// <summary>
    /// What the mod last wanted while that is still being carried out (sent and not yet settled), else whether the app reads
    /// as playing. "Is the music on, or about to be?": a Play sent a moment ago counts as playing, a Pause as paused.
    /// </summary>
    public bool PlayingOrWanted
    {
        get
        {
            lock (_wantLock) { if (_wanted is bool w) return w; }
            return IsPlaying;
        }
    }

    /// <summary>The goal with this id is settled (done, given up, dropped): unless a newer Want came, go by the app's state again.</summary>
    private void Settled(int id)
    {
        lock (_wantLock) { if (_wantId == id) _wanted = null; }
    }

    /// <summary>The goal with this id read back as wanted (true), or a command for it was just sent (false): for PauseNotLanded.</summary>
    private void Took(int id, bool took)
    {
        lock (_wantLock) { if (_wantId == id) _wantedTook = took; }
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
        var clock = _clock;
        while (true)
        {
            long now = clock.ElapsedMilliseconds;
            long next = Math.Min(_nextRefresh, _nextRebind);
            if (_goal.Goal != null) next = Math.Min(next, _goal.NextCheckAt);
            int wait = (int)Math.Clamp(next - now, 0, PollMs);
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
                if (_goal.Due(clock.ElapsedMilliseconds)) GoalStep();
            }
            catch (Exception e) { _log("Media worker error: " + e.Message); }
        }
    }

    /// <summary>One step of the play / pause goal (PlayGoal): read the app's state fresh, send Play / Pause if needed, log it.</summary>
    private PlayGoal.Step GoalStep()
    {
        if (_goal.Goal is not bool want) return PlayGoal.Step.Done;
        if (_session == IntPtr.Zero) Rebind();
        int id = _goal.GoalId, sendsBefore = _goal.Sends;
        bool wasMatched = _goal.Matched;
        bool? lastSent = _goal.LastSentPlay;
        long now = _clock.ElapsedMilliseconds, since = now - _goal.LastSentAt;
        var read = PlayGoal.Read.Unclear;
        var session = _session;
        var step = _goal.Next(now, session != IntPtr.Zero, () => read = SessionRead(session));
        bool reads = read == PlayGoal.Read.Playing;
        string app = AppName(), verb = want ? "Play" : "Pause";
        string state = read switch { PlayGoal.Read.Playing => "playing", PlayGoal.Read.Paused => "paused", _ => "neither playing nor paused" };
        if (read != PlayGoal.Read.Unclear) SetPlaying(reads);
        switch (step)
        {
            case PlayGoal.Step.NoSession:
                if (want) _log($"Media 'play' ignored: {app} has no media session (is it open?)"); // nothing to pause: nothing to say
                Settled(id);
                break;
            case PlayGoal.Step.Matched:
                Took(id, true);
                _verbose(sendsBefore > 0 ? $"{app}: now {state}." : $"{app}: reads {state} already ({_goal.Why}).");
                break;
            case PlayGoal.Step.SendPlay:
            case PlayGoal.Step.SendPause:
                _verbose(sendsBefore == 0 ? $"{app}: {verb} sent (reads {state}; {_goal.Why})."
                    : wasMatched ? $"{app}: {verb} sent again ({state} again {since / 1000.0:F1} s after the mod's {(want ? "Pause" : "Play")}: it landed late)."
                    : $"{app}: {verb} sent again (still {state} {since / 1000.0:F1} s after the last command).");
                Took(id, false);
                DoCommand(want ? "play" : "pause", want ? WinRt.Session_TryPlayAsync : WinRt.Session_TryPauseAsync);
                break;
            case PlayGoal.Step.ChangedElsewhere:
                Settled(id);
                _verbose($"{app}: now {state}, not because of the mod ({(lastSent is bool b ? $"its last command, {(b ? "Play" : "Pause")}, had already taken" : "it sent no command")}): left as it is.");
                break;
            case PlayGoal.Step.Done:
                Settled(id);
                break;
            case PlayGoal.Step.GiveUp:
                Settled(id);
                _log($"{app} did not {(want ? "resume" : "pause")} after {PlayGoal.MaxSends} tries (it still reads as {state}).");
                break;
        }
        return step;
    }

    /// <summary>
    /// Carries the goal out right now, on the worker (blocking the worker, never the game): reads and sends as GoalStep does,
    /// until the app has read as wanted after a settle, the goal ends, or the next step would come after <paramref name="until"/>
    /// (worker clock). For the moments the worker can't come back later: an app switch, the game closing.
    /// </summary>
    private void RunGoalNow(long until)
    {
        while (_goal.Goal != null)
        {
            long now = _clock.ElapsedMilliseconds, at = Math.Max(now, _goal.NextCheckAt);
            if (at > until) return;
            if (at > now) Thread.Sleep((int)(at - now));
            GoalStep();
            if (_goal.Matched) return;
        }
    }

    /// <summary>
    /// Longest the worker spends on the old app's Pause at an app switch: up to one settle of a command sent just before, the
    /// Pause, one settle, a fresh read, and one retry (the same rule as every pause the mod sends).
    /// </summary>
    private const int SwitchPauseMaxMs = 2500;

    /// <summary>
    /// Before the station switches to another app: a Pause still wanted for the old app is carried out now, checked and
    /// retried once (<see cref="RunGoalNow"/>, at most <see cref="SwitchPauseMaxMs"/>), then the goal is forgotten: the new app
    /// has had no command yet.
    /// </summary>
    private void FinishBeforeSwitch()
    {
        if (_goal.Goal is bool want)
        {
            int id = _goal.GoalId;
            if (!want) RunGoalNow(_clock.ElapsedMilliseconds + SwitchPauseMaxMs);
            _goal.Clear();
            Settled(id);
        }
        _goal.Forget();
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

    /// <summary>One media session of the app, as the choice below sees it.</summary>
    public readonly record struct SessionRef(bool Playing, bool IsBound);

    /// <summary>
    /// Which of the app's media sessions to follow (index, or -1 for none). A browser has one session per tab / web
    /// app, often with the SAME app id, so: stay on the session already bound while it plays or while nothing else
    /// plays; switch only when another session plays and ours doesn't; with no bound session take a playing one,
    /// else the first.
    /// </summary>
    public static int ChooseSession(IReadOnlyList<SessionRef> sessions)
    {
        int bound = -1, firstPlaying = -1;
        for (int i = 0; i < sessions.Count; i++)
        {
            if (sessions[i].IsBound && bound < 0) bound = i;
            if (sessions[i].Playing && firstPlaying < 0) firstPlaying = i;
        }
        if (bound >= 0 && (sessions[bound].Playing || firstPlaying < 0)) return bound;
        if (firstPlaying >= 0) return firstPlaying;
        return sessions.Count > 0 ? 0 : -1;
    }

    /// <summary>
    /// Finds the app's media session: of the sessions whose app id contains one of AppMatch, see ChooseSession.
    /// The session we are bound to is recognised by the session object itself (same IUnknown), else by same id + same title.
    /// </summary>
    private void Rebind()
    {
        if (!EnsureManager()) return;

        IntPtr vector = IntPtr.Zero;
        var cands = new List<IntPtr>();
        var candIds = new List<string>();
        var refs = new List<SessionRef>();
        var seen = new List<string>();
        var matches = _appMatch;
        int chosen = -1;
        try
        {
            IntPtr boundIdentity = WinRt.Identity(_session);
            WinRt.Check(WinRt.GetPtr(_manager, WinRt.Manager_GetSessions, out vector), "GetSessions");
            WinRt.Check(WinRt.GetInt(vector, WinRt.Vector_Size, out int count), "Sessions.Size");
            bool anyBound = false;
            for (uint i = 0; i < (uint)count; i++)
            {
                if (WinRt.GetAt(vector, i, out var s) < 0 || s == IntPtr.Zero) continue;
                string id = WinRt.GetString(s, WinRt.Session_SourceAppUserModelId);
                seen.Add(id);
                if (!matches.Any(m => id.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0)) { WinRt.Release(ref s); continue; }
                bool bound = boundIdentity != IntPtr.Zero && WinRt.Identity(s) == boundIdentity;
                anyBound |= bound;
                cands.Add(s);
                candIds.Add(id);
                refs.Add(new SessionRef(SessionPlaying(s), bound));
            }
            // The session object may be a new wrapper each time: then the same id and the same song name mean "ours".
            if (!anyBound && _session != IntPtr.Zero && _sessionId.Length > 0 && Title.Length > 0)
                for (int i = 0; i < cands.Count; i++)
                    if (candIds[i] == _sessionId && TitleOf(cands[i]) == Title) { refs[i] = refs[i] with { IsBound = true }; break; }

            chosen = ChooseSession(refs);
            if (chosen >= 0 && !refs[chosen].IsBound && refs.Any(r => r.IsBound) && candIds[chosen] == _sessionId)
                _verbose($"Song info: following the {candIds[chosen]} session that is playing now.");
        }
        catch (Exception e)
        {
            _log("Media session rebind failed: " + e.Message);
            foreach (var c in cands) { var p = c; WinRt.Release(ref p); }
            return;
        }
        finally { WinRt.Release(ref vector); }
        SeenSessionIds = seen.ToArray();

        IntPtr found = IntPtr.Zero;
        string foundId = "";
        for (int i = 0; i < cands.Count; i++)
        {
            var c = cands[i];
            if (i == chosen) { found = c; foundId = candIds[i]; }
            else WinRt.Release(ref c);
        }

        // Always take the fresh session object (an app restart replaces it even with the same id).
        WinRt.Release(ref _session);
        _session = found;
        _hasSession = found != IntPtr.Zero;

        if (found != IntPtr.Zero)
        {
            if (foundId != _sessionId) _log($"Song info + controls: connected to {AppName()} ({foundId}).");
            _sessionId = foundId;
            _warnedNoSession = false;
        }
        else
        {
            if (_sessionId.Length > 0 || !_warnedNoSession)
                _log($"{AppName()} has no media session yet (song info appears once it is open and has played something).");
            _sessionId = "";
            _warnedNoSession = true;
            Set("", "", false);
        }
    }

    private static string TitleOf(IntPtr session)
    {
        IntPtr props = IntPtr.Zero;
        try
        {
            var op = WinRt.StartAndWait(session, WinRt.Session_TryGetMediaPropertiesAsync, CallTimeoutMs, "TryGetMediaPropertiesAsync");
            props = WinRt.ResultPtr(ref op);
            return props != IntPtr.Zero ? WinRt.GetString(props, WinRt.Props_Title) : "";
        }
        catch { return ""; }
        finally { WinRt.Release(ref props); }
    }

    private static bool SessionPlaying(IntPtr session) => SessionRead(session) == PlayGoal.Read.Playing;

    /// <summary>The session's playback status: playing, paused (Paused or Stopped), or unclear (Changing, Opened, Closed, unreadable).</summary>
    private static PlayGoal.Read SessionRead(IntPtr session)
    {
        IntPtr info = IntPtr.Zero;
        try
        {
            if (WinRt.GetPtr(session, WinRt.Session_GetPlaybackInfo, out info) < 0 || info == IntPtr.Zero ||
                WinRt.GetInt(info, WinRt.Info_PlaybackStatus, out int status) < 0) return PlayGoal.Read.Unclear;
            return status == WinRt.PlaybackStatus_Playing ? PlayGoal.Read.Playing
                 : status is WinRt.PlaybackStatus_Paused or WinRt.PlaybackStatus_Stopped ? PlayGoal.Read.Paused
                 : PlayGoal.Read.Unclear;
        }
        catch { return PlayGoal.Read.Unclear; }
        finally { WinRt.Release(ref info); }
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
            if (WinRt.GetPtr(_session, WinRt.Session_GetPlaybackInfo, out info) >= 0 && info != IntPtr.Zero)
            {
                if (WinRt.GetInt(info, WinRt.Info_PlaybackStatus, out int status) >= 0)
                    playing = status == WinRt.PlaybackStatus_Playing;
                if (ReadControls(info, out bool next, out bool previous)) { _nextEnabled = next; _previousEnabled = previous; _controlsKnown = true; }
            }

            Set(title, artist, playing);
            _warnedFetch = false;
            CheckSkipResult();
        }
        catch (Exception e)
        {
            // Session vanished (app closed); the next rebind picks up the new state.
            if (!_warnedFetch) { _warnedFetch = true; _log("Song info fetch failed: " + e.Message); }
            _nextRebind = 0;
        }
        finally
        {
            WinRt.Release(ref props);
            WinRt.Release(ref info);
        }
    }

    /// <summary>PlaybackInfo.Controls: which buttons the app offers in Windows' media controls right now.</summary>
    private static bool ReadControls(IntPtr info, out bool next, out bool previous)
    {
        next = previous = true;
        IntPtr controls = IntPtr.Zero;
        try
        {
            return WinRt.GetPtr(info, WinRt.Info_Controls, out controls) >= 0 && controls != IntPtr.Zero &&
                   WinRt.GetBool(controls, WinRt.Controls_IsNextEnabled, out next) >= 0 &&
                   WinRt.GetBool(controls, WinRt.Controls_IsPreviousEnabled, out previous) >= 0;
        }
        catch { return false; }
        finally { WinRt.Release(ref controls); }
    }

    private void RaiseSkipNote() => Interlocked.Increment(ref _skipNoteVersion);

    /// <summary>Next was sent: if the song hasn't changed after SkipWaitMs, the app ignored it.</summary>
    private void CheckSkipResult()
    {
        if (_skipDeadline == 0) return;
        if (SkipKey(Title, Artist) != _skipTitleKey) { _skipDeadline = 0; return; } // the song changed: it worked
        if (_clock.ElapsedMilliseconds < _skipDeadline) return;
        _skipDeadline = 0;
        _log($"{AppName()} ignored '{_skipWhat}': the song did not change within {SkipWaitMs / 1000} s.");
        RaiseSkipNote();
    }

    private static string SkipKey(string title, string artist) => artist + "\n" + title;

    /// <summary>
    /// Whether a skip the app accepted is watched for "ignored, the song didn't change" (pure, offline-checked): only
    /// Next (Previous restarts the song in many apps, so an unchanged song proves nothing), and only when the app
    /// reported a song when it was sent (with no title and no artist a change can't be seen).
    /// </summary>
    public static bool WatchSkip(bool next, string title, string artist) => next && (title.Length > 0 || artist.Length > 0);

    private void DoCommand(string what, int slot)
    {
        if (_session == IntPtr.Zero) Rebind();
        if (_session == IntPtr.Zero)
        {
            _log($"Media '{what}' ignored: {AppName()} has no media session (is it open?)");
            return;
        }
        bool skip = slot == WinRt.Session_TrySkipNextAsync || slot == WinRt.Session_TrySkipPreviousAsync;
        try
        {
            if (skip && !ControlOffered(slot == WinRt.Session_TrySkipNextAsync))
            {
                _log($"{AppName()} can't skip (its media controls have no {(slot == WinRt.Session_TrySkipNextAsync ? "Next" : "Previous")}).");
                RaiseSkipNote();
                return;
            }
            var op = WinRt.StartAndWait(_session, slot, CallTimeoutMs, what);
            if (!WinRt.ResultBool(ref op))
            {
                _log($"{AppName()} refused media command '{what}'.");
                if (skip) RaiseSkipNote();
            }
            else if (skip && WatchSkip(slot == WinRt.Session_TrySkipNextAsync, Title, Artist))
            {
                _skipWhat = what;
                _skipTitleKey = SkipKey(Title, Artist);
                _skipDeadline = _clock.ElapsedMilliseconds + SkipWaitMs;
            }
            else if (skip) _skipDeadline = 0; // a later Previous (or a skip with no song info) ends the watch on an earlier Next
        }
        catch (Exception e)
        {
            _log($"Media command '{what}' failed: {e.Message}");
            _nextRebind = 0;
        }
    }

    /// <summary>Reads the controls fresh (the answer can change between polls); true when unreadable (then just try).</summary>
    private bool ControlOffered(bool next)
    {
        IntPtr info = IntPtr.Zero;
        try
        {
            if (WinRt.GetPtr(_session, WinRt.Session_GetPlaybackInfo, out info) < 0 || info == IntPtr.Zero) return true;
            if (!ReadControls(info, out bool n, out bool p)) return true;
            _nextEnabled = n; _previousEnabled = p; _controlsKnown = true;
            return next ? n : p;
        }
        finally { WinRt.Release(ref info); }
    }

    /// <summary>The playing state just read by the play / pause goal (the song info stays as last polled).</summary>
    private void SetPlaying(bool playing)
    {
        if (_session == IntPtr.Zero) return;
        string title, artist;
        lock (_lock) { title = Title; artist = Artist; }
        Set(title, artist, playing);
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
