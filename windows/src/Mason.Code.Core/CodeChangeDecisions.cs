using System.Text.Json;

namespace Mason.Code;

/// <summary>"When Mason changes files" (docs/design/thread-first.md §5): ask before each edit, review when done, or keep
/// automatically, plus whether to commit after each run. The computer default lives in changes.json under the settings
/// root; each session keeps its own choice.</summary>
public sealed record CodeChangesSettings(string Mode, bool CommitAfterRun)
{
    public const string Ask = "ask", Review = "review", Keep = "keep";
    public static readonly string[] Modes = [Ask, Review, Keep];
    public static string Name(string mode) => mode switch { Ask => "Ask before each edit", Keep => "Keep automatically", _ => "Review when done" };
    public static string Detail(string mode) => mode switch
    {
        Ask => "You approve every file before it's written.",
        Keep => "No review step. Every run can still be undone from its summary.",
        _ => "Edits land, then you keep or undo each file."
    };

    static string File_(string root) => Path.Combine(root, "changes.json");

    public static CodeChangesSettings Read(string root)
    {
        try
        {
            var path = File_(root);
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return new(Review, false);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var mode = json.RootElement.TryGetProperty("mode", out var m) ? m.GetString() : null;
            bool commit = json.RootElement.TryGetProperty("commit", out var c) && c.ValueKind == JsonValueKind.True;
            return new(Modes.Contains(mode) ? mode! : Review, commit);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { return new(Review, false); }
    }

    const string What = "The settings for reviewing changes";
    /// <summary>Why these are the settings Mason starts with although others are saved, or null.</summary>
    public static string? Problem(string root) => CodeSavedFile.Problem<System.Text.Json.Nodes.JsonObject>(File_(root), What);

    public static void Write(string root, CodeChangesSettings settings)
    {
        if (!Modes.Contains(settings.Mode)) throw new ArgumentException("Use ask, review or keep.");
        CodeSavedFile.ToChange<System.Text.Json.Nodes.JsonObject>(File_(root), What);
        ModelRecords.WriteAtomic(File_(root), JsonSerializer.Serialize(new { mode = settings.Mode, commit = settings.CommitAfterRun }));
    }

    /// <summary>The session's mode: Ask before each edit is the review-edits permission itself; otherwise the session's
    /// choice, else the computer default.</summary>
    public static string ModeOf(CodeSession session, string settingsRoot) =>
        session.Permission == CodePermission.ReviewEdits ? Ask : session.ChangesMode is Review or Keep ? session.ChangesMode : Read(settingsRoot).Mode == Keep ? Keep : Review;

    public static bool CommitOf(CodeSession session, string settingsRoot) => session.CommitAfterRun ?? Read(settingsRoot).CommitAfterRun;

    /// <summary>The access chip's "Review changes when done" switch (docs/design/access.md): on unless the session, or else
    /// the computer default, keeps changes automatically. It never changes the access level.</summary>
    public static bool ReviewOf(CodeSession session, string settingsRoot) =>
        (session.ChangesMode is Review or Keep ? session.ChangesMode : Read(settingsRoot).Mode) != Keep;

    public static void SetReview(CodeSession session, bool on) => session.ChangesMode = on ? Review : Keep;

    /// <summary>Applies /changes to a session. Ask sets the Ask before changes level; Review and Keep only set the
    /// "Review changes when done" switch and never change the access level (docs/design/access.md).</summary>
    public static void Apply(CodeSession session, string mode)
    {
        if (!Modes.Contains(mode)) throw new ArgumentException("Use /changes ask, /changes review or /changes keep.");
        if (mode == Ask) { CodeAccess.Apply(session, CodePermission.ReviewEdits); return; }
        session.ChangesMode = mode;
    }

    /// <summary>/changes in the CLI and the request box: no word shows the setting; ask|review|keep set it;
    /// commit on|off sets the switch.</summary>
    public static string Command(string rest, CodeSession session, string settingsRoot)
    {
        var words = rest.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            var mode = ModeOf(session, settingsRoot);
            return "When Mason changes files: " + Name(mode) + " · " + Detail(mode) + "\nAlso commit after each run: " + (CommitOf(session, settingsRoot) ? "on" : "off") +
                (Problem(settingsRoot) is { } problem ? "\n" + problem : "") + "\nUse /changes ask|review|keep, or /changes commit on|off.";
        }
        if (words[0] == "commit")
        {
            if (words.Length != 2 || words[1] is not ("on" or "off")) throw new ArgumentException("Use /changes commit on or /changes commit off.");
            session.CommitAfterRun = words[1] == "on";
            return "Also commit after each run: " + words[1] + ".";
        }
        if (words.Length != 1) throw new ArgumentException("Use /changes ask|review|keep, or /changes commit on|off.");
        Apply(session, words[0]);
        return "When Mason changes files: " + Name(words[0]) + ". " + Detail(words[0]);
    }
}

/// <summary>One part of a file's change, as the review panel shows it: "Added · lines 62–96" with Undo this part.</summary>
public sealed record CodeHunk(int Index, int NewStart, int NewCount, int OldStart, int OldCount, string[] OldLines, string[] NewLines)
{
    public string Title
    {
        get
        {
            string what = OldCount == 0 ? "Added" : NewCount == 0 ? "Removed" : "Changed";
            string lines = NewCount == 0 ? $"after line {Math.Max(0, NewStart - 1)}" : NewCount == 1 ? $"line {NewStart}" : $"lines {NewStart}–{NewStart + NewCount - 1}";
            return what + " · " + lines;
        }
    }
}

/// <summary>
/// Keeping and undoing (docs/design/thread-first.md §4): Keep and KeepAll only record a decision; Undo puts one file back
/// as the user last had it; UndoPart reverts one hunk; UndoRun is the request-level undo. A file someone changed after
/// Mason's last edit is a conflict: it is left alone and the message says so. Decisions are saved with the session.
/// Nothing is final until you commit.
/// </summary>
public static class CodeChangeDecisions
{
    public const string Kept = "kept", Undone = "undone";

    /// <summary>The changes the review panel lists: every file still changed, and files undone in this session (struck
    /// through) unless Mason changed them again later.</summary>
    public static IReadOnlyList<CodeChange> Listed(CodeSession session)
    {
        var live = session.Changes.Where(c => !c.Restored).ToList();
        var undone = session.Changes.Where(c => c.Restored && c.Decision == Undone && !live.Any(l => l.Path.Equals(c.Path, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(c => c.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.Last());
        return live.Concat(undone).ToList();
    }

    public static int ToGo(CodeSession session) => session.Changes.Count(c => !c.Restored && c.Decision == null);

    /// <summary>"1 kept · 1 undone · 4 to go. Nothing is final until you commit."</summary>
    public static string Tally(CodeSession session)
    {
        var listed = Listed(session);
        int kept = listed.Count(c => c.Decision == Kept), undone = listed.Count(c => c.Decision == Undone), go = listed.Count(c => c.Decision == null && !c.Restored);
        var parts = new List<string>();
        if (kept > 0) parts.Add(kept + " kept");
        if (undone > 0) parts.Add(undone + " undone");
        parts.Add(go + " to go");
        return string.Join(" · ", parts) + ". Nothing is final until you commit.";
    }

    static CodeChange Find(CodeSession session, string path) =>
        session.Changes.LastOrDefault(c => !c.Restored && c.Path.Equals(path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
        ?? session.Changes.LastOrDefault(c => !c.Restored && c.Path.Replace('\\', '/').Equals(path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException("Mason has no open change to " + path + " in this session.");

    static void Idle(CodeSession session)
    {
        if (session.State is "Running" or "Awaiting review") throw new InvalidOperationException("Wait for the run to finish, or stop it, before keeping or undoing.");
    }

    public static void Keep(CodeStore store, CodeSession session, string path)
    {
        Idle(session);
        Find(session, path).Decision = Kept;
        store.Save(session);
    }

    public static int KeepAll(CodeStore store, CodeSession session)
    {
        Idle(session);
        int n = 0;
        foreach (var change in session.Changes.Where(c => !c.Restored && c.Decision == null)) { change.Decision = Kept; n++; }
        store.Save(session);
        return n;
    }

    /// <summary>True when the file on disk is still exactly as Mason left it, its commands and hooks included.</summary>
    static bool Unchanged(CodeWorkspace scope, CodeChange change)
    {
        var path = scope.Resolve(change.Path);
        // A file Mason removed is unchanged while it is still gone.
        if (CodeOwnVersions.Left(change) is not { } left) return !File.Exists(path) && !Directory.Exists(path);
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return HashOf(file) == left;
    }

    static string HashOf(Stream file) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));

    static string Conflict(string path) => $"{path} changed after Mason's edit, so it was left as it is.";

    /// <summary>Puts the file back as it was before this change: before the session, or as the user last edited it since. A file
    /// Mason created is deleted.</summary>
    public static string Undo(CodeStore store, CodeSession session, string path)
    {
        Idle(session);
        var change = Find(session, path);
        var scope = new CodeWorkspace(session.Workspace);
        if (!Unchanged(scope, change)) throw new IOException(Conflict(change.Path));
        var full = scope.Resolve(change.Path);
        if (change.Before != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            // Held while it is written, and written only if it is still the one that was looked at.
            using var file = new FileStream(full, CodeOwnVersions.Left(change) == null ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (CodeOwnVersions.Left(change) is { } left && HashOf(file) != left) throw new IOException(Conflict(change.Path));
            var before = CodeWorkspace.TextBytes(change.Before, change.BeforeBom);
            file.Position = 0; file.Write(before); file.SetLength(before.Length); file.Flush(true);
        }
        else if (File.Exists(full)) File.Delete(full);
        change.Restored = true; change.Decision = Undone;
        session.Messages.Add(new("user", "The user undid Mason's change to " + change.Path + (change.Before == null ? " (the file was removed)" : " (it is back as the user last had it)") + ". Re-read it before relying on earlier observations."));
        session.Activities.Add(new() { Tool = "undo_file", State = "Completed", Arguments = JsonSerializer.Serialize(new { path = change.Path }), Result = "Undid " + change.Path });
        store.Save(session);
        return change.Before == null ? "Removed " + change.Path + ", which Mason created." : "Put " + change.Path + " back as it was.";
    }

    /// <summary>Puts back each of these changes, as <see cref="Undo"/> does. Returns what there is to say about it: the files that went back to a
    /// version saved during the run, and the ones left alone.</summary>
    public static string UndoAll(CodeStore store, CodeSession session, IEnumerable<CodeChange> changes)
    {
        var saved = new List<string>(); var left = new List<string>();
        foreach (var change in changes)
            try { Undo(store, session, change.Path); if (change is { FromSave: true, Before: not null }) saved.Add(change.Path); }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException) { left.Add(e.Message); }
        return string.Join(" ", saved.Count == 0 ? left : left.Prepend(SnapshotRestore.SavedIn(saved)));
    }

    /// <summary>The parts of a change, between the file before it and what Mason last wrote.</summary>
    public static IReadOnlyList<CodeHunk> Hunks(CodeChange change)
    {
        var rows = CodeProtocol.Diff(change.Before, change.After).ToList();
        var hunks = new List<CodeHunk>();
        int lastOld = 0, lastNew = 0;
        for (int i = 0; i < rows.Count;)
        {
            var row = rows[i];
            if (row.Kind is not ('+' or '-'))
            {
                if (row.Before is int o) lastOld = o; if (row.After is int n) lastNew = n;
                i++; continue;
            }
            var olds = new List<string>(); var news = new List<string>();
            int oldStart = lastOld + 1, newStart = lastNew + 1;
            while (i < rows.Count && rows[i].Kind is '+' or '-')
            {
                if (rows[i].Kind == '-') { olds.Add(rows[i].Text); if (rows[i].Before is int oldLine) { if (olds.Count == 1) oldStart = oldLine; lastOld = oldLine; } }
                else { news.Add(rows[i].Text); if (rows[i].After is int newLine) { if (news.Count == 1) newStart = newLine; lastNew = newLine; } }
                i++;
            }
            hunks.Add(new(hunks.Count, newStart, news.Count, oldStart, olds.Count, olds.ToArray(), news.ToArray()));
        }
        return hunks;
    }

    /// <summary>Reverts one hunk of the current diff. The rest of the file stays as Mason wrote it.</summary>
    public static string UndoPart(CodeStore store, CodeSession session, string path, int hunk)
    {
        Idle(session);
        var change = Find(session, path);
        var scope = new CodeWorkspace(session.Workspace);
        // Its parts are those between two texts: when a command left something else, there are none to undo.
        if (!Unchanged(scope, change) || !change.AfterMissing && CodeOwnVersions.Left(change) != change.AfterHash) throw new IOException(Conflict(change.Path));
        var parts = Hunks(change);
        if (hunk < 0 || hunk >= parts.Count) throw new ArgumentException("That part of " + change.Path + " is no longer in the change.");
        // With the only part everything goes back: a file Mason made goes, and any other is as it was to the last byte.
        if (parts.Count == 1) return Undo(store, session, path);
        var part = parts[hunk];
        var current = scope.Read(change.Path);
        var written = scope.Edit(change.Path, current.Sha256, current.Content, Without(part, change.Before ?? "", current.Content), (_, _) => { });
        change.After = written.Content; change.AfterHash = written.Sha256; if (change.Own != "") change.Own = null;
        session.Messages.Add(new("user", "The user undid one part of Mason's change to " + change.Path + " (" + part.Title + "). Re-read the file before relying on earlier observations."));
        session.Activities.Add(new() { Tool = "undo_part", State = "Completed", Arguments = JsonSerializer.Serialize(new { path = change.Path }), Result = "Undid " + part.Title + " in " + change.Path });
        store.Save(session);
        return "Undid " + part.Title.ToLowerInvariant() + " in " + change.Path + ".";
    }

    /// <summary>A file's text with one part as it was before. Every other line keeps its own ending. A line that comes back takes the one
    /// all lines of the file have now, or its own when the file has both kinds.</summary>
    static string Without(CodeHunk part, string before, string now)
    {
        static List<(string Text, string End)> Lines(string text)
        {
            var lines = text.Split('\n').Select(l => l.EndsWith('\r') ? (l[..^1], "\r\n") : (l, "\n")).ToList();
            // What follows the last line break is a line only when there is something, and has no ending.
            var last = text[(text.LastIndexOf('\n') + 1)..]; lines.RemoveAt(lines.Count - 1);
            if (last.Length > 0) lines.Add((last, ""));
            return lines;
        }
        var lines = Lines(now); var back = Lines(before).GetRange(part.OldStart - 1, part.OldCount);
        var ends = lines.Where(l => l.End.Length > 0).GroupBy(l => l.End).OrderByDescending(g => g.Count()).Select(g => g.Key).ToArray();
        if (ends.Length == 1) back = back.ConvertAll(l => (l.Text, ends[0]));
        lines.RemoveRange(part.NewStart - 1, part.NewCount); lines.InsertRange(part.NewStart - 1, back);
        string usual = ends.FirstOrDefault() ?? back.Select(l => l.End).FirstOrDefault(e => e.Length > 0) ?? "\n"; bool closed = now.EndsWith('\n');
        return string.Concat(lines.Select((l, i) => l.Text + (i == lines.Count - 1 && !closed ? "" : l.End.Length == 0 ? usual : l.End)));
    }

    /// <summary>The run's whole undo (the request-level snapshots), named for the card. Changes whose files are back as
    /// they were are marked undone; files changed since are left alone.</summary>
    public static SnapshotRestore UndoRun(CodeStore store, CodeSession session, Guid turnId) => CodeRewind.Undo(store, session, turnId);

    /// <summary>Lines added and removed across the files still changed: "6 files +620 −0".</summary>
    public static (int Files, int Added, int Removed) Size(CodeSession session, IEnumerable<CodeChange>? changes = null)
    {
        int files = 0, added = 0, removed = 0;
        foreach (var change in changes ?? session.Changes.Where(c => !c.Restored))
        {
            files++;
            foreach (var row in CodeProtocol.Diff(change.Before, change.After)) { if (row.Kind == '+') added++; else if (row.Kind == '-') removed++; }
        }
        return (files, added, removed);
    }

    /// <summary>"Also commit after each run" (agent-loop.md §10): one local commit on the current branch of the files this run
    /// changed and the user has not undone, in Mason's versions, so edits the user made meanwhile stay out of it. A file that
    /// held other uncommitted changes before stays out whole (<see cref="CodeCommitStart"/>). <paramref name="held"/> says why this
    /// run may not be committed, whatever it changed. The commit is made with a private
    /// index holding HEAD plus those files, and with the user's own Git settings (signing and hooks included).
    /// Returns a plain sentence, or null when there was nothing to commit.</summary>
    public static async Task<string?> CommitRun(CodeSession session, CodeTurn request, CancellationToken ct, string? settingsRoot = null,
        IReadOnlyDictionary<string, (string? From, string? To)>? commandFiles = null, IReadOnlySet<string>? commandLast = null, string? held = null)
    {
        var scope = new CodeWorkspace(session.Workspace);
        var files = CodeCommitStart.Files(settingsRoot, session, request, commandFiles, commandLast);
        if (files.Count == 0) return null;
        // The project can be a folder inside the repository. Git runs at the top, where its names for files begin.
        if (await Task.Run(() => CodeOwnGit.Place(scope.Root, ct), ct) is not var (top, folder)) return NoRepository;
        // What the current commit already has needs no other: the model may have committed its work itself, or moved to
        // another commit (docs/design/review-fixes.md §3). Ignored files are not Git's either.
        string? head = null;
        var open = await Task.Run(() => CodeSnapshotGit.Dirty(top, folder, out head, ct), ct);
        files.RemoveAll(f => !open.Contains(f.Path));
        if (files.Count == 0) return null;
        if (held != null) return held;
        // What somebody else changed is not the run's to commit.
        if (request.CommitStart is not { Others: not null } start) return "Not committed: Git couldn't say which files had other changes.";
        var apart = await Task.Run(() => start.Apart(files.Select(f => f.Path), () => TakenIn(top, folder, start.Head, head, ct)), ct);
        var named = files.Where(f => apart.Contains(f.Path)).Select(f => f.Path).ToArray();
        files.RemoveAll(f => apart.Contains(f.Path));
        if (files.Count == 0) return "Not committed: " + CodeCommitStart.Names(named) + " had other uncommitted changes.";
        if (CodeOwnGit.MidMerge(top)) return "Not committed: a merge or rebase is not finished yet.";
        if (await CodeOwnGit.Busy(top)) return "Not committed: another Git program is working in this repository.";
        int requestAt = session.Turns.IndexOf(request);
        var answer = session.Turns.Skip(requestAt + 1).LastOrDefault(t => t.Role == "assistant" && t.Text.Trim().Length > 0)?.Text ?? "";
        string[] committed;
        string index = Path.Combine(Path.GetTempPath(), "mason-commit-index-" + Guid.NewGuid().ToString("N"));
        Task<string> Git(string[] args, IEnumerable<string>? names = null, GitUse use = GitUse.Look, bool raw = false) => CodeOwnGit.Ask(top, args, ct, List(names ?? []), index, raw, use, 90);
        static string List(IEnumerable<string> names) => string.Concat(names.Select(n => n + "\0"));
        try
        {
            bool hasHead;
            try { await Git(["rev-parse", "--verify", "--quiet", "HEAD"]); hasHead = true; }
            catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException) { hasHead = false; }
            if (hasHead) await Git(["read-tree", "HEAD"]);
            var gone = new List<string>(); var asIs = new List<(string Name, string? Bit)>(); var other = new List<string>();
            foreach (var (path, hash, content) in files)
            {
                var names = open[path].ToArray();
                var file = hash == null ? null : names.LastOrDefault(n => n.InIndex != null) ?? names[^1];
                gone.AddRange(names.Select(n => n.Name).Where(n => n != file?.Name));
                if (file == null) continue;
                // Windows has no executable bit, so a file keeps the one Git has for it.
                string mode = file.InIndex ?? names.Select(n => n.InHead).FirstOrDefault(m => m != null) ?? Plain;
                string? now = null;
                try { var full = scope.Resolve(path); if (File.Exists(full)) now = CodeProtocol.Hash(File.ReadAllBytes(full)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
                if (now == hash)
                {
                    bool same = mode == (names.FirstOrDefault(n => n.Name == file.Name && n.InHead != null)?.InHead ?? Plain);
                    asIs.Add((file.Name, same ? null : mode == Runs ? "--chmod=+x" : mode == Plain ? "--chmod=-x" : null));
                    continue;
                }
                // The file is another since: the run's version is committed, the newer one stays in the work tree.
                var blob = await CodeOwnGit.Ask(top, ["hash-object", "-w", "--stdin", "--path=" + file.Name], content(), ct, use: GitUse.Add, seconds: 90);
                other.Add(mode + " " + blob + "\t" + file.Name);
            }
            if (gone.Count > 0) await Git(["update-index", "--force-remove", "-z", "--stdin"], gone);
            // A file the run added itself although the project ignores it is part of its work too. Only files Git lists come this far.
            foreach (var group in asIs.GroupBy(f => f.Bit, f => f.Name))
                await Git(["add", "--force", .. group.Key is { } bit ? [bit] : Array.Empty<string>(), "--pathspec-from-file=-", "--pathspec-file-nul"], group, GitUse.Add);
            if (other.Count > 0) await Git(["update-index", "-z", "--index-info"], other);
            // "A", path, "M", path…: what the commit will hold, against the current one (or nothing, before the first).
            var staged = (await Git(["diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-status", "-z"], raw: true)).Split('\0', StringSplitOptions.RemoveEmptyEntries).Chunk(2).Where(f => f.Length == 2).ToArray();
            if (staged.Length == 0) return null;
            committed = staged.Select(f => f[1]).ToArray();
            string message = CommitMessage(answer, committed, staged.Where(f => f[0] == "A").Select(f => f[1]).ToArray());
            await Git(["commit", "--quiet", "-m", message], use: GitUse.Commit);
        }
        finally { foreach (var file in new[] { index, index + ".lock" }) if (File.Exists(file)) File.Delete(file); }
        // The real index follows the new commit for these files only; anything else the user staged stays staged. The commit is
        // made by now, so another Git program in the way is no reason to say it wasn't.
        string behind = " Another Git program kept Mason from updating what is staged. Run git reset when it is done.";
        for (int tries = 0; tries < 3 && behind.Length > 0; tries++)
            try { await CodeOwnGit.Ask(top, ["reset", "--quiet", "--pathspec-from-file=-", "--pathspec-file-nul"], ct, List(committed), seconds: 90); behind = ""; }
            catch (Exception e) when (e is InvalidDataException or IOException) { await CodeOwnGit.Busy(top); }
        foreach (var change in session.Changes.Where(c => !c.Restored && c.Decision == null && !apart.Contains(c.Path))) change.Decision = Kept;
        string without = named.Length == 0 ? "" : " " + CodeCommitStart.Names(named) + (named.Length == 1 ? " stays out: it" : " stay out: they") + " had other uncommitted changes.";
        return (committed.Length == 1 ? "Committed 1 file." : $"Committed {committed.Length} files.") + without + behind;
    }

    /// <summary>The project's files in the commits that were added since the run began, on top of the one that was current then.</summary>
    static IEnumerable<string> TakenIn(string top, string folder, string? began, string? head, CancellationToken ct)
    {
        if (head == null || head == began) return [];
        var programs = CodeOwnGit.Programs(top, ct);
        if (began != null && CodeOwnGit.Run(top, programs, ["merge-base", "--is-ancestor", began, head], ct: ct).Code != 0) return [];
        var said = CodeOwnGit.Run(top, programs, began == null ? ["ls-tree", "-r", "-z", "--name-only", head] : ["diff-tree", "-r", "-z", "--name-only", "--no-renames", began, head], ct: ct);
        return said.Code != 0 ? [] : said.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(name => name.StartsWith(folder, StringComparison.OrdinalIgnoreCase)).Select(name => name[folder.Length..]);
    }

    const string NoRepository = "Not committed: this project isn't a Git repository.", Plain = "100644", Runs = "100755";

    /// <summary>What Mason last wrote to a file, byte for byte.</summary>
    internal static byte[] Written(CodeChange change)
    {
        var marked = CodeWorkspace.TextBytes(change.After, bom: true);
        return CodeProtocol.Hash(marked) == change.AfterHash ? marked : CodeWorkspace.TextBytes(change.After, bom: false);
    }

    /// <summary>Whether every file the commit would hold is on disk as the run left it. One with somebody else's changes stays out of it.</summary>
    internal static bool MatchesRun(CodeWorkspace scope, string settingsRoot, CodeSession session, CodeTurn request,
        IReadOnlyDictionary<string, (string? From, string? To)> commands, IReadOnlySet<string> commandLast)
    {
        try
        {
            foreach (var file in CodeCommitStart.Files(settingsRoot, session, request, commands, commandLast).Where(f => request.CommitStart?.Holds(f.Path) != true))
            {
                string full = scope.Resolve(file.Path);
                if (file.Hash == null)
                {
                    if (File.Exists(full) || Directory.Exists(full)) return false;
                    continue;
                }
                using var stream = File.OpenRead(full);
                if (!file.Hash.Equals(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)), StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { return false; }
    }

    /// <summary>The commit message (agent-loop.md §10), the same on every platform: the first sentence of the run's answer
    /// when it says something (at least three words), else "Update a, b; add c"; at most 72 characters, then the files.</summary>
    public static string CommitMessage(string answer, IReadOnlyList<string> files, IReadOnlyCollection<string> added)
    {
        var sentence = System.Text.RegularExpressions.Regex.Match(answer.ReplaceLineEndings(" ").Trim(), @"^.*?(?:[.!?](?=\s|$)|$)").Value.Trim().TrimEnd('.', '!', '?');
        sentence = System.Text.RegularExpressions.Regex.Replace(sentence, @"^(?:I've|I have|I)\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string title;
        if (sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3) title = char.ToUpperInvariant(sentence[0]) + sentence[1..];
        else
        {
            var updated = files.Where(f => !added.Contains(f)).Select(Path.GetFileName).ToArray();
            var created = files.Where(added.Contains).Select(Path.GetFileName).ToArray();
            title = string.Join("; ", new[] { updated.Length > 0 ? "update " + string.Join(", ", updated) : "", created.Length > 0 ? "add " + string.Join(", ", created) : "" }.Where(p => p.Length > 0));
            title = title.Length == 0 ? "Changes by Mason" : char.ToUpperInvariant(title[0]) + title[1..];
        }
        if (title.Length > 72) title = title[..71].TrimEnd() + "…";
        return title + "\n\nChanged by Mason:\n" + string.Join("\n", files.Select(f => "- " + f));
    }
}
