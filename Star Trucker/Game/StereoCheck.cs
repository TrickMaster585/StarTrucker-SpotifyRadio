using Il2Cpp;
using UnityEngine;
#if SELFTESTS
using HarmonyLib;
using Il2CppEPOOutline;
#endif

namespace SpotifyRadio.Game;

/// <summary>
/// The stereo's look while our station plays (rows 44, 32).
///
/// Highlight (row 44), from the game's own data and code: the whole stereo is ONE interactable, HiFi_InteractButton
/// (one BoxCollider, InteractTarget, HiFiToggleButton, EPO Outlinable). The knobs and keys have no collider or
/// InteractTarget of their own. InteractTarget.Awake turns its Outlinable off, OnHoverOver turns it on, OnHoverOut
/// off again; that Outlinable's outline targets in the truck prefab are the case, bracket, flap, all six keys and
/// both knobs. So the vanilla game lights the whole stereo when you aim at it; our mod never touches it.
///   stereo-highlight  each time the aim lands on the stereo: the parts really lit (every enabled Outlinable on the
///                     stereo, its renderers that are on) against the game's own set below.
///
/// Power lights (row 32): the game's per-frame HiFi.RefreshDisplay (called from HiFi.Update) both feeds the display
/// AND fades the power lights (m_powerLEDFade: +2/s with the radio on, -0.5/s off, applied as emission through
/// m_powerLEDEmissionPropBlock on m_renderersForPowerLEDs). We block RefreshDisplay while our station plays (the
/// display is ours), which froze the lights at whatever they were at takeover: off when our station started in the
/// first half second of the radio coming on. <see cref="Tick"/> runs the light part the game's way meanwhile.
///   stereo-lights     after our station takes over: the power-light renderers' emission, read back from the
///                     renderers, is the game's power-on value.
/// Both checks are in the test build only (SELFTESTS) and run (and log PASS / FAIL) only with VerboseLog on; the highlight hook
/// is applied only when VerboseLog is on at game start. The light fade is in both builds and runs for everyone. Nothing per
/// frame but the game's own light fade.
/// </summary>
internal static class StereoCheck
{
#if SELFTESTS
    public const string HighlightKey = "stereo-highlight";
    public const string LightsKey = "stereo-lights";

    // The game's own highlight set: HiFi_InteractButton's Outlinable.outlineTargets in the truck prefab
    // (packedassets bundle, StarTruck/Interior/Hifi_Root/StarTruck_Hifi/HiFi_InteractButton): renderer -> part.
    private static readonly (string Renderer, string Part)[] GameSet =
    {
        ("Hifi_LOD0", "case"), ("Hifi_Handle_LOD0", "bracket"), ("Hifi_Flap_LOD0", "flap"),
        ("Hifi_Button1_LOD0", "Stop key"), ("Hifi_Button2_LOD0", "Play key"), ("Hifi_Button3_LOD0", "key 1"),
        ("Hifi_Button4_LOD0", "key 2"), ("Hifi_Button5_LOD0", "key 3"), ("Hifi_Button6_LOD0", "Eject key"),
        ("Hifi_Knob_Left_LOD0", "VOLUME knob"), ("Hifi_Knob_Right_LOD0", "TUNING knob"),
    };

    private const float LightsVerdictBySeconds = 3f; // gameplay seconds after takeover (the fade takes 0.5 s)

    private static string? _lastHighlightVerdict;
    private static int _lastTickFrame = -10;
    private static bool _lightsPending;
    private static float _lightsElapsed;
    private static MaterialPropertyBlock? _readBlock;
#endif

    // HiFi.RefreshDisplay's light fade (GameAssembly constants): per second up with the radio on, down otherwise.
    private const float FadeUpPerSecond = 2f, FadeDownPerSecond = -0.5f;
    private static bool _tickFailed;

#if SELFTESTS
    // ---------- stereo-highlight ----------

    [HarmonyPatch(typeof(InteractTarget), nameof(InteractTarget.OnHoverOver))]
    internal static class InteractTarget_OnHoverOver
    {
        // The raycaster calls this only when the aim moves to another interactable (not every frame).
        private static void Postfix(InteractTarget __instance)
        {
            try { OnHoverOver(__instance); }
            catch (Exception e) { Log.Debug("Stereo highlight check failed: " + e.Message); }
        }
    }

    private static void OnHoverOver(InteractTarget target)
    {
        if (!Log.Verbose) return; // selftests only with VerboseLog on
        if (target.GetComponent<HiFiToggleButton>() == null) return;
        var hifi = target.GetComponentInParent<HiFi>();
        var root = hifi != null ? hifi.transform : target.transform.parent;
        if (root == null) return;

        var lit = new List<string>();
        foreach (var o in root.GetComponentsInChildren<Outlinable>(true))
        {
            if (o == null || !o.isActiveAndEnabled) continue;
            var targets = o.outlineTargets;
            if (targets == null) continue;
            for (int i = 0; i < targets.Count; i++)
            {
                var r = targets[i]?.renderer;
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                string name = r.gameObject.name;
                if (!lit.Contains(name)) lit.Add(name);
            }
        }

        var missing = GameSet.Where(p => !lit.Contains(p.Renderer)).Select(p => p.Part).ToList();
        var extra = lit.Where(n => GameSet.All(p => p.Renderer != n)).ToList();
        string context = SpotifyPlayback.Active ? "our station playing" : $"HiFi {hifi?.m_mode.ToString() ?? "?"}";
        string verdict = $"{context}|{string.Join(",", lit)}";
        if (verdict == _lastHighlightVerdict) return; // only log when what is lit (or whose station plays) changes
        _lastHighlightVerdict = verdict;

        Log.Debug($"Aiming at the stereo ({context}): the highlight is on {lit.Count} renderers: {string.Join(", ", lit)}.");
        if (missing.Count == 0 && extra.Count == 0)
        {
            Log.Info($"SELFTEST PASS {HighlightKey}: aiming at the stereo lights {lit.Count} parts, the same as the game's own highlight set " +
                     $"({string.Join(", ", GameSet.Select(p => p.Part))})");
        }
        else
        {
            Log.Warn($"SELFTEST FAIL {HighlightKey}: aiming at the stereo ({context}) lights {lit.Count} parts, not the game's own highlight set of {GameSet.Length}" +
                     $"{(extra.Count > 0 ? $"; extra: {string.Join(", ", extra)}" : "")}{(missing.Count > 0 ? $"; missing: {string.Join(", ", missing)}" : "")}.");
        }
    }
#endif

    // ---------- power lights ----------

    /// <summary>
    /// HiFi.RefreshDisplay prefix while our station plays (the display part stays blocked): the power-light fade
    /// exactly as the game does it, so the lights come on / go off as in vanilla. Writes only while the fade moves.
    /// </summary>
    public static void Tick(HiFi hifi)
    {
        try
        {
#if SELFTESTS
            int frame = Time.frameCount;
            if (frame - _lastTickFrame > 1) { _lightsPending = Log.Verbose; _lightsElapsed = 0f; } // our station just took over (checked only with VerboseLog on)
            _lastTickFrame = frame;
#endif

            float dt = Time.deltaTime;
            bool on = hifi.m_mode == HiFi.HiFiMode.Radio;
            float fade = Math.Clamp(hifi.m_powerLEDFade + (on ? FadeUpPerSecond : FadeDownPerSecond) * dt, 0f, 1f);
            hifi.m_powerLEDFade = fade;
            if (fade != hifi.m_appliedPowerLEDFade)
            {
                hifi.m_appliedPowerLEDFade = fade;
                var block = hifi.m_powerLEDEmissionPropBlock;
                var renderers = hifi.m_renderersForPowerLEDs;
                if (block != null && renderers != null)
                {
                    var c = hifi.m_powerLEDEmissionColor;
                    block.SetColor(hifi.m_mtlPropEmissionColor, new Color(c.r * fade, c.g * fade, c.b * fade, c.a * fade));
                    foreach (var r in renderers)
                        if (r != null) r.SetPropertyBlock(block);
                }
            }

#if SELFTESTS
            if (!_lightsPending || !on) return; // radio off / tape: no verdict, the lights are meant to be off
            _lightsElapsed += dt;
            if (fade >= 1f || _lightsElapsed >= LightsVerdictBySeconds) CheckLights(hifi);
#endif
        }
        catch (Exception e)
        {
#if SELFTESTS
            _lightsPending = false;
#endif
            if (!_tickFailed) { _tickFailed = true; Log.Warn("Stereo power lights: " + e.Message); }
        }
    }

#if SELFTESTS
    private static void CheckLights(HiFi hifi)
    {
        _lightsPending = false;
        var renderers = hifi.m_renderersForPowerLEDs;
        Color want = hifi.m_powerLEDEmissionColor; // the game's power-on value (fade 1)
        int id = hifi.m_mtlPropEmissionColor;
        _readBlock ??= new MaterialPropertyBlock();
        var bad = new List<string>();
        var names = new List<string>();
        Color seen = Color.black;
        if (renderers == null || renderers.Length == 0) bad.Add("the HiFi lists no power-light renderers");
        else
            foreach (var r in renderers)
            {
                if (r == null) { bad.Add("a power-light renderer is gone"); continue; }
                names.Add(r.gameObject.name);
                if (!r.HasPropertyBlock()) { bad.Add($"{r.gameObject.name} has no light value set"); continue; }
                r.GetPropertyBlock(_readBlock);
                seen = _readBlock.GetColor(id);
                if (!Near(seen, want)) bad.Add($"{r.gameObject.name} shows {Rgb(seen)}");
            }

        if (bad.Count == 0)
        {
            Log.Info($"SELFTEST PASS {LightsKey}: the stereo's power lights are on while our station plays: {names.Count} renderers " +
                     $"({string.Join(", ", names)}) show emission {Rgb(seen)}, the game's power-on value.");
        }
        else
        {
            Log.Warn($"SELFTEST FAIL {LightsKey}: {_lightsElapsed:F1} s after our station took over, the stereo's power lights are not at the game's " +
                     $"power-on value {Rgb(want)}: {string.Join("; ", bad)} (light fade {hifi.m_powerLEDFade:F2}).");
        }
    }

    private static bool Near(Color a, Color b) =>
        Math.Abs(a.r - b.r) < 0.01f && Math.Abs(a.g - b.g) < 0.01f && Math.Abs(a.b - b.b) < 0.01f && Math.Abs(a.a - b.a) < 0.01f;

    private static string Rgb(Color c) => $"({c.r:0.##}, {c.g:0.##}, {c.b:0.##})";
#endif
}
