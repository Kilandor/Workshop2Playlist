using System.Threading.Tasks;

namespace Workshop2Playlist;

public static class TaskExtensions
{
    /// <summary>
    /// Runs a task without awaiting it, but logs any exception it throws
    /// instead of letting it disappear as an unobserved task exception.
    /// </summary>
    public static void Forget(this Task task, string context)
    {
        task.ContinueWith(
            t => Utilities.Log($"{context} failed: {t.Exception?.GetBaseException()}", Utilities.LogLevel.Error),
            TaskContinuationOptions.OnlyOnFaulted);
    }
}
