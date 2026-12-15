using MelonLoader;

namespace SpotifyRadio.Game;

public enum MediaAction { None, Game, PlayPause, Play, Pause, Next, Previous }

/// <summary>Settings live in UserData/MelonPreferences.cfg under [SpotifyRadio].</summary>
internal static class Config
{
    private static MelonPreferences_Category _cat = null!;

    public static MelonPreferences_Entry<string> StationName = null!;
    public static MelonPreferences_Entry<string> StationGenre = null!;
    public static MelonPreferences_Entry<string> LcdStationLabel = null!;
    public static MelonPreferences_Entry<string> CaptureApp = null!;
    public static MelonPreferences_Entry<bool> PauseOnGamePause = null!;

    public static MelonPreferences_Entry<bool> DuckSpotify = null!;
    public static MelonPreferences_Entry<float> DuckLevel = null!;
    public static MelonPreferences_Entry<float> Gain = null!;
    public static MelonPreferences_Entry<bool> LevelMatch = null!;
    public static MelonPreferences_Entry<string> PlaybackMode = null!;
    public static MelonPreferences_Entry<int> PrebufferMs = null!;
    public static MelonPreferences_Entry<int> DriftHeadroomMs = null!;
    public static MelonPreferences_Entry<int> CaptureSampleRate = null!;
    public static MelonPreferences_Entry<int> AudioStatsSeconds = null!;
    public static MelonPreferences_Entry<string> RadioFilter = null!;

    public static MelonPreferences_Entry<bool> PlayWhenTunedIn = null!;
    public static MelonPreferences_Entry<bool> PauseWhenTunedOut = null!;
    public static MelonPreferences_Entry<MediaAction> HiFiSecondaryButton = null!;
    public static MelonPreferences_Entry<MediaAction> ReselectStationInList = null!;

    public static MelonPreferences_Entry<bool> LcdUppercase = null!;
    public static MelonPreferences_Entry<float> LcdStationSeconds = null!;
    public static MelonPreferences_Entry<float> LcdTrackSeconds = null!;

    public static MelonPreferences_Entry<bool> FakeStreamCallbacks = null!;
    public static MelonPreferences_Entry<bool> VerboseLog = null!;

    public const string DefaultStationName = "Spotify";
    public const string DefaultGenre = "Live from Spotify";

    /// <summary>Display name of the chosen music app ("Spotify", "Brave", "foobar2000", ...).</summary>
    public static string AppName => MusicApps.DisplayName(AppProcessName);

    /// <summary>
    /// Station name in the list: StationName, except that the default "Spotify" follows the chosen app
    /// (picking Brave in the settings makes it the "Brave" station). A name you typed yourself is always kept.
    /// </summary>
    public static string EffectiveStationName =>
        string.IsNullOrWhiteSpace(StationName.Value) || StationName.Value.Trim().Equals(DefaultStationName, StringComparison.OrdinalIgnoreCase)
            ? AppName : StationName.Value;

    /// <summary>1.0.0's default genre (still found in settings files from that version).</summary>
    private const string OldDefaultGenre = "Live from your music app";

    /// <summary>
    /// True for every genre that is a default rather than the player's own words: today's "Live from Spotify",
    /// 1.0.0's "Live from your music app", or empty (any case, extra spaces). Old and new settings files then show
    /// the same label.
    /// </summary>
    private static bool IsDefaultGenre(string? g)
    {
        g = (g ?? "").Trim();
        return g.Length == 0 || g.Equals(DefaultGenre, StringComparison.OrdinalIgnoreCase) ||
               g.Equals(OldDefaultGenre, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What Init() stores for a StationGenre read from the settings file: any default becomes today's default.</summary>
    internal static string StoredGenre(string? g) => IsDefaultGenre(g) ? DefaultGenre : g!;

    /// <summary>Genre in the list: StationGenre; any default follows the app ("Live from Brave").</summary>
    public static string EffectiveGenre => IsDefaultGenre(StationGenre.Value) ? "Live from " + AppName : StationGenre.Value;

    /// <summary>
    /// LCD label: LcdStationLabel, or the station name when that is empty or just says "Spotify" (any case: older
    /// settings files have "SPOTIFY" there), so the display names the app that plays.
    /// </summary>
    public static string LcdLabel
    {
        get
        {
            string l = (LcdStationLabel.Value ?? "").Trim();
            return l.Length == 0 || l.Equals(DefaultStationName, StringComparison.OrdinalIgnoreCase) ? EffectiveStationName : LcdStationLabel.Value!;
        }
    }

    /// <summary>CaptureApp as a bare process name (no path, no .exe).</summary>
    public static string AppProcessName
    {
        get
        {
            string a = (CaptureApp.Value ?? "").Trim().Trim('"');
            a = Path.GetFileName(a);
            if (a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) a = a[..^4];
            return string.IsNullOrWhiteSpace(a) ? "Spotify" : a;
        }
    }

    /// <summary>
    /// Whether our station plays with the game's Custom Radio Filter (the old-radio sound of the game's own custom
    /// stations) or sounds like the built-in stations (row 52). <paramref name="radioFilterValue"/> is the RadioFilter
    /// setting: "On" / "Off" (any case, spaces around) force it; anything else ("Game", empty, junk) follows the game.
    /// Game: the game's Custom Radio Filter option now (<paramref name="gameOption"/>); if that can't be read, the group
    /// the game itself gave the radio speaker before our station took it (<paramref name="snapshotWasFiltered"/>: true =
    /// the filtered group, false = the plain one); if that is unknown too, the filter (the 1.0 behaviour).
    /// </summary>
    internal static bool FilterOn(string? radioFilterValue, bool? gameOption, bool? snapshotWasFiltered)
    {
        string v = (radioFilterValue ?? "").Trim();
        if (v.Equals("On", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Equals("Off", StringComparison.OrdinalIgnoreCase)) return false;
        return gameOption ?? snapshotWasFiltered ?? true;
    }

    /// <summary>
    /// The game's mixer group for its radio speaker when our station lets go (SpotifyPlayback.GameGroup): null = the group
    /// it had at takeover (the game's own state); true / false = the game's own rule (HiFi.Init / HiFi.OnPrefsChanged) for
    /// its Custom Radio Filter setting now: the Custom Radio Filter group / the plain radio group. Only when the setting
    /// was readable both at takeover and now and changed in between; otherwise the takeover group.
    /// </summary>
    internal static bool? ReleaseGroupFiltered(bool? settingAtTakeover, bool? settingNow) =>
        settingAtTakeover != null && settingNow != null && settingAtTakeover != settingNow ? settingNow : null;

    /// <summary>Writes the [SpotifyRadio] settings to MelonPreferences.cfg (only this mod's section).</summary>
    public static void Save()
    {
        try { _cat.SaveToFile(false); }
        catch (Exception e) { Log.Warn("Could not save settings: " + e.Message); }
    }

    public static void Init()
    {
        _cat = MelonPreferences.CreateCategory("SpotifyRadio", "Spotify Radio");

        // --- main settings ---
        StationName = _cat.CreateEntry("StationName", DefaultStationName,
            description: "Name of the station in the HiFi's station list. Leave it on \"Spotify\" and the station takes the name of the music app you pick (e.g. Brave, foobar2000).");
        CaptureApp = _cat.CreateEntry("CaptureApp", "Spotify",
            description: "Music app to play through the radio. Easiest: pick it in game (Settings > Audio > Radio Music App). " +
                         "Or type its program name without .exe: Spotify, chrome, msedge, firefox, brave, opera, foobar2000, MusicBee, AIMP, vlc, iTunes, AppleMusic, " +
                         "Microsoft.Media.Player for Media Player (Windows 11), \"YouTube Music\", TIDAL, Deezer, \"Amazon Music\"... Only that app's sound is captured. " +
                         "A browser plays all its tabs and web apps (e.g. the YouTube web app) through the radio.");
        PauseOnGamePause = _cat.CreateEntry("PauseOnGamePause", true,
            description: "true = the pause menu pauses the music and resumes it when you return (only if it was playing). " +
                         "A pause menu that opens because you alt-tabbed out leaves the music playing on your PC speakers. false = music keeps playing in the pause menu.");
        PlaybackMode = _cat.CreateEntry("PlaybackMode", "Stream",
            description: "Stream = normal. Filter = alternative audio path that can't be starved by frame-rate drops; try it if the music stutters.");

        // --- extras ---
        StationGenre = _cat.CreateEntry("StationGenre", DefaultGenre,
            description: "Genre shown in the radio station list. Leave it on \"Live from Spotify\" and it follows the music app (\"Live from Brave\").");
        // Any default (1.0.0's "Live from your music app", an empty value, other case) is stored as today's default,
        // so every settings file reads the same; EffectiveGenre turns it into "Live from <app>".
        if (StoredGenre(StationGenre.Value) != StationGenre.Value) StationGenre.Value = DefaultGenre;
        LcdStationLabel = _cat.CreateEntry("LcdStationLabel", "",
            description: "Station name shown on the stereo's display. Empty (or \"Spotify\") = the station name, which follows the music app.");

        DuckSpotify = _cat.CreateEntry("DuckSpotifyOnPC", true,
            description: "Turn the music app down in the Windows Volume Mixer while the station plays so it isn't heard twice. Restored afterwards.");
        DuckLevel = _cat.CreateEntry("DuckLevel", 0.0001f,
            description: "Mixer level the music app is set to while ducked (0.0001 = -80 dB, inaudible; at most 0.001 = -60 dB). The capture is amplified by 1/DuckLevel.");
        Gain = _cat.CreateEntry("Gain", 1.0f,
            description: "Extra volume on top of the station's level (1.0 = as loud as the built-in stations, e.g. Gold Rock; 0.5 = about 6 dB quieter; at most 8). " +
                         "With LevelMatch off, 1.0 = the music app's own level.");
        LevelMatch = _cat.CreateEntry("LevelMatch", true,
            description: "true = the station plays as loud as the built-in stations: it measures each song and slowly sets it to the game's own radio loudness " +
                         "(-12 LUFS), with a gentle limiter so loud peaks never crackle, for any app or song. " +
                         "Keep the app's own volume up: the station raises the music by at most 15 dB, and very dynamic songs stay a little quieter rather than being squashed. " +
                         "false = the music app's own level (often quieter than the built-in stations).");
        PrebufferMs = _cat.CreateEntry("PrebufferMs", 150,
            description: "Minimum audio cushion before playback starts / after a dropout. Grows automatically to cover Unity's read bursts.");
        DriftHeadroomMs = _cat.CreateEntry("DriftHeadroomMs", 200,
            description: "Extra audio allowed to pile up above the cushion before old audio is skipped (clock drift).");
        CaptureSampleRate = _cat.CreateEntry("CaptureSampleRate", 0,
            description: "0 = capture at Unity's output rate (Windows converts). Any other value captures at that rate and the mod resamples.");
        AudioStatsSeconds = _cat.CreateEntry("AudioStatsSeconds", 10,
            description: "With VerboseLog on: log an 'Audio stats' line this often while the station plays (0 = off).");
        // Hidden from mod managers (row 52): the in-game Custom Radio Filter row decides. Still read from and saved to the cfg.
        RadioFilter = _cat.CreateEntry("RadioFilter", "Game",
            description: "Leave this on Game: the in-game Settings > Audio > Custom Radio Filter row decides how the station sounds " +
                         "(Off = like the built-in stations, e.g. Gold Rock; On = the game's old-radio sound, like its own custom stations). " +
                         "Set On / Off only to force it: On = always the old-radio sound, Off = always like the built-in stations, whatever that row says.",
            is_hidden: true);

        PlayWhenTunedIn = _cat.CreateEntry("PlayWhenTunedIn", true,
            description: "Start the music app playing when you turn the radio on with its station, pick its station in the radio list, or pick " +
                         "it again while it is on. Nothing is sent if it is playing already. In the pause menu it starts when you go back to the game (PauseOnGamePause).");
        PauseWhenTunedOut = _cat.CreateEntry("PauseWhenTunedOut", true, description: "Send Pause to the music app when its station stops: the HiFi is turned off, another station is chosen, another music app is picked, or the game closes.");
        HiFiSecondaryButton = _cat.CreateEntry("HiFiSecondaryButton", MediaAction.Game,
            description: "What the HiFi button's secondary interaction does while the music app's station is playing: Game (normal), PlayPause, Play, Pause, Next, Previous, None.");
        ReselectStationInList = _cat.CreateEntry("ReselectStationInList", MediaAction.Next,
            description: "What happens when you pick the music app's station in the radio list while it is already on: Next (next song), " +
                         "Previous, Play, Pause, PlayPause, or None (nothing). With PlayWhenTunedIn on it also plays, unless this is Pause or PlayPause.");

        LcdUppercase = _cat.CreateEntry("LcdUppercase", true, description: "Show song/artist in upper case on the LCD.");
        LcdStationSeconds = _cat.CreateEntry("LcdStationSeconds", 2.5f, description: "How long the station name stays on the LCD.");
        LcdTrackSeconds = _cat.CreateEntry("LcdTrackSeconds", 4f, description: "How long the song/artist stays on the LCD.");

        FakeStreamCallbacks = _cat.CreateEntry("FakeStreamCallbacks", true,
            description: "Tell the HiFi the 'stream' started successfully (as Crosstales would). Disable if it causes odd HiFi behaviour.");
        VerboseLog = _cat.CreateEntry("VerboseLog", false,
            description: "true = detailed log (station changes, song names, audio stats) for troubleshooting / bug reports. false = only a few useful lines.");
    }
}
