namespace SpotifyRadio.Audio;

/// <summary>
/// Streaming linear-interpolation resampler for interleaved float audio. Keeps state between
/// blocks so there are no clicks at block boundaries. Only used when the capture rate differs
/// from Unity's output rate (normally Windows already delivers Unity's rate).
/// </summary>
public sealed class LinearResampler
{
    private readonly int _channels;
    private readonly double _step; // input frames per output frame
    private readonly float[] _prev; // last input frame of the previous block
    private double _pos;            // position relative to _prev (0 = _prev, 1 = first frame of new block)
    private bool _hasPrev;
    private float[] _out = Array.Empty<float>();

    public int InRate { get; }
    public int OutRate { get; }

    public LinearResampler(int inRate, int outRate, int channels)
    {
        InRate = inRate;
        OutRate = outRate;
        _channels = channels;
        _step = (double)inRate / outRate;
        _prev = new float[channels];
    }

    public ReadOnlySpan<float> Process(ReadOnlySpan<float> input)
    {
        int inFrames = input.Length / _channels;
        if (inFrames == 0) return ReadOnlySpan<float>.Empty;

        if (!_hasPrev)
        {
            input[.._channels].CopyTo(_prev);
            _hasPrev = true;
            _pos = 1;
        }

        int maxOut = (int)Math.Ceiling((inFrames + 1) / _step) + 2;
        if (_out.Length < maxOut * _channels) _out = new float[maxOut * _channels];

        int o = 0;
        // Virtual frame index: 0 = _prev, k = input frame k-1. Interpolate between v=i0 and v=i0+1 (= input[i0]).
        while (_pos < inFrames)
        {
            int i0 = (int)Math.Floor(_pos);
            float t = (float)(_pos - i0);
            for (int c = 0; c < _channels; c++)
            {
                float a = i0 == 0 ? _prev[c] : input[(i0 - 1) * _channels + c];
                float b = input[i0 * _channels + c];
                _out[o * _channels + c] = a + (b - a) * t;
            }
            o++;
            _pos += _step;
        }

        input.Slice((inFrames - 1) * _channels, _channels).CopyTo(_prev);
        _pos -= inFrames;
        return new ReadOnlySpan<float>(_out, 0, o * _channels);
    }
}
