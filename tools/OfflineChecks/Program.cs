using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using MelonLoader;
using SpotifyRadio.Audio;
using SpotifyRadio.Game;
using SpotifyRadio.Media;

// Offline checks (scripts\install step 2). Read-only: no Volume Mixer change, no play / pause / skip.
// Checks that need an app running (Spotify, Brave) SKIP when it isn't; everything else must PASS.
int fails = 0, skips = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) fails++; }
void Skip(string what) { Console.WriteLine("SKIP  " + what); skips++; }
bool Running(string name) { var ps = Process.GetProcessesByName(name); foreach (var p in ps) p.Dispose(); return ps.Length > 0; }

// ---- 1. music app table ----
Check(MusicApps.Known.Length > 0 && MusicApps.Known[0].Process == "Spotify", "app table starts with Spotify");
Check(MusicApps.Known.Select(a => a.Process.ToLowerInvariant()).Distinct().Count() == MusicApps.Known.Length, "app table: one entry per program name");
Check(MusicApps.Known.Select(a => a.Name.ToLowerInvariant()).Distinct().Count() == MusicApps.Known.Length, "app table: one display name per app");
Check(MusicApps.MediaIdsFor("Spotify").SequenceEqual(new[] { "Spotify" }) && MusicApps.DisplayName("Spotify") == "Spotify", "Spotify matching unchanged from 1.0.1");

// ---- 2. station name / genre / display label: old and new settings files read the same ----
static MelonPreferences_Entry<string> E(string v)
{
    var e = (MelonPreferences_Entry<string>)RuntimeHelpers.GetUninitializedObject(typeof(MelonPreferences_Entry<string>));
    var f = typeof(MelonPreferences_Entry<string>).GetField("myValue", BindingFlags.Instance | BindingFlags.NonPublic)
         ?? typeof(MelonPreferences_Entry<string>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).First(x => x.FieldType == typeof(string));
    f.SetValue(e, v);
    return e;
}
var isDefault = typeof(Config).GetMethod("IsDefaultGenre", BindingFlags.NonPublic | BindingFlags.Static);
Check(isDefault != null, "Config.IsDefaultGenre exists");
if (isDefault != null)
{
    foreach (var app in new[] { "Spotify", "brave" })
    foreach (var (file, name, genre, lcd) in new[] {
        ("new file (defaults)", "Spotify",   "Live from Spotify",          ""),
        ("1.0.0 file",          "Spotify",   "Live from your music app",   ""),
        ("1.0.1 file",          "Spotify",   "Live from Spotify",          ""),
        ("dev-round file",      "Spotify",   "Live from Spotify",          "SPOTIFY"),
        ("odd case / spaces",   " spotify ", " live from YOUR music app ", "") })
    {
        Config.CaptureApp = E(app); Config.StationName = E(name); Config.LcdStationLabel = E(lcd);
        string stored = (bool)isDefault.Invoke(null, new object[] { genre })! && genre != Config.DefaultGenre ? Config.DefaultGenre : genre; // what Init() stores
        Config.StationGenre = E(stored);
        string wantName = app == "brave" ? "Brave" : "Spotify", want = "Live from " + wantName;
        Check(Config.EffectiveGenre == want && Config.EffectiveStationName == wantName && Config.LcdLabel == wantName,
              $"{app}: {file} -> name '{Config.EffectiveStationName}', genre '{Config.EffectiveGenre}', display '{Config.LcdLabel}'");
    }
    Config.CaptureApp = E("Spotify"); Config.StationName = E("My Tunes"); Config.StationGenre = E("Synthwave"); Config.LcdStationLabel = E("TUNES");
    Check(Config.EffectiveStationName == "My Tunes" && Config.EffectiveGenre == "Synthwave" && Config.LcdLabel == "TUNES", "player's own name / genre / display label kept");
    Config.CaptureApp = E("Spotify"); Config.StationName = E("Spotify"); Config.StationGenre = E(Config.DefaultGenre); Config.LcdStationLabel = E("");
}

// ---- 3. media sessions + the in-game app list (same call the Settings row makes) ----
var media = new SpotifyMedia(_ => { }, _ => { }) { AppMatch = MusicApps.MediaIdsFor("Spotify") };
_ = media.InitAsync();
Thread.Sleep(3000);
Console.WriteLine("      media sessions: " + (media.SeenSessionIds.Length == 0 ? "none" : string.Join(" | ", media.SeenSessionIds)));
var list = MusicApps.Available("Spotify", media.SeenSessionIds);
Console.WriteLine("      app list: " + string.Join(", ", list.Select(MusicApps.DisplayName)));
Check(list.FirstOrDefault() == "Spotify", "app list starts with Spotify");
Check(list.Distinct(StringComparer.OrdinalIgnoreCase).Count() == list.Count, "app list has no duplicates");
Check(!list.Any(a => a.Equals("Star Trucker", StringComparison.OrdinalIgnoreCase)), "app list never offers the game itself");

// ---- 4. Spotify: main process (1.0.1 rule), session, capture start ----
if (!Running("Spotify")) Skip("Spotify checks (Spotify is not running)");
else
{
    SpotifyProcess.ProcessName = "Spotify";
    var main = SpotifyProcess.GetMainPid();
    int? oldest = null; DateTime best = DateTime.MaxValue;
    foreach (var p in Process.GetProcessesByName("Spotify")) { try { if (p.StartTime < best) { best = p.StartTime; oldest = p.Id; } } catch { } finally { p.Dispose(); } }
    Check(main != null && main == oldest, $"Spotify main process same as 1.0.1 (pid {main})");
    Check(media.HasSession, "Spotify media session bound");
    if (main != null)
    {
        using var cap = new ProcessLoopbackCapture(main.Value, includeProcessTree: true, sampleRate: 48000, channels: 2);
        cap.Start();
        bool started = cap.Started.Wait(5000);
        Check(started && cap.Error == null, "Spotify capture starts (48 kHz stereo)");
        cap.Stop();
    }
}

// ---- 5. a browser (Brave): main process of the tree + capture start ----
if (!Running("brave")) Skip("Brave checks (Brave is not running)");
else
{
    SpotifyProcess.ProcessName = "brave";
    var main = SpotifyProcess.GetMainPid();
    Check(main != null, $"Brave main process found (pid {main}, {SpotifyProcess.GetAllPids().Count} processes)");
    if (main != null)
    {
        using var cap = new ProcessLoopbackCapture(main.Value, includeProcessTree: true, sampleRate: 48000, channels: 2);
        cap.Start();
        bool started = cap.Started.Wait(5000);
        Check(started && cap.Error == null, "Brave capture starts (whole process tree)");
        cap.Stop();
    }
    SpotifyProcess.ProcessName = "Spotify";
}

Console.WriteLine(fails == 0 ? $"OFFLINE CHECKS: ALL PASS ({skips} skipped)" : $"OFFLINE CHECKS: {fails} FAILED");
Environment.Exit(fails == 0 ? 0 : 1);
