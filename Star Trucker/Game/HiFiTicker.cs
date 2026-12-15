using System.Globalization;
using System.Text;
using Il2Cpp;
using SpotifyRadio.Audio;
using SpotifyRadio.Media;
using UnityEngine;

namespace SpotifyRadio.Game;

/// <summary>
/// Owns the HiFi LCD while the Spotify station plays. Rather than going through the game's display
/// queue (whose state machine we can't see and which didn't show our messages), it writes the text
/// straight into the LCD's TextMeshPro every frame, alternating the station label and a scrolling
/// "ARTIST - SONG". The game's own display code is blocked meanwhile (see Patches), and anything that
/// still overwrites the text is logged.
/// </summary>
internal static class HiFiTicker
{
    private enum Phase { Station, Track, Note }

    private static HiFiDisplay? _display;
    private static string? _track;          // sanitized track text currently cycling
    private static Phase _phase;
    private static float _phaseTime;
    private static string? _lastWritten;
    private static int _overwrites;
    private static float _nextOverwriteLog;
    private static bool _textWasEnabled;
    private static float _textAlpha = 1f;
    private static int _noteSeen = int.MinValue; // SpotifyMedia.SkipNoteVersion last looked at
#if SELFTESTS
    /// <summary>The whole text the display showed a window of at the last render (SELFTEST radio-back-on: a scrolled window alone can't tell "PAUSED: song" from "song").</summary>
    internal static string Scrolling { get; private set; } = "";
#endif

    /// <summary>True while the mod owns this display (used by patches to block the game's writes).</summary>
    public static bool Owns(HiFiDisplay? d) =>
        SpotifyPlayback.Active && d != null && _display != null && !_display.WasCollected && d.Pointer == _display.Pointer;

    public static void Begin(HiFi hifi)
    {
        _display = hifi.m_hiFiDisplay;
        _track = null;
        _lastWritten = null;
        _overwrites = 0;
        _noteSeen = int.MinValue;
        if (_display == null)
        {
            Log.Warn("LCD: HiFi has no HiFiDisplay; song info can't be shown.");
            return;
        }
        var tmp = _display.m_displayText;
        _textWasEnabled = tmp != null && tmp.enabled;
        _textAlpha = tmp != null ? tmp.alpha : 1f;
        Log.Debug($"TAKEOVER: LCD: text object '{(tmp != null ? HiFiDiagnostics.PathOf(tmp.transform) : "NULL")}', " +
                 $"{MaxChars(_display)} chars wide, scrollRate {_display.m_scrollRate}, state {_display.m_state}, " +
                 $"was showing '{tmp?.text}'");
        _display.Clear();
        StartPhase(Phase.Station);
    }

    /// <summary>Show the station name again (after the music app changed while the station plays).</summary>
    public static void ShowStation()
    {
        if (_display == null) return;
        _track = null;
        StartPhase(Phase.Station);
    }

    public static void End(HiFi? hifi)
    {
        var d = _display;
        _display = null;
        _track = null;
        _lastWritten = null;
        if (d == null || d.WasCollected) return;
        try
        {
            d.Clear();
            var tmp = d.m_displayText;
            if (tmp != null)
            {
                tmp.text = "";
                tmp.alpha = _textAlpha;
                // We force the text on while Spotify plays; give the game back the state it had.
                // With the radio off it stays off, otherwise the game's display code takes it from here.
                bool radioOn = hifi != null && !hifi.WasCollected && hifi.m_mode != HiFi.HiFiMode.Off;
                tmp.enabled = _textWasEnabled || radioOn;
            }
            if (hifi != null && !hifi.WasCollected) hifi.RefreshDisplay(); // runs now that we no longer own it
            Log.Debug($"RELEASE: LCD handed back to the game (state {d.m_state}, text enabled {tmp?.enabled}).");
        }
        catch (Exception e) { Log.Warn("LCD release: " + e.Message); }
    }

    /// <summary>Call every frame (LateUpdate) while Spotify is active.</summary>
    public static void Render(SpotifyMedia media, SpotifyAudioEngine engine)
    {
        var d = _display;
        if (d == null || d.WasCollected) return;
        var tmp = d.m_displayText;
        if (tmp == null) return;

        string track = Sanitize(TrackText(media, engine));
        if (track != _track)
        {
            _track = track;
            Log.Debug($"LCD track text -> '{track}'");
            if (_phase != Phase.Note) StartPhase(Phase.Track); // a note being read is not cut short
        }

        // The app can't skip (or ignored it): say so on the display for about 3 s.
        int noteVersion = media.SkipNoteVersion;
        if (_noteSeen == int.MinValue) _noteSeen = noteVersion;
        else if (noteVersion != _noteSeen)
        {
            _noteSeen = noteVersion;
            StartPhase(Phase.Note);
#if SELFTESTS
            SelfTest.OnNoSkipNote(d, SpotifyMedia.SkipNoteText);
#endif
        }

        int width = MaxChars(d);
        string label = Sanitize(Config.LcdLabel);
        _phaseTime += Time.unscaledDeltaTime;

        string visible, whole;
        if (_phase == Phase.Note)
        {
            visible = Scroll(whole = SpotifyMedia.SkipNoteText, width, _phaseTime, ScrollRate(d), out bool noteDone);
            if (noteDone) StartPhase(Phase.Track);
        }
        else if (_phase == Phase.Station)
        {
            visible = Fit(whole = label, width);
            if (_phaseTime >= Config.LcdStationSeconds.Value) StartPhase(Phase.Track);
        }
        else
        {
            visible = Scroll(whole = _track ?? "", width, _phaseTime, ScrollRate(d), out bool done);
            if (done) StartPhase(Phase.Station);
        }
#if SELFTESTS
        Scrolling = whole;
#endif

        string current = tmp.text ?? "";
        if (_lastWritten != null && current != _lastWritten)
        {
            _overwrites++;
            if (Time.unscaledTime >= _nextOverwriteLog)
            {
                _nextOverwriteLog = Time.unscaledTime + 5f;
                Log.Debug($"LCD: something else overwrote the text with '{current}' (total {_overwrites}); rewriting.");
            }
        }
        if (current != visible) tmp.text = visible;
        if (tmp.alpha < 1f) tmp.alpha = 1f;
        if (!tmp.enabled) { tmp.enabled = true; Log.Debug("LCD: text component was disabled; enabled it."); }
        _lastWritten = visible;
    }

    private static void StartPhase(Phase p)
    {
        _phase = p;
        _phaseTime = 0;
        Log.Debug(p == Phase.Station ? $"LCD <- '{Sanitize(Config.LcdLabel)}'"
            : p == Phase.Note ? $"LCD <- '{SpotifyMedia.SkipNoteText}' (the app can't skip)"
            : $"LCD <- '{_track}'");
    }

    /// <summary>Static if it fits; otherwise hold, scroll one char at a time to the end, hold. done = pass finished.</summary>
    private static string Scroll(string text, int width, float t, float charsPerSec, out bool done)
    {
        const float hold = 1.2f;
        if (text.Length <= width)
        {
            done = t >= Config.LcdTrackSeconds.Value;
            return Fit(text, width);
        }
        int steps = text.Length - width;
        float scrollTime = steps / charsPerSec;
        done = t >= hold + scrollTime + hold;
        int offset = t <= hold ? 0 : Math.Min(steps, (int)((t - hold) * charsPerSec));
        return text.Substring(offset, width);
    }

    private static string Fit(string s, int width) => s.Length >= width ? s[..width] : s.PadRight(width);

    private static int MaxChars(HiFiDisplay d)
    {
        int n = d.m_maxCharacters;
        return n is > 0 and < 200 ? n : 16;
    }

    private static float ScrollRate(HiFiDisplay d)
    {
        float r = d.m_scrollRate;
        return r is > 0.5f and < 60f ? r : 6f;
    }

    private static string TrackText(SpotifyMedia media, SpotifyAudioEngine engine)
    {
        switch (engine.Status)
        {
            case SpotifyAudioEngine.State.SpotifyNotRunning: return Config.AppName + " NOT RUNNING";
            case SpotifyAudioEngine.State.Error: return Config.AppName + " CAPTURE ERROR";
        }
        if (!media.HasSession) return Config.LcdLabel;
        if (string.IsNullOrWhiteSpace(media.Title)) return media.IsPlaying ? Config.LcdLabel : "PAUSED";

        string text = string.IsNullOrWhiteSpace(media.Artist) ? media.Title : $"{media.Artist} - {media.Title}";
        return media.IsPlaying ? text : "PAUSED: " + text;
    }

    /// <summary>The LCD font is basic: strip accents, drop anything non-ASCII, optionally upper-case.</summary>
    internal static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c is >= ' ' and <= '~' ? c : c is '‘' or '’' ? '\'' : c is '–' or '—' ? '-' : ' ');
        }
        string r = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // '<' would start a TextMeshPro rich-text tag.
        r = r.Replace('<', '(').Replace('>', ')');
        return Config.LcdUppercase.Value ? r.ToUpperInvariant() : r;
    }
}
