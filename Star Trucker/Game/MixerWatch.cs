#if SELFTESTS
// Test build only (SELFTESTS, row 61): in-game selftest code, left out of the release build players download.
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace SpotifyRadio.Game;

/// <summary>
/// Row 39 proof: our station sounds like the game's own radio as you move (quieter in the airlock, quieter again
/// outside, muffled in the suit). The game does all of that in its assets: AudioManager blends mixer snapshots
/// (AudioSnapshotSwitcher.BlendTo) that act on the HiFi's music mixer groups, and the speaker's own 3D
/// rolloff does the airlock drop. With Custom Radio Filter off our station plays like the built-in stations (row 48): on the HiFi's radio player
/// speaker with the settings and mixer group of the built-in stations' speaker ('StarTruck_Hifi'), so the game's
/// muffling applies to it the same way. Checked each time the game's sound changes, while our station plays:
///   follows-game-sound  Custom Radio Filter off (SpotifyPlayback.FilterOn false): our speaker has the built-in stations'
///                       speaker's settings right now (mixer group, volume, bypass flags, rolloff, distances, doppler,
///                       priority, 3D curves).
///                       Filter on: our speaker is on the HiFi's radio-filter group, does not bypass effects,
///                       and keeps the game's volume, spatial blend, rolloff and distances from takeover (1.0 path).
/// Also keeps the game's current sound snapshot (<see cref="CurrentSnapshot"/>) for SELFTEST station-level, which only
/// compares two levels measured under the same snapshot, and whether the mixer has finished blending to it
/// (<see cref="SoundSettled"/>) for SELFTEST station-level and radio-filter-*.
/// Runs (and logs PASS / FAIL) only with VerboseLog on; its hook is applied only when VerboseLog is on at game start. Costs nothing per frame.
/// </summary>
internal static class MixerWatch
{
    public const string Key = "follows-game-sound";

    private static string? _lastId;

    /// <summary>The game's sound snapshot last blended to (AudioSnapshotSwitcher.BlendTo id); null = none seen since game start.</summary>
    public static string? CurrentSnapshot => _lastId;

    /// <summary>True once the BlendTo hook is applied (only when VerboseLog is on at game start); false = the game's sound is not tracked.</summary>
    public static bool Hooked { get; set; }

    /// <summary>Unscaled time when the game's mixer has finished its last blend (BlendTo's blend time + <see cref="SettleSeconds"/>).</summary>
    private static float _settledAt;

    /// <summary>Margin after a blend's own time before the mix counts as settled.</summary>
    public const float SettleSeconds = 0.25f;
    /// <summary>The longest blend we wait for (a broken blend time must not stop the reads for good).</summary>
    private const float MaxBlendSeconds = 10f;

    /// <summary>
    /// False while the game's mixer is still blending to the snapshot it last switched to (AudioSnapshotSwitcher.BlendTo's
    /// blend time, plus <see cref="SettleSeconds"/>): sound read at the listener then is part old, part new snapshot.
    /// True when the game's sound is not tracked this run (<see cref="Hooked"/> false).
    /// </summary>
    public static bool SoundSettled => !Hooked || Time.unscaledTime >= _settledAt;

    /// <summary>Every BlendTo call (also one to the same snapshot, e.g. from the pause menu) moves the settled time.</summary>
    private static void NoteBlend(float blendTime)
    {
        float t = float.IsFinite(blendTime) ? Math.Clamp(blendTime, 0f, MaxBlendSeconds) : 0f;
        _settledAt = Math.Max(_settledAt, Time.unscaledTime + t + SettleSeconds);
    }

    /// <summary>For log lines: "the game sound '&lt;id&gt;'", what null means, or that the game's sound is not tracked this run.</summary>
    public static string SoundText(string? id) =>
        !Hooked ? "a game sound that is not tracked this run (VerboseLog was turned on after the game started)"
        : $"the game sound '{id ?? "the game's starting sound (no change seen yet)"}'";

    [HarmonyPatch(typeof(AudioSnapshotSwitcher), nameof(AudioSnapshotSwitcher.BlendTo))]
    internal static class AudioSnapshotSwitcher_BlendTo
    {
        private static void Postfix(string __0, float __1)
        {
            try { NoteBlend(__1); OnGameSoundChanged(__0); }
            catch (Exception e) { Log.Debug($"Game sound check failed: {e.Message}"); }
        }
    }

    private static void OnGameSoundChanged(string? id)
    {
        if (string.Equals(id, _lastId, StringComparison.Ordinal)) return; // only real changes
        _lastId = id;
        if (!Log.Verbose || !SpotifyPlayback.Active) return; // selftests only with VerboseLog on
        var src = SpotifyPlayback.Source;
        var game = SpotifyPlayback.Takeover;
        var hifi = SpotifyRadioMod.I?.HiFi;
        if (src == null || src.WasCollected || game == null || hifi == null) return;

        if (!SpotifyPlayback.FilterOn)
        {
            var music = hifi.m_musicAudioSource;
            var diff = music == null || music.WasCollected ? new List<string> { "the HiFi has no built-in stations' speaker to compare with" }
                                                           : SpotifyPlayback.DiffersFromBuiltIn(src, music);
            string state = $"our station plays on '{src.gameObject.name}' group '{(src.outputAudioMixerGroup != null ? src.outputAudioMixerGroup.name : "none")}', " +
                           $"volume {src.volume:F2}{(music != null && !music.WasCollected ? SpotifyPlayback.VolumeNote(music) : "")}, spatial blend {src.spatialBlend:F2}, " +
                           $"rolloff {src.rolloffMode} {src.minDistance:0.##}-{src.maxDistance:0.##} m";
            Log.Debug($"Game sound changed to '{id}'; {state}.");
            if (diff.Count > 0)
                Log.Warn($"SELFTEST FAIL {Key}: game sound changed to '{id}', but our speaker differs from the built-in stations' speaker" +
                         $"{(music != null && !music.WasCollected ? $" '{music.gameObject.name}'" : "")}: {string.Join("; ", diff)}. Now: {state}.");
            else
            {
                string volNote = SpotifyPlayback.VolumeNote(music!);
                string same = volNote.Length == 0 ? "the same mixer group, volume and 3D settings" : $"the same mixer group and 3D settings{volNote}";
                Log.Info($"SELFTEST PASS {Key}: game sound changed to '{id}'; {state}: {same} as the built-in stations' " +
                         $"speaker '{music!.gameObject.name}', so the game's change applies to our station as to the built-in stations.");
            }
            return;
        }

        // Custom Radio Filter on (the game's option, or RadioFilter = On): only the HiFi's radio-filter group counts.
        var bad = DiffersFromFilteredRoute(src, hifi, game, out string now);
        Log.Debug($"Game sound changed to '{id}'; {now}.");
        if (bad.Count > 0)
            Log.Warn($"SELFTEST FAIL {Key}: game sound changed to '{id}', but {string.Join("; ", bad)}. Now: {now}.");
        else
            Log.Info($"SELFTEST PASS {Key}: game sound changed to '{id}'; {now}: {SpotifyPlayback.FilteredGroupName} with the game's own 3D settings, so the game's change applies to our station too (Custom Radio Filter On).");
    }

    /// <summary>
    /// Custom Radio Filter on: where our speaker differs from the game's own custom-station path, read from the speaker now:
    /// the HiFi's radio-filter group (the same object the game gives its own custom stations), no bypass of the mixer or
    /// listener effects, and the game's own radio player volume, spatial blend, rolloff and distances from takeover.
    /// Empty = right. <paramref name="now"/> describes the speaker for log lines. Selftests only (allocates).
    /// </summary>
    internal static List<string> DiffersFromFilteredRoute(AudioSource src, HiFi hifi, SpotifyPlayback.SourceSnapshot game, out string now)
    {
        var group = src.outputAudioMixerGroup;
        var filtered = hifi.m_internetRadioPlayerCustomRadioFilterMixerGroup;
        string groupName = group != null ? group.name : "none";
        bool onRadioGroup = group != null && filtered != null && group.Pointer == filtered.Pointer;
        int blendKeys = SpotifyPlayback.CurveKeys(src, AudioSourceCurveType.SpatialBlend);
        int rolloffKeys = SpotifyPlayback.CurveKeys(src, AudioSourceCurveType.CustomRolloff);

        var bad = new List<string>();
        if (!onRadioGroup) bad.Add($"group '{groupName}' is not {SpotifyPlayback.FilteredGroupName} '{filtered?.name ?? "none"}'");
        if (src.bypassEffects) bad.Add("it bypasses the mixer effects");
        if (src.bypassListenerEffects) bad.Add("it bypasses the listener effects");
        Compare(bad, "volume", src.volume, game.Volume);
        Compare(bad, "spatial blend", src.spatialBlend, game.SpatialBlend);
        if (blendKeys != game.SpatialBlendKeys) bad.Add($"spatial blend curve has {blendKeys} keys, the game's had {game.SpatialBlendKeys}");
        if (src.rolloffMode != game.Rolloff) bad.Add($"rolloff {src.rolloffMode}, the game's is {game.Rolloff}");
        if (rolloffKeys != game.RolloffKeys) bad.Add($"rolloff curve has {rolloffKeys} keys, the game's had {game.RolloffKeys}");
        Compare(bad, "min distance", src.minDistance, game.MinDistance);
        Compare(bad, "max distance", src.maxDistance, game.MaxDistance);

        now = $"our station plays on '{src.gameObject.name}' group '{groupName}', volume {src.volume:F2}, spatial blend {src.spatialBlend:F2} " +
              $"({blendKeys} keys), rolloff {src.rolloffMode} ({rolloffKeys} keys) {src.minDistance:0.##}-{src.maxDistance:0.##} m";
        return bad;
    }

    private static void Compare(List<string> bad, string what, float now, float game)
    {
        if (Math.Abs(now - game) > 0.001f) bad.Add($"{what} {now:0.###}, the game's is {game:0.###}");
    }
}
#endif
