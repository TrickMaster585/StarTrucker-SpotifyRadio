using HarmonyLib;
using Il2Cpp;
using Il2CppCrosstales.Radio;
using Il2CppCrosstales.Radio.Model;

namespace SpotifyRadio.Game;

/// <summary>
/// Harmony patches on the game's radio code. Each nested class is applied individually (see
/// SpotifyRadioMod.ApplyPatches) so one failure doesn't disable the rest.
/// </summary>
internal static class Patches
{
    // ---------- station list ----------

    [HarmonyPatch(typeof(AudioManager), nameof(AudioManager.RefreshRadioStations))]
    internal static class AudioManager_RefreshRadioStations
    {
        private static void Prefix()
        {
            StationGuard.Observe("noticed by the mod", SpotifyRadioMod.I?.HiFi);
            StationGuard.BeforeRefresh();
        }

        private static void Postfix()
        {
            SpotifyStation.EnsureRegistered();
            // The game re-picks the selection while rebuilding; this is where it used to fall back to Spotify (bug 4).
            StationGuard.AfterRefresh(SpotifyRadioMod.I?.HiFi);
        }
    }

    [HarmonyPatch(typeof(AudioManager), nameof(AudioManager.GetAllRadioStations))]
    internal static class AudioManager_GetAllRadioStations
    {
        private static void Postfix(Il2CppSystem.Collections.Generic.List<BaseRadioStationInstance> __result)
        {
            if (__result != null && !SpotifyStation.Contains(__result)) __result.Add(SpotifyStation.Instance);
        }
    }

    // ---------- keep Crosstales from trying to stream our sentinel URL ----------

    [HarmonyPatch(typeof(RadioPlayer), nameof(RadioPlayer.Play))]
    internal static class RadioPlayer_Play
    {
        private static bool Prefix(RadioPlayer __instance)
        {
            var station = __instance.Station;
            if (station == null || !SpotifyStation.IsUrl(station.Url)) return true;
            Log.Debug("Blocked Crosstales RadioPlayer.Play for our station.");
            SpotifyRadioMod.I?.OnGameTriedToStream(station);
            return false;
        }

        private static void Postfix(RadioPlayer __instance)
        {
            var st = __instance.Station;
            if (st != null && !SpotifyStation.IsUrl(st.Url))
                Log.Debug($"Game station starting: Crosstales RadioPlayer.Play '{st.Name}' | speaker: {SpotifyPlayback.Describe(__instance.Source)}");
        }
    }

    [HarmonyPatch(typeof(RadioPlayer), nameof(RadioPlayer.Stop))]
    internal static class RadioPlayer_Stop
    {
        private static void Prefix(RadioPlayer __instance)
        {
            var st = __instance.Station;
            if (st != null && !SpotifyStation.IsUrl(st.Url))
                Log.Debug($"Crosstales RadioPlayer.Stop '{st.Name}' (playback {__instance.isPlayback}, audio {__instance.isAudioPlaying})");
        }
    }

    [HarmonyPatch(typeof(RadioPlayer), nameof(RadioPlayer.Restart))]
    internal static class RadioPlayer_Restart
    {
        private static bool Prefix(RadioPlayer __instance)
        {
            var station = __instance.Station;
            return station == null || !SpotifyStation.IsUrl(station.Url);
        }
    }

    [HarmonyPatch(typeof(AudioManager), nameof(AudioManager.OnRadioPlayerError))]
    internal static class AudioManager_OnRadioPlayerError
    {
        private static bool Prefix(RadioStation __0, string __1)
        {
            if (__0 == null || !SpotifyStation.IsUrl(__0.Url)) return true;
            Log.Debug("Swallowed AudioManager.OnRadioPlayerError for our station: " + __1);
            return false;
        }
    }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.OnRadioPlayerErrorInfo))]
    internal static class HiFi_OnRadioPlayerErrorInfo
    {
        private static bool Prefix(RadioStation __0, string __1)
        {
            if (__0 == null || !SpotifyStation.IsUrl(__0.Url))
            {
#if SELFTESTS
                try { SelfTest.OnStreamError(__0, __1); } // a game stream failed: the sound check says so instead of blaming the hand-back
                catch (Exception e) { Log.Debug("Sound check: reading the stream error failed: " + e.Message); }
#endif
                return true;
            }
            Log.Debug("Swallowed HiFi.OnRadioPlayerErrorInfo for our station: " + __1);
            return false;
        }
    }

    // ---------- HiFi ----------

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.OnRadioPlayerAudioStart))]
    internal static class HiFi_OnRadioPlayerAudioStart
    {
        private static void Postfix(HiFi __instance, RadioStation __0)
        {
            if (__0 == null || SpotifyStation.IsUrl(__0.Url)) return;
            Log.Debug($"Game station audio started: '{__0.Name}' | speaker: {SpotifyPlayback.Describe(__instance.m_internetRadioPlayerAudioSource)}");
            HandBack.OnGameAudioStarted(); // the hand-back worked: the station rescue stands down
        }
    }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.OnEnable))]
    internal static class HiFi_OnEnable
    {
        private static void Postfix(HiFi __instance) => SpotifyRadioMod.I?.SetHiFi(__instance);
    }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.RefreshDisplay))]
    internal static class HiFi_RefreshDisplay
    {
        // While our station plays, the LCD belongs to HiFiTicker. This method also fades the stereo's power lights:
        // that part still runs, the game's way (StereoCheck.Tick, row 32).
        private static bool Prefix(HiFi __instance)
        {
            if (!SpotifyPlayback.Active) return true;
            StereoCheck.Tick(__instance);
            return false;
        }
    }

    // ---------- LCD: while Spotify plays, HiFiTicker writes the text; the game's display code is paused ----------

    [HarmonyPatch(typeof(HiFiDisplay), nameof(HiFiDisplay.Process))]
    internal static class HiFiDisplay_Process
    {
        public static long Calls;
        private static bool Prefix(HiFiDisplay __instance)
        {
            Calls++;
            return !HiFiTicker.Owns(__instance);
        }
    }

    [HarmonyPatch(typeof(HiFiDisplay), nameof(HiFiDisplay.RefreshDisplayedText))]
    internal static class HiFiDisplay_RefreshDisplayedText
    {
        private static bool Prefix(HiFiDisplay __instance) => !HiFiTicker.Owns(__instance);
    }

    [HarmonyPatch(typeof(HiFiDisplay), nameof(HiFiDisplay.QueueDisplayAction))]
    internal static class HiFiDisplay_QueueDisplayAction
    {
        private static bool Prefix(HiFiDisplay __instance, HiFiDisplayAction __0)
        {
            bool owned = HiFiTicker.Owns(__instance);
            Log.Debug($"Game queued LCD message '{__0?.message}'{(owned ? " (suppressed: our station owns the LCD)" : "")}");
            return !owned;
        }
    }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.OnPrefsChanged))]
    internal static class HiFi_OnPrefsChanged
    {
        private static void Postfix(HiFi __instance)
        {
            try { SpotifyPlayback.RefreshMixerGroup(__instance); }
            catch (Exception e) { Log.WarnOnce("prefs-changed-speaker", "Applying our station's speaker settings after a settings change failed: " + e.Message); }
        }
    }

    // ---------- buttons ----------

    [HarmonyPatch(typeof(HiFiToggleButton), nameof(HiFiToggleButton.OnSecondaryInteract))]
    internal static class HiFiToggleButton_OnSecondaryInteract
    {
        private static bool Prefix()
        {
#if SELFTESTS
            RadioBackOn.Stop("you used the stereo's second button");
#endif
            var action = Config.HiFiSecondaryButton.Value;
            Log.Debug($"HiFiToggleButton.OnSecondaryInteract (our station active: {SpotifyPlayback.Active}, mapped to {action})");
            if (!SpotifyPlayback.Active || action == MediaAction.Game) return true;
            SpotifyRadioMod.I?.DoMedia(action, "you used the stereo's play / pause / skip button");
            return false;
        }
    }

    [HarmonyPatch(typeof(RadioScreen), nameof(RadioScreen.OnRadioStationSelected))]
    internal static class RadioScreen_OnRadioStationSelected
    {
        private static void Prefix(BaseRadioStationInstance __0)
        {
            StationGuard.MarkListPick();
#if SELFTESTS
            RadioBackOn.Stop("you picked a station in the radio list");
#endif
            if (!SpotifyStation.Is(__0) || !SpotifyPlayback.Active) return;
            // Its ReselectStationInList action, plus Play (picking the station always plays, row 69): SpotifyRadioMod.OnStationRepicked.
            SpotifyRadioMod.I?.OnStationRepicked();
        }
    }

    // ---------- debug tracing of the HiFi's entry points (only logs when VerboseLog = true) ----------

    [HarmonyPatch(typeof(ToggleButton), nameof(ToggleButton.OnInteract))]
    internal static class ToggleButton_OnInteract
    {
        private static void Postfix(ToggleButton __instance)
        {
            if (!Log.Verbose || __instance.TryCast<HiFiToggleButton>() == null) return;
            Log.Debug($"HiFiToggleButton.OnInteract (primary) -> activated={__instance.activated}");
#if SELFTESTS
            RadioBackOn.OnPowerButton(); // the player's press stops the Radio back-on check (its own presses don't)
#endif
        }
    }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.EnableRadio))]
    internal static class HiFi_EnableRadio { private static void Postfix() => Log.Debug("HiFi.EnableRadio"); }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.DisableRadio))]
    internal static class HiFi_DisableRadio { private static void Postfix() => Log.Debug("HiFi.DisableRadio"); }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.TurnOff))]
    internal static class HiFi_TurnOff { private static void Postfix() => Log.Debug("HiFi.TurnOff"); }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.ChangeStation))]
    internal static class HiFi_ChangeStation
    {
        // Before the HiFi decides "wait for the radio player to finish buffering": free the radio player from
        // our never-started stream, or the game's next station never starts (HandBack, rows 40, 41).
        private static void Prefix(HiFi __instance)
        {
            try { HandBack.BeforeChangeStation(__instance); }
            catch (Exception e) { Log.Warn("Releasing the radio player before a station change failed: " + e.Message); }
        }

        private static void Postfix(HiFi __instance)
        {
            if (Log.Verbose) Log.Debug($"HiFi.ChangeStation{(__instance.isChangeStationQueued ? " (queued: the HiFi waits for the radio player to finish buffering)" : "")}");
        }
    }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.OpenRadioScreen))]
    internal static class HiFi_OpenRadioScreen { private static void Postfix() => Log.Debug("HiFi.OpenRadioScreen"); }

    [HarmonyPatch(typeof(HiFi), nameof(HiFi.PlayCurrentRadioStation))]
    internal static class HiFi_PlayCurrentRadioStation
    {
        private static void Prefix(HiFi __instance) => StationGuard.Observe("HiFi about to play its station", __instance, allowReplay: false);
        private static void Postfix(HiFi __instance)
        {
            bool ours = SpotifyStation.IsSelected();
            Log.Debug($"HiFi.PlayCurrentRadioStation (our station selected: {ours})");
#if SELFTESTS
            if (ours) return;
            try { SelfTest.OnGameStationPlay(__instance); }
            catch (Exception e) { Log.Warn("Sound check could not start: " + e.Message); }
#endif
        }
    }

    [HarmonyPatch(typeof(InternetRadioStationInstance), nameof(InternetRadioStationInstance.Play))]
    internal static class InternetRadioStationInstance_Play
    {
        private static void Prefix(InternetRadioStationInstance __instance) =>
            Log.Debug($"InternetRadioStationInstance.Play url={__instance.url}");
    }

    [HarmonyPatch(typeof(AudioManager), nameof(AudioManager.SetSelectedRadioStation))]
    internal static class AudioManager_SetSelectedRadioStation
    {
        private static void Postfix(BaseRadioStationInstance __0) => StationGuard.OnSetSelected(__0, SpotifyRadioMod.I?.HiFi);
    }

    [HarmonyPatch(typeof(SinglePressButton), nameof(SinglePressButton.OnInteract))]
    internal static class SinglePressButton_OnInteract
    {
        private static void Postfix(SinglePressButton __instance)
        {
            if (Log.Verbose) Log.Debug($"SinglePressButton pressed: '{HiFiDiagnostics.PathOf(__instance.transform)}'");
        }
    }
}
