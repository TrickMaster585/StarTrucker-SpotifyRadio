using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SpotifyRadio.Audio;
using UnityEngine;

namespace SpotifyRadio.Game;

/// <summary>
/// PlaybackMode = Filter: a component injected into IL2CPP and added to the HiFi's AudioSource object.
/// Unity calls OnAudioFilterRead on its audio mixer thread every DSP buffer (~20 ms), independent of
/// the game's frame rate, so frame hitches can't starve it. The AudioSource plays a silent looping
/// "carrier" clip and this filter replaces that silence with Spotify audio.
/// </summary>
public sealed class SpotifyAudioFilter : MonoBehaviour
{
    public SpotifyAudioFilter(IntPtr ptr) : base(ptr) { }

    internal static AudioRingBuffer? Ring;
    internal static volatile bool Feeding;
    private static float[] _stereo = new float[8192];
    private static long _calls;
    public static long Calls => Interlocked.Read(ref _calls);
    public static int LastChannels { get; private set; }

    // Called by Unity on the audio thread.
    public void OnAudioFilterRead(Il2CppStructArray<float> data, int channels)
    {
        try
        {
            Interlocked.Increment(ref _calls);
            LastChannels = channels;
            var ring = Ring;
            if (!Feeding || ring == null || channels <= 0) return; // pass the source through untouched

            var span = data.AsSpan();
            if (channels == 2)
            {
                ring.Read(span);
                return;
            }

            int frames = span.Length / channels;
            if (_stereo.Length < frames * 2) _stereo = new float[frames * 2];
            var st = _stereo.AsSpan(0, frames * 2);
            ring.Read(st);
            for (int f = 0; f < frames; f++)
            {
                float l = st[2 * f], r = st[2 * f + 1];
                if (channels == 1)
                {
                    span[f] = (l + r) * 0.5f;
                    continue;
                }
                int o = f * channels;
                span[o] = l;
                span[o + 1] = r;
                for (int c = 2; c < channels; c++) span[o + c] = 0f;
            }
        }
        catch
        {
            // Never throw on Unity's audio thread.
        }
    }
}
