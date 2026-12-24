using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>Where a background run works: its worktree (with the branch and the snapshot it started from), or the
/// project folder itself with a warning.</summary>
public sealed record BackgroundPlace(string Project, string Workspace, string? Branch, ExperimentOrigin? Origin, string? Warning)
{
    public bool InWorktree => Branch != null && Origin != null;
}

/// <summary>One file a background run changed, for the Done card and /bg apply.</summary>
public sealed record BackgroundFile(string Path, int Added, int Removed, int Hunks);

/// <summary>B1–B6: background runs. They work in their own worktree by default, run in the detached task worker, take
/// GPU turns with the foreground, and are mirrored into the session list so they can be opened and watched.</summary>
public static partial class CodeBackground
{
    public const string Caption = "Works in its own copy of the project (a worktree). You review and apply its changes when it's done.";
    public const string NoGitWarning = "No git repository: this run edits your project folder directly";
    public const string NoGitQuestion = "This project is not a Git repository, and a background run works in its own copy of the project, which needs Git. Initialise Git here, or run in the project folder?";
    public const string Running = "Running", WaitingForGpu = CodeGpuTurns.Waiting, NeedsOk = "Needs your OK", Done = "Done", Stopped = "Stopped", Failed = "Failed";

    /// <summary>The session title: "Background: " and the request's first line.</summary>
    public static string Title(string request)
    {
        var line = request.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "request";
        return "Background: " + (line.Length > 60 ? line[..59] + "…" : line);
    }

    /// <summary>A short branch-safe name from the request: its first words and four random letters.</summary>
    public static string Slug(string request)
    {
        var words = Words().Matches(request.ToLowerInvariant()).Select(m => m.Value).Take(4);
        var stem = string.Join('-', words);
        if (stem.Length > 32) stem = stem[..32].TrimEnd('-');
        return (stem.Length == 0 ? "run" : stem) + "-" + Guid.NewGuid().ToString("N")[..4];
    }

    static Task<string> Git(string folder, IEnumerable<string> args, CancellationToken ct, int seconds = 60, GitUse use = GitUse.Look) =>
        CodeOwnGit.Ask(folder, args, ct, seconds: seconds, use: use);

    /// <summary>Whether the folder is a Git checkout with at least one commit, which a worktree needs.</summary>
    public static async Task<bool> IsRepository(string project, CancellationToken ct)
    {
        // The project must be the top of the repository, as on macOS and Linux: a folder inside a larger checkout is not
        // one Mason can copy into a worktree, and runs in place with the warning instead.
        var root = new CodeWorkspace(project).Root;
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git"))) return false;
        try { await Git(project, ["rev-parse", "--verify", "--quiet", "HEAD"], ct, 20); return true; }
        catch (Exception e) when (e is InvalidDataException or IOException or FileNotFoundException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>B2: the user chose to initialise Git: a repository with one commit of the project as it is.</summary>
    public static async Task InitRepository(string project, CancellationToken ct)
    {
        var root = new CodeWorkspace(project).Root;
        if (!Directory.Exists(Path.Combine(root, ".git"))) await Git(root, ["init", "--quiet"], ct);
        await Git(root, ["add", "--all"], ct, 120, GitUse.Add);
        await Git(root, ["-c", "user.name=Mason", "-c", "user.email=mason@localhost", "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", "Starting point for Mason background runs"], ct, 120);
    }

    /// <summary>B2: a worktree from the project as it is now (uncommitted and untracked files included) on branch
    /// mason/SLUG, under the profile's worktrees folder. A folder that is not a repository, or a same-folder choice,
    /// runs in the project folder; only the first of those carries the warning.</summary>
    public static async Task<BackgroundPlace> Prepare(string project, string dataHome, string request, bool sameFolder, CancellationToken ct)
    {
        var root = new CodeWorkspace(project).Root;
        if (sameFolder) return new(root, root, null, null, null);
        if (!await IsRepository(root, ct)) return new(root, root, null, null, NoGitWarning);
        var slug = Slug(request);
        var parent = Path.Combine(Path.GetFullPath(dataHome), "worktrees");
        Directory.CreateDirectory(parent);
        var destination = Path.Combine(parent, (Path.GetFileName(root) is { Length: > 0 } name ? name : "project") + "-" + slug);
        var origin = await CodeExperiment.Fork(new CodeSession { Workspace = root }, destination, "mason/" + slug, ct);
        return new(root, new CodeWorkspace(destination).Root, "mason/" + slug, origin, null);
    }

    // ---- states ---------------------------------------------------------------------------------------------------

    /// <summary>B3: the state word, the same everywhere: Running, Waiting for the GPU, Needs your OK, Done, Stopped, Failed.</summary>
    public static string State(LocalTaskStatus status)
    {
        if (status.State == "Waiting for approval" && status.Active) return NeedsOk;
        if (status.Active) return status.GpuWait ? WaitingForGpu : Running;
        return (status.Ending ?? status.State) switch
        {
            CodeRunEnding.Done or "Completed" => Done,
            CodeRunEnding.Failed or CodeRunEnding.ModelUnavailable or CodeRunEnding.Blocked or "Failed" or "Blocked" => Failed,
            _ => Stopped
        };
    }

    /// <summary>The line under the title: what the run is doing or how it ended.</summary>
    public static string Line(LocalTaskStatus status)
    {
        var state = State(status);
        string FilesChanged() => status.Files == 1 ? "1 file changed" : status.Files + " files changed";
        return state switch
        {
            Running when status.WaitingFor is { Length: > 0 } model => "Waiting for " + model + " to be free",
            Running or WaitingForGpu => state + " · step " + status.Step + " · Mason caught " + status.Caught,
            NeedsOk => NeedsOk + (status.Decision is { } waiting ? " · " + CodeVisible.Line(waiting.Approval.Description) : ""),
            Done => Done + " · " + FilesChanged(),
            _ => state + (CodeRunEnding.Look(status.Ending)?.Headline is { } headline ? " · " + headline : "") + (status.Detail.Length > 0 ? " · " + status.Detail.ReplaceLineEndings(" ") : "")
        };
    }

    /// <summary>What the worker writes into its status after each step of the run.</summary>
    public static LocalTaskStatus Progress(LocalTaskStatus status, CodeSession session, int firstTurn)
    {
        return status with
        {
            Step = session.Turns.Skip(firstTurn).Count(t => t.Role == "assistant"), Caught = session.Caught.Count,
            Files = session.Changes.Count(c => !c.Restored && (c.AfterHash.Length > 0 || c.AfterMissing))
        };
    }

    // ---- the worker's session and the session list -----------------------------------------------------------

    static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = false };
    /// <summary>The journal's write time and length when Sync last copied it, per background session.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (DateTime, long)> seen = new();
    static (DateTime, long)? Stamp(LocalTasks tasks, Guid session, Guid id)
    {
        try { var file = new FileInfo(Path.Combine(tasks.Journal(id), "code-sessions", session.ToString("N") + ".json")); return file.Exists ? (file.LastWriteTimeUtc, file.Length) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The worker's session as its journal has it now, or null while it cannot be read.</summary>
    public static CodeSession? Journal(LocalTasks tasks, Guid id, LocalTaskStatus? status = null)
    {
        status ??= tasks.Status(id);
        if (status.Session is not { } session) return null;
        var path = Path.Combine(tasks.Journal(id), "code-sessions", session.ToString("N") + ".json");
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 24 * 1024 * 1024) return null;
                return JsonSerializer.Deserialize<CodeSession>(stream, Read);
            }
            catch (IOException) { Thread.Sleep(30); }
            catch (UnauthorizedAccessException) { Thread.Sleep(30); }
            catch (JsonException) { Thread.Sleep(30); }
        }
        return null;
    }

    /// <summary>B3: copies every background run into <paramref name="store"/>'s session list, titled "Background: …" and
    /// listed under its project, while it runs and once more when it ends. After that it is an ordinary session.
    /// Returns the sessions that were added or changed.</summary>
    public static IReadOnlyList<CodeSession> Sync(CodeStore store, LocalTasks tasks, string? project = null) => Apply(store, ReadUpdates(store, tasks, project));

    /// <summary>Said when a run is opened whose session is gone.</summary>
    public const string SessionDeleted = "You deleted this run's session.";

    /// <summary>One background run's newest journal, read by <see cref="ReadUpdates"/> and copied by <see cref="Apply"/>.</summary>
    public sealed record Update(Guid Task, Guid Session, LocalTaskSpec Spec, LocalTaskStatus Status, CodeSession Journal, (DateTime, long)? Stamp, bool HomeExists);

    /// <summary>The file half of <see cref="Sync"/>: reads the task folders and the journals that changed. Touches no
    /// session, so the app runs it off the UI thread and applies the result there (harness-speed §9).</summary>
    public static IReadOnlyList<Update> ReadUpdates(CodeStore store, LocalTasks tasks, string? project = null)
    {
        var found = new List<Update>();
        IEnumerable<Guid> all;
        try { all = tasks.Everything().ToArray(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return found; }
        foreach (var id in all)
        {
            try
            {
                var spec = tasks.Spec(id);
                if (spec.Terminal != null) continue;
                if (project != null && !spec.Home.Equals(new CodeWorkspace(project).Root, StringComparison.OrdinalIgnoreCase)) continue;
                var status = tasks.Status(id);
                if (status.Session is not { } sessionId) continue;
                // A settled mirror is an ordinary session: its index row says so without reading it.
                var row = store.IndexRow(sessionId);
                if (row is { BackgroundSettled: true } || tasks.IsSessionDeleted(id)) continue;
                // harness-speed §9: a running worker whose journal file has not changed since the last copy is skipped
                // without reading it (the file's write time and length, not its contents).
                var stamp = Stamp(tasks, sessionId, id);
                if (row != null && status.Active && stamp != null && seen.TryGetValue(sessionId, out var last) && last == stamp) continue;
                var journal = Journal(tasks, id, status);
                if (journal == null) continue;
                found.Add(new(id, sessionId, spec, status, journal, stamp, Directory.Exists(spec.Home) && Directory.Exists(journal.Workspace)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException) { }
        }
        return found;
    }

    /// <summary>The session half of <see cref="Sync"/>: copies what <see cref="ReadUpdates"/> found into the store's sessions.
    /// Returns the sessions that were added or changed.</summary>
    public static IReadOnlyList<CodeSession> Apply(CodeStore store, IReadOnlyList<Update> updates)
    {
        var touched = new List<CodeSession>();
        foreach (var (id, sessionId, spec, status, journal, stamp, homeExists) in updates)
        {
            try
            {
                var mine = store.Find(sessionId);
                if (mine?.BackgroundSettled == true) continue;
                if (mine == null)
                {
                    if (!homeExists) continue;
                    // A task from before background runs had a project of their own joins only a project still in the list.
                    if (spec.Project == null && store.ProjectForWorkspace(spec.Home) == null) continue;
                    store.AddProject(spec.Home);
                    mine = new CodeSession { Id = sessionId, Shell = journal.Shell, ShellExecutable = journal.ShellExecutable, Network = journal.Network };
                    store.Adopt(mine);
                }
                // Nothing new while it runs; once it has ended, the final copy below always happens.
                else if (status.Active && mine.Updated == journal.Updated && mine.State == journal.State) continue;
                mine.TakeRun(journal);
                mine.BackgroundTask = id; mine.ListedUnder = spec.Home; mine.Experiment ??= spec.Origin;
                if (spec.Connection is { } connection) mine.Model ??= connection;
                mine.Title = spec.Name;
                if (!status.Active)
                {
                    if (mine.State is "Running" or "Awaiting review")
                    {
                        mine.State = "Interrupted"; mine.Detail = status.Detail.Length > 0 ? status.Detail : "The background run ended before it finished. Its changes are kept.";
                        foreach (var activity in mine.Activities.Where(a => a.State is "Pending" or "Running")) activity.State = "Outcome unknown";
                    }
                    mine.BackgroundSettled = true;
                }
                store.Save(mine);
                touched.Add(mine);
                if (stamp != null) seen[sessionId] = stamp.Value;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException) { }
        }
        return touched;
    }

    /// <summary>How many background runs work or wait for an OK now, in any project. An open terminal is no run.</summary>
    public static int AtWork(LocalTasks tasks) => tasks.Everything().Count(id =>
    {
        try { return tasks.Spec(id).Terminal == null && tasks.Status(id).Active; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return false; }
    });

    /// <summary>B5: tells the user when a background run needs an OK or is done, once per change. The first poll only
    /// learns the current states, so opening Mason does not repeat old news.</summary>
    public sealed class Watcher(LocalTasks tasks, Action<Guid, string> notify)
    {
        readonly Dictionary<Guid, string> seen = [];
        bool primed;
        public const string DoneKind = "done", NeedsOkKind = "needs";
        /// <summary>The words of a notification: "TITLE is done" or "TITLE needs your OK".</summary>
        public static string Words(string title, string kind) => kind == DoneKind ? title + " is done" : title + " needs your OK";
        public void Poll()
        {
            IEnumerable<Guid> all;
            try { all = tasks.Everything().ToArray(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            foreach (var id in all)
            {
                string state;
                try { if (tasks.Spec(id).Terminal != null) continue; state = State(tasks.Status(id)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { continue; }
                var before = seen.GetValueOrDefault(id);
                seen[id] = state;
                if (!primed || before == state) continue;
                if (state == NeedsOk) notify(id, NeedsOkKind);
                else if (state == Done && before != null) notify(id, DoneKind);
            }
            primed = true;
        }
    }

    // ---- the Done card: files, apply, discard ----------------------------------------------------------------

    /// <summary>What the run changed: in its worktree compared with its starting snapshot, with line and hunk counts.
    /// A run in the project folder lists the changes its session recorded.</summary>
    public static async Task<BackgroundFile[]> Files(LocalTaskSpec spec, CodeSession? session, CancellationToken ct)
    {
        if (spec.Origin is not { } origin || spec.Branch == null)
            return (session?.Changes ?? []).Where(c => !c.Restored && (c.AfterHash.Length > 0 || c.AfterMissing)).Select(c =>
            {
                var rows = CodeProtocol.Diff(c.Before, c.After).ToArray();
                return new BackgroundFile(c.Path.Replace('\\', '/'), rows.Count(r => r.Kind == '+'), rows.Count(r => r.Kind == '-'), 0);
            }).ToArray();
        var fork = new CodeWorkspace(spec.Workspace);
        var files = new List<BackgroundFile>();
        foreach (var path in await CodeExperiment.Changed(fork, origin, ct))
        {
            var hunks = await CodeExperiment.Hunks(fork, origin, path, ct);
            int added = 0, removed = 0;
            foreach (var hunk in hunks)
                foreach (var line in hunk.Patch.ReplaceLineEndings("\n").Split('\n').SkipWhile(l => !l.StartsWith("@@", StringComparison.Ordinal) && !hunk.Title.StartsWith("Whole", StringComparison.Ordinal)))
                {
                    if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)) continue;
                    if (line.StartsWith('+')) added++; else if (line.StartsWith('-')) removed++;
                }
            files.Add(new(path, added, removed, hunks.Length));
        }
        return files.ToArray();
    }

    /// <summary>B5: copies the chosen files' changes from the worktree into the project. A file is written only when all its
    /// changes fit (review-fixes.md §24). Returns one line per file: "Applied PATH" or "Not applied: PATH · why".</summary>
    public static async Task<string[]> Apply(LocalTaskSpec spec, IEnumerable<string> paths, CancellationToken ct)
    {
        if (spec.Origin is not { } origin || spec.Branch == null) throw new InvalidOperationException("This run edited the project folder directly, so there is nothing to apply.");
        var fork = new CodeWorkspace(spec.Workspace);
        var results = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                await CodeExperiment.ApplyFile(fork, origin, path, ct);
                results.Add("Applied " + path);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException) { results.Add("Not applied: " + (e.Message.StartsWith(path, StringComparison.Ordinal) ? "" : path + " · ") + e.Message.Split('\n')[0]); }
        }
        return results.ToArray();
    }

    /// <summary>B5: removes the run's worktree, its branch and the worktree's undo snapshots (the user confirmed first),
    /// and leaves it out of the lists.</summary>
    public static async Task Discard(LocalTasks tasks, Guid id, CancellationToken ct)
    {
        var spec = tasks.Spec(id);
        if (tasks.Status(id).Active) throw new InvalidOperationException("Stop the run before discarding it.");
        if (spec.Branch != null && spec.Project != null && !spec.Workspace.Equals(spec.Project, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(spec.Workspace)) await Git(spec.Project, ["worktree", "remove", "--force", "--", spec.Workspace], ct, 120);
            else await Git(spec.Project, ["worktree", "prune"], ct);
            try { await Git(spec.Project, ["branch", "-D", "--", spec.Branch], ct); }
            catch (InvalidDataException) { await Git(spec.Project, ["branch", "-D", spec.Branch], ct); }
            // The worktree is gone, so its undo snapshots can never be used again.
            CodeSnapshots.Forget(tasks.Profile, spec.Workspace);
        }
        tasks.Hide(id);
    }

    // ---- the one question for a folder without Git -----------------------------------------------------------

    static string Choices(string dataHome) => Path.Combine(dataHome, "background-folders.json");
    /// <summary>B2: the user already chose to run background work in this (non-Git) project folder, so Mason does not ask again.</summary>
    public static bool RunsInFolder(string dataHome, string project)
    {
        try { return File.Exists(Choices(dataHome)) && (JsonSerializer.Deserialize<string[]>(File.ReadAllText(Choices(dataHome))) ?? []).Contains(project, StringComparer.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }
    public static void RememberRunsInFolder(string dataHome, string project)
    {
        var known = CodeSavedFile.ReadOrPutAside<string[]>(Choices(dataHome)) ?? [];
        if (known.Contains(project, StringComparer.OrdinalIgnoreCase)) return;
        ModelRecords.WriteAtomic(Choices(dataHome), JsonSerializer.Serialize(known.Append(project).TakeLast(256).ToArray()));
    }

    /// <summary>/bg apply's answer: "a" (or "all") is every file, numbers pick files, anything else applies nothing.</summary>
    public static string[] Chosen(string answer, IReadOnlyList<BackgroundFile> files)
    {
        answer = answer.Trim().ToLowerInvariant();
        if (answer is "a" or "all") return files.Select(f => f.Path).ToArray();
        var picked = new List<string>();
        foreach (var word in answer.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(word, out var n) || n < 1 || n > files.Count) return [];
            if (!picked.Contains(files[n - 1].Path)) picked.Add(files[n - 1].Path);
        }
        return picked.ToArray();
    }

    /// <summary>The Done card's first line: "In worktree BRANCH · Mason caught N".</summary>
    public static string DoneLine(LocalTaskSpec spec, LocalTaskStatus status)
    {
        var parts = new List<string> { spec.Branch != null ? "In worktree " + spec.Branch : spec.Warning ?? "In the project folder", "Mason caught " + status.Caught };
        return string.Join(" · ", parts);
    }

    // ---- the CLI's /bg ----------------------------------------------------------------------------------------

    public const string Usage =
        "/bg                  This project's background runs, newest first\n" +
        "/bg REQUEST          Run a request in the background, in its own worktree\n" +
        "/bg --same-folder REQUEST   The same, editing the project folder directly\n" +
        "/bg allow N          Allow what run N is waiting on; /bg allow 1 2 answers both (deny: /bg deny N)\n" +
        "/bg pick N C         Pick choice C of the question run N asks\n" +
        "/bg open N           Watch run N, or see what it did\n" +
        "/bg apply N          Review run N's files and apply all or some of them\n" +
        "/bg discard N        Remove run N's worktree and branch\n" +
        "/bg stop N           Stop run N, or an open terminal";

    /// <summary>/bg allow, deny and pick, and /task allow|deny: answers a waiting approval. A question with choices needs the
    /// choice's number to allow; deny picks its last choice, which keeps things as they are. Returns what was answered.</summary>
    public static string Answer(LocalTasks tasks, Guid id, TaskDecision waiting, bool allow, string? choice, string example)
    {
        var choices = waiting.Approval.Choices;
        int chosen = -1;
        if (choices.Count > 0)
        {
            if (!allow) chosen = choices.Count - 1;
            else if (choice != null && int.TryParse(choice, out var n) && n >= 1 && n <= choices.Count) chosen = n - 1;
            else throw new ArgumentException((waiting.Approval.Title ?? "This needs your answer.") + " Pick one: " +
                string.Join("  ", choices.Select((c, i) => (i + 1) + ") " + c)) + ". For example " + example + " 1.");
            allow = chosen < choices.Count - 1;
        }
        tasks.Decide(id, waiting.Id, allow, chosen);
        return chosen >= 0 ? choices[chosen] : allow ? "Allowed" : "Denied";
    }

    /// <summary>This project's runs, newest first, as /bg numbers them.</summary>
    public static Guid[] List(LocalTasks tasks, string project) => tasks.All(project)
        .Where(id => { try { return tasks.Spec(id).Terminal == null; } catch (Exception e) when (e is IOException or JsonException or InvalidDataException) { return false; } })
        .OrderByDescending(id => { try { return tasks.Status(id).Started; } catch (Exception e) when (e is IOException or JsonException or InvalidDataException) { return 0L; } }).ToArray();

    /// <summary>/bg: the numbered list, the same words as the app's Background panel.</summary>
    public static string ListText(LocalTasks tasks, string project)
    {
        var runs = List(tasks, project);
        var terminals = OpenTerminals(tasks, project);
        if (runs.Length + terminals.Length == 0) return "No background runs in this project. /bg REQUEST starts one.";
        var lines = new List<string>();
        for (int i = 0; i < runs.Length; i++)
        {
            var spec = tasks.Spec(runs[i]); var status = tasks.Status(runs[i]);
            lines.Add($"{i + 1,2}  {spec.Name}");
            lines.Add("    " + Line(status) + (spec.Branch != null ? " · in worktree " + spec.Branch : spec.Warning != null ? " · " + spec.Warning : ""));
            if (State(status) == NeedsOk) lines.Add("    " + HowToAnswer(i + 1, status));
            else if (State(status) == Done && spec.Branch != null) lines.Add($"    /bg apply {i + 1} reviews and applies its files · /bg discard {i + 1} removes it");
        }
        for (int i = 0; i < terminals.Length; i++)
        {
            int n = runs.Length + i + 1;
            lines.Add($"{n,2}  {ListName(tasks.Spec(terminals[i]))}");
            lines.Add($"    Open terminal · {Running} · /bg stop {n} stops it");
        }
        return string.Join("\n", lines);
    }

    [GeneratedRegex("[a-z0-9]+")] private static partial Regex Words();
}
