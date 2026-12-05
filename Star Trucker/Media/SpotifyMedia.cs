using Windows.Media.Control;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using SessionManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;

namespace SpotifyRadio.Media;

/// <summary>
/// Talks to Spotify through Windows' Global System Media Transport Controls (the same thing the
/// volume flyout / media keys use): play, pause, next, previous, and now-playing metadata.
/// All members are safe to call from any thread; callbacks arrive on the thread pool.
/// </summary>
public sealed class SpotifyMedia
{
    private readonly Action<string> _log;
    private readonly Action<string> _verbose;
    /// <summary>Text the Windows media session's app id must contain (the CaptureApp setting).</summary>
    public string AppMatch { get; set; } = "Spotify";
    private readonly object _lock = new();
    private SessionManager? _manager;
    private Session? _session;
    private int _version;
    private bool _warnedNoSession;
    private bool _warnedFetch;

    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public bool IsPlaying { get; private set; }
    public bool HasSession => _session != null;
    /// <summary>Bumped whenever title/artist/playing state changes.</summary>
    public int Version => Volatile.Read(ref _version);

    public SpotifyMedia(Action<string> log, Action<string> verbose)
    {
        _log = log;
        _verbose = verbose;
    }

    public async Task InitAsync()
    {
        try
        {
            _manager = await SessionManager.RequestAsync();
            _manager.SessionsChanged += (_, _) => Rebind();
            Rebind();
        }
        catch (Exception e)
        {
            _log("Windows media controls unavailable: " + e.Message);
        }
    }

    /// <summary>Periodic safety net in case a change event was missed.</summary>
    public void Poll()
    {
        if (_manager == null) return;
        Task.Run(async () =>
        {
            if (_session == null) Rebind();
            await RefreshAsync();
        });
    }

    public void Play() => Send("play", s => s.TryPlayAsync().AsTask());
    public void Pause() => Send("pause", s => s.TryPauseAsync().AsTask());
    public void TogglePlayPause() => Send("play/pause", s => s.TryTogglePlayPauseAsync().AsTask());
    public void Next() => Send("next", s => s.TrySkipNextAsync().AsTask());
    public void Previous() => Send("previous", s => s.TrySkipPreviousAsync().AsTask());

    /// <summary>Blocking pause used at game shutdown (so Spotify doesn't resume on the speakers).</summary>
    public void PauseAndWait(int timeoutMs)
    {
        var s = _session;
        if (s == null) return;
        try { Task.Run(async () => await s.TryPauseAsync()).Wait(timeoutMs); }
        catch { /* best effort */ }
    }

    private void Send(string what, Func<Session, Task<bool>> op)
    {
        var s = _session;
        if (s == null)
        {
            Rebind();
            s = _session;
        }
        if (s == null)
        {
            _log($"Media '{what}' ignored: no '{AppMatch}' media session (is it open?)");
            return;
        }
        Task.Run(async () =>
        {
            try
            {
                if (!await op(s)) _log($"Spotify refused media command '{what}'.");
            }
            catch (Exception e) { _log($"Media command '{what}' failed: {e.Message}"); }
        });
    }

    private void Rebind()
    {
        try
        {
            var found = _manager?.GetSessions()
                .FirstOrDefault(x => x.SourceAppUserModelId?.IndexOf(AppMatch, StringComparison.OrdinalIgnoreCase) >= 0);
            lock (_lock)
            {
                if (ReferenceEquals(found, _session) ||
                    (found != null && _session != null && found.SourceAppUserModelId == _session.SourceAppUserModelId)) return;

                if (_session != null)
                {
                    _session.MediaPropertiesChanged -= OnPropsChanged;
                    _session.PlaybackInfoChanged -= OnPlaybackChanged;
                }
                _session = found;
                if (found != null)
                {
                    found.MediaPropertiesChanged += OnPropsChanged;
                    found.PlaybackInfoChanged += OnPlaybackChanged;
                    _warnedNoSession = false;
                    _log("Song info + controls: connected to " + found.SourceAppUserModelId);
                }
                else if (!_warnedNoSession)
                {
                    _warnedNoSession = true;
                    _log($"No '{AppMatch}' media session yet (song info appears once the app is open).");
                }
            }
            _ = RefreshAsync();
        }
        catch (Exception e) { _log("Media session rebind failed: " + e.Message); }
    }

    private void OnPropsChanged(Session s, MediaPropertiesChangedEventArgs e) => _ = RefreshAsync();
    private void OnPlaybackChanged(Session s, PlaybackInfoChangedEventArgs e) => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        var s = _session;
        if (s == null)
        {
            Set("", "", false);
            return;
        }
        try
        {
            var props = await s.TryGetMediaPropertiesAsync();
            var playing = s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            Set(props?.Title ?? "", props?.Artist ?? "", playing);
        }
        catch (Exception e)
        {
            // Session vanished (Spotify closed); SessionsChanged will rebind.
            if (!_warnedFetch) { _warnedFetch = true; _log("Spotify metadata fetch failed: " + e.Message); }
        }
    }

    private void Set(string title, string artist, bool playing)
    {
        lock (_lock)
        {
            if (title == Title && artist == Artist && playing == IsPlaying) return;
            if (title != Title || artist != Artist)
                _verbose($"Now playing: artist='{artist}' title='{title}' ({(playing ? "playing" : "paused")})");
            else
                _verbose($"Playback: {(playing ? "playing" : "paused")}");
            _warnedFetch = false;
            Title = title;
            Artist = artist;
            IsPlaying = playing;
            Interlocked.Increment(ref _version);
        }
    }
}
