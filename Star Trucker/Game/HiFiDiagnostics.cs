using Il2Cpp;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.Events;
using Object = UnityEngine.Object;

namespace SpotifyRadio.Game;

/// <summary>
/// Logs how the truck's buttons are wired to the HiFi (Unity persistent event listeners), so we can
/// see exactly which HiFi method each physical button calls in this build of the game.
/// </summary>
internal static class HiFiDiagnostics
{
    public static string PathOf(Transform? t)
    {
        if (t == null) return "?";
        var parts = new List<string>();
        for (var x = t; x != null && parts.Count < 6; x = x.parent) parts.Add(x.name);
        parts.Reverse();
        return string.Join("/", parts);
    }

    public static void DumpWiring(HiFi hifi)
    {
        Log.Info($"HiFi found at '{PathOf(hifi.transform)}' (mode {hifi.m_mode}). Button wiring:");
        int found = 0;

        foreach (var o in Object.FindObjectsOfType(Il2CppType.Of<ToggleButton>()))
        {
            var b = o.Cast<ToggleButton>();
            var hb = b.TryCast<HiFiToggleButton>();
            bool relevant = hb != null | TargetsHiFi(b.onActivateEvent) | TargetsHiFi(b.onDeactivateEvent);
            if (!relevant) continue;
            found++;
            Log.Info($"  {(hb != null ? "HiFiToggleButton" : "ToggleButton")} '{PathOf(b.transform)}' (activated={b.activated})");
            DumpEvent("primary, turning ON ", b.onActivateEvent);
            DumpEvent("primary, turning OFF", b.onDeactivateEvent);
            if (b.onToggleEvent != null) Log.Info($"      primary also raises GameEvent '{b.onToggleEvent.name}'");
            if (hb != null) DumpEvent("secondary          ", hb.onActivateSecondaryEvent);
        }

        foreach (var o in Object.FindObjectsOfType(Il2CppType.Of<SinglePressButton>()))
        {
            var b = o.Cast<SinglePressButton>();
            string path = PathOf(b.transform);
            if (!TargetsHiFi(b.onActivateEvent) && path.IndexOf("hifi", StringComparison.OrdinalIgnoreCase) < 0 &&
                path.IndexOf("radio", StringComparison.OrdinalIgnoreCase) < 0) continue;
            found++;
            Log.Info($"  SinglePressButton '{path}'");
            DumpEvent("press", b.onActivateEvent);
            if (b.onActivateGameEvent != null) Log.Info($"      press also raises GameEvent '{b.onActivateGameEvent.name}'");
        }

        if (found == 0) Log.Info("  (no buttons wired to the HiFi were found in the loaded scenes)");
    }

    private static bool TargetsHiFi(UnityEventBase? ev)
    {
        if (ev == null) return false;
        for (int i = 0; i < ev.GetPersistentEventCount(); i++)
        {
            var t = ev.GetPersistentTarget(i);
            if (t != null && t.TryCast<HiFi>() != null) return true;
        }
        return false;
    }

    private static void DumpEvent(string label, UnityEventBase? ev)
    {
        if (ev == null) return;
        int n = ev.GetPersistentEventCount();
        if (n == 0) { Log.Info($"      {label}: (no persistent listeners)"); return; }
        for (int i = 0; i < n; i++)
        {
            var target = ev.GetPersistentTarget(i);
            string type = target == null ? "null" : target.GetIl2CppType().Name;
            Log.Info($"      {label}: {type}.{ev.GetPersistentMethodName(i)}()  on '{target?.name}'");
        }
    }
}
