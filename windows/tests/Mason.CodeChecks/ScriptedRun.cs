using System.Text.Json;
using Mason;
using Mason.Code;
using static UndoCommitChecks;

/// <summary>A run through the real engine whose model follows a script, with what the user does meanwhile in between.</summary>
static class ScriptedRun
{
    public static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    public static CodeAction Shell(string line) => Tool("run_command", new { executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments = new[] { "/d", "/c", line }, directory = "." });
    public static CodeAction Git(params string[] args) => Tool("run_command", new { executable = "git", arguments = args, directory = "." });
    public static CodeAction See(string path) => Tool("read_file", new { path });
    public static CodeAction Edit(string path, string old, string text) => Tool("edit_file", new { path, old_text = old, new_text = text });
    public static CodeAction Make(string path, string content) => Tool("write_file", new { path, content });
    public static CodeAction Patch(params string[] lines) => Tool("apply_patch", new { input = "*** Begin Patch\n" + string.Join("\n", lines) + "\n*** End Patch" });
    public static readonly CodeAction Finish = new("Done with that.", null, default);

    /// <summary>What the model does next, or what says so then, and in between what the user does meanwhile (an <see cref="Action"/>).</summary>
    public sealed class Script(params object[] steps) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            for (; step < steps.Length && steps[step] is Action user; step++) user();
            return Task.FromResult(step == steps.Length ? Finish : steps[step++] is Func<CodeAction> next ? next() : (CodeAction)steps[step - 1]);
        }
    }

    public static Task Do(Project p, string request, params object[] steps) => Do(p, request, null, steps);

    /// <summary>One request. <paramref name="asked"/> is what the user does while a question is open; the answer is yes.</summary>
    public static async Task Do(Project p, string request, Action<CodeApproval>? asked, object[] steps)
    {
        int first = p.Session.Activities.Count;
        await new CodeEngine(p.Store, new Script(steps), (question, _) => { asked?.Invoke(question); return Task.FromResult(true); }, () => { }).Run(p.Session, request, default);
        var bad = p.Session.Activities.Skip(first).FirstOrDefault(a => a.State != "Completed" || a.ExitCode is > 0);
        if (p.Session.State != "Completed" || bad != null) throw new Exception("The scripted run did not go as written: " + p.Session.State + " · " + p.Session.Detail + " · " + bad?.Tool + " " + bad?.Arguments + " " + bad?.Result);
    }

    /// <summary>The list of changed files: "a.txt, b.txt kept, c.txt undone".</summary>
    public static string Rows(CodeSession session) => string.Join(", ", CodeChangeDecisions.Listed(session).Select(c => c.Path + (c.Restored ? " undone" : c.Decision == null ? "" : " " + c.Decision)));
    public static string UndoFile(Project p, string path, int? part = null)
    {
        try { return part is { } n ? CodeChangeDecisions.UndoPart(p.Store, p.Session, path, n) : CodeChangeDecisions.Undo(p.Store, p.Session, path); }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException) { return e.Message; }
    }
    public static string Line(string text) => text.Replace("\r\n", "¶").Replace("\n", "|");
}
