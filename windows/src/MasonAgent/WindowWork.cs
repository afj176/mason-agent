using Mason.Code;
using Microsoft.UI.Dispatching;

namespace Mason;

/// <summary>What the window's queue and its timers call. A failure there goes to crash.txt and the window carries on
/// (docs/design/review-fixes.md §25); outside of this it would end the app.</summary>
static class WindowWork
{
    static readonly CodeCallGuard guard = new(App.Crashed);

    public static void Run(Action work) => guard.Run(work);
    public static Task Run(Func<Task> work) => guard.Run(work);
    /// <summary>Draws the parts of a page, each by itself. Returns the first reason why one could not be shown, or null.</summary>
    public static string? Draw(params Action[] parts) => guard.Draw(parts);

    /// <summary>Runs work on the window's thread once it is free. False when the window is gone.</summary>
    public static bool Later(this DispatcherQueue queue, Action work) => queue.Later(DispatcherQueuePriority.Normal, work);
    public static bool Later(this DispatcherQueue queue, Func<Task> work) => queue.Later(DispatcherQueuePriority.Normal, () => _ = guard.Run(work));
    public static bool Later(this DispatcherQueue queue, DispatcherQueuePriority priority, Action work) => queue.TryEnqueue(priority, () => guard.Run(work));
}
