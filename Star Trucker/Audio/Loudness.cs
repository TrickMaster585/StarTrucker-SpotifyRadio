namespace SpotifyRadio.Audio;

/// <summary>
/// Loudness as ITU-R BS.1770 measures it (the LUFS that music apps and broadcasters use): each channel goes through the
/// K-weighting filter (a high shelf of +4 dB above ~1.7 kHz, then a high pass at ~38 Hz), the mean squares of the channels are
/// added (left and right weigh 1.0) and loudness = -0.691 + 10 log10(sum). A 997 Hz sine at full scale in one channel reads
/// -3.01 LUFS. Pure math, no Unity types (offline-checked).
/// </summary>
internal static class Loudness
{
    /// <summary>
    /// The game's own radio loudness: its 16 built-in station songs (Gold Rock etc., AudioClips in
    /// scriptableobjects_assets_all_*.bundle, 44.1 kHz stereo), decoded and measured with BS.1770 K-weighting and gating, ALL
    /// read -12.0 LUFS integrated (-14.9 dBFS RMS on average, peaks -0.8 to -0.9 dBFS, one at -1.9). Music apps normalise to
    /// -14 LUFS (Spotify 'Normal', YouTube) or lower, so the app's own level is 2 to 5 dB under the built-in stations.
    /// </summary>
    public const float GameRadioLufs = -12f;
    /// <summary>The level most music apps normalise to (Spotify 'Normal', YouTube): what the level match expects before it has heard a song.</summary>
    public const float MusicAppLufs = -14f;
    /// <summary>BS.1770 absolute gate: blocks below this are silence (pause, between songs) and don't count.</summary>
    public const float AbsoluteGateLufs = -70f;
    /// <summary>BS.1770 relative gate: blocks this far below the ungated average (quiet passages) don't count.</summary>
    public const float RelativeGateLu = 10f;

    /// <summary>Loudness of a K-weighted mean square (summed over the channels); -120 for silence.</summary>
    public static float Lufs(double meanSquare) => meanSquare <= 1e-15 ? -120f : (float)(-0.691 + 10.0 * Math.Log10(meanSquare));

    /// <summary>The K-weighted mean square that reads <paramref name="lufs"/>.</summary>
    public static double MeanSquare(float lufs) => Math.Pow(10.0, (lufs + 0.691) / 10.0);

    /// <summary>dB to a linear gain factor.</summary>
    public static float Gain(float db) => MathF.Pow(10f, db / 20f);

#if SELFTESTS
    /// <summary>
    /// K-weighted mean square of one block of one channel, the filter starting from rest; the first
    /// <paramref name="warmup"/> samples only settle the filter (the high pass needs ~40 ms) and are not counted.
    /// 0 when nothing is left to count. NaN / infinite samples count as silence.
    /// </summary>
    public static double BlockMeanSquare(ReadOnlySpan<float> samples, int sampleRate, int warmup)
    {
        if (samples.Length <= warmup) return 0;
        var k = new KWeighting(sampleRate);
        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            float v = samples[i];
            double y = k.Process(float.IsFinite(v) ? v : 0f);
            if (i >= warmup) sum += y * y;
        }
        return sum / (samples.Length - warmup);
    }

#endif
}

/// <summary>
/// BS.1770 K-weighting filter for one channel at any sample rate: stage 1 a high shelf (+4 dB, 1681.97 Hz), stage 2 a
/// high pass (38.135 Hz), both biquads with the coefficients computed for the rate (the formulas libebur128 uses; at 48 kHz
/// they equal the coefficients printed in BS.1770). A struct: no allocation, the caller keeps one per channel.
/// </summary>
internal struct KWeighting
{
    private readonly double _b0, _b1, _b2, _a1, _a2;     // stage 1 (shelf)
    private readonly double _c1, _c2;                     // stage 2 (high pass; numerator 1, -2, 1)
    private double _x1, _x2, _y1, _y2, _z1, _z2;          // stage 1 input / output history, stage 2 output history (its input = stage 1 output)

    public KWeighting(int sampleRate)
    {
        double fs = Math.Max(8000, sampleRate);
        // Stage 1: high shelf.
        double f0 = 1681.974450955533, g = 3.999843853973347, q = 0.7071752369554196;
        double k = Math.Tan(Math.PI * f0 / fs);
        double vh = Math.Pow(10.0, g / 20.0), vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1.0 + k / q + k * k;
        _b0 = (vh + vb * k / q + k * k) / a0;
        _b1 = 2.0 * (k * k - vh) / a0;
        _b2 = (vh - vb * k / q + k * k) / a0;
        _a1 = 2.0 * (k * k - 1.0) / a0;
        _a2 = (1.0 - k / q + k * k) / a0;
        // Stage 2: high pass.
        f0 = 38.13547087602444; q = 0.5003270373238773;
        k = Math.Tan(Math.PI * f0 / fs);
        a0 = 1.0 + k / q + k * k;
        _c1 = 2.0 * (k * k - 1.0) / a0;
        _c2 = (1.0 - k / q + k * k) / a0;
        _x1 = _x2 = _y1 = _y2 = _z1 = _z2 = 0;
        // Stage 2's numerator (1, -2, 1) is applied unnormalised, as BS.1770 prints it (gain 1 in the pass band).
    }

    public double Process(double x)
    {
        double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1; _x1 = x;
        double z = y - 2.0 * _y1 + _y2 - _c1 * _z1 - _c2 * _z2;
        _y2 = _y1; _y1 = y;
        _z2 = _z1; _z1 = z;
        // Denormal guard: a long silence decays the history into denormals, which are slow on x86.
        if (Math.Abs(_z1) < 1e-25) { _z1 = 0; if (Math.Abs(_z2) < 1e-25) _z2 = 0; }
        if (Math.Abs(_y1) < 1e-25) { _y1 = 0; if (Math.Abs(_y2) < 1e-25) _y2 = 0; }
        return z;
    }

    public void Reset() { _x1 = _x2 = _y1 = _y2 = _z1 = _z2 = 0; }
}

/// <summary>
/// BS.1770 integrated (gated) loudness over many blocks: blocks under the absolute gate (-70 LUFS) are dropped, and of the rest
/// only those within 10 LU of their average count. Blocks are kept in a fixed histogram (0.1 LU bins from -70 to +10 LUFS,
/// with the exact power summed per bin), so adding a block and reading the loudness never allocate and the memory is fixed
/// however long the music plays; the relative gate falls on a bin edge (within 0.1 LU of BS.1770's exact gate).
/// Each block has a weight: equal weights give BS.1770's integrated loudness; weights that grow block by block (with
/// <see cref="Scale"/> now and then to keep the numbers small) give a measurement that forgets old music (the level match).
/// A block may carry a second power, "after" (the same block after the limiter): <see cref="IntegratedAfter"/> integrates it
/// over exactly the blocks the gates keep for <see cref="Integrated"/>.
/// </summary>
internal sealed class GatedLoudness
{
    private const float Low = Loudness.AbsoluteGateLufs, High = 10f, Step = 0.1f;
    private static readonly int Bins = (int)((High - Low) / Step);
    private readonly double[] _weight = new double[Bins], _power = new double[Bins], _after = new double[Bins];
    private double _totalWeight, _totalPower;

    /// <summary>Total weight of the blocks counted (above the absolute gate).</summary>
    public double Weight => _totalWeight;

    /// <summary>Adds a block (its K-weighted mean square) with a weight (e.g. 1 per block). False when it is under the absolute gate.</summary>
    public bool Add(double meanSquare, double weight = 1) => Add(meanSquare, weight, meanSquare);

    /// <summary>
    /// Adds a block with a weight and its power after the limiter (<paramref name="after"/>, K-weighted mean square); the gates
    /// go by <paramref name="meanSquare"/>. False when it is under the absolute gate.
    /// </summary>
    public bool Add(double meanSquare, double weight, double after)
    {
        float l = Loudness.Lufs(meanSquare);
        if (!(l >= Low) || !(weight > 0)) return false;
        int bin = Math.Min(Bins - 1, (int)((l - Low) / Step));
        _weight[bin] += weight;
        _power[bin] += meanSquare * weight;
        _after[bin] += (double.IsFinite(after) && after > 0 ? after : 0) * weight;
        _totalWeight += weight;
        _totalPower += meanSquare * weight;
        return true;
    }

    /// <summary>Multiplies every weight by <paramref name="factor"/> (the loudness doesn't change): keeps growing weights small.</summary>
    public void Scale(double factor)
    {
        _totalWeight *= factor;
        _totalPower *= factor;
        for (int i = 0; i < Bins; i++)
        {
            _weight[i] *= factor; _power[i] *= factor; _after[i] *= factor;
            // Blocks so old they weigh almost nothing: zero them (and take them off the totals), so repeated rescaling never
            // leaves denormals, which are slow on x86.
            if (_weight[i] < 1e-200 && _weight[i] != 0)
            {
                _totalWeight = Math.Max(0, _totalWeight - _weight[i]); _totalPower = Math.Max(0, _totalPower - _power[i]);
                _weight[i] = _power[i] = _after[i] = 0;
            }
        }
    }

    /// <summary>Loudness of all counted blocks before the relative gate (BS.1770's first pass); -120 when none.</summary>
    public float Ungated => _totalWeight > 0 ? Loudness.Lufs(_totalPower / _totalWeight) : -120f;

    /// <summary>Gated integrated loudness (-120 when nothing was counted).</summary>
    public float Integrated => Gated(_power);

    /// <summary>Gated integrated loudness of the blocks' "after" power, over the blocks <see cref="Integrated"/> counts (-120 when none).</summary>
    public float IntegratedAfter => Gated(_after);

    private float Gated(double[] power)
    {
        if (_totalWeight <= 0) return -120f;
        float gate = Ungated - Loudness.RelativeGateLu;
        int first = Math.Clamp((int)MathF.Ceiling((gate - Low) / Step), 0, Bins - 1);
        double w = 0, p = 0;
        for (int i = first; i < Bins; i++) { w += _weight[i]; p += power[i]; }
        return w > 0 ? Loudness.Lufs(p / w) : -120f;
    }

    /// <summary>True when a block of <paramref name="lufs"/> is above both gates (it would count in <see cref="Integrated"/>).</summary>
    public bool PassesGates(float lufs) => lufs >= Low && lufs >= Ungated - Loudness.RelativeGateLu;

    public void Reset()
    {
        Array.Clear(_weight);
        Array.Clear(_power);
        Array.Clear(_after);
        _totalWeight = _totalPower = 0;
    }
}
