using System.Net;
using System.Net.Sockets;

namespace Mason.Code;

/// <summary>The model server answered with an HTTP error. <see cref="RetryAfter"/> is the wait its Retry-After header asked for,
/// <see cref="Answer"/> what it wrote.</summary>
public class CodeModelHttpException(string message, HttpStatusCode status, TimeSpan? retryAfter = null, Exception? inner = null)
    : HttpRequestException(message, inner, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public string Answer { get; init; } = "";
}

/// <summary>The server refused a request because of its tools[] (docs/design/agent-loop.md §4): the coding agent asks again in
/// its JSON format and keeps using that format with this server and model. Never retried as a dropped connection.</summary>
public sealed class CodeToolsRejectedException(string message) : Exception(message);

/// <summary>The model's reply stopped before it ended: the connection went away mid-stream or the stream was cut off.</summary>
public sealed class CodeModelStreamCutException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>The server is there, but its answer never came: it took too long, or the connection went away first.</summary>
public sealed class CodeModelNoAnswerException(string message, Exception inner) : HttpRequestException(message, inner)
{
    public const string TooLong = "The model server took too long to answer.", Closed = "The model server closed the connection before it answered.";

    /// <summary>Whether a connection that was open went away, as opposed to no server at all.</summary>
    public static bool Lost(HttpRequestException error)
    {
        if (error.StatusCode != null || error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError) return false;
        if (error.HttpRequestError == HttpRequestError.ResponseEnded) return true;
        for (var cause = error.InnerException; cause != null; cause = cause.InnerException)
            if (cause is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }) return true;
        return false;
    }
}

/// <summary>The model server kept dropping one step after every retry (docs/design/harness-parity.md §2). The run pauses
/// with Continue (<see cref="CodeRunEnding.ModelDropped"/>), never ends as failed.</summary>
public sealed class CodeModelDroppedException(string message, Exception inner) : HttpRequestException(message, inner);

/// <summary>
/// docs/design/harness-parity.md §2: a dropped connection, an incomplete stream, a 5xx or a 429 retries the same step with
/// backoff (1, 2, 4, 8, 16 s; Retry-After wins), and the partial reply is thrown away. A server that is not there at all
/// (connection refused) is not a drop: it ends as model unavailable, as on Linux and macOS. The questions besides the reply
/// follow the same rule (docs/design/review-fixes.md §7), and one of those that takes too long counts as dropped.
/// </summary>
public static class CodeModelDrops
{
    /// <summary>The waits between tries after a drop, in seconds.</summary>
    public static readonly IReadOnlyList<int> Backoff = [1, 2, 4, 8, 16];
    /// <summary>The longest Retry-After Mason honours.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(120);
    /// <summary>How a wait is spent. Checks replace it so the backoff runs instantly.</summary>
    public static Func<TimeSpan, CancellationToken, Task> Wait { get; set; } = Task.Delay;

    /// <summary>Whether a failure is worth asking the same step again.</summary>
    public static bool IsDrop(Exception error) => error switch
    {
        CodeModelDroppedException => false,
        CodeModelStreamCutException or CodeModelNoAnswerException => true,
        _ when CodePromptRefusal.Of(error) != null => false, // the same prompt would be too long again
        HttpRequestException http when http.StatusCode is { } status => (int)status == 429 || (int)status >= 500 && (int)status <= 599,
        HttpRequestException http => http.HttpRequestError == HttpRequestError.InvalidResponse || CodeModelNoAnswerException.Lost(http),
        _ => false
    };

    /// <summary>The wait before try <paramref name="retry"/> (0-based): the server's Retry-After, else the backoff.</summary>
    public static TimeSpan Delay(Exception error, int retry) =>
        error is CodeModelHttpException { RetryAfter: { } asked } ? (asked < TimeSpan.Zero ? TimeSpan.Zero : asked > MaxRetryAfter ? MaxRetryAfter : asked)
            : TimeSpan.FromSeconds(Backoff[Math.Min(retry, Backoff.Count - 1)]);

    /// <summary>Runs one step, asking again after each drop. <paramref name="retrying"/> hears the try number (1–5) and the
    /// wait before it, so the caller throws away the partial reply and says what is happening. After the last retry a
    /// <see cref="CodeModelDroppedException"/> carries the last failure.</summary>
    public static async Task<T> Retry<T>(Func<Task<T>> step, Action<int, TimeSpan, Exception>? retrying, CancellationToken cancellation)
    {
        for (int retry = 0; ; retry++)
        {
            try { return await step().ConfigureAwait(false); }
            catch (Exception error) when (IsDrop(error) && !cancellation.IsCancellationRequested)
            {
                if (retry >= Backoff.Count)
                    throw new CodeModelDroppedException("The model server kept dropping this step (" + error.Message + "). Continue asks it again.", error);
                var wait = Delay(error, retry);
                retrying?.Invoke(retry + 1, wait, error);
                await Wait(wait, cancellation).ConfigureAwait(false);
            }
        }
    }
}
