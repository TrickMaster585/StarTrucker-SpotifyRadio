#if SELFTESTS
// Test build only (SELFTESTS, row 61): in-game selftest code, left out of the release build players download.
namespace SpotifyRadio.Audio;

/// <summary>
/// "Can the player hear this?" for the in-game sound selftests (SELFTEST handback-sound / game-station-sound).
/// Pure math on a block of samples (what Unity's AudioSource.GetOutputData returns), no Unity types,
/// so tools\OfflineChecks compiles and checks it.
/// </summary>
internal static class SoundLevel
{
    /// <summary>
    /// Quietest RMS level that counts as sound: -60 dBFS. Music on a radio sits around -30..-10 dBFS;
    /// dither and decoder noise floors sit near -90 dBFS, far below.
    /// </summary>
    public const float AudibleRms = 0.001f;

    /// <summary>RMS of the block; samples that are NaN / infinite count as silence.</summary>
    public static float Rms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0f;
        double sum = 0;
        foreach (float v in samples)
            if (float.IsFinite(v)) sum += (double)v * v;
        return (float)Math.Sqrt(sum / samples.Length);
    }

    public static bool IsAudibleRms(float rms) => rms >= AudibleRms;

    public static bool IsAudible(ReadOnlySpan<float> samples) => IsAudibleRms(Rms(samples));

    /// <summary>Level in dB full scale, for log lines (-inf shown as -120).</summary>
    public static float Dbfs(float rms) => rms <= 1e-6f ? -120f : 20f * MathF.Log10(rms);

    /// <summary>Largest absolute sample of the block (1.0 = full scale); NaN / infinite samples are skipped.</summary>
    public static float Peak(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        foreach (float v in samples)
            if (float.IsFinite(v)) { float a = Math.Abs(v); if (a > peak) peak = a; }
        return peak;
    }
}

/// <summary>
/// One speaker's level for SELFTEST station-level (rows 58, 62 review). Our station (<see cref="Add"/>): how loud a WHOLE song plays at that speaker,
/// whichever part of the song was playing while we listened. A 30 s stretch of a -12 LUFS song can read 1 to 3 LU off
/// (verse vs chorus), so our speaker is not compared song part against song part. Instead every read pairs the speaker's
/// output (what the player hears) with what the mod handed Unity over the same stretch, both K-weighted the same way: the
/// speaker's OFFSET is the speaker reading minus the fed reading, summed over the reads (the song's content is in both, so it
/// cancels). The level is then the whole song's loudness (<see cref="Reference"/>: the level match's whole-song measurement
/// after its gain and limiter) plus that offset. The built-in stations (<see cref="AddSpeaker"/>): the game streams its songs,
/// so their samples can't be read; their speaker's reads alone are integrated over <see cref="StationLevel.BuiltInSeconds"/>
/// of music, long enough for the verse / chorus spread to average out (<see cref="SpeakerLufs"/>). Each speaker read is a
/// short block of the speaker's output (both channels, after the speaker's volume), K-weighted from rest (the first
/// <see cref="WarmupMs"/> only settle the filter), the reads integrated with BS.1770's gates. Pure, offline-checked.
/// </summary>
internal sealed class SpeakerLoudness
{
    /// <summary>Start of each read that only settles the K-weighting filter (its 38 Hz high pass needs ~40 ms).</summary>
    public const float WarmupMs = 40f;

    private readonly GatedLoudness _reads = new();
    private double _speakerSum, _fedSum, _referenceSum;

    /// <summary>Seconds of music counted so far (each counted read stands for the time since the last read).</summary>
    public float MusicSeconds { get; private set; }
    /// <summary>Largest sample seen in any read, music or not (1.0 = full scale); the caller passes the raw peak (<see cref="StationLevel.RawPeak"/>).</summary>
    public float Peak { get; private set; }
    /// <summary>Reads counted as music so far.</summary>
    public int Reads { get; private set; }
    /// <summary>Read pairs (speaker + fed signal) in the offset so far.</summary>
    public int Pairs { get; private set; }

    public bool Complete => MusicSeconds >= StationLevel.ListenSeconds;

    /// <summary>Gated integrated loudness of the speaker reads alone, LUFS (-120 when none): over 30 s it depends on the song part heard (reported only); over 120 s of the built-in songs it is their level.</summary>
    public float SpeakerLufs => _reads.Integrated;

    /// <summary>
    /// Speaker minus fed signal, dB, over all pairs (the speaker's volume and anything else between the two); -120 when music
    /// was fed but the speaker stayed silent; NaN when nothing was fed.
    /// </summary>
    public float OffsetDb => Pairs == 0 || !(_fedSum > 0) ? float.NaN
        : _speakerSum > 0 ? (float)(10.0 * Math.Log10(_speakerSum / _fedSum)) : -120f;

    /// <summary>The whole song's loudness, LUFS, averaged over the pairs (NaN when none).</summary>
    public float Reference => Pairs > 0 ? (float)(_referenceSum / Pairs) : float.NaN;

    /// <summary>How loud the whole song plays at this speaker: <see cref="Reference"/> + <see cref="OffsetDb"/> (NaN until both are known).</summary>
    public float Lufs => Reference + OffsetDb;

    /// <summary>K-weighted mean square of one read (both channels added; an empty <paramref name="right"/> = one channel).</summary>
    public static double Measure(ReadOnlySpan<float> left, ReadOnlySpan<float> right, int sampleRate)
    {
        int warm = (int)(Math.Max(8000, sampleRate) * WarmupMs / 1000f);
        return Loudness.BlockMeanSquare(left, sampleRate, warm) + (right.IsEmpty ? 0 : Loudness.BlockMeanSquare(right, sampleRate, warm));
    }

    /// <summary>True when a read of <paramref name="meanSquare"/> is music (above the absolute gate, -70 LUFS).</summary>
    public static bool IsMusic(double meanSquare) => Loudness.Lufs(meanSquare) >= Loudness.AbsoluteGateLufs;

    /// <summary>
    /// One speaker read (its <see cref="Measure"/>, <paramref name="meanSquare"/>) with the fed signal's K-weighted mean square
    /// over the same stretch (<paramref name="fedMeanSquare"/>) and the whole song's loudness (<paramref name="referenceLufs"/>),
    /// and the raw peak, standing for <paramref name="seconds"/>. The pair counts (in the offset and as music seconds) when
    /// either side is music (above -70 LUFS): a pause's tail counts on the side it is heard, and music fed but not heard (a
    /// silent speaker, dropouts) pulls the level down, so it can FAIL but never PASS. A read without a fed reading or a
    /// reference doesn't count at all (both parts must cover the same reads). True when it counted.
    /// </summary>
    public bool Add(double meanSquare, double fedMeanSquare, float referenceLufs, float rawPeak, float seconds)
    {
        if (float.IsFinite(rawPeak) && rawPeak > Peak) Peak = rawPeak;
        bool speakerOk = double.IsFinite(meanSquare) && meanSquare >= 0, fedOk = double.IsFinite(fedMeanSquare) && fedMeanSquare >= 0;
        if (!speakerOk || !fedOk || !float.IsFinite(referenceLufs) || !(IsMusic(meanSquare) || IsMusic(fedMeanSquare))) return false;
        _speakerSum += meanSquare;
        _fedSum += fedMeanSquare;
        _referenceSum += referenceLufs;
        Pairs++;
        MusicSeconds += seconds;
        if (_reads.Add(meanSquare)) Reads++;
        return true;
    }

    /// <summary>
    /// The built-in stations' side (SELFTEST station-level): one speaker read alone (its <see cref="Measure"/>), standing for
    /// <paramref name="seconds"/>; counted (music seconds, <see cref="SpeakerLufs"/>) when it is music. The game streams its
    /// songs, so there is no fed signal to pair it with: over <see cref="StationLevel.BuiltInSeconds"/> of its -12 LUFS songs
    /// the verse / chorus spread averages out. True when it counted.
    /// </summary>
    public bool AddSpeaker(double meanSquare, float rawPeak, float seconds)
    {
        if (float.IsFinite(rawPeak) && rawPeak > Peak) Peak = rawPeak;
        if (!double.IsFinite(meanSquare) || !_reads.Add(meanSquare)) return false;
        Reads++;
        MusicSeconds += seconds;
        return true;
    }

    public void Reset()
    {
        _reads.Reset();
        _speakerSum = _fedSum = _referenceSum = 0;
        MusicSeconds = 0f;
        Peak = 0f;
        Reads = 0;
        Pairs = 0;
    }
}

/// <summary>
/// Verdict of SELFTEST station-level (rows 48, 58): our station must sound AS LOUD as the game's built-in stations: the same
/// loudness within <see cref="ToleranceDb"/>. The level match brings every song to the built-in stations' -12 LUFS, so a whole
/// song must play equally loud at the two speakers. Fair and independent of which part of a song played: both sides are
/// measured at the speaker with the same meter (<see cref="SpeakerLoudness"/>): ours = the whole song's loudness plus the speaker's
/// offset, read against what the mod handed on, over <see cref="ListenSeconds"/> of music after its first <see cref="SettleSeconds"/>
/// (the level match is still moving the gain then); the built-in stations = their speaker over at least
/// <see cref="BuiltInSeconds"/> of their music this session (their songs are streamed: only the speaker can be read).
/// Clipping is OUR clipping, counted where it happens: samples the jitter buffer had to clamp to full scale
/// (AudioRingBuffer.WriteCounts) during the measurement; a loud master legitimately peaks near 1.0, so the read peak is
/// only reported, never judged. No verdict when the player chose another level (LevelMatch off, Gain not 1.0), or when our
/// station is quieter because the level match's caps held it back on a very dynamic song (<see cref="CapExplains"/>).
/// Pure, offline-checked.
/// </summary>
internal static class StationLevel
{
    /// <summary>Seconds of music each side is integrated over before a verdict.</summary>
    public const float ListenSeconds = 30f;
    /// <summary>Seconds of built-in station music (all built-in stations, all session) their speaker is integrated over before a verdict.</summary>
    public const float BuiltInSeconds = 120f;
    /// <summary>Seconds of our station's music after it starts that are not measured: the level match settles first (~8 s for a 5 dB gap).</summary>
    public const float SettleSeconds = 15f;
    /// <summary>Our station may differ from the built-in station by at most this much (either way) to PASS.</summary>
    public const float ToleranceDb = 1f;
    /// <summary>More than this share of the samples written during the measurement clamped to full scale is clipping (0.1%).</summary>
    public const double ClipShare = 0.001;

    /// <summary>
    /// Our clipping: more than <see cref="ClipShare"/> of the <paramref name="written"/> samples were clamped
    /// (<paramref name="clipped"/>). A single over-full-scale sample now and then is not heard; nothing written = no clipping.
    /// </summary>
    public static bool Clips(long clipped, long written) => clipped > 0 && clipped > written * ClipShare;

    /// <summary>
    /// The signal before the speaker's volume: the read peak divided by the speaker's volume (the read is after it). Reported
    /// only (a loud master peaks near 1.0 without our doing). A speaker at volume 0 reads silent: peak as read.
    /// </summary>
    public static float RawPeak(float peak, float volume) => volume > 0.0001f ? peak / volume : peak;

    /// <summary>Within <see cref="ToleranceDb"/> of the built-in station, either way.</summary>
    public static bool Matches(float oursLufs, float builtInLufs) => Math.Abs(oursLufs - builtInLufs) <= ToleranceDb;

    /// <summary>
    /// Our station is quieter than the built-in station by more than <see cref="ToleranceDb"/>, and the level match's caps
    /// explain it: they held the gain <paramref name="capHeldDb"/> under the match during the measurement (a very dynamic song
    /// plays quieter on purpose rather than being squashed), and the shortfall is within that plus <see cref="ToleranceDb"/>.
    /// </summary>
    public static bool CapExplains(float oursLufs, float builtInLufs, float capHeldDb) =>
        capHeldDb > 0f && oursLufs < builtInLufs - ToleranceDb && builtInLufs - oursLufs <= capHeldDb + ToleranceDb;

    /// <summary>
    /// Null (no verdict, never a PASS) when no built-in station was measured (<paramref name="builtInLufs"/> null) or when either
    /// side has less than <see cref="ListenSeconds"/> of music (<paramref name="enoughMusic"/> false). False (FAIL) when our
    /// speaker's settings differ from the built-in stations' speaker (<paramref name="sameSettings"/> false: with the filter Off
    /// the speaker copy failing is a real bug the player hears, row 50). Null when the player chose another level
    /// (<paramref name="playerLevel"/>: LevelMatch off or Gain not 1.0). False when we clipped (<see cref="Clips"/>:
    /// <paramref name="clipped"/> of <paramref name="written"/> samples clamped during the measurement) or when nothing was
    /// written (our clipping can't be judged while the speaker plays). True (PASS) within <see cref="ToleranceDb"/>. Null when
    /// quieter and the caps explain it (<see cref="CapExplains"/>, <paramref name="capHeldDb"/>). Otherwise false.
    /// </summary>
    public static bool? Verdict(float oursLufs, float? builtInLufs, bool enoughMusic, bool sameSettings, long clipped, long written,
                                bool playerLevel = false, float capHeldDb = 0f)
    {
        if (builtInLufs is not float b || !enoughMusic) return null;
        if (!sameSettings) return false;
        if (playerLevel) return null;
        if (written <= 0 || Clips(clipped, written)) return false;
        if (Matches(oursLufs, b)) return true;
        return CapExplains(oursLufs, b, capHeldDb) ? null : false;
    }
}

/// <summary>
/// How long a sound selftest listens before its verdict (pure, offline-checked). Silence after <see cref="Seconds"/> of
/// gameplay FAILs, except an internet stream that is genuinely still loading (radio player in playback AND buffering, no
/// stream error reported): it gets up to <see cref="LoadingSeconds"/>, and if it is still loading then, there is no
/// verdict (the stream may be down; not our bug). The row-41 signature (playback off, buffering on) is not loading:
/// it FAILs at <see cref="Seconds"/>. A check whose station the mod had to restart always FAILs at <see cref="Seconds"/>.
/// </summary>
internal static class SoundCheckWindow
{
    public enum Step { Listen, Fail, NoVerdictStillLoading }

    public const float Seconds = 10f, LoadingSeconds = 30f;

    public static bool StillLoading(bool internet, bool playback, bool buffering, bool errorReported) =>
        internet && playback && buffering && !errorReported;

    /// <summary>What to do after <paramref name="elapsed"/> gameplay seconds with no sound heard yet.</summary>
    public static Step Next(float elapsed, bool stillLoading, bool rescued)
    {
        if (elapsed < Seconds) return Step.Listen;
        if (!stillLoading || rescued) return Step.Fail;
        return elapsed < LoadingSeconds ? Step.Listen : Step.NoVerdictStillLoading;
    }
}
#endif
