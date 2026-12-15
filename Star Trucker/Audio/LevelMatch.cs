namespace SpotifyRadio.Audio;

/// <summary>
/// Auto level match (row 58, user's decision Dec 14): our station plays as loud as the game's built-in stations, for any app,
/// song or app volume, like a real radio station's processing. The game masters every built-in station song to -12 LUFS
/// (<see cref="Loudness.GameRadioLufs"/>); music apps play at -14 LUFS or lower (in the Dec 14 retest our station read
/// -19.3 / -20.0 dBFS RMS at our speaker, about -16.5 to -17 LUFS: 4.5 to 5 dB under Gold Rock).
///
/// How: the music is measured as BS.1770 does it (K-weighting, 400 ms blocks every 100 ms, absolute gate -70 LUFS, relative
/// gate -10 LU), over a sliding memory (<see cref="MemorySeconds"/>: older music fades out, so web radio or an app that never
/// changes its title is followed too; a new song title starts a new measurement), and the gain moves SLOWLY
/// (<see cref="SlewDbPerSecond"/>) towards -12 LUFS AFTER the limiter: -12 minus the music's loudness, plus what the limiter
/// takes off it (measured on the same blocks), within <see cref="MinGainDb"/>..<see cref="MaxGainDb"/>, so the song's own
/// dynamics stay. The gain holds (no measuring, no moving) in silence / pause / between songs (under -70 LUFS) and in quiet
/// passages (under the relative gate). A song change keeps the gain, so nothing jumps; for the first
/// <see cref="IntroSeconds"/> of music of a song, blocks more than <see cref="IntroGateLu"/> under the previous song's loudness
/// (a quiet intro) are not counted and hold the gain, so a quiet intro is not pumped up.
///
/// Never squashed: the match may make the limiter work only so hard. Its gain stays under the one that would make the limiter
/// cut the loudest recent peak by more than <see cref="CapPeakDb"/> (6 dB: a short dip on a drum hit, the most a broadcast
/// peak limiter does before it is heard pumping; over it the gain comes down at <see cref="CapDownDbPerSecond"/>), and it stops
/// rising when the limiter takes more than <see cref="CapAverageDb"/> - <see cref="CapBandDb"/> of loudness off the loud music
/// (2 dB on average: past that, loud parts audibly lose their punch). A very dynamic song (peaks far above its loudness, or an
/// app turned far down) that can't reach -12 LUFS within the caps plays a little quieter on purpose.
/// After the gain (and the player's own Gain setting on top), a stereo-linked look-ahead peak limiter (<see cref="PeakLimiter"/>)
/// keeps every sample at or under -1 dBFS (the game's own songs peak at -0.9), so a loud peak never crackles and the jitter
/// buffer never has to clamp. With Gain over 1.0 the extra limiting is the player's choice: the match then neither makes up
/// for the limiter nor holds back for its average (the peak cap still holds for the match's own gain).
///
/// Runs on the capture thread (SpotifyAudioEngine.OnCaptured), before the jitter buffer: never on Unity's audio thread.
/// One instance, one capture thread at a time; other threads only set the volatile flags (<see cref="Enabled"/>,
/// <see cref="SongChanged"/>, <see cref="Restart"/>, <see cref="Reset"/>) and read the stats. No allocation per packet (buffers
/// grow only when the packet size or the sample rate changes). Pure, no Unity types (offline-checked).
/// </summary>
internal sealed class LevelMatch
{
    public const float MinGainDb = -10f, MaxGainDb = 15f;
    /// <summary>How fast the gain may move: 1 dB a second (0.1 dB per 100 ms step), slow enough to keep the song's dynamics.</summary>
    public const float SlewDbPerSecond = 1f;
    /// <summary>Over the peak cap the gain comes down this fast (0.6 dB per 100 ms step, smoothed over 50 ms: no click).</summary>
    public const float CapDownDbPerSecond = 6f;
    /// <summary>Seconds of counted music of a song before its measurement moves the gain (a few blocks are not a loudness yet).</summary>
    public const float MinSongSeconds = 3f;
    /// <summary>A quiet intro: for this many seconds of a song's music, blocks more than <see cref="IntroGateLu"/> under the
    /// previous song's loudness hold the gain. After that the song's own BS.1770 measurement decides alone.</summary>
    public const float IntroSeconds = 20f, IntroGateLu = 8f;
    /// <summary>A song with at least this much counted music becomes the "previous song" loudness for the next one's intro gate.</summary>
    public const float KnownSongSeconds = 10f;
    /// <summary>
    /// Memory of the measurement: each block's weight is e^(t / 60 s), so music a minute old counts 37 %, three minutes old
    /// under 5 %. A song is measured as a whole while it is young; a stream with no song changes follows its music.
    /// </summary>
    public const float MemorySeconds = 60f;
    /// <summary>The most the limiter may cut a peak because of the match's gain (dB).</summary>
    public const float CapPeakDb = 6f;
    /// <summary>The most loudness the limiter may take off the loud music on average because of the match (dB), and the band under it where the gain stops rising.</summary>
    public const float CapAverageDb = 2f, CapBandDb = 0.5f;
    /// <summary>
    /// The loudest peak is remembered for <see cref="PeakHoldSeconds"/> of music (30 s: longer than a verse, so the next loud hit
    /// is expected), then falls this fast (6 dB a minute) until a peak as loud comes again, so one old peak doesn't hold the gain down for long.
    /// </summary>
    public const float PeakHoldSeconds = 30f, PeakFallDbPerSecond = 0.1f;
    /// <summary>The limiter's average cut for the average cap is measured over about this much loud music.</summary>
    public const float ShortLossSeconds = 5f;
    public const int HopMs = 100, BlockHops = 4; // 400 ms blocks every 100 ms (BS.1770)
    /// <summary>Gain changes are smoothed over about this long, so a 0.1 dB step never clicks.</summary>
    private const float GainSmoothMs = 50f;
    private const float NoPeakDb = -200f;

    private volatile bool _enabled = true;
    private int _songChange, _restart, _reset;

    // Capture thread state.
    private int _rate;
    private KWeighting _kl, _kr, _kol, _kor;            // K-weighting of the input (the app's own level) and of our output
    private int _hopFrames, _hopCount, _hopsFilled, _hopIndex;
    private double _hopIn, _hopPre, _hopOut;            // this hop: input, input x gain (before the limiter), output (after it)
    private float _hopPeak;
    private readonly double[] _hopsIn = new double[BlockHops], _hopsPre = new double[BlockHops], _hopsOut = new double[BlockHops];
    private readonly float[] _hopsPeak = new float[BlockHops];
    private readonly GatedLoudness _song = new();
    private double _blockWeight = 1;                  // weight of the next counted block (grows: the sliding memory)
    private int _songBlocks, _songCounted;            // blocks of the song above the absolute gate (music heard); of them counted
    private float _expected = Loudness.MusicAppLufs; // the previous song's loudness (before the first song: the apps' usual level)
    private float _peakHoldDb = NoPeakDb;             // the loudest recent input peak (dBFS): held, then falling slowly
    private int _peakAge;                             // blocks of music since that peak
    private double _shortPre, _shortOut;              // loud blocks before / after the limiter, decaying (the average cap)
    private float _gainDb;                            // the level match's gain now (dB)
    private float _gainLin = 1f, _gainTarget = 1f;    // applied (smoothed) and target linear gain
    private float _smooth;
    private float[] _out = Array.Empty<float>();
    private readonly PeakLimiter _limiter = new();
    private readonly Tally _period = new();
#if SELFTESTS
    private readonly Tally _window = new();
#endif

    // Stats (written on the capture thread, read anywhere; a torn read only affects one log line).
    private volatile float _statSongLufs = float.NaN, _statGainDb;

    /// <summary>False = the app's own level, as before 1.1.0: <see cref="Process"/> only applies the duck restore and the Gain setting (no level match, no limiter).</summary>
    public bool Enabled { get => _enabled; set { if (value && !_enabled) Restart(); _enabled = value; } }

    /// <summary>Main thread: the song changed (title / artist from the media session). The gain is kept; the measurement starts again.</summary>
    public void SongChanged() => Interlocked.Exchange(ref _songChange, 1);

    /// <summary>A new capture run (station start, focus take-over): filter and limiter history are cleared; gain and song kept.</summary>
    public void Restart() => Interlocked.Exchange(ref _restart, 1);

    /// <summary>Another music app: start again from 0 dB with a new measurement (safer to come up than to start too loud).</summary>
    public void Reset()
    {
        Interlocked.Exchange(ref _reset, 1); _statGainDb = 0f; _statSongLufs = float.NaN;
#if SELFTESTS
        _statPlayedLufs = float.NaN;
        Interlocked.Increment(ref _resets);
#endif
    }

    /// <summary>The music's measured loudness (LUFS, before our gain); NaN until <see cref="MinSongSeconds"/> of it were measured.</summary>
    public float SongLufs => _statSongLufs;
    /// <summary>The level match's gain now (dB, without the player's Gain setting).</summary>
    public float GainDb => _statGainDb;

    /// <summary>What the limiter did over a period, and whether the caps held the gain back.</summary>
    public readonly record struct LimiterReport(float MaxCutDb, float AverageCutDb, float CapHeldDb)
    {
        /// <summary>The caps held the gain under the level match's target (the music plays quieter than -12 LUFS on purpose).</summary>
        public bool CapEngaged => CapHeldDb >= 0.05f;
        public string Text =>
            $"limiter cut {MaxCutDb:0.0} dB max, {AverageCutDb:0.0} dB average on the music; caps {CapPeakDb:0} dB peak / {CapAverageDb:0} dB average " +
            (CapEngaged ? $"reached: gain held {CapHeldDb:0.0} dB under the match, this music is too dynamic to reach {Loudness.GameRadioLufs:F0} LUFS without squashing"
                        : "not reached");
    }

    /// <summary>The limiter's work since the last call (for the Audio stats line); starts a new period.</summary>
    public LimiterReport TakeLimiterReport()
    {
        var r = _period.Report();
        _period.ResetWanted = true;
        return r;
    }

#if SELFTESTS
    /// <summary>SELFTEST station-level: starts the window its measurement runs over.</summary>
    public void StartWindow() => _window.ResetWanted = true;
    /// <summary>SELFTEST station-level: the limiter's work since <see cref="StartWindow"/>.</summary>
    public LimiterReport Window => _window.Report();

    private readonly object _tapLock = new();
    private double _tapEnergy;           // K-weighted power of everything we handed on (after gain and limiter), summed over frames
    private long _tapFrames;
    private volatile float _statPlayedLufs = float.NaN;
    private int _resets;

    /// <summary>
    /// SELFTEST station-level: the K-weighted power (both channels added) of all the music we handed on to the jitter buffer
    /// and its frame count, since the start: the difference between two reads is the fed signal's mean square over that stretch.
    /// </summary>
    public (double Energy, long Frames) Fed { get { lock (_tapLock) return (_tapEnergy, _tapFrames); } }

    /// <summary>
    /// SELFTEST station-level: how loud this song plays as we hand it on, LUFS: the song's whole-song gated measurement after
    /// the limiter, plus the gain now and the player's Gain (the level match aims this at -12). NaN until measured.
    /// </summary>
    public float PlayedLufs => _statPlayedLufs;

    /// <summary>SELFTEST station-level: how many times <see cref="Reset"/> ran (another music app): the measurement starts again.</summary>
    public int Resets => Volatile.Read(ref _resets);

    private void Tap(double energy, int frames) { lock (_tapLock) { _tapEnergy += energy; _tapFrames += frames; } }
#endif

    /// <summary>Limiter stats over a period, kept on the capture thread; the main thread asks for a reset with <see cref="ResetWanted"/>.</summary>
    private sealed class Tally
    {
        public volatile bool ResetWanted = true;
        private float _maxCutDb, _capHeldDb;
        private double _pre, _post;

        public void Begin() { if (!ResetWanted) return; ResetWanted = false; _maxCutDb = _capHeldDb = 0f; _pre = _post = 0; }
        public void Cut(float db) { if (db > _maxCutDb) _maxCutDb = db; }
        public void Loud(double pre, double post) { _pre += pre; _post += post; }
        public void Held(float db) { if (db > _capHeldDb) _capHeldDb = db; }
        public LimiterReport Report() =>
            new(_maxCutDb, _pre > 0 && _post > 0 ? Math.Max(0f, (float)(10.0 * Math.Log10(_pre / _post))) : 0f, _capHeldDb);
    }

    /// <summary>
    /// Processes one packet of interleaved stereo (frames x 2) on the capture thread: measures <paramref name="input"/> x
    /// <paramref name="restoreGain"/> (the app's own level: the capture with the Volume Mixer duck undone), applies the level
    /// match's gain and <paramref name="userGain"/> (the Gain setting), then the limiter, and measures what the limiter took off.
    /// Returns the result (this object's own buffer: valid until the next call). The limiter delays the music by
    /// <see cref="PeakLimiter.LookAheadMs"/>. With <see cref="Enabled"/> off: the samples times <paramref name="restoreGain"/> x
    /// <paramref name="userGain"/>, nothing else.
    /// </summary>
    public ReadOnlySpan<float> Process(ReadOnlySpan<float> input, int sampleRate, float restoreGain, float userGain)
    {
        int frames = input.Length / 2;
        if (frames == 0) return ReadOnlySpan<float>.Empty;
        if (_out.Length < frames * 2) _out = new float[frames * 2];
        if (!_enabled)
        {
            float gain = restoreGain * userGain;
            for (int i = 0; i < frames * 2; i++) _out[i] = input[i] * gain;
#if SELFTESTS
            if (sampleRate != _rate) Configure(sampleRate);
            double offEnergy = 0;
            for (int f = 0; f < frames; f++)
            {
                double kol0 = _kol.Process(float.IsFinite(_out[2 * f]) ? _out[2 * f] : 0f), kor0 = _kor.Process(float.IsFinite(_out[2 * f + 1]) ? _out[2 * f + 1] : 0f);
                offEnergy += kol0 * kol0 + kor0 * kor0;
            }
            Tap(offEnergy, frames);
#endif
            return _out.AsSpan(0, frames * 2);
        }
        if (sampleRate != _rate) Configure(sampleRate);
        if (Interlocked.Exchange(ref _reset, 0) != 0) ResetAll();
        if (Interlocked.Exchange(ref _restart, 0) != 0) ClearHistory();
        if (Interlocked.Exchange(ref _songChange, 0) != 0) NewSong();
        _period.Begin();
#if SELFTESTS
        _window.Begin();
#endif
        _userGain = userGain;

        float limitMin = 1f;
        double packetOut = 0;
        for (int f = 0; f < frames; f++)
        {
            float l = input[2 * f] * restoreGain, r = input[2 * f + 1] * restoreGain;
            if (!float.IsFinite(l)) l = 0f;
            if (!float.IsFinite(r)) r = 0f;

            // Measure the app's own level (before our gain) and its peak.
            double kl = _kl.Process(l), kr = _kr.Process(r), e = kl * kl + kr * kr;
            _hopIn += e;
            float a = Math.Max(Math.Abs(l), Math.Abs(r));
            if (a > _hopPeak) _hopPeak = a;

            _gainLin += (_gainTarget - _gainLin) * _smooth;
            float g = _gainLin * userGain;
            _hopPre += (double)g * g * e;
            float lim = _limiter.Process(l * g, r * g, out float ol, out float or);
            _out[2 * f] = ol; _out[2 * f + 1] = or;
            if (lim < limitMin) limitMin = lim;
            double kol = _kol.Process(ol), kor = _kor.Process(or), eo = kol * kol + kor * kor;
            _hopOut += eo;
            packetOut += eo;

            if (++_hopCount == _hopFrames) EndHop();
        }
        if (limitMin < 1f)
        {
            float cut = -20f * MathF.Log10(limitMin);
            _period.Cut(cut);
#if SELFTESTS
            _window.Cut(cut);
#endif
        }
#if SELFTESTS
        Tap(packetOut, frames);
#else
        _ = packetOut;
#endif
        return _out.AsSpan(0, frames * 2);
    }

    private float _userGain = 1f;

    private void Configure(int sampleRate)
    {
        _rate = Math.Max(8000, sampleRate);
        _kl = new KWeighting(_rate); _kr = new KWeighting(_rate);
        _kol = new KWeighting(_rate); _kor = new KWeighting(_rate);
        _hopFrames = Math.Max(1, _rate * HopMs / 1000);
        _smooth = 1f - MathF.Exp(-1000f / (GainSmoothMs * _rate));
        _limiter.Configure(_rate);
        ClearHistory();
    }

    private void ClearHistory()
    {
        _kl.Reset(); _kr.Reset(); _kol.Reset(); _kor.Reset();
        _hopCount = 0; _hopIn = _hopPre = _hopOut = 0; _hopPeak = 0f; _hopsFilled = 0; _hopIndex = 0;
        Array.Clear(_hopsIn); Array.Clear(_hopsPre); Array.Clear(_hopsOut); Array.Clear(_hopsPeak);
        _limiter.Reset();
        _gainLin = _gainTarget; // no ramp from an old value after a gap
    }

    private void NewSong()
    {
        if (_songCounted * HopMs / 1000.0 >= KnownSongSeconds) _expected = _song.Integrated;
        _song.Reset();
        _blockWeight = 1;
        _songBlocks = _songCounted = 0;
        _peakHoldDb = NoPeakDb; _peakAge = 0; // the new song's own peaks decide (the fast way down covers a hotter one at once)
        _statSongLufs = float.NaN;
#if SELFTESTS
        _statPlayedLufs = float.NaN;
#endif
    }

    private void ResetAll()
    {
        NewSong();
        _expected = Loudness.MusicAppLufs;
        _shortPre = _shortOut = 0;
        _gainDb = 0f;
        _gainTarget = _gainLin = 1f;
        _statGainDb = 0f;
        ClearHistory();
    }

    /// <summary>Every 100 ms of music: the 400 ms block that ends here is measured, and the gain may move one step.</summary>
    private void EndHop()
    {
        _hopsIn[_hopIndex] = _hopIn / _hopFrames;
        _hopsPre[_hopIndex] = _hopPre / _hopFrames;
        _hopsOut[_hopIndex] = _hopOut / _hopFrames;
        _hopsPeak[_hopIndex] = _hopPeak;
        _hopIndex = (_hopIndex + 1) % BlockHops;
        _hopIn = _hopPre = _hopOut = 0; _hopPeak = 0f; _hopCount = 0;
        if (_hopsFilled < BlockHops) { _hopsFilled++; if (_hopsFilled < BlockHops) return; }

        double block = 0, pre = 0, post = 0; float peak = 0f;
        for (int i = 0; i < BlockHops; i++) { block += _hopsIn[i]; pre += _hopsPre[i]; post += _hopsOut[i]; peak = Math.Max(peak, _hopsPeak[i]); }
        Step(block / BlockHops, pre / BlockHops, post / BlockHops, peak);
    }

    /// <summary>
    /// One block: its K-weighted mean square before our gain (<paramref name="block"/>), times the gain before the limiter
    /// (<paramref name="pre"/>) and after it (<paramref name="post"/>), and its input peak. Measure, then move the gain at most one step.
    /// </summary>
    private void Step(double block, double pre, double post, float peak)
    {
        float lufs = Loudness.Lufs(block);
        if (lufs < Loudness.AbsoluteGateLufs) return;                                   // silence / paused / between songs: hold

        // Peak cap, on any music: the most gain before the loudest recent peak is cut more than CapPeakDb.
        float step = SlewDbPerSecond * HopMs / 1000f, fall = PeakFallDbPerSecond * HopMs / 1000f;
        float peakDb = peak > 1e-9f ? 20f * MathF.Log10(peak) : NoPeakDb;
        if (peakDb >= _peakHoldDb) { _peakHoldDb = peakDb; _peakAge = 0; }
        else if (++_peakAge * HopMs > PeakHoldSeconds * 1000f) _peakHoldDb = Math.Max(peakDb, _peakHoldDb - fall);
        float peakCap = PeakLimiter.CeilingDbfs + CapPeakDb - _peakHoldDb;
        if (_gainDb > peakCap) SetGain(Math.Max(peakCap, _gainDb - CapDownDbPerSecond * HopMs / 1000f));

        bool intro = _songBlocks++ * HopMs < IntroSeconds * 1000f;                     // the song's first 20 s of music
        if (intro && lufs < _expected - IntroGateLu) return;                           // a quiet intro: hold, not counted
        double kept = pre > 1e-20 ? Math.Min(1.0, post / pre) : 1.0;                    // share of the block's power the limiter left
        _song.Add(block, _blockWeight, block * kept);
        _blockWeight *= Math.Exp(HopMs / 1000.0 / MemorySeconds);                      // the sliding memory: newer blocks weigh more
        if (_blockWeight > 1e12) { _song.Scale(1.0 / _blockWeight); _blockWeight = 1; }
        _songCounted++;
        if (_songCounted * HopMs < MinSongSeconds * 1000f) return;                     // not a loudness yet: hold
        float song = _song.Integrated;
        _statSongLufs = song;
#if SELFTESTS
        _statPlayedLufs = _song.IntegratedAfter + _gainDb + 20f * MathF.Log10(Math.Max(_userGain, 1e-4f));
#endif
        if (!_song.PassesGates(lufs)) return;                                           // a quiet passage: hold

        // What the limiter takes off the loud music: over the measurement (made up for) and over the last few seconds (the average cap).
        double decay = Math.Exp(-HopMs / 1000.0 / ShortLossSeconds);
        _shortPre = _shortPre * decay + pre; _shortOut = _shortOut * decay + post;
        _period.Loud(pre, post);
#if SELFTESTS
        _window.Loud(pre, post);
#endif
        bool own = _userGain <= 1.0001f; // Gain over 1.0: the extra limiting is the player's choice
        float loss = own ? Math.Max(0f, song - _song.IntegratedAfter) : 0f;
        float shortLoss = own && _shortOut > 0 ? (float)(10.0 * Math.Log10(_shortPre / _shortOut)) : 0f;
        float blockLoss = own && post > 0 ? (float)(10.0 * Math.Log10(pre / post)) : 0f;

        float want = Math.Clamp(Loudness.GameRadioLufs - song + loss, MinGainDb, MaxGainDb);
        float target = Math.Min(want, peakCap);
        // Squashing: come down, but only while this block shows it too (the average lags the gain: no undershoot); near the cap: hold.
        if (shortLoss > CapAverageDb && blockLoss > CapAverageDb) target = Math.Min(target, _gainDb - step);
        else if (shortLoss > CapAverageDb - CapBandDb) target = Math.Min(target, _gainDb);
        SetGain(_gainDb + Math.Clamp(target - _gainDb, -step, step));
        if (target < want - 0.01f && _gainDb <= target + 0.01f) // the caps, not the slew, keep the gain under the match
        {
            _period.Held(want - _gainDb);
#if SELFTESTS
            _window.Held(want - _gainDb);
#endif
        }
    }

    private void SetGain(float db)
    {
        _gainDb = db;
        _gainTarget = Loudness.Gain(db);
        _statGainDb = db;
    }
}

/// <summary>
/// Stereo-linked look-ahead peak limiter, ceiling <see cref="CeilingDbfs"/> (-1 dBFS: the game's own songs peak at -0.9).
/// For each frame the gain it needs (ceiling / louder channel, at most 1) goes through a sliding minimum over the look-ahead
/// window and then a moving average over the same window, and the music is delayed by that window: every sample is turned
/// down BEFORE it arrives, smoothly (attack = the look-ahead, <see cref="LookAheadMs"/>), so no sample leaves above the
/// ceiling and nothing is hard-clipped. The gain comes back up with a <see cref="ReleaseMs"/> release. No allocation per frame.
/// </summary>
internal sealed class PeakLimiter
{
    public const float CeilingDbfs = -1f, LookAheadMs = 3f, ReleaseMs = 150f;
    public static readonly float Ceiling = MathF.Pow(10f, CeilingDbfs / 20f); // 0.891

    private int _d, _w;                             // look-ahead (= the delay) in frames; window = look-ahead + 1
    private float[] _delay = Array.Empty<float>();  // _d frames of stereo
    private float[] _box = Array.Empty<float>();    // the last _w minimum gains
    private long[] _dqIdx = Array.Empty<long>();    // sliding-minimum deque (a ring): frame number and needed gain
    private float[] _dqVal = Array.Empty<float>();
    private int _dqHead, _dqCount, _pos, _boxPos;
    private long _frame;
    private double _boxSum;
    private float _gain = 1f, _release;

    /// <summary>Look-ahead in frames at the configured rate (the delay the limiter adds).</summary>
    public int LookAheadFrames => _d;

    public void Configure(int sampleRate)
    {
        _d = Math.Max(1, (int)MathF.Round(sampleRate * LookAheadMs / 1000f));
        _w = _d + 1;
        _delay = new float[_d * 2];
        _box = new float[_w];
        _dqIdx = new long[_w + 1];
        _dqVal = new float[_w + 1];
        _release = 1f - MathF.Exp(-1000f / (ReleaseMs * sampleRate));
        Reset();
    }

    public void Reset()
    {
        Array.Clear(_delay);
        Array.Fill(_box, 1f);
        _boxSum = _w;
        _dqHead = _dqCount = 0;
        _pos = _boxPos = 0;
        _frame = 0;
        _gain = 1f;
    }

    /// <summary>One stereo frame in, the frame from <see cref="LookAheadFrames"/> ago out (limited). Returns the gain applied to it.</summary>
    public float Process(float l, float r, out float outL, out float outR)
    {
        if (_d == 0) Configure(48000);
        float peak = Math.Max(Math.Abs(l), Math.Abs(r));
        float need = peak > Ceiling ? Ceiling / peak : 1f;

        // Sliding minimum of the needed gain over the last _w frames (monotonic deque, O(1) on average).
        int cap = _w + 1;
        while (_dqCount > 0 && _dqVal[(_dqHead + _dqCount - 1) % cap] >= need) _dqCount--;
        int tail = (_dqHead + _dqCount) % cap;
        _dqIdx[tail] = _frame; _dqVal[tail] = need; _dqCount++;
        while (_dqIdx[_dqHead] <= _frame - _w) { _dqHead = (_dqHead + 1) % cap; _dqCount--; }
        float min = _dqVal[_dqHead];

        // Moving average of the minimum over the same window: a smooth ramp that is at or under the gain every frame in the
        // window needs. The frame that leaves the delay line now (_d frames old) is in every one of those minimum windows.
        _boxSum += min - _box[_boxPos];
        _box[_boxPos] = min;
        if (++_boxPos == _w) { _boxPos = 0; _boxSum = 0; for (int i = 0; i < _w; i++) _boxSum += _box[i]; } // re-sum: no drift
        float avg = (float)(_boxSum / _w);

        // Release: down at once (already smoothed by the average), up slowly; never above the average.
        _gain = avg < _gain ? avg : _gain + (avg - _gain) * _release;

        int i2 = _pos * 2;
        float dl = _delay[i2], dr = _delay[i2 + 1];
        _delay[i2] = l; _delay[i2 + 1] = r;
        if (++_pos == _d) _pos = 0;
        _frame++;

        outL = dl * _gain;
        outR = dr * _gain;
        return _gain;
    }
}
