using System.ComponentModel;
using System.Text.Json;
using Microsoft.Playwright;

namespace Mason.Code;

/// <summary>What a call that went wrong says to the model and in the thread (docs/design/review-fixes.md §7). Whatever a
/// tool ran into is that call's result, and the run goes on.</summary>
static class CodeToolFailure
{
    public const string TookTooLong = "This did not finish in the time Mason gives it, so it was stopped. Try something smaller, or another way.";
    public const string PageMoved = "The page moved on while it was being read. Read it again now that it has settled.";
    public const string PageClosed = "The page was closed.";
    public const string Internal = "Mason ran into a problem of its own with this step, so it may not have finished. Check what changed before you go on.";

    public static string Words(Exception error) => error switch
    {
        // A tool's own time limit. The user's Stop and the run's limit never come here.
        OperationCanceledException => TookTooLong,
        PlaywrightException when Moved(error) => PageMoved,
        PlaywrightException when error.Message.Contains("Target closed", StringComparison.Ordinal) || error.Message.Contains("has been closed", StringComparison.Ordinal) => PageClosed,
        PlaywrightException or TimeoutException => FirstLine(error.Message, TookTooLong),
        AggregateException { InnerException: { } inner } => Words(inner),
        _ when Known(error) => error.Message,
        _ => Internal
    };

    /// <summary>Whether the page went to another address, or was replaced, while a script was reading it.</summary>
    public static bool Moved(Exception error) => error is PlaywrightException &&
        (error.Message.Contains("Execution context was destroyed", StringComparison.Ordinal) || error.Message.Contains("Cannot find context with specified id", StringComparison.Ordinal));

    /// <summary>What a tool says in its own words: a missing file, a refusal, a wrong argument, a server that is down. Anything
    /// else is a mistake in Mason, which goes to the diagnostic log too.</summary>
    public static bool Known(Exception error) => error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or InvalidOperationException
        or FormatException or KeyNotFoundException or JsonException or Win32Exception or HttpRequestException or TimeoutException or OperationCanceledException or PlaywrightException or NotSupportedException
        && error is not ObjectDisposedException;

    static string FirstLine(string text, string otherwise)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length == 0 ? otherwise : line;
    }
}
