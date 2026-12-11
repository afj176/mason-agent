namespace Mason.Code;

/// <summary>
/// What a finished run shows (docs/design/thread-first.md §2 and §4): a card when it changed files, with the files and
/// Review, Keep and Undo, and the folded line of what it did. The words are the same in the app and the CLI.
/// </summary>
public static class CodeRunResult
{
    public enum Outcome { Kept, Review, NothingChanged, Running }

    /// <summary>One run's result: the pose, a headline that says what happened to the changes, and their size. The
    /// app's card and the CLI's text both read from it.</summary>
    public sealed record Result(Outcome Outcome, string Pose, string Headline, int Files, int Added, int Removed)
    {
        /// <summary>A project page the run opened with check_page, for Open preview; null when there is none.</summary>
        public string? Page { get; init; }
        /// <summary>Whether the thread shows a card at all: a run that changed no files ends with its reply alone.</summary>
        public bool Shown => Outcome != Outcome.NothingChanged;
        /// <summary>The header's change line: "14 files changed +1,284 −0".</summary>
        public string ChangeLine => Files == 0 ? "" : (Files == 1 ? "1 file changed" : Files + " files changed") + $" +{Added:N0} −{Removed:N0}";
        /// <summary>The actions for the state, in order; the first is the primary one where the state has one.</summary>
        public string[] Actions => Outcome switch
        {
            Outcome.Kept => Page != null ? ["See changes", "Undo run", "Open preview"] : ["See changes", "Undo run"],
            Outcome.Review => Page != null ? ["Review changes", "Keep all", "Undo all", "Commit…", "Open preview"] : ["Review changes", "Keep all", "Undo all", "Commit…"],
            _ => []
        };
        public bool PrimaryFirst => Outcome == Outcome.Review;
    }

    /// <summary>Poses by name (the app maps them to images): ready-to-review, working, connected.</summary>
    public const string PoseReady = "ready-to-review", PoseWorking = "running-checks", PoseConnected = "connected";

    /// <summary>The page the calls from <paramref name="start"/> up to <paramref name="end"/> last opened with check_page.</summary>
    public static string? Page(CodeSession session, int start, int end) =>
        session.Activities.Skip(start).Take(Math.Max(0, end - start)).Where(a => a.Tool is "check_page" or "browse_page" && CodeScenes.Argument(a, "task") == null)
            .Select(a => CodeScenes.Argument(a, "url") ?? CodeScenes.Argument(a, "path")).LastOrDefault(p => !string.IsNullOrEmpty(p));

    /// <summary>The card for one run. <paramref name="keep"/> is "Keep automatically"; <paramref name="changes"/> are the
    /// files the run left changed.</summary>
    public static Result ResultFor(bool running, bool keep, (int Files, int Added, int Removed) changes, string? page = null)
    {
        string Files(int n) => n == 1 ? "1 file" : n + " files";
        if (running) return new(Outcome.Running, PoseWorking, "Working…", changes.Files, changes.Added, changes.Removed);
        if (changes.Files == 0) return new(Outcome.NothingChanged, PoseConnected, "Nothing changed", 0, 0, 0);
        return keep
            ? new(Outcome.Kept, PoseReady, "Kept " + Files(changes.Files), changes.Files, changes.Added, changes.Removed) { Page = page }
            : new(Outcome.Review, PoseReady, "Ready to review", changes.Files, changes.Added, changes.Removed) { Page = page };
    }

    /// <summary>The folded activity line under a reply: "Worked 1m 12s · created 6 files · ran 1 command · checked in a browser".
    /// Counts completed work only; a run with nothing to count reads "Worked 12s".</summary>
    public static string Worked(IReadOnlyList<CodeActivity> items)
    {
        if (items.Count == 0) return "";
        static string? PathOf(CodeActivity a)
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(a.Arguments);
                return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && json.RootElement.TryGetProperty("path", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String
                    ? p.GetString()!.Replace('\\', '/').ToLowerInvariant() : null;
            }
            catch (System.Text.Json.JsonException) { return null; }
        }
        var done = items.Where(a => a.State == "Completed").ToArray();
        HashSet<string> Paths(params string[] tools) => done.Where(a => tools.Contains(a.Tool)).Select((a, i) => PathOf(a) ?? "\0" + a.Id).ToHashSet();
        var created = Paths("create_file"); created.UnionWith(done.Where(a => a.Tool == "write_file" && a.Result.StartsWith("Created ", StringComparison.Ordinal)).Select(a => PathOf(a) ?? "\0" + a.Id));
        var changed = Paths("edit_file", "apply_edits", "replace_file", "write_file"); changed.ExceptWith(created);
        var read = Paths("read_file", "open_file");
        int commands = done.Count(a => a.Tool is "run_command" or "run_shell");
        bool browser = done.Any(a => a.Tool is "check_page" or "browse_page" && CodeScenes.Argument(a, "task") == null);
        static string N(int n, string one, string many) => n + " " + (n == 1 ? one : many);
        var span = items[^1].At - items[0].At;
        string time = span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds}s" : $"{Math.Max(1, (int)Math.Round(span.TotalSeconds))}s";
        var parts = new List<string> { "Worked " + time };
        if (created.Count > 0) parts.Add("created " + N(created.Count, "file", "files"));
        if (changed.Count > 0) parts.Add("changed " + N(changed.Count, "file", "files"));
        if (created.Count + changed.Count == 0 && read.Count > 0) parts.Add("read " + N(read.Count, "file", "files"));
        if (commands > 0) parts.Add("ran " + N(commands, "command", "commands"));
        if (browser) parts.Add("checked in a browser");
        return string.Join(" · ", parts);
    }

    /// <summary>The result as one line for the CLI: the headline and the size of the change.</summary>
    public static string Text(Result result) =>
        result.Headline + (result.Files > 0 ? $"  ({(result.Files == 1 ? "1 file" : result.Files + " files")} +{result.Added} −{result.Removed})" : "");
}
