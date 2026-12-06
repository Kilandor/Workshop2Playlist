using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace Workshop2Playlist;

/// <summary>
/// Runs work on Unity's main thread. Unity and game APIs (UI, playlist, messenger)
/// are not thread-safe, but StreamerBot events arrive on ZtreamerBot's listener
/// thread and async continuations can resume on thread-pool threads.
/// </summary>
public static class MainThread
{
    private static readonly ConcurrentQueue<Action> pending = new ConcurrentQueue<Action>();

    /// <summary>Queues an action to run on the main thread during Plugin.Update.</summary>
    public static void Run(Action action)
    {
        pending.Enqueue(action);
    }

    /// <summary>
    /// Await this to continue on the main thread, e.g. after an HTTP request.
    /// </summary>
    public static Task Switch()
    {
        var tcs = new TaskCompletionSource<bool>();
        Run(() => tcs.SetResult(true));
        return tcs.Task;
    }

    /// <summary>Called from Plugin.Update, which runs on the main thread.</summary>
    internal static void Drain()
    {
        while (pending.TryDequeue(out Action action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Utilities.Log($"Main thread action failed: {ex}", Utilities.LogLevel.Error);
            }
        }
    }
}
