using Il2Cpp;
using Il2CppInterop.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SpotifyRadio.Game;

/// <summary>
/// Detects the pause MENU specifically, so the radio still behaves like the game's own stations
/// everywhere else (e.g. it keeps playing while the map is open).
/// A menu pause starts when the game is paused with the PauseScreen showing, and ends when the
/// game is no longer paused (sub-menus opened from the pause menu, like Options, count as paused).
/// </summary>
internal static class PauseWatcher
{
    private static PauseController? _pc;
    private static float _nextFind, _nextScreenCheck;
    private static bool _warned;

    public static bool InMenuPause { get; private set; }

    /// <summary>Call every frame. Returns +1 when a menu pause starts, -1 when it ends, else 0.</summary>
    public static int Poll()
    {
        float now = Time.unscaledTime;
        if ((_pc == null || _pc.WasCollected) && now >= _nextFind)
        {
            _nextFind = now + 2f;
            _pc = null;
            try
            {
                var o = Object.FindObjectOfType(Il2CppType.Of<PauseController>());
                if (o != null) _pc = o.Cast<PauseController>();
            }
            catch (Exception e)
            {
                if (!_warned) { _warned = true; Log.Warn("Pause detection unavailable: " + e.Message); }
            }
        }

        bool paused;
        try { paused = _pc != null && !_pc.WasCollected && _pc.GameIsPaused(); }
        catch { paused = false; }

        if (InMenuPause)
        {
            if (paused) return 0;
            InMenuPause = false;
            return -1;
        }

        if (!paused || now < _nextScreenCheck) return 0;
        _nextScreenCheck = now + 0.2f;
        if (!PauseScreenShowing()) return 0;
        InMenuPause = true;
        return +1;
    }

    private static bool PauseScreenShowing()
    {
        try
        {
            var o = Object.FindObjectOfType(Il2CppType.Of<PauseScreen>()); // active objects only
            return o != null && o.Cast<PauseScreen>().isActiveAndEnabled;
        }
        catch { return false; }
    }
}
