using System.Globalization;

namespace Mason.Code;

/// <summary>What kind of step a row under "Worked …" is (docs/design/steps-and-rewind.md §2), which picks its glyph and what opens under it.</summary>
public enum CodeStepKind { Read, Created, Edited, Command, Browser, Helper, Other, Computer }

/// <summary>One row under the "Worked …" line: label, the detail on the right, and the lines it added.</summary>
public sealed record CodeStep(CodeScene Scene, CodeStepKind Kind, string Label, string? Command, string Detail, int Added, int Removed, bool Failed, bool Running, string[] Paths);

public static class CodeSteps
{
    static string Count(int n, string one, string many) => n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);
    static bool Page(string path) => path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

    /// <summary>The lines added and removed in a file, from the session's change to it.</summary>
    public static (int Added, int Removed) Lines(CodeSession session, string path)
    {
        var change = session.Changes.LastOrDefault(c => !c.Restored && CodeScenes.Normalize(c.Path).Equals(path, StringComparison.OrdinalIgnoreCase));
        if (change == null) return (0, 0);
        int added = 0, removed = 0;
        foreach (var row in CodeProtocol.Diff(change.Before, change.After)) { if (row.Kind == '+') added++; else if (row.Kind == '-') removed++; }
        return (added, removed);
    }

    /// <summary>The rows for the calls <paramref name="start"/> up to <paramref name="end"/>: one per scene, consecutive
    /// reads as one row, in the order they happened.</summary>
    public static IReadOnlyList<CodeStep> For(CodeSession session, int start, int end)
    {
        var all = session.Activities;
        end = Math.Min(end, all.Count); start = Math.Clamp(start, 0, end);
        var slice = all.Skip(start).Take(end - start).ToList();
        var rows = new List<CodeStep>();
        foreach (var local in CodeScenes.Group(slice))
        {
            var scene = local with { First = local.First + start };
            var calls = Enumerable.Range(scene.First, scene.Count).Select(i => all[i]).ToArray();
            bool failed = calls.Any(CodeScenes.Failed), running = calls.Any(a => a.State is "Running" or "Pending");
            var paths = calls.Select(CodeScenes.PathOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            switch (scene.Kind)
            {
                case CodeSceneKind.Read:
                {
                    var names = calls.Where(a => a.Tool is not ("search_text" or "search_files" or "search_next" or "semantic_search" or "list_files")).Select(CodeScenes.PathOf).OfType<string>()
                        .Distinct(StringComparer.OrdinalIgnoreCase).Select(Path.GetFileName).OfType<string>().ToArray();
                    string detail = names.Length == 0 ? string.Join(", ", calls.Select(a => CodeScenes.Argument(a, "query") ?? CodeScenes.Argument(a, "pattern")).OfType<string>().Take(2).Select(q => "“" + Clip(q, 24) + "”"))
                        : string.Join(", ", names.Take(4)) + (names.Length > 4 ? ", …" : "");
                    rows.Add(new(scene, CodeStepKind.Read, CodeScenes.Label(scene, all), null, detail, 0, 0, failed, running, paths));
                    break;
                }
                case CodeSceneKind.Edit:
                {
                    var files = paths.Where(p => calls.Any(a => a.Tool != "create_directory" && string.Equals(CodeScenes.PathOf(a), p, StringComparison.OrdinalIgnoreCase))).ToArray();
                    bool created = files.Length > 0 && files.All(p => calls.Where(a => string.Equals(CodeScenes.PathOf(a), p, StringComparison.OrdinalIgnoreCase)).All(a => a.Tool is "create_file" or "replace_file" or "write_file")
                        && (session.Changes.LastOrDefault(c => CodeScenes.Normalize(c.Path).Equals(p, StringComparison.OrdinalIgnoreCase))?.Before == null));
                    int added = 0, removed = 0;
                    foreach (var p in files)
                    {
                        var (a, r) = Lines(session, p);
                        if (a + r == 0 && calls.LastOrDefault(c => string.Equals(CodeScenes.PathOf(c), p, StringComparison.OrdinalIgnoreCase) && c.Tool is "create_file" or "write_file") is { } create && CodeScenes.Argument(create, "content") is { } content)
                            a = content.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Length;
                        added += a; removed += r;
                    }
                    string verb = created ? "Created " : "Edited ";
                    string label = files.Length == 1 ? verb + Path.GetFileName(files[0]) : files.Length == 0 ? CodeScenes.Label(scene, all)
                        : verb + Count(files.Length, files.All(Page) ? "page" : "file", files.All(Page) ? "pages" : "files");
                    string detail = files.Length > 1 ? string.Join(", ", files.Take(5).Select(p => files.All(Page) ? Path.GetFileNameWithoutExtension(p) : Path.GetFileName(p))) + (files.Length > 5 ? ", …" : "") : "";
                    rows.Add(new(scene, created ? CodeStepKind.Created : CodeStepKind.Edited, label, null, detail, added, removed, failed, running, files));
                    break;
                }
                case CodeSceneKind.Command:
                {
                    var last = calls[^1];
                    var summary = CodeScenes.Command(last);
                    string? command = calls.Length == 1 && last.Tool is "run_command" or "run_shell" ? CommandText(last) : null;
                    string label = command != null ? "Ran" : CodeScenes.Label(scene, all);
                    bool bad = failed || summary.ExitCode is not (null or 0) || summary.Failed > 0;
                    string detail;
                    if (running) detail = "Running…";
                    else if (bad) detail = summary.Failed is > 0 ? Count(summary.Failed.Value, "test failed", "tests failed") : summary.ExitCode is { } exit && exit != 0 ? "Exit " + exit : last.State == "Denied" ? "Declined" : "Didn't work";
                    else
                    {
                        detail = summary.Passed is { } passed ? passed + " passed" : "Finished";
                        int next = scene.Last + 1;
                        if (next < end) { var span = all[next].At - last.At; if (span.TotalSeconds is >= 0.1 and < 3600) detail += " · " + Seconds(span.TotalSeconds); }
                    }
                    rows.Add(new(scene, CodeStepKind.Command, label, command, detail, 0, 0, bad, running, []));
                    break;
                }
                case CodeSceneKind.Page:
                {
                    var urls = calls.Select(a => CodeScenes.Argument(a, "page") ?? CodeScenes.Argument(a, "url") ?? CodeScenes.PathOf(a)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    int errors = calls.Count(CodeScenes.Failed);
                    var parts = new List<string>();
                    if (urls.Length > 0) parts.Add(Count(urls.Length, "page", "pages"));
                    if (!running) parts.Add(errors == 0 ? "no errors" : Count(errors, "error", "errors"));
                    rows.Add(new(scene, CodeStepKind.Browser, "Checked in a browser", null, string.Join(" · ", parts), 0, 0, errors > 0, running, urls));
                    break;
                }
                case CodeSceneKind.Computer:
                {
                    // computer-use.md §11.4: "Used Paint · 4 steps"; each action opens as a line under it.
                    var (_, _, bad) = CodeComputer.Summary(calls);
                    rows.Add(new(scene, CodeStepKind.Computer, CodeScenes.Label(scene, all), null, running ? "Working…" : bad > 0 ? Count(bad, "step didn't work", "steps didn't work") : "", 0, 0, bad > 0, running, []));
                    break;
                }
                case CodeSceneKind.Helper:
                    rows.Add(new(scene, CodeStepKind.Helper, CodeScenes.Label(scene, all), null, running ? "Working…" : failed ? "Stopped" : "Done", 0, 0, failed, running, paths));
                    break;
                default:
                {
                    var label = CodeScenes.Label(scene, all);
                    if (label.Length > 0) label = char.ToUpperInvariant(label[0]) + label[1..];
                    rows.Add(new(scene, CodeStepKind.Other, label, null, failed ? "Didn't work" : "", 0, 0, failed, running, paths));
                    break;
                }
            }
            if (calls.Select(CodeApprovalRules.Denied).LastOrDefault(words => words != null) is { } rule) rows[^1] = rows[^1] with { Detail = rule };
        }
        return rows;
    }

    /// <summary>The command as typed, with the program named rather than its folder.</summary>
    public static string CommandText(CodeActivity call)
    {
        var command = CodeActivityText.Command(call);
        if (CodeScenes.Argument(call, "executable") is { Length: > 0 } program && command.StartsWith(program, StringComparison.OrdinalIgnoreCase))
            command = Path.GetFileNameWithoutExtension(program) + command[program.Length..];
        else if (command.StartsWith('"') && command.IndexOf('"', 1) is > 1 and var close)
            command = Path.GetFileNameWithoutExtension(command[1..close]) + command[(close + 1)..];
        return command.ReplaceLineEndings(" ");
    }

    public static string Seconds(double seconds) => seconds < 60 ? seconds.ToString(seconds < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + "s" : $"{(int)seconds / 60}m {(int)seconds % 60}s";

    /// <summary>A command's last lines for the terminal box under its row: the command first, then up to
    /// <paramref name="lines"/> lines of output, then how it ended.</summary>
    public static (string Command, string[] Output, string Ending, bool Failed) Terminal(CodeActivity call, int lines = 12)
    {
        var summary = CodeScenes.Command(call);
        var output = summary.Output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').Where(l => l.Length > 0 || true).ToArray();
        if (output.Length == 1 && output[0].Length == 0) output = [];
        var tail = lines > 0 && output.Length > lines ? output[^lines..] : output;
        bool failed = CodeScenes.Failed(call) || summary.ExitCode is not (null or 0);
        string ending = call.State is "Running" or "Pending" ? "Running…" : summary.ExitCode is { } exit ? (exit == 0 ? "Finished · exit 0" : "Exit " + exit) : call.State == "Denied" ? CodeApprovalRules.Denied(call) ?? "Declined" : failed ? "Didn't work" : "Finished";
        return (CommandText(call), tail, ending, failed);
    }

    static string Clip(string text, int n) => text.Length > n ? text[..(n - 1)] + "…" : text;
}
