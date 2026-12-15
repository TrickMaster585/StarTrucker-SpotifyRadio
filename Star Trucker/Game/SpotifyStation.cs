using Il2Cpp;

namespace SpotifyRadio.Game;

/// <summary>
/// The "Spotify" entry in the game's station list. It is a normal InternetRadioStationInstance so the
/// HiFi and radio screen treat it like any custom station; its URL is a sentinel that the mod
/// intercepts before the game's Crosstales stream player ever sees it.
/// </summary>
internal static class SpotifyStation
{
    /// <summary>Port 1 on localhost: if anything ever leaks through, it fails instantly and offline.</summary>
    public const string Url = "http://127.0.0.1:1/spotify-radio-mod/live.mp3";

    private static InternetRadioStationInstance? _station;

    public static InternetRadioStationInstance Instance
    {
        get
        {
            if (_station == null || _station.WasCollected)
            {
                var s = new InternetRadioStationInstance();
                s.url = Url;
                var meta = new BaseRadioStationMetaData
                {
                    name = Config.EffectiveStationName,
                    hifiDisplayName = Config.LcdLabel,
                    genre = Config.EffectiveGenre,
                    bitrate = 320,
                };
                s._metaData_k__BackingField = meta;
                _station = s;
            }
            return _station;
        }
    }

    /// <summary>Puts the current name / genre on the station (after the music app changed in game).</summary>
    public static void RefreshNames()
    {
        if (_station == null || _station.WasCollected) return;
        var meta = _station._metaData_k__BackingField;
        if (meta == null) return;
        meta.name = Config.EffectiveStationName;
        meta.hifiDisplayName = Config.LcdLabel;
        meta.genre = Config.EffectiveGenre;
    }

    public static bool Is(BaseRadioStationInstance? s) =>
        s != null && _station != null && !_station.WasCollected && s.Pointer == _station.Pointer;

    public static bool IsUrl(string? url) => string.Equals(url, Url, StringComparison.OrdinalIgnoreCase);

    public static bool IsSelected()
    {
        try { return Is(AudioManager.GetSelectedRadioStation()); }
        catch { return false; }
    }

    /// <summary>Adds the station to AudioManager's custom station list if missing. Returns true if it was added.</summary>
    public static bool EnsureRegistered()
    {
        var am = AudioManager.s_instance;
        if (am == null) return false;
        var list = am.customRadioStations;
        if (list == null) return false;
        if (Contains(list)) return false;
        list.Add(Instance);
        Log.InfoOnce("station-added", $"Added '{Config.EffectiveStationName}' station to the HiFi station list.");
        return true;
    }

    public static bool Contains<T>(Il2CppSystem.Collections.Generic.List<T>? list) where T : Il2CppSystem.Object
    {
        if (list == null || _station == null) return false;
        IntPtr p = _station.Pointer;
        for (int i = 0; i < list.Count; i++)
        {
            var item = list[i];
            if (item != null && item.Pointer == p) return true;
        }
        return false;
    }
}
