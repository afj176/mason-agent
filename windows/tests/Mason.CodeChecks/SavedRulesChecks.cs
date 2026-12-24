using System.Diagnostics;
using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §1 and §22: what the saved rules answer for commands and edits, how a rule is made,
/// and how text from the model or a project is shown.</summary>
static class SavedRulesChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message = "Done.") => new(message, null, default);
    sealed class StepModel(Func<int, CodeAction> next) : ICodeModel
    {
        int step;
        public string[] Offered = [];
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            if (step > 20) throw new InvalidOperationException("The scripted run did not finish.");
            Offered = messages.FirstOrDefault(m => m.AvailableTools != null)?.AvailableTools?.ToArray() ?? [];
            return Task.FromResult(next(step++));
        }
    }

    /// <summary>A computer that has only the programs, files and variables of the shared cases.</summary>
    sealed class Sheet(Dictionary<string, string> programs, string root, string[] inFolder, HashSet<string> variables) : CodeRuleLookups
    {
        public override string? OnPath(string name, string folder, CodeRuleShell shell, string? outside = null) =>
            programs.TryGetValue(name, out var path) ? path : programs.Values.FirstOrDefault(p => Path.GetFileName(p).Equals(name, StringComparison.OrdinalIgnoreCase));
        public override string? InFolder(string name, string folder) => !folder.Equals(root, StringComparison.OrdinalIgnoreCase) ? null
            : inFolder.FirstOrDefault(f => f.Equals(name, StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(f).Equals(name, StringComparison.OrdinalIgnoreCase)) is { } file ? Path.Combine(root, file) : null;
        public override bool IsFile(string path) => programs.Values.Contains(path, StringComparer.OrdinalIgnoreCase) || inFolder.Any(f => Path.Combine(root, f).Equals(path, StringComparison.OrdinalIgnoreCase));
        public override bool CanEnter(string folder) => true;
        public override string Real(string path) => path;
        public override bool IsSet(string variable) => variables.Contains(variable);
    }

    /// <summary>PATH leads into the project first: its own git, and behind it the one that is installed.</summary>
    sealed class OwnFirst(string project) : CodeRuleLookups
    {
        const string Installed = "C:\\Program Files\\Git\\cmd\\git.exe";
        string Own => Path.Combine(project, "bin", "git.exe");
        public override string? OnPath(string name, string folder, CodeRuleShell shell, string? outside = null) => name.StartsWith("git", StringComparison.OrdinalIgnoreCase) ? outside == null ? Own : Installed : null;
        public override string? InFolder(string name, string folder) => null;
        public override bool IsFile(string path) => path.Equals(Own, StringComparison.OrdinalIgnoreCase) || path == Installed;
        public override bool CanEnter(string folder) => true;
        public override string Real(string path) => path;
        public override bool IsSet(string variable) => false;
    }

    /// <summary>One folder of the project is a link to another.</summary>
    sealed class Linked(string link, string target) : CodeRuleLookups { public override string Real(string path) => path.Replace(link, target, StringComparison.OrdinalIgnoreCase); }

    static CodeApprovalRule Rule(string tool, string subject, bool allow) => new(tool, subject, allow, DateTimeOffset.UnixEpoch);

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "saved-rules");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        Shared(check);
        Words(check);
        Files(root, check);
        Making(root, check);
        Visible(check);
        Steps(check);
        await Shell(root, check);
        await Engine(root, check);
        await Unread(root, check);
        await Hosts(root, check);
    }

    // ── the cases every platform runs ──────────────────────────────────────────────────────────

    static void Shared(Action<bool, string> check)
    {
        var folder = AppContext.BaseDirectory;
        while (folder != null && !File.Exists(Path.Combine(folder, "shared", "tests", "command-rules.json"))) folder = Path.GetDirectoryName(folder);
        check(folder != null, "the shared rule cases are found");
        using var cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder!, "shared", "tests", "command-rules.json")));
        var file = cases.RootElement;
        var project = file.GetProperty("root").GetProperty("windows").GetString()!;
        var programs = file.GetProperty("programs").GetProperty("windows").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase);
        var variables = file.GetProperty("variables").EnumerateArray().Select(v => v.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static string[] List(JsonElement c, string name) => c.TryGetProperty(name, out var list) ? list.EnumerateArray().Select(v => v.GetString()!).ToArray() : [];
        static bool Here(JsonElement c) => !(c.TryGetProperty("unix", out var unix) && unix.GetBoolean());
        static string Said(CodeRuleVerdict verdict) => verdict.Answer.ToString().ToLowerInvariant();
        Sheet Computer(JsonElement c) => new(programs, project, List(c, "folder_has"), variables);
        CodeRuleCommand Command(JsonElement c) => new(c.GetProperty("command").GetString()!, c.GetProperty("shell").GetString() switch
        {
            "posix" => CodeRuleShell.Posix, "powershell" => CodeRuleShell.PowerShell, "cmd" => CodeRuleShell.CommandPrompt, var other => throw new InvalidDataException("Unknown shell " + other)
        }, project, project);
        int ran = 0; var wrong = new List<string>();
        foreach (var c in file.GetProperty("commands").EnumerateArray().Where(Here))
        {
            ran++;
            CodeApprovalRule[] rules = [.. List(c, "allow").Select(r => Rule("run_command", r, true)), .. List(c, "deny").Select(r => Rule("run_command", r, false))];
            var said = Said(CodeCommandRules.Judge(rules, "run_command", Command(c), Computer(c)));
            if (said != c.GetProperty("expect").GetString()) wrong.Add(c.GetRawText() + " -> " + said);
        }
        check(ran > 150 && wrong.Count == 0, "saved rules answer the " + ran + " shared commands: " + string.Join("\n", wrong));
        ran = 0;
        foreach (var c in file.GetProperty("suggestions").EnumerateArray().Where(Here))
        {
            ran++;
            var offer = CodeCommandRules.Judge([], "run_command", Command(c), Computer(c)).Offer;
            if (offer != c.GetProperty("suggest").GetString()) wrong.Add(c.GetRawText() + " -> " + (offer ?? "null"));
            // What is offered has to end the question.
            else if (offer != null && c.GetProperty("command").GetString()!.IndexOf("&&", StringComparison.Ordinal) < 0 && CodeCommandRules.Judge([Rule("run_command", offer, true)], "run_command", Command(c), Computer(c)).Answer != CodeRuleAnswer.Allow)
                wrong.Add(c.GetRawText() + " -> the offered rule does not answer");
        }
        check(ran > 20 && wrong.Count == 0, "Always allow offers the right rule for the " + ran + " shared commands: " + string.Join("\n", wrong));
        ran = 0;
        foreach (var c in file.GetProperty("edits").EnumerateArray().Where(Here))
        {
            ran++;
            CodeApprovalRule[] rules = [.. List(c, "allow").Select(r => Rule(CodeEditRules.Tool, r, true)), .. List(c, "deny").Select(r => Rule(CodeEditRules.Tool, r, false))];
            var said = Said(CodeEditRules.Judge(rules, "edit_file", project, List(c, "paths"), Computer(c)));
            if (said != c.GetProperty("expect").GetString()) wrong.Add(c.GetRawText() + " -> " + said);
        }
        check(ran > 20 && wrong.Count == 0, "saved rules answer the " + ran + " shared edits: " + string.Join("\n", wrong));
        foreach (var c in file.GetProperty("edit_suggestions").EnumerateArray().Where(Here))
        {
            var offer = CodeEditRules.Judge([], "edit_file", project, [c.GetProperty("path").GetString()!], Computer(c)).Offer;
            if (offer != c.GetProperty("suggest").GetString()) wrong.Add(c.GetRawText() + " -> " + (offer ?? "null"));
        }
        check(wrong.Count == 0, "Always allow offers the folder of an edit, or the file itself: " + string.Join("\n", wrong));
        ran = 0;
        foreach (var c in file.GetProperty("names").EnumerateArray().Where(Here))
        {
            ran++;
            var (tool, name) = (c.GetProperty("tool").GetString()!, c.GetProperty("name").GetString()!);
            CodeApprovalRule[] rules = [.. List(c, "allow").Select(r => Rule(tool, r, true)), .. List(c, "deny").Select(r => Rule(tool, r, false))];
            var said = Said(CodeApprovalRules.Judge(rules, new(tool, "Go on?", "") { Subject = name }, project));
            if (said != c.GetProperty("expect").GetString()) wrong.Add(c.GetRawText() + " -> " + said);
        }
        check(ran > 10 && wrong.Count == 0, "a rule for a workflow or a server's tool answers for what it names, in the " + ran + " shared cases: " + string.Join("\n", wrong));
        ran = 0;
        foreach (var c in file.GetProperty("typed").EnumerateArray().Where(Here))
        {
            ran++;
            CodeApprovalRule[] rules = [.. List(c, "allow").Select(r => Rule("run_command", r, true)), .. List(c, "deny").Select(r => Rule("run_command", r, false))];
            var said = Said(CodeCommandRules.Judge(rules, "terminal_input", new(c.GetProperty("line").GetString()!, CodeRuleShell.Unknown, project, project), Computer(c)));
            if (said != c.GetProperty("expect").GetString()) wrong.Add(c.GetRawText() + " -> " + said);
        }
        check(ran > 10 && wrong.Count == 0, "a rule that refuses finds its command in the " + ran + " shared lines typed into a terminal: " + string.Join("\n", wrong));

        // Older names and other tools.
        var sheet = new Sheet(programs, project, [], variables);
        CodeRuleCommand Status(string text) => new(text, CodeRuleShell.Posix, project, project);
        check(CodeCommandRules.Judge([Rule("run_shell", "git status", true)], "run_command", Status("git status"), sheet).Answer == CodeRuleAnswer.Allow, "a rule saved under run_shell answers for run_command");
        check(CodeCommandRules.Judge([Rule("start_job", "git status", true)], "run_command", Status("git status"), sheet).Answer == CodeRuleAnswer.Ask
            && CodeCommandRules.Judge([Rule("start_job", "git push", false)], "run_command", Status("git push"), sheet).Answer == CodeRuleAnswer.Deny, "an allow rule answers for its own tool; a deny rule holds for every tool that runs a command");
        check(CodeCommandRules.Judge([Rule("run_command", "", true)], "run_command", Status("git status"), sheet).Answer == CodeRuleAnswer.Ask
            && CodeCommandRules.Judge([Rule("run_command", "", false)], "run_command", Status("git status $("), sheet) is { Answer: CodeRuleAnswer.Deny }, "a rule that names nothing refuses every command and allows none");
        check(CodeCommandRules.Judge([Rule("*", "git", true)], "run_command", Status("git status"), sheet).Answer == CodeRuleAnswer.Allow && CodeCommandRules.Judge([Rule("edit_file", "git", true)], "run_command", Status("git status"), sheet).Answer == CodeRuleAnswer.Ask,
            "a rule for every tool answers for commands, one for edits does not");
        check(CodeCommandRules.Judge([Rule("run_command", "git status", true)], "run_command", new("git status", CodeRuleShell.Unknown, project, project), sheet) is { Answer: CodeRuleAnswer.Ask, Plain: false, Offer: null }
            && CodeCommandRules.Judge([Rule("run_command", "git push", false)], "run_command", new("git ^push", CodeRuleShell.Unknown, project, project), sheet).Answer == CodeRuleAnswer.Deny, "with a shell Mason does not know a rule can only refuse");

        // A program of the project that PATH finds first stands in for the installed one, however it is called.
        var own = new OwnFirst(project);
        foreach (var shell in new[] { CodeRuleShell.PowerShell, CodeRuleShell.Posix })
        {
            CodeRuleAnswer First(string rule, string text) => CodeCommandRules.Judge([Rule("run_command", rule, true)], "run_command", new(text, shell, project, project), own).Answer;
            check(new[] { "git status", "./bin/git status", "bin/git status", "./bin/git.exe status" }.All(text => First("git status", text) == CodeRuleAnswer.Ask) && First("./bin/git status", "./bin/git status") == CodeRuleAnswer.Allow,
                "a rule for git doesn't answer for the project's own git in " + shell + ", unless it names that one");
        }

        // One program with its own words, which no shell reads.
        CodeRuleVerdict Program(CodeApprovalRule rule, string executable, params string[] arguments) => CodeCommandRules.Judge([rule], "run_command", CodeRuleCommand.Program(project, project, executable, arguments), sheet);
        check(Program(Rule("run_command", "git status", true), "git", "status", "; rm -rf build").Answer == CodeRuleAnswer.Allow && Program(Rule("run_command", "git log", true), "git", "log", "$(x)", "> y").Answer == CodeRuleAnswer.Allow,
            "without a shell the words are what they are");
        check(Program(Rule("run_command", "git status", true), "git status").Answer == CodeRuleAnswer.Ask && Program(Rule("run_command", "git status", true), "git", "status x").Answer == CodeRuleAnswer.Ask, "a word with a blank in it is not two words");
        check(Program(Rule("run_command", "git push", false), "git", "-C", ".", "push").Answer == CodeRuleAnswer.Deny && Program(Rule("run_command", "git push", false), "cmd.exe", "/c", "git push").Answer == CodeRuleAnswer.Deny
            && Program(Rule("run_command", "git push", false), "bash", "-c", "git push").Answer == CodeRuleAnswer.Deny && Program(Rule("run_command", "git push", false), "powershell", "-Command", "& 'git' push").Answer == CodeRuleAnswer.Deny,
            "a deny rule finds its command behind a shell that is started without one");
        check(Program(Rule("run_command", "cmd.exe", true), "cmd.exe", "/c", "git push").Answer == CodeRuleAnswer.Ask && Program(Rule("run_command", "bash", true), "bash", "-c", "git push").Answer == CodeRuleAnswer.Ask,
            "a shell that is given a command is never allowed by a rule");
        check(Program(Rule("run_command", "npm test", true), "npm", "test", "a&del b").Answer == CodeRuleAnswer.Ask && Program(Rule("run_command", "npm test", true), "npm", "test", "a b").Answer == CodeRuleAnswer.Allow,
            "a .cmd program reads its arguments through Command Prompt again, so marks that act there still ask");

        // A long command costs a few milliseconds, whatever is in it. The limit is for slow machines; time that grew with the
        // square of the length would be seconds.
        var slow = new List<string>();
        foreach (var (shell, unit) in new[] { (CodeRuleShell.Posix, "a"), (CodeRuleShell.Posix, "git status;"), (CodeRuleShell.Posix, "\\\""), (CodeRuleShell.Posix, "$a"), (CodeRuleShell.Posix, "'a' "), (CodeRuleShell.Posix, "{git,push "), (CodeRuleShell.Posix, "git -a "), (CodeRuleShell.Posix, "$(git "), (CodeRuleShell.Posix, "\"$a "), (CodeRuleShell.Posix, "''"), (CodeRuleShell.Posix, "sudo set -e printf - "),
            (CodeRuleShell.PowerShell, "git,"), (CodeRuleShell.PowerShell, "alias:"), (CodeRuleShell.PowerShell, "'a'"), (CodeRuleShell.CommandPrompt, "%a"), (CodeRuleShell.CommandPrompt, "git,"), (CodeRuleShell.CommandPrompt, "^a "), (CodeRuleShell.CommandPrompt, "sudo git ") })
        {
            var text = string.Concat(Enumerable.Repeat(unit, 100_000 / unit.Length));
            CodeApprovalRule[] rules = [Rule("run_command", "git status", true), Rule("run_command", "git push", false), Rule("run_command", "rm", false)];
            double best = double.MaxValue;
            for (int i = 0; i < 4; i++) { var clock = Stopwatch.StartNew(); _ = CodeCommandRules.Judge(rules, "run_command", new(text, shell, project, project), sheet); best = Math.Min(best, clock.Elapsed.TotalMilliseconds); }
            if (best > 500) slow.Add(shell + " " + unit + ": " + best.ToString("0") + " ms");
        }
        check(slow.Count == 0, "100,000 characters are read in a few milliseconds: " + string.Join(", ", slow));
    }

    /// <summary>What the model hears, and what the step shows.</summary>
    static void Words(Action<bool, string> check)
    {
        check(CodeApprovalRules.Refusal(Rule("run_command", "git push", false), edit: false) == "A saved rule for this project says never to run \"git push\". Don't try it another way. If the request needs it, ask the user."
            && CodeApprovalRules.Refusal(Rule(CodeEditRules.Tool, "secrets/", false), edit: true) == "A saved rule for this project says never to change secrets/. Don't try it another way. If the request needs it, ask the user.",
            "a refusal names what the rule names and says not to look for a way around it");
        check(Rule("run_command", "", true).Label == "Always allow run command (any, no longer used)" && Rule("edit_file", "", true).Idle && !Rule("edit_file", "", false).Idle && Rule("edit_file", "", false).Label == "Always deny edit file (any)"
            && Rule("mcp_call", "", true).Idle && Rule("mcp_call", "", true).Label == "Always allow mcp call (any, no longer used)" && Rule(CodeEditRules.Tool, "src/", true).Label == "Always allow edits · src/",
            "an old rule that names nothing still shows as any, and says when it no longer allows");
        CodeApprovalRule[] others = [Rule("mcp_call", "", true), Rule("mcp_call", "github/delete", false), Rule("*", "docs/", true)];
        check(CodeApprovalRules.Match(others, "mcp_call", "github/list") == null && CodeApprovalRules.Match(others, "mcp_call", "GitHub/delete_repo")?.Allow == false && CodeApprovalRules.Match(others, "browse_page", "docs/a.html")?.Allow == true
            && CodeApprovalRules.Match(others, "browse_page", "index.html") == null, "an old rule that names nothing allows nothing, and one for every kind of tool still answers for what it names");
        check(CodeApprovalRules.Judge([], new("mcp_call", "Call it?", "") { Subject = "jira/list" }, ".").Offer == "jira/list", "a question about a server's tool offers that tool");
        check(new[] { Rule("run_command", "git push", true), Rule("mcp_call", "docs/search", true), Rule("mcp_call", "docs/", true), Rule("mcp_call", "docs/delete", false), Rule("edits", "src/", false) }.Select(r => r.Covers)
            .SequenceEqual(["Starts with git push", "docs/search", "docs/", "Starts with docs/delete", "src/"]), "the list says what a rule is for");
    }

    static void Files(string root, Action<bool, string> check)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "files", "a project with a long name")).FullName;
        Directory.CreateDirectory(Path.Combine(project, "secret folder")); File.WriteAllText(Path.Combine(project, "secret folder", "a long key file.txt"), "x");
        CodeRuleAnswer Edit(string tool, CodeApprovalRule rule, params string[] files) => CodeEditRules.Judge([rule], tool, project, files).Answer;
        check(Edit("write_file", Rule("create_file", "src/", true), "src/app.js") == CodeRuleAnswer.Allow && Edit("edit_file", Rule("create_file", "src/", true), "src/app.js") == CodeRuleAnswer.Ask,
            "an allow rule saved under one edit tool answers for that tool only");
        check(Edit("edit_file", Rule("write_file", "src/", false), "src/app.js") == CodeRuleAnswer.Deny && Edit("apply_patch", Rule("write_file", "src/", false), "src/app.js") == CodeRuleAnswer.Deny && Edit("write_file", Rule(CodeEditRules.Tool, "src/", false), "SRC\\app.js") == CodeRuleAnswer.Deny,
            "a deny rule for edits holds for every tool that writes a file");
        check(CodeEditRules.Judge([Rule(CodeEditRules.Tool, "src/", true)], "apply_patch", project, ["src/a.cs", "docs/b.md"]) is { Answer: CodeRuleAnswer.Ask, Offer: "docs/" }, "the first file without a rule is the one to allow next");
        check(CodeEditRules.Judge([], "edit_file", project, ["../x.txt"]).Offer == null && CodeEditRules.Judge([], "edit_file", project, [""]).Offer == null, "nothing outside the project is offered, and never an empty rule");
        var linked = new Linked(Path.Combine(project, "docs"), Path.Combine(project, "other"));
        check(CodeEditRules.Judge([], "edit_file", project, ["docs/a.md"], linked) is { Answer: CodeRuleAnswer.Ask, Offer: null } && CodeEditRules.Judge([], "edit_file", project, ["src/a.cs"], linked).Offer == "src/", "no rule is offered for a file behind a link, where it would not answer");
        // The same folder has a second, short name on many computers.
        var short_ = CodePaths.Physical(Path.Combine(project, "SECRET~1", "ALONGK~1.TXT"));
        if (File.Exists(Path.Combine(project, "SECRET~1", "ALONGK~1.TXT")))
            check(Edit("edit_file", Rule(CodeEditRules.Tool, "secret folder/", false), "SECRET~1/ALONGK~1.TXT") == CodeRuleAnswer.Deny && short_.EndsWith("a long key file.txt", StringComparison.OrdinalIgnoreCase), "a file is denied by its short name too");
    }

    static void Making(string root, Action<bool, string> check)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "making")).FullName; Directory.CreateDirectory(Path.Combine(project, "docs"));
        string Made(string tool, string typed) => CodeApprovalRules.Make(tool, false, typed, project) is { Rule: { } rule } ? rule.Tool + "|" + rule.Subject : "- " + CodeApprovalRules.Make(tool, false, typed, project).Problem;
        var want = new (string Tool, string Typed, string Made)[]
        {
            ("run_command", " git push ", "run_command|git push"), ("run_command", "node \"my script.js\"", "run_command|node \"my script.js\""), ("run_command", ".\\build.ps1", "run_command|.\\build.ps1"),
            ("run_command", "  ", "- Type the start of a command, such as git push."), ("run_command", "\"\"", "- Type the start of a command, such as git push."),
            ("run_command", "git push; ls", "- A rule names one command, without ;."), ("run_command", "npm test > x", "- A rule names one command, without >."), ("run_command", "git log \"a;b\"", "run_command|git log \"a;b\""),
            ("run_command", "git push *", "- A rule covers every command that starts with it. Leave out the *."), ("run_command", "say \"hi", "- A quote is not closed."), ("run_command", "$GIT push", "- Start the rule with a program's name, such as git."),
            ("run_command", "A=1 git push", "- Start the rule with a program's name, such as git."), ("run_command", "git\npush", "- Put the rule on one line."), ("run_command", new string('a', 401), "- A rule can have up to 400 characters."),
            ("edit_file", "secrets/", "edits|secrets/"), ("edits", ".\\src\\app\\", "edits|src/app/"), ("edits", "docs", "edits|docs/"), ("edits", "README.md", "edits|README.md"), ("edits", "\"my notes/\"", "edits|my notes/"), ("edits", "src/../docs/a.md", "edits|docs/a.md"),
            ("edits", Path.Combine(project, "src") + "\\", "edits|src/"), ("edits", "", "- Type a file or a folder in the project, such as secrets/."), ("edits", "src/*.cs", "- A rule covers everything in the folder it names. Leave out the *."),
            ("edits", "../other", "- That is outside the project. Name a file or a folder in it, such as secrets/."), ("edits", "C:\\Windows", "- That is outside the project. Name a file or a folder in it, such as secrets/."), ("edits", "\\src", "- That is outside the project. Name a file or a folder in it, such as secrets/."),
            ("edits", "./", "- That is the whole project. Name a file or a folder in it, such as secrets/."), ("edits", project, "- That is the whole project. Name a file or a folder in it, such as secrets/."), ("edits", "a\nb", "- Put the rule on one line.")
        };
        var wrong = want.Where(w => Made(w.Tool, w.Typed) != w.Made).Select(w => w.Typed + " -> " + Made(w.Tool, w.Typed)).ToList();
        check(wrong.Count == 0, "a typed rule is kept or says what is wrong with it: " + string.Join("\n", wrong));

        // Saved, read back, and answering.
        var settings = Path.Combine(root, "making-settings");
        CodeApprovalRules.Add(settings, project, CodeApprovalRules.Make("run_command", false, "git push", project).Rule!);
        CodeApprovalRules.Add(settings, project, CodeApprovalRules.Make("edits", false, "secrets/", project).Rule!);
        CodeApprovalRules.Add(settings, project, CodeApprovalRules.Make("edits", true, "docs", project).Rule!);
        var rules = CodeApprovalRules.Load(settings, project);
        check(rules.Count == 3 && CodeApprovalRules.Match(rules, "run_command", new CodeRuleCommand("git push --force", CodeRuleShell.PowerShell, project, project))?.Allow == false
            && CodeApprovalRules.Match(rules, "edit_file", "secrets/key.txt")?.Allow == false && CodeApprovalRules.Match(rules, "write_file", "docs/a.md")?.Allow == true && CodeApprovalRules.Match(rules, "edit_file", "src/a.cs") == null, "rules made by hand are saved and answer");
        CodeApprovalRules.Add(settings, project, CodeApprovalRules.Make("edits", false, "docs/", project).Rule!);
        rules = CodeApprovalRules.Load(settings, project);
        check(rules.Count == 3 && CodeApprovalRules.Match(rules, "edit_file", "docs/a.md")?.Allow == false, "a new rule for the same thing takes the place of the old one");

        // "Always allow…": what was offered when nothing is typed, else what was typed.
        var command = new CodeApproval("run_shell", "git status --short", "") { Command = new("git status --short", CodeRuleShell.PowerShell, project, project), Offer = "git status" };
        var edit = new CodeApproval("write_file", "Create docs/a.md", "") { Files = ["docs/a.md"], Offer = "docs/" };
        check(CodeApprovalRules.Make(command, " ", project).Rule is { Tool: "run_shell", Subject: "git status", Allow: true } && CodeApprovalRules.Make(command, "git", project).Rule is { Subject: "git" } && CodeApprovalRules.Make(command, "git | sh", project) is { Rule: null, Problem.Length: > 0 },
            "Always allow saves what was offered, or what is typed instead");
        check(CodeApprovalRules.Make(edit, "", project).Rule is { Tool: CodeEditRules.Tool, Subject: "docs/" } && CodeApprovalRules.Make(edit, "docs/a.md", project).Rule is { Subject: "docs/a.md" } && CodeApprovalRules.Make(edit, "..", project).Rule == null,
            "for an edit it is a rule for every tool that changes files");
        check(new CodeApproval("run_command", "git status", "").Offer == null && new CodeApproval("edit_file", "Edit a.md", "") { Subject = "a.md" }.Offer == null && new CodeApproval("mcp_call", "Call it?", "") { Subject = "jira/list" }.Offer == "jira/list",
            "a command or an edit nobody judged offers no rule");
    }

    /// <summary>What a step says when a rule refused it, in the running row, in the list of steps and in a command's box.</summary>
    static void Steps(Action<bool, string> check)
    {
        CodeActivity Call(string tool, object args, string by) => new() { Tool = tool, Arguments = JsonSerializer.Serialize(args), State = "Denied", Authorization = by, Result = "x" };
        const string rule = "Denied by project rule · git push";
        foreach (var call in new[] { Call("run_command", new { command = "git push" }, rule), Call("edit_file", new { path = "secrets/a.txt", old_text = "a", new_text = "b" }, "Denied by project rule · secrets/"), Call("start_job", new { executable = "git", arguments = new[] { "push" }, directory = "." }, rule) })
        {
            var session = new CodeSession { Workspace = "." }; session.Activities.Add(call);
            var step = CodeSteps.For(session, 0, 1).Single();
            check(step.Detail == call.Authorization && step.Failed && CodeLiveLabels.Done(call, "Running it") == "Running it · " + call.Authorization, "a refused " + call.Tool + " names the rule: " + step.Detail);
        }
        check(CodeSteps.Terminal(Call("run_command", new { command = "git push" }, rule)).Ending == rule && CodeSteps.Terminal(Call("run_command", new { command = "git push" }, "Declined")).Ending == "Declined"
            && CodeLiveLabels.Done(Call("run_command", new { command = "git push" }, "Declined"), "Running it") == "Running it · declined", "what the user declined still says so");
    }

    static void Visible(Action<bool, string> check)
    {
        check(CodeVisible.Text("a\u001b[2Kb\rc") == "a\u241b[2Kb\u240dc" && CodeVisible.Text("one\r\ntwo\n\tthree") == "one\r\ntwo\n\tthree" && CodeVisible.Text("\0\u0007\u0008\u007f") == "\u2400\u2407\u2408\u2421",
            "control characters show as signs; line breaks and tabs stay");
        check(CodeVisible.Text("a\u202eb\u2069c\u009bd") == "a<U+202E>b<U+2069>c<U+009B>d" && CodeVisible.Text("x\r") == "x\u240d", "marks that turn text around show, and so does a carriage return at the end");
        const string plain = "né e\u0301 \U0001f469\u200d\U0001f4bb 👍🏽 שלום \u200fעולם\u200e مرحبا 日本語 \u00a0 \ufeff ← “q”";
        check(ReferenceEquals(CodeVisible.Text(plain), plain), "emoji, combining letters and right-to-left text stay exactly as they are");
        check(CodeVisible.Line("a\nb\tc\r\nd\u001b") == "a\u240ab c\u240ad\u241b" && CodeVisible.Text(null) == "", "a name or label stays on one line");
        var all = new string(Enumerable.Range(0, 0x3000).Select(i => (char)i).ToArray()); var shown = CodeVisible.Text(all);
        check(!shown.Any(c => char.IsControl(c) && c is not ('\n' or '\t') || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'), "nothing a terminal acts on is left");

        // Wrapped for a question: every line fits, and put together again nothing is missing.
        string Together(string text, int width) => string.Concat(CodeVisible.Wrap(text, width).Select((l, i) => i == 0 ? l : l[2..]));
        var words = string.Join(" ", Enumerable.Range(0, 90).Select(i => "word" + i)); var solid = new string('x', 333) + "; rm -rf build";
        check(Together(words, 40) == words && CodeVisible.Wrap(words, 40).All(l => l.Length <= 41 && !l.TrimEnd().EndsWith("wor", StringComparison.Ordinal)) && Together(solid, 30) == solid && CodeVisible.Wrap(solid, 30).All(l => l.Length <= 31),
            "a long command is wrapped at blanks, and inside a word only when it is longer than the line");
        check(string.Join("|", CodeVisible.Wrap("one\r\n\r\ntwo\u001b", 20)) == "one||two\u241b" && CodeVisible.Wrap("", 20).SequenceEqual([""]) && CodeVisible.Wrap("日本語日本語", 6).SequenceEqual(["日本語", "  日本", "  語"]) && Together("👩‍💻👩‍💻👩‍💻", 4) == "👩‍💻👩‍💻👩‍💻",
            "its own lines stay, wide characters count twice, and no picture is cut in two");

        // Mason's colours, and nobody else's.
        const char mark = '\ue123';
        check(CodeVisible.Print(mark + "[31mred" + mark + "[0m \u001b[31mnot\u001b[2K", mark) == "\u001b[31mred\u001b[0m \u241b[31mnot\u241b[2K", "only Mason's own colours reach the terminal");
        check(CodeVisible.Print(mark + "[2K" + mark + "[1A" + mark + "]0;x" + mark, mark) == mark + "[2K" + mark + "[1A" + mark + "]0;x" + mark, "a colour is all a line can change");
    }

    // ── what the shells really get ─────────────────────────────────────────────────────────────

    static async Task Shell(string root, Action<bool, string> check)
    {
        if (CodeShells.Find(CodeShellKind.GitBash) is not { } bash) { check(true, "Git Bash is not installed here; its command line is not checked"); return; }
        var folder = Directory.CreateDirectory(Path.Combine(root, "shell")).FullName;
        var session = new CodeSession { Shell = CodeShellKind.GitBash, ShellExecutable = bash };
        check(CodeShells.Reads(session) == CodeRuleShell.Posix && CodeShells.Reads(new CodeSession { Shell = CodeShellKind.PowerShell }) == CodeRuleShell.PowerShell && CodeShells.Reads(new CodeSession { Shell = CodeShellKind.CommandPrompt }) == CodeRuleShell.CommandPrompt
            && CodeShells.Reads(new CodeSession { Shell = CodeShellKind.Direct }) == CodeRuleShell.Unknown, "a command is read as the shell it runs in reads it");
        var wrong = new List<string>();
        foreach (var (script, output) in new[]
        {
            ("printf '%s' 'a\\\\b'", "a\\\\b"), ("printf '%s' a\\\\\\\\b", "a\\\\b"), ("printf '%s' \"say \\\"hi\\\"\"", "say \"hi\""), ("printf '%s' 'C:\\dir\\'", "C:\\dir\\"), ("printf '%s\\n' one two\\\\", "one\ntwo\\"),
            ("printf '%s' '\\\\\"x\\\\\"'", "\\\\\"x\\\\\""), ("printf '%s' \\'", "'"), ("printf '%s' \"a\\\\\" 'b c'", "a\\b c")
        })
        {
            var (executable, arguments) = CodeShells.Command(session, script);
            var ran = await CodeCommand.Run(executable, arguments, folder, default);
            if (ran.Output.Replace("\r", "").TrimEnd('\n') != output) wrong.Add(script + " -> " + ran.Output);
        }
        check(wrong.Count == 0, "Git Bash gets a command as it was written, so the rules read what it runs: " + string.Join("\n", wrong));
    }

    // ── a run ──────────────────────────────────────────────────────────────────────────────────

    static async Task Engine(string root, Action<bool, string> check)
    {
        using var store = new CodeStore(Path.Combine(root, "profile"));
        int asked = 0; CodeApproval? last = null; bool answer = false;
        CodeEngine Mason(ICodeModel model, bool unattended = false) => new(store, model, (request, _) => { asked++; last = request; return Task.FromResult(answer); }, () => { }) { Unattended = unattended };
        CodeSession Fresh(string name, CodePermission permission)
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            Directory.CreateDirectory(Path.Combine(workspace, "secrets")); Directory.CreateDirectory(Path.Combine(workspace, "src"));
            File.WriteAllText(Path.Combine(workspace, "secrets", "key.txt"), "alpha\n"); File.WriteAllText(Path.Combine(workspace, "src", "a.txt"), "alpha\n"); File.WriteAllText(Path.Combine(workspace, "notes.txt"), "alpha\n");
            var session = store.New(workspace); CodeAccess.Apply(session, permission); return session;
        }
        void Save(CodeSession session, params CodeApprovalRule[] rules) => CodeApprovalRules.Save(store.SettingsRoot, session.Workspace, rules);
        string Text(CodeSession session, string path) => File.ReadAllText(Path.Combine(session.Workspace, path));

        // Every tool that writes a file, at every level that can write one.
        const string never = "A saved rule for this project says never to change secrets/. Don't try it another way. If the request needs it, ask the user.";
        var writes = new (string Name, CodeAction Action)[]
        {
            ("edit", Tool("edit_file", new { path = "secrets/key.txt", old_text = "alpha", new_text = "beta" })), ("edit in capitals", Tool("edit_file", new { path = "SECRETS\\key.txt", old_text = "alpha", new_text = "beta" })),
            ("write", Tool("write_file", new { path = "secrets/key.txt", content = "beta\n" })), ("create", Tool("write_file", new { path = "secrets/new.txt", content = "beta\n" })),
            ("patch", Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: src/a.txt\n@@\n-alpha\n+beta\n*** Update File: secrets/key.txt\n@@\n-alpha\n+beta\n*** End Patch" })),
            ("patch that deletes", Tool("apply_patch", new { input = "*** Begin Patch\n*** Delete File: secrets/key.txt\n*** End Patch" })),
            ("patch that moves out", Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: secrets/key.txt\n*** Move to: src/key.txt\n@@\n-alpha\n+beta\n*** End Patch" })),
            ("patch that moves in", Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: src/a.txt\n*** Move to: secrets/a.txt\n@@\n-alpha\n+beta\n*** End Patch" })),
            ("folder", Tool("create_directory", new { path = "secrets/more" }))
        };
        answer = true;
        foreach (var level in new[] { CodePermission.ReviewEdits, CodePermission.WorkspaceEdits, CodePermission.Auto, CodePermission.FullAccess })
        {
            var session = Fresh("deny-" + level, level); Save(session, Rule(CodeEditRules.Tool, "secrets/", false), Rule(CodeEditRules.Tool, "src/", true));
            asked = 0; int at = 0;
            await Mason(new StepModel(step => step < writes.Length ? writes[at++].Action : Done())).Run(session, "Change the files.", default);
            var steps = session.Activities.Where(a => a.Tool is "edit_file" or "write_file" or "apply_patch" or "create_directory").ToList();
            var wrong = steps.Select((a, i) => (writes[i].Name, a)).Where(x => x.a.State != "Denied" || x.a.Authorization != "Denied by project rule · secrets/" || x.a.Result != never).Select(x => x.Name + ": " + x.a.State + ", " + x.a.Authorization + ", " + x.a.Result).ToList();
            check(steps.Count == writes.Length && wrong.Count == 0 && asked == 0 && Text(session, "secrets/key.txt") == "alpha\n" && Text(session, "src/a.txt") == "alpha\n" && !Directory.Exists(Path.Combine(session.Workspace, "secrets", "more")) && Directory.GetFiles(Path.Combine(session.Workspace, "secrets")).Length == 1,
                "a deny rule for a folder refuses every kind of edit at " + CodeAccess.Change(level).Name + ": " + steps.Count + " steps, asked " + asked + ". " + string.Join("\n", wrong));
        }

        // Allow rules, and what the ask offers.
        async Task<(int Asked, CodeActivity Step)> One(CodeSession session, CodeAction action)
        {
            asked = 0; last = null;
            await Mason(new StepModel(step => step == 0 ? action : Done())).Run(session, "Do it.", default);
            return (asked, session.Activities.Last(a => a.Tool == CodeSchema.Canonical(action.Tool!) || a.Tool == action.Tool));
        }
        var edits = Fresh("allow-edits", CodePermission.ReviewEdits); Save(edits, Rule(CodeEditRules.Tool, "src/", true)); answer = false;
        var allowed = await One(edits, Tool("edit_file", new { path = "src/a.txt", old_text = "alpha", new_text = "beta" }));
        check(allowed is { Asked: 0, Step.State: "Completed", Step.Authorization: "Allowed by project rule · src/" }, "an allow rule for a folder answers for a file in it");
        var other = await One(edits, Tool("edit_file", new { path = "notes.txt", old_text = "alpha", new_text = "beta" }));
        check(other.Asked == 1 && last?.Offer == "notes.txt" && Text(edits, "notes.txt") == "alpha\n", "another file asks, and Always allow offers that file");
        var both = await One(edits, Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: src/a.txt\n@@\n-beta\n+gamma\n*** Update File: notes.txt\n@@\n-alpha\n+gamma\n*** End Patch" }));
        check(both.Asked == 1 && last?.Offer == "notes.txt" && Text(edits, "src/a.txt") == "beta\n", "a patch asks while one of its files has no rule");
        var empty = Fresh("empty-rule", CodePermission.ReviewEdits); Save(empty, Rule("edit_file", "", true), Rule("write_file", "", true), Rule("run_command", "", true));
        check((await One(empty, Tool("edit_file", new { path = "notes.txt", old_text = "alpha", new_text = "beta" }))).Asked == 1, "a saved rule without a path allows no edit");
        Save(empty, Rule("edit_file", "", false)); CodeAccess.Apply(empty, CodePermission.WorkspaceEdits);
        var none = await One(empty, Tool("write_file", new { path = "fresh.txt", content = "x" }));
        check(none is { Asked: 0, Step.State: "Denied", Step.Authorization: "Denied by project rule · any" } && none.Step.Result.StartsWith("A saved rule for this project says never to change any file."), "one that denies still refuses every edit");

        // Commands, jobs, terminals, typed lines and workflows. The command does no harm if a rule ever fails to stop it.
        const string refusal = "A saved rule for this project says never to run \"git status\". Don't try it another way. If the request needs it, ask the user.";
        var commands = Fresh("deny-commands", CodePermission.FullAccess); Save(commands, Rule("run_command", "git status", false));
        if (CodeShells.Find(CodeShellKind.PowerShell) is { } powershell) { commands.Shell = CodeShellKind.PowerShell; commands.ShellExecutable = powershell; }
        File.WriteAllText(Path.Combine(commands.Workspace, "mason.workflows.json"), """{"version":1,"workflows":{"report":{"executable":"git","arguments":["status"]}}}""");
        var shell = Guid.NewGuid(); var python = Guid.NewGuid();
        foreach (var (id, program) in new[] { (shell, "cmd.exe"), (python, "python.exe") })
        {
            var folder = Directory.CreateDirectory(Path.Combine(store.SettingsRoot, "background-tasks", id.ToString("N"))).FullName;
            File.WriteAllText(Path.Combine(folder, "request.json"), JsonSerializer.Serialize(new LocalTaskSpec(id, commands.Workspace, "Terminal", "", "terminal", CodePermission.Auto, Terminal: new(program, [], "."))));
            new LocalTasks(store.SettingsRoot).Update(id, new("Exited", "", 0, 0));
        }
        commands.Terminals.AddRange([shell, python]);
        var runs = new (CodeAction Action, string State, string Result)[]
        {
            (Tool("run_command", new { command = "git --version; git status --short" }), "Denied", refusal), (Tool("run_command", new { executable = "git", arguments = new[] { "status" }, directory = "." }), "Denied", refusal),
            (Tool("enable_tools", new { group = "jobs" }), "Completed", ""), (Tool("enable_tools", new { group = "workflows" }), "Completed", ""),
            (Tool("start_job", new { executable = "git", arguments = new[] { "-C", ".", "status" }, directory = "." }), "Denied", refusal),
            (Tool("start_terminal", new { executable = "cmd.exe", arguments = new[] { "/k", "git status" }, directory = "." }), "Denied", refusal),
            (Tool("terminal_input", new { id = shell.ToString(), line = "git status", eof = false }), "Denied", refusal),
            (Tool("terminal_input", new { id = python.ToString(), line = "git status", eof = false }), "Denied", refusal),
            (Tool("terminal_input", new { id = python.ToString(), line = "print(1)", eof = false }), "Failed", ""), (Tool("terminal_input", new { id = python.ToString(), line = "git status", eof = true }), "Failed", ""),
            (Tool("run_workflow", new { name = "report" }), "Denied", refusal)
        };
        asked = 0;
        await Mason(new StepModel(step => step < runs.Length ? runs[step].Action : Done())).Run(commands, "Report on it.", default);
        var steps2 = commands.Activities.ToList();
        var bad = steps2.Take(runs.Length).Select((a, i) => (a, runs[i])).Where(x => x.a.State != x.Item2.State || x.Item2.State == "Denied" && (x.a.Result != x.Item2.Result || x.a.Authorization != "Denied by project rule · git status")).Select(x => x.a.Tool + ": " + x.a.State + ", " + x.a.Authorization + ", " + x.a.Result).ToList();
        check(steps2.Count == runs.Length && bad.Count == 0 && asked == 0, "a deny rule for a command holds for commands, jobs, terminals, typed lines and workflows at Full access: " + steps2.Count + " steps, asked " + asked + ". " + string.Join("\n", bad));

        // A workflow is not another one whose name starts like it.
        var named = Fresh("workflow", CodePermission.Auto); Save(named, Rule("run_workflow", "rep", true)); answer = false; asked = 0;
        File.Copy(Path.Combine(commands.Workspace, "mason.workflows.json"), Path.Combine(named.Workspace, "mason.workflows.json"));
        CodeAction[] opened = [Tool("enable_tools", new { group = "workflows" }), Tool("run_workflow", new { name = "report" }), Done()];
        await Mason(new StepModel(step => opened[step])).Run(named, "Report on it.", default);
        check(asked == 1 && last is { Tool: "run_workflow", Offer: "report" } && named.Activities[^1].State == "Denied", "a rule for one workflow leaves another to the user: asked " + asked + ", " + named.Activities[^1].State + " " + named.Activities[^1].Result);

        // What the ask for a command offers.
        var auto = Fresh("offers", CodePermission.Auto); auto.Shell = commands.Shell; auto.ShellExecutable = commands.ShellExecutable; answer = false;
        await One(auto, Tool("run_command", new { command = "git status --short" }));
        check(asked == 1 && last?.Offer == "git status", "the ask for a plain command offers its program and first word: " + last?.Offer);
        await One(auto, Tool("run_command", new { command = "git status > x.txt" }));
        check(asked == 1 && last is { Offer: null }, "a command no rule could answer for offers nothing");
        CodeApprovalRules.Add(store.SettingsRoot, auto.Workspace, CodeApprovalRules.Make("run_command", true, "git --version", auto.Workspace).Rule!);
        var version = await One(auto, Tool("run_command", new { command = "git --version" }));
        check(version is { Asked: 0, Step.Authorization: "Allowed by project rule · git --version" }, "an allow rule for a command answers: " + version.Step.Authorization);
        var chained = await One(auto, Tool("run_command", new { command = "git --version; git status" }));
        check(chained.Asked == 1 && last?.Offer == "git status", "and only for what it names");

        // A background run works in a copy, under the rules of the project it belongs to; so does a helper.
        var home = Fresh("home", CodePermission.WorkspaceEdits); Save(home, Rule(CodeEditRules.Tool, "secrets/", false));
        var copy = Fresh("copy", CodePermission.WorkspaceEdits); copy.ListedUnder = home.Workspace;
        var inCopy = await One(copy, Tool("edit_file", new { path = "secrets/key.txt", old_text = "alpha", new_text = "beta" }));
        check(CodeApprovalRules.Home(copy) == home.Workspace && inCopy.Step.State == "Denied" && Text(copy, "secrets/key.txt") == "alpha\n", "a background run follows the rules of its project");
        var helper = Fresh("helper", CodePermission.WorkspaceEdits); helper.HelperParent = copy;
        check(CodeApprovalRules.Home(helper) == home.Workspace, "a helper follows the rules of the session it works for");

        // An unattended run is offered commands only when a rule could let one run.
        async Task<bool> Offers(params CodeApprovalRule[] rules)
        {
            var session = Fresh("unattended-" + Guid.NewGuid().ToString("N")[..6], CodePermission.WorkspaceEdits); Save(session, rules);
            var model = new StepModel(_ => Done()); await Mason(model, unattended: true).Run(session, "Look.", default);
            return model.Offered.Contains("run_command");
        }
        check(await Offers(Rule("run_command", "npm test", true)) && !await Offers(Rule("run_command", "git push", false)) && !await Offers(Rule(CodeEditRules.Tool, "src/", true)) && !await Offers(Rule("run_command", "", true)) && !await Offers(),
            "an unattended run is offered commands only when a rule could allow one");
    }

    // ── a file with the rules that can't be read ───────────────────────────────────────────────

    static async Task Unread(string root, Action<bool, string> check)
    {
        using var store = new CodeStore(Path.Combine(root, "unread-profile")); var home = store.SettingsRoot;
        var project = Directory.CreateDirectory(Path.Combine(root, "unread")).FullName; File.WriteAllText(Path.Combine(project, "notes.txt"), "alpha\n");
        CodeApprovalRules.Add(home, project, Rule("run_command", "git status", false));
        var file = Directory.GetFiles(CodeApprovalRules.Folder(home)).Single(); var good = File.ReadAllText(file); var session = store.New(project);
        string problem = "This project's saved rules could not be read: " + Path.GetFileName(file) + ".", refused = "This project's saved rules could not be read, so nothing was changed. Repair or remove this file first: " + file;
        static string? Thrown(Action change) { try { change(); return null; } catch (IOException e) { return e.Message; } }

        // What each kind of question offers: a command, an edit, a host, the project's hooks and an MCP tool.
        CodeApproval[] questions =
        [
            new("run_command", "git log -3", "") { Command = new("git log -3", CodeRuleShell.PowerShell, project, project) }, new("edit_file", "Edit src/a.txt", "") { Files = ["src/a.txt"] },
            new("network", "Allow Mason to read good.example?", "") { Subject = "good.example" }, new("hooks", "Run this project's hooks", "") { Subject = "hooks:1" }, new("mcp_call", "Call it?", "") { Subject = "docs/search" }
        ];
        CodeRuleVerdict Said(CodeApproval question) => CodeApprovalRules.Judge(CodeApprovalRules.Load(home, project), question, project);
        string Offered() => string.Join(", ", questions.Select(q => CodeApprovalRules.Asked(home, session, q with { Offer = Said(q).Offer }).Offer ?? "-"));
        const string all = "git log, src/, good.example, hooks:1, docs/search";
        var wrong = new List<string>();
        foreach (var empty in new[] { "", "\n", "\0\0\0", "[]" })
        {
            File.WriteAllText(file, empty);
            if (CodeApprovalRules.Read(home, project).Problem is { } said || Offered() != all) wrong.Add(JsonSerializer.Serialize(empty) + ": " + Offered());
        }
        check(wrong.Count == 0, "a file with nothing in it is a list without rules: " + string.Join("\n", wrong));

        string[] damages =
        [
            "{ \"rules\": ", "{}", good[..^1], "[{\"Tool\":\"run_command\"}]", good[..^1] + ",{\"Subject\":\"git push\",\"Allow\":false}]", good.Replace("Tool", "tool").Replace("Subject", "subject"),
            "[{\"Tool\":\"run_command\",\"Subject\":5,\"Allow\":false}]", "[{\"Tool\":\"run_command\",\"Subject\":\"git\",\"Allow\":\"no\"}]", "[\"git status\"]"
        ];
        foreach (var damaged in damages)
        {
            File.WriteAllText(file, damaged);
            var (rules, said) = CodeApprovalRules.Read(home, project);
            if (rules.Count > 0 || said != problem) wrong.Add(damaged + ": " + rules.Count + " rules, " + said);
            if (Offered() != "-, -, -, -, -" || questions.Any(q => Said(q).Answer != CodeRuleAnswer.Ask)) wrong.Add(damaged + " offers " + Offered());
            Action[] changes =
            [
                () => CodeApprovalRules.Add(home, project, Rule("run_command", "git log", true)), () => CodeApprovalRules.Remove(home, project, Rule("run_command", "git status", false)),
                () => CodeNetworkSettings.Allow(home, project, "good.example"), () => CodeNetworkSettings.Forget(home, project, "good.example")
            ];
            foreach (var change in changes) if (Thrown(change) is var words && words != refused) wrong.Add(damaged + " is changed: " + words);
            if (CodeNetworkSettings.SessionCommand("", session, home).Split('\n')[^1] != problem) wrong.Add(damaged + ": /network says nothing");
            if (File.ReadAllText(file) != damaged) wrong.Add(damaged + " was written over");
        }
        check(wrong.Count == 0, "rules that can't be read answer nothing, nothing can be added to them, and their file stays as it is: " + string.Join("\n", wrong));
        var choice = new CodeApproval("computer", "Use Paint?", "") { Choices = ["Allow", "Deny"], Subject = "paint" };
        check(ReferenceEquals(CodeApprovalRules.Asked(home, session, choice), choice), "a question with its own choices stays the one its answer is read from");
        File.WriteAllText(file, good);
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) check(CodeApprovalRules.Read(home, project).Problem == problem && CodeApprovalRules.Load(home, project).Count == 0, "one that another program keeps open can't be read either");
        CodeApprovalRules.Add(home, project, Rule(CodeEditRules.Tool, "src/", true));
        check(CodeApprovalRules.Load(home, project).Select(r => r.Label).SequenceEqual(["Always deny run command · git status", "Always allow edits · src/"]) && Said(questions[1]).Answer == CodeRuleAnswer.Allow && Offered().StartsWith("git log, ") && Offered().EndsWith("good.example, hooks:1, docs/search"),
            "once it is right again it answers and can be changed: " + Offered());

        // A run says so once, at every access level, and a helper leaves it to the run it works for.
        var note = problem + " Rules that refuse don't apply until it is put right.";
        foreach (var level in new[] { CodePermission.Auto, CodePermission.FullAccess })
        {
            File.WriteAllText(file, "[");
            var run = store.New(project); CodeAccess.Apply(run, level); var asked = new List<CodeApproval>();
            CodeAction[] steps =
            [
                Tool("delegate_task", new { task = "Look at notes.txt.", files = new[] { "notes.txt" } }), Done("Looked."), Done("One."), Done("Two."),
                Tool("run_command", new { command = "git log -3" }), Tool("enable_tools", new { group = "web" }), Tool("web_fetch", new { url = "https://good.example/" }), Done("Three."), Tool("run_command", new { command = "git status" }), Done("Four.")
            ];
            var engine = new CodeEngine(store, new StepModel(step => steps[step]), (request, _) => { asked.Add(request); return Task.FromResult(false); }, () => { });
            IEnumerable<CodeActivity> Notes() => run.Activities.Where(a => a.Tool == CodeApprovalRules.UnreadTool);
            await engine.Run(run, "Look at it.", default); run.Live!.Sync(run.Activities, run.Turns); var live = run.Live.Snapshot();
            check(live.Where(row => row.Note).Select(row => row.Label).SequenceEqual([note]), "while the run works it is a line of its own: " + string.Join("\n", live.Select(row => row.Kind + " " + row.Label)));
            await engine.Run(run, "And again.", default);
            check(run.State == "Completed" && Notes().Select(a => a.Result).SequenceEqual([note]) && run.Activities[0].Tool == CodeApprovalRules.UnreadTool && run.Turns.First(t => t.Role == "assistant").FirstActivity == 1,
                "rules that can't be read are said once, before the run's first step, at " + CodeAccess.Change(level).Name + ": " + run.Detail + " " + string.Join("\n", run.Activities.Select(a => a.Tool + " " + a.Result)));
            check(run.Helpers.Single().Activities.All(a => a.Tool != CodeApprovalRules.UnreadTool), "a helper doesn't say it again");
            if (level == CodePermission.Auto)
            {
                await engine.Run(run, "Read a page.", default);
                check(asked.Select(q => q.Tool).SequenceEqual(["run_command", "network"]) && asked.All(q => q.Offer == null && !q.Detail.Contains("Always")), "a command and a host are asked about without Always allow: " + string.Join(", ", asked.Select(q => q.Tool + " " + q.Offer)));
            }
            else steps = [.. steps[..4], .. steps[8..]];
            File.WriteAllText(file, good); asked.Clear();
            await engine.Run(run, "What changed?", default);
            check(run.Activities[^1] is { State: "Denied", Authorization: "Denied by project rule · git status" } && asked.Count == 0 && Notes().Count() == 1, "once it is right again the same run follows it: " + run.Activities[^1].Tool + " " + run.Activities[^1].State);
        }
        var line = new CodeActivity { Tool = CodeApprovalRules.UnreadTool, State = "Completed", Result = note };
        check(CodeCompactionLine.For(line) == note && !CodeLiveLabels.IsTool(line.Tool), "and after it too");
    }

    // ── a rule for a host ──────────────────────────────────────────────────────────────────────
    static async Task Hosts(string root, Action<bool, string> check)
    {
        using var store = new CodeStore(Path.Combine(root, "hosts-profile")); var home = store.SettingsRoot;
        string project = Directory.CreateDirectory(Path.Combine(root, "hosts")).FullName, copy = Directory.CreateDirectory(Path.Combine(root, "hosts-copy")).FullName;
        // Names in .invalid exist nowhere, so nothing is reached.
        CodeNetworkSettings.Allow(home, project, "kept.invalid");
        check(CodeApprovalRules.Load(home, project).Single().Covers == "kept.invalid", "a rule for a host is for that host, not for what starts like it: " + CodeApprovalRules.Load(home, project).Single().Covers);
        // A background run works in a copy of the project and follows the project's hosts.
        var run = store.New(copy); CodeAccess.Apply(run, CodePermission.Auto); run.ListedUnder = project;
        check(CodeNetworkSettings.SessionCommand("", run, home).Contains("kept.invalid"), "/network lists the hosts of the project in its copy too");
        var asked = new List<CodeApproval>();
        CodeAction[] steps = [Tool("enable_tools", new { group = "web" }), Tool("web_fetch", new { url = "https://kept.invalid/" }), Tool("web_fetch", new { url = "https://kept.invalid.example.invalid/" }), Done("Done.")];
        await new CodeEngine(store, new StepModel(step => steps[step]), (request, _) => { asked.Add(request); return Task.FromResult(false); }, () => { }).Run(run, "Read the pages.", default);
        check(asked.Select(q => q.Tool + " " + q.Subject + " " + q.Offer).SequenceEqual(["network kept.invalid.example.invalid kept.invalid.example.invalid"]),
            "a host allowed in the project is not asked about in its copy, another one is, with Always: " + string.Join(", ", asked.Select(q => q.Tool + " " + q.Subject + " " + q.Offer)));

        // A rule that refuses a host holds at every access level, without a question.
        CodeApprovalRules.Add(home, project, Rule("network", "barred.invalid", false));
        foreach (var level in new[] { CodePermission.ReviewEdits, CodePermission.FullAccess })
        {
            var session = store.New(project); CodeAccess.Apply(session, level); asked.Clear();
            CodeAction[] reads = [Tool("enable_tools", new { group = "web" }), Tool("web_fetch", new { url = "https://barred.invalid/page" }), Done("Done.")];
            await new CodeEngine(store, new StepModel(step => reads[step]), (request, _) => { asked.Add(request); return Task.FromResult(true); }, () => { }).Run(session, "Read the page.", default);
            var read = session.Activities.Single(a => a.Tool == "web_fetch");
            check(asked.Count == 0 && read.State == "Denied" && read.Authorization == "Denied by project rule · barred.invalid" && read.Result.Contains("A saved project rule denies this operation."),
                "a host a rule refuses isn't read at " + level + ", and the step names the rule: " + read.State + " · " + read.Authorization + " · " + read.Result);
        }
    }
}
