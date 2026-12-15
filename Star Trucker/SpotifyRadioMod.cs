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
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")] // Windows-only game; silences CA1416

namespace SpotifyRadio;

public sealed class SpotifyRadioMod : MelonMod
{
    public const string Version = "1.1.0";
    internal static SpotifyRadioMod? I;

    private SpotifyAudioEngine _engine = null!;
    private SpotifyMedia _media = null!;
    private HiFi? _hifi;
    private IntPtr _wiringDumpedFor;
    private float _nextFind, _nextRegister, _startRetryAt;
    private RadioStation? _pendingFakeStart;
    private bool _pauseWasPlaying, _pausedUnfocused;
    private readonly GameWindow _window = new(); // main thread only: is the game the active window? (a few cheap Win32 reads, on a pause only)
    private string _build = "unknown";

    internal HiFi? HiFi => _hifi != null && !_hifi.WasCollected ? _hifi : null;
    internal SpotifyMedia Media => _media;
#if SELFTESTS
    internal SpotifyAudioEngine Engine => _engine;
#endif

    /// <summary>
    /// Switch the station to another music app (Settings > Audio > Radio Music App). Saved to CaptureApp.
    /// While the station plays: the old app is paused (if PauseWhenTunedOut) and turned back up in the Volume Mixer,
    /// and the new one is captured and told to play. The Settings menu is the pause menu: when the pause menu pauses the
    /// music (PauseOnGamePause), the new app starts when you go back to the game; otherwise it starts now (TuneIn.AfterAppSwitch).
    /// </summary>
    internal void SetMusicApp(string process)
    {
        if (string.Equals(process, Config.AppProcessName, StringComparison.OrdinalIgnoreCase)) return;
        bool active = SpotifyPlayback.Active;
        bool wasPlaying = active && (_media.PlayingOrWanted || _pauseWasPlaying);
        // The old app's Pause is carried out before the switch (SpotifyMedia.SetApp), and only if it reads as playing.
        if (active && Config.PauseWhenTunedOut.Value) _media.Want(false, "you picked another music app");
#if SELFTESTS
        RadioBackOn.Stop("you picked another music app");
#endif

        Config.CaptureApp.Value = process;
        Config.Save();
        _engine.SwitchApp(process); // also starts the level match again from 0 dB with a new measurement
        _songTitle = _songArtist = "";  // the new app's first song name is a new song
        _media.SetApp(MusicApps.MediaIdsFor(process));
        SpotifyStation.RefreshNames();
        Log.Info($"Music app is now {Config.AppName} ('{process}'){(MusicApps.IsBrowser(process) ? " (a browser: all its tabs play through the radio)" : "")}.");

        if (!active) return;
        HiFiTicker.ShowStation();
        switch (TuneIn.AfterAppSwitch(wasPlaying, Config.PlayWhenTunedIn.Value, PauseWatcher.InMenuPause, Config.PauseOnGamePause.Value))
        {
            case TuneIn.Action.Play: _media.Want(true, $"{Config.AppName} is the station's app now"); break;
            case TuneIn.Action.PlayOnUnpause: _pauseWasPlaying = true; break; // HandlePause resumes it on unpause
        }
    }

    public override void OnInitializeMelon()
    {
        I = this;
        Config.Init();
        Log.Init(LoggerInstance);
        _build = BuildStamp();
        SpotifyProcess.ProcessName = Config.AppProcessName;

        string recovery = Path.Combine(MelonEnvironment.UserDataDirectory, "SpotifyRadio.restore-volume.txt");
        _engine = new SpotifyAudioEngine(recovery, msg => Log.Info(msg));
        _engine.AppName = MusicApps.DisplayName; _engine.Warn = msg => Log.Warn(msg); _engine.Verbose = () => Log.Verbose; // focus hand-back lines + selftests
        _engine.HoldDuck = () => _media?.PauseNotLanded == true; // radio off: the app stays turned down until the mod's Pause has taken (at most 3 s more)
        ApplyEngineConfig(); // DuckLevel before Start: crash recovery tells a level left turned down by it
        _engine.Start();
        SpotifyPlayback.Init(_engine.Ring);
#if SELFTESTS
        Game.FilterSelfTest.Init(); // SELFTEST radio-filter-*: listens to the filter state applied to our speaker (VerboseLog only)
#endif

        _media = new SpotifyMedia(msg => Log.Info(msg), msg => Log.Debug(msg)) { AppMatch = MusicApps.MediaIdsFor(Config.AppProcessName), AppName = () => Config.AppName };
        _ = _media.InitAsync();

        try { Il2CppInterop.Runtime.Injection.ClassInjector.RegisterTypeInIl2Cpp<SpotifyAudioFilter>(); }
        catch (Exception e) { Log.Warn("Could not register SpotifyAudioFilter (PlaybackMode=Filter unavailable): " + e.Message); }

        ApplyPatches();
    }

    private void ApplyPatches()
    {
        int ok = 0, failed = 0;
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var types = typeof(Game.Patches).GetNestedTypes(flags).Concat(typeof(Game.AppSetting).GetNestedTypes(flags));
#if SELFTESTS
        // Hooks that only feed VerboseLog selftests (follows-game-sound, stereo-highlight; MixerWatch also gives station-level and
        // radio-filter-* the game's sound and its settled state): applied only with VerboseLog on.
        // (StereoCheck's power-light fade runs from the HiFi.RefreshDisplay prefix in Patches, for everyone.)
        if (Log.Verbose) types = types.Concat(typeof(Game.MixerWatch).GetNestedTypes(flags)).Concat(typeof(Game.StereoCheck).GetNestedTypes(flags));
#endif
        foreach (var type in types)
        {
            if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue;
            try
            {
                HarmonyInstance.CreateClassProcessor(type).Patch();
                ok++;
#if SELFTESTS
                if (type.DeclaringType == typeof(Game.MixerWatch)) Game.MixerWatch.Hooked = true;
#endif
            }
            catch (Exception e)
            {
                failed++;
                Log.Warn($"Patch {type.Name} failed: {e.GetBaseException().Message}");
            }
        }
        if (failed == 0) Log.Info($"Spotify Radio {Version} ready (build {_build}{BuildKind}): station '{Config.EffectiveStationName}', capturing '{Config.AppProcessName}'" +
                                  $"{(Config.PlaybackMode.Value.Trim().Equals("Filter", StringComparison.OrdinalIgnoreCase) ? ", PlaybackMode Filter" : "")}" +
                                  $"{(Log.Verbose ? $", verbose log on ({ok} patches)" : "")}.");
        else Log.Warn($"Spotify Radio {Version} (build {_build}{BuildKind}): {failed} of {ok + failed} game hooks failed (game update?). Some features may not work.");
    }

#if SELFTESTS
    private const string BuildKind = ", test build"; // the log line tells the test build from the release build (row 61)
#else
    private const string BuildKind = "";
#endif

    /// <summary>
    /// First 12 hex characters of the sha256 of this mod's DLL file, so a log tells which build ran
    /// (scripts\install -CheckLog compares it with the installed DLL). Computed once; never fails the mod.
    /// </summary>
    private string BuildStamp()
    {
        try
        {
            string? path = null;
            try { path = MelonAssembly?.Location; } catch { /* fall back below */ }
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) path = Path.Combine(MelonEnvironment.ModsDirectory, "SpotifyRadio.dll");
            if (!File.Exists(path)) return "unknown";
            byte[] hash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path));
            return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
        }
        catch { return "unknown"; }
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

        WatchSong();

        try { StationGuard.Observe("noticed by the mod", HiFi); }
        catch (Exception e) { Log.Error("Station check failed: " + e.Message); }

        try { HandlePause(); }
        catch (Exception e) { Log.Error("Pause handling failed: " + e.Message); }

        try { Reconcile(now); }
        catch (Exception e) { Log.Error("Reconcile failed: " + e); }

        try { AppSetting.Tick(); }
        catch (Exception e) { Log.Warn("Audio settings tick failed: " + e.Message); }

        try { HandBack.Tick(HiFi); }
        catch (Exception e) { Log.Warn("Station rescue check failed: " + e.Message); }

#if SELFTESTS
        try { SelfTest.Tick(); }
        catch (Exception e) { SelfTest.Cancel("error"); Log.Warn("Sound check failed: " + e.Message); }

        RadioBackOn.Tick(); // SELFTEST radio-back-on (VerboseLog only; catches its own errors)
#endif

        if (SpotifyPlayback.Active && _hifi != null)
        {
            try
            {
                SpotifyPlayback.Tick();
                FakeStreamCallbacks();
                if (Log.Verbose) LogAudioStats(now);
            }
            catch (Exception e) { Log.Error("Station tick failed: " + e.Message); }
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

    private string _songTitle = "", _songArtist = "";

    /// <summary>
    /// Level match (row 58): a new song (title / artist from the media session) starts a new loudness measurement; the gain is
    /// kept. Only a new non-empty title counts (an app that drops its song info for a moment is not a new song). No allocation.
    /// </summary>
    private void WatchSong()
    {
        string title = _media.Title, artist = _media.Artist;
        if (title.Length == 0 || (ReferenceEquals(title, _songTitle) && ReferenceEquals(artist, _songArtist))) return;
        if (string.Equals(title, _songTitle, StringComparison.Ordinal) && string.Equals(artist, _songArtist, StringComparison.Ordinal)) return;
        _songTitle = title; _songArtist = artist;
        _engine.LevelMatch.SongChanged();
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
        var lm = _engine.LevelMatch;
        float songLufs = lm.SongLufs;
        var lim = lm.TakeLimiterReport();
        string level = !lm.Enabled ? "level match off (LevelMatch = false: the app's own level)"
            : $"level match: music {(float.IsNaN(songLufs) ? "not measured yet" : $"{songLufs:F1} LUFS")}, gain {lm.GainDb:+0.0;-0.0;0.0} dB " +
              $"towards {Loudness.GameRadioLufs:F0} LUFS; {lim.Text}";
        Log.Info($"Audio stats: Unity reads {(reads - _prevReads) / interval:F1}/s, last request {r.LastRequestSamples / ch} frames ({r.MsOf(r.LastRequestSamples):F0} ms), " +
                 $"max burst {r.MaxBurstSamples / ch} frames ({r.MsOf(r.MaxBurstSamples):F0} ms), cushion {r.MsOf(r.TargetSamples):F0} ms, buffered {r.MsOf(r.Count):F0} ms, " +
                 $"underruns +{under - _prevUnderruns} (total {under}), drift skips +{over - _prevOverruns} (total {over}), odd-size requests {r.OddRequests}, " +
                 $"loud-packet drops {_engine.GuardTrips} | capture {_engine.CaptureFormat}, {_engine.ResamplerInfo}, {_engine.FramesCaptured} frames | " +
                 $"mode {SpotifyPlayback.ModeName}{(SpotifyPlayback.ModeName == "Filter" ? $" (filter calls {SpotifyAudioFilter.Calls}, {SpotifyAudioFilter.LastChannels} ch)" : "")}, " +
                 $"source playing={src?.isPlaying}, HiFiDisplay.Process {(displayCalls - _prevDisplayCalls) / interval:F0}/s | {level}, " +
                 $"buffer clamped {r.WriteCounts.Clipped} of {r.WriteCounts.Written} samples");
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
            HandBack.OnOurStationOn();
#if SELFTESTS
            SelfTest.OnOurStationOn();
#endif
            // Radio on or the station picked: play, as in 1.0 (row 69). SpotifyMedia.Want sends Play only if the app is not
            // playing, and never right on top of the Pause from a quick radio off just before (PlayGoal).
            var tune = TuneIn.AtStart(Config.PlayWhenTunedIn.Value, PauseWatcher.InMenuPause, Config.PauseOnGamePause.Value, Config.AppName);
            Log.Debug(tune.Action switch
            {
                TuneIn.Action.Play => $"Station on: playing {Config.AppName}: {tune.Why}.",
                TuneIn.Action.PlayOnUnpause => $"Station on: {Config.AppName} plays when you go back to the game: {tune.Why}.",
                _ => $"Station on: {Config.AppName} left as it is: {tune.Why}.",
            });
            if (tune.Action == TuneIn.Action.Play) _media.Want(true, "station on");
            else if (tune.Action == TuneIn.Action.PlayOnUnpause) _pauseWasPlaying = true; // HandlePause resumes it on unpause
#if SELFTESTS
            RadioBackOn.OnStationOn(hifi!);
#endif
        }
        else if (!desired && SpotifyPlayback.Active)
        {
            string why = hifi == null || hifi.WasCollected ? "HiFi gone" :
                         hifi.m_mode != HiFi.HiFiMode.Radio ? $"radio {hifi.m_mode}" :
                         $"station is now '{StationGuard.Shown(StationGuard.NameOf(AudioManager.GetSelectedRadioStation()))}'";
            Log.Info($"'{Config.EffectiveStationName}' station off ({why}).");
            bool pause = Config.PauseWhenTunedOut.Value;
            Log.Debug(pause ? $"Station off: pausing {Config.AppName}." : $"Station off: {Config.AppName} left as it is (PauseWhenTunedOut is off).");
            StopSpotify(pause); // Pause is sent only if the app reads as playing (SpotifyMedia.Want)
#if SELFTESTS
            RadioBackOn.OnStationOff(hifi != null && !hifi.WasCollected && hifi.m_mode == HiFi.HiFiMode.Off);
#endif
            // Hand the HiFi back: if it is still waiting for our stream, let it start its station.
#if SELFTESTS
            // Then (test build) check the player hears it.
            bool restarted = HandBack.AfterStationOff(hifi);
            SelfTest.OnOurStationOff(hifi);
            // The fallback had to restart the station: the hand-back itself (the ChangeStation release) failed, so the check FAILs.
            if (restarted) SelfTest.OnRescue(0f, "restarted at station-off: the ChangeStation hand-back did not release the radio player");
#else
            HandBack.AfterStationOff(hifi);
#endif
        }
    }

    /// <summary>
    /// Pause menu pauses the music app; leaving it resumes only if it was playing and is still the station.
    /// Not when the pause menu opened while the game window is not focused (alt-tab): then the app is handed back and
    /// plays on the PC speakers (rows 30, 38), so it is neither paused nor resumed.
    /// </summary>
    private void HandlePause()
    {
        int change = PauseWatcher.Poll();
        if (!Config.PauseOnGamePause.Value) { _pauseWasPlaying = false; return; }
        if (change > 0)
        {
            // PlayingOrWanted: radio on (or unpause) and Esc within a moment still pauses, before Windows reports the Play.
            _pauseWasPlaying = SpotifyPlayback.Active && _media.PlayingOrWanted;
            _pausedUnfocused = false;
            if (_pauseWasPlaying && !_window.IsFocusedNow())
            {
                _pauseWasPlaying = false; // nothing to resume on unpause either
                _pausedUnfocused = true;
                Log.Debug($"Game paused (pause menu) while the game window is not focused: not pausing {Config.AppName}; it plays on your PC speakers until you go back to the game.");
            }
            else if (_pauseWasPlaying)
            {
                Log.Debug("Game paused (pause menu): pausing the music.");
                _media.Want(false, "pause menu");
            }
            else Log.Debug($"Game paused (pause menu): {(SpotifyPlayback.Active ? $"{Config.AppName} was already paused" : "our station is not active")}, nothing to do.");
        }
        else if (change < 0)
        {
            bool resume = _pauseWasPlaying && SpotifyPlayback.Active && SpotifyStation.IsSelected() && StationGuard.SpotifyChosen;
            Log.Debug(resume
                ? $"Game unpaused: resuming {Config.AppName} (it was playing before the pause)."
                : $"Game unpaused: not resuming {Config.AppName} ({(_pausedUnfocused ? "the pause menu opened while the game window was not focused, so it was never paused" : !_pauseWasPlaying ? "it wasn't playing before the pause" : "our station is no longer selected")}).");
            if (resume) _media.Want(true, "back to the game");
            _pauseWasPlaying = _pausedUnfocused = false;
        }
    }

    /// <param name="pause">PauseWhenTunedOut is on: the app is wanted paused (Pause is sent only if it reads as playing).</param>
    private void StopSpotify(bool pause)
    {
        SpotifyPlayback.Stop();
        HiFiTicker.End(_hifi);
        if (pause) _media.Want(false, "station off");
        _engine.SetActive(false, 0);
        _pendingFakeStart = null;
    }

    private void ApplyEngineConfig()
    {
        _engine.DuckEnabled = Config.DuckSpotify.Value;
        _engine.DuckLevel = Config.DuckLevel.Value; // clamped by the engine (RecoveryPlan.ClampDuckLevel: at most 0.001)
        _engine.UserGain = Math.Clamp(Config.Gain.Value, 0f, 8f);
        _engine.LevelMatch.Enabled = Config.LevelMatch.Value;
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

    /// <summary>
    /// Our station picked again in the radio list while it is on (row 69: picking the station always plays): its
    /// ReselectStationInList action (default Next), plus Play when PlayWhenTunedIn is on, unless that action is itself Pause
    /// or PlayPause (TuneIn.AtRepick). The Play goes the station-start way (TuneIn.AtStart: in the pause menu it waits for the
    /// unpause) and is sent only if the app is not playing; a Next does not change the play state.
    /// </summary>
    internal void OnStationRepicked()
    {
        const string why = "the station was picked again in the list";
        var (action, alsoPlay) = TuneIn.AtRepick(Config.PlayWhenTunedIn.Value, Config.ReselectStationInList.Value);
        Log.Debug($"Our station picked again in the radio list -> {action}{(alsoPlay ? " + Play (PlayWhenTunedIn is on)" : "")} ({Config.AppName})");
        if (action != MediaAction.None) DoMedia(action, why);
        if (!alsoPlay) return;
        var tune = TuneIn.AtStart(true, PauseWatcher.InMenuPause, Config.PauseOnGamePause.Value, Config.AppName);
        if (tune.Action == TuneIn.Action.Play) _media.Want(true, why);
        else if (tune.Action == TuneIn.Action.PlayOnUnpause) _pauseWasPlaying = true; // HandlePause resumes it on unpause
    }

    /// <summary>A media command from the player; <paramref name="why"/> says how (the stereo's button, or our station picked again in the list).</summary>
    internal void DoMedia(MediaAction action, string why)
    {
        Log.Debug($"{Config.AppName} media action: {action} ({why})");
#if SELFTESTS
        // Stopped, not judged: the player's own play / pause / skip changes what the check expects to hear and see.
        RadioBackOn.Stop($"{why} ({action})");
#endif
        switch (action)
        {
            // Never the app's own toggle (row 69): an explicit Play or Pause, the opposite of what is playing or about to.
            case MediaAction.PlayPause: _media.Want(!_media.PlayingOrWanted, why); break;
            case MediaAction.Play: _media.Want(true, why); break;
            case MediaAction.Pause: _media.Want(false, why); break;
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
        // Station on: pause the app now. Station already off but its Pause still pending (radio off, then quit within a
        // second): carry that Pause out too, or it dies with the media worker and the music plays on (PausePending).
        // Up to 1 s settle of a command sent just before, then one Pause if it reads as playing (PauseAndWait says why one).
        if ((SpotifyPlayback.Active && Config.PauseWhenTunedOut.Value) || _media.PausePending) _media.PauseAndWait(1500);
        SpotifyPlayback.Stop();
        _engine.Dispose(); // restores Spotify's Volume Mixer level synchronously
    }
}
