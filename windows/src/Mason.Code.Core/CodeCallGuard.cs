namespace Mason.Code;

/// <summary>Work of the window that nobody waits for (docs/design/review-fixes.md §25): what a timer or the window's queue
/// calls, where an exception would end the app, and the parts of a page. A failure is written down, once for each kind, and
/// everything else goes on.</summary>
/// <param name="write">Writes a failure to crash.txt.</param>
public sealed class CodeCallGuard(Action<Exception> write)
{
    readonly HashSet<string> written = new(StringComparer.Ordinal);

    public void Run(Action work) { try { work(); } catch (Exception e) { Failed(e); } }
    public async Task Run(Func<Task> work) { try { await work(); } catch (Exception e) { Failed(e); } }

    public const string Undrawn = "Part of this page could not be shown. crash.txt in Mason's folder says why.";

    /// <summary>Draws the parts of a page, each by itself: a file one of them can't read never keeps the others from showing.
    /// Returns the first reason, for the status line, or null.</summary>
    public string? Draw(params Action[] parts)
    {
        string? reason = null;
        foreach (var part in parts)
            try { part(); }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { reason ??= e.Message; }
            catch (Exception e) { Failed(e); reason ??= Undrawn; }
        return reason;
    }

    void Failed(Exception e)
    {
        // What was cancelled has not failed.
        if (e is OperationCanceledException) return;
        // The same failure in the same place is one kind, whatever file or number its message names.
        if (written.Add(e.GetType().FullName + "\n" + e.StackTrace)) write(e);
    }
}
