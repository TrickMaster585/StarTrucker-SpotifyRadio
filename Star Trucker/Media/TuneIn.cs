namespace SpotifyRadio.Media;

/// <summary>
/// Whether to start the music app when its station starts, and after an app switch. Pure, offline-checked.
///
/// As in 1.0: with PlayWhenTunedIn on, the station start (radio on, or the station picked in the list) always asks for the
/// music to play; picking the station again while it is on does too (<see cref="AtRepick"/>). The mod's Play / Pause go by wanted state (SpotifyMedia.Want, PlayGoal, row 69): Play is sent only if the
/// app is not playing, and after a quick radio off / on the Pause from the off and the Play from the on never reach the app
/// back to back. The earlier "you paused it yourself, so it stays paused if the radio is back within 10 s" rule (row 57) is
/// gone (row 69): after a lost Play it took the mod's own failure for your pause and kept the music off.
/// </summary>
public static class TuneIn
{
    public enum Action
    {
        Nothing,
        Play,
        /// <summary>The game is in the pause menu: play when the player goes back to the game (the pause-menu resume).</summary>
        PlayOnUnpause,
    }

    public readonly record struct Decision(Action Action, string Why);

    /// <summary>
    /// At station start (radio on, or our station picked). Pause menu: with PauseOnGamePause the app starts when the player goes
    /// back to the game; without it, now. The <see cref="Decision.Why"/> text has no brackets: the caller puts it after a colon.
    /// </summary>
    public static Decision AtStart(bool playWhenTunedIn, bool inMenuPause, bool pauseOnGamePause, string app)
    {
        if (!playWhenTunedIn) return new(Action.Nothing, "PlayWhenTunedIn is off, so the mod never starts it");
        var d = new Decision(Action.Play, $"PlayWhenTunedIn is on; Play is sent only if {app} is not playing already");
        return OnPauseMenu(d, inMenuPause, pauseOnGamePause);
    }

    /// <summary>
    /// Our station picked again in the radio list while it is on (row 69: "picking the station must ALWAYS play"): its
    /// ReselectStationInList action (default Next; Game and None = no media action), and also Play when PlayWhenTunedIn is
    /// on, unless that action is itself Pause or PlayPause (the player chose that: only it is done) or Play (it plays already).
    /// Next does not change the play state, so the Play goal and the skip go together.
    /// </summary>
    public static (Game.MediaAction Action, bool AlsoPlay) AtRepick(bool playWhenTunedIn, Game.MediaAction configured)
    {
        var action = configured is Game.MediaAction.Game ? Game.MediaAction.None : configured;
        bool alsoPlay = playWhenTunedIn && action is not (Game.MediaAction.Pause or Game.MediaAction.PlayPause or Game.MediaAction.Play);
        return (action, alsoPlay);
    }

    /// <summary>
    /// After the player picks another music app while our station is on (Settings > Audio > Radio Music App): start the new
    /// app if the old one was playing (or about to, or paused by the pause menu) or PlayWhenTunedIn is on. The Settings menu
    /// is the pause menu: the new app waits for the unpause only when the pause menu pauses the music (PauseOnGamePause);
    /// otherwise it starts now.
    /// </summary>
    public static Action AfterAppSwitch(bool wasPlaying, bool playWhenTunedIn, bool inMenuPause, bool pauseOnGamePause) =>
        !(wasPlaying || playWhenTunedIn) ? Action.Nothing
        : inMenuPause && pauseOnGamePause ? Action.PlayOnUnpause
        : Action.Play;

    private static Decision OnPauseMenu(Decision d, bool inMenuPause, bool pauseOnGamePause)
    {
        if (d.Action != Action.Play || !inMenuPause) return d;
        return pauseOnGamePause ? new(Action.PlayOnUnpause, d.Why + "; the game is paused, so it starts when you go back to the game")
                                : new(Action.Play, d.Why + "; the game is paused, but PauseOnGamePause is off");
    }
}

#if SELFTESTS
/// <summary>
/// SELFTEST radio-back-on (rows 57, 69), the pure part: what the stereo display shows, and each round's verdict. Offline-checked.
/// The display scrolls a long text, so a window of it alone can't tell "PAUSED: song" from "song" (the window that starts
/// right after "PAUSED: " IS the song's opening: that misread a paused app as playing). So a window is judged together with
/// the whole text the display is scrolling: it must be part of it, and that whole text says paused or the song.
/// </summary>
public static class BackOnCheck
{
    public enum Shown { Other, Song, Paused }
    public enum Verdict { Wait, Pass, Fail, NoVerdict }

    /// <summary>The player's own radio off / on that starts the check: back on within this many seconds (real time).</summary>
    public const float TriggerSeconds = 5f;
    /// <summary>Off -> on, and between the presses of the burst.</summary>
    public const float PressGapSeconds = 0.2f;
    /// <summary>Rounds of one off / on each, then one burst of <see cref="BurstOffOns"/> off / ons back to back.</summary>
    public const int Rounds = 3, BurstOffOns = 3;
    /// <summary>Seconds (real time, from the last "on") each round has for the music to be back.</summary>
    public const float VerdictBySeconds = 8f;
    /// <summary>No PASS before this: a command still in flight would have landed and shown by then.</summary>
    public const float HoldSeconds = 4f;
    /// <summary>Audible reads in a row (4 a second) for "the music is heard".</summary>
    public const int AudibleRunToPass = 4;

    /// <summary>
    /// <paramref name="shown"/>: the text the display renders (trimmed); <paramref name="scrolling"/>: the whole text the display
    /// is showing a window of; <paramref name="song"/>: "ARTIST - TITLE" as the display writes it.
    /// </summary>
    public static Shown Classify(string shown, string scrolling, string song)
    {
        if (shown.Length == 0 || scrolling.IndexOf(shown, StringComparison.OrdinalIgnoreCase) < 0) return Shown.Other; // not a window of it
        if (song.Length > 0 && scrolling.Trim().Equals(song, StringComparison.OrdinalIgnoreCase)) return Shown.Song;
        if (scrolling.StartsWith("PAUSED", StringComparison.OrdinalIgnoreCase)) return Shown.Paused;
        return Shown.Other;
    }

    /// <summary>
    /// One round: the music must be heard (<paramref name="audibleRun"/> reads in a row) and the song shown (not PAUSED) at
    /// <see cref="HoldSeconds"/> or later after the radio came back on. An app that reports no song name can't show one: then
    /// only PAUSED on the display FAILs it, else no verdict.
    /// </summary>
    public static Verdict Round(float sinceOn, Shown lastShown, int audibleRun, bool songKnown) =>
        sinceOn >= HoldSeconds && lastShown == Shown.Song && audibleRun >= AudibleRunToPass ? Verdict.Pass
        : sinceOn < VerdictBySeconds ? Verdict.Wait
        : songKnown || lastShown == Shown.Paused ? Verdict.Fail
        : Verdict.NoVerdict;
}
#endif
