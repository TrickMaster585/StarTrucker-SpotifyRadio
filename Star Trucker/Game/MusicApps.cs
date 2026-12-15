using System.Diagnostics;
using SpotifyRadio.Audio;
using Microsoft.Win32;

namespace SpotifyRadio.Game;

/// <summary>
/// Music apps the station can play (1.1.0). Each app is found by its program name (for the audio capture and the
/// Volume Mixer trick) and by the id it shows in Windows' media controls (for song names and play / pause / skip).
///
/// Any other app still works by typing its program name in CaptureApp: then the media id is matched on that name.
/// Browsers: every tab and every installed web app (e.g. the YouTube web app) plays through the browser's own audio
/// process, so picking a browser captures all of its tabs; song info follows the tab that is playing.
/// </summary>
internal static class MusicApps
{
    public sealed record App(string Name, string Process, string[] MediaIds, bool Browser = false, string? RegisteredExe = null);

    /// <summary>Known apps, in the order the in-game list shows them. Process = program name without .exe.</summary>
    public static readonly App[] Known =
    {
        new("Spotify", "Spotify", new[] { "Spotify" }),
        new("YouTube Music", "YouTube Music", new[] { "youtube-music", "YouTube Music" }),
        new("Apple Music", "AppleMusic", new[] { "AppleMusicWin", "AppleMusic" }),
        new("iTunes", "iTunes", new[] { "iTunes" }, RegisteredExe: "iTunes.exe"),
        new("Media Player", "Microsoft.Media.Player", new[] { "Microsoft.ZuneMusic", "Microsoft.Media.Player" }),
        new("foobar2000", "foobar2000", new[] { "foobar2000" }, RegisteredExe: "foobar2000.exe"),
        new("MusicBee", "MusicBee", new[] { "MusicBee" }, RegisteredExe: "MusicBee.exe"),
        new("AIMP", "AIMP", new[] { "AIMP" }, RegisteredExe: "AIMP.exe"),
        new("MediaMonkey", "MediaMonkey", new[] { "MediaMonkey" }),
        new("Winamp", "winamp", new[] { "Winamp" }),
        new("VLC", "vlc", new[] { "VLC" }, RegisteredExe: "vlc.exe"),
        new("TIDAL", "TIDAL", new[] { "TIDAL" }),
        new("Deezer", "Deezer", new[] { "Deezer" }),
        new("Amazon Music", "Amazon Music", new[] { "Amazon Music", "AmazonMusic" }),
        new("Qobuz", "Qobuz", new[] { "Qobuz" }),
        new("Plexamp", "Plexamp", new[] { "Plexamp" }),
        new("Chrome", "chrome", new[] { "Chrome" }, Browser: true, RegisteredExe: "chrome.exe"),
        new("Edge", "msedge", new[] { "MSEdge" }, Browser: true, RegisteredExe: "msedge.exe"),
        new("Firefox", "firefox", new[] { "308046B0AF4A39CB", "Firefox" }, Browser: true, RegisteredExe: "firefox.exe"),
        new("Brave", "brave", new[] { "Brave" }, Browser: true, RegisteredExe: "brave.exe"),
        new("Opera", "opera", new[] { "Opera" }, Browser: true, RegisteredExe: "opera.exe"),
        new("Vivaldi", "vivaldi", new[] { "Vivaldi" }, Browser: true, RegisteredExe: "vivaldi.exe"),
    };

    /// <summary>The known app with this program name, or null.</summary>
    public static App? ByProcess(string process) =>
        Known.FirstOrDefault(a => a.Process.Equals(process, StringComparison.OrdinalIgnoreCase));

    /// <summary>Name to show for a program name: the app's name, else its own readable name (see ReadableName), else the program name.</summary>
    public static string DisplayName(string process) => ByProcess(process)?.Name ?? ReadableName(process, false);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Readable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A readable name for an app that isn't in the table: the program's FileDescription (e.g. "Audacity"), else the
    /// program name. Asked once per program and remembered (a program that isn't running is asked again when
    /// <paramref name="retry"/> is set, i.e. by the in-game list scan).
    /// </summary>
    public static string ReadableName(string process, bool retry)
    {
        if (Readable.TryGetValue(process, out var cached) && !(retry && cached == process)) return cached;
        string name = process;
        try
        {
            foreach (var p in Process.GetProcessesByName(process))
            {
                try
                {
                    string? path = p.MainModule?.FileName;
                    string d = path == null ? "" : (FileVersionInfo.GetVersionInfo(path).FileDescription ?? "").Trim();
                    if (d.Length is > 1 and <= 40 && !d.Equals("Electron", StringComparison.OrdinalIgnoreCase)) { name = d; break; }
                }
                catch { /* protected process: keep the program name */ }
                finally { p.Dispose(); }
            }
        }
        catch { /* keep the program name */ }
        Readable[process] = name;
        return name;
    }

    /// <summary>What the Windows media session id must contain for this program.</summary>
    public static string[] MediaIdsFor(string process) => ByProcess(process)?.MediaIds ?? new[] { process };

    public static bool IsBrowser(string process) => ByProcess(process)?.Browser ?? false;

    /// <summary>The app a media session id belongs to (for the in-game list), or null.</summary>
    public static App? ByMediaId(string mediaId) =>
        Known.FirstOrDefault(a => a.MediaIds.Any(m => mediaId.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0));

    /// <summary>An app seen playing sound (a Windows audio session) or with a Windows media session, by program name.</summary>
    public sealed record SoundApp(string Process, bool HasMediaSession);

    // Programs never offered: the game, Windows' own sound plumbing. (Our own program is also skipped, by name.)
    private static readonly HashSet<string> NeverListed = new(StringComparer.OrdinalIgnoreCase)
    {
        "Star Trucker", "StarTrucker", "audiodg", "System", "Idle", "svchost", "csrss", "explorer", "SystemSounds", "Registry",
    };

    // Voice / chat apps: not music apps, so only offered when Windows shows a media session for them.
    private static readonly HashSet<string> ChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord", "DiscordPTB", "DiscordCanary", "Teams", "ms-teams", "msteams", "Zoom", "Skype", "SkypeApp", "Slack", "Webex",
        "CiscoCollabHost", "atmgr", "TeamSpeak", "TeamSpeak3", "ts3client_win64", "ts3client_win32", "Mumble", "Telegram", "WhatsApp",
        "Signal", "Viber", "lync", "GoogleMeet", "Element", "Guilded", "Ventrilo", "RingCentral", "GoToMeeting", "BlueJeans",
    };

    /// <summary>
    /// Whether an app found by the scan may be offered in the list. Nothing here is "controlled": listing only reads names.
    /// <paramref name="own"/> is the game's own program name (never offered).
    /// </summary>
    public static bool IsListable(string process, bool hasMediaSession, string? own = null)
    {
        if (string.IsNullOrWhiteSpace(process)) return false;
        if (NeverListed.Contains(process) || (own != null && process.Equals(own, StringComparison.OrdinalIgnoreCase))) return false;
        if (ChatApps.Contains(process) && !hasMediaSession) return false;
        return true;
    }

    /// <summary>
    /// The running program a Windows media session id belongs to, or null. Win32 apps use "Name.exe"; packaged apps use
    /// "Package_hash!App". Known apps are matched by ByMediaId instead.
    /// </summary>
    public static string? ProcessFromMediaId(string mediaId, ISet<string> running)
    {
        if (string.IsNullOrWhiteSpace(mediaId)) return null;
        var candidates = new List<string> { mediaId };
        int bang = mediaId.IndexOf('!');
        if (bang >= 0) candidates.Add(mediaId[(bang + 1)..]);
        foreach (var c0 in candidates.ToArray())
        {
            string c = Path.GetFileName(c0);
            if (c.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) c = c[..^4];
            candidates.Add(c);
            int us = c.IndexOf('_');
            if (us > 0) candidates.Add(c[..us]);
        }
        foreach (var c in candidates)
            if (c.Length > 0 && running.Contains(c)) return running.First(r => r.Equals(c, StringComparison.OrdinalIgnoreCase));
        return null;
    }

    /// <summary>
    /// Pure list building (offline-checked): the current app, Spotify, known apps that run / have a media session / are
    /// installed, then any other app playing sound or with a media session (chat apps only with a media session; never
    /// the game or Windows' own sounds). Known apps first in table order, other apps sorted by name; no duplicates.
    /// </summary>
    public static List<string> Merge(string current, ISet<string> running, IEnumerable<string> mediaSessionIds,
                                     IEnumerable<SoundApp> soundApps, Func<string, bool> isInstalled, string? own = null)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current, "Spotify" };
        foreach (var a in Known) if (running.Contains(a.Process)) found.Add(a.Process);
        foreach (var id in mediaSessionIds)
        {
            if (ByMediaId(id) is { } a) { found.Add(a.Process); continue; }
            if (ProcessFromMediaId(id, running) is { } p && IsListable(p, true, own)) found.Add(p);
        }
        foreach (var s in soundApps)
            if (IsListable(s.Process, s.HasMediaSession, own)) found.Add(s.Process);
        foreach (var a in Known)
            if (a.RegisteredExe != null && !found.Contains(a.Process) && isInstalled(a.RegisteredExe)) found.Add(a.Process);

        var list = Known.Where(a => found.Contains(a.Process)).Select(a => a.Process).ToList();
        var others = found.Where(f => !list.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        others.Sort(StringComparer.OrdinalIgnoreCase);
        list.AddRange(others);
        return list;
    }

    /// <summary>Names for the list: each app's display name; two apps with the same name get their program name added.</summary>
    public static string[] UniqueNames(IReadOnlyList<string> processes)
    {
        var names = processes.Select(DisplayName).ToArray();
        for (int i = 0; i < names.Length; i++)
            if (names.Count(n => n.Equals(names[i], StringComparison.OrdinalIgnoreCase)) > 1 && !names[i].Contains(processes[i], StringComparison.OrdinalIgnoreCase))
                names[i] = $"{names[i]} ({processes[i]})";
        return names;
    }

    /// <summary>
    /// Program names for the in-game list. Reads running programs, Windows audio sessions and the registry; takes some
    /// milliseconds, so call it on a background (MTA) thread when a menu opens, never every frame. Read only.
    /// </summary>
    public static List<string> Available(string current, IEnumerable<string> mediaSessionIds)
    {
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<int, string>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try { running.Add(p.ProcessName); names[p.Id] = p.ProcessName; } catch { } finally { p.Dispose(); }
            }
        }
        catch (Exception e) { Log.Debug("App list: process scan failed: " + e.Message); }

        var soundApps = new List<SoundApp>();
        try
        {
            foreach (var s in SpotifySessionMuter.ListSoundSessions())
            {
                if (s.SystemSounds || s.Pid == 0 || !names.TryGetValue(s.Pid, out var name)) continue;
                if (s.Active || s.Peak > 0.0005f) soundApps.Add(new SoundApp(name, false));
            }
        }
        catch (Exception e) { Log.Debug("App list: audio session scan failed: " + e.Message); }

        string own = "";
        try { using var me = Process.GetCurrentProcess(); own = me.ProcessName; } catch { }
        var ids = mediaSessionIds.ToArray();
        var list = Merge(current, running, ids, soundApps, IsRegistered, own);
        foreach (var p in list) if (ByProcess(p) == null) ReadableName(p, true); // names for apps we don't know, so the list and the station say the same
        return list;
    }

    private static bool IsRegistered(string exe)
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\";
        try
        {
            using var a = Registry.LocalMachine.OpenSubKey(key + exe);
            if (a != null) return true;
            using var b = Registry.CurrentUser.OpenSubKey(key + exe);
            return b != null;
        }
        catch { return false; }
    }
}
