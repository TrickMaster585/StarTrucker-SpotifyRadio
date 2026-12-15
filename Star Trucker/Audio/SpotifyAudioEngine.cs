using System.Globalization;

namespace SpotifyRadio.Audio;

/// <summary>
/// Owns everything on the Windows side of the pipeline:
///   Spotify process tree --(per-process loopback)--> gain --> level match + limiter (<see cref="LevelMatch"/>) --> <see cref="Ring"/> --> Unity reads it.
/// While active, Spotify's Volume Mixer level is ducked to <see cref="DuckLevel"/> so it is inaudible
/// on the PC speakers, and the capture is amplified by 1/DuckLevel to restore the original level.
/// All COM work happens on a private MTA thread.
/// </summary>
public sealed class SpotifyAudioEngine : IDisposable
{
    public enum State { Idle, SpotifyNotRunning, Capturing, Error }

    private readonly ComWorker _com;
    private readonly SpotifySessionMuter _muter = new();
    private readonly string _recoveryFile;
    private readonly Action<string> _log;

    private ProcessLoopbackCapture? _capture;
    private volatile bool _wantActive;
    private long _restoreAtTick;
    private long _ignoreUntilTick;
    private volatile bool _reduckPending;
    private int _outputRate = 48000;   // what Unity plays at
    private int _captureRate = 48000;  // what we ask Windows for
    private LinearResampler? _resampler;
    private string? _lastError;
    private long _guardTrips;
    private readonly GameWindow _window = new();
    private readonly FocusTracker _focus = new();
    private const int UpkeepMs = 500;        // capture / duck upkeep (process scans, session enumeration): the 1.0.x cadence
    private const int RestoreRetryMs = 1000; // a Volume Mixer level that could not be put back is tried again this often
    private long _nextUpkeep, _nextRestoreTry;
    private bool _restoreFailing, _othersFailing;
    // Recovery file bookkeeping (its decisions: RecoveryPlan; format "volume|app", one app). _fileApp / _fileLevel: what
    // the file names (null = no file). _foreignFile: no session we track backs the file (a crash before this start, or a
    // file kept below): RecoverFromPreviousCrash puts the app it names back, right before that app is ducked and every
    // RecoverRetryMs otherwise (station off, handed back, or playing another app). _fileBack / _fileLost: the file app's
    // sessions put back / closed or given up while turned down since the file was written. _keptWhy: why a file of this
    // run was kept (said in the log once the level is back; null = a file from a previous run).
    private string? _fileApp;
    private float? _fileLevel;
    private bool _foreignFile;
    private int _fileBack, _fileLost;
    private string? _keptWhy;
    private (bool Running, int Back, bool AllRead) _lastRecovery;
    private int _steadyPasses; // recovery passes in a row that found the app's readable sessions all back (RecoveryPlan.SteadyPasses)
    private string? _recoverNote, _recoverInfoNote;
    private string? _duckError; // the last Windows audio failure while turning the app down (logged once at Info)
    private int _started;
    private bool _crashNoted, _notRunningLogged;
    private long _nextRecoverTry;
    private const int RecoverRetryMs = 3000;
    private readonly HashSet<string> _warnedDown = new(StringComparer.OrdinalIgnoreCase); // apps told "may still be turned down"
    private const long GiveUpUnreadMs = 120_000; // a playback device that can't be read: stop retrying after this long
    private long _unreadSince;
    private readonly HashSet<string> _formatsLogged = new();

    /// <summary>Name to show for a program name in log lines (set by the mod; default: the program name).</summary>
    public Func<string, string> AppName { get; set; } = p => p;
    /// <summary>Warnings (a level that may still be turned down; SELFTEST FAIL lines in the test build); default: the normal log.</summary>
    public Action<string>? Warn { get; set; }
    /// <summary>True when VerboseLog is on (selftests and debug lines only then).</summary>
    public Func<bool> Verbose { get; set; } = () => false;

    public AudioRingBuffer Ring { get; }
    /// <summary>Volume Mixer level while ducked; clamped to at most <see cref="RecoveryPlan.MaxDuckLevel"/> (-60 dB) when set.</summary>
    public float DuckLevel { get => _duckLevel; set => _duckLevel = RecoveryPlan.ClampDuckLevel(value); }
    private volatile float _duckLevel = RecoveryPlan.DefaultDuckLevel;
    public bool DuckEnabled { get; set; } = true;
    /// <summary>The Gain setting: an extra on top of the level match (1.0 = matched to the built-in stations).</summary>
    public float UserGain { get; set; } = 1f;
    /// <summary>Auto level match + limiter (row 58): brings the music to the built-in stations' -12 LUFS. Runs on the capture thread.</summary>
    internal LevelMatch LevelMatch { get; } = new();
    public int RestoreDelayMs { get; set; } = 700;
    /// <summary>
    /// True while a Pause the mod wants has not been read back as paused yet (set by the mod: SpotifyMedia.PauseNotLanded).
    /// After the station goes off the app's level stays turned down while this holds, up to <see cref="HoldDuckMaxMs"/> past
    /// <see cref="RestoreDelayMs"/>, so a Pause that has not taken yet is not heard on the PC speakers. The media goal reads
    /// the app back only after its 1 s settle, so after an ordinary radio off the level comes back about 1-1.3 s later (the
    /// app is paused by then); a Pause that waits out the settle of a Play sent just before (radio on, then off within a
    /// second) holds it about 2 s. Not covered: a Play that lands more than 1 s late after the Pause already read as taken
    /// (the mod then pauses it again, with the level already back).
    /// </summary>
    public Func<bool> HoldDuck { get; set; } = () => false;
    public int HoldDuckMaxMs { get; set; } = 3000;
    private bool _held; // the restore after this station-off was held back by HoldDuck at least once
    private const long HeldLogMs = 1600; // a held restore later than this after the station-off gets a Debug line

    public enum AfterOff { Wait, Restore, RestoreCutShort }

    /// <summary>
    /// After the station went off (pure, offline-checked): put the app's level back at <paramref name="restoreAt"/>, unless
    /// the mod's Pause has not landed yet (<paramref name="pauseNotLanded"/>): then wait for it, but at most
    /// <paramref name="holdMaxMs"/> longer (RestoreCutShort: put back anyway).
    /// </summary>
    public static AfterOff RestoreAfterOff(long now, long restoreAt, int holdMaxMs, bool pauseNotLanded) =>
        now < restoreAt ? AfterOff.Wait
        : !pauseNotLanded ? AfterOff.Restore
        : now < restoreAt + holdMaxMs ? AfterOff.Wait
        : AfterOff.RestoreCutShort;
    public volatile State Status = State.Idle;
    public long FramesCaptured => _capture?.FramesCaptured ?? 0;
    /// <summary>Capture sample rate override; 0 = capture at Unity's output rate (no resampling).</summary>
    public int CaptureRateOverride { get; set; }
    public int MinPrebufferMs { get; set; } = 150;
    public int DriftHeadroomMs { get; set; } = 200;
    public string CaptureFormat => _capture?.NegotiatedFormat ?? "not capturing";
    public string ResamplerInfo => _resampler is { } r ? $"resampling {r.InRate} -> {r.OutRate} Hz" : "no resampling";
    /// <summary>Packets dropped because they were louder than a ducked session can be (un-ducked Spotify session).</summary>
    public long GuardTrips => Interlocked.Read(ref _guardTrips);

    public SpotifyAudioEngine(string recoveryFile, Action<string> log)
    {
        _recoveryFile = recoveryFile;
        _log = log;
        Ring = new AudioRingBuffer(192000 * 2 * 2); // 2 s stereo even at 192 kHz
        _com = new ComWorker("SpotifyRadio.COM", e => _log("COM worker error: " + e)) { Idle = Maintain, IdleIntervalMs = 250 }; // 250 ms focus checks: focus loss is noticed within ~0.5 s; upkeep every UpkeepMs
    }

    /// <summary>
    /// Puts back a level a previous session left turned down (the recovery file). Call once, after DuckLevel, AppName,
    /// Warn and Verbose are set and before any other call: a level is told to be turned down by DuckLevel.
    /// </summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0) _com.Post(RecoverFromPreviousCrash);
    }

    /// <summary>
    /// Changes the captured app (in-game setting). The old app's Volume Mixer level is put back first, then the new app
    /// is ducked and captured if the station is playing. Safe to call any time.
    /// </summary>
    public void SwitchApp(string processName)
    {
        _com.Post(() =>
        {
            if (string.Equals(processName, SpotifyProcess.ProcessName, StringComparison.OrdinalIgnoreCase)) return;
            bool wasActive = _wantActive;
            StopCapture();
            Ring.Clear();
            LevelMatch.Reset(); // another app: its level is unknown, so the match starts again from 0 dB (safer to come up than to start too loud)
            _restoreAtTick = 0;
            if (_muter.TrackedSessions > 0)
            {
                Restore();
                _othersFailing = _muter.TrackedSessions > 0; // already logged: the retries while the station plays (RestoreOthers) go to the verbose log
            }
            string old = SpotifyProcess.ProcessName;
            SpotifyProcess.ProcessName = processName;
            Status = State.Idle;
            _notRunningLogged = false;
            Debug($"Music app changed: {AppName(old)} -> {AppName(processName)}.");
            _nextUpkeep = 0; // the new app is ducked and captured at once
            if (wasActive) Maintain();
        });
    }

    /// <summary>Called from Unity's main thread when the Spotify station starts/stops playing.</summary>
    public void SetActive(bool active, int outputSampleRate)
    {
        _com.Post(() =>
        {
            if (active) StartInternal(outputSampleRate);
            else StopInternal(immediateRestore: false);
        });
    }

    private void StartInternal(int outputRate)
    {
        _wantActive = true;
        _restoreAtTick = 0;
        _nextUpkeep = 0;
        // Started while the game is not the active window: start handed back (no duck, no capture) until it is focused.
        bool focused = _window.IsFocused();
        _focus.Reset(handedBack: !focused);
        if (!focused)
        {
            if (DuckEnabled) _log($"Game window not focused: {App} keeps playing on your PC speakers until you go back to the game.");
            else Debug($"Game window not focused: the radio plays {App} once you go back to the game.");
        }
        _outputRate = outputRate;
        _captureRate = CaptureRateOverride > 0 ? CaptureRateOverride : outputRate;
        Interlocked.Exchange(ref _guardTrips, 0);
        Ring.Configure(outputRate, 2, MinPrebufferMs, DriftHeadroomMs);
        Maintain();
    }

    private void StopInternal(bool immediateRestore)
    {
        _wantActive = false;
        _focus.Reset();
        StopCapture();
        Ring.Clear();
        Status = State.Idle;
        if (_muter.TrackedSessions > 0)
        {
            // Give the "pause" media command a moment to land before turning Spotify back up.
            if (immediateRestore) Restore();
            else { _restoreAtTick = Environment.TickCount64 + RestoreDelayMs; _held = false; }
        }
    }

    /// <summary>Runs on the COM thread every ~250 ms and after every state change.</summary>
    private void Maintain()
    {
        long now = Environment.TickCount64;
        if (!_wantActive)
        {
            if (_restoreAtTick != 0)
            {
                var after = now < _restoreAtTick ? AfterOff.Wait : RestoreAfterOff(now, _restoreAtTick, HoldDuckMaxMs, HoldDuck());
                if (after == AfterOff.Wait)
                {
                    if (now >= _restoreAtTick) _held = true; // the mod's Pause hasn't taken yet: stay turned down (bounded)
                    return;
                }
                long heldMs = now - _restoreAtTick + RestoreDelayMs; // since the station went off
                if (after == AfterOff.RestoreCutShort || (_held && heldMs > HeldLogMs)) // an ordinary radio off (about 1-1.3 s) is not worth a line
                    Debug(after == AfterOff.Restore
                        ? $"Volume Mixer level of {App} put back {heldMs / 1000.0:F1} s after the station went off, once the mod's Pause had taken."
                        : $"Volume Mixer level of {App} put back {heldMs / 1000.0:F1} s after the station went off: the mod's Pause had still not taken.");
                _held = false;
                _restoreAtTick = 0;
                Restore();
            }
            else RetryRestore(now);
            RetryRecovery(now);
            return;
        }

        // Focus hand-back (rows 30, 38): while the game window is not the active one, the app plays on the PC speakers.
        switch (_focus.Next(_window.IsFocused()))
        {
            case FocusTracker.Step.HandBack: HandBack(); return;
            case FocusTracker.Step.StayHandedBack: RetryRestore(now); RetryRecovery(now); return;
            case FocusTracker.Step.TakeOver: TakeOver(); return;
        }
        RestoreOthers(now);
        // A kept file for another app (or with ducking off) is retried here; one for the app being ducked, by Duck.
        if (!DuckEnabled || !SameApp(_fileApp, SpotifyProcess.ProcessName)) RetryRecovery(now);
        if (now >= _nextUpkeep) KeepCapturing(); // the heavy upkeep keeps the 500 ms cadence; focus is read every tick
    }

    /// <summary>
    /// While a recovery file no tracked session backs is kept (<see cref="_foreignFile"/>), the app it names is put back
    /// every RecoverRetryMs (or at once with <paramref name="force"/>), so it is not left at -80 dB on the PC while the
    /// station is off, handed back or playing another app. Cheap: a process lookup, and that app's sessions if it runs.
    /// </summary>
    private void RetryRecovery(long now, bool force = false)
    {
        if (!_foreignFile || (!force && now < _nextRecoverTry)) return;
        _nextRecoverTry = now + RecoverRetryMs;
        RecoverFromPreviousCrash();
    }

    private static bool SameApp(string? a, string? b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Station off or handed back: a level that could not be put back is tried again every RestoreRetryMs.</summary>
    private void RetryRestore(long now)
    {
        if (_muter.TrackedSessions == 0 || now < _nextRestoreTry) return;
        Restore();
    }

    /// <summary>
    /// Station on: the sessions of an app switched away from whose level could not be put back yet are tried again
    /// every RestoreRetryMs (they are not ours to keep ducked); the current app's sessions stay ducked.
    /// </summary>
    private void RestoreOthers(long now)
    {
        if (now < _nextRestoreTry || _muter.TrackedOtherThan(SpotifyProcess.ProcessName) == 0) return;
        RestorePass(SpotifyProcess.ProcessName, log: true);
    }

    /// <summary>Station on and the game focused: the app is ducked and its capture runs.</summary>
    private void KeepCapturing()
    {
        _nextUpkeep = Environment.TickCount64 + UpkeepMs;
        var pids = SpotifyProcess.GetAllPids();
        int? main = SpotifyProcess.GetMainPid();
        if (main == null)
        {
            if (!_notRunningLogged) _log($"{App} is not running; waiting for it."); // once until it runs (not after every alt-tab)
            _notRunningLogged = true;
            StopCapture();
            Status = State.SpotifyNotRunning;
            return;
        }
        _notRunningLogged = false;

        // Duck BEFORE (re)starting capture so the amplified signal never contains full-volume audio.
        bool ducked = !DuckEnabled || TryDuck(pids);
        _reduckPending = false;
        if (!ducked) return; // Windows audio failed: no capture (re)start of a level not turned down; tried again next upkeep

        if (_capture == null || !_capture.IsRunning || _capture.ProcessId != main.Value || _capture.SampleRate != _captureRate)
        {
            if (_capture?.Error is { } err && err.Message != _lastError)
            {
                _lastError = err.Message;
                _log("Capture stopped with error: " + err.Message + " — restarting.");
            }
            StopCapture();
            _resampler = _captureRate != _outputRate ? new LinearResampler(_captureRate, _outputRate, 2) : null;
            _capture = new ProcessLoopbackCapture(main.Value, includeProcessTree: true, _captureRate);
            _capture.DataAvailable += OnCaptured;
            LevelMatch.Restart(); // a new capture run: no filter / limiter history from the last one (the gain is kept)
            _ignoreUntilTick = Environment.TickCount64 + 150;
            _capture.Start();
            _capture.Started.Wait(3000);
            if (_capture.Error != null)
            {
                Status = State.Error;
                if (_capture.Error.Message != _lastError) _log($"Could not start {App} capture: " + _capture.Error.Message);
                _lastError = _capture.Error.Message;
                return;
            }
            // Once per app and format at Info; the repeats (every take-over after an alt-tab) only in the verbose log.
            string line = $"Capture format: {_capture.NegotiatedFormat} ({App}: {SpotifyProcess.ProcessName} pid {main.Value} + children) -> Unity {_outputRate} Hz stereo, {ResamplerInfo}; " +
                          $"duck {(DuckEnabled ? $"{DuckLevel} ({20 * Math.Log10(DuckLevel):F0} dB on speakers)" : "off")}";
            if (_formatsLogged.Add($"{SpotifyProcess.ProcessName}|{_capture.NegotiatedFormat}|{_outputRate}|{ResamplerInfo}")) _log(line);
            else Debug(line);
        }
        Status = State.Capturing;
    }

    private void OnCaptured(ReadOnlySpan<float> data)
    {
        if (!_wantActive || _focus.HandedBack || Environment.TickCount64 < _ignoreUntilTick) return;

        float restore = 1f;
        if (DuckEnabled)
        {
            // A correctly ducked session can never produce samples above ~DuckLevel. Anything louder means
            // a new/un-ducked Spotify session (or the user moved its slider): drop it and re-duck at once.
            float peak = 0;
            foreach (float s in data) { float a = Math.Abs(s); if (a > peak) peak = a; }
            if (peak > DuckLevel * 2f)
            {
                _ignoreUntilTick = Environment.TickCount64 + 100;
                Interlocked.Increment(ref _guardTrips);
                if (!_reduckPending)
                {
                    _reduckPending = true;
                    _com.Post(() => { if (_wantActive && !_focus.HandedBack) TryDuck(SpotifyProcess.GetAllPids()); _reduckPending = false; });
                }
                return;
            }
            restore = 1f / DuckLevel; // the capture with the duck undone = the app's own level (the level match measures this)
        }
        var r = _resampler;
        var samples = r != null ? r.Process(data) : data;
        // Level match on: our gain, the Gain setting and the limiter (never over -1 dBFS, so the buffer never clamps).
        // Off (LevelMatch = false): the app's own level times Gain, as before 1.1.0.
        Ring.Write(LevelMatch.Process(samples, _outputRate, restore, UserGain), 1f);
    }

    /// <summary>
    /// <see cref="Duck"/>, where a Windows audio failure (the playback devices could not be listed at all) is logged once
    /// at Info and its repeats only in the verbose log, instead of escaping to the COM worker every upkeep.
    /// </summary>
    private bool TryDuck(HashSet<int> pids)
    {
        try { Duck(pids); _duckError = null; return true; }
        catch (Exception e)
        {
            string msg = $"Could not turn {App} down in the Volume Mixer: Windows audio failed ({e.Message}); trying again.";
            if (_duckError == null) _log(msg); else Debug(msg);
            _duckError = e.Message;
            return false;
        }
    }

    private void Duck(HashSet<int> pids)
    {
        _restoreFailing = false; // ducked again: a later restore failure is news (logged at Info again)
        string app = SpotifyProcess.ProcessName;
        // A kept recovery file for this app (a crash before this start, or a level not known to be back): put the app
        // back to the file's level first. DuckAll never remembers a level that reads as turned down as the app's own.
        if (SameApp(_fileApp, app)) RetryRecovery(Environment.TickCount64, force: true);
        _muter.ClearUnconfirmed(app); // its sessions are ours to keep ducked again: an old "could not be read" mark is stale
        bool hadCurrent = _muter.TrackedFor(app) > 0;
        _muter.DuckAll(pids, DuckLevel, app, SameApp(_fileApp, app) ? _fileLevel : null);
        // The file follows the app being ducked now (format "volume|app", one app): written when it is first ducked, and
        // rewritten if the file still names another app. That app's level is then no longer put back after a crash: one
        // last try first, and if it is still not known to be back the player is told once.
        if (_muter.TrackedFor(app) > 0 && (!hadCurrent || !SameApp(_fileApp, app)))
        {
            if (_foreignFile && !SameApp(_fileApp, app)) RecoverFromPreviousCrash();
            var plan = RecoveryPlan.Decide(FileSituation(app));
            if (plan.WarnFileApp && _fileApp != null) WarnStillDown(_fileApp);
            WriteRecoveryFile();
        }
    }

    /// <summary>The recovery file's situation now, for <see cref="RecoveryPlan.Decide"/>.</summary>
    private RecoveryPlan.Situation FileSituation(string? duckingApp)
    {
        string? f = _fileApp;
        if (f == null) return new(null, false, 0, true, 0, 0, duckingApp);
        if (_foreignFile) return new(f, _lastRecovery.Running, _lastRecovery.Back, _lastRecovery.AllRead, 0, 0, duckingApp);
        bool running = duckingApp != null || SpotifyProcess.GetAllPids(f).Count > 0; // only read when it decides a log line
        return new(f, running, _fileBack, true, _fileLost, _muter.TrackedFor(f), duckingApp);
    }

    private void WarnStillDown(string app)
    {
        if (_warnedDown.Add(app)) (Warn ?? _log)($"{AppName(app)}'s Volume Mixer level may still be turned down; check it in the Windows Volume Mixer.");
    }

    /// <summary>
    /// Puts back every level we turned down. Sessions whose restore failed stay tracked and are tried again (RetryRestore);
    /// the recovery file is deleted only when all are back. Returns the error, if the restore threw.
    /// </summary>
    private string? Restore(bool log = true) => RestorePass(null, log);

    /// <summary>
    /// One restore pass: every tracked session, or (<paramref name="keepApp"/> set, station on) those of other apps only.
    /// A session on a playback device that could not be read stays tracked; after GiveUpUnreadMs, or once its app has
    /// closed, it is dropped and the recovery file kept (RecoveryPlan), so RecoverFromPreviousCrash puts the level back later.
    /// </summary>
    private string? RestorePass(string? keepApp, bool log)
    {
        string who = Names(_muter.TrackedApps(keepApp));
        ref bool failing = ref (keepApp == null ? ref _restoreFailing : ref _othersFailing);
        if (!failing) _unreadSince = 0; // a new restore round: the 2-minute give-up counts from this round
        string? error = null;
        try { _muter.RestoreAll(keepApp); }
        catch (Exception e) { error = e.Message; }
        _fileBack += _muter.LastSetFor(_fileApp);
        _fileLost += _muter.LastGoneFor(_fileApp);
        foreach (var (app, n) in _muter.LastGone) ClosedWhileDown(app, n);
        bool gaveUp = GiveUpOnUnread(keepApp);
        int left = keepApp == null ? _muter.TrackedSessions : _muter.TrackedOtherThan(keepApp);
        if (left == 0)
        {
            _nextRestoreTry = 0;
            if (_muter.TrackedSessions == 0 && _fileApp != null && !_foreignFile)
            {
                // Deleted only when the file's app is known to be back; else kept and put back by RecoverFromPreviousCrash.
                if (RecoveryPlan.Decide(FileSituation(null)).File == RecoveryPlan.FileStep.Delete) DeleteRecoveryFile();
                else
                {
                    _foreignFile = true;
                    _lastRecovery = default;
                    _keptWhy ??= "it was not known to be back";
                    _nextRecoverTry = Environment.TickCount64 + RecoverRetryMs;
                }
            }
            var back = _muter.LastSet.Keys.ToList(); // "Restored" only for levels actually set back in this pass
            foreach (var a in back) _warnedDown.Remove(a);
            if (!gaveUp && (log || failing) && back.Count > 0) _log($"Restored {Names(back)}'s Volume Mixer level.");
            failing = false;
        }
        else
        {
            // A failed restore keeps the file: a crash meanwhile still puts the level back on the next start.
            _nextRestoreTry = Environment.TickCount64 + RestoreRetryMs;
            int unread = _muter.UnconfirmedCount(keepApp);
            string msg = $"Could not restore {who}'s Volume Mixer level yet ({left} audio session(s)" +
                         $"{(unread > 0 ? $", {unread} on a playback device that could not be read" : "")}{(error != null ? $": {error}" : "")}); trying again.";
            if (log && !failing) _log(msg); else Debug(msg);
            failing = true;
        }
        return error;
    }

    /// <summary>
    /// Sessions of <paramref name="app"/> that closed in the last restore pass before their level was put back (S1): Windows
    /// keeps that level for the app's next sessions. The file app's count already went into _fileLost (the file is kept and
    /// the app put back when it plays again); for another app the file can't hold it, so the player is told.
    /// </summary>
    private void ClosedWhileDown(string app, int n)
    {
        if (_muter.LastSetFor(app) > 0) { Debug($"{n} of {AppName(app)}'s audio session(s) closed while turned down; its other sessions were put back."); return; }
        if (!SameApp(app, _fileApp)) { WarnStillDown(app); return; }
        if (SpotifyProcess.GetAllPids(app).Count == 0)
        {
            _keptWhy = "it had closed while turned down";
            _log($"{AppName(app)} closed while turned down; its Volume Mixer level is put back when it plays again.");
        }
        else
        {
            _keptWhy = "its audio restarted while turned down";
            Debug($"{n} of {AppName(app)}'s audio session(s) closed while turned down (its audio restarted); its Volume Mixer level is put back in a moment.");
        }
    }

    /// <summary>
    /// Sessions kept only because their playback device could not be read are dropped after GiveUpUnreadMs, or at once when
    /// their app has no process left; the recovery file is kept if it names that app. Only the sessions being restored:
    /// never those of <paramref name="except"/> (the app the station is ducking now). Returns true if any were dropped.
    /// </summary>
    private bool GiveUpOnUnread(string? except)
    {
        if (_muter.UnconfirmedCount(except) == 0) { _unreadSince = 0; return false; }
        long now = Environment.TickCount64;
        if (_unreadSince == 0) _unreadSince = now;
        bool timeUp = now - _unreadSince >= GiveUpUnreadMs;
        bool any = false;
        foreach (string app in _muter.UnconfirmedApps(except))
        {
            if (!timeUp && SpotifyProcess.GetAllPids(app).Count > 0) continue;
            int n = _muter.ForgetUnconfirmed(app);
            if (n == 0) continue;
            any = true;
            bool named = SameApp(_fileApp, app);
            if (named) { _fileLost += n; _keptWhy = "it could not be checked earlier on every playback device"; }
            else _warnedDown.Add(app); // told below: no second warning for it
            _log($"Could not read {AppName(app)}'s audio on every playback device {(timeUp ? "for 2 minutes" : "before it closed")} ({n} audio session(s)), " +
                 $"so its Volume Mixer level may still be turned down there. " +
                 (named ? $"The mod keeps trying to put it back while the game runs; if {AppName(app)} stays quiet, turn it up in the Windows Volume Mixer."
                        : $"If {AppName(app)} is quiet, turn it up in the Windows Volume Mixer."));
        }
        if (timeUp || _muter.UnconfirmedCount(except) == 0) _unreadSince = 0;
        return any;
    }

    private string Names(List<string> apps) => apps.Count == 0 ? App : string.Join(" and ", apps.Select(AppName));

    private void StopCapture()
    {
        if (_capture == null) return;
        _capture.DataAvailable -= OnCaptured;
        _capture.Stop();
        _capture = null;
    }

    // --- focus hand-back (rows 30, 38): the game window lost focus -> the app plays on the PC speakers ---
    // The recovery file follows the duck: Restore deletes it (a crash while handed back leaves the level normal),
    // and the take-over's Duck writes it again with the level Windows reports then (a crash while ducked restores it).

    private string App => AppName(SpotifyProcess.ProcessName);

#if SELFTESTS
    /// <summary>The game window lost focus and the app is handed back to the PC speakers (the radio is silent on purpose). SELFTEST radio-back-on only.</summary>
    public bool HandedBack => _focus.HandedBack;
#endif

    private void HandBack()
    {
        var cap = _capture;
        var before = new Dictionary<string, SpotifySessionMuter.OriginalState>(_muter.Originals);
        // Capture stops BEFORE the level goes back up, or full-level audio would be captured and amplified 1/DuckLevel times.
        StopCapture();
        Ring.Clear();
        _restoreAtTick = 0;
        string? error = before.Count > 0 ? Restore(log: false) : null;
        string app = SpotifyProcess.ProcessName;
        bool stillDown = _muter.TrackedFor(app) > 0;
        bool setBack = before.Count > 0 && !stillDown && _muter.LastSetFor(app) > 0 && _muter.LastGoneFor(app) == 0;
        if (Status != State.SpotifyNotRunning) Status = State.Idle; // "not running" stays (display, and no repeat of its log line)
        if (!DuckEnabled)
        {
            // Ducking off: the app never stopped playing on the PC speakers; only the radio stops.
            if (cap != null) Debug($"Game window lost focus: the radio stops playing {App} until you go back to the game.");
        }
        else if (cap != null || before.Count > 0)
            _log($"Game window lost focus: {App} plays on your PC speakers again" +
                 $"{(stillDown ? " (could not restore its Volume Mixer level yet; trying again)" : setBack ? " (Volume Mixer level restored)" : "")}.");
#if SELFTESTS
        if (Verbose()) CheckHandBack(before, cap, error); // selftests only with VerboseLog on
#endif
    }

    /// <summary>The game is focused again: the normal path (duck first, then capture); the test build then checks it with Windows.</summary>
    private void TakeOver()
    {
        _restoreFailing = false; // a restore failure after this hand-over is news (logged at Info again)
        KeepCapturing();
        if (Status == State.Capturing) _log($"Game window focused: {App} plays on the radio again.");
#if SELFTESTS
        if (Verbose()) CheckTakeOver(); // selftests only with VerboseLog on
#endif
    }

#if SELFTESTS
    private const string HandBackKey = "focus-handback", TakeOverKey = "focus-takeover";

    /// <summary>SELFTEST focus-handback: Windows reads the app back at its level from before ducking, and the capture has stopped.</summary>
    private void CheckHandBack(Dictionary<string, SpotifySessionMuter.OriginalState> before, ProcessLoopbackCapture? cap, string? error)
    {
        if (before.Count == 0)
        {
            Debug($"Selftest '{HandBackKey}': no verdict ({(DuckEnabled ? $"{App}'s Volume Mixer level had not been turned down" : "DuckSpotifyOnPC is off")}).");
            return;
        }
        var now = SpotifySessionMuter.ReadLevels(SpotifyProcess.GetAllPids());
        var bad = new List<string>();
        int same = 0;
        foreach (var (id, was) in before)
        {
            if (!now.TryGetValue(id, out var reads)) continue; // that audio session closed meanwhile
            if (Math.Abs(reads.Volume - was.Volume) <= 0.005f && reads.Muted == was.Muted) same++;
            else bad.Add($"a session reads {Level(reads)} (before ducking: {Level(was)})");
        }
        if (cap != null && cap.IsRunning) bad.Add("the capture is still running");
        if (error != null) bad.Add("restoring the level failed: " + error);
        else if (_muter.TrackedFor(SpotifyProcess.ProcessName) is > 0 and var n) bad.Add($"restoring the level failed for {n} audio session(s)");
        if (bad.Count > 0)
            Fail(HandBackKey, $"game window lost focus, but for {App} {string.Join("; ", bad)}.");
        else if (same == 0)
            Debug($"Selftest '{HandBackKey}': no verdict ({App}'s audio sessions closed before they could be read back).");
        else
            Pass(HandBackKey, $"game window lost focus: Windows reads {App}'s {same} audio session(s) back at the level from before ducking " +
                              $"({string.Join(", ", before.Values.Select(Level).Distinct())}) and the capture is stopped, so it plays on the PC speakers only.");
    }

    /// <summary>SELFTEST focus-takeover: Windows reads the app back as ducked, and the capture runs again.</summary>
    private void CheckTakeOver()
    {
        if (Status == State.SpotifyNotRunning) { Debug($"Selftest '{TakeOverKey}': no verdict ({App} is not running)."); return; }
        if (!DuckEnabled) { Debug($"Selftest '{TakeOverKey}': no verdict (DuckSpotifyOnPC is off)."); return; }
        var now = SpotifySessionMuter.ReadLevels(SpotifyProcess.GetAllPids());
        var bad = new List<string>();
        var want = new SpotifySessionMuter.OriginalState(DuckLevel, false);
        foreach (var s in now.Values)
            if (s.Muted || Math.Abs(s.Volume - DuckLevel) > DuckLevel * 0.05f + 1e-6f)
                bad.Add($"a session reads {Level(s)}, not ducked to {Level(want)}");
        var cap = _capture;
        if (cap == null || !cap.IsRunning) bad.Add($"the capture is not running ({cap?.Error?.Message ?? Status.ToString()})");
        if (bad.Count > 0)
            Fail(TakeOverKey, $"game window focused again, but for {App} {string.Join("; ", bad)}.");
        else if (now.Count == 0)
            Debug($"Selftest '{TakeOverKey}': no verdict ({App} has no audio session yet).");
        else
            Pass(TakeOverKey, $"game window focused again: Windows reads {App}'s {now.Count} audio session(s) ducked to {Level(want)} " +
                              $"({20 * Math.Log10(DuckLevel):F0} dB, not heard on the PC speakers) and the capture runs (pid {cap!.ProcessId}), so it plays on the radio only.");
    }

    private static string Level(SpotifySessionMuter.OriginalState s) =>
        $"{s.Volume * 100f:0.###}%{(s.Muted ? " (muted)" : "")}";

    private void Pass(string key, string msg) => _log($"SELFTEST PASS {key}: {msg}");
    private void Fail(string key, string msg) => (Warn ?? _log)($"SELFTEST FAIL {key}: {msg}");
#endif

    private void Debug(string msg) { if (Verbose()) _log("[verbose] " + msg); }

    // --- crash recovery: if the game died while Spotify was ducked, put Spotify's volume back next launch ---

    /// <summary>Writes "volume|app" for the app being ducked now (format unchanged since 1.1.0: one app per file).</summary>
    private void WriteRecoveryFile()
    {
        string app = SpotifyProcess.ProcessName;
        float vol = _muter.OriginalsOf(app).Select(o => o.Volume).DefaultIfEmpty(1f).Max();
        ResetFileState(app, vol); // also on failure: tried once per app, not every upkeep
        try { File.WriteAllText(_recoveryFile, vol.ToString(CultureInfo.InvariantCulture) + "|" + app); }
        catch (Exception e) { _log("Could not write recovery file: " + e.Message); }
    }

    private void DeleteRecoveryFile()
    {
        ResetFileState(null, null);
        try { if (File.Exists(_recoveryFile)) File.Delete(_recoveryFile); } catch { /* ignore */ }
    }

    private void ResetFileState(string? app, float? level)
    {
        _fileApp = app;
        _fileLevel = level;
        _foreignFile = false;
        _fileBack = _fileLost = 0;
        _keptWhy = null;
        _lastRecovery = default;
        _steadyPasses = 0;
        _recoverNote = _recoverInfoNote = null;
    }

    /// <summary>
    /// A recovery line that is not news is not repeated (retries every RecoverRetryMs): verbose, or once at Info. The last
    /// Info line is remembered apart from the verbose ones, so one that comes and goes is not logged again every retry.
    /// </summary>
    private void Note(string msg, bool info = false)
    {
        ref string? last = ref (info ? ref _recoverInfoNote : ref _recoverNote);
        if (msg == last) return;
        last = msg;
        if (info) _log(msg); else Debug(msg);
    }

    /// <summary>
    /// At start, and while a kept file is not backed by tracked sessions (<see cref="RetryRecovery"/>): puts the app the
    /// file names back to the file's level. The file is deleted (and success logged) only when that app's level is known
    /// to be back (<see cref="RecoveryPlan.Decide"/>: a session set back or reading back, every playback device read);
    /// otherwise it is kept and tried again: the app not running, no audio session yet, a device that could not be read.
    /// </summary>
    private void RecoverFromPreviousCrash()
    {
        string? text = null;
        try
        {
            if (File.Exists(_recoveryFile)) text = File.ReadAllText(_recoveryFile);
            else if (_keptWhy == null || _fileApp == null) { ResetFileState(null, null); return; }
            // else: a file this run kept is missing (its write failed): kept trying from the app and level it would hold
        }
        catch (Exception e)
        {
            _foreignFile = true;
            Note($"Could not read the recovery file ({e.Message}); trying again.", info: true);
            return;
        }
        float vol;
        string app;
        if (text == null) { vol = _fileLevel ?? 1f; app = _fileApp!; }
        else
        {
            // "volume|app" (1.1.0+) or just "volume" (1.0.x, always the CaptureApp of that time).
            var parts = text.Trim().Split('|', 2);
            if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out vol)) vol = 1f;
            app = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : _fileApp ?? SpotifyProcess.ProcessName;
        }
        if (!(vol >= 0f && vol <= 1f) || RecoveryPlan.ReadsDucked(vol, DuckLevel)) vol = 1f; // a file holding a turned-down level (an older build) puts back 100%
        if (!SameApp(_fileApp, app)) _steadyPasses = 0;
        _fileApp = app;
        _fileLevel = vol;
        _foreignFile = true;
        string name = AppName(app);
        bool fromCrash = _keptWhy == null; // a file from a previous run (not one kept by this run)

        var pids = SpotifyProcess.GetAllPids(app);
        (int Set, int AlreadyBack, int Failed, bool AllRead) r = default;
        if (pids.Count > 0)
        {
            try { r = _muter.ForceRestore(pids, vol, DuckLevel); }
            catch (Exception e)
            {
                _steadyPasses = 0;
                _lastRecovery = (true, 0, false);
                Note($"Could not put {name}'s Volume Mixer level back: Windows audio failed ({e.Message}); trying again.", info: true);
                return;
            }
        }
        // A playback device that can't be read keeps AllRead false for good: the app's readable sessions reading back at a
        // normal level in RecoveryPlan.SteadyPassesForBack passes in a row (nothing set, nothing failed) also counts as back.
        _steadyPasses = RecoveryPlan.SteadyPasses(_steadyPasses, r.Set, r.AlreadyBack, r.Failed);
        bool steady = _steadyPasses >= RecoveryPlan.SteadyPassesForBack;
        bool allRead = (r.AllRead && r.Failed == 0) || steady;
        _lastRecovery = (pids.Count > 0, r.Set + r.AlreadyBack, allRead);
        var plan = RecoveryPlan.Decide(new RecoveryPlan.Situation(app, pids.Count > 0, r.Set + r.AlreadyBack, allRead, 0, 0, null));
        if (plan.File == RecoveryPlan.FileStep.Delete)
        {
            string? why = _keptWhy;
            DeleteRecoveryFile();
            _warnedDown.Remove(app);
            if (r.Set == 0) Debug($"{name}'s Volume Mixer level reads back at its level already{(r.AllRead ? "" : $" ({RecoveryPlan.SteadyPassesForBack} checks in a row; a playback device could not be read)")}; recovery file removed.");
            else _log(why == null ? $"Previous session ended without restoring {name}'s volume; restored it to {vol:P0}."
                                  : $"Put {name}'s Volume Mixer level back to {vol:P0} ({why}).");
            return;
        }
        // Not while the app's readable sessions read back (the 3-pass rule may still find it back): at most once a run.
        if (fromCrash && !_crashNoted && _steadyPasses == 0)
        {
            _crashNoted = true;
            _log($"Previous session ended without restoring {name}'s volume; it goes back to {vol:P0} once {name} plays while the game runs.");
        }
        Note(pids.Count == 0 ? $"{name} is not running; its Volume Mixer level is put back to {vol:P0} when it plays."
             : r.Set + r.AlreadyBack == 0 ? $"{name} has no audio session yet; its Volume Mixer level is put back to {vol:P0} when it plays."
             : $"Could not put {name}'s Volume Mixer level back on every playback device yet ({r.Set} set, {r.AlreadyBack} already back, {r.Failed} failed, " +
               $"every device read: {r.AllRead}); trying again.");
    }

    /// <summary>Synchronous shutdown: stops capture and restores Spotify's volume immediately.</summary>
    public void Dispose()
    {
        _com.Invoke(() => StopInternal(immediateRestore: true), 3000);
        _com.Dispose();
    }
}
