using System.Globalization;
using System.Net.Http;

namespace Mason;

/// <summary>Hugging Face's answer says nothing about the file: it didn't come in time, the server has trouble, or an
/// address it gave has run out. Asking again can help.</summary>
public sealed class HubSilentException(Exception? inner = null) : IOException("Hugging Face didn’t answer.", inner);
/// <summary>The server has no bytes where the kept part ends: the file isn't the one the part came from.</summary>
public sealed class HubRangeException() : IOException("Hugging Face has no more of this file.");
/// <summary>The bytes stopped coming before the file was whole.</summary>
public sealed class ConnectionLostException(Exception? inner = null) : IOException("Connection lost.", inner);

/// <summary>
/// How a download goes on after a break (docs/design/review-fixes.md §21). It never deletes what it has. "Too many
/// requests" waits as long as the server says; a dropped connection is tried again after 1, 2, 4, 8 and 16 seconds, and
/// the count starts over when bytes arrive. After that it stops and Retry goes on from the same place.
/// </summary>
public sealed class DownloadRetry
{
    static readonly int[] Waits = [1, 2, 4, 8, 16];
    public const string Full = "The disk is full. Free some space, then retry.";
    public const string Changed = "The file changed on Hugging Face. Starting over.";
    public const string NotContinued = "Hugging Face sent the file from the beginning. Starting over.";
    int tries;

    /// <summary>Bytes arrived, so the connection works.</summary>
    public void Arrived() => tries = 0;
    /// <summary>What went wrong and how long to wait before asking again. Null when only the person can help.</summary>
    public (string What, TimeSpan Wait)? Next(Exception e)
    {
        if (What(e) is not { } what) return null;
        var named = (e as HubBusyException)?.Wait;
        // A server that names a time is waited for however often it does; the series is the least that is waited.
        if (named == null && tries >= Waits.Length) return null;
        var wait = TimeSpan.FromSeconds(Waits[Math.Min(tries, Waits.Length - 1)]); tries++;
        return (what, named > wait ? named.Value : wait);
    }
    static string? What(Exception e) => e switch
    {
        ConnectionLostException or HttpRequestException => "Connection lost.",
        HubSilentException => e.Message,
        HubBusyException => "Hugging Face asked Mason to wait.",
        _ => null
    };
    /// <summary>"Connection lost. Trying again in 8 seconds."</summary>
    public static string Line(string what, int seconds) => what + " Trying again " + (seconds > 0 ? "in " + Time(seconds) : "now") + ".";
    static string Time(int seconds)
    {
        var (count, unit) = seconds < 120 ? (seconds, "second") : seconds < 7200 ? ((seconds + 59) / 60, "minute") : ((seconds + 3599) / 3600, "hour");
        return count.ToString(CultureInfo.InvariantCulture) + " " + unit + (count == 1 ? "" : "s");
    }

    /// <summary>What a download that stopped says. Raw messages stay out of it: they can hold signed addresses.</summary>
    public static string Stopped(Exception e) => e switch
    {
        _ when DiskFull(e) => Full,
        _ when What(e) is { } what => what + " What is here so far is kept.",
        InvalidDataException => e.Message,
        // Windows' own words come with its own code; a sentence Mason wrote has the plain one.
        UnauthorizedAccessException => Unusable,
        IOException when e.HResult != PlainIo => Unusable,
        IOException when !e.Message.Contains("http", StringComparison.OrdinalIgnoreCase) => e.Message,
        _ => "The download stopped. What is here so far is kept."
    };
    const int PlainIo = unchecked((int)0x80131620);
    const string Unusable = "The download folder can't be used right now. Check that it is still there and that you may write to it, then retry.";
    /// <summary>The disk, or this person's share of it, has no room left.</summary>
    public static bool DiskFull(Exception e) => e is IOException && (e.HResult & 0xffff) is 112 or 39 or 1295;
    /// <summary>A full disk has no room for Mason's own small files either, such as the list of downloads. The last bit of
    /// the file that filled it makes some; it is fetched again with the rest.</summary>
    public static void MakeRoom(string file)
    {
        try { using var part = new FileStream(file, FileMode.Open, FileAccess.Write); part.SetLength(Math.Max(0, part.Length - 256 * 1024)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
