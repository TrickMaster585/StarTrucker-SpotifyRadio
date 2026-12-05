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

    /// <summary>LCD label: LcdStationLabel, or StationName when that is empty.</summary>
    public static string LcdLabel => string.IsNullOrWhiteSpace(LcdStationLabel.Value) ? StationName.Value : LcdStationLabel.Value;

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

    public static void Init()
    {
        _cat = MelonPreferences.CreateCategory("SpotifyRadio", "Spotify Radio");

        // --- main settings ---
        StationName = _cat.CreateEntry("StationName", "Spotify",
            description: "Name of the station in the HiFi's station list (doesn't have to say Spotify).");
        CaptureApp = _cat.CreateEntry("CaptureApp", "Spotify",
            description: "Music app to play through the radio: its program name without .exe (Spotify, chrome, msedge, firefox, foobar2000...). Only that app's sound is captured.");
        PauseOnGamePause = _cat.CreateEntry("PauseOnGamePause", true,
            description: "true = the pause menu pauses the music and resumes it when you return (only if it was playing). false = music keeps playing in the pause menu.");
        PlaybackMode = _cat.CreateEntry("PlaybackMode", "Stream",
            description: "Stream = normal. Filter = alternative audio path that can't be starved by frame-rate drops; try it if the music stutters.");

        // --- extras ---
        StationGenre = _cat.CreateEntry("StationGenre", "Live from Spotify", description: "Genre shown in the radio station list.");
        // 1.0.0 shipped "Live from your music app" as the default; put untouched 1.0.0 settings back on the new default.
        if (StationGenre.Value == "Live from your music app") StationGenre.Value = "Live from Spotify";
        LcdStationLabel = _cat.CreateEntry("LcdStationLabel", "",
            description: "Station name shown on the stereo's display. Empty = use StationName.");

        DuckSpotify = _cat.CreateEntry("DuckSpotifyOnPC", true,
            description: "Turn Spotify down in the Windows Volume Mixer while the station plays so it isn't heard twice. Restored afterwards.");
        DuckLevel = _cat.CreateEntry("DuckLevel", 0.0001f,
            description: "Mixer level Spotify is set to while ducked (0.0001 = -80 dB, inaudible). The capture is amplified by 1/DuckLevel.");
        Gain = _cat.CreateEntry("Gain", 1.0f, description: "Extra gain applied to Spotify audio in-game (1.0 = Spotify's own level).");
        PrebufferMs = _cat.CreateEntry("PrebufferMs", 150,
            description: "Minimum audio cushion before playback starts / after a dropout. Grows automatically to cover Unity's read bursts.");
        DriftHeadroomMs = _cat.CreateEntry("DriftHeadroomMs", 200,
            description: "Extra audio allowed to pile up above the cushion before old audio is skipped (clock drift).");
        CaptureSampleRate = _cat.CreateEntry("CaptureSampleRate", 0,
            description: "0 = capture at Unity's output rate (Windows converts). Any other value captures at that rate and the mod resamples.");
        AudioStatsSeconds = _cat.CreateEntry("AudioStatsSeconds", 10,
            description: "With VerboseLog on: log an 'Audio stats' line this often while the station plays (0 = off).");
        RadioFilter = _cat.CreateEntry("RadioFilter", "Game",
            description: "Game = follow the game's 'custom radio filter' option, On = always use the in-cab radio filter, Off = never.");

        PlayWhenTunedIn = _cat.CreateEntry("PlayWhenTunedIn", true, description: "Send Play to Spotify when the Spotify station starts (HiFi on / station selected).");
        PauseWhenTunedOut = _cat.CreateEntry("PauseWhenTunedOut", true, description: "Send Pause to Spotify when the HiFi is turned off or another station is chosen.");
        HiFiSecondaryButton = _cat.CreateEntry("HiFiSecondaryButton", MediaAction.Game,
            description: "What the HiFi button's secondary interaction does while Spotify is playing: Game (normal), PlayPause, Play, Pause, Next, Previous, None.");
        ReselectStationInList = _cat.CreateEntry("ReselectStationInList", MediaAction.Next,
            description: "What happens when you select the Spotify station in the radio list while it is already playing.");

        LcdUppercase = _cat.CreateEntry("LcdUppercase", true, description: "Show song/artist in upper case on the LCD.");
        LcdStationSeconds = _cat.CreateEntry("LcdStationSeconds", 2.5f, description: "How long the station name stays on the LCD.");
        LcdTrackSeconds = _cat.CreateEntry("LcdTrackSeconds", 4f, description: "How long the song/artist stays on the LCD.");

        FakeStreamCallbacks = _cat.CreateEntry("FakeStreamCallbacks", true,
            description: "Tell the HiFi the 'stream' started successfully (as Crosstales would). Disable if it causes odd HiFi behaviour.");
        VerboseLog = _cat.CreateEntry("VerboseLog", false,
            description: "true = detailed log (station changes, song names, audio stats) for troubleshooting / bug reports. false = only a few useful lines.");
    }
}
