namespace Mason.Code;

/// <summary>
/// Where a file's change begins in the list of changed files (docs/design/review-fixes.md §2): at the version the user last
/// edited, so "Undo file" never goes past it. While the file is as Mason's own work left it, an edit belongs to the change it
/// has. Commands, hooks and helpers are Mason's own work too: what they make of a file is part of its change.
/// </summary>
sealed class CodeOwnVersions(CodeSession session, CodeWorkspace scope, CodeUserSaves? saves)
{
    /// <summary>The hash of no file, and of one that can't be read.</summary>
    const string None = "-", Unreadable = "?";
    /// <summary>When a file was last found to be Mason's own.</summary>
    readonly Dictionary<CodeChange, (DateTime, long)> own = [];
    /// <summary>Versions of the user's, as a step of Mason's found them.</summary>
    readonly Dictionary<CodeChange, Theirs> theirs = [];
    sealed record Theirs((DateTime, long) At, string Hash, string? Text, bool Bom);

    /// <summary>The request at work, once it has begun: its hooks can run before that.</summary>
    public CodeTurn? Request { get; set; }

    public bool For(CodeSession other) => session == other;

    static CodeChange? Current(CodeSession session, string path) => session.Changes.LastOrDefault(c => !c.Restored && c.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
    static bool IsOwn(CodeChange change, string now)
    {
        string after = change.AfterMissing ? None : change.AfterHash;
        return change.Own == null ? now == after : change.Own.Length > 0 && (now == after || now == change.Own);
    }

    /// <summary>The hash of a file as Mason left it, its commands and hooks included. Null: no file.</summary>
    internal static string? Left(CodeChange change) => change.Own is { Length: > 0 } own ? own == None ? null : own : change.AfterMissing ? null : change.AfterHash;

    /// <summary>Whether a file with this text is as the change left it.</summary>
    internal static bool Same(CodeChange change, string? text) => change.AfterMissing ? text == null
        : text != null && (text == change.After || IsOwn(change, HashOf(text, false)) || IsOwn(change, HashOf(text, true)));

    /// <summary>The same for what a request notes about its own edit of the file.</summary>
    internal static bool Same(TurnEdit edit, string? text) => text == null ? edit.AfterHash.Length == 0 : edit.AfterHash == HashOf(text, false) || edit.AfterHash == HashOf(text, true);

    static string HashOf(string text, bool bom) => CodeProtocol.Hash(CodeWorkspace.TextBytes(text, bom));

    /// <summary>Before a step in which Mason's own work can change files without an edit tool: a command, a workflow or a hook. A
    /// helper has such steps of its own, and what it changes is its parent's work.</summary>
    public void Work()
    {
        foreach (var change in Open())
        {
            var at = At(change.Path);
            if (own.TryGetValue(change, out var mine) && mine == at || theirs.TryGetValue(change, out var known) && known.At == at) continue;
            var now = Hash(change.Path);
            own.Remove(change); theirs.Remove(change);
            if (IsOwn(change, now)) { own[change] = at; continue; }
            var file = Text(change.Path);
            theirs[change] = new(at, now, file?.Content, file?.Bom == true);
        }
    }

    /// <summary>The file, when it is one that can be read as text.</summary>
    CodeFile? Text(string path)
    {
        try { return scope.Read(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { return null; }
    }

    /// <summary>After that step.</summary>
    public void Done()
    {
        foreach (var change in Open())
        {
            var at = At(change.Path);
            if (theirs.TryGetValue(change, out var known)) { if (known.At != at && !Begins(change, known, at)) theirs[change] = known with { At = at }; continue; }
            if (own.TryGetValue(change, out var mine) && mine == at) continue;
            Follow(change); own[change] = at;
        }
    }

    /// <summary>The step made something else of a version of the user's: a new change begins there, as with an edit.</summary>
    bool Begins(CodeChange change, Theirs found, (DateTime, long) at)
    {
        // One that is no text can't be shown as a change.
        if (found.Text == null && found.Hash != None || Hash(change.Path) == found.Hash) return false;
        bool gone = found.Text == null, saved = saves?.Saved(change.Path, found.Text, found.Bom) == true;
        var began = new CodeChange { Path = change.Path, Before = found.Text, BeforeBom = found.Bom, After = found.Text ?? "", AfterHash = gone ? "" : found.Hash, AfterMissing = gone, FromSave = saved };
        theirs.Remove(change);
        // The one of the session a helper works for is closed when the helper's work joins it.
        if (session.Changes.Contains(change)) CodeFileEdit.Close(change);
        session.Changes.Add(began);
        int i = Request?.Edits.FindIndex(e => e.Path.Equals(change.Path, StringComparison.OrdinalIgnoreCase)) ?? -1;
        if (i >= 0 && saved) Request!.Edits[i] = new(change.Path, found.Text, found.Bom, began.AfterHash) { Saved = true };
        Follow(began); own[began] = at;
        return true;
    }

    /// <summary>What the step made of a file is Mason's version of it from now on: "Undo file", its parts, the lines shown and the
    /// commit after the run all start from that one. A file that is no text any more is known by its hash.</summary>
    void Follow(CodeChange change)
    {
        string now = Hash(change.Path), was = change.AfterMissing ? None : change.AfterHash;
        if (now == was) { change.Own = null; return; }
        if (now != Unreadable) { Follow(Request, change.Path, was, now); Follow(session.HelperParent?.Turns.LastOrDefault(t => t.Role == "user"), change.Path, was, now); }
        var file = now == None ? null : Text(change.Path);
        if (now != None && file?.Sha256 != now) { change.Own = now; return; }
        // A kept file Mason changes again is undecided again.
        (change.After, change.AfterHash, change.AfterMissing, change.Own, change.Decision) = (file?.Content ?? "", file?.Sha256 ?? "", file == null, null, null);
        // One that Mason made and removed again is no change.
        if (file == null && change.Before == null) change.Restored = true;
    }

    /// <summary>The same for what a request notes about its own edit of the file.</summary>
    static void Follow(CodeTurn? request, string path, string was, string now)
    {
        int i = request?.Edits.FindIndex(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && (e.AfterHash.Length == 0 ? None : e.AfterHash) == was) ?? -1;
        if (i < 0) return;
        if (now == None && request!.Edits[i].Before == null) request.Edits.RemoveAt(i);
        else request!.Edits[i] = request.Edits[i] with { AfterHash = now == None ? "" : now };
    }

    /// <summary>The change an edit of a file belongs to. <paramref name="found"/> is the file as the edit finds it, null without one.
    /// When that is a version of the user's, a new change begins there and the one before it counts as kept.</summary>
    public CodeFileEdit Edit(CodeTurn turn, string path, CodeFile? found, CodeUserSaves.Writing? writing)
    {
        writing?.Found(path);
        var now = found?.Sha256 ?? None; var change = Current(session, path);
        var edit = new CodeFileEdit(session, turn, path, change, () => Hash(path) == now, writing);
        if (change != null && IsOwn(change, now)) { own.Remove(change); edit.GoOn(); return edit; }
        edit.Begin(found?.Content, found?.Bom == true, saves?.Saved(path, found?.Content, found?.Bom == true) == true);
        // A helper's first edit of a file may go on with the change the session it works for has.
        edit.Change.GoesOn = change == null && session.HelperParent is { } parent && Current(parent, path) is { } before && IsOwn(before, now);
        return edit;
    }

    /// <summary>Takes over a change a helper made.</summary>
    public void Join(CodeChange change)
    {
        var mine = Current(session, change.Path);
        if (mine != null && change.GoesOn)
        {
            (mine.After, mine.AfterHash, mine.AfterMissing, mine.Own, mine.Decision) = (change.After, change.AfterHash, change.AfterMissing, change.Own, null);
            return;
        }
        if (mine != null) CodeFileEdit.Close(mine);
        session.Changes.Add(change);
    }

    /// <summary>The changes still open; for a helper, those of the session it works for as well, until it has one of its own for that file.</summary>
    CodeChange[] Open() => session.Changes.Concat(session.HelperParent?.Changes.Where(c => Current(session, c.Path) == null) ?? []).Where(c => !c.Restored).ToArray();

    // These two only look, at every changed file around every step, so they do without the check of each folder on the way.
    (DateTime, long) At(string path)
    {
        try { var info = new FileInfo(Path.Combine(scope.Root, path)); return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (default, -1); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return (default, -2); }
    }

    string Hash(string path)
    {
        var full = Path.Combine(scope.Root, path);
        return File.Exists(full) ? CodeSnapshots.CurrentHash(full) is { Length: > 0 } hash ? hash : Unreadable : None;
    }
}

/// <summary>One edit of a file: the change it belongs to, what the request notes about it, and the way back when the file
/// could not be written.</summary>
sealed class CodeFileEdit(CodeSession session, CodeTurn turn, string path, CodeChange? earlier, Func<bool> untouched, CodeUserSaves.Writing? saves)
{
    readonly TurnEdit? noted = turn.Edits.FirstOrDefault(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
    readonly (string, string, bool, string?, string?) was = earlier == null ? default : (earlier.After, earlier.AfterHash, earlier.AfterMissing, earlier.Own, earlier.Decision);
    bool writing;
    public CodeChange Change { get; private set; } = null!;

    // A kept file Mason changes again is undecided again.
    internal void GoOn() { Change = earlier!; Change.Decision = null; Change.Own = null; }

    internal void Begin(string? before, bool bom, bool saved)
    {
        if (earlier != null) Close(earlier);
        session.Changes.Add(Change = new() { Path = path, Before = before, BeforeBom = bom, FromSave = saved });
    }

    internal static void Close(CodeChange change) { change.Restored = true; change.Decision = CodeChangeDecisions.Kept; }

    /// <summary>Notes the edit right before the file is written, or removed (null), so that it is known if Mason is stopped then.</summary>
    public void Writing(CodeFile? original, string? text)
    {
        writing = true;
        if (Change == earlier || !Change.FromSave) CodeRewind.Record(turn, path, original, text);
        else
        {
            // The user saved the file while the request worked, so its part of it begins at that version, like the change.
            var now = new TurnEdit(path, Change.Before, Change.BeforeBom, text == null ? "" : CodeProtocol.Hash(CodeWorkspace.Bytes(text, original?.Bom == true))) { Saved = true };
            int at = turn.Edits.FindIndex(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (at < 0) turn.Edits.Add(now); else turn.Edits[at] = now;
        }
        Change.After = text ?? "";
    }

    /// <summary>The file is written as <paramref name="file"/>, or removed (null).</summary>
    public void Written(CodeFile? file)
    {
        (Change.After, Change.AfterHash, Change.AfterMissing) = (file?.Content ?? "", file?.Sha256 ?? "", file == null);
        saves?.Wrote(path, file?.Sha256);
    }

    /// <summary>The edit failed. While the file is as it was, nothing says that it changed. One that was written all the same,
    /// or in part, keeps its entries, so that Undo knows about it.</summary>
    public void TakeBack()
    {
        if (writing && !untouched()) { saves?.Wrote(path, null, known: false); return; }
        if (earlier != Change) session.Changes.Remove(Change);
        if (earlier != null) { earlier.Restored = false; (earlier.After, earlier.AfterHash, earlier.AfterMissing, earlier.Own, earlier.Decision) = was; }
        turn.Edits.RemoveAll(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (noted != null) turn.Edits.Add(noted);
    }
}
