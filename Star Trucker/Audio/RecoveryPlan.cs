namespace SpotifyRadio.Audio;

/// <summary>
/// The recovery file's decisions (format "volume|app", one app; pure, offline-checked). The file is the only thing that
/// puts an app's Volume Mixer level back after a crash, so it is deleted only when the level it names is known to be back.
/// </summary>
public static class RecoveryPlan
{
    public enum FileStep { Keep, Delete, Write }

    /// <param name="FileApp">The app the file names (null: no file).</param>
    /// <param name="AppRunning">That app has a process now.</param>
    /// <param name="SessionsBack">Its audio sessions known to be back at their level (set back now, or already reading back).</param>
    /// <param name="AllEndpointsRead">Every playback device listed all its sessions when they were set back.</param>
    /// <param name="GoneUnrestored">Its sessions that closed (or could not be read) while turned down: never put back.</param>
    /// <param name="StillTurnedDown">Its sessions still turned down (a restore that failed and is tried again).</param>
    /// <param name="DuckingApp">The app the station turns down now, about to be written into the file (null: none).</param>
    public readonly record struct Situation(string? FileApp, bool AppRunning, int SessionsBack, bool AllEndpointsRead,
                                            int GoneUnrestored, int StillTurnedDown, string? DuckingApp);

    /// <param name="File">Keep the file, delete it, or write it for <see cref="Situation.DuckingApp"/>.</param>
    /// <param name="SaysRestored">The log may say the file's app is restored.</param>
    /// <param name="WarnFileApp">The file is rewritten for another app while the app it names is not known to be back: tell the player.</param>
    /// <param name="SaysClosedWhileDown">The file's app closed while turned down: its level is put back when it plays again.</param>
    public readonly record struct Plan(FileStep File, bool SaysRestored, bool WarnFileApp, bool SaysClosedWhileDown);

    /// <summary>The file's app is known to be back: some session reads back, every device was read, none closed while down, none left.</summary>
    public static bool Back(in Situation s) =>
        s.FileApp != null && s.SessionsBack > 0 && s.AllEndpointsRead && s.GoneUnrestored == 0 && s.StillTurnedDown == 0;

    public static Plan Decide(in Situation s)
    {
        if (s.DuckingApp != null)
        {
            bool other = s.FileApp != null && !string.Equals(s.FileApp, s.DuckingApp, StringComparison.OrdinalIgnoreCase);
            return new Plan(FileStep.Write, false, other && !Back(s), false);
        }
        if (s.FileApp == null) return new Plan(FileStep.Keep, false, false, false);
        if (Back(s)) return new Plan(FileStep.Delete, true, false, false);
        return new Plan(FileStep.Keep, false, false, s.GoneUnrestored > 0 && !s.AppRunning);
    }

    /// <summary>
    /// The level to remember as a session's own when it is first turned down. A session that already reads as turned
    /// down (at most 1.5 x the highest duck level, not 0) is left so by an earlier duck that was never put back: its level is not
    /// the player's. Then, in order: the level of another of the app's turned-down sessions, the recovery file's level
    /// (if it names this app), else 100%.
    /// </summary>
    public static float OriginalFor(float current, float duckLevel, float? otherTracked, float? fileLevel)
    {
        if (!ReadsDucked(current, duckLevel)) return current;
        if (otherTracked is { } o && !ReadsDucked(o, duckLevel)) return o;
        if (fileLevel is { } f && !ReadsDucked(f, duckLevel)) return f;
        return 1f;
    }

    /// <summary>
    /// A level that is (about) a duck level: at most 1.5 x the HIGHEST duck level any run can use (<see cref="MaxDuckLevel"/>),
    /// whatever DuckLevel is set to now, so a level left by an earlier run with another DuckLevel still counts as turned
    /// down (0.0015 = -56 dB: no Volume Mixer slider step, whose smallest is 1%, falls in it). 0 is the player's own
    /// setting (the slider at 0), never ours. duckLevel is kept for callers; it no longer narrows the band.
    /// </summary>
    public static bool ReadsDucked(float level, float duckLevel) => level > 0f && level <= MaxDuckLevel * 1.5f;

    /// <summary>DuckLevel's default: -80 dB, inaudible.</summary>
    public const float DefaultDuckLevel = 0.0001f;
    /// <summary>The highest DuckLevel used (-60 dB): a turned-down level must stay far below any level a player sets.</summary>
    public const float MaxDuckLevel = 0.001f;

    /// <summary>The DuckLevel setting as used: 0.000001 (-120 dB) to <see cref="MaxDuckLevel"/>; the default if not a number.</summary>
    public static float ClampDuckLevel(float level) => float.IsFinite(level) ? Math.Clamp(level, 0.000001f, MaxDuckLevel) : DefaultDuckLevel;

    /// <summary>Recovery passes in a row that read the file's app back (see <see cref="SteadyPasses"/>) before it counts as back.</summary>
    public const int SteadyPassesForBack = 3;

    /// <summary>
    /// Recovery passes in a row in which the app's readable sessions all read back at a normal level: nothing set, nothing
    /// failed, at least one already back. Such passes count as "back" after <see cref="SteadyPassesForBack"/> even when a
    /// playback device can't be read (it would keep the file for good); any other pass starts the count again.
    /// </summary>
    public static int SteadyPasses(int previous, int set, int alreadyBack, int failed) =>
        set == 0 && failed == 0 && alreadyBack > 0 ? previous + 1 : 0;
}
