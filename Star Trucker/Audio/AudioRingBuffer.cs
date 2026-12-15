using System.Diagnostics;

namespace SpotifyRadio.Audio;

/// <summary>
/// Jitter buffer between the capture thread (steady 10 ms packets) and Unity's streaming-clip
/// reader, which pulls in BURSTS (several blocks back-to-back, then nothing for a while).
///
/// Rules:
///  * Start (and restart after an underrun) only once <see cref="TargetSamples"/> is queued (pre-buffer).
///  * A fresh buffer (nothing learned yet) starts with <see cref="StartupCushionMs"/>, which covers Unity's
///    start-up read burst; after that the target grows automatically to cover the largest burst Unity has been seen to pull.
///  * Across takeovers (<see cref="Clear"/>, <see cref="Configure"/> with the same format) only the burst-derived cushion is
///    kept (largest burst + 25% + 40 ms, at least the start-up cushion); the +50 ms steps after an underrun last one takeover.
///  * On underrun: output what we have, then silence. Never repeat old samples.
///  * Only skip audio when the backlog exceeds target + headroom (clock drift), and then only back to target.
/// All sizes are in samples (frames × channels).
/// </summary>
public sealed class AudioRingBuffer
{
    private readonly float[] _buf;
    private readonly object _lock = new();
    private int _read, _count;
    private bool _primed;

    private int _channels = 2, _rate = 48000;
    private int _minTarget, _maxTarget, _headroom, _underrunStep;
    private bool _configured;

    /// <summary>Time source for the burst window (ticks per second = Stopwatch.Frequency). Offline checks replace it.</summary>
    public Func<long> Clock { get; set; } = Stopwatch.GetTimestamp;

    // burst measurement: requests seen within the last BurstWindowMs
    private const int BurstWindowMs = 60;
    private const int StartMarginMs = 40;

    /// <summary>
    /// Cushion a buffer starts each takeover with (row 49). Evidence, the 1.1.0 test log (21:46): BOTH takeovers of the
    /// session underran once and skipped once for drift (underruns +1 / drift +1 each time), because Unity's first read
    /// after Play() is a burst of 400 ms (max burst 400 ms) and the cushion was below that when the burst came: it was
    /// relearned on each takeover. 540 ms = burst 400 ms + 25% + 40 ms (the same rule as <see cref="TrackBurst"/>), so the
    /// start-up burst is covered from the first read; the cost is ~540 ms of delay from the start. Capped by the maximum target.
    /// </summary>
    public const int StartupCushionMs = 540;
    private readonly bool _seedStartup;
    private readonly Queue<(long ticks, int samples)> _recent = new();
    private int _recentSum;

    public int TargetSamples { get; private set; }
    public int MaxBurstSamples { get; private set; }
    public long Underruns { get; private set; }
    public long Overruns { get; private set; }
    public long DroppedSamples { get; private set; }
    public long Reads { get; private set; }
    public long SamplesRead { get; private set; }
    public int LastRequestSamples { get; private set; }
    public long OddRequests { get; private set; }
    // Samples written this takeover, and how many of them were over full scale before the clamp in Write (our clipping).
    private long _written, _clipped, _resets;

    /// <summary>
    /// Samples written since the last takeover (Clear / Configure), how many of them Write clipped (|v| &gt; 1 before the clamp),
    /// and how many times the counters were reset (a window that spans a reset can't be measured with them).
    /// </summary>
    public (long Written, long Clipped, long Resets) WriteCounts { get { lock (_lock) return (_written, _clipped, _resets); } }

    /// <param name="seedStartupCushion">False only for the offline check that proves the old, unseeded start-up underruns.</param>
    public AudioRingBuffer(int capacitySamples, bool seedStartupCushion = true)
    {
        _buf = new float[capacitySamples - capacitySamples % 2];
        _seedStartup = seedStartupCushion;
        Configure(48000, 2, 150, 200);
    }

    public int Count { get { lock (_lock) return _count; } }
    public double MsOf(int samples) => samples * 1000.0 / (_rate * _channels);

    public void Configure(int sampleRate, int channels, int minPrebufferMs, int headroomMs)
    {
        lock (_lock)
        {
            // Same format and settings as last time (a new takeover in the same game run): keep what was
            // learned about Unity's read bursts. Anything else starts fresh.
            bool same = _configured && sampleRate == _rate && channels == _channels &&
                        Align(Math.Max(20, minPrebufferMs) * sampleRate * channels / 1000) == _minTarget &&
                        Align(Math.Max(50, headroomMs) * sampleRate * channels / 1000) == _headroom;
            _rate = sampleRate;
            _channels = channels;
            _minTarget = Samples(Math.Max(20, minPrebufferMs));
            _maxTarget = Math.Min(Samples(1000), _buf.Length / 2);
            _headroom = Samples(Math.Max(50, headroomMs));
            _underrunStep = Samples(50);
            _configured = true;
            ResetLocked(keepLearned: same);
        }
    }

    /// <summary>Empties the queue and the counters; the learned burst size / target are kept.</summary>
    public void Clear() { lock (_lock) ResetLocked(keepLearned: true); }

    private void ResetLocked(bool keepLearned)
    {
        _read = 0; _count = 0; _primed = false;
        _recent.Clear(); _recentSum = 0;
        Underruns = Overruns = DroppedSamples = Reads = SamplesRead = OddRequests = 0;
        _written = _clipped = 0;
        _resets++;
        int floor = Math.Min(_minTarget, _maxTarget);
        if (!keepLearned) MaxBurstSamples = 0;
        // Start with the start-up cushion (seeded) or the minimum; a burst learned in an earlier takeover raises it to that
        // burst's cushion. The +50 ms underrun steps of the last takeover are NOT carried over (they last one takeover).
        int start = _seedStartup ? Math.Max(floor, Samples(StartupCushionMs)) : floor;
        if (keepLearned && MaxBurstSamples > 0) start = Math.Max(start, BurstCushion(MaxBurstSamples));
        TargetSamples = Align(Math.Clamp(start, floor, _maxTarget));
    }

    /// <summary>Cushion for a read burst: burst + 25% + 40 ms, within [min, max].</summary>
    private int BurstCushion(int burst) =>
        Align(Math.Clamp(burst + burst / 4 + Samples(StartMarginMs), Math.Min(_minTarget, _maxTarget), _maxTarget));

    private int Samples(int ms) => Align((int)((long)_rate * _channels * ms / 1000));
    private int Align(int samples) => samples - samples % _channels;

    public void Write(ReadOnlySpan<float> data, float gain)
    {
        lock (_lock)
        {
            if (data.Length > _buf.Length) data = data[^Align(_buf.Length)..];
            int overflow = _count + data.Length - _buf.Length;
            if (overflow > 0) { DropLocked(overflow); Overruns++; }

            int write = (_read + _count) % _buf.Length;
            for (int i = 0; i < data.Length; i++)
            {
                float v = data[i] * gain;
                if (v > 1f) { v = 1f; _clipped++; }
                else if (v < -1f) { v = -1f; _clipped++; }
                _buf[write] = v;
                if (++write == _buf.Length) write = 0;
            }
            _count += data.Length;
            _written += data.Length;
        }
    }

    /// <summary>Fills <paramref name="dst"/>; missing audio becomes silence (never repeated data).</summary>
    public void Read(Span<float> dst)
    {
        lock (_lock)
        {
            Reads++;
            LastRequestSamples = dst.Length;
            if (dst.Length % _channels != 0) OddRequests++;
            TrackBurst(dst.Length);

            if (!_primed)
            {
                // Start only when the cushion AND this whole request (plus a small margin) are queued.
                int need = Math.Min(Math.Max(TargetSamples, dst.Length + Samples(StartMarginMs)), _buf.Length / 2);
                if (_count < need) { dst.Clear(); return; }
                _primed = true;
            }

            int n = Align(Math.Min(_count, dst.Length));
            CopyOut(dst[..n]);
            SamplesRead += n;
            if (n < dst.Length)
            {
                dst[n..].Clear();
                Underruns++;
                _primed = false; // re-prime with a bigger cushion
                TargetSamples = Math.Min(_maxTarget, TargetSamples + _underrunStep);
            }

            // Clock drift: capture slightly faster than Unity consumes -> skip back to target.
            if (_count > TargetSamples + _headroom)
            {
                DropLocked(_count - TargetSamples);
                Overruns++;
            }
        }
    }

    private void TrackBurst(int samples)
    {
        long now = Clock();
        long window = Stopwatch.Frequency * BurstWindowMs / 1000;
        while (_recent.Count > 0 && now - _recent.Peek().ticks > window) _recentSum -= _recent.Dequeue().samples;
        _recent.Enqueue((now, samples));
        _recentSum += samples;
        if (_recentSum > MaxBurstSamples)
        {
            MaxBurstSamples = _recentSum;
            int wanted = BurstCushion(MaxBurstSamples);
            if (wanted > TargetSamples) TargetSamples = wanted;
        }
    }

    private void CopyOut(Span<float> dst)
    {
        int first = Math.Min(dst.Length, _buf.Length - _read);
        _buf.AsSpan(_read, first).CopyTo(dst);
        if (first < dst.Length) _buf.AsSpan(0, dst.Length - first).CopyTo(dst[first..]);
        _read = (_read + dst.Length) % _buf.Length;
        _count -= dst.Length;
    }

    private void DropLocked(int samples)
    {
        samples = Math.Min(Align(samples + _channels - 1), _count);
        _read = (_read + samples) % _buf.Length;
        _count -= samples;
        DroppedSamples += samples;
    }
}
