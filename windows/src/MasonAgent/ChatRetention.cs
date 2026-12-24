using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mason;

/// <summary>Words of an older message that stay as they were written, beside the summary of the rest.</summary>
public sealed record ChatRetainedFact(Guid Turn, string Role, string Quote, string SourceTurns = "");

/// <summary>What a shortened conversation keeps word for word: the user's own messages, the newest first, as far as they have
/// room. Names, numbers and decisions mostly stand there, so they survive a summary that misses them.</summary>
public static class ChatRetention
{
    /// <summary>1 kept every sentence as a quote, under a seal; such a summary is still read.</summary>
    public const int Version = 2;
    const int LongestQuote = 400;

    /// <summary>The user's words in these exchanges, oldest first, up to this many characters.</summary>
    public static List<ChatRetainedFact> Words(IReadOnlyList<ChatHistoryPair> pairs, int characters)
    {
        var words = new List<ChatRetainedFact>();
        foreach (var pair in pairs.Reverse())
        {
            var quote = Clipped(string.Join(' ', pair.User.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), LongestQuote).Replace('\n', ' ');
            if (quote.Length == 0) continue;
            if ((characters -= quote.Length) < 0) break;
            words.Add(new(pair.User.Id, "user", quote, pair.EndIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        words.Reverse(); return words;
    }
    /// <summary>These exchanges as the text a summary is written from. A long message gives up its middle.</summary>
    public static string Source(IEnumerable<ChatHistoryPair> pairs, int longest)
    {
        var text = new StringBuilder();
        foreach (var pair in pairs)
        {
            text.Append("USER (message ").Append(pair.EndIndex).Append("):\n").Append(Clipped(pair.User.RequestText.Length > 0 ? pair.User.RequestText : pair.User.Text, longest));
            text.Append("\nASSISTANT (message ").Append(pair.EndIndex + 1).Append("):\n").Append(Clipped(pair.Assistant.Text, longest)).Append('\n');
        }
        return text.ToString();
    }
    public static string Clipped(string text, int longest)
    {
        if (text.Length <= longest) return text;
        int end = longest / 4, start = longest - end, tail = text.Length - end;
        if (char.IsHighSurrogate(text[start - 1])) start--;
        if (char.IsLowSurrogate(text[tail])) tail++;
        return text[..start] + "\n[… " + (tail - start).ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " characters left out …]\n" + text[tail..];
    }
    public static string Memory(string summary, IReadOnlyList<ChatRetainedFact> words) => words.Count == 0 ? summary :
        summary + "\n\nWritten in those messages, oldest first:\n" + string.Join("\n", words.Select(w => "- " + (w.Role == "user" ? "User" : "Assistant") + ": " + w.Quote));

    static string Seal(ChatCompactionSnapshot snapshot) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { version = 1, snapshot.SourceHash, snapshot.Summary, snapshot.ProtectedFacts, snapshot.ValidationAudits, snapshot.RestoredFacts, snapshot.ExtractiveBatches })));
    public static bool Usable(ChatCompactionSnapshot snapshot) => snapshot.RetentionVersion == Version ||
        snapshot.RetentionVersion == 1 && snapshot.ValidationAudits > 0 && snapshot.ProtectedFacts is not null && snapshot.ValidationHash == Seal(snapshot);
}
