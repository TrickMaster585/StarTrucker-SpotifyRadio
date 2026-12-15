#if SELFTESTS
// Test build only (SELFTESTS, row 61): in-game selftest code, left out of the release build players download.
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SpotifyRadio.Audio;
using UnityEngine;

namespace SpotifyRadio.Game;

/// <summary>
/// Row 52 proof: our station follows the game's Custom Radio Filter option (Settings > Audio), at takeover and live.
/// Each time the filter state is applied to our speaker (SpotifyPlayback.FilterApplied), VerboseLog only:
///   At takeover (no switch): the route only, read back from the speaker <see cref="RouteAfterFrames"/> frames later: Off = the
///       built-in stations' speaker's mixer group, volume, bypass flags and 3D settings right now (SpotifyPlayback.DiffersFromBuiltIn);
///       On = the HiFi's radio-filter group (the one the game gives its own custom stations) with the game's own radio player
///       settings from takeover (MixerWatch.DiffersFromFilteredRoute). A wrong route FAILs radio-filter-off / -on. A right one is
///       one Info line, never a PASS: a song's own sound can't tell the filter apart (a dark or lo-fi song sounds filtered), so
///       the sound is judged only at a live switch.
///   At a live switch into On / Off, radio-filter-on / -off and radio-filter-switch are judged together, from the same data:
///       the route right after the change AND again at the end, AND the mixer's effect on the high band moved the expected way
///       by at least 6 dB between the ~3 s right before the change and the ~3 s right after it (On: falls; Off: rises;
///       FilterCheck.Judge): PASS both. The wrong way by 6 dB, or a wrong route, FAILs both. Less than 6 dB, too few readings,
///       the game's sound changed, the game's Music / Master volume moved more than 2 points, the song changed (title / artist,
///       when known on both sides), the last 'before' read is over 20 s old (FilterCheck.SameConditions), or the game's sound
///       not tracked: one Info line for both keys naming the reason, never a PASS.
/// The mixer's effect, per read: at the listener (AudioListener.GetSpectrumData, the whole game mix the player hears) the high
/// band (4-10 kHz) against the mid band (1.1-2.4 kHz) in dB, MINUS the same on our speaker (AudioSource.GetSpectrumData: its
/// output before the mixer group, the song without the filter), FilterCheck.MixerEffectDb. The song's own brightness cancels,
/// so a song change across the switch can't fake or hide the filter; a read where either side has no valid ratio is skipped.
/// Read 4 times a second of gameplay, only while our station plays, the game is not paused, our speaker is audible, the game's
/// Music and Master volume are both at least 10% (else the engine and cab sounds would count as the song; read once a second)
/// and the game's mixer has finished blending to its current sound snapshot (MixerWatch.SoundSettled). A rolling ~3 s window
/// runs while our station plays, so a switch's 'before' is ready at once; it starts again at each change and when the game's
/// sound snapshot changes (cab / airlock / outside / suit change the high band by themselves). One verdict per change; a
/// second change before it restarts the check.
/// </summary>
internal static class FilterSelfTest
{
    public const string OffKey = "radio-filter-off", OnKey = "radio-filter-on", SwitchKey = "radio-filter-switch";

    /// <summary>Frames after the change the route is read back, so anything the game writes to the speaker right after counts.</summary>
    private const int RouteAfterFrames = 3;
    private const int SpectrumBins = 1024, LevelSamples = 256;
    /// <summary>Listener reads after which a measurement ends even if the listener stayed silent (about 9 s of music).</summary>
    private const int MaxGatedReads = FilterCheck.Reads * 3;
    /// <summary>Reads while our speaker plays after which a measurement ends whatever held it up (about 30 s: low volume, blends).</summary>
    private const int MaxWaitReads = 120;
    /// <summary>Seconds between two reads of the game's volume settings.</summary>
    private const float VolumeEverySeconds = 1f;

    private static Il2CppStructArray<float>? _spectrum, _speakerSpectrum, _level;
    private static readonly MixReadings _rolling = new(FilterCheck.Reads), _after = new(FilterCheck.Reads);
    private static string? _rollingSnap, _afterSnap;
    private static float _clock, _nextRead;
    private static int _rate;

    // The conditions at the last read into the rolling window (a switch's 'before'): unscaled time, the game's Music / Master
    // volume (fractions) and the song (null = unknown).
    private static float _rollingAt = float.NegativeInfinity, _rollingMusic = float.NaN, _rollingMaster = float.NaN;
    private static string? _rollingTitle, _rollingArtist;

    // The game's Music / Master volume, read at most once a second (fractions 0-1; NaN = could not be read).
    private static float _volumeReadAt = float.NegativeInfinity, _music = float.NaN, _master = float.NaN;
    private static bool _loudEnough;

    // The check of the last change (null key = none running).
    private static string? _key;
    private static bool _on, _isSwitch, _routeRead;
    private static string _source = "";
    private static int _routeFrame, _gatedReads, _waitedReads, _silentListenerReads, _silentSpeakerReads, _quietReads, _blendReads;
    private static float _beforeListener, _beforeSpeaker, _beforeDb, _beforeAge, _beforeMusic, _beforeMaster;
    private static int _beforeReads;
    private static string? _beforeSnap, _beforeTitle, _beforeArtist;
    // The 'after' read whose game volume is furthest from the before (fractions).
    private static float _afterMusic, _afterMaster;

    /// <summary>Reading the listener threw once: the filter checks are off for the rest of the session (one Warn, no spam).</summary>
    private static bool _broken;

    public static void Init() => SpotifyPlayback.FilterApplied += OnFilterApplied;

    private static string OnOff(bool on) => on ? "On" : "Off";

    private static void OnFilterApplied(bool on, bool isSwitch, string source)
    {
        if (!Log.Verbose || _broken) return;
        if (_key != null && _isSwitch)
            NoVerdict($"it changed again ({OnOff(on)}) after {_after.Count * FilterCheck.ReadEverySeconds:0.#} s of music; the new change is checked instead.");
        // The rolling window holds the music right up to this change: the 'before' of a switch.
        _beforeReads = isSwitch ? _rolling.Count : 0;
        _beforeListener = _rolling.Listener.Average;
        _beforeSpeaker = _rolling.Speaker.Average;
        _beforeDb = _rolling.Difference.Average;
        _beforeSnap = _rollingSnap;
        _beforeAge = _rolling.Count > 0 ? _clock - _rollingAt : float.PositiveInfinity; // gameplay seconds: time in the pause / Settings menu doesn't count
        _afterMusic = _beforeMusic = _rollingMusic;
        _afterMaster = _beforeMaster = _rollingMaster;
        _beforeTitle = _rollingTitle;
        _beforeArtist = _rollingArtist;
        _rolling.Reset();
        _after.Reset();
        _key = on ? OnKey : OffKey;
        _on = on;
        _isSwitch = isSwitch;
        _source = source;
        _routeRead = false;
        _routeFrame = Time.frameCount + RouteAfterFrames;
        _gatedReads = _waitedReads = _silentListenerReads = _silentSpeakerReads = _quietReads = _blendReads = 0;
        try { _rate = AudioSettings.outputSampleRate; } catch { _rate = 0; }
        _spectrum ??= new Il2CppStructArray<float>(SpectrumBins);
        _speakerSpectrum ??= new Il2CppStructArray<float>(SpectrumBins);
        _level ??= new Il2CppStructArray<float>(LevelSamples);
    }

    /// <summary>
    /// Every frame (SelfTest.Tick). Costs a field read unless VerboseLog is on and our station plays; then the listener is
    /// read 4 times a second of gameplay (one preallocated spectrum and one level buffer, no allocation per read).
    /// </summary>
    public static void Tick()
    {
        if (!Log.Verbose || _broken) return;
        try { TickCore(); }
        catch (Exception e)
        {
            // A read that throws once (e.g. GetSpectrumData missing) would throw 4 times a second: the filter checks stop
            // for the rest of the session with this one line. The other sound checks in SelfTest.Tick go on.
            string? key = _key;
            _broken = true;
            _key = null;
            _routeRead = false;
            _rolling.Reset();
            _after.Reset();
            Log.Warn($"Radio filter check{(key != null ? $" ({key})" : "")} stopped: {e.Message}. No verdict for this change; the radio filter " +
                     "checks (radio-filter-on / -off / -switch) are off until the game restarts.");
        }
    }

    private static void TickCore()
    {
        if (!SpotifyPlayback.Active)
        {
            if (_key != null) StoppedEarly();
            if (_rolling.Count > 0) _rolling.Reset();
            return;
        }
        if (_key != null && !_routeRead && Time.frameCount >= _routeFrame && !ReadRoute()) return;

        if (PauseWatcher.InMenuPause || Time.timeScale == 0f) return; // only gameplay counts
        _clock += Time.unscaledDeltaTime;
        if (_clock < _nextRead) return;
        _nextRead = _clock + FilterCheck.ReadEverySeconds;
        if (_spectrum == null || _speakerSpectrum == null || _level == null) return; // no FilterApplied seen yet (VerboseLog turned on later)

        var src = SpotifyPlayback.Source;
        if (src == null || src.WasCollected || !src.isPlaying) return;
        bool measuring = _key != null && _routeRead; // only a live switch is measured after its route was read
        if (measuring && ++_waitedReads >= MaxWaitReads) { Verdict(); return; }
        // The mix the player hears is still moving to a new game sound: no read counts until it has settled.
        if (!MixerWatch.SoundSettled) { if (measuring) _blendReads++; return; }
        // Music or Master volume under 10%: the listener hears mostly the game's own sounds.
        if (!LoudEnough()) { if (measuring) _quietReads++; return; }
        src.GetOutputData(_level, 0);
        if (!SoundLevel.IsAudible(_level.AsSpan())) return; // our music is not playing right now (between songs, app paused)
        if (measuring) _gatedReads++;

        // The listener (what the player hears) and our speaker before its mixer group (the song alone), the same way.
        AudioListener.GetSpectrumData(_spectrum, 0, FFTWindow.BlackmanHarris);
        src.GetSpectrumData(_speakerSpectrum, 0, FFTWindow.BlackmanHarris);
        float? listener = FilterCheck.HighToMidDb(_spectrum.AsSpan(), _rate);
        float? speaker = FilterCheck.HighToMidDb(_speakerSpectrum.AsSpan(), _rate);
        string? snap = MixerWatch.CurrentSnapshot;
        if (FilterCheck.MixerEffectDb(listener, speaker) != null)
        {
            Add(_rolling, ref _rollingSnap, snap, listener, speaker);
            _rollingAt = _clock;
            _rollingMusic = _music;
            _rollingMaster = _master;
            SongNow(out _rollingTitle, out _rollingArtist);
            if (measuring)
            {
                Add(_after, ref _afterSnap, snap, listener, speaker);
                // Keep the after read whose game volume is furthest from the before (FilterCheck.VolumeMoved judges it).
                _afterMusic = Further(_afterMusic, _music, _beforeMusic);
                _afterMaster = Further(_afterMaster, _master, _beforeMaster);
            }
        }
        else if (measuring)
        {
            if (listener == null) _silentListenerReads++;
            else _silentSpeakerReads++;
        }

        if (measuring && (_after.Full || _gatedReads >= MaxGatedReads)) Verdict();
    }

    /// <summary>The game's Music and Master volume both at least 10% (FilterCheck.LoudEnough), read at most once a second.</summary>
    private static bool LoudEnough()
    {
        float now = Time.unscaledTime;
        if (now - _volumeReadAt < VolumeEverySeconds) return _loudEnough;
        _volumeReadAt = now;
        try
        {
            var p = Preferences.Get();
            if (p == null) { _music = _master = float.NaN; _loudEnough = false; }
            else
            {
                _music = FilterCheck.VolumeFraction(p.musicVolume);
                _master = FilterCheck.VolumeFraction(p.masterVolume);
                _loudEnough = FilterCheck.LoudEnough(p.musicVolume, p.masterVolume);
            }
        }
        catch { _music = _master = float.NaN; _loudEnough = false; }
        return _loudEnough;
    }

    /// <summary>One reading into a window; a change of the game's sound snapshot starts the window again under the new one.</summary>
    private static void Add(MixReadings w, ref string? wSnap, string? snap, float? listenerDb, float? speakerDb)
    {
        if (w.Count > 0 && !string.Equals(wSnap, snap, StringComparison.Ordinal)) w.Reset();
        if (w.Count == 0) wSnap = snap;
        w.Add(listenerDb, speakerDb);
    }

    /// <summary>The volume furthest from <paramref name="before"/> so far; an unreadable one (NaN) sticks, so VolumeMoved reports it.</summary>
    private static float Further(float worst, float now, float before) =>
        !float.IsFinite(worst) ? worst : !float.IsFinite(now) || Math.Abs(now - before) > Math.Abs(worst - before) ? now : worst;

    /// <summary>The song the station display shows (title / artist), or null when unknown (no media session, blank title). No allocation.</summary>
    private static void SongNow(out string? title, out string? artist)
    {
        var media = SpotifyRadioMod.I?.Media;
        if (media == null || !media.HasSession || string.IsNullOrWhiteSpace(media.Title)) { title = artist = null; return; }
        title = media.Title;
        artist = media.Artist;
    }

    /// <summary>
    /// The route as Unity has it now, against what the filter state needs. False (and the FAILs logged) when it is wrong.
    /// At takeover a right route ends the check (one Info line); at a live switch the listening starts.
    /// </summary>
    private static bool ReadRoute()
    {
        var bad = RouteProblems(out string route);
        int frames = Time.frameCount - _routeFrame + RouteAfterFrames;
        if (bad != null)
        {
            Log.Warn($"SELFTEST FAIL {_key}: Custom Radio Filter {OnOff(_on)} ({WhyText()}), read back {frames} frames later: {bad}. Now: {route}.");
            if (_isSwitch) Log.Warn($"SELFTEST FAIL {SwitchKey}: {SwitchText()} ({_source}) while the station played, but our speaker did not follow: {bad}.");
            _key = null;
            return false;
        }
        Log.Debug($"Radio filter check: {frames} frames after the change to Custom Radio Filter {OnOff(_on)}, {route}.");
        if (!_isSwitch)
        {
            Log.Info($"Radio filter check: Custom Radio Filter {OnOff(_on)} ({_source}): our speaker is on {RouteOn()}; the sound is judged at the " +
                     "next live switch (Settings > Audio > Custom Radio Filter while the station plays).");
            _key = null;
            return true;
        }
        if (!MixerWatch.Hooked)
        {
            NoVerdict("the game's sound (cab / airlock / outside / suit) is not tracked this run (VerboseLog was turned on after the game " +
                      "started), so a change of where you are can't be told apart from the filter; restart the game with VerboseLog on.");
            _key = null;
            return true;
        }
        if (_beforeReads < FilterCheck.MinBeforeReads)
        {
            NoVerdict($"before the switch the listener had only {_beforeReads * FilterCheck.ReadEverySeconds:0.#} s of music since the last change " +
                      $"(or the game's sound changed, or Music / Master volume was under {FilterCheck.MinVolume * 100:0}%); it needs " +
                      $"{FilterCheck.MinBeforeReads * FilterCheck.ReadEverySeconds:0.#} s. Let the music play a few seconds, then switch again.");
            _key = null;
            return true;
        }
        if (FilterCheck.StaleBefore(_beforeAge) is string stale)
        {
            NoVerdict($"{stale}. Let the music play a few seconds, then switch again.");
            _key = null;
            return true;
        }
        _routeRead = true;
        return true;
    }

    /// <summary>Null when our speaker's route is right for the filter state; else what is wrong. <paramref name="route"/> describes it for log lines.</summary>
    private static string? RouteProblems(out string route)
    {
        var src = SpotifyPlayback.Source;
        var hifi = SpotifyRadioMod.I?.HiFi;
        var game = SpotifyPlayback.Takeover;
        route = "our speaker could not be read";
        if (src == null || src.WasCollected || hifi == null || hifi.WasCollected || game == null)
            return "our speaker, the HiFi or the game's settings from takeover could not be read";
        if (_on)
        {
            var bad = MixerWatch.DiffersFromFilteredRoute(src, hifi, game, out route);
            return bad.Count == 0 ? null : string.Join("; ", bad);
        }
        var music = hifi.m_musicAudioSource;
        string group = src.outputAudioMixerGroup != null ? src.outputAudioMixerGroup.name : "none";
        route = $"our speaker '{src.gameObject.name}' plays on group '{group}', volume {src.volume:F2}, spatial blend {src.spatialBlend:F2}, " +
                $"rolloff {src.rolloffMode} {src.minDistance:0.##}-{src.maxDistance:0.##} m";
        if (music == null || music.WasCollected) return "the HiFi has no built-in stations' speaker to compare with";
        route += SpotifyPlayback.VolumeNote(music);
        var diff = SpotifyPlayback.DiffersFromBuiltIn(src, music);
        return diff.Count == 0 ? null : $"our speaker differs from the built-in stations' speaker '{music.gameObject.name}': {string.Join("; ", diff)}";
    }

    private static string WhyText() => _isSwitch ? $"{_source}, changed while our station played" : $"{_source}, as our station started";

    private static string SwitchText() => $"Custom Radio Filter {OnOff(!_on)} -> {OnOff(_on)}";

    /// <summary>What our speaker is on for the current state, for "our speaker is on ...".</summary>
    private static string RouteOn() => _on
        ? $"{SpotifyPlayback.FilteredGroupName} (the one the game gives its own custom stations) with the game's own custom-station settings"
        : "the built-in stations' mixer group, with their volume, bypass flags and 3D settings";

    /// <summary>One Info line for both keys of a live switch that gives no verdict (never a PASS).</summary>
    private static void NoVerdict(string why) =>
        Log.Info($"Radio filter check ({(_on ? OnKey : OffKey)}, {SwitchKey}): no verdict for {SwitchText()} ({_source}): {why}");

    /// <summary>The measurement after a live switch is done (about 3 s of music, or long enough): the verdicts of both keys.</summary>
    private static void Verdict()
    {
        // The route again at the end: it must still be right.
        var bad = RouteProblems(out string route);
        string key = _key!;
        _key = null;
        if (bad != null)
        {
            Log.Warn($"SELFTEST FAIL {key}: {SwitchText()} ({WhyText()}): right after the change our speaker was right, " +
                     $"but {_gatedReads * FilterCheck.ReadEverySeconds:0.#} s of music later: {bad}. Now: {route}.");
            Log.Warn($"SELFTEST FAIL {SwitchKey}: {SwitchText()} ({_source}) while the station played, but our speaker did not stay on it: {bad}.");
            return;
        }
        if (_after.Count < FilterCheck.MinBeforeReads)
        {
            NoVerdict($"after the switch the listener gave only {_after.Count} readings in {_waitedReads * FilterCheck.ReadEverySeconds:0.#} s " +
                      $"(it needs {FilterCheck.MinBeforeReads}): {_silentListenerReads} read silence at the listener, {_silentSpeakerReads} at our speaker, {_quietReads} skipped for Music / Master volume " +
                      $"under {FilterCheck.MinVolume * 100:0}%{VolumeNow()}, {_blendReads} skipped while the game's sound was still blending. " +
                      "Switch again while a song plays, with the game's Music volume up.");
            return;
        }
        if (!string.Equals(_beforeSnap, _afterSnap, StringComparison.Ordinal))
        {
            NoVerdict($"the game's sound changed between before ({MixerWatch.SoundText(_beforeSnap)}) and after ({MixerWatch.SoundText(_afterSnap)}), " +
                      "which changes the high band by itself; switch again where you are.");
            return;
        }
        SongNow(out string? afterTitle, out string? afterArtist);
        if (FilterCheck.SameConditions(_beforeAge, _beforeMusic, _beforeMaster, _afterMusic, _afterMaster,
                                       _beforeTitle, _beforeArtist, afterTitle, afterArtist) is string changed)
        {
            NoVerdict($"{changed}; switch again with the same song playing and the volume left as it is.");
            return;
        }
        float after = _after.Difference.Average;
        float move = after - _beforeDb;
        string sound = $"the mixer's effect on the high band (4-10 kHz against 1.1-2.4 kHz, at the listener minus our speaker before the mixer) " +
                       $"{(move < 0 ? "fell" : "rose")} {Math.Abs(move):0.0} dB: before listener {_beforeListener:0.0} dB, speaker {_beforeSpeaker:0.0} dB, " +
                       $"difference {_beforeDb:0.0} dB; after listener {_after.Listener.Average:0.0} dB, speaker {_after.Speaker.Average:0.0} dB, " +
                       $"difference {after:0.0} dB (averages of {_beforeReads} and {_after.Count} reads, about 3 s each, under {MixerWatch.SoundText(_afterSnap)})";
        switch (FilterCheck.Judge(_on, _beforeDb, after))
        {
            case FilterCheck.Verdict.Pass:
                string pass = $"{SwitchText()} ({_source}) while the station played: {sound}, {FilterCheck.MoveDb:0} dB or more the way the " +
                              $"filter going {OnOff(_on)} should; route right after the change and again now: our speaker is on {RouteOn()} ({route}).";
                Log.Info($"SELFTEST PASS {key}: {pass}");
                Log.Info($"SELFTEST PASS {SwitchKey}: {pass}");
                break;
            case FilterCheck.Verdict.Fail:
                string fail = $"{SwitchText()} ({_source}) while the station played: our speaker's route is right ({route}), but {sound}: " +
                              $"{FilterCheck.MoveDb:0} dB or more the wrong way for the filter going {OnOff(_on)}.";
                Log.Warn($"SELFTEST FAIL {key}: {fail}");
                Log.Warn($"SELFTEST FAIL {SwitchKey}: {fail}");
                break;
            default:
                NoVerdict($"the route is right ({route}), but {sound}: less than {FilterCheck.MoveDb:0} dB the expected way. " +
                          "Switch again in the middle of a song, with the music louder than the truck.");
                break;
        }
    }

    /// <summary>For no-verdict lines: the game's Music / Master volume as last read, or nothing when unknown.</summary>
    private static string VolumeNow() => float.IsFinite(_music) && float.IsFinite(_master)
        ? $" (now Music {_music * 100:0}%, Master {_master * 100:0}%)"
        : " (the game's volume settings could not be read)";

    /// <summary>Our station stopped before the check was done.</summary>
    private static void StoppedEarly()
    {
        string key = _key!;
        _key = null;
        if (!_isSwitch)
        {
            Log.Info($"Radio filter check ({key}): no verdict: our station stopped before its speaker was read back.");
            return;
        }
        NoVerdict($"our station stopped after {_after.Count * FilterCheck.ReadEverySeconds:0.#} s of music heard at the listener (it needs " +
                  $"{FilterCheck.Reads * FilterCheck.ReadEverySeconds:0.#} s){(_silentListenerReads > 0 ? $"; the listener read silence {_silentListenerReads} times" : "")}. " +
                  "Play the station longer after switching the filter.");
    }
}
#endif
