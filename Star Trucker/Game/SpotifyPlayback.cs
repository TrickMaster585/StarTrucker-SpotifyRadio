using Il2Cpp;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SpotifyRadio.Audio;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SpotifyRadio.Game;

/// <summary>
/// Plays the captured Spotify audio through the HiFi's own internet-radio AudioSource using a
/// streaming AudioClip whose PCM callback pulls from the ring buffer. It is the HiFi's AudioSource, so the
/// in-cab position and the game's music volume apply as for any other station. While our station plays, that
/// speaker takes the settings of the built-in stations' speaker ('StarTruck_Hifi', HiFi.m_musicAudioSource, the one
/// the built-in stations such as Gold Rock play on), read at runtime: its volume, mixer group (no radio filter), 3D
/// curves and distances, so our station is as loud and roomy as the built-in stations and gets the game's airlock /
/// outside / suit muffling the same way (row 48). That is when the game's Custom Radio Filter option (Settings > Audio) is
/// off; when it is on, our station plays exactly like the game's own custom stations: the radio player's own settings and
/// the game's Custom Radio Filter group (the 1.0 path). The option is followed live (row 52, <see cref="FilterOn"/>);
/// RadioFilter = On / Off in the cfg forces one or the other. Everything we change is put back at release as the game
/// had it at takeover; only if the game's Custom Radio Filter option changed while our station played does the mixer group
/// follow the game's own rule for the new setting (HiFi.Init / HiFi.OnPrefsChanged: filtered or plain radio group).
/// Test build: SELFTEST speaker-restored reads the speaker back two frames after each release.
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
    internal sealed class SourceSnapshot
    {
        public IntPtr Source;
        public bool Loop, Mute, Enabled, BypassEffects, BypassListenerEffects, BypassReverbZones, PlayOnAwake;
        public float Volume, Pitch, SpatialBlend;
        // The game's 3D sound (airlock / outside drop): changed while our station plays like a built-in station, put back at release.
        public AudioRolloffMode Rolloff;
        public float MinDistance, MaxDistance, Doppler;
        public int Priority;
#if SELFTESTS
        public int SpatialBlendKeys, RolloffKeys;
#endif
        public AnimationCurve? RolloffCurve, SpatialBlendCurve, SpreadCurve, ReverbZoneMixCurve;
        public UnityEngine.Audio.AudioMixerGroup? Group;
        // The HiFi's two radio groups (HiFi.m_internetRadioPlayerCustomRadioFilterMixerGroup / ...Noncustom...), kept from
        // takeover so the release can pick the game's group by the game's rule (Stop has only the speaker).
        public UnityEngine.Audio.AudioMixerGroup? FilteredGroup, PlainGroup;
        // The game's Custom Radio Filter option (Preferences.customRadioFilterEnabled) at takeover; null = not readable.
        public bool? FilterOption;
        public string ClipName = "none";
        public bool WasPlaying;

        public static SourceSnapshot Take(AudioSource s) => new()
        {
            Source = s.Pointer,
            Loop = s.loop, Mute = s.mute, Enabled = s.enabled,
            BypassEffects = s.bypassEffects, BypassListenerEffects = s.bypassListenerEffects, BypassReverbZones = s.bypassReverbZones,
            PlayOnAwake = s.playOnAwake,
            Volume = s.volume, Pitch = s.pitch, SpatialBlend = s.spatialBlend,
            Rolloff = s.rolloffMode, MinDistance = s.minDistance, MaxDistance = s.maxDistance,
            Doppler = s.dopplerLevel, Priority = s.priority,
#if SELFTESTS
            SpatialBlendKeys = CurveKeys(s, AudioSourceCurveType.SpatialBlend), RolloffKeys = CurveKeys(s, AudioSourceCurveType.CustomRolloff),
#endif
            RolloffCurve = Curve(s, AudioSourceCurveType.CustomRolloff),
            SpatialBlendCurve = Curve(s, AudioSourceCurveType.SpatialBlend),
            SpreadCurve = Curve(s, AudioSourceCurveType.Spread),
            ReverbZoneMixCurve = Curve(s, AudioSourceCurveType.ReverbZoneMix),
            Group = s.outputAudioMixerGroup,
            ClipName = s.clip != null ? s.clip.name : "none",
            WasPlaying = s.isPlaying,
        };

        public override string ToString() =>
            $"clip '{ClipName}', playing {WasPlaying}, volume {Volume:F2}, mute {Mute}, pitch {Pitch:F2}, loop {Loop}, " +
            $"group '{(Group != null && !Group.WasCollected ? Group.name : "none")}', spatialBlend {SpatialBlend:F2}, enabled {Enabled}";
    }
    private static SourceSnapshot? _snapshot;

#if SELFTESTS
    /// <summary>The game's settings of the HiFi speaker as taken at takeover (null while our station is off).</summary>
    internal static SourceSnapshot? Takeover => _snapshot;

    /// <summary>Keys in one of the source's custom curves (a flattened curve has 1); -1 if it can't be read.</summary>
    internal static int CurveKeys(AudioSource s, AudioSourceCurveType type)
    {
        try { return s.GetCustomCurve(type)?.length ?? -1; }
        catch { return -1; }
    }
#endif

    /// <summary>A copy of one of the source's custom curves; null if it can't be read.</summary>
    internal static AnimationCurve? Curve(AudioSource s, AudioSourceCurveType type)
    {
        try { return s.GetCustomCurve(type); }
        catch { return null; }
    }

    /// <summary>Same keys (time, value, tangents, weights, weighted mode) and wrap modes; two unreadable curves count as the same.</summary>
    internal static bool SameCurve(AnimationCurve? a, AnimationCurve? b)
    {
        if (a == null || b == null) return a == null && b == null;
        if (a.preWrapMode != b.preWrapMode || a.postWrapMode != b.postWrapMode) return false;
        var ka = a.keys;
        var kb = b.keys;
        if (ka == null || kb == null || ka.Length != kb.Length) return false;
        for (int i = 0; i < ka.Length; i++)
        {
            Keyframe x = ka[i], y = kb[i];
            if (!Near(x.time, y.time) || !Near(x.value, y.value) || !Near(x.inTangent, y.inTangent) || !Near(x.outTangent, y.outTangent) ||
                x.weightedMode != y.weightedMode || !Near(x.inWeight, y.inWeight) || !Near(x.outWeight, y.outWeight)) return false;
        }
        return true;
    }

    private static bool Near(float a, float b) => a == b || Math.Abs(a - b) <= 1e-4f;

    // The filter state last applied to our speaker (null = none yet since takeover): set only at takeover and on a settings
    // change (HiFi.OnPrefsChanged), so nothing reads the game's preferences per frame.
    private static bool? _filterApplied;

    /// <summary>
    /// True while our station plays with the game's Custom Radio Filter (the game's old-radio sound, like its own custom
    /// stations); false = like the built-in stations. The state last applied to our speaker (takeover / settings change),
    /// by <see cref="Config.FilterOn"/>. Meaningful while <see cref="Active"/>.
    /// </summary>
    internal static bool FilterOn => _filterApplied ?? EffectiveFilter(_snapshot);

#if SELFTESTS
    /// <summary>
    /// Raised on the main thread each time the filter state is applied to our speaker: at takeover and each time it changes
    /// while our station plays. Arguments: filter on, a live change (false = takeover), where the state comes from
    /// (<see cref="FilterSource"/>, for log lines). For selftests.
    /// </summary>
    internal static event Action<bool, bool, string>? FilterApplied;
#endif

    /// <summary>The filter state now: RadioFilter override, else the game's Custom Radio Filter option, else the group the game gave the speaker.</summary>
    private static bool EffectiveFilter(SourceSnapshot? snap) =>
        Config.FilterOn(Config.RadioFilter.Value, FilterOption(), SnapshotWasFiltered(snap));

    /// <summary>Whether the game had the radio speaker on its filtered group (true) or plain group (false) at takeover; null = unknown.</summary>
    private static bool? SnapshotWasFiltered(SourceSnapshot? snap)
    {
        if (snap?.Group == null || snap.Group.WasCollected) return null;
        if (snap.FilteredGroup != null && !snap.FilteredGroup.WasCollected && SameGroup(snap.Group, snap.FilteredGroup)) return true;
        if (snap.PlainGroup != null && !snap.PlainGroup.WasCollected && SameGroup(snap.Group, snap.PlainGroup)) return false;
        return null;
    }

    /// <summary>Where the filter state comes from, for log lines: "Custom Radio Filter On (&lt;this&gt;)".</summary>
    internal static string FilterSource()
    {
        string v = (Config.RadioFilter.Value ?? "").Trim();
        if (v.Equals("On", StringComparison.OrdinalIgnoreCase)) return "forced by RadioFilter = On in MelonPreferences.cfg";
        if (v.Equals("Off", StringComparison.OrdinalIgnoreCase)) return "forced by RadioFilter = Off in MelonPreferences.cfg";
        if (FilterOption() != null) return "the game's Custom Radio Filter setting";
        bool? snapFiltered = SnapshotWasFiltered(_snapshot);
        return snapFiltered != null
            ? "the game's Custom Radio Filter setting could not be read, so the station follows the group the game gave its radio speaker: " +
              (snapFiltered == true ? FilteredGroupName : PlainGroupName)
            : "the game's Custom Radio Filter setting could not be read, so the station uses the Custom Radio Filter (as version 1.0 did)";
    }

    /// <summary>One name per mixer group in log lines (STANDARDS 5).</summary>
    internal const string FilteredGroupName = "the game's Custom Radio Filter group", PlainGroupName = "the game's plain radio group";

    /// <summary>The built-in stations' speaker counts as silent (its volume not copied nor compared) at or below this volume.</summary>
    internal const float SilentVolume = 0.0001f;

#if SELFTESTS
    /// <summary>For selftest lines: a note when the built-in stations' speaker was silent, so its volume was not compared.</summary>
    internal static string VolumeNote(AudioSource builtIn) =>
        builtIn.volume <= SilentVolume ? " (volume not compared: the built-in stations' speaker was silent)" : "";
#endif

    // The curves that make a speaker's room sound (3D blend, rolloff, spread, reverb send), copied from the built-in stations' speaker.
    private static readonly (AudioSourceCurveType Type, string Name)[] RoomCurves =
    {
        (AudioSourceCurveType.CustomRolloff, "rolloff curve"),
        (AudioSourceCurveType.SpatialBlend, "spatial blend curve"),
        (AudioSourceCurveType.Spread, "spread curve"),
        (AudioSourceCurveType.ReverbZoneMix, "reverb zone mix curve"),
    };

#if SELFTESTS
    /// <summary>
    /// Where our speaker differs from the built-in stations' speaker ('StarTruck_Hifi'):
    /// mixer group, volume (unless the built-in one is silent, see <see cref="VolumeNote"/>), bypass flags, rolloff, distances,
    /// doppler, priority and the room-sound curves. Empty = same.
    /// For the selftests only (allocates).
    /// </summary>
    internal static List<string> DiffersFromBuiltIn(AudioSource ours, AudioSource builtIn)
    {
        var bad = new List<string>();
        var g = ours.outputAudioMixerGroup;
        var bg = builtIn.outputAudioMixerGroup;
        if (g == null || bg == null || g.Pointer != bg.Pointer)
            bad.Add($"mixer group '{(g != null ? g.name : "none")}', the built-in stations' is '{(bg != null ? bg.name : "none")}'");
        // A silent built-in speaker is not copied (ApplySpeaker keeps our volume), so it is not compared either (VolumeNote).
        if (builtIn.volume > SilentVolume && Math.Abs(ours.volume - builtIn.volume) > 0.001f) bad.Add($"volume {ours.volume:0.###}, the built-in stations' is {builtIn.volume:0.###}");
        if (ours.bypassEffects != builtIn.bypassEffects) bad.Add($"bypass effects {ours.bypassEffects}, the built-in stations' is {builtIn.bypassEffects}");
        if (ours.bypassListenerEffects != builtIn.bypassListenerEffects) bad.Add($"bypass listener effects {ours.bypassListenerEffects}, the built-in stations' is {builtIn.bypassListenerEffects}");
        if (ours.bypassReverbZones != builtIn.bypassReverbZones) bad.Add($"bypass reverb zones {ours.bypassReverbZones}, the built-in stations' is {builtIn.bypassReverbZones}");
        if (ours.rolloffMode != builtIn.rolloffMode) bad.Add($"rolloff {ours.rolloffMode}, the built-in stations' is {builtIn.rolloffMode}");
        if (Math.Abs(ours.minDistance - builtIn.minDistance) > 0.001f) bad.Add($"min distance {ours.minDistance:0.###}, the built-in stations' is {builtIn.minDistance:0.###}");
        if (Math.Abs(ours.maxDistance - builtIn.maxDistance) > 0.001f) bad.Add($"max distance {ours.maxDistance:0.###}, the built-in stations' is {builtIn.maxDistance:0.###}");
        if (Math.Abs(ours.dopplerLevel - builtIn.dopplerLevel) > 0.001f) bad.Add($"doppler {ours.dopplerLevel:0.###}, the built-in stations' is {builtIn.dopplerLevel:0.###}");
        if (ours.priority != builtIn.priority) bad.Add($"priority {ours.priority}, the built-in stations' is {builtIn.priority}");
        foreach (var (type, name) in RoomCurves)
        {
            var a = Curve(ours, type);
            var b = Curve(builtIn, type);
            if (a == null || b == null) bad.Add($"{name} could not be read");
            else if (!SameCurve(a, b)) bad.Add($"{name} ({a.length} keys) differs from the built-in stations' ({b.length} keys)");
        }
        return bad;
    }
#endif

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

    public static bool Active { get; private set; }
    public static int SampleRate => _clipRate;
    public static AudioSource? Source => _source;
#if SELFTESTS
    /// <summary>The jitter buffer our station plays from (its write counts tell SELFTEST station-level whether we clipped).</summary>
    internal static AudioRingBuffer? Ring => _ring;
#endif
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
            Log.Error($"HiFi.m_internetRadioPlayerAudioSource is null; can't play {Config.AppName}.");
            return false;
        }

        int rate = 0;
        bool filterOn;
        _snapshot = null;
        try
        {
            // Inside the try: if reading the game's speaker throws, Start returns false and the caller waits before the next try.
            _snapshot = SourceSnapshot.Take(src);
            _snapshot.FilteredGroup = hifi.m_internetRadioPlayerCustomRadioFilterMixerGroup;
            _snapshot.PlainGroup = hifi.m_internetRadioPlayerNoncustomRadioFilterMixerGroup;
            _snapshot.FilterOption = FilterOption();
            Log.Debug($"TAKEOVER: our station takes the HiFi speaker '{src.gameObject.name}'. Game's settings saved: {_snapshot}");

            rate = AudioSettings.outputSampleRate;
            _filterMode = string.Equals(Config.PlaybackMode.Value?.Trim(), "Filter", StringComparison.OrdinalIgnoreCase);
            if (_filterMode)
            {
                if (!EnsureFilter(src)) _filterMode = false; // fall back to Stream
            }
            EnsureClips(rate);
            _clip = _filterMode ? _carrierClip : _streamClip;
            _filterApplied = null;
            filterOn = EffectiveFilter(_snapshot);
            ApplySpeaker(hifi, src, filterOn);
            _filterApplied = filterOn;

            src.Stop();
            src.clip = _clip;
            src.loop = true;
            src.Play();
        }
        catch (Exception e)
        {
            // Never leave the speaker half-changed: the next try takes its snapshot from it, and that must be the game's own settings.
            // No snapshot = nothing of ours was written to the speaker yet: nothing to undo.
            if (_snapshot != null) UndoFailedStart(src);
            else _filterApplied = null;
            if (!_startFailLogged) Log.Warn($"Could not start the '{Config.EffectiveStationName}' station ({e.Message}); the game's speaker settings are put back, trying again in a few seconds.");
            else Log.Debug($"Starting the '{Config.EffectiveStationName}' station failed again: {e.Message}");
            _startFailLogged = true;
            return false; // the caller waits before the next try (SpotifyRadioMod.Reconcile, _startRetryAt)
        }
        _startFailLogged = false;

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
        Log.Info($"'{Config.EffectiveStationName}' station on ({Config.AppName}).");
        string source = FilterSource();
        Log.Debug($"Our station ({Config.AppName}) playing on '{src.gameObject.name}': Unity output {rate} Hz, speaker mode {AudioSettings.speakerMode}, " +
                 $"DSP buffer {dspLen} x {dspCount}; mode {ModeName}, clip {_clip!.frequency} Hz {_clip.channels} ch; " +
                 $"mixer group '{src.outputAudioMixerGroup?.name ?? "none"}', spatialBlend {src.spatialBlend:F2}, volume {src.volume:F2}; " +
                 $"Custom Radio Filter {OnOff(filterOn)} ({source}): " +
                 $"{(filterOn ? "the game's old-radio sound, like its own custom stations" : "sounds like the built-in stations")}.");
#if SELFTESTS
        RaiseFilterApplied(filterOn, isSwitch: false, source);
#endif
        return true;
    }

    public static void Stop()
    {
        if (!Active) return;
        Active = false;
        _filterApplied = null;
        SpotifyAudioFilter.Feeding = false;
        RemoveFilter();
        var src = _source;
        _source = null;
        if (src == null || src.WasCollected)
        {
            Log.Debug("RELEASE: our station stopped (the HiFi speaker no longer exists).");
            _snapshot = null;
            return;
        }

        bool ours = src.clip != null && _clip != null && src.clip.Pointer == _clip.Pointer;
        bool clipDead = _clip == null; // Unity's null: our clip was destroyed (or never made)
        bool deadOnSpeaker = clipDead && OurDeadClipOnSpeaker(src);
        if (ours || deadOnSpeaker)
        {
            src.Stop();
            src.clip = null;
        }
        var snap = _snapshot;
        _snapshot = null;
        bool restored = snap != null && snap.Source == src.Pointer;
        if (restored)
        {
            src.loop = snap!.Loop;
            src.mute = snap.Mute;
            src.pitch = snap.Pitch;
            src.playOnAwake = snap.PlayOnAwake;
            PutBackGameSpeaker(src, snap);
            src.enabled = snap.Enabled;
        }
        string clipNote = ours ? ""
            : clipDead ? (deadOnSpeaker ? " (our clip no longer existed; taken off the speaker)" : " (our clip no longer existed)")
            : " (the game had already replaced our clip)";
        Log.Debug($"RELEASE: HiFi speaker handed back to the game{clipNote}. " +
                 $"Now: {Describe(src)}");
#if SELFTESTS
        // Judged a little later (TickRestoredCheck), so anything the game writes to the speaker right after the release counts.
        _restoreCheck = restored && Log.Verbose ? new RestoreCheck { Src = src, Snap = snap!, Frame = Time.frameCount } : null;
#endif
    }

    private static bool _startFailLogged;

    /// <summary>
    /// True when the speaker still holds our clip although Unity destroyed it: compared by the il2cpp object, since Unity's
    /// == says null for both. False when it can't be told (then the speaker's clip is left alone).
    /// </summary>
    private static bool OurDeadClipOnSpeaker(AudioSource src)
    {
        try
        {
            object? mine = _clip;
            var onSpeaker = src.clip;
            return mine != null && !ReferenceEquals(onSpeaker, null) && onSpeaker.Pointer == _clip!.Pointer;
        }
        catch { return false; }
    }

    /// <summary>Start failed half-way (our station never went Active): puts the speaker back as the game had it and forgets the snapshot.</summary>
    private static void UndoFailedStart(AudioSource src)
    {
        var snap = _snapshot;
        _snapshot = null;
        _filterApplied = null;
        try
        {
            SpotifyAudioFilter.Feeding = false;
            RemoveFilter();
            if (src == null || src.WasCollected || snap == null || snap.Source != src.Pointer) return;
            if (src.clip != null && _clip != null && src.clip.Pointer == _clip.Pointer) { src.Stop(); src.clip = null; }
            src.loop = snap.Loop;
            src.mute = snap.Mute;
            src.pitch = snap.Pitch;
            src.playOnAwake = snap.PlayOnAwake;
            PutBackGameSpeaker(src, snap);
            src.enabled = snap.Enabled;
        }
        catch (Exception e) { Log.Debug($"Putting the game's speaker back after a failed start failed too: {e.Message}"); }
    }

    /// <summary>The game's Custom Radio Filter option now (Preferences.customRadioFilterEnabled); null if it can't be read.</summary>
    private static bool? FilterOption()
    {
        try { return Preferences.Get()?.customRadioFilterEnabled; }
        catch { return null; }
    }

    private static string OnOff(bool? v) => v == true ? "On" : v == false ? "Off" : "unreadable";

    /// <summary>
    /// The game's mixer group for the radio player's speaker after our station: the group it had at takeover (the game's own
    /// state), unless the game's Custom Radio Filter option changed while our station played; then the game's own rule for the
    /// new setting (HiFi.Init / HiFi.OnPrefsChanged): on = the filtered radio group, off = the plain one.
    /// </summary>
    private static UnityEngine.Audio.AudioMixerGroup? GameGroup(SourceSnapshot snap, out string rule)
    {
        bool? now = FilterOption();
        bool? pick = Config.ReleaseGroupFiltered(snap.FilterOption, now); // pure rule, offline-checked
        if (pick != null)
        {
            var g = pick == true ? snap.FilteredGroup : snap.PlainGroup;
            if (g != null && !g.WasCollected)
            {
                rule = $"the game's Custom Radio Filter setting changed from {OnOff(snap.FilterOption)} to {OnOff(now)} while our station played, " +
                       $"so the game's group for {OnOff(now)}: {(pick == true ? FilteredGroupName : PlainGroupName)}";
                return g;
            }
            rule = $"the group it had at takeover (the game's Custom Radio Filter setting changed to {OnOff(now)}, but the HiFi's group for it could not be read)";
            return snap.Group;
        }
        rule = now != null && snap.FilterOption != null
            ? $"the group it had at takeover; the game's Custom Radio Filter setting is unchanged ({OnOff(now)})"
            : $"the group it had at takeover (the game's Custom Radio Filter setting could not be read: at takeover {OnOff(snap.FilterOption)}, now {OnOff(now)})";
        return snap.Group;
    }

#if SELFTESTS
    // ---------- SELFTEST speaker-restored: the radio player's speaker is back as the game had it ----------

    public const string RestoredKey = "speaker-restored";

    /// <summary>Frames after the release the speaker is read back: one whole game frame after the one the release ran in.</summary>
    private const int RestoreCheckFrames = 2;

    private sealed class RestoreCheck
    {
        public AudioSource Src = null!;
        public SourceSnapshot Snap = null!;
        public int Frame;
    }
    private static RestoreCheck? _restoreCheck;

    private static string NameOf(UnityEngine.Audio.AudioMixerGroup? g) => g == null ? "none" : g.WasCollected ? "?" : g.name;

    /// <summary>
    /// Main thread, every frame (SelfTest.Tick); costs one field read unless a release is waiting to be checked.
    /// <see cref="RestoreCheckFrames"/> frames after the release, the speaker is read back (SELFTEST speaker-restored).
    /// </summary>
    public static void TickRestoredCheck()
    {
        var c = _restoreCheck;
        if (c == null || Time.frameCount < c.Frame + RestoreCheckFrames) return;
        _restoreCheck = null;
        if (!Log.Verbose) return;
        if (Active) { Log.Debug($"SELFTEST {RestoredKey}: our station took the speaker again before it was read back; no verdict for that release."); return; }
        var hifi = SpotifyRadioMod.I?.HiFi;
        if (c.Src == null || c.Src.WasCollected || hifi == null || hifi.WasCollected)
        {
            Log.Debug($"SELFTEST {RestoredKey}: the HiFi speaker is gone {Time.frameCount - c.Frame} frames after the release (e.g. the truck was unloaded); no verdict.");
            return;
        }
        CheckRestored(c.Src, c.Snap, Time.frameCount - c.Frame);
    }

    /// <summary>
    /// Reads the speaker itself after the release and compares every setting we changed with the game's own values, taken
    /// before we changed anything (STANDARDS 1): the takeover copy for volume, flags, distances and curves (the game never
    /// sets this speaker's volume itself), and the group by <see cref="GameGroup"/>. VerboseLog only, once per release.
    /// </summary>
    private static void CheckRestored(AudioSource src, SourceSnapshot snap, int frames)
    {
        try
        {
            var bad = new List<string>();
            var wantGroup = GameGroup(snap, out string rule);
            var g = src.outputAudioMixerGroup;
            if (!SameGroup(g, wantGroup)) bad.Add($"group '{NameOf(g)}', the game's is '{NameOf(wantGroup)}' ({rule})");
            // Independent of our takeover copy: the game's own rule (HiFi.Init / OnPrefsChanged) for its Custom Radio Filter option
            // as it is now must give the group read back (a takeover copy taken from an already-changed speaker can't hide it).
            bool? optNow = FilterOption();
            var byRule = optNow == true ? snap.FilteredGroup : optNow == false ? snap.PlainGroup : null;
            if (byRule != null && !byRule.WasCollected && !SameGroup(g, byRule))
                bad.Add($"group '{NameOf(g)}' is not the game's group for its Custom Radio Filter setting ({OnOff(optNow)}): '{NameOf(byRule)}'");
            if (Math.Abs(src.volume - snap.Volume) > 0.001f) bad.Add($"volume {src.volume:0.###}, the game's at takeover was {snap.Volume:0.###}");
            if (src.bypassEffects != snap.BypassEffects) bad.Add($"bypass effects {src.bypassEffects}, the game's is {snap.BypassEffects}");
            if (src.bypassListenerEffects != snap.BypassListenerEffects) bad.Add($"bypass listener effects {src.bypassListenerEffects}, the game's is {snap.BypassListenerEffects}");
            if (src.bypassReverbZones != snap.BypassReverbZones) bad.Add($"bypass reverb zones {src.bypassReverbZones}, the game's is {snap.BypassReverbZones}");
            if (src.priority != snap.Priority) bad.Add($"priority {src.priority}, the game's is {snap.Priority}");
            if (Math.Abs(src.dopplerLevel - snap.Doppler) > 0.001f) bad.Add($"doppler {src.dopplerLevel:0.###}, the game's is {snap.Doppler:0.###}");
            if (Math.Abs(src.minDistance - snap.MinDistance) > 0.001f) bad.Add($"min distance {src.minDistance:0.###}, the game's is {snap.MinDistance:0.###}");
            if (Math.Abs(src.maxDistance - snap.MaxDistance) > 0.001f) bad.Add($"max distance {src.maxDistance:0.###}, the game's is {snap.MaxDistance:0.###}");
            if (src.rolloffMode != snap.Rolloff) bad.Add($"rolloff {src.rolloffMode}, the game's is {snap.Rolloff}");
            foreach (var (type, name) in RoomCurves)
            {
                var want = TakeoverCurve(snap, type);
                if (want == null || want.WasCollected)
                {
                    // Not readable at takeover, so never changed (ApplySpeaker copies only curves it can put back); the plain spatial blend still counts.
                    if (type == AudioSourceCurveType.SpatialBlend && Math.Abs(src.spatialBlend - snap.SpatialBlend) > 0.001f)
                        bad.Add($"spatial blend {src.spatialBlend:0.###}, the game's is {snap.SpatialBlend:0.###}");
                    continue;
                }
                var now = Curve(src, type);
                if (!SameCurve(now, want)) bad.Add($"{name} ({(now != null ? now.length.ToString() : "unreadable")} keys) differs from the game's ({want.length} keys)");
            }
            string speaker = src.gameObject.name;
            if (bad.Count == 0)
                Log.Info($"SELFTEST PASS {RestoredKey}: read {frames} frames after the release, the game's radio speaker '{speaker}' is back as the game had it " +
                         $"for its internet stations: group '{NameOf(wantGroup)}' ({rule}), volume {src.volume:0.##} as at takeover, and the bypass flags, priority, " +
                         $"doppler, distances, rolloff and 3D curves as at takeover.");
            else
                Log.Warn($"SELFTEST FAIL {RestoredKey}: read {frames} frames after the release, the game's radio speaker '{speaker}' is not back as the game had it: " +
                         $"{string.Join("; ", bad)}. Now: {Describe(src)}");
        }
        catch (Exception e) { Log.Warn($"SELFTEST FAIL {RestoredKey}: could not read the game's radio speaker back: {e.Message}"); }
    }
#endif

    private static AnimationCurve? TakeoverCurve(SourceSnapshot snap, AudioSourceCurveType type) => type switch
    {
        AudioSourceCurveType.CustomRolloff => snap.RolloffCurve,
        AudioSourceCurveType.SpatialBlend => snap.SpatialBlendCurve,
        AudioSourceCurveType.Spread => snap.SpreadCurve,
        AudioSourceCurveType.ReverbZoneMix => snap.ReverbZoneMixCurve,
        _ => null,
    };

    private static void RemoveFilter()
    {
        var f = _filter;
        _filter = null;
        if (f == null || f.WasCollected) return;
        try { Object.Destroy(f); } catch { f.enabled = false; }
    }

    /// <summary>Main-thread upkeep: re-attach our clip if something else on the HiFi changed the source.</summary>
    public static void Tick()
    {
        if (!Active) return;
        var src = _source;
        if (src == null || src.WasCollected) { Active = false; _filterApplied = null; _snapshot = null; _source = null; return; }
        // Our clip is gone but the speaker is not: release it properly, so the next takeover's snapshot is the game's settings, not ours.
        if (_clip == null) { Stop(); return; }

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

    /// <summary>
    /// The game's preferences changed (HiFi.OnPrefsChanged, which has just set the radio speaker's group for its Custom
    /// Radio Filter setting). Only for the HiFi whose radio speaker our station plays on. Filter state changed: apply our
    /// speaker settings again (Off -> On puts the game's own speaker settings back from takeover on the Custom Radio Filter
    /// group; On -> Off copies the built-in stations' speaker again) and log one line. Unchanged (OnPrefsChanged also fires
    /// for other options, e.g. every frame of a Music volume drag): only the group the game just rewrote is put back, no
    /// curve copies (STANDARDS 7).
    /// </summary>
    public static void RefreshMixerGroup(HiFi hifi)
    {
        var src = _source;
        if (!Active || src == null || src.WasCollected || hifi == null || hifi.WasCollected) return;
        var hifiSpeaker = hifi.m_internetRadioPlayerAudioSource;
        if (hifiSpeaker == null || hifiSpeaker.WasCollected || hifiSpeaker.Pointer != src.Pointer) return; // another HiFi
        bool filterOn = EffectiveFilter(_snapshot);
        if (_filterApplied == filterOn)
        {
            ApplyGroup(hifi, src, filterOn);
            return;
        }
        ApplySpeaker(hifi, src, filterOn);
        _filterApplied = filterOn;
        string source = FilterSource();
        Log.Info(filterOn
            ? $"Custom Radio Filter On ({source}): the '{Config.EffectiveStationName}' station now plays with the game's old-radio sound, like its own custom stations."
            : $"Custom Radio Filter Off ({source}): the '{Config.EffectiveStationName}' station now sounds like the built-in stations (e.g. Gold Rock).");
        Log.Debug($"Custom Radio Filter switched to {OnOff(filterOn)} while our station plays. Now: {Describe(src)}");
#if SELFTESTS
        RaiseFilterApplied(filterOn, isSwitch: true, source);
#endif
    }

#if SELFTESTS
    private static void RaiseFilterApplied(bool filterOn, bool isSwitch, string source)
    {
        try { FilterApplied?.Invoke(filterOn, isSwitch, source); }
        catch (Exception e) { Log.Debug($"A filter-state listener failed: {e.Message}"); }
    }
#endif

    private static void Reassert(AudioSource src, string why)
    {
        _reasserts++;
        _stoppedSince = -1;
        if (Time.unscaledTime >= _nextReassertLog)
        {
            _nextReassertLog = Time.unscaledTime + 5f;
            Log.Warn($"HiFi AudioSource interference ({why}); re-attaching our station's clip. Total: {_reasserts}");
        }
        src.clip = _clip;
        src.loop = true;
        src.Play();
    }

    /// <summary>
    /// Filter off: the settings of the built-in stations' speaker ('StarTruck_Hifi'), read from it now.
    /// Filter on: the game's own radio player settings (as taken at takeover, never overwritten) on the game's Custom Radio
    /// Filter group, as the game plays its own custom stations (1.0).
    /// </summary>
    private static void ApplySpeaker(HiFi hifi, AudioSource src, bool filterOn)
    {
        if (filterOn)
        {
            if (_snapshot != null && _snapshot.Source == src.Pointer) PutBackGameSpeaker(src, _snapshot, group: false); // the group is set just below
            ApplyGroup(hifi, src, true);
            return;
        }

        var music = hifi.m_musicAudioSource;
        if (music == null || music.WasCollected)
        {
            Log.Warn("The HiFi has no built-in stations' speaker to copy; our station keeps the radio player's own sound settings.");
            return;
        }
        if (music.volume > SilentVolume) { if (src.volume != music.volume) src.volume = music.volume; }
        else Log.Debug($"The built-in stations' speaker '{music.gameObject.name}' is at volume 0 right now; our speaker keeps volume {src.volume:0.##}.");
        ApplyGroup(hifi, src, false);
        if (src.bypassEffects != music.bypassEffects) src.bypassEffects = music.bypassEffects;
        if (src.bypassListenerEffects != music.bypassListenerEffects) src.bypassListenerEffects = music.bypassListenerEffects;
        if (src.bypassReverbZones != music.bypassReverbZones) src.bypassReverbZones = music.bypassReverbZones;
        if (src.priority != music.priority) src.priority = music.priority;
        if (src.dopplerLevel != music.dopplerLevel) src.dopplerLevel = music.dopplerLevel;
        SetDistances(src, music.minDistance, music.maxDistance);
        if (src.rolloffMode != music.rolloffMode) src.rolloffMode = music.rolloffMode;
        // Curves, not the plain properties: writing spatialBlend / spread / reverbZoneMix replaces the curve with a constant (row 39).
        // Only a curve whose game copy was read at takeover is changed: one we couldn't read could not be put back.
        var snap = _snapshot != null && _snapshot.Source == src.Pointer ? _snapshot : null;
        foreach (var (type, _) in RoomCurves)
        {
            if (snap == null || TakeoverCurve(snap, type) == null) continue;
            var want = Curve(music, type);
            if (want != null && !SameCurve(Curve(src, type), want)) src.SetCustomCurve(type, want);
        }
    }

    /// <summary>
    /// Only the mixer group of the filter state (what HiFi.OnPrefsChanged rewrites): On = the game's Custom Radio Filter group,
    /// Off = the built-in stations' speaker's group. Written only when it differs; warns (once per state) when there is none.
    /// </summary>
    private static void ApplyGroup(HiFi hifi, AudioSource src, bool filterOn)
    {
        UnityEngine.Audio.AudioMixerGroup? want;
        if (filterOn) want = hifi.m_internetRadioPlayerCustomRadioFilterMixerGroup;
        else
        {
            var music = hifi.m_musicAudioSource;
            if (music == null || music.WasCollected) return; // ApplySpeaker said so at the state change
            want = music.outputAudioMixerGroup;
        }
        if (want != null && !want.WasCollected) { if (!SameGroup(src.outputAudioMixerGroup, want)) src.outputAudioMixerGroup = want; }
        else Log.WarnOnce($"no-group-{filterOn}", filterOn
            ? $"The HiFi has no Custom Radio Filter group ({FilteredGroupName}); our speaker stays on '{src.outputAudioMixerGroup?.name ?? "none"}'."
            : $"The built-in stations' speaker has no mixer group; our speaker stays on '{src.outputAudioMixerGroup?.name ?? "none"}'.");
    }

    /// <summary>
    /// Puts the game's own speaker settings back, in the reverse order of <see cref="ApplySpeaker"/>; writes only what differs.
    /// Volume: the game's from takeover (the game never sets this speaker's volume itself). Mixer group (unless
    /// <paramref name="group"/> is false): <see cref="GameGroup"/>, so a Custom Radio Filter change made while our station
    /// played is honoured.
    /// </summary>
    private static void PutBackGameSpeaker(AudioSource src, SourceSnapshot snap, bool group = true)
    {
        RestoreCurve(src, AudioSourceCurveType.ReverbZoneMix, snap.ReverbZoneMixCurve);
        RestoreCurve(src, AudioSourceCurveType.Spread, snap.SpreadCurve);
        RestoreCurve(src, AudioSourceCurveType.SpatialBlend, snap.SpatialBlendCurve);
        RestoreCurve(src, AudioSourceCurveType.CustomRolloff, snap.RolloffCurve);
        // Curve unreadable at takeover: at least the plain value (only when it differs, see above).
        if (snap.SpatialBlendCurve == null && src.spatialBlend != snap.SpatialBlend) src.spatialBlend = snap.SpatialBlend;
        if (src.rolloffMode != snap.Rolloff) src.rolloffMode = snap.Rolloff;
        SetDistances(src, snap.MinDistance, snap.MaxDistance);
        if (src.dopplerLevel != snap.Doppler) src.dopplerLevel = snap.Doppler;
        if (src.priority != snap.Priority) src.priority = snap.Priority;
        if (src.bypassReverbZones != snap.BypassReverbZones) src.bypassReverbZones = snap.BypassReverbZones;
        if (src.bypassListenerEffects != snap.BypassListenerEffects) src.bypassListenerEffects = snap.BypassListenerEffects;
        if (src.bypassEffects != snap.BypassEffects) src.bypassEffects = snap.BypassEffects;
        if (group)
        {
            var g = GameGroup(snap, out _);
            if ((g == null || !g.WasCollected) && !SameGroup(src.outputAudioMixerGroup, g)) src.outputAudioMixerGroup = g;
        }
        if (src.volume != snap.Volume) src.volume = snap.Volume;
    }

    private static void RestoreCurve(AudioSource src, AudioSourceCurveType type, AnimationCurve? game)
    {
        if (game == null || game.WasCollected) return;
        if (!SameCurve(Curve(src, type), game)) src.SetCustomCurve(type, game);
    }

    /// <summary>Min / max distance, written only when different and in an order that keeps min below max.</summary>
    private static void SetDistances(AudioSource src, float min, float max)
    {
        if (src.minDistance == min && src.maxDistance == max) return;
        if (min > src.maxDistance) { src.maxDistance = max; src.minDistance = min; }
        else { src.minDistance = min; src.maxDistance = max; }
    }

    private static bool SameGroup(UnityEngine.Audio.AudioMixerGroup? a, UnityEngine.Audio.AudioMixerGroup? b) =>
        a == null || b == null ? a == null && b == null : a.Pointer == b.Pointer;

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
        }
        catch
        {
            // Never let an exception escape onto Unity's audio thread.
        }
    }
}
