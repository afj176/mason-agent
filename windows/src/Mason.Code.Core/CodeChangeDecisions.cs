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

    public static void Write(string root, CodeChangesSettings settings)
    {
        if (!Modes.Contains(settings.Mode)) throw new ArgumentException("Use ask, review or keep.");
        Directory.CreateDirectory(root);
        var path = File_(root);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { mode = settings.Mode, commit = settings.CommitAfterRun }));
        File.Move(temp, path, true);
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
                "\nUse /changes ask|review|keep, or /changes commit on|off.";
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

/// <summary>A browser check Mason ran on a project page during a request (check_page): one per page, the newest wins.</summary>
public sealed record CodePageResult(string Page, bool Passed, int Clicks, string? FirstClick, string? Expected, string? Saw)
{
    /// <summary>The row the result card shows for it, in plain words.</summary>
    public string What => Clicks > 0 && FirstClick is { Length: > 0 } x ? $"Clicking “{x}” works" + (Clicks > 1 ? $" on {Page}" : "") : $"{Page} opens with no errors";
    public string How => Clicks > 0 ? (Clicks == 1 ? "1 click tried" : $"{Clicks} clicks tried") : "browser";

    public static CodePageResult From(string page, IReadOnlyList<CodePageCheck.Step> steps, CodePageCheck.Result result)
    {
        var clicks = steps.Where(s => s.Action == "click").ToArray();
        string? first = clicks.Select(s => s.Text ?? s.Selector).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))?.Trim();
        if (first is { Length: > 40 }) first = first[..39].TrimEnd() + "…";
        if (result.Passed) return new(page, true, clicks.Length, first, null, null);
        int failedAt = result.Steps.Count > 0 && !result.Steps[^1].Ok ? result.Steps.Count - 1 : -1;
        if (failedAt >= 0 && failedAt < steps.Count)
        {
            var step = steps[failedAt]; var outcome = result.Steps[failedAt];
            string target = step.Text ?? step.Selector ?? "";
            string expected = step.Action switch
            {
                "click" => $"Clicking “{target}”",
                "fill" => $"Typing into “{target}”",
                "expect_text" => $"The page says “{step.Text}”",
                "expect_no_text" => $"The page no longer says “{step.Text}”",
                "expect_heading" => $"A heading reads “{step.Text}”",
                "expect_canvas" => "The canvas draws a picture",
                _ => "The step works"
            };
            string saw = outcome.Detail switch
            {
                "nothing on the page matches" => $"Nothing on the page matched “{target}”",
                "the page does not show it" => "The page didn't show it",
                "the page shows it" => "The page still showed it",
                "no visible heading reads exactly that" => "No visible heading read that",
                "the selector is not valid CSS" => "The step named the element in a way the page couldn't use",
                _ => step.Action == "expect_canvas" ? "The canvas looked blank" : "It didn't work"
            };
            return new(page, false, clicks.Length, first, expected, saw);
        }
        return new(page, false, clicks.Length, first, "The page opens with no errors", result.Errors.Count == 1 ? "The page showed a script error" : $"The page showed {result.Errors.Count} script errors");
    }

    /// <summary>Records a page check on the request: one row per page, the newest result wins.</summary>
    public static void Record(CodeTurn? request, CodePageResult result)
    {
        if (request == null) return;
        request.PageChecks.RemoveAll(p => p.Page.Equals(result.Page, StringComparison.OrdinalIgnoreCase));
        request.PageChecks.Add(result);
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
/// as it was before this session; UndoPart reverts one hunk; UndoRun is the request-level undo. A file someone changed after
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

    /// <summary>True when the file on disk is still exactly what Mason last wrote.</summary>
    static bool Unchanged(CodeWorkspace scope, CodeChange change, out CodeFile? current)
    {
        current = null;
        var path = scope.Resolve(change.Path);
        // A file Mason deleted (apply_patch) is unchanged while it is still gone.
        if (change.AfterMissing) return !File.Exists(path);
        if (!File.Exists(path)) return false;
        current = scope.Read(change.Path);
        return current.Sha256 == change.AfterHash;
    }

    static string Conflict(string path) => $"{path} changed after Mason's edit, so it was left as it is.";

    /// <summary>Puts the file back as it was before this session; a file Mason created is deleted.</summary>
    public static string Undo(CodeStore store, CodeSession session, string path)
    {
        Idle(session);
        var change = Find(session, path);
        var scope = new CodeWorkspace(session.Workspace);
        if (!Unchanged(scope, change, out var current)) throw new IOException(Conflict(change.Path));
        if (change.AfterMissing) { if (change.Before != null) { var back = scope.Resolve(change.Path); Directory.CreateDirectory(Path.GetDirectoryName(back)!); File.WriteAllBytes(back, CodeWorkspace.Bytes(change.Before, change.BeforeBom)); } }
        else if (change.Before == null) File.Delete(scope.Resolve(change.Path));
        else scope.Edit(change.Path, current!.Sha256, current.Content, change.Before, (_, _) => { });
        change.Restored = true; change.Decision = Undone;
        session.Messages.Add(new("user", "The user undid Mason's change to " + change.Path + (change.Before == null ? " (the file was removed)" : " (it is back as it was before this session)") + ". Re-read it before relying on earlier observations."));
        session.Activities.Add(new() { Tool = "undo_file", State = "Completed", Arguments = JsonSerializer.Serialize(new { path = change.Path }), Result = "Undid " + change.Path });
        store.Save(session);
        return change.Before == null ? "Removed " + change.Path + ", which Mason created." : "Put " + change.Path + " back as it was.";
    }

    /// <summary>The parts of a change, between the file before this session and what Mason last wrote.</summary>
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
        if (!Unchanged(scope, change, out var current)) throw new IOException(Conflict(change.Path));
        if (current == null) return Undo(store, session, path);
        var parts = Hunks(change);
        if (hunk < 0 || hunk >= parts.Count) throw new ArgumentException("That part of " + change.Path + " is no longer in the change.");
        var part = parts[hunk];
        string text = current!.Content;
        string ending = text.Contains("\r\n") ? "\r\n" : "\n";
        bool finalNewline = text.EndsWith('\n');
        var normalized = text.Replace("\r\n", "\n");
        var lines = (normalized.EndsWith('\n') ? normalized[..^1] : normalized).Split('\n').ToList();
        if (normalized.Length == 0) lines.Clear();
        int at = Math.Clamp(part.NewStart - 1, 0, lines.Count);
        for (int k = 0; k < part.NewCount && at < lines.Count; k++) lines.RemoveAt(at);
        lines.InsertRange(at, part.OldLines);
        string updated = string.Join(ending, lines) + (finalNewline && lines.Count > 0 ? ending : "");
        if (change.Before != null && updated.Replace("\r\n", "\n") == change.Before.Replace("\r\n", "\n")) updated = change.Before;
        var written = scope.Edit(change.Path, current.Sha256, current.Content, updated, (_, _) => { });
        change.After = written.Content; change.AfterHash = written.Sha256;
        if (change.Before != null && written.Content == change.Before) { change.Restored = true; change.Decision = Undone; }
        session.Messages.Add(new("user", "The user undid one part of Mason's change to " + change.Path + " (" + part.Title + "). Re-read the file before relying on earlier observations."));
        session.Activities.Add(new() { Tool = "undo_part", State = "Completed", Arguments = JsonSerializer.Serialize(new { path = change.Path }), Result = "Undid " + part.Title + " in " + change.Path });
        store.Save(session);
        return "Undid " + part.Title.ToLowerInvariant() + " in " + change.Path + ".";
    }

    /// <summary>The run's whole undo (the request-level snapshots), named for the card. Changes whose files are back as
    /// they were are marked undone; files changed since are left alone.</summary>
    public static SnapshotRestore UndoRun(CodeStore store, CodeSession session, Guid turnId)
    {
        var result = CodeRewind.Undo(store, session, turnId);
        var scope = new CodeWorkspace(session.Workspace);
        foreach (var change in session.Changes.Where(c => !c.Restored))
        {
            try
            {
                var path = scope.Resolve(change.Path);
                bool back = change.Before == null ? !File.Exists(path) : File.Exists(path) && scope.Read(change.Path).Content == change.Before;
                if (back) { change.Restored = true; change.Decision = Undone; }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { }
        }
        store.Save(session);
        return result;
    }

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
    /// changed and the user has not undone, in Mason's versions, so edits the user made meanwhile stay out of it. The commit
    /// is made with a private index holding HEAD plus those files, and with the user's own Git settings (signing included).
    /// Returns a plain sentence, or null when there was nothing to commit.</summary>
    public static async Task<string?> CommitRun(CodeSession session, CodeTurn request, CancellationToken ct, string? settingsRoot = null, IReadOnlyDictionary<string, (string? From, string? To)>? commandFiles = null)
    {
        var scope = new CodeWorkspace(session.Workspace);
        var edited = request.Edits.Select(e => e.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(p => session.Changes.Any(c => !c.Restored && c.Path.Equals(p, StringComparison.OrdinalIgnoreCase))).ToArray();
        // Files the run's commands changed (agent-loop.md §10), in the version the last command left, beyond the files Mason's
        // own tools edited. A file the user edited meanwhile, outside any command, is not among them.
        var byCommands = settingsRoot == null || commandFiles == null ? [] : commandFiles
            .Where(f => f.Value.From != f.Value.To && !edited.Contains(f.Key, StringComparer.OrdinalIgnoreCase))
            .Select(f => new SnapshotChange(f.Key, f.Value.From, f.Value.To, false)).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var paths = edited.Concat(byCommands.Select(d => d.Path)).ToArray();
        if (paths.Length == 0) return null;
        try { await CodeExperiment.Git(scope, ["rev-parse", "--is-inside-work-tree"], ct); }
        catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return "Not committed: this project isn't a Git repository."; }
        var latest = edited.Select(p => session.Changes.Last(c => !c.Restored && c.Path.Equals(p, StringComparison.OrdinalIgnoreCase))).ToArray();
        int requestAt = session.Turns.IndexOf(request);
        var answer = session.Turns.Skip(requestAt + 1).LastOrDefault(t => t.Role == "assistant" && t.Text.Trim().Length > 0)?.Text ?? "";
        var added = latest.Where(c => session.Changes.First(f => f.Path.Equals(c.Path, StringComparison.OrdinalIgnoreCase) && !f.Restored).Before == null).Select(c => c.Path).ToArray();
        string message = CommitMessage(answer, paths, added.Concat(byCommands.Where(d => d.From == null).Select(d => d.Path)).ToArray());
        bool hasHead;
        try { await CodeExperiment.Git(scope, ["rev-parse", "--verify", "--quiet", "HEAD"], ct, snapshotIdentity: false); hasHead = true; }
        catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException) { hasHead = false; }
        string index = Path.Combine(Path.GetTempPath(), "mason-commit-index-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (hasHead) await CodeExperiment.Git(scope, ["read-tree", "HEAD"], ct, index: index, snapshotIdentity: false);
            foreach (var change in latest)
            {
                if (change.AfterMissing) { await CodeExperiment.Git(scope, ["rm", "--cached", "--quiet", "--ignore-unmatch", "--", change.Path], ct, index: index, snapshotIdentity: false); continue; }
                bool unchanged;
                try { unchanged = scope.Read(change.Path).Sha256 == change.AfterHash; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { unchanged = false; }
                if (unchanged) { await CodeExperiment.Git(scope, ["add", "--", change.Path], ct, index: index, snapshotIdentity: false); continue; }
                // The user changed the file after Mason did: Mason's version is committed, theirs stays in the working tree.
                var blob = (await CodeExperiment.Git(scope, ["hash-object", "-w", "--stdin", "--path=" + change.Path], ct, change.After, snapshotIdentity: false)).Trim();
                await CodeExperiment.Git(scope, ["update-index", "--add", "--cacheinfo", "100644," + blob + "," + change.Path], ct, index: index, snapshotIdentity: false);
            }
            foreach (var change in byCommands)
            {
                if (change.To == null) { await CodeExperiment.Git(scope, ["rm", "--cached", "--quiet", "--ignore-unmatch", "--", change.Path], ct, index: index, snapshotIdentity: false); continue; }
                var full = scope.Resolve(change.Path);
                bool same;
                try { same = File.Exists(full) && CodeProtocol.Hash(File.ReadAllBytes(full)) == change.To; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { same = false; }
                if (same) { await CodeExperiment.Git(scope, ["add", "--", change.Path], ct, index: index, snapshotIdentity: false); continue; }
                // Changed again since the run ended: the run's version is committed, the newer one stays in the work tree.
                var copy = Path.Combine(Path.GetTempPath(), "mason-commit-" + Guid.NewGuid().ToString("N"));
                try
                {
                    File.WriteAllBytes(copy, CodeSnapshots.Content(settingsRoot!, session.Workspace, change.To));
                    var blob = (await CodeExperiment.Git(scope, ["hash-object", "-w", "--path=" + change.Path, "--", copy], ct, snapshotIdentity: false)).Trim();
                    await CodeExperiment.Git(scope, ["update-index", "--add", "--cacheinfo", "100644," + blob + "," + change.Path], ct, index: index, snapshotIdentity: false);
                }
                finally { if (File.Exists(copy)) File.Delete(copy); }
            }
            if (hasHead && (await CodeExperiment.Git(scope, ["diff", "--cached", "--name-only", "HEAD"], ct, index: index, snapshotIdentity: false)).Trim().Length == 0)
                return "Nothing to commit: the files already match the last commit.";
            await CodeExperiment.Git(scope, ["commit", "--quiet", "-m", message], ct, index: index, snapshotIdentity: false);
        }
        finally { foreach (var file in new[] { index, index + ".lock" }) if (File.Exists(file)) File.Delete(file); }
        // The real index follows the new commit for these files only; anything else the user staged stays staged.
        await CodeExperiment.Git(scope, ["reset", "--quiet", "--", .. paths], ct, snapshotIdentity: false);
        foreach (var change in session.Changes.Where(c => !c.Restored && c.Decision == null)) change.Decision = Kept;
        return paths.Length == 1 ? "Committed 1 file." : $"Committed {paths.Length} files.";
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
