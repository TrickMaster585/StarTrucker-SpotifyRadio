#if SELFTESTS
// Test build only (SELFTESTS, row 61): in-game selftest code, left out of the release build players download.
using Il2Cpp;
using Il2CppCrosstales.Radio.Model;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SpotifyRadio.Audio;
using UnityEngine;

namespace SpotifyRadio.Game;

/// <summary>
/// In-game sound selftest (STANDARDS 1): after a game station starts, does the player actually HEAR it?
/// Reads the samples coming out of the speaker that station plays on (internet stations: the HiFi's radio
/// player speaker; the game's built-in station: its song / sting / advert speakers) a few times a second,
/// for about 10 s of gameplay from the first start of the station (pause menu / timeScale 0 don't count); an internet
/// stream that is genuinely still loading gets up to 30 s, then no verdict (SoundCheckWindow). Only real
/// sound passes: buffering, a stopped speaker or silence never do. If the mod had to restart the station (HandBack's
/// rescue of a HiFi stuck on a station change, row 41), the check FAILs even when sound came afterwards.
///   handback-sound      the first game station after our station went off (rows 40, 41)
///   game-station-sound  any other game station start: the baseline that tells a down stream from our bug
/// All selftests run (and log PASS / FAIL) only with VerboseLog on.
/// Other selftests live next to what they check:
///   focus-handback / focus-takeover  Audio\SpotifyAudioEngine.cs: the app's Volume Mixer level as Windows reads it
///                                    after the game window loses / regains focus, and the capture (rows 30, 38)
///   follows-game-sound               Game\MixerWatch.cs: our speaker keeps the built-in stations' path when the game's sound changes (rows 39, 48)
///   station-level                    here (below): our station plays a whole song as loud as a built-in station heard this session
///                                    (within 1 dB; ours = the whole song's loudness + our speaker's offset read against what the mod
///                                    handed on over 30 s of music, so the part of the song heard doesn't matter; the built-in
///                                    stations = their speaker over 120 s of their music this session) under the same game sound snapshot, on the
///                                    same speaker settings and mixer group, and the mod does not clip its audio (rows 48, 58);
///                                    no built-in station heard yet = no verdict until one is; no verdict either when the player
///                                    chose another level (LevelMatch off, Gain not 1.0) or a very dynamic song is quieter
///                                    because the level match's limiter caps held it back
///   speaker-restored                 Game\SpotifyPlayback.cs: after our station goes off, the radio player's speaker is back as
///                                    the game had it, read two frames after the release (row 48)
///   radio-filter-off / -on / -switch Game\FilterSelfTest.cs: our speaker follows the game's Custom Radio Filter option (route read
///                                    back from Unity); the sound is judged only at a live switch: the listener hears the high
///                                    band fall / rise 6 dB or more between the seconds before and after it (row 52)
///   stereo-highlight / stereo-lights Game\StereoCheck.cs: aiming at the stereo lights the game's own parts; the power lights
///                                    are at the game's power-on value while our station plays (rows 44, 32)
///   radio-back-on                    Game\RadioBackOn.cs: after the player's quick radio off / on, the check turns the radio off and
///                                    on 6 times by itself (power button): after each the music is heard at our speaker and the
///                                    display shows the song, not PAUSED (rows 57, 69)
/// </summary>
internal static class SelfTest
{
    public const string HandBackKey = "handback-sound";
    public const string BaselineKey = "game-station-sound";

    private const float FirstReadSeconds = 0.5f;
    private const float ReadEverySeconds = 0.25f; // 4 reads a second, only while a check runs
    private const int AudibleReadsToPass = 2;
    private const int SampleCount = 1024;

    private static string? _key;
    private static HiFi? _hifi;
    private static IntPtr _stationPtr;
    private static string _station = "?";
    private static string? _stationUrl;
    private static bool _internet;
    private static readonly AudioSource?[] _sources = new AudioSource?[3];
    private static float _elapsed, _nextRead, _startedAt, _loudest;
    private static int _audibleReads;
    private static string _heardOn = "", _heardClip = "", _lastWhy = "nothing read yet";
    private static bool _handBackPending, _extended;
    private static string? _rescueNote;           // the mod restarted the station during this hand-back (HandBack's rescue)
    private static float _rescueSilentFor;
    private static Il2CppStructArray<float>? _buffer;

    private static string? _errorUrl, _errorInfo;
    private static float _errorAt = -1f;

    // ---------- events ----------

    /// <summary>Our station started: no hand-back to judge until it goes off again.</summary>
    public static void OnOurStationOn()
    {
        _ours.Reset();
        _oursDone = false;
        _oursSettled = 0f;
        _fedHave = _restartsSeen = false;
        _handBackPending = false;
        _rescueNote = null;
        Cancel("our station is on");
    }

    /// <summary>Our station went off: the next game station that plays is judged as the hand-back.</summary>
    public static void OnOurStationOff(HiFi? hifi)
    {
        _handBackPending = true;
        _rescueNote = null;
        Cancel("our station went off");
        if (!Log.Verbose) return; // selftests run only with VerboseLog on
        if (hifi != null && !hifi.WasCollected && hifi.m_mode == HiFi.HiFiMode.Radio)
            Begin(HandBackKey, hifi, "our station handed the HiFi back");
        // Radio off / tape: the check starts when the game plays a station again (OnGameStationPlay).
    }

    /// <summary>HiFi.PlayCurrentRadioStation postfix with a game station selected.</summary>
    public static void OnGameStationPlay(HiFi hifi)
    {
        if (!Log.Verbose || hifi.m_mode != HiFi.HiFiMode.Radio || SpotifyStation.IsSelected()) return;
        string key = _handBackPending || _key == HandBackKey || SpotifyPlayback.Active ? HandBackKey : BaselineKey;
        Begin(key, hifi, "the game started the station");
    }

    /// <summary>
    /// HandBack's rescue restarted the game's station (the HiFi stayed queued on a change after our station): the
    /// hand-back failed, so this check can only FAIL, even if sound comes now (STANDARDS 1: no false passes).
    /// </summary>
    public static void OnRescue(float stuckSeconds, string what)
    {
        if (!Log.Verbose) return;
        _rescueNote = what;
        _rescueSilentFor = _key != null ? _elapsed : stuckSeconds;
        if (_key != null) Log.Debug($"Sound check '{_key}': the mod restarted '{_station}' after {_rescueSilentFor:F0} s of silence ({what}).");
    }

    /// <summary>HiFi.OnRadioPlayerErrorInfo for a game stream: kept so a FAIL can tell a down stream from our bug.</summary>
    public static void OnStreamError(RadioStation? station, string? info)
    {
        _errorUrl = station?.Url;
        _errorInfo = string.IsNullOrWhiteSpace(info) ? "(no details)" : info.Trim();
        _errorAt = Time.unscaledTime;
        if (_key != null) Log.Debug($"Sound check '{_key}': the game reported a stream error: {_errorInfo}");
    }

    // ---------- no-skip-note: the stereo display really shows the "can't skip" note ----------

    public const string NoSkipKey = "no-skip-note";
    private const float NoteReadAfterSeconds = 0.2f, NoteVerdictBySeconds = 1f;
    private static HiFiDisplay? _noteDisplay;
    private static string _noteText = "";
    private static float _noteStart;

    /// <summary>The ticker just put the "can't skip" note on the display: read it back within a second.</summary>
    public static void OnNoSkipNote(HiFiDisplay display, string note)
    {
        if (!Log.Verbose) return;
        _noteDisplay = display;
        _noteText = note;
        _noteStart = Time.unscaledTime;
    }

    private static void CheckNote()
    {
        var d = _noteDisplay;
        if (d == null) return;
        float t = Time.unscaledTime - _noteStart;
        if (t < NoteReadAfterSeconds) return;
        string shown = "";
        bool visible = false;
        try
        {
            var tmp = d.WasCollected ? null : d.m_displayText;
            if (tmp != null)
            {
                shown = (tmp.GetParsedText() ?? "").Trim();
                visible = tmp.enabled && tmp.gameObject.activeInHierarchy && tmp.alpha > 0.5f;
            }
        }
        catch (Exception e) { shown = "(unreadable: " + e.Message + ")"; }

        // The note is longer than the display and scrolls: the window must be a piece of it (the first words while it holds).
        if (visible && shown.Length >= 6 && _noteText.Contains(shown, StringComparison.Ordinal))
        {
            _noteDisplay = null;
            Log.Info($"SELFTEST PASS {NoSkipKey}: the stereo display shows '{shown}' ({t:F1} s after the note was raised; full note '{_noteText}').");
        }
        else if (t >= NoteVerdictBySeconds)
        {
            _noteDisplay = null;
            Log.Warn($"SELFTEST FAIL {NoSkipKey}: {t:F1} s after the note '{_noteText}' was raised the stereo display {(visible ? "shows" : "is not visible and shows")} '{shown}'.");
        }
    }

    // ---------- station-level: our station is as loud as the built-in stations (rows 48, 58) ----------
    //
    // A whole song must play as loud on our speaker as the built-in stations' songs on their speaker, whichever part of the
    // songs played while we listened (a verse reads quieter than a chorus). Reads: AudioSource.GetOutputData on the speaker,
    // both channels, 8192 samples = ~170 ms at 48 kHz, after the speaker's volume, 4 times a second of gameplay, K-weighted.
    //   built-in: the speaker's reads alone, integrated with BS.1770's gates over at least 120 s of built-in-station music this
    //             session (all built-in stations, across songs and visits; one meter per game sound snapshot). The game's songs
    //             are all mastered to -12 LUFS, and over 2 minutes the verse / chorus spread averages out (offline-checked:
    //             within 0.5 dB of the whole-song value). The game streams its songs (AudioClipLoadType.Streaming), so the clip's
    //             own samples can't be read (AudioClip.GetData): the speaker is all there is.
    //   ours:     the whole song's loudness plus the speaker's offset (SpeakerLoudness): each speaker read is paired with what
    //             the level match handed on over the same stretch (its K-weighted output between two reads; the jitter buffer
    //             delay only shifts the stretch a little and evens out), so the part of the song heard cancels; the song's
    //             loudness is the level match's whole-song measurement after its gain and limiter. 30 s of music.
    // Our side starts after our station's first 15 s of music (the level match settles), again after the buffer restarts or
    // the level match starts again (another app). GetOutputData reads the source's own output (after its volume, before its
    // mixer group), so the comparison also requires the same speaker settings and mixer group, and both sides must be measured
    // under the same game sound snapshot (MixerWatch). PASS = the two levels within 1 dB (StationLevel). Clipping is OUR
    // clipping, counted where it happens: samples the jitter buffer clamped to full scale while our side was measured
    // (AudioRingBuffer.WriteCounts); the read peak is only reported (a loud master peaks near 1.0). Less than 120 s of built-in
    // music heard = no verdict yet: the log says how much more, and the check is armed again the next time our station plays.

    public const string LevelKey = "station-level";
    private const int LevelSampleCount = 8192; // per channel per read (GetOutputData needs a power of two; 8192 is its largest)
    private static readonly SpeakerLoudness _ours = new();
    private static readonly Dictionary<string, SpeakerLoudness> _builtIn = new(); // game sound snapshot -> the built-in speaker's meter
    private static readonly HashSet<string> _builtInNames = new();                 // the built-in stations heard
    private static IntPtr _builtInLastPtr;
    private static bool _oursDone;
    private static float _oursSettled; // seconds of our station's music heard before the measurement starts (StationLevel.SettleSeconds)
    private static string? _oursSnap; // the game's sound snapshot our measurement ran under
    private static float _levelClock, _levelNextRead;
    private static int _levelRate;
    private static Il2CppStructArray<float>? _levelLeft, _levelRight;
    private static (long Written, long Clipped, long Resets) _clipStart; // the buffer's write counts at the first counted read of our measurement
    // Our fed signal: the level match's output tap at the last read; the restarts seen (buffer, level match) since the settle began.
    private static (double Energy, long Frames) _fedLast;
    private static bool _fedHave, _restartsSeen;
    private static long _ringResetsSeen;
    private static int _lmResetsSeen;

    private static void TickLevel()
    {
        if (!Log.Verbose || (SpotifyPlayback.Active && _oursDone)) return;
        if (PauseWatcher.InMenuPause || Time.timeScale == 0f) return; // only gameplay time counts
        _levelClock += Time.unscaledDeltaTime;
        if (_levelClock < _levelNextRead) return;
        _levelNextRead = _levelClock + ReadEverySeconds;
        if (!MixerWatch.SoundSettled) return; // the game's mixer is still blending to a new sound snapshot

        var hifi = SpotifyRadioMod.I?.HiFi;
        if (hifi == null || hifi.m_mode != HiFi.HiFiMode.Radio) return;
        if (SpotifyPlayback.Active) ReadOurs(hifi);
        else ReadBuiltIn(hifi);
    }

    private static string BuiltInNames => _builtInNames.Count == 0 ? "none" : "'" + string.Join("', '", _builtInNames) + "'";

    /// <summary>The built-in stations' speaker meter for a game sound snapshot (created on first use).</summary>
    private static SpeakerLoudness BuiltInMeter(string? snap)
    {
        string key = snap ?? "";
        if (!_builtIn.TryGetValue(key, out var m)) _builtIn[key] = m = new SpeakerLoudness();
        return m;
    }

    /// <summary>A built-in station (e.g. Gold Rock) plays a song on the built-in stations' speaker: add the read (all session long).</summary>
    private static void ReadBuiltIn(HiFi hifi)
    {
        var src = hifi.m_musicAudioSource;
        if (src == null || src.WasCollected || !src.isPlaying || src.mute || src.volume <= 0.0001f || src.clip == null) return;
        BaseRadioStationInstance? cur;
        try { cur = AudioManager.GetSelectedRadioStation(); } catch { cur = null; }
        if (cur == null || SpotifyStation.Is(cur)) return;
        if (cur.TryCast<InternetRadioStationInstance>() != null) return; // only the built-in (clip) stations are the reference
        string? snap = MixerWatch.CurrentSnapshot;
        var meter = BuiltInMeter(snap);
        if (!ReadSpeaker(src, out double speakerMs)) return;
        float peak = Math.Max(SoundLevel.Peak(_levelLeft!.AsSpan()), SoundLevel.Peak(_levelRight!.AsSpan()));
        bool wasEnough = meter.MusicSeconds >= StationLevel.BuiltInSeconds;
        if (!meter.AddSpeaker(speakerMs, StationLevel.RawPeak(peak, src.volume), ReadEverySeconds)) return;
        if (cur.Pointer != _builtInLastPtr) { _builtInLastPtr = cur.Pointer; _builtInNames.Add(StationGuard.NameOf(cur)); }
        if (wasEnough || meter.MusicSeconds < StationLevel.BuiltInSeconds) return;
        Log.Debug($"Level check: heard {meter.MusicSeconds:F0} s of built-in station music ({BuiltInNames}) under {MixerWatch.SoundText(snap)}: it plays at " +
                  $"{meter.SpeakerLufs:F1} LUFS at the speaker '{src.name}' (raw peak {meter.Peak:F2}); our station is compared with it from now on " +
                  "(it keeps adding up while a built-in station plays).");
    }

    /// <summary>
    /// The fed signal of one of our reads: the level match's K-weighted output since the last read (NaN for the first read,
    /// and after a gap of over a second, e.g. the pause menu, where the two would cover different stretches).
    /// </summary>
    private static double ReadFed(LevelMatch? lm)
    {
        if (lm == null) { _fedHave = false; return double.NaN; }
        var fed = lm.Fed;
        double ms = double.NaN;
        long frames = fed.Frames - _fedLast.Frames;
        if (_fedHave && frames > 0 && frames <= Math.Max(8000, _levelRate)) ms = (fed.Energy - _fedLast.Energy) / frames;
        _fedLast = fed;
        _fedHave = true;
        return ms;
    }

    private static void ReadOurs(HiFi hifi)
    {
        var src = SpotifyPlayback.Source;
        if (src == null || src.WasCollected || !src.isPlaying) return;
        if (SpotifyPlayback.FilterOn)
        {
            _oursDone = true;
            Log.Debug($"Level check: Custom Radio Filter is On, so our station plays with the game's old-radio sound on purpose (quieter, like the game's own custom stations); no verdict.");
            return;
        }
        var lm = SpotifyRadioMod.I?.Engine?.LevelMatch;
        var counts = SpotifyPlayback.Ring?.WriteCounts ?? default;
        int lmResets = lm?.Resets ?? 0;
        if (_restartsSeen && (counts.Resets != _ringResetsSeen || lmResets != _lmResetsSeen))
        {
            // The buffer started again (focus hand-back / app switch) or the level match did (another app, from 0 dB): settle again, then measure from there.
            if (_oursSettled > 0f || _ours.Pairs > 0)
                Log.Debug($"Level check: {(lmResets != _lmResetsSeen ? "the level match started again (another music app)" : "the mod's audio buffer restarted (focus or app change)")}; " +
                          $"our station's level is measured again after {StationLevel.SettleSeconds:F0} s of music.");
            _ours.Reset();
            _oursSettled = 0f;
        }
        _restartsSeen = true; _ringResetsSeen = counts.Resets; _lmResetsSeen = lmResets;

        bool read = ReadSpeaker(src, out double speakerMs);
        double fedMs = ReadFed(lm);
        if (!read) return;
        if (_oursSettled < StationLevel.SettleSeconds)
        {
            // The level match is still moving the gain towards the built-in stations' level: listen, don't measure yet.
            if (SpeakerLoudness.IsMusic(speakerMs)) _oursSettled += ReadEverySeconds;
            return;
        }
        // Our song's whole loudness as we hand it on; with the level match off, the fed stretch's own (no verdict then: the player's level).
        float reference = lm == null ? float.NaN : lm.Enabled ? lm.PlayedLufs : Loudness.Lufs(fedMs);
        bool counted = Sample(src, _ours, ref _oursSnap, speakerMs, fedMs, reference);
        if (counted && _ours.Pairs == 1) { _clipStart = counts; lm?.StartWindow(); } // the measurement (re)started with this read
        if (!counted || !_ours.Complete) return;
        _oursDone = true; // armed again the next time our station plays (OnOurStationOn)
        float ours = _ours.Lufs, peak = _ours.Peak;
        long written = counts.Written - _clipStart.Written, clipped = counts.Clipped - _clipStart.Clipped; // same buffer run (checked above)
        string oursParts = $"the song at {_ours.Reference:F1} LUFS as the mod hands it on, {_ours.OffsetDb:+0.0;-0.0;0.0} dB at the speaker";

        // The built-in stations heard under the same game sound as our measurement (in the cab, airlock, outside ...).
        var builtIn = BuiltInMeter(_oursSnap);
        if (builtIn.MusicSeconds < StationLevel.BuiltInSeconds)
        {
            float more = StationLevel.BuiltInSeconds - builtIn.MusicSeconds;
            Log.Info($"Level check: no verdict yet: the built-in stations have been heard for {builtIn.MusicSeconds:F0} s of the {StationLevel.BuiltInSeconds:F0} s needed " +
                     $"under {MixerWatch.SoundText(_oursSnap)}: play a built-in station such as Gold Rock there for {MathF.Ceiling(more):F0} s more, then our station again. " +
                     $"(Our station plays a whole song at {ours:F1} LUFS on '{src.name}': {oursParts}.)");
            return;
        }

        var music = hifi.m_musicAudioSource;
        var diff = music == null || music.WasCollected ? new List<string> { "the HiFi has no built-in stations' speaker to compare with" }
                                                       : SpotifyPlayback.DiffersFromBuiltIn(src, music);
        bool same = diff.Count == 0;
        float b = builtIn.SpeakerLufs;
        // The player chose another level (LevelMatch off, or Gain not 1.0): nothing to compare with the built-in stations.
        float userGain = SpotifyRadioMod.I?.Engine?.UserGain ?? 1f;
        string? playerLevel = lm == null ? null : !lm.Enabled ? "LevelMatch is false, so our station plays at the music app's own level"
            : Math.Abs(userGain - 1f) > 0.001f ? $"Gain is {userGain:0.##}, not 1.0, so our station plays {20f * MathF.Log10(Math.Max(userGain, 1e-4f)):+0.0;-0.0} dB from the built-in stations' level on purpose"
            : null;
        var lim = lm?.Window ?? default;
        bool? verdict = StationLevel.Verdict(ours, b, _ours.Complete && builtIn.MusicSeconds >= StationLevel.BuiltInSeconds, same, clipped, written, playerLevel != null, lim.CapHeldDb);

        string under = MixerWatch.Hooked ? $"both under {MixerWatch.SoundText(_oursSnap)}"
            : "the game's sound changes (cab / airlock / outside) are not tracked this run (VerboseLog was turned on after the game started), so the two may be under different game sounds";
        string level = $"our station plays a whole song at {ours:F1} LUFS ({oursParts}) vs the built-in stations at {b:F1} LUFS " +
                       $"(their speaker over {builtIn.MusicSeconds:F0} s of their songs: {BuiltInNames}): " +
                       $"difference {ours - b:+0.0;-0.0;0.0} dB, PASS within {StationLevel.ToleranceDb:0.0} dB; {under}";
        string settings = same ? "same speaker settings and mixer group as the built-in stations" : "speaker differs from the built-in stations': " + string.Join("; ", diff);
        string clip = written <= 0 ? $"the mod's buffer counted no samples written during the measurement, so its clipping could not be judged (raw peak {peak:F2})"
            : StationLevel.Clips(clipped, written)
                ? $"the mod clipped the music: {clipped} of {written} samples ({100.0 * clipped / written:0.###}%) were over full scale and cut off before the game got them (raw peak {peak:F2})"
                : $"no clipping by the mod: {clipped} of {written} samples over full scale during the measurement (raw peak {peak:F2}, reported only: a loud song peaks near 1.0)";
        string match = lm == null ? "" : lm.Enabled
            ? $" Level match: music {(float.IsNaN(lm.SongLufs) ? "not measured yet" : $"{lm.SongLufs:F1} LUFS")}, gain {lm.GainDb:+0.0;-0.0;0.0} dB; " +
              $"during the measurement the {lim.Text}."
            : " Level match is off (LevelMatch = false), so our station plays at the music app's own level.";
        string line = $"{LevelKey}: {level}, {settings}; {clip} (K-weighted, gated as BS.1770; ours over {_ours.MusicSeconds:F0} s of music after its first " +
                      $"{StationLevel.SettleSeconds:F0} s, its speaker read against what the mod handed on, on '{src.name}'; our speaker alone read {_ours.SpeakerLufs:F1} LUFS " +
                      "for the song part that played).";
        if (verdict == true)
            Log.Info("SELFTEST PASS " + line + " The level is read at the speaker, before the game's mixer; the same mixer group and speaker settings " +
                     "are what make the two equal at your ears." + match);
        else if (verdict == false)
            Log.Warn("SELFTEST FAIL " + line + (same && written > 0 && !StationLevel.Clips(clipped, written) && !StationLevel.Matches(ours, b)
                ? (ours < b ? " Our station is quieter than the built-in station." : " Our station is louder than the built-in station.") : "") + match);
        else if (playerLevel != null && same)
            Log.Info($"Level check: no verdict: {playerLevel}. {line}{match}");
        else if (same && StationLevel.CapExplains(ours, b, lim.CapHeldDb))
            Log.Info($"Level check: no verdict: this song is too dynamic to reach the game's loudness without squashing: the level match held its gain " +
                     $"{lim.CapHeldDb:0.0} dB down so the limiter cuts peaks by at most {LevelMatch.CapPeakDb:0} dB and the loud music by at most " +
                     $"{LevelMatch.CapAverageDb:0} dB on average; try another song. {line}{match}");
        else
            Log.Info($"Level check: no verdict: {line}{match}");
    }

    /// <summary>
    /// One read of the speaker (both channels) into <paramref name="meanSquare"/> (its K-weighted mean square,
    /// <see cref="SpeakerLoudness.Measure"/>). Reuses two buffers (no per-read allocation). False when it could not be read.
    /// </summary>
    private static bool ReadSpeaker(AudioSource src, out double meanSquare)
    {
        meanSquare = 0;
        if (_levelRate <= 0) { try { _levelRate = AudioSettings.outputSampleRate; } catch { return false; } }
        if (_levelRate <= 0) return false;
        _levelLeft ??= new Il2CppStructArray<float>(LevelSampleCount);
        _levelRight ??= new Il2CppStructArray<float>(LevelSampleCount);
        src.GetOutputData(_levelLeft, 0);
        src.GetOutputData(_levelRight, 1);
        meanSquare = SpeakerLoudness.Measure(_levelLeft.AsSpan(), _levelRight.AsSpan(), _levelRate);
        return true;
    }

    /// <summary>
    /// The last speaker read (<paramref name="speakerMs"/>, <see cref="ReadSpeaker"/>) paired with the fed signal over the same
    /// stretch (<paramref name="fedMs"/>) and the whole song's loudness (<paramref name="reference"/>) into the meter; true when
    /// it counted. The meter keeps the raw peak (before the speaker's volume). A change of the game's sound snapshot
    /// mid-measurement starts the meter again under the new one, so one measurement is always under one snapshot (<paramref name="snap"/>).
    /// </summary>
    private static bool Sample(AudioSource src, SpeakerLoudness meter, ref string? snap, double speakerMs, double fedMs, float reference)
    {
        string? now = MixerWatch.CurrentSnapshot;
        if (meter.MusicSeconds > 0f && !string.Equals(snap, now, StringComparison.Ordinal)) meter.Reset();
        if (meter.MusicSeconds <= 0f) snap = now;
        float peak = Math.Max(SoundLevel.Peak(_levelLeft!.AsSpan()), SoundLevel.Peak(_levelRight!.AsSpan()));
        return meter.Add(speakerMs, fedMs, reference, StationLevel.RawPeak(peak, src.volume), ReadEverySeconds);
    }

    // ---------- check ----------

    private static void Begin(string key, HiFi hifi, string why)
    {
        BaseRadioStationInstance? cur;
        try { cur = AudioManager.GetSelectedRadioStation(); } catch { cur = null; }
        if (cur == null || SpotifyStation.Is(cur)) { Cancel("no game station selected"); return; }

        bool sameCheck = _key == key && _stationPtr == cur.Pointer; // the game (re)started the station we already check
        _key = key;
        _hifi = hifi;
        _stationPtr = cur.Pointer;
        _station = StationGuard.NameOf(cur);
        var inet = cur.TryCast<InternetRadioStationInstance>();
        _internet = inet != null;
        _stationUrl = inet?.url;
        if (_internet)
        {
            _sources[0] = hifi.m_internetRadioPlayerAudioSource;
            _sources[1] = _sources[2] = null;
        }
        else
        {
            // The built-in station: HiFi.PlayCurrentRadioStation plays m_radioStationInstance on these three.
            _sources[0] = hifi.m_musicAudioSource;
            _sources[1] = hifi.m_radioStingAudioSource;
            _sources[2] = hifi.m_radioAdvertAudioSource;
        }
        if (!sameCheck)
        {
            // The window runs from the first start: a restart of the same station doesn't buy it more time.
            _elapsed = 0f;
            _startedAt = Time.unscaledTime;
            _extended = false;
        }
        _nextRead = _elapsed + FirstReadSeconds;
        _audibleReads = 0;
        _loudest = 0f;
        _heardOn = _heardClip = "";
        _lastWhy = "nothing read yet";
        _buffer ??= new Il2CppStructArray<float>(SampleCount);
        Log.Debug($"Sound check '{key}' {(sameCheck ? "restarted" : "started")} for '{_station}' ({Kind}; {why}).");
    }

    /// <summary>Call every frame. Costs nothing unless a check runs; then reads samples 4 times a second.</summary>
    public static void Tick()
    {
        SpotifyPlayback.TickRestoredCheck();
        if (_noteDisplay != null) CheckNote();
        TickLevel();
        FilterSelfTest.Tick();
        if (_key == null) return;
        if (!Log.Verbose) { Cancel("VerboseLog is off"); return; }
        if (PauseWatcher.InMenuPause || Time.timeScale == 0f) return; // only gameplay time counts
        _elapsed += Time.unscaledDeltaTime;
        if (_elapsed < _nextRead) return;
        _nextRead = _elapsed + ReadEverySeconds;

        var hifi = _hifi;
        if (hifi == null || hifi.WasCollected) { Cancel("HiFi gone"); return; }
        if (hifi.m_mode != HiFi.HiFiMode.Radio) { Cancel($"radio {hifi.m_mode}"); return; } // restarts when the game plays a station again
        if (SpotifyPlayback.Active) { Cancel("our station is on"); return; }
        var cur = AudioManager.GetSelectedRadioStation();
        if (cur == null || SpotifyStation.Is(cur)) { Cancel("our station is selected"); return; }
        if (cur.Pointer != _stationPtr) { Begin(_key, hifi, "you picked another station"); return; }

        Read();
        if (_audibleReads >= AudibleReadsToPass)
        {
            if (Rescued) FailRescued(hifi); else Pass();
            return;
        }
        var rp = hifi.m_radioPlayer;
        bool loading = rp != null && SoundCheckWindow.StillLoading(_internet, rp.isPlayback, rp.isBuffering, ErrorReported);
        switch (SoundCheckWindow.Next(_elapsed, loading, Rescued))
        {
            case SoundCheckWindow.Step.Fail: Fail(hifi); return;
            case SoundCheckWindow.Step.NoVerdictStillLoading:
                Log.Warn($"Sound check '{_key}': no verdict, '{_station}' was still loading after {SoundCheckWindow.LoadingSeconds:F0} s (the stream may be down).");
                Clear(); // a hand-back still to judge stays pending for the next station that plays
                return;
        }
        if (loading && _elapsed >= SoundCheckWindow.Seconds && !_extended)
        {
            _extended = true;
            Log.Debug($"Sound check '{_key}': '{_station}' is still loading after {SoundCheckWindow.Seconds:F0} s (radio player in playback and buffering, no stream error); " +
                      $"listening up to {SoundCheckWindow.LoadingSeconds:F0} s.");
        }
    }

    private static void Read()
    {
        bool anyPlaying = false;
        string why = "";
        for (int i = 0; i < _sources.Length; i++)
        {
            var src = _sources[i];
            if (src == null || src.WasCollected || !src.isPlaying) continue;
            var clip = src.clip;
            if (clip == null) continue;
            anyPlaying = true;
            string clipName = clip.name;
            if (clipName.StartsWith("SpotifyRadio.", StringComparison.Ordinal)) { why = $"speaker '{src.name}' still plays our station's clip"; continue; }
            if (src.mute || src.volume <= 0.0001f) { why = $"speaker '{src.name}' is muted / at volume 0"; continue; }

            src.GetOutputData(_buffer!, 0);
            float rms = SoundLevel.Rms(_buffer!.AsSpan());
            if (rms > _loudest) { _loudest = rms; _heardOn = src.name; _heardClip = clipName; }
            if (SoundLevel.IsAudibleRms(rms)) { _audibleReads++; return; }
            why = $"speaker '{src.name}' plays clip '{clipName}' but its output is silent ({SoundLevel.Dbfs(rms):F0} dBFS)";
        }
        if (!anyPlaying)
            why = _internet ? "the radio player's speaker is not playing a clip" : "none of the station's speakers (song / sting / advert) is playing a clip";
        _lastWhy = why;
    }

    private static void Pass()
    {
        Log.Info($"SELFTEST PASS {_key}: the player hears '{_station}' ({Kind}) on the HiFi speaker '{_heardOn}': clip '{_heardClip}', " +
                 $"level {SoundLevel.Dbfs(_loudest):F0} dBFS, {_elapsed:F1} s after it started" +
                 $"{(_key == HandBackKey ? ", after our station handed the HiFi back" : "")}.");
        Finish();
    }

    /// <summary>Sound, but only because the mod restarted the station: the hand-back itself failed.</summary>
    private static void FailRescued(HiFi hifi)
    {
        Log.Warn($"SELFTEST FAIL {_key}: silent for {_rescueSilentFor:F0} s; sound only came after the mod restarted the station ({_rescueNote}). " +
                 $"Then heard '{_station}' ({Kind}) on the HiFi speaker '{_heardOn}' at {SoundLevel.Dbfs(_loudest):F0} dBFS, {_elapsed:F1} s after it first started. {State(hifi)}.");
        Finish();
    }

    private static void Fail(HiFi hifi)
    {
        Log.Warn($"SELFTEST FAIL {_key}: no sound from '{_station}' ({Kind}) after {_elapsed:F0} s of gameplay" +
                 $"{(Rescued ? $", even after the mod restarted the station at {_rescueSilentFor:F0} s ({_rescueNote})" : "")}: {_lastWhy}. " +
                 $"{State(hifi)} | loudest read {(_loudest > 0 ? $"{SoundLevel.Dbfs(_loudest):F0} dBFS" : "silent")} | {ErrorText}.");
        Finish();
    }

    /// <summary>The rescue counts against the hand-back check only (it only runs after our station went off).</summary>
    private static bool Rescued => _rescueNote != null && _key == HandBackKey;

    private static void Finish()
    {
        if (_key == HandBackKey) { _handBackPending = false; _rescueNote = null; } // verdict reached
        Clear();
    }

    public static void Cancel(string why)
    {
        if (_key == null) return;
        Log.Debug($"Sound check '{_key}' for '{_station}' stopped ({why}); no verdict.");
        Clear();
    }

    private static void Clear()
    {
        _key = null;
        _hifi = null;
        _stationPtr = IntPtr.Zero;
        _sources[0] = _sources[1] = _sources[2] = null;
    }

    // ---------- state text ----------

    private static string Kind => _internet ? "internet station" : "built-in station";

    private static bool ErrorReported => _errorAt >= _startedAt && _errorInfo != null;

    private static string ErrorText
    {
        get
        {
            if (!ErrorReported) return "stream error: none reported";
            bool ours = _stationUrl != null && string.Equals(_errorUrl, _stationUrl, StringComparison.OrdinalIgnoreCase);
            return $"stream error reported by the game{(ours ? " for this station" : _internet ? " (for another stream)" : "")}: {_errorInfo}";
        }
    }

    private static string State(HiFi hifi)
    {
        var rp = hifi.m_radioPlayer;
        var st = rp?.Station;
        string player = rp == null ? "no radio player" :
            $"radio player on '{st?.Name ?? "nothing"}'{(st != null && SpotifyStation.IsUrl(st.Url) ? " (still our station's stream)" : "")} " +
            $"(playback {rp.isPlayback}, buffering {rp.isBuffering}, audio {rp.isAudioPlaying})";
        string speakers = "";
        for (int i = 0; i < _sources.Length; i++)
        {
            var s = _sources[i];
            if (s == null) continue;
            speakers += $" | speaker '{(s.WasCollected ? "?" : s.name)}': {SpotifyPlayback.Describe(s)}";
        }
        return $"State: station '{_station}', {player}, HiFi waiting for a stream to buffer: {hifi.isChangeStationQueued}{speakers}";
    }
}
#endif
