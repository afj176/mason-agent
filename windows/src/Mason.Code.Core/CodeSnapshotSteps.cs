namespace Mason.Code;

/// <summary>One step from a snapshot of the workspace to another. <see cref="Edits"/> is set for a request that Mason was
/// stopped in the middle of: it has no snapshots of its own, so its edit tools' notes say what goes back, and what else
/// differs between the two snapshots around it is only named.</summary>
public sealed record SnapshotStep(Guid? From, Guid? To)
{
    public IReadOnlyList<TurnEdit>? Edits { get; init; }
}

/// <summary>The files of a project as the steps planned so far leave them: what is on disk, or the version a step puts there.</summary>
sealed class FolderAhead(string workspace, SnapshotVersions versions)
{
    readonly string root = Path.GetFullPath(workspace);
    readonly Dictionary<string, string?> found = new(StringComparer.OrdinalIgnoreCase), moved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The hash of the file on disk, null without one and empty when it can't be read. Looked up once.</summary>
    public string? OnDisk(string path) => found.TryGetValue(path, out var hash) ? hash : found[path] = Now(path);
    /// <summary>The same, looked up now.</summary>
    public string? Now(string path) { var full = Path.Combine(root, path); return File.Exists(full) ? CodeSnapshots.CurrentHash(full) : null; }
    public bool Moved(string path) => moved.ContainsKey(path);
    public string? Hash(string path) => moved.TryGetValue(path, out var to) ? to : OnDisk(path);
    public void Move(string path, string? to) => moved[path] = to;

    public byte[]? Read(string path)
    {
        if (moved.TryGetValue(path, out var to)) return to == null ? null : versions.Read(to);
        var info = new FileInfo(Path.Combine(root, path));
        return info.Exists && info.Length <= CodeSnapshots.MaxFileBytes ? File.ReadAllBytes(info.FullName) : null;
    }
}

public static partial class CodeSnapshots
{
    /// <summary>
    /// Several steps, one after the other (docs/design/review-fixes.md §2): each finds the files as the steps before it left
    /// them, and a file that is not as it expects stays there and is named. Nothing is written yet. A file that several
    /// steps change is listed once, with the version it ends at.
    /// </summary>
    internal static (SnapshotChange[] Changes, SnapshotVersions Versions, FolderAhead Folder) Plan(string settingsRoot, string workspace, IEnumerable<SnapshotStep> steps)
    {
        var versions = new SnapshotVersions(settingsRoot, workspace); var folder = new FolderAhead(workspace, versions);
        var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var left = new Dictionary<string, SnapshotChange>(StringComparer.OrdinalIgnoreCase); var saved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CodeIgnore? ignore = null;
        foreach (var step in steps)
        {
            WorkspaceSnapshot? to = null; SnapshotChange[] changes;
            if (step.Edits is { } edits) changes = Noted(settingsRoot, workspace, step, edits, folder, versions);
            else
            {
                (var from, to) = Both(settingsRoot, workspace, step.From!.Value, step.To!.Value);
                (from, to) = Completed(settingsRoot, workspace, from, to);
                versions.Know(from); versions.Know(to);
                changes = Plan(workspace, from, to, folder);
            }
            foreach (var change in changes)
            {
                paths.Add(change.Path);
                // Where this step leads to is where the file is, whatever kept a later request's change in place.
                if (change.There) { left.Remove(change.Path); continue; }
                // The first reason is the true one: a version that is lost leaves the file at another than the next step expects.
                if (change.Lost || change.Conflict) { left.TryAdd(change.Path, change); continue; }
                // A snapshot of an earlier version did not note what the ignore rules hid: such a file was never in it because of them.
                if (change.To == null && to is { LeftOut: null } && (ignore ??= new CodeIgnore(Path.GetFullPath(workspace))).Ignored(change.Path, false)) continue;
                folder.Move(change.Path, change.To); left.Remove(change.Path);
                if (change.Saved) saved.Add(change.Path); else saved.Remove(change.Path);
            }
        }
        return (paths.Select(path =>
        {
            bool moves = folder.Moved(path) && folder.Hash(path) != folder.OnDisk(path);
            var at = new SnapshotChange(path, folder.OnDisk(path), folder.Hash(path), false) { Moves = moves, There = !moves, Saved = saved.Contains(path) };
            return left.TryGetValue(path, out var why) ? at with { Conflict = why.Conflict, FromLost = why.FromLost, ToLost = why.ToLost, There = false } : at;
        }).ToArray(), versions, folder);
    }

    /// <summary>What a request that has no snapshots is known to have changed: its edit tools' files go back to what each found. The
    /// rest of what differs around it may be its commands' work or the user's, so it stays and is named.</summary>
    static SnapshotChange[] Noted(string settingsRoot, string workspace, SnapshotStep step, IReadOnlyList<TurnEdit> edits, FolderAhead folder, SnapshotVersions versions)
    {
        var changes = new Dictionary<string, SnapshotChange>(StringComparer.OrdinalIgnoreCase);
        foreach (var edit in edits)
        {
            var path = edit.Path.Replace('\\', '/');
            string? to = edit.Before == null ? null : versions.Give(CodeWorkspace.TextBytes(edit.Before, edit.Bom)), from = edit.AfterHash.Length == 0 ? null : edit.AfterHash;
            var current = folder.Hash(path);
            changes[path] = new(path, from, to, current != to && (current != from || edit.ExternalChange)) { There = current == to, Saved = edit.Saved && to != null };
        }
        if (step is { From: { } later, To: { } earlier })
        {
            var (a, b) = Both(settingsRoot, workspace, later, earlier);
            foreach (var change in Compare(settingsRoot, workspace, a, b)) changes.TryAdd(change.Path, change with { Conflict = true, FromLost = false, ToLost = false });
        }
        return changes.Values.ToArray();
    }
}
