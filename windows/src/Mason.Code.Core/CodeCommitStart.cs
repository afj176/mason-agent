using System.Text.Json.Serialization;

namespace Mason.Code;

/// <summary>
/// What a request finds when it begins, for "Also commit after each run" (docs/design/review-fixes.md §3): the commit that is
/// current, and the files with uncommitted changes that aren't Mason's, by their path from the project, with Git's two letters for
/// each. They stay out of the commit after the run. <see cref="Others"/> is null when Git couldn't say.
/// </summary>
public sealed partial record CodeCommitStart(string? Head, Dictionary<string, string>? Others)
{
    /// <summary>The step of a run that is its commit: its result says what became of it.</summary>
    public const string Tool = "commit_run";
    /// <summary>The request this one goes on with, when it was paused: they are one request, and one commit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? GoesOnWith { get; init; }

    /// <summary><paramref name="paused"/> is the request that Continue goes on with.</summary>
    internal static CodeCommitStart Now(string settingsRoot, CodeSession session, CodeWorkspace scope, CodeTurn? paused, CancellationToken ct)
    {
        string? head; ILookup<string, CodeSnapshotGit.Changed> open; HashSet<string> same = [];
        try
        {
            // A repository that the run itself makes begins with nothing of anybody's.
            if (!CodeOwnGit.InCheckout(scope.Root)) return new(null, []);
            if (CodeOwnGit.Place(scope.Root, ct) is not { } place) return new(null, null);
            open = CodeSnapshotGit.Dirty(place.Top, place.Folder, out head, ct);
            // A Git LFS file that only looks changed (§4) holds nobody's work, unless a version of it is staged.
            if (open.Where(f => f.All(c => c.Letters == ".M")).Select(f => f.First().Name).ToArray() is { Length: > 0 } looks) same = CodeOwnGit.SameAsPointer(place.Top, CodeOwnGit.Programs(place.Top, ct), looks, ct);
        }
        catch (Exception e) when (CodeSnapshotGit.Failed(e)) { return new(null, null); }
        // A paused request keeps what it found; to that comes what somebody else changed since.
        var began = paused?.CommitStart;
        if (began is { Others: null }) return began with { GoesOnWith = paused!.Id };
        // The last request of this session that changed a file.
        var last = new Dictionary<string, CodeTurn>(StringComparer.OrdinalIgnoreCase);
        foreach (var turn in session.Turns.Where(t => t.Role == "user" && !t.Undone)) foreach (var path in Touched(turn)) last[path] = turn;
        var others = Copy(began?.Others);
        foreach (var file in open)
            if (!same.Contains(file.First().Name) && !others.ContainsKey(file.Key) && !(last.TryGetValue(file.Key, out var request) && IsMasons(settingsRoot, session, scope, request, file.Key))) others[file.Key] = file.First().Letters;
        return began == null ? new(head, others) : began with { Others = others, GoesOnWith = paused!.Id };
    }

    /// <summary>With the files the user saved while the request worked and a step of it changed after that: Mason's version holds that work,
    /// wherever a commit of the run's own came in between.</summary>
    internal CodeCommitStart And(IEnumerable<string> saved)
    {
        if (Others == null) return this;
        var others = Copy(Others);
        foreach (var path in saved) others[path] = "MM";
        return this with { Others = others };
    }

    static IEnumerable<string> Touched(CodeTurn request) => request.Edits.Select(e => e.Path).Concat(request.CommandPaths ?? []);

    static Dictionary<string, string> Copy(IEnumerable<KeyValuePair<string, string>>? files)
    {
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, letters) in files ?? []) copy[path] = letters;
        return copy;
    }

    /// <summary>The same from the snapshot a request began with, when the switch was turned on while it worked.</summary>
    internal static CodeCommitStart? From(WorkspaceSnapshot? snapshot) => snapshot is not { Git: true, Stopped: false } ? null
        : new(snapshot.Head, snapshot.Files.Select(f => f.Path).Concat(snapshot.LeftOut ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(p => p, _ => "MM", StringComparer.OrdinalIgnoreCase));

    /// <summary>Whether a file is as the last request that changed it left it, and held nobody else's changes when that one began.</summary>
    static bool IsMasons(string settingsRoot, CodeSession session, CodeWorkspace scope, CodeTurn last, string path)
    {
        if (last.CommitStart?.Others is not { } others || others.Keys.Contains(path, StringComparer.OrdinalIgnoreCase) || Left(settingsRoot, session, last, path) is not { } left) return false;
        try
        {
            var full = scope.Resolve(path);
            return File.Exists(full) ? CodeProtocol.Hash(File.ReadAllBytes(full)) == left.Hash : left.Hash == null && !Directory.Exists(full);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>The version a request left a file in: its hash (null: no file) and what is in it. Null when it is not known.</summary>
    static RunFile? Left(string? settingsRoot, CodeSession session, CodeTurn request, string path)
    {
        if (request.Edits.Any(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            return session.Changes.LastOrDefault(c => !c.Restored && c.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } change ? new(change.Path, CodeOwnVersions.Left(change), () => CodeChangeDecisions.Written(change)) : null;
        // One that only a command changed is in the snapshot after the request; a file that isn't listed there was as the commit has it.
        if (settingsRoot == null || request.SnapshotAfter is not { } after || CodeSnapshots.Read(settingsRoot, session.Workspace, after) is not { } snapshot) return null;
        return snapshot.Files.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is not { } file ? null
            : file.Missing ? new(path, null, () => []) : new(path, file.Hash, () => CodeSnapshots.Content(settingsRoot, session.Workspace, file.Hash));
    }

    /// <summary>A file as the run left it: its hash (null: no file), and what is in it.</summary>
    internal sealed record RunFile(string Path, string? Hash, Func<byte[]> Content);

    /// <summary>The files a request changed, the part before a pause included, each as Mason's own work left it last: its edit tools, its
    /// helpers, and its commands and hooks (<paramref name="commands"/>; <paramref name="commandLast"/> names those that a command wrote last).</summary>
    internal static List<RunFile> Files(string? settingsRoot, CodeSession session, CodeTurn request,
        IReadOnlyDictionary<string, (string? From, string? To)>? commands, IReadOnlySet<string>? commandLast)
    {
        var found = new Dictionary<string, RunFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in Parts(session, request))
        {
            foreach (var path in part.Edits.Select(e => e.Path)) if (Left(settingsRoot, session, part, path) is { } edited) found[path] = edited;
            if (part != request) { foreach (var path in part.CommandPaths ?? []) if (Left(settingsRoot, session, part, path) is { } made) found[path] = made; }
            else if (settingsRoot != null)
                foreach (var (path, (from, to)) in commands ?? new Dictionary<string, (string? From, string? To)>())
                    if (from != to && (commandLast?.Contains(path) == true || !part.Edits.Any(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && found.ContainsKey(path))))
                        found[path] = new(path, to, () => CodeSnapshots.Content(settingsRoot, session.Workspace, to!));
        }
        return [.. found.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A request and the paused ones it goes on with, the first one first.</summary>
    static List<CodeTurn> Parts(CodeSession session, CodeTurn request)
    {
        var parts = new List<CodeTurn> { request };
        while (parts.Count < session.Turns.Count && parts[0].CommitStart?.GoesOnWith is { } id && session.Turns.Find(t => t.Id == id) is { Undone: false } earlier) parts.Insert(0, earlier);
        return parts;
    }

    /// <summary>Of these files, the ones that hold other uncommitted changes. A commit the run made itself (<paramref name="taken"/> has the
    /// files of these) may have taken them in; one that was partly staged before may still hold the rest.</summary>
    internal HashSet<string> Apart(IEnumerable<string> files, Func<IEnumerable<string>> taken)
    {
        var others = Copy(Others);
        var apart = files.Where(others.ContainsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (apart.Count > 0) apart.ExceptWith(taken().Where(path => others.TryGetValue(path, out var letters) && letters.IndexOfAny(['.', '?']) >= 0).ToArray());
        return apart;
    }

    /// <summary>Why a run isn't committed whatever it changed, or null: a JSON file it broke, or the project's own check.</summary>
    internal static string? Unchecked(bool brokenJson, bool unverified, string? verification) =>
        brokenJson ? "Not committed: a JSON file the run changed can't be read."
        : !unverified ? null
        : verification?.Contains("failed", StringComparison.Ordinal) == true ? "Not committed: the project's check did not pass."
        : verification?.Contains("stale", StringComparison.Ordinal) == true ? "Not committed: files changed after the project's check."
        : "Not committed: the project's check was not run.";

    /// <summary>What Git says when it refuses, a hook of the user's for one: the last line of it is the reason.</summary>
    internal static string Refused(string message)
    {
        var last = message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "Git stopped";
        if (last.StartsWith("git failed: ", StringComparison.Ordinal)) last = last["git failed: ".Length..];
        return "Couldn't commit: " + (last.Length > 200 ? last[..199] + "…" : last);
    }

    /// <summary>"a.txt", "a.txt and b.txt", or the first two of more than three and how many there are besides.</summary>
    internal static string Names(IReadOnlyList<string> files) => files.Count > 3 ? $"{files[0]}, {files[1]} and {files.Count - 2} more"
        : files.Count == 1 ? files[0] : string.Join(", ", files.Take(files.Count - 1)) + " and " + files[^1];

    /// <summary>After a request, only the files it changed still matter: a session doesn't keep the names of every open file.</summary>
    internal static void Trim(CodeSession session, CodeTurn? but)
    {
        foreach (var turn in session.Turns)
        {
            if (turn == but || turn.CommitStart is not { Others.Count: > 0 } start) continue;
            var touched = Touched(turn).ToHashSet(StringComparer.OrdinalIgnoreCase);
            turn.CommitStart = start with { Others = Copy(start.Others.Where(f => touched.Contains(f.Key))) };
        }
    }

    /// <summary>Whether a file held other changes when the request began, so that it stays out of the commit.</summary>
    internal bool Holds(string path) => Others?.Keys.Contains(path, StringComparer.OrdinalIgnoreCase) == true;
}
