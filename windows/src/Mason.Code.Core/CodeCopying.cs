using System.Runtime.InteropServices;

namespace Mason.Code;

/// <summary>Puts something on the clipboard (docs/design/review-fixes.md §25). Another program can hold it, mostly for a moment
/// only, so a few more tries follow. A copy that failed is said and never ends the app.</summary>
public static class CodeCopying
{
    public const string Busy = "Nothing was copied, because another program is using the clipboard. Try again.";
    const int Tries = 20;

    /// <summary>False when the clipboard stayed busy for a second.</summary>
    public static async Task<bool> Put(Action put, Func<TimeSpan, Task>? wait = null)
    {
        for (int turn = 1; ; turn++)
        {
            try { put(); return true; }
            catch (Exception e) when (e is COMException or UnauthorizedAccessException) { if (turn == Tries) return false; }
            await (wait ?? Task.Delay)(TimeSpan.FromMilliseconds(50));
        }
    }
}
