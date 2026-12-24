using System.Text;

namespace Mason.Code;

/// <summary>What the user changes in the design's files, in the Design tab or with /design. Every file a change is about to write is read
/// before the first one is written, so that Undo can bring each of them back. When one can't be read, or is no UTF-8 text, all of them stay
/// as they are and nothing is recorded (docs/design/review-fixes.md §2). The words of the error say why.</summary>
public static partial class CodeDesign
{
    /// <summary>The text of a design file, without its byte order mark; null when there is none. With <paramref name="write"/>, one that can't be
    /// written is an error too, while nothing has changed yet.</summary>
    public static string? TextOf(string workspace, string path, bool write = false) => Found(workspace, path, write)?.Text;

    static string Needed(string workspace, string path, bool write = true) => TextOf(workspace, path, write) ?? throw new IOException(Normalize(path) + " is not there any more.");

    static (string Text, bool Marked)? Found(string workspace, string path, bool write)
    {
        path = Normalize(path);
        string? at = null; byte[] bytes;
        try
        {
            var full = at = Full(workspace, path);
            if (!Path.Exists(full)) return null;
            using var file = new FileStream(full, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read, FileShare.Read);
            if (file.Length > CodeWorkspace.FileLimit) bytes = []; else { bytes = new byte[file.Length]; file.ReadExactly(bytes); }
            if (file.Length > bytes.Length) throw new InvalidDataException(path + " is larger than 2 MiB.");
        }
        catch (InvalidDataException e) { throw new IOException(e.Message, e); }
        // A path that Mason doesn't follow says so itself.
        catch (Exception e) when (e is IOException || at != null && e is UnauthorizedAccessException) { throw new IOException(CodeToolFailure.CouldNot(path, at ?? Path.Combine(workspace, path), write ? "written" : "read", e), e); }
        bool marked = bytes is [0xEF, 0xBB, 0xBF, ..];
        try { if (!bytes.Contains((byte)0)) return (new UTF8Encoding(false, true).GetString(bytes.AsSpan(marked ? 3 : 0)), marked); }
        catch (DecoderFallbackException) { }
        throw new IOException(path + " is not UTF-8 text.");
    }

    /// <summary>Writes a design file as Mason writes every file of the project: whole, or it stays as it was. One that was there keeps its byte
    /// order mark and the way its lines end. Returns the text it has now.</summary>
    internal static string Write(string workspace, string path, string text)
    {
        var was = Found(workspace, path, write: true); var full = Full(workspace, path); path = Normalize(path);
        if (was?.Text is { } before && before.Contains('\n'))
        {
            if (!before.Contains("\r\n", StringComparison.Ordinal)) text = text.Replace("\r\n", "\n");
            else if (!before.Replace("\r\n", "").Contains('\n')) text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        }
        var bytes = CodeWorkspace.TextBytes(text, was?.Marked == true);
        if (bytes.Length > CodeWorkspace.FileLimit) throw new IOException(path + " would be larger than 2 MiB.");
        try
        {
            if (was == null) { CodeExperiment.Put(new MemoryStream(bytes), full, null); return text; }
            using var file = new FileStream(full, FileMode.Open, FileAccess.Write, FileShare.Read);
            // The room for a longer text is taken first, so on a full disk the file stays as it was.
            if (bytes.Length > file.Length) file.SetLength(bytes.Length);
            file.Write(bytes); file.SetLength(bytes.Length); file.Flush(true);
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new IOException(CodeToolFailure.CouldNot(path, full, "written", e), e); }
    }

    /// <summary>One change of the user's to one or more pages. <paramref name="change"/> gives a page's new text, and <paramref name="action"/>
    /// what is noted for it. Returns the pages that are another now.</summary>
    public static string[] Change(CodeStore store, CodeSession session, IEnumerable<string> pages, Func<string, string, string> change, Func<string, string> action)
    {
        var all = pages.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Select(page => (Page: page, Before: Needed(session.Workspace, page))).ToArray()
            .Select(p => (p.Page, p.Before, After: change(p.Page, p.Before))).Where(p => p.After != p.Before).ToArray();
        foreach (var (page, before, after) in all) Record(store, session, page, before, Write(session.Workspace, page, after), action(page));
        var changed = all.Select(p => p.Page).ToArray();
        Raise(session.Workspace, changed);
        return changed;
    }

    /// <summary>Edit text, as the user's change. False when that text is not exactly once in the page.</summary>
    public static bool EditText(CodeStore store, CodeSession session, string frame, string oldText, string newText)
    {
        var before = TextOf(session.Workspace, frame);
        if (!EditText(session.Workspace, frame, oldText, newText)) return false;
        Record(store, session, frame, before, TextOf(session.Workspace, frame), "Changed text in " + frame);
        return true;
    }

    /// <summary>Keep on Look, as the user's change. Returns how many values it wrote.</summary>
    public static int KeepLook(CodeStore store, CodeSession session, string file, IReadOnlyList<(string Name, string Value)> values)
    {
        var before = TextOf(session.Workspace, file);
        int kept = KeepLook(session.Workspace, file, values);
        Record(store, session, file, before, TextOf(session.Workspace, file), DesignLook.Kept(kept, Path.GetFileName(file)));
        return kept;
    }

    /// <summary>Keep on the knobs, as the user's change. Returns why one of them could not be kept, null when all were.</summary>
    public static string? KeepKnobs(CodeStore store, CodeSession session, IReadOnlyList<(DesignKnob Knob, string Value)> knobs)
    {
        foreach (var file in knobs.Select(k => Normalize(k.Knob.File)).Distinct(StringComparer.OrdinalIgnoreCase)) Needed(session.Workspace, file);
        string? missed = null;
        foreach (var (knob, value) in knobs)
            try
            {
                var before = TextOf(session.Workspace, knob.File);
                var file = KeepKnob(session.Workspace, knob, value);
                NoteForModel(session, Words.KnobKept(knob.Variable, value, file));
                Record(store, session, file, before, TextOf(session.Workspace, file), "Kept " + knob.Label + " in " + file);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { missed = e.Message; }
        return missed;
    }

    /// <summary>Restore, as the user's change: a page is as one of its versions again.</summary>
    public static void Restore(CodeStore store, CodeSession session, string frame, DesignVersion version)
    {
        string text;
        try { text = DesignVersions.Read(session.Workspace, frame, version.File); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw new IOException("That version is not there any more.", e); }
        var before = TextOf(session.Workspace, frame);
        Record(store, session, frame, before, Write(session.Workspace, frame, text), Words.Restored(frame, version));
        Raise(session.Workspace, [Normalize(frame)]);
    }

    /// <summary>Keep this one, as the user's change: each file it moves is in Changes, and Undo can bring it back. Returns the page the variant
    /// takes the place of.</summary>
    public static string KeepVariant(CodeStore store, CodeSession session, string chosen)
    {
        var changed = KeepVariant(session.Workspace, chosen, out var original, out var before);
        NoteForModel(session, Words.VariantKept(Normalize(chosen), original));
        foreach (var path in changed)
        {
            var was = before.GetValueOrDefault(path);
            Record(store, session, path, was?.Text, TextOf(session.Workspace, path), "Kept " + Path.GetFileName(chosen) + " as " + Path.GetFileName(original), was?.Marked == true);
        }
        return original;
    }
}
