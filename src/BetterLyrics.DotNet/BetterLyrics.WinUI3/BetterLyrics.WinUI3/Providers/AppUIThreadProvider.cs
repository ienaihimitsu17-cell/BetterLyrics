using BetterLyrics.Core.Interfaces.Providers;
using Microsoft.UI.Dispatching;
using System;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Providers;

/// <summary>
/// Singleton Provider
/// </summary>
public class AppUIThreadProvider : IAppUIThreadProvider
{
    private static DispatcherQueue? _dispatcherQueue;

    public void Initialize(object? obj)
    {
        _dispatcherQueue = obj as DispatcherQueue ?? throw new ArgumentNullException(nameof(obj));
    }

    // App.OnLaunched creates the tray window before calling Initialize, so code running while that
    // window is built (on the UI thread) can get here first; fall back to the current thread's queue.
    private static DispatcherQueue GetQueue() =>
        _dispatcherQueue ??= DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("DispatcherQueue is not initialized.");

    public void Execute(Action action)
    {
        var queue = GetQueue();
        if (queue.HasThreadAccess)
        {
            action();
            return;
        }
        queue.TryEnqueue(() => action());
    }

    public Task RunAsync(Action action)
    {
        var queue = GetQueue();
        var tcs = new TaskCompletionSource();
        queue.TryEnqueue(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }
}