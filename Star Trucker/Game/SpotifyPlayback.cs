using Il2Cpp;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SpotifyRadio.Audio;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SpotifyRadio.Game;

/// <summary>
/// Plays the captured Spotify audio through the HiFi's own internet-radio AudioSource using a
/// streaming AudioClip whose PCM callback pulls from the ring buffer. Because it is the HiFi's
/// AudioSource, the in-cab 3D position, the radio-filter mixer group and the game's music
/// volume all apply exactly as they do for any other custom station.
/// </summary>
internal static class SpotifyPlayback
{
    private const int Channels = 2;

    private static AudioRingBuffer _ring = null!;
    private static AudioSource? _source;
    private static AudioClip? _clip;        // the clip currently on the source (stream clip or carrier)
    private static AudioClip? _streamClip;
    private static AudioClip? _carrierClip;
    private static int _clipRate;
    private static bool _filterMode;
    private static SpotifyAudioFilter? _filter;

    /// <summary>The HiFi AudioSource exactly as the game left it, taken at takeover and put back at release.</summary>
    private sealed class SourceSnapshot
    {
        public IntPtr Source;
        public bool Loop, Mute, Enabled, BypassEffects, BypassListenerEffects, BypassReverbZones, PlayOnAwake;
        public float Volume, Pitch, SpatialBlend;
        public UnityEngine.Audio.AudioMixerGroup? Group;
        public string ClipName = "none";
        public bool WasPlaying;

        public static SourceSnapshot Take(AudioSource s) => new()
        {
            Source = s.Pointer,
            Loop = s.loop, Mute = s.mute, Enabled = s.enabled,
            BypassEffects = s.bypassEffects, BypassListenerEffects = s.bypassListenerEffects, BypassReverbZones = s.bypassReverbZones,
            PlayOnAwake = s.playOnAwake,
            Volume = s.volume, Pitch = s.pitch, SpatialBlend = s.spatialBlend,
            Group = s.outputAudioMixerGroup,
            ClipName = s.clip != null ? s.clip.name : "none",
            WasPlaying = s.isPlaying,
        };

        public override string ToString() =>
            $"clip '{ClipName}', playing {WasPlaying}, volume {Volume:F2}, mute {Mute}, pitch {Pitch:F2}, loop {Loop}, " +
            $"group '{(Group != null && !Group.WasCollected ? Group.name : "none")}', spatialBlend {SpatialBlend:F2}, enabled {Enabled}";
    }
    private static SourceSnapshot? _snapshot;

    public static string Describe(AudioSource? s)
    {
        if (s == null || s.WasCollected) return "no AudioSource";
        return $"clip '{(s.clip != null ? s.clip.name : "none")}', playing {s.isPlaying}, volume {s.volume:F2}, mute {s.mute}, " +
               $"pitch {s.pitch:F2}, loop {s.loop}, group '{s.outputAudioMixerGroup?.name ?? "none"}', spatialBlend {s.spatialBlend:F2}, enabled {s.enabled}";
    }
    private static AudioClip.PCMReaderCallback? _reader;
    private static AudioClip.PCMSetPositionCallback? _setPosition;
    private static float _stoppedSince = -1;
    private static int _reasserts;
    private static float _nextReassertLog;
    private static long _pcmReads;

    public static bool Active { get; private set; }
    public static int SampleRate => _clipRate;
    public static long PcmReads => Interlocked.Read(ref _pcmReads);
    public static AudioSource? Source => _source;
    public static string ModeName => _filterMode ? "Filter" : "Stream";

    public static void Init(AudioRingBuffer ring)
    {
        _ring = ring;
        SpotifyAudioFilter.Ring = ring;
    }

    public static bool Start(HiFi hifi)
    {
        var src = hifi.m_internetRadioPlayerAudioSource;
        if (src == null)
        {
            Log.Error("HiFi.m_internetRadioPlayerAudioSource is null; can't play Spotify.");
            return false;
        }

        _snapshot = SourceSnapshot.Take(src);
        Log.Debug($"TAKEOVER: Spotify takes the HiFi speaker '{src.gameObject.name}'. Game's settings saved: {_snapshot}");

        int rate = AudioSettings.outputSampleRate;
        _filterMode = string.Equals(Config.PlaybackMode.Value?.Trim(), "Filter", StringComparison.OrdinalIgnoreCase);
        if (_filterMode)
        {
            if (!EnsureFilter(src)) _filterMode = false; // fall back to Stream
        }
        EnsureClips(rate);
        _clip = _filterMode ? _carrierClip : _streamClip;
        ApplyMixerGroup(hifi, src);

        src.Stop();
        src.clip = _clip;
        src.loop = true;
        src.Play();

        _source = src;
        _stoppedSince = -1;
        Active = true;
        if (_filterMode)
        {
            _filter!.enabled = true;
            SpotifyAudioFilter.Feeding = true;
        }
        int dspLen = 0, dspCount = 0;
        try { AudioSettings.GetDSPBufferSize(out dspLen, out dspCount); } catch { /* not critical */ }
        Log.Info($"'{Config.StationName.Value}' station on.");
        Log.Debug($"Spotify station playing on '{src.gameObject.name}': Unity output {rate} Hz, speaker mode {AudioSettings.speakerMode}, " +
                 $"DSP buffer {dspLen} x {dspCount}; mode {ModeName}, clip {_clip!.frequency} Hz {_clip.channels} ch; " +
                 $"mixer group '{src.outputAudioMixerGroup?.name ?? "none"}', spatialBlend {src.spatialBlend:F2}, volume {src.volume:F2}");
        return true;
    }

    public static void Stop()
    {
        if (!Active) return;
        Active = false;
        SpotifyAudioFilter.Feeding = false;
        RemoveFilter();
        var src = _source;
        _source = null;
        if (src == null || src.WasCollected)
        {
            Log.Debug("RELEASE: Spotify stopped (the HiFi speaker no longer exists).");
            _snapshot = null;
            return;
        }

        bool ours = src.clip != null && _clip != null && src.clip.Pointer == _clip.Pointer;
        if (ours)
        {
            src.Stop();
            src.clip = null;
        }
        var snap = _snapshot;
        _snapshot = null;
        if (snap != null && snap.Source == src.Pointer)
        {
            src.loop = snap.Loop;
            src.mute = snap.Mute;
            src.pitch = snap.Pitch;
            src.spatialBlend = snap.SpatialBlend;
            src.bypassEffects = snap.BypassEffects;
            src.bypassListenerEffects = snap.BypassListenerEffects;
            src.bypassReverbZones = snap.BypassReverbZones;
            src.playOnAwake = snap.PlayOnAwake;
            if (snap.Group == null || !snap.Group.WasCollected) src.outputAudioMixerGroup = snap.Group;
            // The mod never changes the source volume, so whatever the game set meanwhile is kept;
            // only a volume that somehow ended up at 0 is put back.
            if (src.volume <= 0.0001f && snap.Volume > 0.0001f) src.volume = snap.Volume;
            src.enabled = snap.Enabled;
        }
        Log.Debug($"RELEASE: HiFi speaker handed back to the game{(ours ? "" : " (the game had already replaced the Spotify clip)")}. " +
                 $"Now: {Describe(src)}");
    }

    private static void RemoveFilter()
    {
        var f = _filter;
        _filter = null;
        if (f == null || f.WasCollected) return;
        try { Object.Destroy(f); } catch { f.enabled = false; }
    }

    /// <summary>Main-thread upkeep: re-attach our clip if something else on the HiFi changed the source.</summary>
    public static void Tick(HiFi hifi)
    {
        if (!Active) return;
        var src = _source;
        if (src == null || src.WasCollected || _clip == null) { Active = false; return; }

        bool ours = src.clip != null && src.clip.Pointer == _clip.Pointer;
        if (!ours)
        {
            Reassert(src, "clip was replaced");
            return;
        }

        // A paused game (timeScale 0) may legitimately pause the source; only fight a stop during gameplay.
        if (!src.isPlaying && Time.timeScale > 0f)
        {
            if (_stoppedSince < 0) _stoppedSince = Time.unscaledTime;
            else if (Time.unscaledTime - _stoppedSince > 0.5f) Reassert(src, "source was stopped");
        }
        else _stoppedSince = -1;
    }

    public static void RefreshMixerGroup(HiFi hifi)
    {
        if (Active && _source != null) ApplyMixerGroup(hifi, _source);
    }

    private static void Reassert(AudioSource src, string why)
    {
        _reasserts++;
        _stoppedSince = -1;
        if (Time.unscaledTime >= _nextReassertLog)
        {
            _nextReassertLog = Time.unscaledTime + 5f;
            Log.Warn($"HiFi AudioSource interference ({why}); re-attaching Spotify. Total: {_reasserts}");
        }
        src.clip = _clip;
        src.loop = true;
        src.Play();
    }

    private static void ApplyMixerGroup(HiFi hifi, AudioSource src)
    {
        bool filter;
        switch (Config.RadioFilter.Value.Trim().ToLowerInvariant())
        {
            case "on": filter = true; break;
            case "off": filter = false; break;
            default:
                try { filter = Preferences.Get()?.customRadioFilterEnabled ?? true; }
                catch { filter = true; }
                break;
        }
        var group = filter
            ? hifi.m_internetRadioPlayerCustomRadioFilterMixerGroup
            : hifi.m_internetRadioPlayerNoncustomRadioFilterMixerGroup;
        if (group != null) src.outputAudioMixerGroup = group;
        else Log.Warn($"HiFi has no {(filter ? "radio-filter" : "no-filter")} mixer group; leaving '{src.outputAudioMixerGroup?.name ?? "none"}'.");
    }

    private static void EnsureClips(int rate)
    {
        if (_clipRate != rate || _streamClip == null || _streamClip.WasCollected)
        {
            _reader ??= new Action<Il2CppStructArray<float>>(OnPcmRead);
            _setPosition ??= new Action<int>(_ => { });
            // Streamed + looping: Unity keeps calling OnPcmRead for as long as the source plays.
            _streamClip = AudioClip.Create("SpotifyRadio.Live", rate * 60, Channels, rate, true, _reader, _setPosition);
            _streamClip.hideFlags = HideFlags.DontUnloadUnusedAsset;
        }
        if (_filterMode && (_clipRate != rate || _carrierClip == null || _carrierClip.WasCollected))
        {
            // 1 s of silence, looped: keeps the AudioSource "playing" so Unity runs our filter.
            _carrierClip = AudioClip.Create("SpotifyRadio.Carrier", rate, Channels, rate, false);
            _carrierClip.hideFlags = HideFlags.DontUnloadUnusedAsset;
        }
        _clipRate = rate;
    }

    private static bool EnsureFilter(AudioSource src)
    {
        try
        {
            if (_filter == null || _filter.WasCollected || _filter.gameObject.Pointer != src.gameObject.Pointer)
            {
                var existing = src.gameObject.GetComponent(Il2CppType.Of<SpotifyAudioFilter>());
                _filter = existing != null
                    ? existing.Cast<SpotifyAudioFilter>()
                    : src.gameObject.AddComponent(Il2CppType.Of<SpotifyAudioFilter>()).Cast<SpotifyAudioFilter>();
            }
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("PlaybackMode=Filter unavailable (" + e.GetBaseException().Message + "); using Stream.");
            return false;
        }
    }

    // Called by Unity's audio streaming thread.
    private static void OnPcmRead(Il2CppStructArray<float> data)
    {
        try
        {
            var span = data.AsSpan();
            if (Active) _ring.Read(span);
            else span.Clear();
            Interlocked.Increment(ref _pcmReads);
        }
        catch
        {
            // Never let an exception escape onto Unity's audio thread.
        }
    }
}
