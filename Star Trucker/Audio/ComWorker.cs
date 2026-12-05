using System.Collections.Concurrent;

namespace SpotifyRadio.Audio;

/// <summary>
/// A dedicated MTA thread for all Core Audio COM calls, so Unity's main thread never
/// touches COM and never blocks on audio-device enumeration. Runs <see cref="Idle"/>
/// roughly every <see cref="IdleIntervalMs"/>.
/// </summary>
public sealed class ComWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private readonly Action<Exception> _onError;

    public Action? Idle { get; set; }
    public int IdleIntervalMs { get; set; } = 250;

    public ComWorker(string name, Action<Exception> onError)
    {
        _onError = onError;
        _thread = new Thread(Loop) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Post(Action action)
    {
        if (!_queue.IsAddingCompleted) _queue.Add(action);
    }

    /// <summary>Runs an action on the worker and waits for it (bounded).</summary>
    public bool Invoke(Action action, int timeoutMs)
    {
        if (_queue.IsAddingCompleted) return false;
        using var done = new ManualResetEventSlim(false);
        _queue.Add(() => { try { action(); } finally { done.Set(); } });
        return done.Wait(timeoutMs);
    }

    private void Loop()
    {
        long nextIdle = Environment.TickCount64 + IdleIntervalMs;
        while (!_queue.IsCompleted)
        {
            int wait = (int)Math.Max(0, nextIdle - Environment.TickCount64);
            try
            {
                if (_queue.TryTake(out var action, wait)) Run(action);
            }
            catch (InvalidOperationException) { break; } // completed

            if (Environment.TickCount64 >= nextIdle)
            {
                nextIdle = Environment.TickCount64 + IdleIntervalMs;
                if (Idle != null) Run(Idle);
            }
        }
    }

    private void Run(Action a)
    {
        try { a(); }
        catch (Exception e) { _onError(e); }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(2000);
    }
}
