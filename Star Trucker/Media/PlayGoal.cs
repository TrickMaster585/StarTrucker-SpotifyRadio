namespace SpotifyRadio.Media;

/// <summary>
/// Play / pause by wanted state (row 69). Pure (no Windows, no Unity): the media worker runs it, and so do the offline checks
/// against fake apps.
///
/// The bug it fixes: radio off sent Pause and radio on 0.1 s later sent Play; Spotify was still busy with the Pause, so the
/// Play was lost (or, if Spotify treats both as a toggle, merged away) and the music stayed paused. So every play / pause
/// the mod wants goes through one goal: the mod says what it wants (<see cref="Set"/>); the worker reads the app's real state
/// right before deciding and sends a command only when the app is NOT already in that state (never a toggle, never a command
/// that matches the current state: an app that toggles would flip it). After any command it waits <see cref="SettleMs"/>
/// before sending again (a new goal in that time only changes the goal), then reads again: matched = done, else one retry;
/// still not matched after the retry's settle = give up. A state the app reports while it changes songs (Changing, or
/// anything that is not clearly playing, paused or stopped) is read again, not taken for paused.
///
/// After the app has read as wanted it is watched until <see cref="WatchMs"/> after the last command, for one case only: the
/// mod's own OPPOSITE command landing late (e.g. the radio-off Pause, when the goal turned to Play before it landed). A flip
/// after the mod's last command was the goal itself (or the mod sent none) is the player's own pause / play (media key, the
/// app): it is left alone and the goal ends.
/// </summary>
public sealed class PlayGoal
{
    /// <summary>
    /// After a command, no other command and no verdict for this long. Spotify's state changed 0.15-0.65 s after a command in
    /// the Dec 15 log (the report includes up to 0.5 s of song-info polling); 1 s leaves room above that, so a read after the
    /// settle sees the command's result, and two commands never reach the app closer than this.
    /// </summary>
    public const long SettleMs = 1000;
    /// <summary>Keep reading this long after the last command: the mod's own opposite command landing late still gets corrected.</summary>
    public const long WatchMs = 3000;
    /// <summary>Commands per goal: the first one and one retry.</summary>
    public const int MaxSends = 2;
    /// <summary>How often the state is read while a goal is watched (a cheap local Windows call).</summary>
    public const long CheckEveryMs = 100;
    /// <summary>
    /// A state that is not clearly playing or paused (Changing...) is read again for at most this long; after that it counts
    /// as not playing (what Windows' "is it playing" says), so a goal never hangs on an app stuck in it.
    /// </summary>
    public const long UnclearMaxMs = 2000;
    private const long Never = long.MinValue / 4;

    /// <summary>The app's state as read from Windows' media controls.</summary>
    public enum Read
    {
        /// <summary>Paused or stopped.</summary>
        Paused,
        Playing,
        /// <summary>Changing songs, opening, closed: not clearly either. Read again.</summary>
        Unclear,
    }

    public enum Step
    {
        /// <summary>Settling, or the state was unclear: read again at <see cref="NextCheckAt"/>.</summary>
        Wait,
        /// <summary>
        /// (<see cref="Decide"/> only) The app reads as wanted, and a command could still land late: keep watching. <see cref="Next"/>
        /// turns it into <see cref="Matched"/> the first time, then <see cref="Wait"/>.
        /// </summary>
        Watching,
        /// <summary>The app reads as wanted for the first time (still watched until <see cref="WatchMs"/> after the last command).</summary>
        Matched,
        SendPlay,
        SendPause,
        /// <summary>The app reads as wanted and nothing can land late any more: the goal is settled.</summary>
        Done,
        /// <summary>Still not as wanted after <see cref="MaxSends"/> commands: stop trying.</summary>
        GiveUp,
        /// <summary>
        /// The app read as wanted, then flipped, and the mod's last command was the goal itself (or none): not a late command of
        /// the mod's but the player's own pause / play (media key, the app). Left as it is; the goal ends.
        /// </summary>
        ChangedElsewhere,
        /// <summary>The app has no media session: nothing to play or pause; the goal is dropped.</summary>
        NoSession,
    }

    /// <summary>
    /// The decision (pure). <paramref name="read"/>: the app's state read just now; <paramref name="msSinceLastSent"/>: since the
    /// last play / pause sent to this app (any goal; huge = never); <paramref name="sendsSoFar"/>: commands sent for this goal;
    /// <paramref name="matched"/>: the app has read as wanted since the last command; <paramref name="lastSentPlay"/>: the last
    /// command the mod sent this app (true = Play, false = Pause, null = none).
    /// </summary>
    public static Step Decide(bool wantPlay, Read read, long msSinceLastSent, int sendsSoFar, bool matched, bool? lastSentPlay)
    {
        if (msSinceLastSent < SettleMs || read == Read.Unclear) return Step.Wait;
        bool readsPlaying = read == Read.Playing;
        if (readsPlaying == wantPlay) return msSinceLastSent < WatchMs ? Step.Watching : Step.Done;
        // It read as wanted, then flipped: only the mod's own opposite command landing late is corrected.
        if (matched && lastSentPlay != !wantPlay) return Step.ChangedElsewhere;
        if (sendsSoFar >= MaxSends) return Step.GiveUp;
        return wantPlay ? Step.SendPlay : Step.SendPause;
    }

    /// <summary>What is wanted (true = playing), or null when nothing is pending.</summary>
    public bool? Goal { get; private set; }
    /// <summary>The caller's id of the current goal (the mod's Want counter).</summary>
    public int GoalId { get; private set; }
    /// <summary>Why it is wanted, for the log ("station on").</summary>
    public string Why { get; private set; } = "";
    /// <summary>Commands sent for the current goal.</summary>
    public int Sends { get; private set; }
    /// <summary>When the last play / pause was sent to this app (any goal).</summary>
    public long LastSentAt { get; private set; } = Never;
    /// <summary>The last command sent to this app (any goal): true = Play, false = Pause, null = none yet.</summary>
    public bool? LastSentPlay { get; private set; }
    /// <summary>The state read reached the goal (logged once; cleared by a new goal or a new command).</summary>
    public bool Matched { get; private set; }
    /// <summary>When <see cref="Next"/> wants to run again.</summary>
    public long NextCheckAt { get; private set; }
    private long _unclearFrom = Never;

    public bool Due(long now) => Goal != null && now >= NextCheckAt;

    /// <summary>A new goal: the budget starts again; the settle of a command already sent still holds.</summary>
    public void Set(bool play, int id, string why, long now)
    {
        Goal = play;
        GoalId = id;
        Why = why;
        Sends = 0;
        Matched = false;
        _unclearFrom = Never;
        NextCheckAt = now;
    }

    /// <summary>Nothing pending any more (the last command's settle still holds).</summary>
    public void Clear() => Goal = null;

    /// <summary>Another app: nothing pending, and nothing sent to it yet.</summary>
    public void Forget()
    {
        Goal = null;
        Sends = 0;
        Matched = false;
        LastSentAt = Never;
        LastSentPlay = null;
        _unclearFrom = Never;
    }

    /// <summary>
    /// One step at <paramref name="now"/>. <paramref name="read"/> is called (once) only after the settle: the app's state read
    /// fresh. On SendPlay / SendPause the caller sends that command now. Never returns <see cref="Step.Watching"/>.
    /// </summary>
    public Step Next(long now, bool hasSession, Func<Read> read)
    {
        if (Goal is not bool want) return Step.Done;
        if (!hasSession) { Goal = null; return Step.NoSession; }
        long since = now - LastSentAt;
        if (since < SettleMs) { NextCheckAt = LastSentAt + SettleMs; return Step.Wait; }
        var state = read();
        if (state != Read.Unclear) _unclearFrom = Never;
        else if (_unclearFrom == Never) _unclearFrom = now;
        else if (now - _unclearFrom >= UnclearMaxMs) state = Read.Paused; // stuck: go by "not playing"
        var step = Decide(want, state, since, Sends, Matched, LastSentPlay);
        switch (step)
        {
            case Step.Wait:
                NextCheckAt = now + CheckEveryMs;
                break;
            case Step.Watching:
                NextCheckAt = now + CheckEveryMs;
                if (Matched) return Step.Wait;
                Matched = true;
                return Step.Matched;
            case Step.SendPlay:
            case Step.SendPause:
                Sends++;
                LastSentAt = now;
                LastSentPlay = step == Step.SendPlay;
                Matched = false;
                _unclearFrom = Never;
                NextCheckAt = now + SettleMs;
                break;
            case Step.Done:
            case Step.GiveUp:
            case Step.ChangedElsewhere:
                Goal = null;
                break;
        }
        return step;
    }
}
