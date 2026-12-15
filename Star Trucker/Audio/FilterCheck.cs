#if SELFTESTS
// Test build only (SELFTESTS, row 61): in-game selftest code, left out of the release build players download.
namespace SpotifyRadio.Audio;

/// <summary>
/// "Does the player hear the Custom Radio Filter?" for SELFTEST radio-filter-on / radio-filter-off / radio-filter-switch
/// (row 52). The game's filter (its Music_CustomRadio mixer group) is an AM-radio sound: a low-pass near 2.4 kHz and a
/// high-pass near 1.1 kHz. So at the listener the high band (<see cref="HighLoHz"/>-<see cref="HighHiHz"/>) drops a lot
/// against the mid band (<see cref="MidLoHz"/>-<see cref="MidHiHz"/>, inside the filter's pass band) when it is switched
/// on, and comes back when it is switched off. Pure math on a spectrum (what Unity's AudioListener.GetSpectrumData returns:
/// magnitudes of evenly spaced bins from 0 Hz to half the sample rate), no Unity types, so tools\OfflineChecks checks it.
/// Each read takes our speaker's own ratio away from the listener's (<see cref="MixerEffectDb"/>), so the song's sound cancels;
/// <see cref="SameConditions"/> rules out a switch whose before and after differ in game volume or song, or a stale before.
/// </summary>
internal static class FilterCheck
{
    public const float MidLoHz = 1100f, MidHiHz = 2400f, HighLoHz = 4000f, HighHiHz = 10000f;

    /// <summary>Seconds between two reads of the listener (4 a second).</summary>
    public const float ReadEverySeconds = 0.25f;
    /// <summary>Audible reads in one measurement: about 3 s of music.</summary>
    public const int Reads = 12;
    /// <summary>The 'before' of a switch needs at least this many audible reads (2 s of music) since the last change.</summary>
    public const int MinBeforeReads = 8;
    /// <summary>How far the high / mid ratio must move, the expected way, for a switch to PASS (and the wrong way to FAIL).</summary>
    public const float MoveDb = 6f;
    /// <summary>Mid-band power below this counts as silence at the listener (about -90 dB): no reading.</summary>
    public const double SilentPower = 1e-9;
    /// <summary>The ratio of one read never goes below this (a high band of exactly zero).</summary>
    public const float FloorDb = -100f;

    /// <summary>
    /// The bins of <paramref name="bins"/> (spectrum length) whose frequency (bin i = i x sampleRate / 2 / bins) lies in
    /// [<paramref name="loHz"/>, <paramref name="hiHz"/>), the top clipped to half the sample rate. False when none does.
    /// </summary>
    public static bool BandBins(int sampleRate, int bins, float loHz, float hiHz, out int first, out int last)
    {
        first = 0; last = -1;
        if (sampleRate <= 0 || bins <= 0 || hiHz <= loHz) return false;
        double width = sampleRate / 2.0 / bins;
        first = (int)Math.Ceiling(loHz / width);
        last = (int)Math.Ceiling(hiHz / width) - 1; // the last bin strictly below hiHz
        if (last > bins - 1) last = bins - 1;
        if (first < 0) first = 0;
        return first <= last;
    }

    /// <summary>Power of a band: the sum of the squared magnitudes of its bins (NaN / infinite bins count as 0). 0 when the band is empty.</summary>
    public static double BandPower(ReadOnlySpan<float> spectrum, int sampleRate, float loHz, float hiHz)
    {
        if (!BandBins(sampleRate, spectrum.Length, loHz, hiHz, out int first, out int last)) return 0;
        double sum = 0;
        for (int i = first; i <= last; i++)
        {
            float v = spectrum[i];
            if (float.IsFinite(v)) sum += (double)v * v;
        }
        return sum;
    }

    /// <summary>
    /// The high band's power relative to the mid band's in dB (0 = equal, -20 = a hundred times weaker), never below
    /// <see cref="FloorDb"/>. Null when the listener is silent in the mid band (<see cref="SilentPower"/>) or a band has no
    /// bin at this sample rate: no reading.
    /// </summary>
    public static float? HighToMidDb(ReadOnlySpan<float> spectrum, int sampleRate)
    {
        if (!BandBins(sampleRate, spectrum.Length, MidLoHz, MidHiHz, out _, out _)) return null;
        if (!BandBins(sampleRate, spectrum.Length, HighLoHz, HighHiHz, out _, out _)) return null;
        double mid = BandPower(spectrum, sampleRate, MidLoHz, MidHiHz);
        if (!(mid >= SilentPower)) return null;
        double high = BandPower(spectrum, sampleRate, HighLoHz, HighHiHz);
        double db = high <= 0 ? FloorDb : 10.0 * Math.Log10(high / mid);
        return (float)Math.Max(FloorDb, db);
    }

    /// <summary>
    /// The mixer's effect on one read: the listener's high / mid ratio (<see cref="HighToMidDb"/> of
    /// AudioListener.GetSpectrumData) MINUS our speaker's (the same of AudioSource.GetSpectrumData: the source's output
    /// before its mixer group, so it carries the song but not the filter). The song's own brightness cancels out, so a song
    /// change across a switch can't fake or hide the filter. Null (skip the read) when either side has no valid ratio
    /// (silent, a band missing at this sample rate, NaN).
    /// </summary>
    public static float? MixerEffectDb(float? listenerDb, float? speakerDb)
    {
        if (listenerDb is not float l || speakerDb is not float s || !float.IsFinite(l) || !float.IsFinite(s)) return null;
        return l - s;
    }

    public enum Verdict { Pass, Fail, NoVerdict }

    /// <summary>
    /// A switch: filter on must make the mixer's effect on the high band (<see cref="MixerEffectDb"/>, averaged) fall, off must
    /// make it rise, by at least <see cref="MoveDb"/>, between the seconds right before and right after it. The song's own
    /// sound is taken out by the difference, so a dark or lo-fi song, or a song change, can't pass or fail on its own. The
    /// wrong way by that much is a FAIL; less either way is no verdict (game noise, or a listener reading that does not show
    /// the mixer's effects): never a PASS (STANDARDS 1). The only sound verdict for SELFTEST radio-filter-on / -off / -switch.
    /// </summary>
    public static Verdict Judge(bool filterOn, float beforeDb, float afterDb)
    {
        if (!float.IsFinite(beforeDb) || !float.IsFinite(afterDb)) return Verdict.NoVerdict;
        float move = afterDb - beforeDb;          // negative = the high band fell
        float expected = filterOn ? -move : move; // positive = the expected way
        if (expected >= MoveDb) return Verdict.Pass;
        if (expected <= -MoveDb) return Verdict.Fail;
        return Verdict.NoVerdict;
    }

    /// <summary>The game's Music and Master volume must each be at least this (as a fraction) for a read to count.</summary>
    public const float MinVolume = 0.10f;

    /// <summary>
    /// A game volume setting as a fraction 0-1: the game's Preferences may hold 0-1 or 0-100, so a value above 1.001 is
    /// taken as percent. NaN / infinite / negative read as 0 (not audible). Exactly 1 is ambiguous (100% on a 0-1 scale, or
    /// 1% on a 0-100 one) and is read as 100% (no change of behaviour). At worst a 1% setting on a 0-100 scale passes the
    /// <see cref="MinVolume"/> gate: the listener then hears mostly the truck, which the filter does not change, so the
    /// 6 dB rule gives no verdict, never a false PASS.
    /// </summary>
    public static float VolumeFraction(float value)
    {
        if (!float.IsFinite(value) || value <= 0f) return 0f;
        return value > 1.001f ? value / 100f : value;
    }

    /// <summary>
    /// True when the game's mix is loud enough to read the music at the listener: Music and Master volume both at least
    /// <see cref="MinVolume"/>. Below that the listener hears mostly the game's own sounds (engine, cab), which would count
    /// as the song (STANDARDS 1).
    /// </summary>
    public static bool LoudEnough(float musicVolume, float masterVolume) =>
        VolumeFraction(musicVolume) >= MinVolume && VolumeFraction(masterVolume) >= MinVolume;

    /// <summary>The game's Music or Master volume (fraction) may move at most this much between before and after.</summary>
    public const float MaxVolumeMove = 0.02f;
    /// <summary>The last 'before' read may be at most this old (seconds of unscaled time) when the change comes.</summary>
    public const float MaxBeforeAgeSeconds = 20f;

    /// <summary>Null when the last 'before' read is recent enough; else the reason for no verdict. NaN / infinite = unknown = stale.</summary>
    public static string? StaleBefore(float beforeAgeSeconds)
    {
        if (!float.IsFinite(beforeAgeSeconds)) return "the time of the last read before the switch is unknown";
        return beforeAgeSeconds > MaxBeforeAgeSeconds
            ? $"the before is from {beforeAgeSeconds:0} s ago (more than {MaxBeforeAgeSeconds:0} s: the music and the game's sound may have changed since)"
            : null;
    }

    /// <summary>
    /// Null when the game's Music and Master volume (fractions 0-1) moved at most <see cref="MaxVolumeMove"/> between the last
    /// 'before' read and an 'after' read; else the reason for no verdict. Unknown (NaN) on either side counts as moved.
    /// </summary>
    public static string? VolumeMoved(float beforeMusic, float beforeMaster, float afterMusic, float afterMaster)
    {
        if (!float.IsFinite(beforeMusic) || !float.IsFinite(beforeMaster) || !float.IsFinite(afterMusic) || !float.IsFinite(afterMaster))
            return "the game's Music / Master volume could not be read before and after the switch";
        const float eps = 1e-4f; // a 2-point slider step is not "more than 2 points" by float rounding
        string? which = Math.Abs(afterMusic - beforeMusic) > MaxVolumeMove + eps ? $"Music volume {beforeMusic * 100:0}% -> {afterMusic * 100:0}%"
                      : Math.Abs(afterMaster - beforeMaster) > MaxVolumeMove + eps ? $"Master volume {beforeMaster * 100:0}% -> {afterMaster * 100:0}%"
                      : null;
        return which == null ? null
            : $"the game's {which} between before and after the switch (more than {MaxVolumeMove * 100:0} points), which changes the music against the truck's own sounds";
    }

    /// <summary>
    /// Null when the song is the same before and after (title and artist), or when either side is unknown (blank title:
    /// this guard is then not used); else the reason for no verdict.
    /// </summary>
    public static string? SongChanged(string? beforeTitle, string? beforeArtist, string? afterTitle, string? afterArtist)
    {
        if (string.IsNullOrWhiteSpace(beforeTitle) || string.IsNullOrWhiteSpace(afterTitle)) return null;
        if (string.Equals(beforeTitle, afterTitle, StringComparison.Ordinal) && string.Equals(beforeArtist ?? "", afterArtist ?? "", StringComparison.Ordinal))
            return null;
        return $"the song changed between before ('{beforeTitle}') and after ('{afterTitle}')";
    }

    /// <summary>
    /// The conditions of a switch's before and after are the same (null) or the reason they are not (no verdict, never a
    /// PASS): the before not stale, the game's volume steady, the same song. Volumes are fractions; for the after pass the
    /// 'after' read furthest from the before.
    /// </summary>
    public static string? SameConditions(float beforeAgeSeconds, float beforeMusic, float beforeMaster, float afterMusic, float afterMaster,
                                         string? beforeTitle, string? beforeArtist, string? afterTitle, string? afterArtist) =>
        StaleBefore(beforeAgeSeconds)
        ?? VolumeMoved(beforeMusic, beforeMaster, afterMusic, afterMaster)
        ?? SongChanged(beforeTitle, beforeArtist, afterTitle, afterArtist);
}

/// <summary>
/// The three averages of SELFTEST radio-filter-*, kept in step: the listener's high / mid ratio, our speaker's, and their
/// difference (<see cref="FilterCheck.MixerEffectDb"/>, the one that is judged). A read with no valid ratio on either side
/// adds to none. Fixed arrays, no allocation per read; offline-checked.
/// </summary>
internal sealed class MixReadings
{
    public readonly BandAverage Listener, Speaker, Difference;

    public MixReadings(int capacity)
    {
        Listener = new BandAverage(capacity);
        Speaker = new BandAverage(capacity);
        Difference = new BandAverage(capacity);
    }

    public int Count => Difference.Count;
    public bool Full => Difference.Full;

    /// <summary>Adds one read; false (nothing added) when either side has no valid ratio.</summary>
    public bool Add(float? listenerDb, float? speakerDb)
    {
        if (FilterCheck.MixerEffectDb(listenerDb, speakerDb) is not float d) return false;
        Listener.Add(listenerDb!.Value);
        Speaker.Add(speakerDb!.Value);
        Difference.Add(d);
        return true;
    }

    public void Reset()
    {
        Listener.Reset();
        Speaker.Reset();
        Difference.Reset();
    }
}

/// <summary>
/// Average of the last <see cref="Capacity"/> high / mid readings (dB), for SELFTEST radio-filter-*: a rolling window
/// while our station plays (so a switch's 'before' is ready at once) and the 'after' of a switch. Fixed array, no
/// allocation per read; offline-checked.
/// </summary>
internal sealed class BandAverage
{
    private readonly float[] _db;
    private int _count, _next;

    public BandAverage(int capacity) => _db = new float[Math.Max(1, capacity)];

    public int Capacity => _db.Length;
    /// <summary>Readings in the window (at most <see cref="Capacity"/>).</summary>
    public int Count => _count;
    public bool Full => _count >= _db.Length;

    /// <summary>Adds one reading; the oldest drops out when the window is full. Non-finite readings are ignored.</summary>
    public void Add(float db)
    {
        if (!float.IsFinite(db)) return;
        _db[_next] = db;
        _next = (_next + 1) % _db.Length;
        if (_count < _db.Length) _count++;
    }

    /// <summary>Mean of the readings in the window; NaN when there is none.</summary>
    public float Average
    {
        get
        {
            if (_count == 0) return float.NaN;
            double sum = 0;
            for (int i = 0; i < _count; i++) sum += _db[i];
            return (float)(sum / _count);
        }
    }

    public void Reset() { _count = 0; _next = 0; }
}
#endif
