using System.Collections.Concurrent;

namespace Flow.Services;

/// <summary>
/// Flow's one UI thread. Work from other threads (media events, timers, awaits) is queued here and
/// runs between window messages, so every window and the browser engine are touched from one thread.
/// </summary>
internal sealed class UiThread : SynchronizationContext
{
    const uint WM_RUN = Native.WM_APP + 5;

    readonly MessageWindow _host;
    readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    readonly int _threadId = Environment.CurrentManagedThreadId;

    public static new UiThread Current { get; private set; } = null!;

    public UiThread(MessageWindow host)
    {
        _host = host;
        Current = this;
        host.Message += (msg, _, _) =>
        {
            if (msg != WM_RUN) return false;
            Drain();
            return true;
        };
    }

    public bool IsCurrent => Environment.CurrentManagedThreadId == _threadId;

    public override void Post(SendOrPostCallback d, object? state)
    {
        _queue.Enqueue((d, state));
        Native.PostMessage(_host.Handle, WM_RUN, 0, 0);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (IsCurrent) { d(state); return; }
        using var done = new ManualResetEventSlim();
        Post(_ => { try { d(state); } finally { done.Set(); } }, null);
        done.Wait();
    }

    public override SynchronizationContext CreateCopy() => this;

    public static void Run(Action action) => Current.Post(_ => action(), null);

    /// <summary>Calls <paramref name="action"/> on the UI thread every <paramref name="interval"/>.</summary>
    public static IDisposable Every(TimeSpan interval, Action action) =>
        new Timer(_ => Run(action), null, interval, interval);

    /// <summary>Calls <paramref name="action"/> on the UI thread once, after <paramref name="delay"/>.</summary>
    public static void After(TimeSpan delay, Action action)
    {
        Timer? t = null;
        t = new Timer(_ => { Run(action); t?.Dispose(); }, null, delay, Timeout.InfiniteTimeSpan);
    }

    void Drain()
    {
        while (_queue.TryDequeue(out var work))
        {
            try { work.Callback(work.State); }
            catch (Exception ex) { Log.Write($"ui work failed: {ex}"); }
        }
    }
}
