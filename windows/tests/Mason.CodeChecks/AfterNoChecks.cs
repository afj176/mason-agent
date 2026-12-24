using System.Text.Json;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>docs/design/review-fixes.md §8: a "no" holds for that host, for exactly that command and for exactly that edit,
/// until the user writes a message or answers a question. Helpers share it with the run that started them.</summary>
static class AfterNoChecks
{
    const string Repeated = "This exact operation was already declined during this run. Ask the user for a new instruction instead of repeating it.";
    const string Declined = "The user declined this operation. Do not repeat it without new user instructions.";

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "after-no"); Directory.CreateDirectory(root);
        var profile = Path.Combine(root, "profile");
        using var store = new CodeStore(profile);
        int runs = 0;
        CodeSession Fresh(CodePermission level = CodePermission.ReviewEdits)
        {
            var folder = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(Path.Combine(folder, "web")); File.WriteAllText(Path.Combine(folder, "a.txt"), "one\ntwo\n");
            var session = store.New(folder); session.Permission = level; session.Mode = "build"; session.Shell = CodeShellKind.CommandPrompt; session.ShellExecutable = CodeShells.Find(CodeShellKind.CommandPrompt); return session;
        }
        // Every question the user was asked, and the engine they were asked by.
        List<CodeApproval> asked = [];
        CodeEngine Engine(ScriptedModelServer server, Func<CodeApproval, bool> answer, Action? changed = null) =>
            new(store, server.Coder(), (request, _) => { asked.Add(request); return Task.FromResult(answer(request)); }, changed ?? (() => { }));
        static ScriptedModelServer Model(params (string, string)[][] replies) => new((_, turn) => turn < replies.Length ? Calls("tool_calls", replies[turn]) : Words("Done."));
        async Task<CodeSession> Work(CodeSession session, Func<CodeApproval, bool> answer, params (string, string)[] calls)
        {
            asked = []; await Engine(Model([.. calls.Select(c => new[] { c })]), answer).Run(session, "Do it.", default); return session;
        }
        static string[] Results(CodeSession session, string tool) => session.Activities.Where(a => a.Tool == tool).Select(a => a.State + ": " + a.Result).ToArray();
        static (string, string) Edit(string from, string to, string path = "a.txt") => Call("edit_file", new { path, old_text = from, new_text = to });

        // ── exactly that edit ────────────────────────────────────────────────────────────────
        var edits = await Work(Fresh(), r => r.Detail.Contains("ZWEI"), Edit("one", "ONE"), Edit("one", "ONE"), Edit("two", "ZWEI"));
        check(asked.Count == 2 && Results(edits, "edit_file") is ["Denied: " + Declined, "Denied: " + Repeated, _] && File.ReadAllText(Path.Combine(edits.Workspace, "a.txt")) == "one\nZWEI\n" && edits.State == "Completed",
            "after a no, a different edit of the same file is a new question; the same edit is not asked about again");
        var written = await Work(Fresh(), r => r.Detail.Contains("second"), Call("write_file", new { path = "new.txt", content = "first" }), Call("write_file", new { path = "./new.txt", content = "first" }), Call("write_file", new { path = "new.txt", content = "second" }), Call("write_file", new { path = "other.txt", content = "first" }));
        check(asked.Count == 3 && Results(written, "write_file")[1] == "Denied: " + Declined && written.Activities[1].Authorization == "Previously declined" && File.ReadAllText(Path.Combine(written.Workspace, "new.txt")) == "second" && !File.Exists(Path.Combine(written.Workspace, "other.txt")),
            "a new file with other text, or with the same text elsewhere, is a new question; the same file written another way is not");
        static string Patch(string to) => "*** Begin Patch\n*** Update File: a.txt\n-one\n+" + to + "\n*** End Patch";
        var patched = await Work(Fresh(), r => r.Detail.Contains("uno"), Call("apply_patch", new { input = Patch("ONE") }), Call("apply_patch", new { patch = Patch("ONE") + "\n" }), Call("apply_patch", new { input = Patch("uno") }));
        check(asked.Count == 2 && Results(patched, "apply_patch")[1] == "Denied: " + Declined && File.ReadAllText(Path.Combine(patched.Workspace, "a.txt")) == "uno\ntwo\n", "a patch is remembered by its text");
        var thrice = await Work(Fresh(), _ => false, Edit("one", "1"), Edit("one", "2"), Edit("one", "3"), Edit("one", "4"));
        check(asked.Count == 4 && thrice.State == "Completed", "saying no to several different edits of one file is not the model being stuck: " + thrice.State);
        var stubborn = await Work(Fresh(), _ => false, Edit("one", "1"), Edit("one", "1"), Edit("one", "1"), Edit("one", "1"));
        check(asked.Count == 1 && stubborn.State == "Blocked", "a model that only repeats what was declined still ends as stuck, after one question");

        // ── exactly that command ─────────────────────────────────────────────────────────────
        var commands = await Work(Fresh(CodePermission.WorkspaceEdits), r => r.Description == "echo b", Call("run_command", new { command = "echo a" }), Call("run_command", new { command = "echo a", timeout_seconds = 20 }), Call("run_command", new { command = "echo a", directory = "web" }), Call("run_command", new { command = "echo b" }));
        check(asked.Count == 3 && Results(commands, "run_command")[1] == "Denied: " + Declined && commands.Activities.Last(a => a.Tool == "run_command").State == "Completed",
            "a declined command is not asked about again with another time limit; in another folder, or another command, it is");

        // ── that host ────────────────────────────────────────────────────────────────────────
        static (string, string) Page(string path) => Call("web_fetch", new { url = "https://docs.example.org/" + path });
        var hosts = await Work(Fresh(CodePermission.WorkspaceEdits), _ => false, Call("enable_tools", new { group = "web" }), Page("one"), Page("two"), Call("web_fetch", new { url = "https://other.example.org/" }));
        check(asked.Select(a => a.Subject).SequenceEqual(["docs.example.org", "other.example.org"]) && hosts.Activities.Count(a => a.Tool == "web_fetch" && a.State == "Denied") == 3, "a declined host is asked about once, whatever the page");

        // ── a call of an MCP server ──────────────────────────────────────────────────────────
        CodeMcpRegistry.Save(profile, [new("notes", "http://127.0.0.1:9/mcp", ["find"])]); CodeMcpNative.Forget();
        static (string, string) Find(string words) => Call("mcp_call", new { server = "notes", tool = "find", arguments_json = JsonSerializer.Serialize(new { words }) });
        await Work(Fresh(CodePermission.Auto), _ => false, Call("enable_tools", new { group = "mcp" }), Find("a"), Find("b"), Find("a"));
        check(asked.Count == 2 && asked.All(a => a.Subject == "notes/find"), "a declined call of an MCP server is remembered with its arguments");
        CodeMcpRegistry.Save(profile, []); CodeMcpNative.Forget();

        // ── what clears it ───────────────────────────────────────────────────────────────────
        var steered = Fresh(); CodeEngine? engine = null; asked = [];
        var server = new ScriptedModelServer((_, turn) =>
        {
            if (turn == 2) engine!.SendWhileRunning(steered, "Do make that edit after all.", steer: true);
            return turn < 4 ? Calls("tool_calls", Edit("one", "ONE")) : Words("Done.");
        });
        engine = Engine(server, _ => asked.Count > 1); await engine.Run(steered, "Do it.", default);
        check(asked.Count == 2 && Results(steered, "edit_file") is ["Denied: " + Declined, "Denied: " + Repeated, "Denied: " + Repeated, _] && File.ReadAllText(Path.Combine(steered.Workspace, "a.txt")).StartsWith("ONE") && Said(server.Chats[3], "user").Contains("Do make that edit after all."),
            "a message while the model works clears what was declined, from the step that reads it");
        var hostAgain = Fresh(CodePermission.WorkspaceEdits); asked = [];
        engine = Engine(new((_, turn) =>
        {
            if (turn == 2) engine!.SendWhileRunning(hostAgain, "You may read it.", steer: true);
            return turn == 0 ? Calls("tool_calls", Call("enable_tools", new { group = "web" })) : turn < 4 ? Calls("tool_calls", Page("p" + turn)) : Words("Done.");
        }), _ => false); await engine.Run(hostAgain, "Do it.", default);
        check(asked.Count == 2, "a message clears a declined host too: " + asked.Count);
        var question = Fresh(); asked = [];
        engine = Engine(new((_, turn) => turn switch { 0 or 2 => Calls("tool_calls", Edit("one", "ONE")), 1 => Calls("tool_calls", Call("ask_user", new { question = "Shall I make the edit?", options = new[] { "Yes", "No" } })), _ => Words("Done.") }), _ => asked.Count > 1);
        await engine.Run(question, "Do it.", default); bool waiting = question.State == "Waiting for input" && asked.Count == 1;
        await engine.Run(question, "Yes", default);
        check(waiting && asked.Count == 2 && File.ReadAllText(Path.Combine(question.Workspace, "a.txt")).StartsWith("ONE"), "an answer to a question clears it");
        var again = Fresh(); asked = []; engine = Engine(new((_, turn) => turn % 2 == 0 ? Calls("tool_calls", Edit("one", "ONE")) : Words("Done.")), _ => false);
        await engine.Run(again, "Do it.", default); await engine.Run(again, "Try once more.", default);
        check(asked.Count == 2, "a new request clears it");

        // ── helpers ──────────────────────────────────────────────────────────────────────────
        static (string, string) Helper() => Call("delegate_task", new { task = "Change one to ONE in a.txt.", files = new[] { "a.txt" } });
        var parent = Fresh(); asked = [];
        await Engine(new((chat, turn) => turn switch
        {
            0 => Calls("tool_calls", Edit("one", "ONE")), 1 => Calls("tool_calls", Call("enable_tools", new { group = "code" })), 2 => Calls("tool_calls", Helper()),
            3 => Calls("tool_calls", Edit("one", "ONE")), 4 => Calls("tool_calls", Edit("two", "TWO")), 5 => Words("I could not."), // the helper
            6 => Calls("tool_calls", Edit("two", "TWO")), _ => Words("Done.")
        }), _ => false).Run(parent, "Do it.", default);
        var helped = parent.Helpers.Single();
        check(asked.Count == 2 && asked[1].Description == "Helper · Edit a.txt" && Results(parent, "edit_file")[^1] == "Denied: " + Repeated && parent.State == "Completed",
            "a helper knows what was declined before it started, and the run knows what was declined while it worked: " + string.Join(" | ", asked.Select(a => a.Description)) + " · " + helped.Headline);

        // ── quiet repeats ────────────────────────────────────────────────────────────────────
        var quiet = Fresh(CodePermission.WorkspaceEdits); int reviews = 0; string before = ""; asked = [];
        await Engine(Model([Call("run_command", new { command = "echo a" })], [Call("run_command", new { command = "echo a", timeout_seconds = 9 })]), _ => false,
            () => { if (quiet.State == "Awaiting review" && before != quiet.State) reviews++; before = quiet.State; }).Run(quiet, "Do it.", default);
        check(asked.Count == 1 && reviews == 1, "a repeat never shows as waiting for the user: " + reviews);
    }
}
