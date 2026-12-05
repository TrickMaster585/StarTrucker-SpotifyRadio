using System.Diagnostics;

namespace SpotifyRadio.Audio;

/// <summary>
/// Jitter buffer between the capture thread (steady 10 ms packets) and Unity's streaming-clip
/// reader, which pulls in BURSTS (several blocks back-to-back, then nothing for a while).
///
/// Rules:
///  * Start (and restart after an underrun) only once <see cref="TargetSamples"/> is queued (pre-buffer).
///  * The target grows automatically to cover the largest burst Unity has been seen to pull.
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

    // burst measurement: requests seen within the last BurstWindowMs
    private const int BurstWindowMs = 60;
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

    public AudioRingBuffer(int capacitySamples)
    {
        _buf = new float[capacitySamples - capacitySamples % 2];
        Configure(48000, 2, 150, 200);
    }

    public int Count { get { lock (_lock) return _count; } }
    public double MsOf(int samples) => samples * 1000.0 / (_rate * _channels);

    public void Configure(int sampleRate, int channels, int minPrebufferMs, int headroomMs)
    {
        lock (_lock)
        {
            _rate = sampleRate;
            _channels = channels;
            _minTarget = Samples(Math.Max(20, minPrebufferMs));
            _maxTarget = Math.Min(Samples(1000), _buf.Length / 2);
            _headroom = Samples(Math.Max(50, headroomMs));
            _underrunStep = Samples(50);
            TargetSamples = Math.Min(_minTarget, _maxTarget);
            ResetLocked();
        }
    }

    public void Clear() { lock (_lock) ResetLocked(); }

    private void ResetLocked()
    {
        _read = 0; _count = 0; _primed = false;
        _recent.Clear(); _recentSum = 0;
        MaxBurstSamples = 0;
        Underruns = Overruns = DroppedSamples = Reads = SamplesRead = OddRequests = 0;
        TargetSamples = Math.Min(_minTarget, _maxTarget);
    }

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
                _buf[write] = v > 1f ? 1f : v < -1f ? -1f : v;
                if (++write == _buf.Length) write = 0;
            }
            _count += data.Length;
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
                if (_count < TargetSamples) { dst.Clear(); return; }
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
        long now = Stopwatch.GetTimestamp();
        long window = Stopwatch.Frequency * BurstWindowMs / 1000;
        while (_recent.Count > 0 && now - _recent.Peek().ticks > window) _recentSum -= _recent.Dequeue().samples;
        _recent.Enqueue((now, samples));
        _recentSum += samples;
        if (_recentSum > MaxBurstSamples)
        {
            MaxBurstSamples = _recentSum;
            // Cushion = burst + 25% + 40 ms, within [min, max].
            int wanted = Align(Math.Clamp(MaxBurstSamples + MaxBurstSamples / 4 + Samples(40), _minTarget, _maxTarget));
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
