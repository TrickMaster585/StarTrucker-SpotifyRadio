using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using MelonLoader;
using SpotifyRadio.Audio;
using SpotifyRadio.Game;
using SpotifyRadio.Media;

// Offline checks (scripts\install step 2). Read-only: no Volume Mixer change, no play / pause / skip.
// Checks that need an app running (Spotify, Brave) SKIP when it isn't; everything else must PASS.
// scripts\install: "--types <dll>" lists every type the DLL defines, nested ones as Outer/Inner (generic arity dropped), one
// per line, and exits: the install's check that no test-only type is in the release build (STANDARDS 9) compares exact names.
int typesAt = Array.IndexOf(args, "--types"); // dotnet run passes on options it does not know (e.g. -nologo) too
if (typesAt >= 0 && typesAt < args.Length - 1)
{
    using var fs = File.OpenRead(string.Join(" ", args.Skip(typesAt + 1))); // a path with spaces may arrive split by dotnet run
    using var pe = new System.Reflection.PortableExecutable.PEReader(fs);
    var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
    string Plain(string n) { int i = n.IndexOf('`'); return i < 0 ? n : n[..i]; }
    foreach (var h in md.TypeDefinitions)
    {
        var td = md.GetTypeDefinition(h);
        string name = Plain(md.GetString(td.Name));
        for (var outer = td.GetDeclaringType(); !outer.IsNil; outer = md.GetTypeDefinition(outer).GetDeclaringType())
            name = Plain(md.GetString(md.GetTypeDefinition(outer).Name)) + "/" + name;
        Console.WriteLine(name);
    }
    return;
}
int fails = 0, skips = 0, checks = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); checks++; if (!ok) fails++; }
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
        string stored = Config.StoredGenre(genre); // what Init() stores (Config's own normalisation)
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

// ---- 3b. the in-game list takes any media app (row 31): pure filtering, no scan ----
{
    var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var runningSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "brave", "Audacity", "Discord", "Star Trucker", "audiodg", "Teams", "mpv", "SomeGame" };
    var sounds = new[]
    {
        new MusicApps.SoundApp("Audacity", false), new MusicApps.SoundApp("Discord", false), new MusicApps.SoundApp("Star Trucker", false),
        new MusicApps.SoundApp("audiodg", false), new MusicApps.SoundApp("System", false), new MusicApps.SoundApp("Teams", true),
        new MusicApps.SoundApp("brave", false), new MusicApps.SoundApp("mpv", false), new MusicApps.SoundApp("mpv", true),
    };
    var merged = MusicApps.Merge("Spotify", runningSet, new[] { "Spotify.exe", "Brave._crx_abc", "mpv.exe" }, sounds, _ => false, own: "Star Trucker");
    Console.WriteLine("      merged list: " + string.Join(", ", merged));
    Check(merged[0] == "Spotify", "list: Spotify first");
    Check(merged.Contains("Audacity") && merged.Contains("mpv") && merged.Contains("brave"), "list: an unknown app playing sound / with a media session is offered, known apps too");
    Check(!merged.Contains("Star Trucker", StringComparer.OrdinalIgnoreCase) && !merged.Contains("audiodg") && !merged.Contains("System"), "list: never the game, audiodg or Windows system sounds");
    Check(!merged.Contains("Discord"), "list: a chat app playing sound but with no media session is left out");
    Check(merged.Contains("Teams"), "list: a chat app with a media session is kept");
    Check(merged.Distinct(StringComparer.OrdinalIgnoreCase).Count() == merged.Count, "list: no duplicates");
    Check(MusicApps.Merge("Audacity", none, Array.Empty<string>(), Array.Empty<MusicApps.SoundApp>(), _ => false).SequenceEqual(new[] { "Spotify", "Audacity" }), "list: the app picked now stays in the list, after Spotify");
    Check(MusicApps.ProcessFromMediaId("Foo.exe", runningSet) == null && MusicApps.ProcessFromMediaId("Audacity.exe", runningSet) == "Audacity" &&
          MusicApps.ProcessFromMediaId("Pkg_8wekyb3d8bbwe!mpv", runningSet) == "mpv", "list: a media session id maps to the running program (Name.exe, Package!App)");
    Check(!MusicApps.IsListable("discord", false) && MusicApps.IsListable("discord", true) && !MusicApps.IsListable("StarTrucker", true) && !MusicApps.IsListable("", true) &&
          !MusicApps.IsListable("Other", true, own: "other"), "list: IsListable rules (chat app needs a media session; game, own program, empty never)");
    var names = MusicApps.UniqueNames(new[] { "Spotify", "msedge", "Edge", "brave" });
    Check(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length, "list: names are unique (two programs that read as \"Edge\" get their program name added)");
}

// ---- 3c. which media session to follow when a browser has several with the same app id (rows 35, 37) ----
{
    SpotifyMedia.SessionRef P(bool playing, bool bound = false) => new(playing, bound);
    int Pick(params SpotifyMedia.SessionRef[] s) => SpotifyMedia.ChooseSession(s);
    Check(Pick() == -1, "session choice: none -> -1");
    Check(Pick(P(false), P(true)) == 1, "session choice: two sessions with the same id, one playing -> the playing one");
    Check(Pick(P(false, true), P(false)) == 0, "session choice: ours paused, other paused -> stay on ours");
    Check(Pick(P(false), P(false, true)) == 1, "session choice: ours is the second, both paused -> stay on ours (not the first in the list)");
    Check(Pick(P(false, true), P(true)) == 1, "session choice: ours paused, other playing -> switch");
    Check(Pick(P(true), P(true, true)) == 1, "session choice: both playing, ours among them -> stay on ours");
    Check(Pick(P(true, true), P(true)) == 0, "session choice: ours playing -> stay (no flipping to a playing one earlier in the list)");
    Check(Pick(P(false), P(true), P(true)) == 1, "session choice: ours gone, several playing -> the first playing one");
    Check(Pick(P(false), P(false)) == 0, "session choice: ours gone, nothing playing -> the first");
}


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
    // Row 36: does the app offer Next in Windows' media controls? (PlaybackInfo.Controls.IsNextEnabled, read only; true or false are both fine, it must be readable)
    for (int i = 0; i < 20 && !media.ControlsKnown; i++) Thread.Sleep(250);
    Check(media.ControlsKnown, $"Spotify media controls readable (IsNextEnabled {media.NextEnabled}, IsPreviousEnabled {media.PreviousEnabled})");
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

// ---- 6. sound selftest: "can the player hear this?" (SELFTEST handback-sound / game-station-sound, rows 40, 41) ----
float[] Block(Func<int, float> f) { var a = new float[1024]; for (int i = 0; i < a.Length; i++) a[i] = f(i); return a; }
#if SELFTESTS
var rng = new Random(1234);
float Noise(float amp) => (float)(rng.NextDouble() * 2 - 1) * amp;
Check(!SoundLevel.IsAudible(new float[1024]), "sound check: silence -> not audible");
Check(!SoundLevel.IsAudible(ReadOnlySpan<float>.Empty), "sound check: no samples -> not audible");
Check(!SoundLevel.IsAudible(Block(_ => Noise(1f / 32768f))), "sound check: faint dither (16-bit LSB, about -95 dBFS) -> not audible");
Check(!SoundLevel.IsAudible(Block(_ => Noise(0.0005f))), "sound check: faint hiss (about -71 dBFS) -> not audible");
Check(!SoundLevel.IsAudible(Block(_ => float.NaN)), "sound check: broken samples (NaN) -> not audible");
Check(SoundLevel.IsAudible(Block(_ => Noise(0.3f))), "sound check: music-level noise (about -15 dBFS) -> audible");
Check(SoundLevel.IsAudible(Block(i => 0.05f * MathF.Sin(i * 0.0628f))), "sound check: quiet music (sine, about -29 dBFS) -> audible");
Check(Math.Abs(SoundLevel.Dbfs(SoundLevel.Rms(Block(i => MathF.Sin(i * 0.0628f)))) - -3f) < 0.5f, "sound check: full-scale sine reads -3 dBFS");
{
    var (listen, fail, noVerdict) = (SoundCheckWindow.Step.Listen, SoundCheckWindow.Step.Fail, SoundCheckWindow.Step.NoVerdictStillLoading);
    bool row41 = SoundCheckWindow.StillLoading(internet: true, playback: false, buffering: true, errorReported: false);
    bool loading = SoundCheckWindow.StillLoading(internet: true, playback: true, buffering: true, errorReported: false);
    Check(!row41 && SoundCheckWindow.Next(10f, row41, false) == fail, "sound verdict: the row-41 signature (playback off, buffering on) FAILs at 10 s");
    Check(SoundCheckWindow.Next(9.9f, false, false) == listen && SoundCheckWindow.Next(10f, false, false) == fail, "sound verdict: any other silence FAILs at 10 s, not before");
    Check(loading && SoundCheckWindow.Next(10f, loading, false) == listen && SoundCheckWindow.Next(29.9f, loading, false) == listen &&
          SoundCheckWindow.Next(30f, loading, false) == noVerdict, "sound verdict: a stream still loading (playback + buffering, no error) gets up to 30 s, then no verdict");
    Check(SoundCheckWindow.Next(15f, false, false) == fail, "sound verdict: a stream that stops loading after 10 s and is still silent FAILs");
    Check(SoundCheckWindow.Next(10f, loading, rescued: true) == fail, "sound verdict: the mod restarted the station -> FAIL at 10 s even while loading");
    Check(!SoundCheckWindow.StillLoading(internet: true, playback: true, buffering: true, errorReported: true) &&
          !SoundCheckWindow.StillLoading(internet: false, playback: true, buffering: true, errorReported: false),
          "sound verdict: a stream error, or the built-in station, is never 'still loading'");
}
#endif

// ---- 6b. loudness (BS.1770), level match + limiter (row 58), SELFTEST station-level (rows 48, 58) ----
{
    // Reference BS.1770 integrated loudness of a whole interleaved stereo signal: K-weighting, 400 ms blocks every 100 ms, gates.
    float RefLufs(float[] s, int rate, double from = 0, double to = double.MaxValue)
    {
        int f0 = (int)(from * rate), f1 = (int)Math.Min(s.Length / 2, to * rate);
        var kl = new KWeighting(rate); var kr = new KWeighting(rate);
        int hop = rate / 10; var hops = new List<double>(); double acc = 0; int n = 0;
        for (int f = f0; f < f1; f++)
        {
            double l = kl.Process(s[2 * f]), r = kr.Process(s[2 * f + 1]);
            acc += l * l + r * r;
            if (++n == hop) { hops.Add(acc / hop); acc = 0; n = 0; }
        }
        var g = new GatedLoudness();
        for (int i = 3; i < hops.Count; i++) g.Add((hops[i] + hops[i - 1] + hops[i - 2] + hops[i - 3]) / 4);
        return g.Integrated;
    }
    float[] Sine(int rate, double seconds, double hz, double ampL, double ampR)
    {
        var a = new float[(int)(rate * seconds) * 2];
        for (int f = 0; f < a.Length / 2; f++) { double v = Math.Sin(2 * Math.PI * hz * f / rate); a[2 * f] = (float)(v * ampL); a[2 * f + 1] = (float)(v * ampR); }
        return a;
    }
    float[] Cat(params float[][] parts) => parts.SelectMany(p => p).ToArray();
    float Peak(float[] s) => s.Length == 0 ? 0f : s.Max(v => Math.Abs(v));
    // Synthetic music: pink-ish noise (partly different per channel), slow level changes (+-3 dB over 7 s), and a kick every
    // 0.5 s (a decaying 60 Hz burst) whose peaks reach about kickPeak (default 0.97 full scale); scaled to the wanted integrated loudness.
    float[] Music(int rate, double seconds, float lufs, int seed, float kickPeak = 0.97f)
    {
        var rnd = new Random(seed);
        int n = (int)(rate * seconds);
        var bed = new float[n * 2]; var kick = new float[n * 2];
        double b0 = 0, b1 = 0, b2 = 0, c0 = 0, c1 = 0, c2 = 0;
        for (int f = 0; f < n; f++)
        {
            double w = rnd.NextDouble() * 2 - 1, w2 = rnd.NextDouble() * 2 - 1;
            b0 = 0.99765 * b0 + w * 0.0990460; b1 = 0.96300 * b1 + w * 0.2965164; b2 = 0.57000 * b2 + w * 1.0526913;
            c0 = 0.99765 * c0 + w2 * 0.0990460; c1 = 0.96300 * c1 + w2 * 0.2965164; c2 = 0.57000 * c2 + w2 * 1.0526913;
            double p1 = b0 + b1 + b2 + w * 0.1848, p2 = c0 + c1 + c2 + w2 * 0.1848;
            double t = (double)f / rate, env = Math.Pow(10, 3 * Math.Sin(2 * Math.PI * t / 7) / 20);
            bed[2 * f] = (float)((0.8 * p1 + 0.2 * p2) * env); bed[2 * f + 1] = (float)((0.2 * p1 + 0.8 * p2) * env);
            double tk = t % 0.5, k = tk < 0.06 ? Math.Sin(2 * Math.PI * 60 * tk) * Math.Exp(-tk / 0.02) : 0;
            kick[2 * f] = kick[2 * f + 1] = (float)k;
        }
        float sb = 1f, sk = 0.5f; var o = new float[n * 2];
        for (int it = 0; it < 6; it++)
        {
            for (int i = 0; i < o.Length; i++) o[i] = bed[i] * sb + kick[i] * sk;
            sk *= kickPeak / Peak(o);
            for (int i = 0; i < o.Length; i++) o[i] = bed[i] * sb + kick[i] * sk;
            float g = Loudness.Gain(lufs - RefLufs(o, rate)); sb *= g; sk *= g; // ends on the exact loudness; the peak lands near kickPeak
        }
        for (int i = 0; i < o.Length; i++) o[i] = bed[i] * sb + kick[i] * sk;
        return o;
    }
    // Feeds a signal through the level match in 10 ms packets (like the capture), into a jitter buffer; returns the output,
    // the gain every 100 ms and the largest gain move between two 100 ms points.
    (float[] Out, List<float> Gains, float MaxStep, long Clamped) Run(LevelMatch lm, float[] input, int rate, AudioRingBuffer? ring = null, Action<int>? atPacket = null)
    {
        ring ??= new AudioRingBuffer(rate * 2 * 2);
        ring.Configure(rate, 2, 150, 200);
        var outp = new float[input.Length]; var gains = new List<float>(); int pos = 0, pk = rate / 100;
        for (int p = 0; pos < input.Length; p++)
        {
            atPacket?.Invoke(p);
            int len = Math.Min(pk * 2, input.Length - pos);
            var o = lm.Process(input.AsSpan(pos, len), rate, 1f, 1f);
            o.CopyTo(outp.AsSpan(pos));
            ring.Write(o, 1f);
            pos += len;
            if (p % 10 == 9) gains.Add(lm.GainDb);
        }
        float step = 0; for (int i = 1; i < gains.Count; i++) step = Math.Max(step, Math.Abs(gains[i] - gains[i - 1]));
        return (outp, gains, step, ring.WriteCounts.Clipped);
    }
    float slewStep = LevelMatch.SlewDbPerSecond * LevelMatch.HopMs / 1000f; // 0.1 dB per 100 ms
    float ceil = PeakLimiter.Ceiling * 1.0001f;

    // K-weighting / LUFS against BS.1770 reference values.
    foreach (int rate in new[] { 48000, 44100 })
    {
        float l = RefLufs(Sine(rate, 10, 997, 1.0, 0.0), rate);
        Check(Math.Abs(l - -3.01f) < 0.05f, $"loudness: a 997 Hz full-scale sine in one channel reads {l:F2} LUFS at {rate} Hz (BS.1770: -3.01)");
        float e = RefLufs(Sine(rate, 20, 1000, Loudness.Gain(-23f), Loudness.Gain(-23f)), rate);
        Check(Math.Abs(e - -23f) < 0.1f, $"loudness: a 1 kHz sine at -23 dBFS in both channels reads {e:F2} LUFS at {rate} Hz (EBU Tech 3341 case 1: -23.0)");
    }
    {
        // At 48 kHz the computed coefficients equal the ones printed in BS.1770 (same output on noise).
        var k = new KWeighting(48000); double x1 = 0, x2 = 0, y1 = 0, y2 = 0, z1 = 0, z2 = 0, maxDiff = 0; var r = new Random(7);
        for (int i = 0; i < 48000; i++)
        {
            double x = r.NextDouble() * 2 - 1;
            double y = 1.53512485958697 * x - 2.69169618940638 * x1 + 1.19839281085285 * x2 + 1.69065929318241 * y1 - 0.73248077421585 * y2;
            double z = y - 2 * y1 + y2 + 1.99004745483398 * z1 - 0.99007225036621 * z2;
            x2 = x1; x1 = x; y2 = y1; y1 = y; z2 = z1; z1 = z;
            maxDiff = Math.Max(maxDiff, Math.Abs(k.Process(x) - z));
        }
        Check(maxDiff < 1e-5, $"loudness: K-weighting at 48 kHz matches BS.1770's printed coefficients (largest difference {maxDiff:E1})");
    }
    {
        // Gating: absolute -70 LUFS and relative -10 LU.
        var g = new GatedLoudness();
        for (int i = 0; i < 20; i++) { g.Add(Loudness.MeanSquare(-20f)); g.Add(Loudness.MeanSquare(-36f)); }
        bool silent = !g.Add(Loudness.MeanSquare(-75f)) && !g.Add(0);
        Check(Math.Abs(g.Integrated - -20f) < 0.1f && Math.Abs(g.Ungated - -22.9f) < 0.1f && silent,
              $"loudness gating: blocks at -20 and -36 LUFS integrate to {g.Integrated:F2} (the -36 blocks are under the relative gate; ungated {g.Ungated:F2}); blocks under -70 LUFS don't count");
        int rate = 48000; float a36 = Loudness.Gain(-36f), a23 = Loudness.Gain(-23f);
        float e3 = RefLufs(Cat(Sine(rate, 10, 1000, a36, a36), Sine(rate, 60, 1000, a23, a23), Sine(rate, 10, 1000, a36, a36)), rate);
        Check(Math.Abs(e3 - -23f) < 0.1f, $"loudness gating: 10 s at -36, 60 s at -23, 10 s at -36 dBFS reads {e3:F2} LUFS (EBU Tech 3341 case 3: -23.0)");
        g.Reset();
        Check(g.Integrated == -120f && g.Weight == 0, "loudness gating: reset clears the measurement");
    }

    // Level match: brings the app's level to the built-in stations' -12 LUFS.
    foreach (var (rate, app) in new[] { (48000, -16.5f), (44100, -14f) })
    {
        var song = Music(rate, 90, app, 11);
        var lm = new LevelMatch();
        var res = Run(lm, song, rate);
        float gainAt15 = res.Gains[149], target = Loudness.GameRadioLufs - app;
        float outL = RefLufs(res.Out, rate, 15, 90), pk = Peak(res.Out);
        Check(Math.Abs(gainAt15 - target) < 0.5f && Math.Abs(outL - -12f) < 0.5f,
              $"level match: music at {app} LUFS ({rate} Hz) is at +{target:F1} dB within 15 s (gain {gainAt15:+0.0;-0.0} dB) and plays at {outL:F2} LUFS from then on (target -12 +-0.5)");
        Check(res.MaxStep <= slewStep + 0.001f, $"level match: the gain never moves faster than {LevelMatch.SlewDbPerSecond:F0} dB/s (largest 100 ms step {res.MaxStep:F3} dB)");
        Check(pk <= ceil && res.Clamped == 0, $"limiter: every output sample is at or under -1 dBFS (largest {20 * MathF.Log10(pk):F2} dBFS; input peaks {20 * MathF.Log10(Peak(song)):F2} dBFS + {target:F1} dB gain) and the jitter buffer clamped {res.Clamped} samples");
    }
    {
        // Song change: the gain carries on (nothing jumps); the next song is measured from its own start.
        int rate = 48000; var lm = new LevelMatch();
        var s1 = Music(rate, 40, -16.5f, 21); var s2 = Music(rate, 60, -14f, 22);
        var all = Cat(s1, s2); int changeAt = 4000; // packet of the song change (40 s)
        var res = Run(lm, all, rate, atPacket: p => { if (p == changeAt) lm.SongChanged(); });
        float before = res.Gains[399], after = res.Gains[400], end = res.Gains[^1];
        Check(Math.Abs(after - before) <= slewStep + 0.001f && res.MaxStep <= slewStep + 0.001f && Math.Abs(end - 2f) < 0.5f,
              $"level match: at a song change the gain carries on ({before:+0.0;-0.0} -> {after:+0.0;-0.0} dB) and then follows the new song (+{end:F1} dB for a -14 LUFS song)");
    }
    {
        // A quiet intro is not pumped up: 20 s at 12 LU under the song (its loudest moments 9 LU under), then the loud part. First song (expected: the apps'
        // usual -14 LUFS) and a later song (expected: the previous song's loudness).
        int rate = 48000;
        var lm = new LevelMatch();
        var intro = Music(rate, 20, -26f, 31, kickPeak: 0.2f); var chorus = Music(rate, 30, -14f, 32);
        var res = Run(lm, Cat(intro, chorus), rate);
        float introMove = res.Gains.Take(200).Max(g => Math.Abs(g));
        Check(introMove <= 0.2f && res.MaxStep <= slewStep + 0.001f && Math.Abs(res.Gains[^1] - 2f) < 0.5f,
              $"level match: a quiet intro (12 LU under, 20 s) on the first song holds the gain (moved {introMove:F2} dB), then the song is matched (+{res.Gains[^1]:F1} dB)");
        var lm2 = new LevelMatch();
        var res2 = Run(lm2, Cat(Music(rate, 30, -14f, 33), intro, chorus), rate, atPacket: p => { if (p == 3000) lm2.SongChanged(); });
        float g30 = res2.Gains[299];
        float move2 = res2.Gains.Skip(300).Take(200).Max(g => Math.Abs(g - g30));
        Check(move2 <= 0.2f && res2.MaxStep <= slewStep + 0.001f,
              $"level match: a quiet intro after a song change holds the gain (moved {move2:F2} dB from +{g30:F1} dB in 20 s)");
    }
    {
        // A much quieter app (its volume at 30%: a -14 LUFS song 10 dB down, -24 LUFS, peaks 10 dB down too) is held only for the
        // intro window (20 s of music), then matched: the intro rule never locks the level match out. (Before the limiter caps this
        // check generated its -24 LUFS song directly, which made it peak 17.6 dB over its loudness: the caps now keep such a very
        // dynamic song a little quieter on purpose, see "level match caps" below; an app turned down peaks like the song.)
        int rate = 48000; var lm = new LevelMatch();
        var quiet = Music(rate, 60, -14f, 35); for (int i = 0; i < quiet.Length; i++) quiet[i] *= Loudness.Gain(-10f);
        var res = Run(lm, quiet, rate);
        Check(res.Gains[150] == 0f && Math.Abs(res.Gains[^1] - 12f) < 0.5f && res.MaxStep <= slewStep + 0.001f,
              $"level match: a quiet app (-24 LUFS) is held for the first {LevelMatch.IntroSeconds:F0} s of music, then matched (+{res.Gains[^1]:F1} dB at 60 s)");
    }
    {
        // Silence (paused, between songs) and faint hiss are not boosted: the gain holds exactly.
        int rate = 48000; var lm = new LevelMatch();
        var hiss = new float[rate * 30 * 2]; var r = new Random(41); for (int i = 0; i < hiss.Length; i++) hiss[i] = (float)(r.NextDouble() * 2 - 1) * 0.0001f; // about -83 LUFS
        var res = Run(lm, Cat(Music(rate, 30, -20f, 42), new float[rate * 30 * 2], hiss), rate);
        float atEnd = res.Gains[304], held = res.Gains.Skip(305).Max(g => Math.Abs(g - atEnd)); // from 30.5 s: the last 400 ms block with music ended
        bool silentOut = res.Out.Skip((30 * rate + rate) * 2).Take(28 * rate * 2).All(v => v == 0f);
        Check(held == 0f && silentOut, $"level match: 30 s of silence and 30 s of faint hiss (-83 LUFS) hold the gain exactly (+{atEnd:F1} dB, moved {held:F2} dB); silence stays silent");
    }
    {
        // LevelMatch = false: the app's own level times Gain, nothing else (no level match, no limiter).
        var lm = new LevelMatch { Enabled = false };
        var x = Music(48000, 2, -10f, 51); for (int i = 0; i < x.Length; i += 997) x[i] = 1.3f; // over full scale too
        bool same = true;
        for (int p = 0; p < x.Length; p += 960)
        {
            var seg = x.AsSpan(p, Math.Min(960, x.Length - p)); var o = lm.Process(seg, 48000, 2f, 0.5f);
            for (int i = 0; i < seg.Length; i++) if (o[i] != seg[i] * (2f * 0.5f)) same = false;
        }
        Check(same, "level match off (LevelMatch = false): the samples pass unchanged (only the duck restore x Gain), loud ones not limited");
    }
    {
        // Limiter alone: 6 dB over full scale never leaves above -1 dBFS; quiet music passes untouched (just delayed).
        var lim = new PeakLimiter(); lim.Configure(48000);
        float worst = 0; var r = new Random(61);
        for (int i = 0; i < 48000 * 5; i++)
        {
            float v = (float)(r.NextDouble() * 2 - 1) * (i % 4800 < 48 ? 2f : 0.3f);
            lim.Process(v, -v, out float ol, out float or);
            worst = Math.Max(worst, Math.Max(Math.Abs(ol), Math.Abs(or)));
        }
        lim.Reset(); bool clean = true; int d = lim.LookAheadFrames; var hist = new float[48000];
        for (int i = 0; i < hist.Length; i++)
        {
            hist[i] = 0.5f * MathF.Sin(i * 0.05f);
            lim.Process(hist[i], hist[i], out float ol, out _);
            if (i >= d && ol != hist[i - d]) clean = false;
        }
        Check(worst <= ceil && clean && d == 144,
              $"limiter: bursts 6 dB over full scale leave at {20 * MathF.Log10(worst):F2} dBFS (ceiling -1); music under the ceiling passes unchanged, {d} frames (3 ms) later");
    }
    // Limiter caps: the match makes up for what the limiter takes off, but never squashes the music to get there.
    // (The synthetic music above peaks about 12.7 dB over its loudness, like a normal master: kickPeak doesn't change that.)
    // A very dynamic master: the same music plus a sharp hit (2 ms) every 0.5 s whose peak reaches peakDb.
    float[] Spiky(int rate, double seconds, float lufs, int seed, float peakDb)
    {
        var bed = Music(rate, seconds, lufs, seed); var hits = new float[bed.Length]; var rnd = new Random(seed + 1000);
        for (int f = rate / 4; f < bed.Length / 2; f += rate / 2)
            for (int i = 0; i < rate / 500 && f + i < bed.Length / 2; i++)
            { float v = (float)((i == 0 ? 1.0 : rnd.NextDouble() * 2 - 1) * Math.Exp(-i / (rate * 0.0005))); hits[2 * (f + i)] = v; hits[2 * (f + i) + 1] = v; }
        var o = new float[bed.Length]; float a = Loudness.Gain(peakDb), sb = 1f;
        for (int it = 0; it < 5; it++)
        {
            for (int i = 0; i < o.Length; i++) o[i] = bed[i] * sb + hits[i] * a;
            sb *= Loudness.Gain(lufs - RefLufs(o, rate));
            for (int i = 0; i < o.Length; i++) o[i] = bed[i] * sb + hits[i] * a;
            a *= Loudness.Gain(peakDb) / Peak(o);
        }
        for (int i = 0; i < o.Length; i++) o[i] = bed[i] * sb + hits[i] * a;
        return o;
    }
    // Runs a song through the level match: the limiter's report, the loudness and the peak from fromSeconds to the end.
    (LevelMatch.LimiterReport Rep, float Lufs, float Peak) Tail(float[] song, int rate, int fromSeconds)
    {
        var lm = new LevelMatch(); int from = fromSeconds * 100;
        var res = Run(lm, song, rate, atPacket: p => { if (p == from) lm.TakeLimiterReport(); });
        return (lm.TakeLimiterReport(), RefLufs(res.Out, rate, fromSeconds), Peak(res.Out[(fromSeconds * rate * 2)..]));
    }
    float Db(float v) => 20 * MathF.Log10(v);
    {
        // A Spotify-normal song (-14 LUFS, peaks -1.3 dBFS) gets about +2 dB: the limiter cuts its peaks a little and the
        // match makes up for that, within the caps.
        int rate = 48000; var song = Music(rate, 90, -14f, 92); var t = Tail(song, rate, 30);
        Check(Math.Abs(t.Lufs - -12f) <= 0.5f && t.Rep.MaxCutDb <= LevelMatch.CapPeakDb && t.Rep.AverageCutDb <= LevelMatch.CapAverageDb && !t.Rep.CapEngaged && t.Peak <= ceil,
              $"level match caps: a -14 LUFS song peaking at {Db(Peak(song)):F1} dBFS plays at {t.Lufs:F2} LUFS (target -12 +-0.5); the limiter cuts {t.Rep.MaxCutDb:F1} dB max, " +
              $"{t.Rep.AverageCutDb:F2} dB average (caps {LevelMatch.CapPeakDb:F0} / {LevelMatch.CapAverageDb:F0} dB), caps not reached");
    }
    {
        // A very dynamic master (-20 LUFS, peaks -2 dBFS: 18 dB over its loudness) would need +8 dB, cutting its peaks by 7 dB:
        // the caps stop it short, so it plays a little quieter instead of squashed.
        int rate = 48000; var song = Spiky(rate, 120, -20f, 91, -2f); var t = Tail(song, rate, 60);
        Check(t.Rep.CapEngaged && t.Rep.MaxCutDb <= LevelMatch.CapPeakDb + 0.3f && t.Rep.AverageCutDb <= LevelMatch.CapAverageDb + 0.3f && t.Lufs < -12.3f && t.Peak <= ceil,
              $"level match caps: a very dynamic master ({RefLufs(song, rate):F1} LUFS, peaks {Db(Peak(song)):F1} dBFS) reaches the caps and stops there: it plays at {t.Lufs:F2} LUFS " +
              $"(quieter than -12 on purpose), the limiter cuts {t.Rep.MaxCutDb:F1} dB max (cap {LevelMatch.CapPeakDb:F0}), {t.Rep.AverageCutDb:F2} dB average (cap {LevelMatch.CapAverageDb:F0}), " +
              $"gain held {t.Rep.CapHeldDb:F1} dB under the match");
    }
    {
        // No song changes (web radio, an app with no song info): the measurement forgets old music. 150 s of a quiet song, then
        // 200 s of a loud one with the same title: the gain comes down to the loud song's level within 3 minutes and stays there,
        // never more than 0.5 dB below it, and the limiter stays within its peak cap meanwhile.
        int rate = 48000; var lm = new LevelMatch();
        var all = Cat(Music(rate, 150, -20f, 93), Music(rate, 200, -12f, 94));
        var res = Run(lm, all, rate, atPacket: p => { if (p == 15200) lm.TakeLimiterReport(); });
        var loudRep = lm.TakeLimiterReport();
        float before = res.Gains[1499], final = res.Gains[^1], low = res.Gains.Skip(1500).Min();
        int settled = res.Gains.Count; while (settled > 1500 && Math.Abs(res.Gains[settled - 1] - final) <= 0.5f) settled--;
        float settleS = (settled - 1500) / 10f;
        Check(before > 7f && Math.Abs(final) <= 0.5f && settleS <= 180f && low >= final - 0.5f && loudRep.MaxCutDb <= LevelMatch.CapPeakDb + 0.3f && Peak(res.Out) <= ceil,
              $"level match memory: same title, quiet (-20 LUFS, gain {before:+0.0} dB) then loud (-12 LUFS): the gain is within 0.5 dB of {final:+0.0;-0.0;0.0} dB for good " +
              $"{settleS:F0} s into the loud part (at most 180 s), lowest {low:+0.0;-0.0;0.0} dB, no overshoot; meanwhile the limiter cuts {loudRep.MaxCutDb:F1} dB max (cap {LevelMatch.CapPeakDb:F0})");
    }
    {
        // Another music app: the match starts again from 0 dB (safer to come up than to start too loud) with a new measurement.
        int rate = 48000; var lm = new LevelMatch();
        var res = Run(lm, Cat(Music(rate, 30, -16.5f, 95), Music(rate, 5, -16.5f, 96)), rate, atPacket: p => { if (p == 3000) lm.Reset(); });
        float before = res.Gains[299], after = res.Gains[300];
        Check(before > 4f && Math.Abs(after) <= 0.001f && res.Gains.Skip(300).Take(25).Max() <= 0.001f && float.IsNaN(lm.SongLufs) == false,
              $"level match: another music app starts again from 0 dB ({before:+0.0} -> {after:+0.0;-0.0;0.0} dB) and holds until {LevelMatch.MinSongSeconds:F0} s of the new app's music are measured");
    }
    {
        // Capture thread cost: no allocation per packet; time per 10 ms packet.
        int rate = 48000; var lm = new LevelMatch(); var x = Music(rate, 10, -16f, 71);
        for (int p = 0; p < 100; p++) lm.Process(x.AsSpan(p * 960, 960), rate, 1f, 1f); // warm-up (buffers sized once)
        var sw = new Stopwatch(); long before = GC.GetAllocatedBytesForCurrentThread(); sw.Start();
        for (int p = 100; p < 1000; p++) lm.Process(x.AsSpan(p * 960, 960), rate, 1f, 1f);
        sw.Stop(); long bytes = GC.GetAllocatedBytesForCurrentThread() - before; double us = sw.Elapsed.TotalMilliseconds * 1000 / 900;
        Check(bytes == 0 && us < 1000, $"level match: no allocation per packet ({bytes} bytes over 900 packets), {us:F0} us per 10 ms packet on the capture thread");
    }

#if SELFTESTS
    // SELFTEST station-level: ours = the whole song's loudness + our speaker's offset, read 4 times a second as the speaker's
    // output against what the mod handed on over the same stretch (the part of the song heard cancels), 30 s of music; the
    // built-in stations = their speaker's reads alone over 120 s of their music (the game streams its songs: no clip samples).
    {
        int rate = 48000; const int read = 8192;
        // One speaker read: the 8192 frames ending at frame 'end' of signal s, times the speaker's volume.
        double SpeakerMs(float[] s, int end, float vol)
        {
            var l = new float[read]; var r = new float[read]; int f0 = end - read;
            for (int i = 0; i < read; i++) { l[i] = s[2 * (f0 + i)] * vol; r[i] = s[2 * (f0 + i) + 1] * vol; }
            return SpeakerLoudness.Measure(l, r, rate);
        }
        // Our fed signal: K-weighted power of what we hand on, summed continuously (LevelMatch.Fed), at each frame.
        double[] FedCumulative(float[] s)
        {
            var kl = new KWeighting(rate); var kr = new KWeighting(rate); var c = new double[s.Length / 2 + 1];
            for (int f = 0; f < s.Length / 2; f++) { double a = kl.Process(s[2 * f]), b = kr.Process(s[2 * f + 1]); c[f + 1] = c[f] + a * a + b * b; }
            return c;
        }
        // The built-in side: a looping song at speaker volume vol, heard from 'from' seconds until 'seconds' of music, speaker reads only.
        SpeakerLoudness BuiltIn(float[] loop, float vol, double from, float seconds)
        {
            var m = new SpeakerLoudness();
            for (int t = (int)(from * rate) + rate / 4; m.MusicSeconds < seconds && t <= loop.Length / 2; t += rate / 4)
                m.AddSpeaker(SpeakerMs(loop, t, vol), 0.8f, 0.25f);
            return m;
        }
        // Our side: fed signal (cumulative K-weighted power), heard at the speaker 'latency' seconds later (the jitter buffer).
        SpeakerLoudness Ours(float[] output, double[] fedCum, float vol, double from, double latency, Func<int, float> reference)
        {
            var m = new SpeakerLoudness(); int lat = (int)(latency * rate), q = rate / 4;
            for (int t = (int)(from * rate) + q + lat; !m.Complete && t <= output.Length / 2; t += q)
            {
                int fedAt = t - lat; // what we had handed on when the speaker played the end of this read
                m.Add(SpeakerMs(output, t, vol), (fedCum[fedAt] - fedCum[fedAt - q]) / q, reference(fedAt), 0.8f, 0.25f);
            }
            return m;
        }
        const float vol = 0.8f; float volDb = 20 * MathF.Log10(vol);

        // A built-in song like the game's: 3 minutes, verse / chorus every 20 s, the chorus 3 LU louder, about -12 LUFS as a whole.
        var parts = new List<float[]>(); for (int i = 0; i < 9; i++) parts.Add(Music(rate, 20, i % 2 == 0 ? -13.6f : -10.6f, 83 + i));
        var gameSong = Cat(parts.ToArray()); var gameLoop = Cat(gameSong, gameSong);
        float gameWhole = RefLufs(gameSong, rate) + volDb; // the whole song at the speaker
        float worst = 0f; var phases = new[] { 0.0, 10, 25, 50, 95, 170 }; var builtIns = new List<SpeakerLoudness>();
        foreach (double ph in phases)
        {
            var m = BuiltIn(gameLoop, vol, ph, StationLevel.BuiltInSeconds);
            builtIns.Add(m); worst = Math.Max(worst, Math.Abs(m.SpeakerLufs - gameWhole));
        }
        Check(worst <= 0.5f && builtIns.All(m => m.MusicSeconds >= StationLevel.BuiltInSeconds),
              $"level: the built-in speaker over {StationLevel.BuiltInSeconds:F0} s of a verse / chorus song (3 LU apart) reads within {worst:F2} dB of the whole song " +
              $"({gameWhole:F2} LUFS at the speaker) in every phase ({string.Join(", ", builtIns.Select(m => m.SpeakerLufs.ToString("F2")))}): within 0.5, so 1 dB is fair");
        var b30 = BuiltIn(gameLoop, vol, 0, 30f); var b30c = BuiltIn(gameLoop, vol, 20, 20f); // 30 s / 20 s: one section decides
        Check(Math.Abs(b30c.SpeakerLufs - gameWhole) > 1f,
              $"level: the same speaker over only 20 s (a chorus) reads {b30c.SpeakerLufs - gameWhole:+0.00;-0.00} dB off the whole song: too short to judge 1 dB (why 120 s)");

        // Our station: a verse / chorus song (90 s: verse, chorus 3 LU louder, verse), heard mostly in its chorus, the buffer 0.2 s late.
        var appSong = Cat(Music(rate, 30, -13.25f, 86), Music(rate, 30, -10.25f, 87), Music(rate, 30, -13.25f, 88));
        float appLufs = RefLufs(appSong, rate); var app = FedCumulative(appSong);
        var ours = Ours(appSong, app, vol, 35, 0.2, _ => appLufs);
        var quiet = Ours(appSong, app, vol * Loudness.Gain(-1.5f), 35, 0.2, _ => appLufs);
        var oursVerse = Ours(appSong, app, vol, 0, 0.2, _ => appLufs);
        bool equalPass = builtIns.All(b => StationLevel.Verdict(ours.Lufs, b.SpeakerLufs, ours.Complete, true, 0, 1000) == true &&
                                           StationLevel.Verdict(oursVerse.Lufs, b.SpeakerLufs, oursVerse.Complete, true, 0, 1000) == true);
        bool oldWrong = StationLevel.Verdict(ours.SpeakerLufs, b30.SpeakerLufs, true, true, 0, 1000) == false; // old: 30 s against 30 s
        Check(equalPass && oldWrong,
              $"level (verse/chorus, truly equal): ours heard in a chorus ({ours.Lufs:F2} LUFS: song {ours.Reference:F2}, speaker {ours.OffsetDb:+0.00;-0.00} dB) or a verse " +
              $"({oursVerse.Lufs:F2}) vs the built-in speaker over 120 s in any phase -> PASS; the old design (30 s of speaker each: {ours.SpeakerLufs:F2} vs {b30.SpeakerLufs:F2}) FAILed it wrongly");
        bool quietFail = builtIns.All(b => StationLevel.Verdict(quiet.Lufs, b.SpeakerLufs, true, true, 0, 1000) == false);
        bool oldPassed = StationLevel.Verdict(quiet.SpeakerLufs, BuiltIn(gameLoop, vol, 0, 20f).SpeakerLufs, true, true, 0, 1000) == true;
        Check(quietFail && Math.Abs(quiet.Lufs - gameWhole - -1.5f) < 0.4f,
              $"level (verse/chorus, ours truly 1.5 dB quieter): heard in a chorus -> FAIL in every built-in phase ({quiet.Lufs - gameWhole:+0.00;-0.00} dB from the whole song)" +
              (oldPassed ? "; the old design (speaker vs speaker, short) PASSed it wrongly" : ""));
        bool loudFail = phases.All(ph => StationLevel.Verdict(ours.Lufs, BuiltIn(gameLoop, vol * Loudness.Gain(1.5f), ph, 120f).SpeakerLufs, true, true, 0, 1000) == false);
        Check(loudFail, "level (verse/chorus, the built-in stations truly 1.5 dB louder): FAIL in every phase");
        // The game streams its songs (AudioClip.GetData can't read them): the built-in side needs nothing but the speaker, and a verdict is reached.
        {
            var m = new SpeakerLoudness(); int t = rate / 4; float msNeeded = StationLevel.BuiltInSeconds;
            while (m.MusicSeconds < msNeeded - 0.25f) { m.AddSpeaker(SpeakerMs(gameLoop, t, vol), 0.8f, 0.25f); t += rate / 4; }
            bool? before = StationLevel.Verdict(ours.Lufs, m.SpeakerLufs, m.MusicSeconds >= msNeeded, true, 0, 1000);
            m.AddSpeaker(SpeakerMs(gameLoop, t, vol), 0.8f, 0.25f);
            bool? after = StationLevel.Verdict(ours.Lufs, m.SpeakerLufs, m.MusicSeconds >= msNeeded, true, 0, 1000);
            int silent = 0; for (int i = 0; i < 40; i++) if (m.AddSpeaker(0, 0f, 0.25f)) silent++;
            Check(before == null && after == true && silent == 0 && m.Pairs == 0,
                  $"level (built-in songs streamed, no clip samples): speaker reads alone -> no verdict at {msNeeded - 0.25f:F2} s of music, PASS at {msNeeded:F0} s; silent reads don't count");
        }
        // Silence on our side: reads where nothing was fed and nothing heard don't count; music fed but not heard pulls the level down (FAIL, never PASS).
        {
            var m = new SpeakerLoudness();
            for (int i = 0; i < 40; i++) m.Add(0, 0, -12f, 0f, 0.25f);
            bool none = m.Pairs == 0 && m.MusicSeconds == 0f && float.IsNaN(m.Lufs);
            var mute = new SpeakerLoudness(); double fed = Loudness.MeanSquare(-14f);
            for (int i = 0; i < 120; i++) mute.Add(0, fed, -12f, 0f, 0.25f);
            bool? v = StationLevel.Verdict(mute.Lufs, gameWhole, mute.Complete, true, 0, 1000);
            var noFed = new SpeakerLoudness(); noFed.Add(fed, double.NaN, -12f, 0.5f, 0.25f); noFed.Add(fed, fed, float.NaN, 0.5f, 0.25f);
            Check(none && mute.Complete && v == false && noFed.Pairs == 0,
                  $"level: silent reads (paused) don't count; music fed but a silent speaker -> FAIL ({mute.Lufs:F0} LUFS); a read with no fed signal or no song loudness doesn't count");
        }
        // End to end: our station (app at -16.5 LUFS through the level match, its fed tap and whole-song measurement) vs the built-in speaker.
        {
            var lm = new LevelMatch(); var input = Music(rate, 60, -16.5f, 82);
            var taps = new List<(double E, long F, float Played)>();
            var res = Run(lm, input, rate, atPacket: p => { if (p % 25 == 0) { var f = lm.Fed; taps.Add((f.Energy, f.Frames, lm.PlayedLufs)); } });
            var m = new SpeakerLoudness(); int lat = rate * 15 / 100;
            for (int k = 15 * 4 + 1; k < taps.Count && !m.Complete; k++)
            {
                int t = (int)taps[k].F + lat; if (t > res.Out.Length / 2) break;
                double fedMs = (taps[k].E - taps[k - 1].E) / Math.Max(1, taps[k].F - taps[k - 1].F);
                m.Add(SpeakerMs(res.Out, t, vol), fedMs, taps[k].Played, 0.8f, 0.25f);
            }
            float played = taps[^1].Played, b = builtIns[0].SpeakerLufs;
            Check(m.Complete && Math.Abs(played - -12f) < 0.5f && StationLevel.Verdict(m.Lufs, b, true, true, 0, 1000) == true,
                  $"level: end to end, our station after the level match plays a whole song at {m.Lufs:F2} LUFS (song {m.Reference:F2} as handed on, the level match's " +
                  $"own {played:F2}; speaker {m.OffsetDb:+0.00;-0.00} dB) vs the built-in speaker's {b:F2} LUFS over 120 s: PASS");
        }
    }
    {
        const long w30 = 48000L * 2 * 30;
        bool? V(float ours, float? builtIn, bool same = true, bool enough = true, long clipped = 0, long written = w30, bool player = false, float held = 0f) =>
            StationLevel.Verdict(ours, builtIn, enough, same, clipped, written, player, held);
        Check(V(-13.9f, -13.9f) == true && V(-14.9f, -13.9f) == true && V(-12.9f, -13.9f) == true, "level verdict: within 1 dB either way -> PASS");
        Check(V(-15.0f, -13.9f) == false && V(-12.8f, -13.9f) == false, "level verdict: more than 1 dB quieter or louder -> FAIL");
        // The Dec 14 retest (row 58): our station about 4.5-5 dB under Gold Rock. The old rule (up to 6 dB quieter) passed it.
        Check(V(-13.9f - 4.7f, -13.9f) == false, "level verdict: the Dec 14 retest's level (4.7 dB under the built-in station) -> FAIL (the old 6 dB rule passed it)");
        Check(V(-13.9f, -13.9f, enough: false) == null && V(-30f, -13.9f, enough: false) == null, "level verdict: too little music -> NO verdict (never a PASS)");
        Check(V(-13.9f, null) == null && V(-40f, null, clipped: w30) == null, "level verdict: no built-in station measured -> NO verdict (never a PASS without the comparison)");
        Check(V(-13.9f, -13.9f, same: false) == false && V(-20f, -13.9f, same: false) == false,
              "level verdict: speaker settings differ from the built-in stations -> FAIL even at the same level (row 50: the speaker copy failing is heard)");
        Check(V(-13.9f, -13.9f, clipped: w30 / 1000 + 1) == false && V(-13.9f, -13.9f, clipped: w30 / 1000) == true && V(-13.9f, -13.9f, clipped: 3) == true &&
              V(-13.9f, -13.9f, same: false, clipped: w30) == false,
              "level verdict: the mod clamping more than 0.1% of the samples written is clipping -> FAIL (also when settings differ); a few clamped samples are not");
        Check(V(-13.9f, -13.9f, written: 0) == false, "level verdict: nothing written to the buffer while the speaker played -> FAIL (our clipping can't be judged)");
        Check(!StationLevel.Clips(0, 0) && !StationLevel.Clips(0, w30) && StationLevel.Clips(5, 0),
              "level verdict: nothing clamped is no clipping; clamped samples with nothing counted as written still count");
        Check(StationLevel.RawPeak(0.8f, 0.8f) >= 0.999f && V(-13.9f, -13.9f) == true,
              "level verdict: a loud song whose raw peak reads 1.0 but that the mod didn't clamp -> PASS (the peak is reported only)");
        Check(V(-20f, -13.9f, player: true) == null && V(-13.9f, -13.9f, player: true) == null && V(-8f, -13.9f, player: true, clipped: w30) == null &&
              V(-20f, -13.9f, player: true, same: false) == false,
              "level verdict: LevelMatch off or Gain not 1.0 (the player chose the level) -> NO verdict, not FAIL (a speaker that differs still FAILs)");
        Check(V(-16.4f, -13.9f, held: 2f) == null && V(-15.5f, -13.9f, held: 0.7f) == null && V(-13.9f - 1f, -13.9f, held: 3f) == true,
              "level verdict: quieter because the limiter caps held the gain back (shortfall within the held dB + 1) -> NO verdict, never a PASS; within 1 dB -> PASS anyway");
        Check(V(-18f, -13.9f, held: 2f) == false && V(-12.5f, -13.9f, held: 3f) == false && V(-15.5f, -13.9f, held: 0f) == false,
              "level verdict: a shortfall the caps don't explain, or louder, or no cap reached -> FAIL (the 1 dB rule stands)");
        Check(SoundLevel.Peak(Block(i => i == 7 ? -0.8f : 0.1f)) == 0.8f && SoundLevel.Peak(Block(_ => float.NaN)) == 0f, "level: peak is the largest absolute sample; broken samples skipped");
    }
#endif
    {
        // The real clamp: the buffer counts what it cut off, and only that.
        var r = new AudioRingBuffer(48000 * 2);
        r.Write(Block(i => i % 100 == 0 ? 0.9f : 0.2f), 1.2f); // 0.9 x 1.2 = 1.08: 11 samples over full scale (i = 0, 100, ... 1000)
        var c = r.WriteCounts;
        r.Write(Block(_ => 0.99f), 1f);                         // loud but under full scale: not counted
        var c2 = r.WriteCounts;
        r.Clear();
        var c3 = r.WriteCounts;
        Check(c.Clipped == 11 && c.Written == 1024 && c2.Clipped == 11 && c2.Written == 2048 && c3.Clipped == 0 && c3.Written == 0 && c3.Resets == c.Resets + 1,
              $"level: the buffer counts the samples it clamps ({c.Clipped} of {c.Written}), not loud ones under full scale; the counts start again at each takeover");
    }
}

// ---- 7. focus hand-back (rows 30, 38): the focus rule, when to hand back / take over, the game window lookup ----
nint game = 100, other = 200, dialog = 300;
Check(GameWindow.Decide(true, false, game, game, game), "focus: the game is the active window -> focused");
Check(!GameWindow.Decide(true, false, other, game, other), "focus: another app is active (alt-tab from windowed / borderless) -> not focused");
Check(GameWindow.Decide(false, false, dialog, game, game), "focus: a window the game owns is active (a dialog) -> focused");
Check(!GameWindow.Decide(true, true, game, game, game), "focus: game minimised (alt-tab from exclusive full screen) -> not focused");
Check(GameWindow.Decide(true, false, IntPtr.Zero, game, IntPtr.Zero) && !GameWindow.Decide(false, false, IntPtr.Zero, game, IntPtr.Zero),
      "focus: no foreground window (a switch in progress) -> keeps the last answer");
Check(!GameWindow.Decide(true, true, IntPtr.Zero, game, IntPtr.Zero), "focus: minimised and no foreground window -> not focused");
Check(GameWindow.Decide(false, true, other, IntPtr.Zero, other), "focus: no game window found -> focused (never hands back by mistake)");

var (keep, handBack, stay, takeOver) = (FocusTracker.Step.Keep, FocusTracker.Step.HandBack, FocusTracker.Step.StayHandedBack, FocusTracker.Step.TakeOver);
var ft = new FocusTracker();
var steps = new[] { true, false, true, false, false, false, true, true }.Select(ft.Next).ToArray();
Check(steps.SequenceEqual(new[] { keep, keep, keep, keep, handBack, stay, takeOver, keep }) && !ft.HandedBack,
      "focus steps: a one-check blip changes nothing; 2 unfocused checks hand back once; the first focused check takes over once");
ft.Next(false); ft.Next(false);
bool wasHandedBack = ft.HandedBack;
ft.Reset();
Check(wasHandedBack && !ft.HandedBack && ft.Next(false) == keep, "focus steps: station off / on starts afresh (not handed back, count from 0)");
var ftStart = new FocusTracker();
ftStart.Reset(handedBack: true);
Check(ftStart.HandedBack && ftStart.Next(false) == stay && ftStart.Next(false) == stay && ftStart.Next(true) == takeOver && ftStart.Next(true) == keep,
      "focus steps: station started while the game is not focused -> starts handed back (no duck / capture), the first focused check takes over");

bool lookupThrew = false, outsideFocused = false, outsideFound = true;
try { var gw = new GameWindow(); outsideFocused = gw.IsFocused(); outsideFound = gw.Found; }
catch { lookupThrew = true; }
Check(!lookupThrew && !outsideFound && outsideFocused, "game window lookup outside the game: no error, no window, counts as focused");

[System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
[System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
[System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
[System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetClassNameW(IntPtr hwnd, [System.Runtime.InteropServices.Out] char[] buf, int max);
IntPtr fgWin = GetForegroundWindow();
if (fgWin == IntPtr.Zero) Skip("game window lookup on a real window (no foreground window)");
else
{
    // Read-only stand-in for the game: the active app's own top-level window, looked up by process id + window class.
    IntPtr top = GetAncestor(fgWin, 2 /* GA_ROOT */);
    GetWindowThreadProcessId(top, out uint fgPid);
    var clsBuf = new char[256];
    string cls = new(clsBuf, 0, Math.Max(0, GetClassNameW(top, clsBuf, clsBuf.Length)));
    var win = new GameWindow((int)fgPid, cls);
    bool focusedNow = win.IsFocused();
    if (!win.Found && !IsWindow(top)) Skip($"game window lookup on a real window ('{cls}' closed during the check)");
    else Check(win.Found, $"game window lookup finds a real window by process id + class ('{cls}')");
    if (win.Handle == top && GetForegroundWindow() == fgWin) Check(focusedNow, $"that window is the active one -> focused");
    else Skip("focus of the real window (the active window changed, or that app has several windows of that class)");
}

// ---- 8. skip watch (row 36): "ignored, the song didn't change" only for Next, and only with song info ----
Check(SpotifyMedia.WatchSkip(true, "Song", "Artist") && SpotifyMedia.WatchSkip(true, "Song", "") && SpotifyMedia.WatchSkip(true, "", "Artist"),
      "skip watch: Next with a title or an artist is watched");
Check(!SpotifyMedia.WatchSkip(false, "Song", "Artist"), "skip watch: Previous is never judged 'ignored' (many apps restart the song)");
Check(!SpotifyMedia.WatchSkip(true, "", ""), "skip watch: Next with no title and no artist is not judged (a change can't be seen)");

// ---- 9. Volume Mixer restore bookkeeping (STANDARDS 6): failed restores are kept and tried again ----
{
    var tracked = new[] { "ok", "failed", "gone" };
    var results = new Dictionary<string, bool> { ["ok"] = true, ["failed"] = false };
    var goneIds = new HashSet<string>();
    var left = SpotifySessionMuter.StillToRestore(tracked, results, gone: goneIds);
    Check(left.SetEquals(new[] { "failed" }) && goneIds.SetEquals(new[] { "gone" }),
          "restore: a failed session stays to be tried again; a restored one is done; one that closed is no longer tracked but reported as never put back");
    var goneAll = new HashSet<string>();
    Check(SpotifySessionMuter.StillToRestore(tracked, new Dictionary<string, bool>(), gone: goneAll).Count == 0 && goneAll.Count == 3,
          "restore: the app closed while turned down (no sessions left) -> nothing left to try, all three reported as never put back (not 'restored')");
    Check(SpotifySessionMuter.StillToRestore(tracked, new Dictionary<string, bool> { ["ok"] = false, ["failed"] = false, ["gone"] = false }).Count == 3,
          "restore: every restore call failed -> all kept (the recovery file stays)");
    var muter = new SpotifySessionMuter();
    Check(muter.TrackedSessions == 0 && muter.RestoreAll(), "restore: nothing ducked -> done at once (no Windows call)");

    // A session not found counts as gone only if its playback device was read in full (finding: a device that failed,
    // was unplugged or went inactive must not drop the session, delete the recovery file and log "Restored").
    const string devA = "{0.0.0.00000000}.{aaaaaaaa-0000-0000-0000-000000000001}", devB = "{0.0.0.00000000}.{bbbbbbbb-0000-0000-0000-000000000002}";
    string onA = devA + @"|\Device\HarddiskVolume3\Spotify\Spotify.exe%b{00000000-0000-0000-0000-000000000000}|1%b100";
    string onB = devB + @"|\Device\HarddiskVolume3\Spotify\Spotify.exe%b{00000000-0000-0000-0000-000000000000}|1%b100";
    const string noDevice = "pid100#3";
    var none = new Dictionary<string, bool>();
    Check(SpotifySessionMuter.EndpointOf(onA) == devA && SpotifySessionMuter.EndpointOf(noDevice) == null && SpotifySessionMuter.EndpointOf("x|y") == null,
          "restore: the playback device is read from a session id (none for an id that doesn't name one)");
    var readA = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { devA.ToUpperInvariant() };
    Check(SpotifySessionMuter.StillToRestore(new[] { onA, onB, noDevice }, none, allEndpointsRead: false, readA).SetEquals(new[] { onB, noDevice }),
          "restore: device B failed to list its sessions -> its session and one naming no device stay tracked; device A was read -> its session is gone");
    Check(SpotifySessionMuter.StillToRestore(new[] { onA, onB }, none, allEndpointsRead: true, readA).SetEquals(new[] { onB }),
          "restore: device B unplugged / no longer active (not listed at all) -> its session stays tracked");
    var readAB = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { devA, devB };
    Check(SpotifySessionMuter.StillToRestore(new[] { onA, onB, noDevice }, none, allEndpointsRead: true, readAB).Count == 0,
          "restore: every device read in full and the sessions are not there (app closed) -> all done");
    Check(SpotifySessionMuter.StillToRestore(new[] { onA, onB }, new Dictionary<string, bool> { [onA] = true, [onB] = false }, allEndpointsRead: false, readA).SetEquals(new[] { onB }),
          "restore: found sessions follow their restore result whatever the devices did");
}

// ---- 10. recovery file decisions (RecoveryPlan; format "volume|app" unchanged): deleted only when the level is known to be back ----
{
    RecoveryPlan.Plan D(string? file, bool running, int back, bool allRead, int gone = 0, int stillDown = 0, string? ducking = null) =>
        RecoveryPlan.Decide(new RecoveryPlan.Situation(file, running, back, allRead, gone, stillDown, ducking));
    var (keepF, deleteF, writeF) = (RecoveryPlan.FileStep.Keep, RecoveryPlan.FileStep.Delete, RecoveryPlan.FileStep.Write);
    var p1 = D("brave", running: true, back: 0, allRead: true);
    Check(p1.File == keepF && !p1.SaysRestored, "recovery: app running but no audio session set (reboot, Brave open, nothing playing yet) -> file kept, no 'restored'");
    var p2 = D("brave", running: true, back: 2, allRead: false);
    Check(p2.File == keepF && !p2.SaysRestored, "recovery: a playback device could not be read -> file kept, no 'restored'");
    var p3 = D("brave", running: false, back: 0, allRead: false);
    Check(p3.File == keepF && !p3.SaysRestored && !p3.SaysClosedWhileDown, "recovery: app not running -> file kept, tried again later");
    var p4 = D("brave", running: true, back: 0, allRead: true, stillDown: 1, ducking: "Spotify");
    Check(p4.File == writeF && p4.WarnFileApp, "recovery: the file names another app that is not back -> warn the player once, write the file for the app ducked now");
    var p4b = D("Spotify", running: true, back: 0, allRead: true, stillDown: 1, ducking: "spotify");
    Check(p4b.File == writeF && !p4b.WarnFileApp, "recovery: the file names the app ducked now -> rewritten, no warning");
    var p4c = D(null, running: false, back: 0, allRead: true, ducking: "Spotify");
    Check(p4c.File == writeF && !p4c.WarnFileApp, "recovery: no file -> written for the app ducked now, no warning");
    var p5 = D("brave", running: false, back: 0, allRead: true, gone: 3);
    Check(p5.File == keepF && !p5.SaysRestored && p5.SaysClosedWhileDown, "recovery: app closed while turned down -> file kept, 'closed while turned down' instead of 'Restored'");
    var p5b = D("brave", running: true, back: 1, allRead: true, gone: 1);
    Check(p5b.File == keepF && !p5b.SaysRestored && !p5b.SaysClosedWhileDown, "recovery: a session closed while turned down (audio restarted, app still runs) -> file kept, put back by the recovery pass");
    var p6 = D("brave", running: true, back: 2, allRead: true);
    Check(p6.File == deleteF && p6.SaysRestored, "recovery: sessions back and every playback device read -> file deleted, 'restored'");
    var p7 = D(null, running: false, back: 0, allRead: true);
    Check(p7.File == keepF && !p7.SaysRestored, "recovery: no file -> nothing to do");
    var p8 = D("brave", running: true, back: 1, allRead: true, stillDown: 1);
    Check(p8.File == keepF && !p8.SaysRestored, "recovery: a session back but another still turned down (restore tried again), no app ducked -> file kept, no 'restored'");
    var p9 = D("brave", running: true, back: 2, allRead: true, ducking: "Spotify");
    Check(p9.File == writeF && !p9.WarnFileApp, "recovery: the file names another app that is back while Spotify is ducked -> rewritten for Spotify, no warning");

    // A playback device that can't be read keeps AllRead false for good: 3 passes in a row with the app's readable
    // sessions all back (nothing set, nothing failed) count as back; any other pass starts the count again.
    int Steady(params (int Set, int Back, int Failed)[] passes) { int n = 0; foreach (var x in passes) n = RecoveryPlan.SteadyPasses(n, x.Set, x.Back, x.Failed); return n; }
    int need = RecoveryPlan.SteadyPassesForBack;
    Check(need == 3 && Steady((0, 1, 0), (0, 1, 0)) < need && Steady((0, 1, 0), (0, 1, 0), (0, 2, 0)) >= need,
          "recovery 3-pass rule: 2 passes reading back are not enough, the 3rd in a row counts as back");
    Check(Steady((0, 1, 0), (0, 1, 0), (0, 1, 1)) == 0 && Steady((0, 1, 0), (0, 1, 0), (1, 1, 0)) == 0 && Steady((0, 1, 0), (0, 1, 0), (0, 0, 0)) == 0 &&
          Steady((0, 1, 0), (1, 0, 0), (0, 1, 0), (0, 1, 0)) == 2,
          "recovery 3-pass rule: a pass that failed, set a level or read no session starts the count again");
    var p10 = D("brave", running: true, back: 1, allRead: Steady((0, 1, 0), (0, 1, 0), (0, 1, 0)) >= need);
    Check(p10.File == deleteF, "recovery 3-pass rule: a device never read, the app read back 3 times in a row -> file deleted (not kept and retried all run)");

    // B1 guard: a level that already reads as turned down is never remembered as the app's own.
    const float duck = 0.0001f;
    Check(RecoveryPlan.OriginalFor(0.8f, duck, null, null) == 0.8f, "duck guard: a normal level is remembered as it is");
    Check(RecoveryPlan.OriginalFor(duck, duck, 0.6f, 0.9f) == 0.6f, "duck guard: a session already at -80 dB takes the level of the app's other turned-down session first");
    Check(RecoveryPlan.OriginalFor(duck, duck, null, 0.9f) == 0.9f, "duck guard: ... then the recovery file's level (it names this app)");
    Check(RecoveryPlan.OriginalFor(duck, duck, null, null) == 1f && RecoveryPlan.OriginalFor(duck * 1.4f, duck, duck, duck) == 1f,
          "duck guard: ... else 100% (never -80 dB, also when the other levels read turned down)");
    Check(RecoveryPlan.OriginalFor(0f, duck, null, 0.9f) == 0f && RecoveryPlan.OriginalFor(0.01f, duck, null, 0.9f) == 0.01f,
          "duck guard: the player's own 0% / 1% (Volume Mixer slider) is kept");
    Check(SpotifySessionMuter.IsSyntheticId("pid100#3") && !SpotifySessionMuter.IsSyntheticId(@"{0.0.0.00000000}.{a}|\Device\x.exe%b{0}|1%b100"),
          "duck: a session whose instance id can't be read is recognised (never ducked: it could not be found again to be put back)");

    // "Turned down" = at most 1.5 x the highest DuckLevel (0.001, -60 dB), whatever DuckLevel is now: a level left by a run
    // with another DuckLevel still reads turned down (review 5).
    float d1 = 0.0001f, d3 = 0.001f, low = 0.00001f;
    float edge1 = d1 * 1.5f, edge3 = d3 * 1.5f;
    Check(RecoveryPlan.ReadsDucked(d1, d1) && RecoveryPlan.ReadsDucked(edge1, d1) && RecoveryPlan.ReadsDucked(d3, d1) && RecoveryPlan.ReadsDucked(edge3, d1) &&
          !RecoveryPlan.ReadsDucked(MathF.BitIncrement(edge3), d1) && !RecoveryPlan.ReadsDucked(0.01f, d1) && !RecoveryPlan.ReadsDucked(0f, d1),
          "duck level 0.0001: a level left by a run with DuckLevel 0.001 still reads turned down (up to 0.0015); 1% and 0 are the player's");
    Check(RecoveryPlan.ReadsDucked(d3, d3) && RecoveryPlan.ReadsDucked(edge3, d3) && !RecoveryPlan.ReadsDucked(MathF.BitIncrement(edge3), d3) && !RecoveryPlan.ReadsDucked(0.01f, d3),
          "duck level 0.001: a session left at 0.001 reads turned down (put back after a crash, not 'already back'); 1.5x is the edge; 1% is the player's");
    Check(RecoveryPlan.ReadsDucked(low, low) && RecoveryPlan.ReadsDucked(d1, low) && RecoveryPlan.ReadsDucked(d3, low) && !RecoveryPlan.ReadsDucked(MathF.BitIncrement(edge3), low),
          "duck level 0.00001: sessions left at 0.0001 or 0.001 by other runs still read turned down");
    Check(RecoveryPlan.OriginalFor(d3, d1, null, 0.8f) == 0.8f,
          "duck guard at the default duck level: a session left at 0.001 by another run is never remembered as the app's own level");
    Check(RecoveryPlan.OriginalFor(d3, d3, null, 0.9f) == 0.9f && RecoveryPlan.OriginalFor(d3, d3, null, d3) == 1f && RecoveryPlan.OriginalFor(0.01f, d3, null, 0.9f) == 0.01f,
          "duck guard at duck level 0.001: a session at 0.001 is never remembered as the app's own level; 1% is");
    Check(RecoveryPlan.ClampDuckLevel(0.5f) == d3 && RecoveryPlan.ClampDuckLevel(d1) == d1 && RecoveryPlan.ClampDuckLevel(d3) == d3 &&
          RecoveryPlan.ClampDuckLevel(0f) == 0.000001f && RecoveryPlan.ClampDuckLevel(float.NaN) == RecoveryPlan.DefaultDuckLevel,
          "duck level setting: kept up to 0.001 (-60 dB), larger values use 0.001, not a number uses 0.0001");
}

// ---- 11. engine start order: DuckLevel and the app name are set before crash recovery runs ----
// The file names a program that is not running: recovery finds no audio session, so no Volume Mixer level is read or changed.
{
    string dir = Path.Combine(Path.GetTempPath(), $"SpotifyRadioOfflineChecks-{Environment.ProcessId}");
    Directory.CreateDirectory(dir);
    string file = Path.Combine(dir, "SpotifyRadio.restore-volume.txt");
    const string fileText = "0.8|SpotifyRadioCheckNoSuchApp";
    File.WriteAllText(file, fileText);
    var lines = new List<string>();
    var eng = new SpotifyAudioEngine(file, m => { lock (lines) lines.Add(m); });
    eng.DuckLevel = 0.5f;
    Check(eng.DuckLevel == 0.001f, "engine: DuckLevel 0.5 is used as 0.001 (-60 dB)");
    Thread.Sleep(600);
    int early; lock (lines) early = lines.Count;
    eng.AppName = _ => "Check App";
    eng.Start();
    bool named = false;
    for (int i = 0; i < 30 && !named; i++) { Thread.Sleep(100); lock (lines) named = lines.Any(l => l.StartsWith("Previous session ended without restoring Check App's volume", StringComparison.Ordinal)); }
    Check(early == 0 && named, "engine: crash recovery waits for Start (runs with the settings and app name set before it)");
    eng.Dispose();
    Check(File.Exists(file) && File.ReadAllText(file) == fileText, "engine: a file whose app is not running is kept as it is (format \"volume|app\" unchanged)");
    try { Directory.Delete(dir, true); } catch { /* temp folder */ }
}

// ---- 11b. jitter buffer start-up (row 49): no underrun / drift skip right after takeover, the FIRST one of a game run too; learned burst kept ----
// Fake clock + ramp samples, so the result is the same every run. Capture writes 10 ms blocks (48 kHz stereo);
// Unity's first read is a burst of 4 x 100 ms back-to-back (the 400 ms max burst of the 1.1.0 test log), then steady 20 ms reads.
// Unity starts reading when 220 ms is queued.
{
    const int rate = 48000, blk = rate * 2 / 100;
    (long under, long drift, bool ramp, long played) Takeover(AudioRingBuffer ring, int ms = 3000)
    {
        long now = 0; ring.Clock = () => now;
        long wrote = 0; float last = 0; bool ok = true; long played = 0;
        var blockBuf = new float[blk];
        void ReadMs(int n)
        {
            var dst = new float[rate * 2 * n / 1000];
            ring.Read(dst);
            foreach (var v in dst) { if (v == 0f) continue; if (v <= last) ok = false; last = v; played++; }
        }
        for (int t = 0; t < ms; t += 10)
        {
            now = (long)t * Stopwatch.Frequency / 1000;
            for (int i = 0; i < blk; i++) blockBuf[i] = (float)(++wrote) / 16777216f;
            ring.Write(blockBuf, 1f);
            if (t < 220) continue;
            if (t == 220) { for (int k = 0; k < 4; k++) ReadMs(100); }
            else if (t % 20 == 0) ReadMs(20);
        }
        return (ring.Underruns, ring.Overruns, ok, played);
    }
    var fresh = new AudioRingBuffer(48000 * 2 * 2); // 2 s, seeded with the start-up cushion (as in the mod)
    int seeded = fresh.TargetSamples;
    var first = Takeover(fresh);
    var unseeded = new AudioRingBuffer(48000 * 2 * 2, seedStartupCushion: false); // the 1.1.0 start-up: nothing learned, 150 ms
    int unseededTarget = unseeded.TargetSamples;
    var oldStyle = Takeover(unseeded);
    // The cushion a takeover starts with: max(start-up cushion, largest burst + 25% + 40 ms), within [150 ms, 1000 ms] (48 kHz stereo = 96 samples a ms).
    int BurstStart(AudioRingBuffer r) => Math.Clamp(Math.Max(AudioRingBuffer.StartupCushionMs * 96, r.MaxBurstSamples + r.MaxBurstSamples / 4 + 40 * 96), 150 * 96, 96000) / 2 * 2;
    int firstBurst = fresh.MaxBurstSamples;
    fresh.Clear();
    int learned = fresh.TargetSamples;
    var second = Takeover(fresh);
    Check(first.ramp && second.ramp && first.played > 0 && second.played > 0, "jitter buffer: only silence or new audio comes out, never repeated samples (ramp stays rising)");
    Check(firstBurst >= 400 * 96 && learned == BurstStart(fresh) && learned > AudioRingBuffer.StartupCushionMs * 96,
          $"jitter buffer: Clear() keeps the cushion learned from the largest burst ({fresh.MaxBurstSamples / 96} ms burst -> {learned / 96} ms cushion)");
    {
        // Several underruns in one takeover raise its cushion by 50 ms each; the next takeover starts at the burst-derived cushion, not the inflated one.
        var u = new AudioRingBuffer(48000 * 2 * 2);
        Takeover(u);
        long t = 10_000; u.Clock = () => t * Stopwatch.Frequency / 1000;
        var piece = new float[96 * 20];
        for (int k = 0; k < 4; k++)
        {
            long before = u.Underruns;
            u.Write(new float[u.TargetSamples], 1f);
            for (int g = 0; g < 1000 && u.Underruns == before; g++) { t += 100; u.Read(piece); } // 20 ms reads, 100 ms apart: no new burst
        }
        int inflated = u.TargetSamples, burstStart = BurstStart(u);
        u.Clear();
        int next = u.TargetSamples;
        Check(u.Underruns == 0 && inflated >= burstStart + 4 * 50 * 96 - 96 && next == burstStart,
              $"jitter buffer: after 4 underruns (cushion {inflated / 96} ms) the next takeover starts at the burst-derived {next / 96} ms ({u.MaxBurstSamples / 96} ms burst + 25% + 40 ms), not the inflated one");
        Takeover(u); u.Configure(48000, 2, 150, 200);
        Check(u.TargetSamples == BurstStart(u), "jitter buffer: Configure with the same format also restarts at the burst-derived cushion");
    }
    Check(seeded == AudioRingBuffer.StartupCushionMs * 96 && unseededTarget == 150 * 96,
          $"jitter buffer: a fresh buffer starts with the {AudioRingBuffer.StartupCushionMs} ms start-up cushion (400 ms burst + 25% + 40 ms); unseeded it would be 150 ms");
    Check(oldStyle.under > 0, $"jitter buffer: the unseeded 1.1.0 start-up underruns on Unity's first burst ({oldStyle.under} underruns, {oldStyle.drift} drift skips: the hitch this check must catch)");
    Check(first.under == 0 && first.drift == 0, $"jitter buffer: 1st takeover of a game run (seeded): {first.under} underruns, {first.drift} drift skips");
    Check(second.under == 0 && second.drift == 0, $"jitter buffer: 2nd takeover (after Clear) starts with the learned cushion: {second.under} underruns, {second.drift} drift skips");
    var ring3 = new AudioRingBuffer(48000 * 2 * 2);
    Takeover(ring3); ring3.Configure(48000, 2, 150, 200);
    Check(ring3.TargetSamples >= AudioRingBuffer.StartupCushionMs * 96 && ring3.MaxBurstSamples > 0, "jitter buffer: Configure with the same format keeps the learned cushion and burst");
    ring3.Configure(44100, 2, 150, 200);
    Check(ring3.TargetSamples == 44100 * 2 * AudioRingBuffer.StartupCushionMs / 1000 && ring3.MaxBurstSamples == 0,
          $"jitter buffer: a different sample rate starts fresh (nothing learned, the {AudioRingBuffer.StartupCushionMs} ms start-up cushion)");
}

// ---- 12. Custom Radio Filter (row 52): RadioFilter On / Off force it; anything else follows the game's option, else the
//          group the game gave the radio speaker, else the filter (1.0) ----
{
    string[] forceOn = { "On", "on", "ON", " On ", "\ton" };
    string[] forceOff = { "Off", "off", "OFF", " off " };
    string?[] followGame = { "Game", "game", " GAME ", "", "   ", null, "Yes", "true", "1", "On1", "O n", "Of" };
    bool?[] opts = { true, false, null };
    bool?[] snaps = { true, false, null };
    string Txt(bool? b) => b == true ? "on" : b == false ? "off" : "unknown";
    string Q(string? v) => v == null ? "null" : $"\"{v}\"";
    int n = 0, wrong = 0;
    var wrongList = new List<string>();
    foreach (var opt in opts)
        foreach (var snap in snaps)
        {
            foreach (var v in forceOn) { n++; if (!Config.FilterOn(v, opt, snap)) { wrong++; wrongList.Add($"{Q(v)} option {Txt(opt)} snapshot {Txt(snap)}"); } }
            foreach (var v in forceOff) { n++; if (Config.FilterOn(v, opt, snap)) { wrong++; wrongList.Add($"{Q(v)} option {Txt(opt)} snapshot {Txt(snap)}"); } }
            bool want = opt ?? snap ?? true;
            foreach (var v in followGame) { n++; if (Config.FilterOn(v, opt, snap) != want) { wrong++; wrongList.Add($"{Q(v)} option {Txt(opt)} snapshot {Txt(snap)}"); } }
        }
    Check(wrong == 0, $"radio filter: {n} cases (On / Off in any case and spacing, Game / empty / junk x option on / off / unreadable x speaker group filtered / plain / unknown) " +
                      $"give the rule{(wrong > 0 ? $"; wrong: {string.Join(", ", wrongList.Take(5))}" : "")}");
    Check(forceOn.All(v => opts.All(o => snaps.All(s => Config.FilterOn(v, o, s)))), "radio filter: On (any case, spaces) is always the filter, whatever the game's option");
    Check(forceOff.All(v => opts.All(o => snaps.All(s => !Config.FilterOn(v, o, s)))), "radio filter: Off (any case, spaces) is never the filter, whatever the game's option");
    Check(Config.FilterOn("Game", true, false) && !Config.FilterOn("Game", false, true), "radio filter: Game follows the game's option when it can be read (the speaker's group doesn't count then)");
    Check(Config.FilterOn("Game", null, true) && !Config.FilterOn("Game", null, false), "radio filter: Game with the option unreadable follows the group the game gave the speaker");
    Check(Config.FilterOn("Game", null, null), "radio filter: Game with option and group both unknown -> the filter (1.0 behaviour)");
    Check(!Config.FilterOn("junk", false, null) && Config.FilterOn(null, true, null) && !Config.FilterOn("", false, true), "radio filter: junk / empty / missing values are treated as Game");

    // Release: the game's group for its radio speaker (the takeover group unless the game's setting changed meanwhile).
    var R = Config.ReleaseGroupFiltered;
    Check(R(false, true) == true && R(true, false) == false, "radio filter release: the game's setting changed while our station played -> the game's group for the new setting");
    Check(R(true, true) == null && R(false, false) == null, "radio filter release: the game's setting unchanged -> the group it had at takeover");
    Check(R(null, true) == null && R(true, null) == null && R(null, null) == null, "radio filter release: the setting unreadable at takeover or now -> the group it had at takeover");
}

#if SELFTESTS
// ---- 12b. Custom Radio Filter heard at the listener (SELFTEST radio-filter-on / -off / -switch, row 52): band math on synthetic spectra ----
{
    // A spectrum as AudioListener.GetSpectrumData gives it: 1024 magnitudes, bin i at i x rate / 2 / 1024 Hz.
    float[] Spec(int rate, Func<double, double> mag) { var a = new float[1024]; for (int i = 0; i < a.Length; i++) a[i] = (float)mag(i * rate / 2.0 / a.Length); return a; }
    double Pink(double f) => f < 20 ? 0 : 0.02 / Math.Sqrt(f / 1000.0);                        // music-like: power falls 3 dB per octave
    double Radio(double f) => Pink(f) * (f > 2390 ? Math.Pow(2390 / f, 4) : 1) * (f < 1100 ? Math.Pow(f / 1100, 2) : 1); // the game's AM-radio filter
    bool BandOk(int rate, float lo, float hi, int wantFirst, int wantLast)
    {
        if (!FilterCheck.BandBins(rate, 1024, lo, hi, out int f, out int l) || f != wantFirst || l != wantLast) return false;
        double w = rate / 2.0 / 1024;
        return f * w >= lo && (f - 1) * w < lo && l * w < hi && (l + 1) * w >= hi;
    }
    Check(BandOk(48000, FilterCheck.MidLoHz, FilterCheck.MidHiHz, 47, 102) && BandOk(48000, FilterCheck.HighLoHz, FilterCheck.HighHiHz, 171, 426),
          "radio filter heard: band edges at 48 kHz (mid bins 47-102 = 1101.6-2390.6 Hz, high bins 171-426 = 4007.8-9984.4 Hz)");
    Check(BandOk(44100, FilterCheck.MidLoHz, FilterCheck.MidHiHz, 52, 111) && BandOk(44100, FilterCheck.HighLoHz, FilterCheck.HighHiHz, 186, 464),
          "radio filter heard: band edges at 44.1 kHz (mid bins 52-111, high bins 186-464)");
    float? flat48 = FilterCheck.HighToMidDb(Spec(48000, _ => 0.01), 48000);
    Check(flat48 is float fl && Math.Abs(fl - 10f * MathF.Log10(256f / 56f)) < 0.01f, $"radio filter heard: flat spectrum at 48 kHz -> high / mid = bin-count ratio ({flat48:0.00} dB)");
    foreach (int rate in new[] { 44100, 48000 })
    {
        float? music = FilterCheck.HighToMidDb(Spec(rate, Pink), rate), radio = FilterCheck.HighToMidDb(Spec(rate, Radio), rate);
        Check(music is float m && radio is float r && m > -10f && r < m - 20f,
              $"radio filter heard at {rate} Hz: plain music {music:0.0} dB, the same music through an AM-radio filter {radio:0.0} dB (the high band drops far more than 6 dB)");
    }
    Check(FilterCheck.HighToMidDb(new float[1024], 48000) == null && FilterCheck.HighToMidDb(Spec(48000, _ => 1e-7), 48000) == null &&
          FilterCheck.HighToMidDb(Spec(48000, _ => double.NaN), 48000) == null, "radio filter heard: silence / a near-silent or broken listener -> no reading");
    Check(FilterCheck.HighToMidDb(Spec(8000, Pink), 8000) == null, "radio filter heard: a sample rate with no 4-10 kHz band (8 kHz) -> no reading");
    Check(FilterCheck.HighToMidDb(Spec(48000, f => f >= 4000 ? 0 : 0.01), 48000) == FilterCheck.FloorDb, "radio filter heard: a high band of exactly zero reads the floor (-100 dB), not -infinity");

    var J = FilterCheck.Judge;
    Check(J(true, -14.2f, -31.5f) == FilterCheck.Verdict.Pass && J(false, -31.5f, -14.2f) == FilterCheck.Verdict.Pass, "radio filter switch: Off -> On falls 17 dB, On -> Off rises 17 dB -> PASS");
    Check(J(true, -20f, -26f) == FilterCheck.Verdict.Pass && J(true, -20f, -25.9f) == FilterCheck.Verdict.NoVerdict, "radio filter switch: exactly 6 dB the expected way passes, 5.9 dB is no verdict");
    Check(J(true, -31.5f, -14.2f) == FilterCheck.Verdict.Fail && J(false, -14f, -21f) == FilterCheck.Verdict.Fail, "radio filter switch: 6 dB or more the wrong way -> FAIL");
    Check(J(true, -20f, -21f) == FilterCheck.Verdict.NoVerdict && J(false, -20f, -18f) == FilterCheck.Verdict.NoVerdict && J(true, -20f, -20f) == FilterCheck.Verdict.NoVerdict,
          "radio filter switch: a change under 6 dB either way (song change, game noise, listener without mixer effects) -> no verdict, never PASS");
    Check(J(true, float.NaN, -30f) == FilterCheck.Verdict.NoVerdict && J(false, -30f, float.NaN) == FilterCheck.Verdict.NoVerdict, "radio filter switch: no 'before' or no 'after' average -> no verdict");

    var P = FilterCheck.Verdict.Pass; var N = FilterCheck.Verdict.NoVerdict;

    // The sound is judged only at a switch (before vs after, the same song): a dark or lo-fi song must still move 6 dB+ through
    // the game's filter, and the same dark song with no filter change must give no verdict (no absolute dB rule: row 52 round 3).
    // The game's Music_CustomRadio group: low-pass 2390 Hz and high-pass 1100 Hz, Unity's 2-pole filters (-12 dB/oct), checked
    // at Butterworth Q 0.707 and Unity's default resonance 1.
    double Lp2(double f, double fc, double q) { double x = f / fc; return 1 / Math.Sqrt((1 - x * x) * (1 - x * x) + x * x / (q * q)); }
    double Hp2(double f, double fc, double q) => Lp2(f, fc, q) * (f / fc) * (f / fc);
    double Dark(double f) => f < 20 ? 0 : f < 1000 ? 0.02 : 0.02 * Math.Pow(f / 1000.0, -2.5);  // a very dark song: f^-2.5 above 1 kHz
    double LoFi(double f) => Pink(f) * Lp2(f, 5000, 0.7071);                                      // a lo-fi song: low-passed at 5 kHz
    foreach (int rate in new[] { 44100, 48000 })
    {
        foreach (var (name, song) in new (string, Func<double, double>)[] { ("dark (f^-2.5)", Dark), ("lo-fi (low-passed at 5 kHz)", LoFi) })
        {
            float? plain = FilterCheck.HighToMidDb(Spec(rate, song), rate);
            foreach (double q in new[] { 0.7071, 1.0 })
            {
                float? am = FilterCheck.HighToMidDb(Spec(rate, f => song(f) * Lp2(f, 2390, q) * Hp2(f, 1100, q)), rate);
                Check(plain is float p0 && am is float a && J(true, p0, a) == P && J(false, a, p0) == P,
                      $"radio filter switch at {rate} Hz, Q {q:0.##}: a {name} song {plain:0.0} dB <-> through the game's filter {am:0.0} dB " +
                      $"(moves {(plain ?? 0) - (am ?? 0):0.0} dB) -> PASS both ways");
            }
            Check(plain is float pl && J(true, pl, pl) == N && J(false, pl, pl) == N,
                  $"radio filter switch at {rate} Hz: the {name} song ({plain:0.0} dB) with no filter change -> no verdict for On and Off (a song's own sound is not the filter)");
        }
    }

    // The game's Music / Master volume (Preferences: 0-1 or 0-100): reads count only when both are at least 10%.
    var VF = FilterCheck.VolumeFraction; var LE = FilterCheck.LoudEnough;
    Check(Math.Abs(VF(0.5f) - 0.5f) < 1e-6f && Math.Abs(VF(1f) - 1f) < 1e-6f && Math.Abs(VF(50f) - 0.5f) < 1e-6f && Math.Abs(VF(100f) - 1f) < 1e-6f &&
          VF(0f) == 0f && VF(-3f) == 0f && VF(float.NaN) == 0f && VF(float.PositiveInfinity) == 0f,
          "radio filter volume: 0-1 stays, 0-100 is read as percent (50 -> 0.5, 100 -> 1), negative / NaN / infinite -> 0");
    Check(LE(0.1f, 0.1f) && LE(10f, 10f) && LE(1f, 80f) && LE(0.5f, 1f) && !LE(0.09f, 1f) && !LE(1f, 0.09f) && !LE(9f, 100f) && !LE(100f, 9.9f) && !LE(0f, 1f) && !LE(float.NaN, 1f),
          $"radio filter volume: reads count only with Music and Master both at least {FilterCheck.MinVolume * 100:0}% (either scale); 9% / 0 / unreadable -> no reads");

    var w = new BandAverage(FilterCheck.Reads);
    Check(float.IsNaN(w.Average) && w.Count == 0 && !w.Full, "radio filter window: empty -> no average");
    for (int i = 0; i < 20; i++) w.Add(i < 8 ? -40f : -10f); // 8 old reads, then 12 new ones: the window keeps the last 12
    Check(w.Full && w.Count == FilterCheck.Reads && Math.Abs(w.Average - -10f) < 0.001f, "radio filter window: rolling, keeps only the last 3 s (12 reads)");
    w.Add(float.NaN); w.Add(float.PositiveInfinity);
    Check(Math.Abs(w.Average - -10f) < 0.001f, "radio filter window: broken readings are ignored");
    w.Reset();
    for (int i = 0; i < 5; i++) w.Add(-20f + i);
    Check(w.Count == 5 && !w.Full && Math.Abs(w.Average - -18f) < 0.001f, "radio filter window: reset, then a partial window averages only what it has");

    // End to end: 3 s of plain music, the switch, 3 s of the filtered music -> PASS; music both sides (listener not showing the mixer) -> no verdict.
    var before = new BandAverage(FilterCheck.Reads); var after = new BandAverage(FilterCheck.Reads);
    for (int i = 0; i < FilterCheck.Reads; i++)
    {
        float k = (float)(0.6 + 0.8 * rng.NextDouble()); // loudness varies read to read: the ratio doesn't
        before.Add(FilterCheck.HighToMidDb(Spec(48000, f => k * Pink(f)), 48000) ?? float.NaN);
        after.Add(FilterCheck.HighToMidDb(Spec(48000, f => k * Radio(f)), 48000) ?? float.NaN);
    }
    Check(before.Full && after.Full && J(true, before.Average, after.Average) == FilterCheck.Verdict.Pass && J(false, after.Average, before.Average) == FilterCheck.Verdict.Pass,
          $"radio filter switch end to end: plain {before.Average:0.0} dB <-> filtered {after.Average:0.0} dB -> PASS both ways");
    Check(J(true, before.Average, before.Average) == FilterCheck.Verdict.NoVerdict, "radio filter switch end to end: the listener sounds the same before and after -> no verdict");

    // Song-independent measure (row 52 round 4): each read is the listener's high / mid MINUS our speaker's (the song before the
    // mixer), so a song change across the switch can't fake or hide the filter.
    var ME = FilterCheck.MixerEffectDb;
    Check(ME(-12f, -10f) is float me && Math.Abs(me - -2f) < 1e-6f && ME(null, -10f) == null && ME(-12f, null) == null &&
          ME(float.NaN, -10f) == null && ME(-12f, float.PositiveInfinity) == null,
          "radio filter mixer effect: listener minus speaker; no valid ratio on either side (silent / NaN) -> the read is skipped");
    double Bright(double f) => f < 20 ? 0 : 0.02 * Math.Pow(f / 1000.0, -0.2);                 // a bright song: almost flat
    double Filt(double f) => Lp2(f, 2390, 0.7071) * Hp2(f, 1100, 0.7071);                       // the game's Music_CustomRadio group
    // One switch's windows: 12 reads of (listener, speaker) before and after, the song and filter given for each side.
    (float before, float after) Switch(Func<double, double> songBefore, bool filterBefore, Func<double, double> songAfter, bool filterAfter, bool listenerShowsMixer = true)
    {
        var b = new MixReadings(FilterCheck.Reads); var a = new MixReadings(FilterCheck.Reads);
        for (int i = 0; i < FilterCheck.Reads; i++)
        {
            float k = (float)(0.6 + 0.8 * rng.NextDouble());
            float? Ratio(Func<double, double> song, bool filtered) => FilterCheck.HighToMidDb(Spec(48000, f => k * song(f) * (filtered ? Filt(f) : 1)), 48000);
            b.Add(Ratio(songBefore, filterBefore && listenerShowsMixer), Ratio(songBefore, false));
            a.Add(Ratio(songAfter, filterAfter && listenerShowsMixer), Ratio(songAfter, false));
        }
        return b.Full && a.Full && b.Listener.Full && a.Speaker.Full ? (b.Difference.Average, a.Difference.Average) : (float.NaN, float.NaN);
    }
    var (sb1, sa1) = Switch(Bright, false, Dark, true);  // Off -> On, bright song before, dark song after
    var (sb2, sa2) = Switch(Dark, true, Bright, false);  // On -> Off, dark song before, bright song after
    var (sb3, sa3) = Switch(Bright, true, Dark, false);  // On -> Off, bright song before, dark song after (the listener alone would fall)
    Check(J(true, sb1, sa1) == P && J(false, sb2, sa2) == P && J(false, sb3, sa3) == P,
          $"radio filter mixer effect: a song change across the switch still PASSes (Off->On bright->dark {sb1:0.0} -> {sa1:0.0} dB, " +
          $"On->Off dark->bright {sb2:0.0} -> {sa2:0.0} dB, On->Off bright->dark {sb3:0.0} -> {sa3:0.0} dB)");
    float? rawBefore = FilterCheck.HighToMidDb(Spec(48000, f => Bright(f) * Filt(f)), 48000), rawAfter = FilterCheck.HighToMidDb(Spec(48000, Dark), 48000);
    Check(rawBefore is float rb && rawAfter is float ra && J(false, rb, ra) == FilterCheck.Verdict.Fail,
          $"radio filter mixer effect: (why) the listener alone, On->Off with bright->dark, moves {(rawAfter ?? 0) - (rawBefore ?? 0):+0.0;-0.0} dB, the wrong way: the song change alone would give a false FAIL");
    var (nb1, na1) = Switch(Bright, false, Dark, false); var (nb2, na2) = Switch(Bright, true, Dark, true); var (nb3, na3) = Switch(Dark, true, Pink, true);
    Check(J(true, nb1, na1) == N && J(false, nb1, na1) == N && J(true, nb2, na2) == N && J(false, nb2, na2) == N && J(true, nb3, na3) == N && J(false, nb3, na3) == N,
          $"radio filter mixer effect: a song change with NO filter change -> no verdict either way (filter Off {nb1:0.0} -> {na1:0.0} dB, " +
          $"filter On bright->dark {nb2:0.0} -> {na2:0.0} dB, dark->pink {nb3:0.0} -> {na3:0.0} dB)");
    var (lb, la) = Switch(Bright, false, Dark, true, listenerShowsMixer: false);
    Check(Math.Abs(lb) < 0.01f && Math.Abs(la) < 0.01f && J(true, lb, la) == N && J(false, lb, la) == N,
          "radio filter mixer effect: a listener that doesn't show the mixer (listener == speaker) -> 0 dB both sides -> no verdict, never PASS");
    var mr = new MixReadings(FilterCheck.Reads);
    Check(!mr.Add(-10f, null) && !mr.Add(null, -10f) && mr.Add(-12f, -10f) && mr.Count == 1 && mr.Listener.Count == 1 && mr.Speaker.Count == 1 &&
          Math.Abs(mr.Difference.Average - -2f) < 1e-6f,
          "radio filter mixer effect: a read missing either side adds to none of the three averages (they stay in step)");

    // Same conditions before and after (cheap guards): the game's volume, the song, a stale before -> no verdict with the reason.
    var SC = FilterCheck.SameConditions;
    Check(SC(3f, 0.5f, 0.8f, 0.52f, 0.78f, "Song", "Band", "Song", "Band") == null,
          "radio filter conditions: same song, volume within 2 points, before 3 s old -> judged");
    Check(SC(3f, 0.5f, 0.8f, 0.53f, 0.8f, null, null, null, null) is string v1 && v1.Contains("Music volume 50% -> 53%") &&
          SC(3f, 0.5f, 0.8f, 0.5f, 0.7f, null, null, null, null) is string v2 && v2.Contains("Master volume 80% -> 70%") &&
          SC(3f, 0.5f, 0.8f, float.NaN, 0.8f, null, null, null, null) != null,
          "radio filter conditions: Music or Master volume moved more than 2 points (or unreadable) -> no verdict, naming it");
    Check(SC(3f, 0.5f, 0.8f, 0.5f, 0.8f, "Song A", "Band", "Song B", "Band") is string s1 && s1.Contains("song changed") &&
          SC(3f, 0.5f, 0.8f, 0.5f, 0.8f, "Song", "Band A", "Song", "Band B") != null,
          "radio filter conditions: the title or artist changed -> no verdict");
    Check(SC(3f, 0.5f, 0.8f, 0.5f, 0.8f, null, null, "Song B", "Band") == null && SC(3f, 0.5f, 0.8f, 0.5f, 0.8f, "Song A", "Band", "  ", "") == null,
          "radio filter conditions: the song unknown on either side -> the song guard is not used");
    Check(SC(25f, 0.5f, 0.8f, 0.5f, 0.8f, "Song", "Band", "Song", "Band") is string st && st.Contains("from 25 s ago") &&
          SC(20f, 0.5f, 0.8f, 0.5f, 0.8f, null, null, null, null) == null && FilterCheck.StaleBefore(float.PositiveInfinity) != null,
          $"radio filter conditions: the last 'before' read over {FilterCheck.MaxBeforeAgeSeconds:0} s old (or never) -> no verdict \"the before is from N s ago\"");
}
#endif

// ---- 13. play / pause by wanted state (row 69): radio off / on resumes the music, whatever the app does with close commands ----
{
    // The decision itself.
    var Dc = PlayGoal.Decide; const long Never = long.MaxValue / 4;
    const PlayGoal.Read Pl = PlayGoal.Read.Playing, Pa = PlayGoal.Read.Paused, Un = PlayGoal.Read.Unclear;
    Check(Dc(true, Pa, 500, 0, false, null) == PlayGoal.Step.Wait && Dc(false, Pl, 999, 1, false, false) == PlayGoal.Step.Wait,
          $"play / pause goal: nothing is sent and nothing judged within {PlayGoal.SettleMs} ms of the last command (a new goal then only changes the goal)");
    Check(Dc(true, Pa, PlayGoal.SettleMs, 0, false, null) == PlayGoal.Step.SendPlay && Dc(false, Pl, Never, 0, false, null) == PlayGoal.Step.SendPause &&
          Dc(true, Pa, Never, 1, false, true) == PlayGoal.Step.SendPlay,
          "play / pause goal: Play only to an app that reads paused, Pause only to one that reads playing; one retry");
    Check(Dc(true, Pa, Never, PlayGoal.MaxSends, false, true) == PlayGoal.Step.GiveUp && Dc(false, Pl, 2000, PlayGoal.MaxSends, false, false) == PlayGoal.Step.GiveUp,
          $"play / pause goal: still not as wanted after {PlayGoal.MaxSends} commands -> give up (no endless sending)");
    Check(Dc(true, Pl, Never, 0, false, null) == PlayGoal.Step.Done && Dc(false, Pa, PlayGoal.WatchMs, 2, true, false) == PlayGoal.Step.Done &&
          Dc(true, Pl, PlayGoal.SettleMs, 1, false, true) == PlayGoal.Step.Watching && Dc(true, Pl, PlayGoal.WatchMs - 1, 0, true, false) == PlayGoal.Step.Watching,
          $"play / pause goal: as wanted -> done, but watched until {PlayGoal.WatchMs} ms after the last command (the mod's own opposite command landing late is corrected)");
    Check(Dc(true, Un, Never, 0, false, null) == PlayGoal.Step.Wait && Dc(true, Un, 1500, 1, false, true) == PlayGoal.Step.Wait &&
          Dc(false, Un, 2000, 1, true, false) == PlayGoal.Step.Wait && Dc(true, Un, 2000, 1, true, true) == PlayGoal.Step.Wait,
          "play / pause goal: a state that is not clearly playing or paused (Changing: a song change, a Next) -> read again: not taken for paused, nothing sent, no retry spent");
    Check(Dc(true, Pa, 2000, 1, true, true) == PlayGoal.Step.ChangedElsewhere && Dc(false, Pl, 2000, 1, true, false) == PlayGoal.Step.ChangedElsewhere &&
          Dc(true, Pa, 2000, 0, true, null) == PlayGoal.Step.ChangedElsewhere && Dc(true, Pa, 1500, 0, true, true) == PlayGoal.Step.ChangedElsewhere,
          "play / pause goal: read as wanted, then flipped while the mod's last command was the goal itself (or none) -> the player's own pause / play: left alone, nothing sent");
    Check(Dc(true, Pa, 1500, 0, true, false) == PlayGoal.Step.SendPlay && Dc(false, Pl, 1500, 1, true, true) == PlayGoal.Step.SendPause &&
          Dc(true, Pa, 1500, PlayGoal.MaxSends, true, false) == PlayGoal.Step.GiveUp,
          "play / pause goal: read as wanted, then flipped while the mod's last command was the opposite (it landed late) -> corrected, within the same budget");
    bool neverMatching = true;
    foreach (bool want in new[] { false, true }) foreach (var reads in new[] { Pl, Pa, Un }) foreach (long since in new[] { 0L, 999, 1000, 2999, 3000, Never })
    foreach (int sends in new[] { 0, 1, 2, 3 }) foreach (bool matched in new[] { false, true }) foreach (bool? last in new bool?[] { null, false, true })
    {
        var st = Dc(want, reads, since, sends, matched, last);
        if ((st == PlayGoal.Step.SendPlay && (reads != Pa || !want)) || (st == PlayGoal.Step.SendPause && (reads != Pl || want))) neverMatching = false;
    }
    Check(neverMatching, "play / pause goal: never sends a command that matches the app's state, one against the goal, or one on an unclear state (an app that toggles would flip it)");
    Check(typeof(SpotifyMedia).GetMethod("TogglePlayPause") == null && typeof(SpotifyMedia).GetMethod("Play") == null && typeof(SpotifyMedia).GetMethod("Pause") == null,
          "play / pause goal: SpotifyMedia has no toggle and no direct Play / Pause any more: every play / pause goes through Want");
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Star Trucker", "Media", "SpotifyMedia.cs"))) dir = Path.GetDirectoryName(dir);
        if (dir == null) Skip("play / pause goal: mod sources not found next to the checks");
        else
        {
            var users = Directory.GetFiles(Path.Combine(dir, "Star Trucker"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
                .Where(f => Path.GetFileName(f) != "WinRtInterop.cs" && File.ReadAllText(f).Contains("TogglePlayPause"))
                .Select(Path.GetFileName).ToList();
            Check(users.Count == 0, "play / pause goal: no mod source sends the app's play / pause toggle" + (users.Count > 0 ? $" (found in {string.Join(", ", users)})" : ""));
        }
    }

    // The goal against fake apps. Times in ms; the worker reads and sends as PlayGoal says (same stepping as SpotifyMedia).
    // player: the player's own pause / play in the app (media key); skips: a Next at, Windows reporting Changing for ms.
    (bool ok, string why, long reachedAt, List<long> sentAt, int giveUps) Run(FakeApp app, (long at, bool play)[] wants, bool naive = false,
        (long at, bool playing)[]? player = null, (long at, long ms)[]? skips = null)
    {
        var goal = new PlayGoal();
        int id = 0, wi = 0, pi = 0, si = 0, giveUps = 0;
        var sendsPerWant = new List<int>();
        var sentAt = new List<long>();
        player ??= Array.Empty<(long, bool)>();
        skips ??= Array.Empty<(long, long)>();
        long last = wants[^1].at, endBy = last + 2 * PlayGoal.SettleMs + 2 * PlayGoal.WatchMs, settledAt = -1, reachedAt = -1;
        bool final = wants[^1].play;
        for (long t = 0; t <= endBy; t += 10)
        {
            while (pi < player.Length && player[pi].at <= t) app.PlayerSets(t, player[pi++].playing);
            while (si < skips.Length && skips[si].at <= t) app.Skip(t, skips[si++].ms);
            while (wi < wants.Length && wants[wi].at <= t)
            {
                sendsPerWant.Add(0);
                if (naive) { if (app.HasSession) { app.Command(t, wants[wi].play); sendsPerWant[^1]++; } }
                else goal.Set(wants[wi].play, ++id, "", t);
                wi++;
            }
            if (!naive && goal.Due(t))
            {
                var st = goal.Next(t, app.HasSession, () => app.ReadState(t));
                if (st is PlayGoal.Step.SendPlay or PlayGoal.Step.SendPause) { app.Command(t, st == PlayGoal.Step.SendPlay); sendsPerWant[^1]++; sentAt.Add(t); }
                if (st == PlayGoal.Step.GiveUp) giveUps++;
            }
            app.Advance(t);
            if (wi == wants.Length && settledAt < 0 && goal.Goal == null) settledAt = t;
            if (wi == wants.Length && reachedAt < 0 && app.HasSession && app.Real == final && app.Reads(t) == final) reachedAt = t;
            if (wi == wants.Length && reachedAt >= 0 && app.Real != final) reachedAt = -1; // it flipped away again
        }
        if (!app.HasSession) return (app.Received == 0 && goal.Goal == null, $"{app.Received} commands to an app with no session", 0, sentAt, giveUps);
        bool ok = app.Real == final && app.Reads(endBy) == final && goal.Goal == null && settledAt >= 0 && sendsPerWant.All(n => n <= PlayGoal.MaxSends);
        return (ok, $"{app}: ends {(app.Real ? "playing" : "paused")} (wanted {(final ? "playing" : "paused")}), sends per want [{string.Join(",", sendsPerWant)}], " +
                    $"settled {(settledAt < 0 ? "never" : $"{settledAt - last} ms")} after the last want", reachedAt < 0 ? long.MaxValue : reachedAt - last, sentAt, giveUps);
    }
    // (a) well-behaved; (b) drops a command that arrives within N ms of the previous one; (c) Play and Pause both toggle and the
    // second of two close commands is dropped; (e) takes N ms to carry a command out and ignores a Play / Pause that matches the
    // state it is still in (what Spotify's Dec 15 log fits best); each with Windows reporting the state 0-500 ms late (d).
    var lagSets = new[] { new long[] { 0 }, new long[] { 150 }, new long[] { 500 }, new long[] { 150, 500, 300 } };
    IEnumerable<Func<bool, FakeApp>> Apps()
    {
        foreach (var lags in lagSets)
        {
            yield return p => new FakeApp(FakeApp.Kind.WellBehaved, p, 0, 0, lags);
            foreach (long n in new long[] { 300, 600, 900 }) yield return p => new FakeApp(FakeApp.Kind.DropsClose, p, n, 0, lags);
            foreach (long n in new long[] { 300, 900 }) yield return p => new FakeApp(FakeApp.Kind.ToggleDropsClose, p, n, 0, lags);
            foreach (long n in new long[] { 300, 600 }) yield return p => new FakeApp(FakeApp.Kind.SlowApply, p, 0, n, lags);
        }
    }
    (bool play, long gap)[] Burst(int offOns, bool endOn = true, params long[] gaps)
    {
        var w = new List<(bool, long)>();
        for (int i = 0; i < offOns; i++) { w.Add((false, gaps[(2 * i) % gaps.Length])); w.Add((true, gaps[(2 * i + 1) % gaps.Length])); }
        if (!endOn) w.Add((false, gaps[0]));
        return w.ToArray();
    }
    (long, bool)[] At((bool play, long gap)[] w) { long t = 0; return w.Select((x, i) => (t += i == 0 ? 0 : x.gap, x.play)).ToArray(); }
    var scenarios = new (string name, bool startPlaying, (long at, bool play)[] wants)[]
    {
        ("single radio off / on 0.1 s apart", true, At(Burst(1, true, 100))),
        ("3 quick off / ons in a row (0.1-0.3 s apart), ending on", true, At(Burst(3, true, 100, 200, 300))),
        ("5 quick off / ons in a row (0.1-0.3 s apart), ending on", true, At(Burst(5, true, 300, 100, 200))),
        ("off / on / off, ending off", true, At(Burst(1, false, 150))),
        ("picking the station while the app is paused", false, new[] { (0L, true) }),
        ("the selftest's pattern: off / on 0.2 s apart, 3 rounds 4 s apart, then 3 off / ons back to back", true,
            new (long, bool)[] { (0, false), (200, true), (4200, false), (4400, true), (8400, false), (8600, true),
                                 (12600, false), (12800, true), (13000, false), (13200, true), (13400, false), (13600, true) }),
    };
    int total = 0;
    foreach (var (name, startPlaying, wants) in scenarios)
    {
        int ok = 0, runs = 0; long slowest = 0; var bad = new List<string>();
        foreach (var make in Apps())
        {
            var r = Run(make(startPlaying), wants);
            runs++;
            if (r.ok) { ok++; slowest = Math.Max(slowest, r.reachedAt); } else if (bad.Count < 3) bad.Add(r.why);
        }
        total += runs;
        Check(ok == runs, $"play / pause goal, {name}: {ok} of {runs} fake-app runs end as wanted, at most {PlayGoal.MaxSends} commands per want" +
                          (ok == runs ? $" (as wanted at most {slowest / 1000.0:F1} s after the last want)" : $"; e.g. {string.Join(" | ", bad)}"));
        if (name.StartsWith("the selftest", StringComparison.Ordinal))
            Check(slowest <= 4000,
                  $"play / pause goal: in the selftest's pattern the app plays again at most {slowest / 1000.0:F1} s after the last on (4 s at most: the check gives each round 8 s and needs 1 s of sound)");
    }
    {
        var noSession = Apps().Select(m => { var a = m(true); a.HasSession = false; return Run(a, At(Burst(1, true, 100))); }).ToList();
        total += noSession.Count;
        Check(noSession.All(r => r.ok), $"play / pause goal, app with no media session: {noSession.Count(r => r.ok)} of {noSession.Count} runs send nothing and drop the goal");
    }
    // A report later than the settle (1.5 s): the Pause from the off still reads as playing when the Play is due -> watched, then
    // corrected. An app that toggles can't be told from a lost command when its report lags past the settle: not claimed for it.
    {
        var late = new[] { FakeApp.Kind.WellBehaved, FakeApp.Kind.DropsClose, FakeApp.Kind.SlowApply }
            .Select(k => Run(new FakeApp(k, true, 300, 300, 1500), At(Burst(1, true, 100)))).ToList();
        total += late.Count;
        Check(late.All(r => r.ok), $"play / pause goal: Windows reporting 1.5 s late (the off's Pause lands after the Play was due) -> still ends playing ({late.Count(r => r.ok)} of {late.Count})" +
                                   (late.All(r => r.ok) ? "" : ": " + string.Join(" | ", late.Where(r => !r.ok).Select(r => r.why))));
    }
    // Late-landing Pause, the one case the watch is for: the off's Pause takes longer than the settle to land (after the app
    // already read as playing for the on's goal): the mod's own last command was the opposite of the goal -> Play again.
    {
        var lateLand = new[] { new FakeApp(FakeApp.Kind.SlowApply, true, 0, 1300, 0), new FakeApp(FakeApp.Kind.SlowApply, true, 0, 1300, 150),
                               new FakeApp(FakeApp.Kind.SlowApply, true, 0, 1300, 300) }
            .Select(a => (a, r: Run(a, At(Burst(1, true, 100))))).ToList();
        total += lateLand.Count;
        Check(lateLand.All(x => x.r.ok && x.r.giveUps == 0),
              $"play / pause goal: the off's Pause landing 1.3 s late (after the app read as playing again) -> Play sent again, ends playing, no failure reported ({lateLand.Count(x => x.r.ok)} of {lateLand.Count})" +
              (lateLand.All(x => x.r.ok) ? "" : ": " + string.Join(" | ", lateLand.Where(x => !x.r.ok).Select(x => x.r.why))));
    }
    // The player's own pause 2 s after the mod's Play has taken (media key, the app): the mod sends nothing more, no "did not
    // resume" (row 69 review): only the mod's own opposite command landing late is corrected.
    {
        var own = Apps().Select(m =>
        {
            var a = m(false);
            var r = Run(a, new (long, bool)[] { (0, true) }, player: new (long, bool)[] { (2500, false) });
            return (a, r, ok: !a.Real && !a.Reads(20000) && r.giveUps == 0 && r.sentAt.All(t => t < 2500) && r.sentAt.Count >= 1);
        }).ToList();
        total += own.Count;
        Check(own.All(x => x.ok), $"play / pause goal: you pause the app yourself 2 s after the station's Play took -> it stays paused, the mod sends nothing more and reports no failure ({own.Count(x => x.ok)} of {own.Count})" +
                                  (own.All(x => x.ok) ? "" : ": " + string.Join(" | ", own.Where(x => !x.ok).Take(3).Select(x => $"{x.r.why}, sent at [{string.Join(",", x.r.sentAt)}]"))));
        var ownPlay = Apps().Select(m =>
        {
            var a = m(true);
            var r = Run(a, new (long, bool)[] { (0, false) }, player: new (long, bool)[] { (2500, true) });
            return (a, r, ok: a.Real && r.giveUps == 0 && r.sentAt.All(t => t < 2500));
        }).ToList();
        total += ownPlay.Count;
        Check(ownPlay.All(x => x.ok), $"play / pause goal: you press play yourself 2 s after the radio-off Pause took -> it plays on, the mod sends nothing more ({ownPlay.Count(x => x.ok)} of {ownPlay.Count})");
    }
    // A Next (song change: Windows reports Changing) during a Play goal: read again, no retry spent; also the re-pick (Next + Play at once).
    {
        var during = Apps().Select(m =>
        {
            var plain = Run(m(false), new (long, bool)[] { (0, true) });
            var a = m(false);
            var r = Run(a, new (long, bool)[] { (0, true) }, skips: new (long, long)[] { (1200, 400) });
            return (r, ok: r.ok && a.Real && r.giveUps == 0 && r.sentAt.Count <= plain.sentAt.Count);
        }).ToList();
        var repick = Apps().Select(m =>
        {
            var plain = Run(m(false), new (long, bool)[] { (0, true) });
            var a = m(false);
            var r = Run(a, new (long, bool)[] { (0, true) }, skips: new (long, long)[] { (0, 400) });
            return (r, ok: r.ok && a.Real && r.giveUps == 0 && r.sentAt.Count <= plain.sentAt.Count);
        }).ToList();
        total += during.Count + repick.Count;
        Check(during.All(x => x.ok) && repick.All(x => x.ok),
              $"play / pause goal: a Next during a Play goal ({during.Count(x => x.ok)} of {during.Count}), and the re-pick's Next + Play at once ({repick.Count(x => x.ok)} of {repick.Count}) -> " +
              "ends playing with no more commands than without the Next (no retry spent, no failure)" +
              (during.Concat(repick).All(x => x.ok) ? "" : ": " + string.Join(" | ", during.Concat(repick).Where(x => !x.ok).Take(3).Select(x => x.r.why))));
        // An app stuck on Changing: the goal never hangs; after PlayGoal.UnclearMaxMs it goes by "not playing" (explicit-Play apps).
        var stuck = new[] { new FakeApp(FakeApp.Kind.WellBehaved, false, 0, 0, 150), new FakeApp(FakeApp.Kind.SlowApply, false, 0, 300, 150) }
            .Select(a => (a, r: Run(a, new (long, bool)[] { (0, true) }, skips: new (long, long)[] { (0, 20000) }))).ToList();
        total += stuck.Count;
        Check(stuck.All(x => x.a.Real && x.r.sentAt.Count >= 1),
              $"play / pause goal: an app whose state reads Changing for 20 s -> after {PlayGoal.UnclearMaxMs / 1000.0:F0} s it counts as not playing, Play is sent and the goal ends");
    }
    // The fake apps do reproduce the bug: the old way (Pause at the off, Play at the on, sent at once) leaves them paused.
    {
        var w = At(Burst(1, true, 100));
        bool wellOld = Run(new FakeApp(FakeApp.Kind.WellBehaved, true, 0, 0, 150), w, naive: true).ok;
        var oldBad = new[] { new FakeApp(FakeApp.Kind.DropsClose, true, 300, 0, 150), new FakeApp(FakeApp.Kind.ToggleDropsClose, true, 300, 0, 150),
                             new FakeApp(FakeApp.Kind.SlowApply, true, 0, 300, 150) }.Select(a => Run(a, w, naive: true)).ToList();
        Check(wellOld && oldBad.All(r => !r.ok),
              "play / pause goal: the fake apps reproduce the Dec 15 bug (the old Pause-then-Play 0.1 s apart leaves the dropping, toggling and slow apps paused)");
    }
    Console.WriteLine($"      play / pause goal: {total} fake-app runs in all");

    // Our station picked again in the list while on (row 69: picking the station always plays): its action, plus Play unless Pause / PlayPause.
    {
        var R = TuneIn.AtRepick;
        Check(R(true, MediaAction.Next) == (MediaAction.Next, true) && R(true, MediaAction.Previous) == (MediaAction.Previous, true) &&
              R(true, MediaAction.None) == (MediaAction.None, true) && R(true, MediaAction.Game) == (MediaAction.None, true),
              "station picked again, PlayWhenTunedIn on: its ReselectStationInList action (default Next; Game / None = none) AND Play");
        Check(R(true, MediaAction.Pause) == (MediaAction.Pause, false) && R(true, MediaAction.PlayPause) == (MediaAction.PlayPause, false) &&
              R(true, MediaAction.Play) == (MediaAction.Play, false),
              "station picked again with ReselectStationInList Pause or PlayPause -> only that (the player chose it); Play -> just Play");
        Check(R(false, MediaAction.Next) == (MediaAction.Next, false) && R(false, MediaAction.Pause) == (MediaAction.Pause, false),
              "station picked again, PlayWhenTunedIn off -> only its ReselectStationInList action, no Play");
    }
    // Radio off: the app's Volume Mixer level stays down until the mod's Pause has landed, at most 3 s more (review 2 NIT 1:
    // radio on, then off within a second, the Pause waits out the Play's settle and must not be heard on the PC speakers).
    {
        var hWait = SpotifyAudioEngine.AfterOff.Wait; var hBack = SpotifyAudioEngine.AfterOff.Restore; var hCut = SpotifyAudioEngine.AfterOff.RestoreCutShort;
        Func<long, bool, SpotifyAudioEngine.AfterOff> hold = (now, notLanded) => SpotifyAudioEngine.RestoreAfterOff(now, 700, 3000, notLanded);
        Check(hold(0, false) == hWait && hold(699, true) == hWait && hold(700, false) == hBack,
              "radio off: the level comes back 0.7 s after the off when no Pause is waiting (the app was paused already, or PauseWhenTunedOut is off), and as soon as the Pause reads as taken (about 1 s, after the media goal's settle)");
        Check(hold(700, true) == hWait && hold(1650, true) == hWait && hold(1700, false) == hBack,
              "radio off with the Pause not taken yet (e.g. radio on then off within 1 s): the level stays down until it reads as taken");
        Check(hold(3699, true) == hWait && hold(3700, true) == hCut,
              "radio off, the Pause never takes: the level comes back anyway 3 s later (never left turned down)");
    }
    // Station start: always Play (as in 1.0); the 10 s "you paused it, so it stays paused" rule is gone (row 69).
    const string A = "Spotify";
    TuneIn.Decision D(bool playWhenTunedIn = true, bool menu = false, bool pauseOnGamePause = true) => TuneIn.AtStart(playWhenTunedIn, menu, pauseOnGamePause, A);
    Check(D().Action == TuneIn.Action.Play && typeof(TuneIn).GetField("QuickBackSeconds") == null && typeof(TuneIn).GetNestedType("AtOff") == null,
          "radio back on / station picked: Play (as in 1.0), whatever the app did before the off: the 10 s 'stays paused' rule is gone (row 69)");
    {
        // You paused the app, radio off, radio back on 1 s later: the station start wants it playing, and it plays.
        var app = new FakeApp(FakeApp.Kind.SlowApply, false, 0, 300, 150);
        var start = D();
        var r = Run(app, new (long, bool)[] { (0, false), (1000, start.Action == TuneIn.Action.Play) });
        Check(r.ok && app.Real, "radio back on after you had paused the app yourself: it plays again (no more 'stays paused')");
    }
    Check(D(playWhenTunedIn: false).Action == TuneIn.Action.Nothing, "station start: PlayWhenTunedIn off -> never Play");
    Check(D(menu: true).Action == TuneIn.Action.PlayOnUnpause && D(menu: true, pauseOnGamePause: false).Action == TuneIn.Action.Play &&
          D(playWhenTunedIn: false, menu: true).Action == TuneIn.Action.Nothing,
          "station start in the pause menu -> Play waits for the unpause (PauseOnGamePause); PauseOnGamePause off -> Play now");
    Check(new[] { D(), D(menu: true), D(menu: true, pauseOnGamePause: false), D(playWhenTunedIn: false) }.All(d => !d.Why.Contains('(') && !d.Why.Contains(')')) &&
          D().Why.Contains(A),
          "station start: the reason names the app and has no brackets (the log line puts it after a colon)");
    // Another music app picked while the station plays (the Settings menu is the pause menu).
    var S = TuneIn.AfterAppSwitch;
    Check(S(true, true, true, false) == TuneIn.Action.Play && S(true, false, true, false) == TuneIn.Action.Play && S(false, true, true, false) == TuneIn.Action.Play,
          "app switch in the Settings menu with PauseOnGamePause off -> the new app starts now (it used to wait for an unpause that never resumes it)");
    Check(S(true, true, true, true) == TuneIn.Action.PlayOnUnpause && S(true, false, false, true) == TuneIn.Action.Play && S(false, true, false, false) == TuneIn.Action.Play &&
          S(false, false, true, true) == TuneIn.Action.Nothing && S(false, false, false, false) == TuneIn.Action.Nothing,
          "app switch: PauseOnGamePause on in the pause menu -> starts on unpause; outside it -> now; old app not playing and PlayWhenTunedIn off -> nothing");

#if SELFTESTS
    // SELFTEST radio-back-on: what the display shows (a window judged with the whole text it scrolls), and each round's verdict.
    const string Song = "PANIC! AT THE DISCO - I WRITE SINS NOT TRAGEDIES";
    const string Paused = "PAUSED: " + Song;
    var C = BackOnCheck.Classify;
    Check(C("PANIC! AT THE DI", Paused, Song) == BackOnCheck.Shown.Paused && C("IC! AT THE DISC", Paused, Song) == BackOnCheck.Shown.Paused &&
          C("PAUSED: PANIC! ", Paused, Song) == BackOnCheck.Shown.Paused,
          "radio-back-on display: every window of 'PAUSED: song' reads paused, the one starting at the song too (the Dec 15 misread of a paused app as playing)");
    Check(C("PANIC! AT THE DI", Song, Song) == BackOnCheck.Shown.Song && C("IC! AT THE DISC", Song, Song) == BackOnCheck.Shown.Song &&
          C("panic! at the di", Song, Song) == BackOnCheck.Shown.Song,
          "radio-back-on display: every window of the song reads as the song");
    Check(C("SPOTIFY", "SPOTIFY", Song) == BackOnCheck.Shown.Other && C("", Song, Song) == BackOnCheck.Shown.Other &&
          C("SOMETHING ELSE", Song, Song) == BackOnCheck.Shown.Other && C("PAUSED", "PAUSED", "") == BackOnCheck.Shown.Paused &&
          C("PAUSED LOVE - B", "PAUSED LOVE - BAND", "PAUSED LOVE - BAND") == BackOnCheck.Shown.Song,
          "radio-back-on display: the station name, an empty display or text that is not part of what the display scrolls -> neither; 'PAUSED' alone -> paused; a song named 'Paused...' -> the song");
    var V = BackOnCheck.Round;
    Check(V(4f, BackOnCheck.Shown.Song, 4, true) == BackOnCheck.Verdict.Pass && V(3.75f, BackOnCheck.Shown.Song, 12, true) == BackOnCheck.Verdict.Wait &&
          V(5f, BackOnCheck.Shown.Paused, 8, true) == BackOnCheck.Verdict.Wait && V(5f, BackOnCheck.Shown.Song, 3, true) == BackOnCheck.Verdict.Wait,
          "radio-back-on round: PASS only when, at 4 s or later, a second of sound in a row AND the song (not PAUSED) on the display");
    Check(V(8f, BackOnCheck.Shown.Paused, 0, true) == BackOnCheck.Verdict.Fail && V(8f, BackOnCheck.Shown.Song, 0, true) == BackOnCheck.Verdict.Fail &&
          V(8f, BackOnCheck.Shown.Paused, 8, true) == BackOnCheck.Verdict.Fail && V(8f, BackOnCheck.Shown.Other, 8, true) == BackOnCheck.Verdict.Fail,
          "radio-back-on round: the bug (silent, 'PAUSED: song') -> FAIL at 8 s; sound without the song shown, or the song shown in silence -> FAIL");
    Check(V(8f, BackOnCheck.Shown.Other, 8, false) == BackOnCheck.Verdict.NoVerdict && V(8f, BackOnCheck.Shown.Paused, 0, false) == BackOnCheck.Verdict.Fail,
          "radio-back-on round: an app with no song name -> no verdict, unless the display shows PAUSED");
    Check(BackOnCheck.Rounds + BackOnCheck.BurstOffOns >= 6 && BackOnCheck.BurstOffOns >= 3 && BackOnCheck.PressGapSeconds <= 0.3f,
          "radio-back-on: the check itself does 3 rounds and a burst of 3+ quick off / ons (0.2 s apart)");
#endif
}

#if SELFTESTS
const string Build = "test build: every check";
#else
const string Build = "release build sources: no selftest code";
#endif
Console.WriteLine(fails == 0 ? $"OFFLINE CHECKS: ALL PASS ({checks} checks, {skips} skipped; {Build})" : $"OFFLINE CHECKS: {fails} of {checks} FAILED ({Build})");
Environment.Exit(fails == 0 ? 0 : 1);

/// <summary>A music app for the play / pause goal checks (section 13): how it takes Play / Pause, and how late Windows reports it.</summary>
sealed class FakeApp
{
    public enum Kind { WellBehaved, DropsClose, ToggleDropsClose, SlowApply }
    private readonly Kind _kind;
    private readonly long _dropMs, _applyMs;
    private readonly long[] _lags;
    private int _lagAt;
    private long _lastCommandAt = long.MinValue / 4;
    private readonly List<(long at, bool playing)> _reports = new();
    private readonly List<(long at, bool play)> _pending = new();
    private readonly bool _start;
    public bool HasSession = true;
    /// <summary>What the app is really doing (what the player hears).</summary>
    public bool Real { get; private set; }
    public int Received { get; private set; }

    public FakeApp(Kind kind, bool playing, long dropMs, long applyMs, params long[] lags)
    {
        _kind = kind; _dropMs = dropMs; _applyMs = applyMs; _lags = lags.Length > 0 ? lags : new long[] { 0 };
        Real = _start = playing;
        _reports.Add((long.MinValue / 4, playing));
    }

    public override string ToString() =>
        $"{_kind}{(_kind is Kind.DropsClose or Kind.ToggleDropsClose ? $" {_dropMs} ms" : _kind == Kind.SlowApply ? $" {_applyMs} ms" : "")}, " +
        $"report lag {string.Join("/", _lags)} ms, started {(_start ? "playing" : "paused")}";

    private readonly List<(long from, long to)> _changing = new();

    /// <summary>A Next: Windows reports Changing for <paramref name="ms"/> (after the usual lag); the play state stays.</summary>
    public void Skip(long now, long ms) { long lag = _lags[0]; _changing.Add((now + lag, now + lag + ms)); }

    /// <summary>The player pauses / plays the app themselves (media key, the app): at once, reported after the usual lag.</summary>
    public void PlayerSets(long now, bool playing) { Advance(now); Apply(now, playing); }

    /// <summary>What Windows reports at <paramref name="now"/>, as the goal reads it (Changing = unclear).</summary>
    public PlayGoal.Read ReadState(long now) =>
        _changing.Any(c => now >= c.from && now < c.to) ? PlayGoal.Read.Unclear : Reads(now) ? PlayGoal.Read.Playing : PlayGoal.Read.Paused;

    /// <summary>What Windows reports at <paramref name="now"/>.</summary>
    public bool Reads(long now)
    {
        Advance(now);
        var r = _reports.Where(x => x.at <= now).OrderBy(x => x.at).LastOrDefault();
        return r.playing;
    }

    public void Advance(long now)
    {
        for (int i = 0; i < _pending.Count; i++)
            if (_pending[i].at <= now) { Apply(_pending[i].at, _pending[i].play); _pending.RemoveAt(i--); }
    }

    public void Command(long now, bool play)
    {
        Advance(now);
        Received++;
        bool close = now - _lastCommandAt < _dropMs;
        _lastCommandAt = now;
        switch (_kind)
        {
            case Kind.WellBehaved: Apply(now, play); break;
            case Kind.DropsClose: if (!close) Apply(now, play); break;
            case Kind.ToggleDropsClose: if (!close) Apply(now, !Real); break;
            case Kind.SlowApply:
                bool willBe = _pending.Count > 0 ? _pending[^1].play : Real;
                if (Real == play && _pending.Count == 0) break; // already so: nothing to do
                if (_pending.Count > 0 && Real == play) break;  // still in the old state while the last command is carried out: ignored
                if (willBe != play) _pending.Add((now + _applyMs, play));
                break;
        }
    }

    private void Apply(long at, bool playing)
    {
        if (Real == playing) return;
        Real = playing;
        long lag = _lags[_lagAt++ % _lags.Length];
        _reports.Add((at + lag, playing));
    }
}
