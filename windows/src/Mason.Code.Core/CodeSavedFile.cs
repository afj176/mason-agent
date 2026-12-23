using System.Collections.Concurrent;
using System.Text.Json;

namespace Mason.Code;

/// <summary>docs/design/review-fixes.md §26: a saved file that can't be read is never written over, because everything in it
/// would be lost. What the user entered (connections, servers, rules, lists of apps and sites) stays as it is: the change
/// is refused and the file named. What Mason remembers for itself is put aside under another name, and a new file begins.</summary>
public static class CodeSavedFile
{
    /// <summary>What this program could not read the last time it tried. It has only defaults in memory then, and they are
    /// not to be saved, also when the file can be read again by now.</summary>
    static readonly ConcurrentDictionary<string, bool> unread = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the file holds, or null when there is none yet or nothing in it. An <see cref="IOException"/> that
    /// names the file when it can't be read as that.</summary>
    /// <param name="what">What is in it, in the user's words: "The saved connections".</param>
    public static T? Read<T>(string path, string what, JsonSerializerOptions? options = null) where T : class
    {
        try { return Look<T>(path, options); }
        catch (Exception e) when (Unreadable(e)) { throw new IOException(what + " could not be read: " + Path.GetFileName(path) + ".", e); }
    }

    /// <summary>For a list on screen: the line that says its file could not be read, or null when it can. Without that line
    /// the list would only look empty.</summary>
    public static string? Problem<T>(string path, string what, JsonSerializerOptions? options = null) where T : class
    {
        try { Read<T>(path, what, options); return null; }
        catch (IOException e) { return e.Message; }
    }

    /// <summary>What the file holds before a change to it: the error says that nothing was changed, and where the file is.</summary>
    public static T? ToChange<T>(string path, string what, JsonSerializerOptions? options = null) where T : class
    {
        try { return Look<T>(path, options); }
        catch (Exception e) when (Unreadable(e)) { throw Refused(what, path, e); }
    }

    /// <summary>Replaces the file with what the program has in memory.</summary>
    public static void Write<T>(string path, T value, string what, JsonSerializerOptions? options = null) where T : class
    {
        if (unread.ContainsKey(path)) throw Refused(what, path);
        ToChange<T>(path, what, options);
        ModelRecords.WriteAtomic(path, JsonSerializer.Serialize(value, options));
    }

    /// <summary>For what Mason remembers for itself: what the file holds. One that can't be understood is put aside, and
    /// then there is none.</summary>
    /// <param name="aside">The name it was given.</param>
    public static T? ReadOrPutAside<T>(string path, out string? aside, JsonSerializerOptions? options = null) where T : class
    {
        aside = null;
        try { return Look<T>(path, options); }
        catch (Exception e) when (Unreadable(e) && e is not (IOException or UnauthorizedAccessException)) { }
        for (int number = 1; ; number++)
        {
            aside = Path.GetFileNameWithoutExtension(path) + ".damaged" + (number == 1 ? "" : "-" + number) + Path.GetExtension(path);
            var kept = Path.Combine(Path.GetDirectoryName(path)!, aside);
            if (File.Exists(kept)) continue;
            File.Move(path, kept); unread.TryRemove(path, out _); return null;
        }
    }
    public static T? ReadOrPutAside<T>(string path, JsonSerializerOptions? options = null) where T : class => ReadOrPutAside<T>(path, out _, options);

    static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidOperationException;
    static IOException Refused(string what, string path, Exception? why = null) => new(what + " could not be read, so nothing was changed. Repair or remove this file first: " + path, why);

    static T? Look<T>(string path, JsonSerializerOptions? options) where T : class
    {
        try
        {
            // After a power cut a file can be there without its content. Then nothing is lost by writing it again.
            var text = Text(path)?.Trim('\0');
            var saved = string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<T>(text, options);
            unread.TryRemove(path, out _);
            return saved;
        }
        catch (Exception e) when (Unreadable(e)) { unread[path] = true; throw; }
    }

    /// <summary>Waits a moment for a file that another program has open, such as the other Mason while it saves.</summary>
    static string? Text(string path)
    {
        for (int attempt = 0; ; attempt++)
            try
            {
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                return reader.ReadToEnd();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 5) { Thread.Sleep(40); }
    }
}
