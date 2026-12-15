#if SELFTESTS
// Test build only (SELFTESTS, row 61): in-game selftest code, left out of the release build players download.
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SpotifyRadio.Audio;
using SpotifyRadio.Media;
using UnityEngine;

namespace SpotifyRadio.Game;

/// <summary>
/// SELFTEST radio-back-on (rows 57, 69): radio off and quickly on again with our station must bring the music back, every
/// time. Started by the player's own quick radio off / on (back on within BackOnCheck.TriggerSeconds, VerboseLog on); then
/// the check turns the radio off and on by itself, through the stereo's power button the same way the player's press does
/// (HiFiToggleButton.OnInteract: the button flips and its wired event calls HiFi.DisableRadio / HiFi.EnableRadio):
/// BackOnCheck.Rounds rounds of off -> on 0.2 s later, then one burst of BackOnCheck.BurstOffOns off / ons back to back,
/// 0.2 s apart. After each, within BackOnCheck.VerdictBySeconds: the player hears our station (an audible run at our
/// speaker) AND the stereo display shows the song, not PAUSED (the rendered window judged with the whole text it scrolls,
/// BackOnCheck.Classify), at BackOnCheck.HoldSeconds or later (STANDARDS 1: what the player hears and sees).
/// One verdict line. Stopped with no verdict when the player touches the stereo (power button, second button, station
/// list, play / pause / skip), the station changes, the game pauses or loses focus, the app has no media session, or the
/// app reports no song name; if it stops (for any reason, an error too) right after its own off press, it presses the power
/// button once more so it never leaves the radio off (not when the stop is the player's own power press: that press already
/// turned it back on). Gives its verdict at most once per game session (a stopped run may start again, up to
/// MaxStarts times). Reads 4 times a second only while it runs; one reused sample buffer. Any error turns it off for the run.
/// </summary>
internal static class RadioBackOn
{
    public const string Key = "radio-back-on";
    private const float ReadEverySeconds = 0.25f;
    private const float FirstPressAfterSeconds = 1.5f; // after the player's own off / on
    private const float NextRoundAfterSeconds = 1f;
    private const float StationBackSeconds = 2f;       // our station must be on again this long after the radio came on
    private const int MaxStarts = 3;
    private const int SampleCount = 1024;

    private static bool _broken, _finished, _running, _pressing, _expectOn, _judging, _songKnown;
    private static int _starts, _round, _pressesLeft, _audibleRun;
    private static float _offAt = -1000f, _nextPressAt, _onAt, _nextRead, _loudest, _soundFrom;
    private static HiFi? _hifi;
    private static HiFiToggleButton? _button;
    private static BackOnCheck.Shown _shown;
    private static string _shownText = "", _shownWhole = "", _lastShown = "";
    private static readonly List<string> _results = new();
    private static Il2CppStructArray<float>? _buffer;

    private static bool IsBurst => _round > BackOnCheck.Rounds;
    private static string RoundName => IsBurst ? $"the burst of {BackOnCheck.BurstOffOns} off / ons" : $"round {_round}";

    /// <summary>Our station went off; <paramref name="radioOff"/>: because the radio was turned off.</summary>
    public static void OnStationOff(bool radioOff)
    {
        if (_running) { if (!radioOff) Stop("our station went off: the station changed"); return; } // the check's own off: expected
        _offAt = radioOff ? Time.unscaledTime : -1000f;
    }

    /// <summary>Our station started. After the player's own quick radio off / on, the check takes over.</summary>
    public static void OnStationOn(HiFi hifi)
    {
        if (_running) return; // the check's own on
        bool quick = Time.unscaledTime - _offAt <= BackOnCheck.TriggerSeconds;
        _offAt = -1000f;
        if (!quick || !Log.Verbose || _broken) return;
        if (_finished || _starts >= MaxStarts)
        {
            Log.Debug($"Radio back-on check: not run again ({(_finished ? "it gave its verdict" : $"stopped {MaxStarts} times")} this game session).");
            return;
        }
        var button = hifi.GetComponentInChildren<HiFiToggleButton>(true);
        if (button == null) { Log.Debug("Radio back-on check: not run, the stereo's power button was not found on the HiFi."); return; }
        _running = true;
        _starts++;
        _hifi = hifi;
        _button = button;
        _round = 1;
        _pressesLeft = 2;
        _expectOn = true;
        _judging = false;
        _nextPressAt = Time.unscaledTime + FirstPressAfterSeconds;
        _results.Clear();
        Log.Info($"Radio back-on check: turning the radio off and on {BackOnCheck.Rounds + BackOnCheck.BurstOffOns} times by itself; " +
                 "keep your hands off the stereo for ~30 s.");
    }

    /// <summary>The stereo's power button was pressed (the check's own presses don't count).</summary>
    public static void OnPowerButton()
    {
        if (!_running || _pressing) return;
        // The press flips the radio: right after the check's own off it is the player's press that turned the radio back on.
        Stop(_expectOn ? "you pressed the stereo's power button" : "you pressed the stereo's power button while the check had the radio off, so your press turned it back on",
             playerPressedPower: true);
    }

    /// <summary>No verdict: something the check can't judge happened (the player used the stereo, picked another app...).</summary>
    public static void Stop(string why) => Stop(why, playerPressedPower: false);

    private static void Stop(string why, bool playerPressedPower)
    {
        _offAt = -1000f;
        if (!_running) return;
        string backOn = playerPressedPower ? "" : TurnBackOn();
        End();
        Log.Debug($"Radio back-on check stopped, no verdict: {why}.{backOn}" +
                  (_starts < MaxStarts ? " It starts again at your next quick radio off / on." : ""));
    }

    /// <summary>
    /// When the check stops right after its own off press (its on press not made yet): press the power button once more,
    /// the same way as the check's own presses, so the check never leaves the radio off. Only when the stereo is still there
    /// and the radio is off; never throws. Returns the words for the stop line ("" when nothing was pending).
    /// </summary>
    private static string TurnBackOn()
    {
        if (_expectOn) return "";
        try
        {
            var hifi = _hifi;
            var button = _button;
            if (hifi == null || hifi.WasCollected || button == null || button.WasCollected)
                return " The check had just turned the radio off and can't reach the stereo any more: turn the radio back on.";
            if (hifi.m_mode != HiFi.HiFiMode.Off) return ""; // already on again (or not simply off): nothing to undo
            _pressing = true;
            try { button.OnInteract(); }
            finally { _pressing = false; }
            _expectOn = true;
            return " The check had just turned the radio off, so it turned it back on.";
        }
        catch (Exception e)
        {
            return $" The check had just turned the radio off, and turning it back on failed ({e.Message}): turn the radio back on.";
        }
    }

    /// <summary>Call every frame. Nothing unless the check runs.</summary>
    public static void Tick()
    {
        if (!_running || _broken) return;
        try { Step(); }
        catch (Exception e)
        {
            _broken = true;
            string backOn = TurnBackOn();
            End();
            Log.Warn($"Radio back-on check turned off for this run after an error: {e.Message.TrimEnd('.')}.{backOn}");
        }
    }

    private static void Step()
    {
        if (!Log.Verbose) { Stop("VerboseLog is off"); return; }
        if (PauseWatcher.InMenuPause || Time.timeScale == 0f) { Stop("the game was paused"); return; }
        var mod = SpotifyRadioMod.I;
        var hifi = _hifi;
        var button = _button;
        if (mod == null || hifi == null || hifi.WasCollected || button == null || button.WasCollected) { Stop("the stereo is gone"); return; }
        if (mod.Engine.HandedBack || !Application.isFocused) { Stop($"the game window lost focus, so {Config.AppName} went back to the PC speakers"); return; }
        if (!mod.Media.HasSession) { Stop($"{Config.AppName} has no media session, so the mod can't play or pause it"); return; }
        float now = Time.unscaledTime;

        if (_pressesLeft > 0)
        {
            if (now < _nextPressAt || !ModeAsPressed(hifi)) return;
            bool on = _pressesLeft % 2 == 1; // off first, then on
            _pressing = true;
            try { button.OnInteract(); } // what the player's press on the power button calls
            finally { _pressing = false; }
            _expectOn = on;
            _pressesLeft--;
            _nextPressAt = now + BackOnCheck.PressGapSeconds;
            if (_pressesLeft == 0) StartJudging(now);
            return;
        }

        if (!_judging || now < _nextRead) return;
        _nextRead = now + ReadEverySeconds;
        if (!ModeAsPressed(hifi)) return;
        float since = now - _onAt;
        if (!SpotifyPlayback.Active)
        {
            if (since >= StationBackSeconds)
                Done(false, $"{RoundName}: {since:F1} s after the check turned the radio back on, our station is not playing (the radio is {hifi.m_mode}, " +
                            $"station '{StationGuard.Shown(StationGuard.NameOf(AudioManager.GetSelectedRadioStation()))}'){Before()}.");
            return;
        }
        Read(mod.Media, since);
        switch (BackOnCheck.Round(since, _shown, _audibleRun, _songKnown))
        {
            case BackOnCheck.Verdict.Pass:
                _results.Add($"{RoundName}: heard {_soundFrom:F1} s after the radio came on ({Loudest()}), song shown at {since:F1} s");
                if (IsBurst)
                {
                    Done(true, $"the check turned the radio off and on {BackOnCheck.Rounds + BackOnCheck.BurstOffOns} times ({BackOnCheck.Rounds} rounds, then " +
                               $"{BackOnCheck.BurstOffOns} back to back, {BackOnCheck.PressGapSeconds:F1} s apart, with the stereo's power button): after each the player " +
                               $"hears our station again and the stereo display shows the song, not PAUSED. {string.Join("; ", _results)}.");
                    return;
                }
                _round++;
                _pressesLeft = IsBurst ? 2 * BackOnCheck.BurstOffOns : 2;
                _judging = false;
                _nextPressAt = now + NextRoundAfterSeconds;
                return;
            case BackOnCheck.Verdict.Fail:
                string display = _shown switch
                {
                    BackOnCheck.Shown.Paused => $"shows '{_shownText}' (part of '{_shownWhole}')",
                    BackOnCheck.Shown.Song => $"shows the song ('{_shownText}')",
                    _ => $"never showed the song (last shown '{_lastShown}')",
                };
                Done(false, $"{RoundName}: {since:F0} s after the check turned the radio back on, " +
                            (_audibleRun > 0 ? $"our speaker plays sound ({_audibleRun * ReadEverySeconds:F1} s in a row, loudest {Loudest()})"
                                             : $"our speaker is silent (loudest read {Loudest()})") +
                            $" and the stereo display {display}; {Config.AppName} reads as {(mod.Media.IsPlaying ? "playing" : "paused")}{Before()}.");
                return;
            case BackOnCheck.Verdict.NoVerdict:
                Stop($"{Config.AppName} reports no song name, so the display can't show one");
                return;
        }
    }

    /// <summary>The radio is as the check's last press left it (on / off); else something else changed it: no verdict.</summary>
    private static bool ModeAsPressed(HiFi hifi)
    {
        if ((hifi.m_mode == HiFi.HiFiMode.Radio) == _expectOn) return true;
        Stop($"the radio is {hifi.m_mode}, not {(_expectOn ? "on" : "off")} as the check's last press left it");
        return false;
    }

    private static void StartJudging(float now)
    {
        _judging = true;
        _onAt = now;
        _nextRead = now + ReadEverySeconds;
        _audibleRun = 0;
        _loudest = _soundFrom = 0f;
        _shown = BackOnCheck.Shown.Other;
        _shownText = _shownWhole = _lastShown = "";
        _songKnown = false;
    }

    /// <summary>One read of our speaker and of the text the stereo display renders.</summary>
    private static void Read(SpotifyMedia media, float since)
    {
        float rms = 0f;
        var src = SpotifyPlayback.Source;
        if (src != null && !src.WasCollected && src.isPlaying)
        {
            _buffer ??= new Il2CppStructArray<float>(SampleCount);
            src.GetOutputData(_buffer, 0);
            rms = SoundLevel.Rms(_buffer.AsSpan());
        }
        if (rms > _loudest) _loudest = rms;
        bool audible = SoundLevel.IsAudibleRms(rms);
        if (audible && _audibleRun == 0) _soundFrom = since;
        _audibleRun = audible ? _audibleRun + 1 : 0;

        var hifi = _hifi;
        var d = hifi == null || hifi.WasCollected ? null : hifi.m_hiFiDisplay;
        var tmp = d == null || d.WasCollected ? null : d.m_displayText;
        string shown = "";
        bool visible = false;
        if (tmp != null)
        {
            shown = (tmp.GetParsedText() ?? "").Trim();
            visible = tmp.enabled && tmp.gameObject.activeInHierarchy && tmp.alpha > 0.5f;
        }
        string title = media.Title, artist = media.Artist;
        _songKnown = !string.IsNullOrWhiteSpace(title);
        string song = _songKnown ? HiFiTicker.Sanitize(string.IsNullOrWhiteSpace(artist) ? title : $"{artist} - {title}") : "";
        string whole = HiFiTicker.Scrolling;
        var seen = visible ? BackOnCheck.Classify(shown, whole, song) : BackOnCheck.Shown.Other;
        if (seen != BackOnCheck.Shown.Other) { _shown = seen; _shownText = shown; _shownWhole = whole; }
        _lastShown = visible ? shown : $"(not visible) {shown}";
    }

    private static string Loudest() => _loudest > 0 ? $"{SoundLevel.Dbfs(_loudest):F0} dBFS" : "silence";

    private static string Before() => _results.Count == 0 ? "" : $"; before that: {string.Join("; ", _results)}";

    private static void Done(bool pass, string text)
    {
        if (pass) Log.Info($"SELFTEST PASS {Key}: {text}");
        else Log.Warn($"SELFTEST FAIL {Key}: {text}");
        _finished = true;
        End();
    }

    private static void End()
    {
        _running = _judging = _pressing = false;
        _pressesLeft = 0;
        _expectOn = true;
        _hifi = null;
        _button = null;
    }
}
#endif
