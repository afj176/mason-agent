using System.Text.Json;

namespace Mason.Code;

/// <summary>Forking a session from an earlier request, and moving a session between machines as a JSON file.</summary>
public static class CodeSessionTransfer
{
    public const int FormatVersion = 1;
    public sealed record Exported(int Format, string App, DateTimeOffset At, bool Sanitized, CodeSession Session);

    public static bool CanFork(CodeTurn turn) => turn.Role == "user" && turn.MessageIndex != null;

    /// <summary>A new session holding the conversation before <paramref name="turnId"/>, with that request in the
    /// composer so it can be edited and sent again. With <paramref name="restoreFiles"/> the files go back too, as "Rewind to
    /// here" takes them back: request by request, and what the user changed since stays and is named. They are the source
    /// session's files, so its requests read as undone and Redo brings them back there.</summary>
    public static (CodeSession Session, SnapshotRestore? Files) Fork(CodeStore store, CodeSession source, Guid turnId, bool restoreFiles)
    {
        if (source.State is "Running" or "Awaiting review") throw new InvalidOperationException("Stop the active turn before forking.");
        var index = source.Turns.FindIndex(t => t.Id == turnId);
        if (index < 0 || !CanFork(source.Turns[index])) throw new InvalidOperationException("This request was recorded before forking was available.");
        var turn = source.Turns[index];
        var copy = Clone(source);
        SnapshotRestore? files = restoreFiles && turn.SnapshotBefore != null ? CodeTurnRewind.Apply(store, source, turnId, RewindScope.Files).Files : null;
        var fork = store.New(source.Workspace);
        fork.Title = (source.Title.Length > 46 ? source.Title[..46] + "…" : source.Title) + " · fork";
        fork.Model = copy.Model; fork.AskedForImages = copy.AskedForImages;
        fork.Mode = copy.Mode; fork.Permission = copy.Permission >= CodePermission.Auto ? CodePermission.ReviewEdits : copy.Permission;
        fork.Network = copy.Network; fork.Shell = copy.Shell; fork.ShellExecutable = copy.ShellExecutable; fork.Reasoning = copy.Reasoning; fork.Agent = copy.Agent;
        fork.Messages = copy.Messages.Take(turn.MessageIndex!.Value).ToList();
        fork.ClearedResultsBefore = Math.Min(copy.ClearedResultsBefore, fork.Messages.Count);
        fork.DroppedThinkingBefore = Math.Min(copy.DroppedThinkingBefore, fork.Messages.Count);
        fork.Turns = copy.Turns.Take(index).ToList();
        int activities = turn.FirstActivity;
        fork.Activities = copy.Activities.Take(Math.Min(activities, copy.Activities.Count)).ToList();
        fork.Caught = copy.Caught.Take(Math.Clamp(turn.FirstCaught, 0, copy.Caught.Count)).ToList();
        fork.Checkpoints = [];
        fork.Draft = turn.Text;
        fork.State = "Ready";
        fork.Detail = "Forked before “" + (turn.Text.Length > 50 ? turn.Text[..50] + "…" : turn.Text) + "”. Edit the request and send it." +
            (files is { } f ? $" Files put back: {f.Restored + f.Created + f.Deleted}" + (f.Conflicts.Length > 0 ? "; changed since and left alone: " + CodeTurnRewind.Names(f.Conflicts) + "." : ".") + (f.NotPutBack.Length > 0 ? " Could not be put back: " + f.NotPutBackWords + "." : "") + (f.Saved.Length > 0 ? " " + f.SavedWords : "")
                : restoreFiles ? " The files stay as they are: Mason kept no undo point for this message." : "");
        store.Save(fork);
        return (fork, files);
    }

    /// <summary>What was typed after /export: a file's name, which may have spaces in it or stand in quotes, and "sanitized" as
    /// the last or the first word. The name is empty when none was typed.</summary>
    public static (string Name, bool Sanitized) ExportWords(string typed)
    {
        var line = typed.Trim(); bool sanitized = true; int first = line.IndexOfAny([' ', '\t']), last = line.LastIndexOfAny([' ', '\t']);
        if (Asks(line[(last + 1)..])) line = last < 0 ? "" : line[..last];
        else if (first > 0 && Asks(line[..first])) line = line[first..];
        else sanitized = false;
        return (line.Trim().Trim('"').Trim(), sanitized);
        static bool Asks(string word) => word.Equals("sanitized", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The session as a file. With <paramref name="sanitize"/> it is <see cref="CodeSanitizedCopy"/>.</summary>
    public static string Export(CodeSession session, bool sanitize)
    {
        // A file larger than a session may be could not be imported again.
        var copy = sanitize ? CodeSanitizedCopy.Of(session) : Clone(CodeStore.Fitting(session));
        copy.Terminals = []; copy.Delivery = null; copy.Experiment = null;
        return JsonSerializer.Serialize(new Exported(FormatVersion, "Mason Agent", DateTimeOffset.UtcNow, sanitize, copy), new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Adds an exported session to <paramref name="workspace"/> under a new ID. Snapshots are not carried over.</summary>
    public static CodeSession Import(CodeStore store, string json, string workspace)
    {
        if (json.Length > CodeJournal.Limit) throw new InvalidDataException("The session file exceeds 24 MiB.");
        var exported = JsonSerializer.Deserialize<Exported>(json) ?? throw new InvalidDataException("Not a Mason session export.");
        if (exported.Format != FormatVersion || exported.Session == null) throw new InvalidDataException("Unsupported session export format.");
        var target = store.New(workspace);
        var s = exported.Session;
        target.Title = s.Title + " · imported";
        target.Messages = s.Messages; target.Activities = s.Activities; target.Caught = s.Caught; target.Changes = [];
        target.Turns = s.Turns.Select(t => { t.SnapshotBefore = t.SnapshotAfter = t.VerifiedSnapshot = null; t.CommitStart = null; t.Edits = []; return t; }).ToList();
        target.Mode = s.Mode; target.Reasoning = s.Reasoning; target.Agent = s.Agent;
        target.Detail = "Imported " + (exported.Sanitized ? "a sanitized" : "a") + " session from " + exported.At.ToLocalTime().ToString("g") + ". File history and undo stay with the original.";
        store.Save(target);
        return target;
    }

    static CodeSession Clone(CodeSession session) => JsonSerializer.Deserialize<CodeSession>(JsonSerializer.Serialize(session))!;
}
