using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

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
    /// The continuation is always queued and run by Drain, so it can never resume on the calling
    /// thread (a completed TaskCompletionSource could, if Drain finished it before the await).
    /// </summary>
    public static SwitchAwaitable Switch() => default;

    public readonly struct SwitchAwaitable : ICriticalNotifyCompletion
    {
        public SwitchAwaitable GetAwaiter() => this;
        public bool IsCompleted => false;
        public void GetResult() { }
        public void OnCompleted(Action continuation) => Run(continuation);
        public void UnsafeOnCompleted(Action continuation) => Run(continuation);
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
