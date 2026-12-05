using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SpotifyRadio.Audio;

public static class SpotifyProcess
{
    /// <summary>Process name (no .exe) of the app to capture; set from the CaptureApp setting.</summary>
    public static string ProcessName { get; set; } = "Spotify";

    public static HashSet<int> GetAllPids()
    {
        var set = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            set.Add(p.Id);
            p.Dispose();
        }
        return set;
    }

    /// <summary>The main Spotify.exe (the oldest one); its process tree contains the audio renderer.</summary>
    public static int? GetMainPid()
    {
        int? best = null;
        DateTime bestStart = DateTime.MaxValue;
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            try
            {
                var start = p.StartTime;
                if (start < bestStart) { bestStart = start; best = p.Id; }
            }
            catch { best ??= p.Id; }
            finally { p.Dispose(); }
        }
        return best;
    }

    public static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }
}

/// <summary>
/// Turns Spotify's audio sessions down (Volume Mixer level) on every active render endpoint and
/// restores each session's original volume/mute later.
///
/// Why "duck" instead of mute: per-process loopback captures the stream AFTER the session's
/// volume/mute is applied, so a muted session captures digital silence. The engine mixes in
/// 32-bit float, so a session at e.g. 0.0001 (-80 dB) is inaudible on the speakers but the
/// captured float signal can be multiplied back up by 1/level with no quality loss.
/// Must be called from an MTA thread.
/// </summary>
public sealed class SpotifySessionMuter
{
    public readonly record struct OriginalState(float Volume, bool Muted);

    private readonly Dictionary<string, OriginalState> _original = new();
    private Guid _context = new("5C1B7E1A-3A0B-4B8A-9B4E-5F0D2F7A11C3");

    public int TrackedSessions => _original.Count;
    public IReadOnlyDictionary<string, OriginalState> Originals => _original;

    /// <summary>Sets every Spotify session to <paramref name="level"/> (unmuted). Returns Spotify sessions seen.</summary>
    public int DuckAll(ISet<int> spotifyPids, float level)
    {
        int seen = 0;
        ForEachSession(spotifyPids, (id, vol) =>
        {
            seen++;
            Wasapi.Check(vol.GetMasterVolume(out float v), "GetMasterVolume");
            Wasapi.Check(vol.GetMute(out int m), "GetMute");
            if (!_original.ContainsKey(id)) _original[id] = new OriginalState(v, m != 0);
            if (m != 0) Wasapi.Check(vol.SetMute(0, ref _context), "SetMute");
            if (Math.Abs(v - level) > level * 0.01f) Wasapi.Check(vol.SetMasterVolume(level, ref _context), "SetMasterVolume");
        });
        return seen;
    }

    /// <summary>Restores the volume/mute each session had before DuckAll touched it.</summary>
    public void RestoreAll(ISet<int> spotifyPids)
    {
        if (_original.Count == 0) return;
        ForEachSession(spotifyPids, (id, vol) =>
        {
            if (_original.TryGetValue(id, out var o))
            {
                vol.SetMasterVolume(o.Volume, ref _context);
                vol.SetMute(o.Muted ? 1 : 0, ref _context);
            }
        });
        _original.Clear();
    }

    /// <summary>Sets all Spotify sessions to the given volume, unmuted (crash recovery).</summary>
    public void ForceRestore(ISet<int> spotifyPids, float volume)
    {
        ForEachSession(spotifyPids, (_, vol) =>
        {
            vol.SetMasterVolume(volume, ref _context);
            vol.SetMute(0, ref _context);
        });
        _original.Clear();
    }

    /// <summary>Peak of Spotify's session meters (0..1). This meter is measured BEFORE session volume.</summary>
    public static float GetSessionPeak(ISet<int> spotifyPids)
    {
        float peak = 0;
        ForEachSessionControl(spotifyPids, (_, ctl) =>
        {
            if (ctl is IAudioMeterInformation meter && meter.GetPeakValue(out float p) >= 0) peak = Math.Max(peak, p);
        });
        return peak;
    }

    /// <summary>Max peak level of everything going to the speakers across all active render endpoints (0..1).</summary>
    public static float GetEndpointPeak()
    {
        float peak = 0;
        ForEachEndpoint(dev =>
        {
            var iid = Wasapi.IID_IAudioMeterInformation;
            if (dev.Activate(ref iid, Wasapi.CLSCTX_ALL, IntPtr.Zero, out object o) >= 0)
            {
                if (((IAudioMeterInformation)o).GetPeakValue(out float p) >= 0) peak = Math.Max(peak, p);
                Wasapi.Release(o);
            }
        });
        return peak;
    }

    private static void ForEachSession(ISet<int> pids, Action<string, ISimpleAudioVolume> action) =>
        ForEachSessionControl(pids, (id, ctl) => action(id, (ISimpleAudioVolume)ctl));

    /// <summary>All sessions on all endpoints with their (pre-volume) meter peak and volume. Diagnostics only.</summary>
    public static List<(int Pid, float Peak, float Volume, bool Muted)> GetAllSessions()
    {
        var list = new List<(int, float, float, bool)>();
        ForEachSessionControl(null, (_, ctl) =>
        {
            ctl.GetProcessId(out uint pid);
            float peak = ctl is IAudioMeterInformation m && m.GetPeakValue(out float p) >= 0 ? p : 0;
            var v = (ISimpleAudioVolume)ctl;
            v.GetMasterVolume(out float vol); v.GetMute(out int mu);
            list.Add(((int)pid, peak, vol, mu != 0));
        });
        return list;
    }

    private static void ForEachSessionControl(ISet<int>? pids, Action<string, IAudioSessionControl2> action)
    {
        ForEachEndpoint(dev =>
        {
            var iid = Wasapi.IID_IAudioSessionManager2;
            if (dev.Activate(ref iid, Wasapi.CLSCTX_ALL, IntPtr.Zero, out object o) < 0) return;
            var mgr = (IAudioSessionManager2)o;
            IAudioSessionEnumerator? en = null;
            try
            {
                if (mgr.GetSessionEnumerator(out en) < 0) return;
                en.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (en.GetSession(i, out var ctl) < 0) continue;
                    try
                    {
                        if (ctl.GetProcessId(out uint pid) < 0 || (pids != null && !pids.Contains((int)pid))) continue;
                        if (ctl.GetSessionInstanceIdentifier(out string id) < 0) id = $"pid{pid}#{i}";
                        action(id, ctl);
                    }
                    finally { Wasapi.Release(ctl); }
                }
            }
            finally
            {
                Wasapi.Release(en);
                Wasapi.Release(mgr);
            }
        });
    }

    private static void ForEachEndpoint(Action<IMMDevice> action)
    {
        var enumerator = Wasapi.CreateDeviceEnumerator();
        try
        {
            Wasapi.Check(enumerator.EnumAudioEndpoints(Wasapi.eRender, Wasapi.DEVICE_STATE_ACTIVE, out var col), "EnumAudioEndpoints");
            try
            {
                col.GetCount(out uint n);
                for (uint i = 0; i < n; i++)
                {
                    if (col.Item(i, out var dev) < 0) continue;
                    try { action(dev); }
                    catch (COMException) { /* endpoint went away mid-enumeration */ }
                    finally { Wasapi.Release(dev); }
                }
            }
            finally { Wasapi.Release(col); }
        }
        finally { Wasapi.Release(enumerator); }
    }
}
