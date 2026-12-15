using Il2Cpp;
using Il2CppCrosstales.Radio.Model;
using UnityEngine;

namespace SpotifyRadio.Game;

/// <summary>
/// Hands the HiFi's radio player back so the game can start its own station again (rows 40, 41).
///
/// What the game does (HiFi.ChangeStation, from the game code): if the radio player's station has a URL
/// and RadioPlayer.isBuffering is true, the HiFi only sets isChangeStationQueued and waits for
/// RadioPlayer's BufferingEnd event (HiFi.OnRadioPlayerBufferingEnd runs ChangeStation again).
/// RadioPlayer.isBuffering just means "no stream audio has started yet": it is true from launch until
/// the first internet stream plays, and nothing resets it when a stream stops.
///
/// Our station's stream is never started (RadioPlayer.Play is blocked for its URL), so when no internet
/// station had played before ours, the radio player still held our URL with isBuffering true: leaving our
/// station only queued the change, nothing ever ended the "buffering", and every later station (internet
/// or built-in) stayed silent.
///
/// Fix: the moment the game changes away from our station, the radio player gets an empty, idle station
/// (what it holds at launch), so ChangeStation takes its normal path: stop, then PlayCurrentRadioStationCo.
/// </summary>
internal static class HandBack
{
    /// <summary>HiFi.ChangeStation prefix (the selection has already changed when the game calls it).</summary>
    public static void BeforeChangeStation(HiFi hifi)
    {
        if (SpotifyStation.IsSelected()) return; // switching to (or re-picking) our station: nothing to hand back
        Release(hifi, "the game is changing station");
    }

    /// <summary>If the radio player still holds our station's (never started) stream, give it an idle one.</summary>
    public static bool Release(HiFi hifi, string when)
    {
        var rp = hifi.m_radioPlayer;
        var st = rp?.Station;
        if (rp == null || st == null || !SpotifyStation.IsUrl(st.Url)) return false;

        string name;
        try { name = RadioStation.UNKNOWN_STATION; } catch { name = "Unknown radio station"; }
        rp.Station = new RadioStation { Name = name, Url = "" };
        Log.Debug($"HAND-BACK: radio player released from our station's stream ({when}), so the game starts its station the normal way.");
        return true;
    }

    /// <summary>
    /// Safety net after our station went off: if the HiFi is still waiting for our stream to "finish buffering"
    /// (e.g. the ChangeStation hook did not run), release the radio player and let the HiFi change station the game's way.
    /// Returns true if it had to restart the station (the hand-back itself failed: the test build's sound check says so).
    /// </summary>
    public static bool AfterStationOff(HiFi? hifi)
    {
        _rescueArmed = true; // the rescue below watches the HiFi until the game's station is heard, or our station comes on again
        _stuckFor = 0f;
        if (hifi == null || hifi.WasCollected || hifi.m_mode != HiFi.HiFiMode.Radio || !hifi.isChangeStationQueued) return false;
        if (SpotifyStation.IsSelected() || !Release(hifi, "after our station went off")) return false;
        Log.Warn($"The game's station '{SelectedName()}' didn't start after our station; starting it again.");
        hifi.ChangeStation();
        return true;
    }

    /// <summary>Our station is on again: nothing to rescue.</summary>
    public static void OnOurStationOn()
    {
        _rescueArmed = false;
        _stuckFor = 0f;
    }

    /// <summary>HiFi.OnRadioPlayerAudioStart for a game station: its stream plays, so the hand-back worked: no rescue needed.</summary>
    public static void OnGameAudioStarted()
    {
        if (!_rescueArmed) return;
        _rescueArmed = false;
        _stuckFor = 0f;
        Log.Debug("HAND-BACK: the game's station started its audio; the station rescue is off until our station plays again.");
    }

    // ---------- rescue: the HiFi stays queued on a change that nothing will ever finish (the row-41 signature) ----------
    // Armed when our station goes off; off again once the hand-back is proven (a game stream's audio starts, or the
    // built-in station's speakers play) or our station comes back. A real stream that is still loading (radio player in
    // playback and buffering) is left alone: its BufferingEnd finishes the change the game's way. Only while the HiFi is
    // queued AND nothing of the station is heard (radio player audio off, all four HiFi speakers stopped) does the time
    // count; after RescueAfterSeconds of gameplay the station is started again: change station, and play it directly if
    // the HiFi only queued it again (the radio-on path). Once per station-off; for every player (not a selftest).

    private const float RescueAfterSeconds = 5f;
    private const float LookEverySeconds = 0.25f;
    private static bool _rescueArmed;
    private static float _stuckFor, _sinceLook;

    /// <summary>Call every frame. A few field reads 4 times a second, only after our station went off.</summary>
    public static void Tick(HiFi? hifi)
    {
        if (!_rescueArmed) return;
        if (PauseWatcher.InMenuPause || Time.timeScale == 0f) return; // only gameplay time counts
        _sinceLook += Time.unscaledDeltaTime;
        if (_sinceLook < LookEverySeconds) return;
        float dt = Math.Min(_sinceLook, 1f);
        _sinceLook = 0f;

        if (hifi == null || hifi.WasCollected || hifi.m_mode != HiFi.HiFiMode.Radio || SpotifyStation.IsSelected())
        {
            _stuckFor = 0f;
            return;
        }
        if (BuiltInPlays(hifi) && !SelectedIsInternet())
        {
            // The game's built-in station (the one selected) plays on its own speakers: the hand-back worked. With an
            // internet station selected, the built-in stations' speakers playing prove nothing about that station's stream.
            _rescueArmed = false;
            _stuckFor = 0f;
            Log.Debug("HAND-BACK: the game's built-in station plays; the station rescue is off until our station plays again.");
            return;
        }
        if (!hifi.isChangeStationQueued || StreamLoading(hifi) || !Silent(hifi))
        {
            _stuckFor = 0f;
            return;
        }
        _stuckFor += dt;
        if (_stuckFor < RescueAfterSeconds) return;

        _rescueArmed = false;
#if SELFTESTS
        string why = $"radio player {(hifi.m_radioPlayer == null ? "missing" : $"playback {hifi.m_radioPlayer.isPlayback}, buffering {hifi.m_radioPlayer.isBuffering}")}";
#endif
        Log.Warn($"The game's station '{SelectedName()}' was still silent after our station (the HiFi waited {_stuckFor:F0} s on a station change); starting it again.");
        Release(hifi, "rescue");
        hifi.ChangeStation();
        bool direct = hifi.isChangeStationQueued;
        if (direct)
        {
            hifi.isChangeStationQueued = false;
            hifi.PlayCurrentRadioStation();
        }
#if SELFTESTS
        SelfTest.OnRescue(_stuckFor, $"the HiFi was still waiting on a station change ({why}); {(direct ? "played it directly" : "changed station")}");
#endif
        _stuckFor = 0f;
    }

    /// <summary>A real stream is loading (the radio player plays and waits for data): its BufferingEnd will finish the change.</summary>
    private static bool StreamLoading(HiFi hifi)
    {
        var rp = hifi.m_radioPlayer;
        return rp != null && rp.isPlayback && rp.isBuffering;
    }

    /// <summary>The built-in station's song / sting / advert speakers: one of them plays.</summary>
    private static bool BuiltInPlays(HiFi hifi) => Plays(hifi.m_musicAudioSource) || Plays(hifi.m_radioStingAudioSource) || Plays(hifi.m_radioAdvertAudioSource);

    /// <summary>Nothing of the station is heard: the radio player's audio is off and none of the HiFi's four speakers plays.</summary>
    private static bool Silent(HiFi hifi)
    {
        var rp = hifi.m_radioPlayer;
        return (rp == null || !rp.isAudioPlaying) && !BuiltInPlays(hifi) && !Plays(hifi.m_internetRadioPlayerAudioSource);
    }

    /// <summary>The selected station is an internet one (not the game's built-in station). Unknown: false (as before).</summary>
    private static bool SelectedIsInternet()
    {
        try { return AudioManager.GetSelectedRadioStation()?.TryCast<InternetRadioStationInstance>() != null; }
        catch { return false; }
    }

    private static bool Plays(AudioSource? src) => src != null && !src.WasCollected && src.isPlaying;

    private static string SelectedName()
    {
        try { return StationGuard.Shown(StationGuard.NameOf(AudioManager.GetSelectedRadioStation())); }
        catch { return "?"; }
    }
}
