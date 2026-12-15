using Il2Cpp;
using UnityEngine;

namespace SpotifyRadio.Game;

/// <summary>
/// Keeps the HiFi's station selection honest.
/// Round 3 showed the game re-selecting Spotify by itself: whenever it rebuilds its station list
/// (opening the station list, radio off/on) it fell back to Spotify without anyone picking it.
/// Rules enforced here:
///  - Spotify only counts as chosen when you pick it in the station list (or the game restores it
///    from your save at load, i.e. you chose it last session).
///  - Any other switch to Spotify is reverted to the station you had before.
///  - Every station change is logged (from -> to, and how).
/// </summary>
internal static class StationGuard
{
    private sealed record StationRef(IntPtr Ptr, string? Url, string Name);

    private static IntPtr _lastPtr;
    private static string _lastName = "(none)";
    private static StationRef? _lastNormal;
    private static bool _seenFirst;
    private static int _listPickFrame = -100;
    private static float _listPickTime = -100f;
    private static bool _reverting;
    private static StationRef? _preRefresh;

    /// <summary>True only after you picked Spotify yourself (and until you pick something else).</summary>
    public static bool SpotifyChosen { get; private set; }

    /// <summary>Internal name of our station (compared in code); logs show it with Shown().</summary>
    private const string OurKey = "SPOTIFY";

    /// <summary>The name to put in a log line: our station shows under its station name (e.g. "Brave"), not the internal key.</summary>
    public static string Shown(string? name) => name == OurKey ? Config.EffectiveStationName : name ?? "?";

    public static string NameOf(BaseRadioStationInstance? s)
    {
        if (s == null) return "(none)";
        if (SpotifyStation.Is(s)) return OurKey;
        try { return s.metaData?.name ?? "?"; } catch { return "?"; }
    }

    private static string? UrlOf(BaseRadioStationInstance? s)
    {
        try { return s?.TryCast<InternetRadioStationInstance>()?.url; } catch { return null; }
    }

    /// <summary>RadioScreen.OnRadioStationSelected prefix: the next selection is the player's own pick.</summary>
    public static void MarkListPick()
    {
        _listPickFrame = Time.frameCount;
        _listPickTime = Time.unscaledTime;
    }

    private static bool IsListPick => Time.frameCount - _listPickFrame <= 1 || Time.unscaledTime - _listPickTime < 0.5f;

    /// <summary>AudioManager.SetSelectedRadioStation postfix.</summary>
    public static void OnSetSelected(BaseRadioStationInstance? s, HiFi? hifi)
    {
        if (_reverting) return;
        bool pick = IsListPick;
        if (SpotifyStation.Is(s))
        {
            if (pick) SpotifyChosen = true;
        }
        else if (s != null)
        {
            SpotifyChosen = false;
        }
        Observe(pick ? "you picked it in the station list" : "game called SetSelectedRadioStation", hifi);
    }

    /// <summary>
    /// Checks the current selection; logs changes and reverts unrequested switches to Spotify.
    /// Called after the game rebuilds its station list, before the HiFi plays a station, and every frame.
    /// </summary>
    public static void Observe(string how, HiFi? hifi, bool allowReplay = true)
    {
        if (_reverting) return;
        BaseRadioStationInstance? cur;
        try { cur = AudioManager.GetSelectedRadioStation(); }
        catch { return; }

        IntPtr p = cur?.Pointer ?? IntPtr.Zero;
        if (p == _lastPtr) return;

        string to = NameOf(cur);
        bool spotify = SpotifyStation.Is(cur);

        // Picked in the list this very frame: that's yours, even if the game reacts before SetSelectedRadioStation returns.
        if (spotify && !SpotifyChosen && IsListPick) SpotifyChosen = true;

        if (spotify && !SpotifyChosen)
        {
            if (!_seenFirst)
            {
                // First selection we ever see this session: the game restored your last choice from the save.
                SpotifyChosen = true;
                how += ", restored from your save";
            }
            else if (Revert(how, hifi, allowReplay))
            {
                return;
            }
        }

        if (cur != null) _seenFirst = true;
        if (to != _lastName) Log.Debug($"Station change: '{Shown(_lastName)}' -> '{Shown(to)}' ({how})");
        _lastPtr = p;
        _lastName = to;
        if (cur != null && !spotify) _lastNormal = new StationRef(p, UrlOf(cur), to);
    }

    /// <summary>AudioManager.RefreshRadioStations prefix: remember what was selected before the game rebuilds the list.</summary>
    public static void BeforeRefresh()
    {
        if (_reverting) return;
        try
        {
            var cur = AudioManager.GetSelectedRadioStation();
            _preRefresh = cur == null ? null : new StationRef(cur.Pointer, UrlOf(cur), NameOf(cur));
        }
        catch { _preRefresh = null; }
    }

    /// <summary>
    /// AudioManager.RefreshRadioStations postfix. Rebuilding the list (station list opened, radio off/on)
    /// must not change your station: if the game picked a different one, put yours back.
    /// </summary>
    public static void AfterRefresh(HiFi? hifi)
    {
        var pre = _preRefresh;
        _preRefresh = null;
        if (_reverting || pre == null) { Observe("game rebuilt its station list", hifi, allowReplay: false); return; }

        BaseRadioStationInstance? cur;
        try { cur = AudioManager.GetSelectedRadioStation(); } catch { return; }
        bool same = cur != null && (cur.Pointer == pre.Ptr ||
                    (pre.Url != null && string.Equals(UrlOf(cur), pre.Url, StringComparison.OrdinalIgnoreCase)) ||
                    (pre.Url == null && NameOf(cur) == pre.Name));
        if (!same)
        {
            var target = pre.Name == OurKey ? (SpotifyChosen ? SpotifyStation.Instance : null) : Find(pre, exactOnly: true);
            if (target != null)
            {
                Log.Debug($"The game changed the station while rebuilding its list ('{Shown(pre.Name)}' -> '{Shown(NameOf(cur))}'); keeping '{Shown(NameOf(target))}'.");
                _reverting = true;
                try { SetSelectedQuietly(target); }
                finally { _reverting = false; }
            }
        }
        // Not replaying here: the HiFi plays the (now correct) station itself right after a rebuild if it needs to.
        Observe("game rebuilt its station list", hifi, allowReplay: false);
    }

    private static bool Revert(string how, HiFi? hifi, bool allowReplay)
    {
        var target = Find(_lastNormal);
        if (target == null)
        {
            Log.Warn($"Station change: '{Shown(_lastName)}' -> our station '{Config.EffectiveStationName}' ({how}) was not picked by you, but there is no other station to go back to; leaving it.");
            SpotifyChosen = true;
            return false;
        }

        Log.Debug($"Station change: '{Shown(_lastName)}' -> our station '{Config.EffectiveStationName}' ({how}) was NOT picked by you; reverting to '{Shown(NameOf(target))}'.");
        _reverting = true;
        try
        {
            SetSelectedQuietly(target);
            var am = AudioManager.s_instance;
            if (am != null)
            {
                if (SpotifyStation.Is(am.lastSuccessfulRadioStation)) am.lastSuccessfulRadioStation = target;
                if (SpotifyStation.Is(am.previousRadioStation)) am.previousRadioStation = target;
            }
        }
        finally { _reverting = false; }

        _lastPtr = target.Pointer;
        _lastName = NameOf(target);
        _lastNormal = new StationRef(target.Pointer, UrlOf(target), _lastName);

        // Only if the HiFi already tried to play Spotify (blocked, so silent) does the right station need playing again.
        // Otherwise the game's current stream is untouched (station-list case) or the HiFi is about to play it (radio-on case).
        try
        {
            if (allowReplay && hifi != null && !hifi.WasCollected && hifi.m_mode == HiFi.HiFiMode.Radio)
            {
                var rp = hifi.m_radioPlayer;
                string? playing = rp?.Station?.Url;
                if (rp != null && SpotifyStation.IsUrl(playing))
                {
                    Log.Debug($"Replaying '{Shown(_lastName)}' on the HiFi (the radio player was on '{playing ?? "nothing"}').");
                    hifi.PlayCurrentRadioStation();
                }
            }
        }
        catch (Exception e) { Log.Warn("Replaying the reverted station failed: " + e.Message); }
        return true;
    }

    /// <summary>Changes the selection without firing the game's 'station changed' event (no change-station sound / replay).</summary>
    private static void SetSelectedQuietly(BaseRadioStationInstance target)
    {
        var am = AudioManager.s_instance;
        if (am != null) am.selectedRadioStation = target;
        else AudioManager.SetSelectedRadioStation(target);
    }

    private static BaseRadioStationInstance? Find(StationRef? r, bool exactOnly = false)
    {
        Il2CppSystem.Collections.Generic.List<BaseRadioStationInstance>? all;
        try { all = AudioManager.GetAllRadioStations(); } catch { return null; }
        if (all == null) return null;

        BaseRadioStationInstance? byUrl = null, byName = null, firstNormal = null;
        for (int i = 0; i < all.Count; i++)
        {
            var s = all[i];
            if (s == null || SpotifyStation.Is(s)) continue;
            firstNormal ??= s;
            if (r == null) continue;
            if (s.Pointer == r.Ptr) return s;
            if (byUrl == null && r.Url != null && string.Equals(UrlOf(s), r.Url, StringComparison.OrdinalIgnoreCase)) byUrl = s;
            if (byName == null && NameOf(s) == r.Name) byName = s;
        }
        return exactOnly ? byUrl ?? (r?.Url == null ? byName : null) : byUrl ?? byName ?? firstNormal;
    }
}
