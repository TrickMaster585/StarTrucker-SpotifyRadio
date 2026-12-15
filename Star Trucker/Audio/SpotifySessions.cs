using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SpotifyRadio.Audio;

public static class SpotifyProcess
{
    private static volatile string _name = "Spotify";

    /// <summary>Process name (no .exe) of the app to capture; set from the CaptureApp setting (can change while running).</summary>
    public static string ProcessName { get => _name; set => _name = value; }

    public static HashSet<int> GetAllPids() => GetAllPids(ProcessName);

    public static HashSet<int> GetAllPids(string name)
    {
        var set = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName(name))
        {
            set.Add(p.Id);
            p.Dispose();
        }
        return set;
    }

    /// <summary>
    /// The app's main process: one whose parent is not the same app (browsers and Spotify run many processes, all
    /// started by the main one, and the audio is played by one of its children). The oldest such process if there are
    /// several. Its process tree contains the audio renderer.
    /// </summary>
    public static int? GetMainPid()
    {
        string name = ProcessName;
        Dictionary<int, int>? parents = null;
        try { parents = ParentMap(); } catch { /* fall back to the oldest process */ }

        int? best = null, bestAny = null;
        DateTime bestStart = DateTime.MaxValue, bestAnyStart = DateTime.MaxValue;
        var pids = new HashSet<int>();
        var procs = Process.GetProcessesByName(name);
        foreach (var p in procs) pids.Add(p.Id);
        foreach (var p in procs)
        {
            try
            {
                DateTime start;
                try { start = p.StartTime; } catch { start = DateTime.MaxValue - TimeSpan.FromDays(1); }
                if (start < bestAnyStart || bestAny == null) { bestAnyStart = start; bestAny = p.Id; }
                bool isRoot = parents == null || !parents.TryGetValue(p.Id, out int parent) || !pids.Contains(parent);
                if (isRoot && (start < bestStart || best == null)) { bestStart = start; best = p.Id; }
            }
            finally { p.Dispose(); }
        }
        return best ?? bestAny;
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

    // ---- parent process ids (one Toolhelp snapshot of all processes) ----

    private static Dictionary<int, int> ParentMap()
    {
        var map = new Dictionary<int, int>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) throw new InvalidOperationException("snapshot failed");
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref e)) return map;
            do map[(int)e.th32ProcessID] = (int)e.th32ParentProcessID;
            while (Process32NextW(snap, ref e));
        }
        finally { CloseHandle(snap); }
        return map;
    }

    private const uint TH32CS_SNAPPROCESS = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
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
    private readonly Dictionary<string, string> _appOf = new(); // session id -> program name it was ducked for
    private readonly HashSet<string> _unconfirmed = new();      // tracked, but not seen in the last restore pass because its playback device could not be read
    private Guid _context = new("5C1B7E1A-3A0B-4B8A-9B4E-5F0D2F7A11C3");

    public int TrackedSessions => _original.Count;
    public IReadOnlyDictionary<string, OriginalState> Originals => _original;

    /// <summary>Sessions tracked for this program (ducked for it and not put back yet).</summary>
    public int TrackedFor(string app) => _appOf.Values.Count(a => SameApp(a, app));
    /// <summary>Sessions tracked for any other program (an app switched away from whose level is not back yet).</summary>
    public int TrackedOtherThan(string app) => _appOf.Values.Count(a => !SameApp(a, app));
    /// <summary>The levels from before ducking of this program's sessions.</summary>
    public IEnumerable<OriginalState> OriginalsOf(string app) => _original.Where(kv => SameApp(_appOf[kv.Key], app)).Select(kv => kv.Value);
    /// <summary>Programs with tracked sessions (other than <paramref name="except"/>).</summary>
    public List<string> TrackedApps(string? except = null) =>
        _appOf.Values.Where(a => except == null || !SameApp(a, except)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    /// <summary>Unconfirmed sessions among those being restored (every program, or all but <paramref name="except"/>).</summary>
    public int UnconfirmedCount(string? except = null) => _unconfirmed.Count(id => except == null || !SameApp(_appOf[id], except));
    /// <summary>Programs with unconfirmed sessions (other than <paramref name="except"/>).</summary>
    public List<string> UnconfirmedApps(string? except = null) =>
        _unconfirmed.Select(id => _appOf[id]).Where(a => except == null || !SameApp(a, except)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    /// <summary>
    /// The program is turned down again: its sessions are ours to keep ducked, so a "could not be read" mark from an
    /// earlier restore pass is stale (it would count toward the next round's give-up).
    /// </summary>
    public void ClearUnconfirmed(string app) => _unconfirmed.RemoveWhere(id => SameApp(_appOf[id], app));

    /// <summary>Per program: sessions put back in the last <see cref="RestoreAll"/> pass.</summary>
    public IReadOnlyDictionary<string, int> LastSet => _lastSet;
    /// <summary>Per program: sessions that closed in the last <see cref="RestoreAll"/> pass before their level was put back.</summary>
    public IReadOnlyDictionary<string, int> LastGone => _lastGone;
    public int LastSetFor(string? app) => app != null && _lastSet.TryGetValue(app, out int n) ? n : 0;
    public int LastGoneFor(string? app) => app != null && _lastGone.TryGetValue(app, out int n) ? n : 0;
    private readonly Dictionary<string, int> _lastSet = new(StringComparer.OrdinalIgnoreCase), _lastGone = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Id given to a session whose instance id Windows would not give: it can't be found again to be put back.</summary>
    public static bool IsSyntheticId(string id) => id.StartsWith(SyntheticPrefix, StringComparison.Ordinal);
    private const string SyntheticPrefix = "pid";

    private static bool SameApp(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Sets every session of <paramref name="app"/> (its pids) to <paramref name="level"/> (unmuted). Returns sessions seen.
    /// A session first seen here remembers its level from before; if it already reads as turned down (an earlier duck
    /// that was never put back), the level remembered is <see cref="RecoveryPlan.OriginalFor"/>'s: another of the app's
    /// sessions, <paramref name="fileLevel"/> (the recovery file's level when it names this app), else 100%, never -80 dB.
    /// A session whose instance id can't be read is left alone (it could not be found again to be put back); if it is
    /// heard, the capture's loud-packet guard ducks again once it can be read.
    /// </summary>
    public int DuckAll(ISet<int> spotifyPids, float level, string app, float? fileLevel = null)
    {
        int seen = 0;
        float? other = null;
        foreach (var o in OriginalsOf(app))
            if (!RecoveryPlan.ReadsDucked(o.Volume, level)) other = Math.Max(other ?? 0f, o.Volume);
        ForEachSession(spotifyPids, (id, vol) =>
        {
            if (IsSyntheticId(id)) return;
            seen++;
            Wasapi.Check(vol.GetMasterVolume(out float v), "GetMasterVolume");
            Wasapi.Check(vol.GetMute(out int m), "GetMute");
            if (!_original.ContainsKey(id))
            {
                float was = RecoveryPlan.OriginalFor(v, level, other, fileLevel);
                _original[id] = new OriginalState(was, m != 0);
                _appOf[id] = app;
                if (!RecoveryPlan.ReadsDucked(was, level)) other ??= was;
            }
            if (m != 0) Wasapi.Check(vol.SetMute(0, ref _context), "SetMute");
            if (Math.Abs(v - level) > level * 0.01f) Wasapi.Check(vol.SetMasterVolume(level, ref _context), "SetMasterVolume");
        });
        return seen;
    }

    /// <summary>
    /// Restores the volume/mute each session had before DuckAll touched it. Sessions are found by their own id among
    /// ALL sessions (so a level is put back even after the app setting changed); only sessions we turned down are touched.
    /// <paramref name="keepApp"/>: leave that program's sessions ducked (the station still plays it) and put back only the others.
    /// A session whose restore failed stays tracked for the next try. A session that is not found is dropped (it closed)
    /// only if its playback device was read in full, and counted in <see cref="LastGone"/>: its level was never put back,
    /// so Windows keeps it for the app's next sessions (the caller keeps the recovery file); otherwise it stays tracked as
    /// unconfirmed (<see cref="UnconfirmedCount"/>). Throws (and keeps every original) if the playback devices can't be listed at all.
    /// Returns true when nothing is tracked any more.
    /// </summary>
    public bool RestoreAll(string? keepApp = null)
    {
        _lastSet.Clear();
        _lastGone.Clear();
        var todo = _original.Keys.Where(id => keepApp == null || !SameApp(_appOf[id], keepApp)).ToList();
        if (todo.Count == 0) return _original.Count == 0;
        var want = new HashSet<string>(todo);
        var results = new Dictionary<string, bool>();
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool allRead = ForEachSessionControl(null, (id, ctl) =>
        {
            if (!want.Contains(id)) return;
            var o = _original[id];
            var vol = (ISimpleAudioVolume)ctl;
            bool ok;
            try { ok = (vol.SetMasterVolume(o.Volume, ref _context) >= 0) & (vol.SetMute(o.Muted ? 1 : 0, ref _context) >= 0); }
            catch { ok = false; }
            results[id] = ok && (!results.TryGetValue(id, out bool before) || before);
        }, read);
        var gone = new HashSet<string>();
        var left = StillToRestore(todo, results, allRead, read, gone);
        foreach (var id in todo)
        {
            _unconfirmed.Remove(id);
            if (!left.Contains(id))
            {
                var counts = gone.Contains(id) ? _lastGone : _lastSet;
                counts[_appOf[id]] = counts.TryGetValue(_appOf[id], out int n) ? n + 1 : 1;
                Forget(id);
            }
            else if (!results.ContainsKey(id)) _unconfirmed.Add(id);
        }
        return _original.Count == 0;
    }

    /// <summary>
    /// Stops tracking <paramref name="app"/>'s unconfirmed sessions (their device stayed unreadable too long, or the app
    /// closed). The caller keeps the recovery file. Returns how many were dropped.
    /// </summary>
    public int ForgetUnconfirmed(string app)
    {
        var ids = _unconfirmed.Where(id => SameApp(_appOf[id], app)).ToList();
        foreach (var id in ids) Forget(id);
        return ids.Count;
    }

    private void Forget(string id)
    {
        _original.Remove(id);
        _appOf.Remove(id);
        _unconfirmed.Remove(id);
    }

    /// <summary>
    /// Which ducked sessions still need their level put back after a restore pass (pure, offline-checked):
    /// <paramref name="results"/> holds every tracked session that was found, true when both restore calls succeeded.
    /// Found and failed = still to do; found and restored = done. Not found = no longer tracked (the session closed) only
    /// when its playback device was read in full: the device named in the session id is in <paramref name="endpointsRead"/>,
    /// or, for an id that names no device, <paramref name="allEndpointsRead"/>; such a session goes into
    /// <paramref name="gone"/>: it was never put back, which is not "restored". A device that failed to list its sessions,
    /// was unplugged or is no longer active keeps the session to be tried again.
    /// </summary>
    public static HashSet<string> StillToRestore(IEnumerable<string> tracked, IReadOnlyDictionary<string, bool> results,
                                                 bool allEndpointsRead = true, ICollection<string>? endpointsRead = null,
                                                 ICollection<string>? gone = null)
    {
        var left = new HashSet<string>();
        foreach (var id in tracked)
        {
            if (results.TryGetValue(id, out bool ok)) { if (!ok) left.Add(id); continue; }
            string? endpoint = EndpointOf(id);
            bool deviceRead = endpoint != null && endpointsRead != null ? endpointsRead.Contains(endpoint) : allEndpointsRead;
            if (!deviceRead) left.Add(id);
            else gone?.Add(id);
        }
        return left;
    }

    /// <summary>
    /// The playback device a session id belongs to: Windows' session instance ids start with the device id
    /// ("{0.0.0.00000000}.{guid}|\Device\...\app.exe%b{...}|1%b1234"). Null when the id doesn't look like that.
    /// </summary>
    public static string? EndpointOf(string sessionId)
    {
        int bar = sessionId.IndexOf('|');
        return bar > 0 && sessionId.StartsWith("{0.0.", StringComparison.Ordinal) ? sessionId[..bar] : null;
    }

    /// <summary>
    /// Crash recovery: every session of these pids that still reads as turned down (<see cref="RecoveryPlan.ReadsDucked"/>)
    /// is set to <paramref name="volume"/>, unmuted, and no longer tracked; one that reads at another level is left as it
    /// is (already back, or the player moved it). Returns the sessions set, those already back, those that could not be
    /// read or set, and whether every playback device listed all its sessions.
    /// </summary>
    public (int Set, int AlreadyBack, int Failed, bool AllRead) ForceRestore(ISet<int> spotifyPids, float volume, float duckLevel)
    {
        int set = 0, already = 0, failed = 0;
        bool allRead = ForEachSessionControl(spotifyPids, (id, ctl) =>
        {
            var vol = (ISimpleAudioVolume)ctl;
            if (vol.GetMasterVolume(out float v) < 0) { failed++; return; }
            if (!RecoveryPlan.ReadsDucked(v, duckLevel)) { already++; return; }
            if ((vol.SetMasterVolume(volume, ref _context) >= 0) & (vol.SetMute(0, ref _context) >= 0)) { set++; Forget(id); }
            else failed++;
        });
        return (set, already, failed, allRead);
    }

    private static void ForEachSession(ISet<int>? pids, Action<string, ISimpleAudioVolume> action) =>
        ForEachSessionControl(pids, (id, ctl) => action(id, (ISimpleAudioVolume)ctl));

    /// <summary>One Windows audio session, for the in-game app list (names only: nothing is changed).</summary>
    public readonly record struct SoundSession(int Pid, bool SystemSounds, bool Active, float Peak);

    /// <summary>
    /// Every audio session on every active playback device: which program (pid), whether Windows calls it active,
    /// and its meter peak. Read only. Must be called from an MTA thread.
    /// </summary>
    public static List<SoundSession> ListSoundSessions()
    {
        var list = new List<SoundSession>();
        ForEachSessionControl(null, (_, ctl) =>
        {
            if (ctl.GetProcessId(out uint pid) < 0) return;
            bool system = ctl.IsSystemSoundsSession() == 0; // S_OK = this is the system sounds session
            bool active = ctl.GetState(out int state) >= 0 && state == 1; // AudioSessionStateActive
            float peak = ctl is IAudioMeterInformation m && m.GetPeakValue(out float p) >= 0 ? p : 0;
            list.Add(new SoundSession((int)pid, system, active, peak));
        });
        return list;
    }

    /// <summary>
    /// Runs <paramref name="action"/> for every session (of <paramref name="pids"/>, or all) on every active playback device.
    /// Returns true when every device listed all its sessions; <paramref name="endpointsRead"/> receives the ids of the
    /// devices that did.
    /// </summary>
    private static bool ForEachSessionControl(ISet<int>? pids, Action<string, IAudioSessionControl2> action, ISet<string>? endpointsRead = null)
    {
        return ForEachEndpoint(dev =>
        {
            if (dev.GetId(out string devId) < 0) devId = "";
            var iid = Wasapi.IID_IAudioSessionManager2;
            if (dev.Activate(ref iid, Wasapi.CLSCTX_ALL, IntPtr.Zero, out object o) < 0) return false;
            var mgr = (IAudioSessionManager2)o;
            IAudioSessionEnumerator? en = null;
            try
            {
                if (mgr.GetSessionEnumerator(out en) < 0 || en.GetCount(out int count) < 0) return false;
                bool complete = devId.Length > 0;
                for (int i = 0; i < count; i++)
                {
                    if (en.GetSession(i, out var ctl) < 0) { complete = false; continue; }
                    try
                    {
                        if (ctl.GetProcessId(out uint pid) < 0) { complete = false; continue; }
                        if (pids != null && !pids.Contains((int)pid)) continue;
                        if (ctl.GetSessionInstanceIdentifier(out string id) < 0) { complete = false; id = $"{SyntheticPrefix}{pid}#{i}"; }
                        action(id, ctl);
                    }
                    finally { Wasapi.Release(ctl); }
                }
                if (complete) endpointsRead?.Add(devId);
                return complete;
            }
            finally
            {
                Wasapi.Release(en);
                Wasapi.Release(mgr);
            }
        });
    }

    /// <summary>Runs <paramref name="action"/> for every active playback device. Returns false if any device could not be read in full.</summary>
    private static bool ForEachEndpoint(Func<IMMDevice, bool> action)
    {
        bool all = true;
        var enumerator = Wasapi.CreateDeviceEnumerator();
        try
        {
            Wasapi.Check(enumerator.EnumAudioEndpoints(Wasapi.eRender, Wasapi.DEVICE_STATE_ACTIVE, out var col), "EnumAudioEndpoints");
            try
            {
                if (col.GetCount(out uint n) < 0) return false;
                for (uint i = 0; i < n; i++)
                {
                    if (col.Item(i, out var dev) < 0) { all = false; continue; }
                    try { if (!action(dev)) all = false; }
                    catch (COMException) { all = false; /* endpoint went away mid-enumeration */ }
                    finally { Wasapi.Release(dev); }
                }
            }
            finally { Wasapi.Release(col); }
        }
        finally { Wasapi.Release(enumerator); }
        return all;
    }

#if SELFTESTS
    /// <summary>
    /// Read-only: each audio session's Volume Mixer level and mute as Windows reports them now, keyed like
    /// <see cref="Originals"/> (focus selftests judge Windows' state, not ours). Must be called from an MTA thread.
    /// </summary>
    public static Dictionary<string, OriginalState> ReadLevels(ISet<int> pids)
    {
        var levels = new Dictionary<string, OriginalState>();
        ForEachSession(pids, (id, vol) =>
        {
            if (vol.GetMasterVolume(out float v) < 0 || vol.GetMute(out int m) < 0) return;
            levels[id] = new OriginalState(v, m != 0);
        });
        return levels;
    }
#endif
}
