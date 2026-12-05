using System.Globalization;

namespace SpotifyRadio.Audio;

/// <summary>
/// Owns everything on the Windows side of the pipeline:
///   Spotify process tree --(per-process loopback)--> gain --> <see cref="Ring"/> --> Unity reads it.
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

    public AudioRingBuffer Ring { get; }
    public float DuckLevel { get; set; } = 0.0001f;
    public bool DuckEnabled { get; set; } = true;
    public float UserGain { get; set; } = 1f;
    public int RestoreDelayMs { get; set; } = 700;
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
        _com = new ComWorker("SpotifyRadio.COM", e => _log("COM worker error: " + e)) { Idle = Maintain, IdleIntervalMs = 500 };
        _com.Post(RecoverFromPreviousCrash);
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
        _outputRate = outputRate;
        _captureRate = CaptureRateOverride > 0 ? CaptureRateOverride : outputRate;
        Interlocked.Exchange(ref _guardTrips, 0);
        Ring.Configure(outputRate, 2, MinPrebufferMs, DriftHeadroomMs);
        Maintain();
    }

    private void StopInternal(bool immediateRestore)
    {
        _wantActive = false;
        StopCapture();
        Ring.Clear();
        Status = State.Idle;
        if (_muter.TrackedSessions > 0)
        {
            // Give the "pause" media command a moment to land before turning Spotify back up.
            if (immediateRestore) Restore();
            else _restoreAtTick = Environment.TickCount64 + RestoreDelayMs;
        }
    }

    /// <summary>Runs on the COM thread every ~250 ms and after every state change.</summary>
    private void Maintain()
    {
        if (!_wantActive)
        {
            if (_restoreAtTick != 0 && Environment.TickCount64 >= _restoreAtTick)
            {
                _restoreAtTick = 0;
                Restore();
            }
            return;
        }

        var pids = SpotifyProcess.GetAllPids();
        int? main = SpotifyProcess.GetMainPid();
        if (main == null)
        {
            if (Status != State.SpotifyNotRunning) _log($"{SpotifyProcess.ProcessName} is not running; waiting for it.");
            StopCapture();
            Status = State.SpotifyNotRunning;
            return;
        }

        // Duck BEFORE (re)starting capture so the amplified signal never contains full-volume audio.
        if (DuckEnabled) Duck(pids);
        _reduckPending = false;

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
            _ignoreUntilTick = Environment.TickCount64 + 150;
            _capture.Start();
            _capture.Started.Wait(3000);
            if (_capture.Error != null)
            {
                Status = State.Error;
                if (_capture.Error.Message != _lastError) _log("Could not start Spotify capture: " + _capture.Error.Message);
                _lastError = _capture.Error.Message;
                return;
            }
            _log($"Capture format: {_capture.NegotiatedFormat} ({SpotifyProcess.ProcessName} pid {main.Value} + children) -> Unity {_outputRate} Hz stereo, {ResamplerInfo}; " +
                 $"duck {(DuckEnabled ? $"{DuckLevel} ({20 * Math.Log10(DuckLevel):F0} dB on speakers)" : "off")}");
        }
        Status = State.Capturing;
    }

    private void OnCaptured(ReadOnlySpan<float> data)
    {
        if (!_wantActive || Environment.TickCount64 < _ignoreUntilTick) return;

        float gain = UserGain;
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
                    _com.Post(() => { if (_wantActive) Duck(SpotifyProcess.GetAllPids()); _reduckPending = false; });
                }
                return;
            }
            gain /= DuckLevel;
        }
        var r = _resampler;
        Ring.Write(r != null ? r.Process(data) : data, gain);
    }

    private void Duck(HashSet<int> pids)
    {
        bool hadOriginals = _muter.TrackedSessions > 0;
        _muter.DuckAll(pids, DuckLevel);
        if (!hadOriginals && _muter.TrackedSessions > 0) WriteRecoveryFile();
    }

    private void Restore()
    {
        try { _muter.RestoreAll(SpotifyProcess.GetAllPids()); }
        finally { DeleteRecoveryFile(); }
        _log($"Restored {SpotifyProcess.ProcessName}'s Volume Mixer level.");
    }

    private void StopCapture()
    {
        if (_capture == null) return;
        _capture.DataAvailable -= OnCaptured;
        _capture.Stop();
        _capture = null;
    }

    // --- crash recovery: if the game died while Spotify was ducked, put Spotify's volume back next launch ---

    private void WriteRecoveryFile()
    {
        try
        {
            float vol = _muter.Originals.Values.Select(o => o.Volume).DefaultIfEmpty(1f).Max();
            File.WriteAllText(_recoveryFile, vol.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception e) { _log("Could not write recovery file: " + e.Message); }
    }

    private void DeleteRecoveryFile()
    {
        try { if (File.Exists(_recoveryFile)) File.Delete(_recoveryFile); } catch { /* ignore */ }
    }

    private void RecoverFromPreviousCrash()
    {
        if (!File.Exists(_recoveryFile)) return;
        if (!float.TryParse(File.ReadAllText(_recoveryFile), NumberStyles.Float, CultureInfo.InvariantCulture, out float vol)) vol = 1f;
        var pids = SpotifyProcess.GetAllPids();
        if (pids.Count == 0) return; // try again next launch
        _muter.ForceRestore(pids, vol);
        DeleteRecoveryFile();
        _log($"Previous session ended without restoring Spotify's volume; restored it to {vol:P0}.");
    }

    /// <summary>Synchronous shutdown: stops capture and restores Spotify's volume immediately.</summary>
    public void Dispose()
    {
        _com.Invoke(() => StopInternal(immediateRestore: true), 3000);
        _com.Dispose();
    }
}
