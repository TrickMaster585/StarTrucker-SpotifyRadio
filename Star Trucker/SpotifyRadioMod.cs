using HarmonyLib;
using Il2Cpp;
using Il2CppCrosstales.Radio.Model;
using Il2CppInterop.Runtime;
using MelonLoader;
using MelonLoader.Utils;
using SpotifyRadio.Audio;
using SpotifyRadio.Game;
using SpotifyRadio.Media;
using UnityEngine;
using Object = UnityEngine.Object;

[assembly: MelonInfo(typeof(SpotifyRadio.SpotifyRadioMod), "Spotify Radio", SpotifyRadio.SpotifyRadioMod.Version, "TrickMaster585")]
[assembly: MelonGame("Monster And Monster", "Star Trucker")]
[assembly: HarmonyDontPatchAll]

namespace SpotifyRadio;

public sealed class SpotifyRadioMod : MelonMod
{
    public const string Version = "1.0.0";
    internal static SpotifyRadioMod? I;

    private SpotifyAudioEngine _engine = null!;
    private SpotifyMedia _media = null!;
    private HiFi? _hifi;
    private IntPtr _wiringDumpedFor;
    private float _nextFind, _nextRegister, _nextPoll, _startRetryAt;
    private RadioStation? _pendingFakeStart;
    private float _handBackCheckAt = -1;
    private int _handBackChecks;
    private bool _pauseWasPlaying;

    internal HiFi? HiFi => _hifi != null && !_hifi.WasCollected ? _hifi : null;

    public override void OnInitializeMelon()
    {
        I = this;
        Config.Init();
        Log.Init(LoggerInstance);
        SpotifyProcess.ProcessName = Config.AppProcessName;

        string recovery = Path.Combine(MelonEnvironment.UserDataDirectory, "SpotifyRadio.restore-volume.txt");
        _engine = new SpotifyAudioEngine(recovery, msg => Log.Info(msg));
        SpotifyPlayback.Init(_engine.Ring);

        _media = new SpotifyMedia(msg => Log.Info(msg), msg => Log.Debug(msg)) { AppMatch = Config.AppProcessName };
        _ = _media.InitAsync();

        try { Il2CppInterop.Runtime.Injection.ClassInjector.RegisterTypeInIl2Cpp<SpotifyAudioFilter>(); }
        catch (Exception e) { Log.Warn("Could not register SpotifyAudioFilter (PlaybackMode=Filter unavailable): " + e.Message); }

        ApplyPatches();
    }

    private void ApplyPatches()
    {
        int ok = 0, failed = 0;
        foreach (var type in typeof(Game.Patches).GetNestedTypes(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
        {
            if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue;
            try
            {
                HarmonyInstance.CreateClassProcessor(type).Patch();
                ok++;
            }
            catch (Exception e)
            {
                failed++;
                Log.Warn($"Patch {type.Name} failed: {e.GetBaseException().Message}");
            }
        }
        if (failed == 0) Log.Info($"Spotify Radio {Version} ready: station '{Config.StationName.Value}', capturing '{Config.AppProcessName}'" +
                                  $"{(Config.PlaybackMode.Value.Trim().Equals("Filter", StringComparison.OrdinalIgnoreCase) ? ", PlaybackMode Filter" : "")}" +
                                  $"{(Log.Verbose ? $", verbose log on ({ok} patches)" : "")}.");
        else Log.Warn($"Spotify Radio {Version}: {failed} of {ok + failed} game hooks failed (game update?). Some features may not work.");
    }

    internal void SetHiFi(HiFi hifi)
    {
        _hifi = hifi;
        if (_wiringDumpedFor != hifi.Pointer)
        {
            _wiringDumpedFor = hifi.Pointer;
            Log.Debug($"HiFi found at '{HiFiDiagnostics.PathOf(hifi.transform)}'.");
            if (Log.Verbose)
                try { HiFiDiagnostics.DumpWiring(hifi); }
            catch (Exception e) { Log.Warn("Could not dump HiFi wiring: " + e.Message); }
        }
    }

    public override void OnUpdate()
    {
        float now = Time.unscaledTime;

        if ((_hifi == null || _hifi.WasCollected) && now >= _nextFind)
        {
            _nextFind = now + 2f;
            _hifi = null;
            var found = Object.FindObjectOfType(Il2CppType.Of<HiFi>());
            if (found != null) SetHiFi(found.Cast<HiFi>());
        }

        if (now >= _nextRegister)
        {
            _nextRegister = now + 2f;
            try { SpotifyStation.EnsureRegistered(); } catch { /* AudioManager not ready yet */ }
        }

        if (now >= _nextPoll)
        {
            _nextPoll = now + 2f;
            _media.Poll();
        }

        try { StationGuard.Observe("noticed by the mod", HiFi); }
        catch (Exception e) { Log.Error("Station check failed: " + e.Message); }

        try { HandlePause(); }
        catch (Exception e) { Log.Error("Pause handling failed: " + e.Message); }

        try { Reconcile(now); }
        catch (Exception e) { Log.Error("Reconcile failed: " + e); }

        if (_handBackCheckAt >= 0 && now >= _handBackCheckAt)
        {
            try { CheckHandBack(now); }
            catch (Exception e) { _handBackCheckAt = -1; Log.Warn("Hand-back check failed: " + e.Message); }
        }

        if (SpotifyPlayback.Active && _hifi != null)
        {
            try
            {
                SpotifyPlayback.Tick(_hifi);
                FakeStreamCallbacks();
                if (Log.Verbose) LogAudioStats(now);
            }
            catch (Exception e) { Log.Error("Spotify tick failed: " + e.Message); }
        }
    }

    public override void OnLateUpdate()
    {
        // After the game's Update, so our LCD text is what gets rendered this frame.
        if (!SpotifyPlayback.Active) return;
        try { HiFiTicker.Render(_media, _engine); }
        catch (Exception e)
        {
            if (Time.unscaledTime >= _nextLcdErrorLog)
            {
                _nextLcdErrorLog = Time.unscaledTime + 10f;
                Log.Error("LCD render failed: " + e);
            }
        }
    }

    private float _nextLcdErrorLog, _nextStats;
    private long _prevReads, _prevUnderruns, _prevOverruns, _prevDisplayCalls;

    private void LogAudioStats(float now)
    {
        int every = Config.AudioStatsSeconds.Value;
        if (every <= 0 || now < _nextStats) return;
        bool first = _nextStats == 0;
        float interval = first ? 0 : every;
        _nextStats = now + every;
        if (first) return;

        var r = _engine.Ring;
        long reads = r.Reads, under = r.Underruns, over = r.Overruns;
        long displayCalls = Game.Patches.HiFiDisplay_Process.Calls;
        int ch = 2;
        var src = SpotifyPlayback.Source;
        Log.Info($"Audio stats: Unity reads {(reads - _prevReads) / interval:F1}/s, last request {r.LastRequestSamples / ch} frames ({r.MsOf(r.LastRequestSamples):F0} ms), " +
                 $"max burst {r.MaxBurstSamples / ch} frames ({r.MsOf(r.MaxBurstSamples):F0} ms), cushion {r.MsOf(r.TargetSamples):F0} ms, buffered {r.MsOf(r.Count):F0} ms, " +
                 $"underruns +{under - _prevUnderruns} (total {under}), drift skips +{over - _prevOverruns} (total {over}), odd-size requests {r.OddRequests}, " +
                 $"loud-packet drops {_engine.GuardTrips} | capture {_engine.CaptureFormat}, {_engine.ResamplerInfo}, {_engine.FramesCaptured} frames | " +
                 $"mode {SpotifyPlayback.ModeName}{(SpotifyPlayback.ModeName == "Filter" ? $" (filter calls {SpotifyAudioFilter.Calls}, {SpotifyAudioFilter.LastChannels} ch)" : "")}, " +
                 $"source playing={src?.isPlaying}, HiFiDisplay.Process {(displayCalls - _prevDisplayCalls) / interval:F0}/s");
        _prevReads = reads; _prevUnderruns = under; _prevOverruns = over; _prevDisplayCalls = displayCalls;
    }

    /// <summary>
    /// The single source of truth: Spotify plays exactly when the HiFi is in Radio mode with the
    /// Spotify station selected. This works no matter which game code path changed the state.
    /// </summary>
    private void Reconcile(float now)
    {
        var hifi = _hifi;
        // Spotify only plays when YOU picked it (StationGuard), never because the game fell back to it.
        bool desired = hifi != null && !hifi.WasCollected && hifi.isActiveAndEnabled &&
                       hifi.m_mode == HiFi.HiFiMode.Radio && SpotifyStation.IsSelected() && StationGuard.SpotifyChosen;

        if (desired && !SpotifyPlayback.Active && now >= _startRetryAt)
        {
            if (!SpotifyPlayback.Start(hifi!))
            {
                _startRetryAt = now + 3f;
                return;
            }
            ApplyEngineConfig();
            _engine.SetActive(true, SpotifyPlayback.SampleRate);
            HiFiTicker.Begin(hifi!);
            _nextStats = 0; _prevReads = _prevUnderruns = _prevOverruns = 0;
            _handBackCheckAt = -1;
            if (Config.PlayWhenTunedIn.Value && !_media.IsPlaying && !PauseWatcher.InMenuPause) _media.Play();
        }
        else if (!desired && SpotifyPlayback.Active)
        {
            string why = hifi == null || hifi.WasCollected ? "HiFi gone" :
                         hifi.m_mode != HiFi.HiFiMode.Radio ? $"radio {hifi.m_mode}" :
                         $"station is now '{StationGuard.NameOf(AudioManager.GetSelectedRadioStation())}'";
            Log.Info($"'{Config.StationName.Value}' station off ({why}).");
            StopSpotify(pause: Config.PauseWhenTunedOut.Value);
            _handBackChecks = 0;
            _handBackCheckAt = now + 6f;
        }
    }

    /// <summary>
    /// Bug 3 safety net: a few seconds after handing the HiFi back, make sure the game's own station
    /// actually has sound. Logs the radio player + speaker state, and replays the station once if it's silent.
    /// </summary>
    private void CheckHandBack(float now)
    {
        var hifi = HiFi;
        if (hifi == null || hifi.m_mode != HiFi.HiFiMode.Radio || SpotifyStation.IsSelected() || SpotifyPlayback.Active)
        {
            _handBackCheckAt = -1;
            return;
        }
        if (PauseWatcher.InMenuPause || Time.timeScale == 0f)
        {
            _handBackCheckAt = now + 2f; // check once gameplay resumes
            return;
        }

        var rp = hifi.m_radioPlayer;
        var src = hifi.m_internetRadioPlayerAudioSource;
        string station = StationGuard.NameOf(AudioManager.GetSelectedRadioStation());
        bool playback = rp != null && rp.isPlayback, buffering = rp != null && rp.isBuffering, audio = rp != null && rp.isAudioPlaying;
        bool sourcePlaying = src != null && src.isPlaying;
        string state = $"station '{station}', radio player on '{rp?.Station?.Name ?? "nothing"}' (playback {playback}, buffering {buffering}, audio {audio}) | " +
                       $"speaker: {SpotifyPlayback.Describe(src)}";
        _handBackChecks++;

        bool silent = !buffering && (!playback || !sourcePlaying || src!.clip == null);
        if (!silent)
        {
            Log.Debug($"Hand-back check OK: {state}");
            _handBackCheckAt = -1;
            return;
        }
        if (_handBackChecks == 1)
        {
            Log.Warn($"Hand-back check: the game's station has no sound ({state}). Replaying it once.");
            hifi.PlayCurrentRadioStation();
            _handBackCheckAt = now + 6f;
        }
        else
        {
            Log.Warn($"Hand-back check: still no sound after replaying ({state}). Please send this log.");
            _handBackCheckAt = -1;
        }
    }

    /// <summary>Pause menu pauses Spotify; leaving it resumes only if Spotify was playing and is still the station.</summary>
    private void HandlePause()
    {
        int change = PauseWatcher.Poll();
        if (!Config.PauseOnGamePause.Value) { _pauseWasPlaying = false; return; }
        if (change > 0)
        {
            _pauseWasPlaying = SpotifyPlayback.Active && _media.IsPlaying;
            if (_pauseWasPlaying)
            {
                Log.Debug("Game paused (pause menu): pausing the music.");
                _media.Pause();
            }
            else Log.Debug($"Game paused (pause menu): Spotify {(SpotifyPlayback.Active ? "was already paused" : "station not active")}, nothing to do.");
        }
        else if (change < 0)
        {
            bool resume = _pauseWasPlaying && SpotifyPlayback.Active && SpotifyStation.IsSelected() && StationGuard.SpotifyChosen;
            Log.Debug(resume
                ? "Game unpaused: resuming Spotify (it was playing before the pause)."
                : $"Game unpaused: not resuming Spotify ({(!_pauseWasPlaying ? "it wasn't playing before the pause" : "Spotify station no longer selected")}).");
            if (resume) _media.Play();
            _pauseWasPlaying = false;
        }
    }

    private void StopSpotify(bool pause)
    {
        SpotifyPlayback.Stop();
        HiFiTicker.End(_hifi);
        if (pause && _media.IsPlaying) _media.Pause();
        _engine.SetActive(false, 0);
        _pendingFakeStart = null;
    }

    private void ApplyEngineConfig()
    {
        _engine.DuckEnabled = Config.DuckSpotify.Value;
        _engine.DuckLevel = Math.Clamp(Config.DuckLevel.Value, 0.000001f, 1f);
        _engine.UserGain = Math.Clamp(Config.Gain.Value, 0f, 8f);
        _engine.MinPrebufferMs = Math.Clamp(Config.PrebufferMs.Value, 20, 1000);
        _engine.DriftHeadroomMs = Math.Clamp(Config.DriftHeadroomMs.Value, 50, 2000);
        _engine.CaptureRateOverride = Config.CaptureSampleRate.Value is >= 8000 and <= 192000 ? Config.CaptureSampleRate.Value : 0;
    }

    /// <summary>The game asked Crosstales to stream our station (blocked); optionally report success to the HiFi.</summary>
    internal void OnGameTriedToStream(RadioStation station) => _pendingFakeStart = station;

    private void FakeStreamCallbacks()
    {
        var st = _pendingFakeStart;
        if (st == null || _hifi == null) return;
        _pendingFakeStart = null;
        if (!Config.FakeStreamCallbacks.Value) return;
        try
        {
            _hifi.OnRadioPlayerBufferingEnd(st);
            _hifi.OnRadioPlayerAudioStart(st);
            Log.Debug("Reported 'stream started' to the HiFi.");
        }
        catch (Exception e) { Log.Warn("Fake stream callbacks failed: " + e.Message); }
    }

    internal void DoMedia(MediaAction action)
    {
        Log.Debug("Spotify media action: " + action);
        switch (action)
        {
            case MediaAction.PlayPause: _media.TogglePlayPause(); break;
            case MediaAction.Play: _media.Play(); break;
            case MediaAction.Pause: _media.Pause(); break;
            case MediaAction.Next: _media.Next(); break;
            case MediaAction.Previous: _media.Previous(); break;
        }
    }

    public override void OnApplicationQuit() => Shutdown();
    public override void OnDeinitializeMelon() => Shutdown();

    private bool _shutDown;
    private void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        if (SpotifyPlayback.Active && Config.PauseWhenTunedOut.Value) _media.PauseAndWait(800);
        SpotifyPlayback.Stop();
        _engine.Dispose(); // restores Spotify's Volume Mixer level synchronously
    }
}
