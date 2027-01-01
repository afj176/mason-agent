using System.Text;

namespace Mason.Code;

// "Rewind to here" (docs/design/steps-and-rewind.md §4) and the Changes filter (§3), shared by the app and mason.

/// <summary>What a rewind puts back: the files, the conversation, or both (the default).</summary>
public enum RewindScope { Both, Files, Conversation }

/// <summary>One file a rewind changes, with the lines it adds and removes, or a conflict that is left alone.</summary>
public sealed record RewindFile(string Path, int Added, int Removed, bool Conflict)
{
    /// <summary>Why the file is left alone, for the ones that are.</summary>
    public string Left { get; init; } = "changed since, left alone";
}

/// <summary>What rewinding to before one of your messages would do.</summary>
public sealed record RewindPlan(CodeTurn Turn, int Number, RewindFile[] Files, int Replies, bool CanFiles, bool CanConversation)
{
    /// <summary>"Undo 2 files and remove 2 replies".</summary>
    public string BothDetail => (CanFiles ? "Undo " + CodeTurnRewind.Count(Files.Count(f => !f.Conflict), "file", "files") + " and remove " : "Remove ") + CodeTurnRewind.Count(Replies, "reply", "replies");
}

public sealed record RewindDone(RewindScope Scope, string Draft, SnapshotRestore? Files, int RemovedTurns)
{
    /// <summary>The status line after a rewind, naming files left alone.</summary>
    public string Summary
    {
        get
        {
            var words = new StringBuilder("Rewound to before “" + CodeTurnRewind.Clip(Draft, 50) + "”");
            if (Files is { } f) words.Append(" · " + CodeTurnRewind.Count(f.Restored + f.Created + f.Deleted, "file", "files") + " put back");
            if (RemovedTurns > 0) words.Append(" · " + CodeTurnRewind.Count(RemovedTurns, "message", "messages") + " removed");
            if (Files is { Saved.Length: > 0 } s) words.Append(". " + s.SavedWords[..^1]);
            if (Files is { Conflicts.Length: > 0 } c) words.Append(". Left as they are because they changed since: " + CodeTurnRewind.Names(c.Conflicts));
            if (Files is { NotPutBack.Length: > 0 } n) words.Append(". Could not be put back: " + n.NotPutBackWords);
            return words.Append('.').ToString();
        }
    }
}

public static class CodeTurnRewind
{
    public static string Count(int n, string one, string many) => n + " " + (n == 1 ? one : many);
    public static string Clip(string text, int length)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length > length ? text[..(length - 1)].TrimEnd() + "…" : text;
    }

    /// <summary>"a.txt, b.txt", and past eight "… and 4 more".</summary>
    internal static string Names(IReadOnlyCollection<string> paths) => string.Join(", ", paths.Take(8)) + (paths.Count > 8 ? " and " + (paths.Count - 8) + " more" : "");

    public static string Name(RewindScope scope) => scope switch { RewindScope.Files => "Files only", RewindScope.Conversation => "Conversation only", _ => "Files and conversation" };
    public static string Detail(RewindScope scope, RewindPlan plan) => scope switch
    {
        RewindScope.Files => "Keep the conversation, put the files back",
        RewindScope.Conversation => "Keep the files as they are now",
        _ => plan.BothDetail
    };

    /// <summary>files|f, conversation|c|chat, both|all; null when the word is none of them.</summary>
    public static RewindScope? ParseScope(string word) => word.Trim().ToLowerInvariant() switch
    {
        "" or "both" or "all" or "files and conversation" => RewindScope.Both,
        "files" or "file" or "f" => RewindScope.Files,
        "conversation" or "chat" or "c" or "messages" => RewindScope.Conversation,
        _ => null
    };

    /// <summary>Your messages, oldest first, numbered from 1, with how many files each request changed.</summary>
    public static IReadOnlyList<(int Number, CodeTurn Turn, int Files)> Requests(CodeStore store, CodeSession session)
    {
        var list = new List<(int, CodeTurn, int)>(); int number = 0;
        foreach (var turn in session.Turns.Where(t => t.Role == "user"))
            list.Add((++number, turn, FilesOf(store, session, turn).Count));
        return list;
    }

    /// <summary>The files one request changed: its snapshots when it has them, and its edit tools' files.</summary>
    public static HashSet<string> FilesOf(CodeStore? store, CodeSession session, CodeTurn turn)
    {
        var paths = turn.Edits.Select(e => Norm(e.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (store != null && turn.SnapshotBefore is { } before && turn.SnapshotAfter is { } after)
            try { foreach (var path in CodeSnapshots.Changed(store.SettingsRoot, session.Workspace, before, after)) paths.Add(Norm(path)); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return paths;
    }

    internal static string Norm(string path)
    {
        path = path.Replace('\\', '/');
        // "./src/a.cs" is src/a.cs, and a name's own first dot (.gitignore) stays.
        while (path.StartsWith("./", StringComparison.Ordinal) || path.StartsWith('/')) path = path[(path[0] == '/' ? 1 : 2)..];
        return path;
    }

    /// <summary>To the model, "you" is the model.</summary>
    internal static string SavedForModel(SnapshotRestore files) => files.Saved.Length == 0 ? "" : " Back at the version the user saved while you worked: " + string.Join(", ", files.Saved.Take(20));

    static void Idle(CodeSession session)
    {
        if (session.State is "Running" or "Awaiting review") throw new InvalidOperationException("Stop the run first.");
    }

    /// <summary>The way back to before the request at <paramref name="index"/>: over every one since that still stands, newest first,
    /// each with Undo's own rule. What the user did between two of them stays (docs/design/review-fixes.md §2).</summary>
    static List<SnapshotStep> Back(CodeSession session, int index)
    {
        var requests = session.Turns.Where(t => t.Role == "user").ToList(); int first = requests.IndexOf(session.Turns[index]);
        var steps = new List<SnapshotStep>();
        for (int i = requests.Count - 1; i >= first; i--)
        {
            var turn = requests[i];
            if (turn.Undone) continue;
            if (turn.SnapshotBefore != null && turn.SnapshotAfter != null) steps.Add(new(turn.SnapshotAfter, turn.SnapshotBefore));
            // Mason was stopped in the middle of this one.
            else if (turn.Edits.Count > 0 || turn.SnapshotBefore != null)
                steps.Add(new(requests.ElementAtOrDefault(i + 1)?.SnapshotBefore, turn.SnapshotBefore ?? (i > 0 && !requests[i - 1].Undone ? requests[i - 1].SnapshotAfter : null)) { Edits = turn.Edits });
        }
        return steps;
    }

    static int Index(CodeSession session, Guid turnId)
    {
        int index = session.Turns.FindIndex(t => t.Id == turnId);
        return index >= 0 && session.Turns[index].Role == "user" ? index : throw new InvalidOperationException("That message is no longer in this session.");
    }

    public static RewindPlan Plan(CodeStore store, CodeSession session, Guid turnId)
    {
        int index = Index(session, turnId);
        var turn = session.Turns[index];
        int number = session.Turns.Take(index + 1).Count(t => t.Role == "user");
        int replies = session.Turns.Skip(index).Count(t => t.Role == "assistant" && t.Text.Trim().Length > 0);
        var files = new List<RewindFile>();
        bool canFiles = turn.SnapshotBefore != null;
        if (canFiles)
        {
            try
            {
                var root = Path.GetFullPath(session.Workspace);
                var (plan, versions, _) = CodeSnapshots.Plan(store.SettingsRoot, session.Workspace, Back(session, index));
                foreach (var change in versions.InOrder(plan.Where(c => !c.There), c => c.To ?? ""))
                {
                    if (change.Conflict && !change.Moves) { files.Add(new(Norm(change.Path), 0, 0, true)); continue; }
                    // A version nobody can read any more is left as it is, so it has nothing to count.
                    if ((change.Lost ? null : change.To == null ? [] : versions.Read(change.To)) is not { } bytes) { files.Add(new(Norm(change.Path), 0, 0, true) { Left = SnapshotRestore.VersionGone + ", left alone" }); continue; }
                    var full = Path.Combine(root, change.Path);
                    string current = File.Exists(full) ? Text(File.ReadAllBytes(full)) : "";
                    string target = Text(bytes);
                    int added = 0, removed = 0;
                    foreach (var row in CodeProtocol.Diff(current.Length == 0 ? null : current, target)) { if (row.Kind == '+') added++; else if (row.Kind == '-') removed++; }
                    files.Add(new(Norm(change.Path), added, removed, false));
                }
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { canFiles = false; files.Clear(); }
        }
        return new(turn, number, files.ToArray(), replies, canFiles, turn.MessageIndex != null);
    }

    static string Text(byte[] bytes)
    {
        if (bytes.Length > 2_000_000 || Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) >= 0) return "";
        return new UTF8Encoding(false).GetString(bytes).TrimStart('﻿');
    }

    /// <summary>
    /// Rewinds the session to before your message <paramref name="turnId"/>. Files go back request by request, newest first,
    /// with Undo run's rule (a file changed outside Mason since is left as it is and named).
    /// The conversation loses that request and everything after it, model context too, and the request text is
    /// returned for the request box.
    /// </summary>
    public static RewindDone Apply(CodeStore store, CodeSession session, Guid turnId, RewindScope scope)
    {
        Idle(session);
        int index = Index(session, turnId);
        var turn = session.Turns[index];
        bool files = scope is RewindScope.Both or RewindScope.Files, conversation = scope is RewindScope.Both or RewindScope.Conversation;
        var noUndoPoint = new InvalidOperationException("The files can't be put back: Mason kept no undo point for this message.");
        if (files && turn.SnapshotBefore == null) throw noUndoPoint;
        if (conversation && turn.MessageIndex == null) throw new InvalidOperationException("The conversation can't be rewound to this message: it was sent before rewinding was available.");
        SnapshotRestore? restored = null;
        if (files)
        {
            try { restored = CodeSnapshots.Restore(store.SettingsRoot, session.Workspace, Back(session, index)); }
            catch (FileNotFoundException) { throw noUndoPoint; }
            Follow(session, restored);
            CodeRewind.MarkUndone(session, session.Turns.Skip(index).Where(t => t.Role == "user" && (t.SnapshotBefore != null || t.Edits.Count > 0)));
        }
        int removed = 0;
        if (conversation)
        {
            removed = session.Turns.Count - index;
            int messages = Math.Clamp(turn.MessageIndex!.Value, 0, session.Messages.Count);
            session.Messages.RemoveRange(messages, session.Messages.Count - messages);
            session.ClearedResultsBefore = Math.Min(session.ClearedResultsBefore, messages);
            session.DroppedThinkingBefore = Math.Min(session.DroppedThinkingBefore, messages);
            int activities = Math.Clamp(turn.FirstActivity, 0, session.Activities.Count);
            var kept = session.Activities.Take(activities).Select(a => a.Id).ToHashSet();
            session.Activities.RemoveRange(activities, session.Activities.Count - activities);
            int caught = Math.Clamp(turn.FirstCaught, 0, session.Caught.Count);
            session.Caught.RemoveRange(caught, session.Caught.Count - caught);
            session.Helpers.RemoveAll(h => !kept.Contains(h.ActivityId));
            session.Checkpoints.RemoveAll(c => c.ThroughMessages > session.Messages.Count);
            session.Turns.RemoveRange(index, session.Turns.Count - index);
            session.Ending = null; session.RepeatStop = null; session.SuggestedNote = null; session.Ask = null; session.PendingInput.Clear();
            session.Draft = turn.Text;
        }
        else if (files)
        {
            // The conversation stays, so the model is told the files moved under it.
            session.Messages.Add(new("user", "The user rewound the files to how they were before “" + Clip(turn.Text, 60) + "”. Re-read affected files before relying on earlier observations." +
                (restored!.Conflicts.Length > 0 ? " Left as they are because they changed since: " + string.Join(", ", restored.Conflicts.Take(20)) : "") +
                (restored.NotPutBack.Length > 0 ? " Could not be put back: " + restored.NotPutBackWords : "") + SavedForModel(restored)));
        }
        var done = new RewindDone(scope, turn.Text, restored, removed);
        session.State = "Ready";
        session.Detail = done.Summary;
        if (!conversation) session.Activities.Add(new() { Tool = "rewind_turn", State = "Completed", Result = done.Summary });
        store.Save(session);
        return done;
    }

    /// <summary>After Undo, Redo or a rewind moved files, each open change follows its file: one that is as it was before the
    /// change is undone, and one that was put at another state takes that state as Mason's latest. A redo opens the change of
    /// a file it brought back again.</summary>
    internal static void Follow(CodeSession session, SnapshotRestore moved, bool redo = false)
    {
        var scope = new CodeWorkspace(session.Workspace);
        if (redo)
            foreach (var path in moved.Moved.Select(Norm).Distinct(StringComparer.OrdinalIgnoreCase))
                if (session.Changes.LastOrDefault(c => Norm(c.Path).Equals(path, StringComparison.OrdinalIgnoreCase)) is { Restored: true, Decision: CodeChangeDecisions.Undone } undone) { undone.Restored = false; undone.Decision = null; }
        var went = moved.Moved.Except(moved.Conflicts, StringComparer.OrdinalIgnoreCase).Select(Norm).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var saved = moved.Saved.Select(Norm).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var change in session.Changes.Where(c => !c.Restored))
        {
            try
            {
                var current = File.Exists(scope.Resolve(change.Path)) ? scope.Read(change.Path) : null;
                if (current?.Content == change.Before) { change.Restored = true; change.Decision = CodeChangeDecisions.Undone; continue; }
                // Back at a version of the user's, which "Undo file" doesn't go past either.
                if (saved.Contains(Norm(change.Path))) { CodeFileEdit.Close(change); continue; }
                // What the user did to a file is not taken for Mason's.
                if (!went.Contains(Norm(change.Path)) || (current == null ? change.AfterMissing : current.Sha256 == change.AfterHash)) continue;
                (change.After, change.AfterHash, change.AfterMissing, change.Own, change.Decision) = (current?.Content ?? "", current?.Sha256 ?? "", current == null, null, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { }
        }
    }
}

/// <summary>Which changes the Changes panel lists: This run, Whole session, or Not committed (git, when the project is a repository).</summary>
public enum CodeChangeScope { ThisRun, WholeSession, NotCommitted }

public static class CodeChangeScopes
{
    public static string Name(CodeChangeScope scope) => scope switch { CodeChangeScope.ThisRun => "This run", CodeChangeScope.NotCommitted => "Not committed", _ => "Whole session" };

    /// <summary>The latest request that changed files and was not undone.</summary>
    public static CodeTurn? LatestRun(CodeStore? store, CodeSession session) =>
        session.Turns.LastOrDefault(t => t.Role == "user" && !t.Undone && CodeTurnRewind.FilesOf(store, session, t).Count > 0);

    /// <summary>The changes the latest run made, from the whole list the panel shows.</summary>
    public static IReadOnlyList<CodeChange> ThisRun(CodeStore? store, CodeSession session)
    {
        if (LatestRun(store, session) is not { } run) return [];
        var paths = CodeTurnRewind.FilesOf(store, session, run);
        return CodeChangeDecisions.Listed(session).Where(c => paths.Contains(CodeTurnRewind.Norm(c.Path))).ToList();
    }

    /// <summary>This run when a run changed files, otherwise the whole session.</summary>
    public static CodeChangeScope Default(CodeStore? store, CodeSession session) => ThisRun(store, session).Count > 0 ? CodeChangeScope.ThisRun : CodeChangeScope.WholeSession;

    /// <summary>"From “Make the atmosphere slider bigger…” · 2 files".</summary>
    public static string Caption(CodeStore? store, CodeSession session, CodeChangeScope scope, int files)
    {
        string count = CodeTurnRewind.Count(files, "file", "files");
        if (scope == CodeChangeScope.ThisRun && LatestRun(store, session) is { } run) return "From “" + CodeTurnRewind.Clip(run.Text, 40) + "” · " + count;
        if (scope == CodeChangeScope.NotCommitted) return "Against the last commit · " + count;
        return "Every change in this session · " + count;
    }

    /// <summary>The words under the list in This run: what is still to go, and the files of earlier runs.</summary>
    public static string Footer(CodeStore? store, CodeSession session, IReadOnlyList<CodeChange> shown)
    {
        int go = shown.Count(c => c.Decision == null && !c.Restored);
        var outside = CodeChangeDecisions.Listed(session).Where(c => !shown.Contains(c)).ToList();
        string first = go + " to go.";
        if (outside.Count == 0) return first + " Nothing is final until you commit.";
        int runs = session.Turns.Count(t => t.Role == "user" && t != LatestRun(store, session) && CodeTurnRewind.FilesOf(store, session, t).Count > 0);
        string from = runs == 1 ? "the first run" : "earlier runs";
        if (outside.All(c => c.Decision == CodeChangeDecisions.Kept)) return $"{first} The {CodeTurnRewind.Count(outside.Count, "file", "files")} from {from} {(outside.Count == 1 ? "was" : "were")} kept earlier — see them under Whole session.";
        return $"{first} {CodeTurnRewind.Count(outside.Count, "more file", "more files")} from {from} {(outside.Count == 1 ? "is" : "are")} under Whole session.";
    }

    /// <summary>Whether the project is a Git repository (its own .git folder), so Not committed is offered.</summary>
    public static bool IsRepository(string workspace)
    {
        try { return Directory.Exists(Path.Combine(Path.GetFullPath(workspace), ".git")); }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The working tree against HEAD, as read-only changes (Before from HEAD, After from disk). Runs Git when you
    /// ask for this view.</summary>
    public static async Task<IReadOnlyList<CodeChange>> NotCommitted(string workspace, CancellationToken ct)
    {
        var status = await CodeGit.FullStatus(workspace, ct);
        var scope = new CodeWorkspace(workspace);
        var list = new List<CodeChange>();
        var shown = status.Files.Take(200).ToArray();
        var asked = shown.Where(f => !f.Status.Contains('?') && !f.Status.StartsWith('A')).Select(f => f.PreviousPath ?? f.Path).Distinct(StringComparer.Ordinal).ToArray();
        var committed = await Task.Run(() => CodeOwnGit.AtHead(scope.Root, asked, ct), ct);
        foreach (var file in shown)
        {
            ct.ThrowIfCancellationRequested();
            string? before = committed.TryGetValue(file.PreviousPath ?? file.Path, out var bytes) ? new UTF8Encoding(false).GetString(bytes).TrimStart('﻿') : null;
            string after = "";
            try
            {
                var full = scope.Resolve(file.Path);
                if (File.Exists(full) && new FileInfo(full).Length < 2_000_000) after = scope.Read(file.Path).Content;
                else if (Directory.Exists(full)) continue;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { continue; }
            // A checkout with CRLF line endings compares against the commit in the same endings.
            if (before != null && after.Contains("\r\n") && !before.Contains("\r\n")) before = before.Replace("\n", "\r\n");
            list.Add(new CodeChange { Path = file.Path, Before = before, After = after });
        }
        return list;
    }
}
