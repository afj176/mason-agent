using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §4: a folder is trusted once before Mason works in it, a run without that leaves out the
/// parts of the project that act by themselves, an AGENTS.md reads only files it may, and a command from the project's own
/// files is a command like any other. Nothing here runs a model.</summary>
static class TrustChecks
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        var area = Directory.CreateDirectory(Path.Combine(root, "trust-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var priorHome = CodeInstructions.Home; var priorRunner = CodeHooks.Runner;
        CodeInstructions.Home = Folder(area, "home");
        try
        {
            Kept(Folder(area, "kept"), check);
            FirstStart(Folder(area, "first"), check);
            Copies(Folder(area, "copies"), check);
            Imports(Folder(area, "imports"), check);
            await NobodyAsked(Folder(area, "untrusted"), check);
            await BeforeACheck(Folder(area, "workflows"), check);
            Milestone(Folder(area, "milestone"), check);
            await Compare(Folder(area, "compare"), check);
            OwnPrograms(Folder(area, "programs"), check);
        }
        finally { CodeInstructions.Home = priorHome; CodeHooks.Runner = priorRunner; }
    }

    static string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine(parts)).FullName;
    static void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
    internal static void Junction(string link, string target)
    {
        using var made = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c", "mklink", "/J", link, target }, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        made.WaitForExit();
        if (made.ExitCode != 0) throw new IOException("The junction " + link + " could not be made.");
    }

    /// <summary>What Mason starts for itself never comes out of the project, however PATH leads there.</summary>
    static void OwnPrograms(string area, Action<bool, string> check)
    {
        string repository = Folder(area, "site"), project = Folder(repository, "app"), planted = Folder(project, "node_modules", ".bin"), above = Folder(repository, "tools"), mine = Folder(area, "programs"), alias = Path.Combine(area, "alias");
        Folder(repository, ".git"); Junction(alias, planted);
        var any = Path.Combine(Environment.SystemDirectory, "where.exe");
        foreach (var folder in new[] { planted, above, mine }) foreach (var name in new[] { "tool.exe", "rg.exe", "pdftotext.exe", "node.exe", "git.exe", "llama-server.exe", "npx.exe" }) File.Copy(any, Path.Combine(folder, name));
        string real = Path.Combine(mine, "tool.exe"), path = Environment.GetEnvironmentVariable("PATH") ?? "", started = Environment.CurrentDirectory;
        string Named(string folder) => Path.Combine(folder, "tool.exe");
        try
        {
            string? Search(string? where, params string[] folders) { Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, folders)); return CodePrograms.Find("tool.exe", where); }
            check(Search(project, planted, mine) == real && Search(project, planted) == null && Search(null, planted) == Named(planted), "programs: one in the project is passed over, and there is none when PATH leads nowhere else");
            check(Search(project, alias, mine) == real, "programs: a link on PATH that leads into the project is passed over");
            check(Search(project, above, mine) == real && Search(above, planted, mine) == real, "programs: the repository around the project counts as well");
            var copy = Folder(area, "data", "worktrees", "task"); File.WriteAllText(Path.Combine(copy, ".git"), "gitdir: " + Path.Combine(repository, ".git", "worktrees", "task").Replace('\\', '/') + "\n");
            check(Search(copy, planted, mine) == real, "programs: a worktree passes over those of the folder it was made from");
            Environment.CurrentDirectory = project;
            check(Search(null, Path.Combine("node_modules", ".bin"), mine) == real, "programs: a folder on PATH that isn't named in full is passed over");
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), drive = Path.GetPathRoot(area)!;
            check(!CodePrograms.FromProject(Path.Combine(home, "scoop", "shims", "rg.exe"), home) && !CodePrograms.FromProject(Path.Combine(drive, "tools", "rg.exe"), drive) && CodePrograms.FromProject(Path.Combine(home, "work", "rg.exe"), Path.Combine(home, "work")),
                "programs: your own are found also when Mason works in your home folder or on a whole drive");

            Search(project, planted, mine);
            check(CodeLanguageServers.Find("node", Folder(area, "data"), project) == Path.Combine(mine, "node.exe") && CodeMcpPrograms.Find("npx", project) == Path.Combine(mine, "npx.exe") && CodeDocuments.PdfToText(project) == Path.Combine(mine, "pdftotext.exe"), "programs: language servers, imported MCP servers and PDFs go by it");
            File.WriteAllText(Path.Combine(project, "notes.txt"), "the needle is here\n"); Search(project, planted);
            using (var search = new CodeRepositorySearch(new CodeWorkspace(project))) check(search.Search(new("needle"), default) == "notes.txt:1: the needle is here", "programs: a search doesn't start the project's own rg");
            (string LlamaServer, string Python) Server(string? chosen) => Mason.RuntimeDiscovery.Find(n => n == "PATH" ? planted + Path.PathSeparator + mine : n == "MASON_LLAMA_SERVER" ? chosen : null, area, area, File.Exists, p => CodePrograms.FromProject(p, project));
            check(Server(null).LlamaServer == Path.Combine(mine, "llama-server.exe") && Server(Path.Combine(planted, "llama-server.exe")).LlamaServer == Path.Combine(planted, "llama-server.exe"), "programs: a model server on PATH isn't taken from the project, one you named is");
        }
        finally { Environment.CurrentDirectory = started; Environment.SetEnvironmentVariable("PATH", path); }
    }

    // ── the list of trusted folders ──────────────────────────────────────────────────────────────────────
    static void Kept(string area, Action<bool, string> check)
    {
        string data = Folder(area, "data"), project = Folder(area, "project"), list = Path.Combine(data, CodeTrust.FileName);
        Directory.CreateDirectory(Path.Combine(project, "src", "deep")); var neighbour = Folder(area, "project-2");
        check(!CodeTrust.Trusted(data, project) && !File.Exists(list), "trust: a folder isn't trusted until the user says so, and looking saves nothing");
        check(CodeTrust.Trust(data, project) == null && CodeTrust.Trusted(data, project), "trust: the user's yes is kept");
        using (var saved = JsonDocument.Parse(File.ReadAllText(list)))
            check(saved.RootElement.GetProperty("version").GetInt32() == 1 && saved.RootElement.GetProperty("folders").EnumerateArray().Single().GetString() == project, "trust: trusted-folders.json holds the folder's path");
        check(CodeTrust.Trusted(data, Path.Combine(project, "src", "deep")) && CodeTrust.Trusted(data, project.ToUpperInvariant() + Path.DirectorySeparatorChar), "trust: a folder inside a trusted one is trusted, however its letters are written");
        check(!CodeTrust.Trusted(data, neighbour) && !CodeTrust.Trusted(data, area), "trust: neither a neighbour with a longer name nor the folder above is trusted");
        Junction(Path.Combine(area, "way-in"), project); Junction(Path.Combine(project, "way-out"), neighbour);
        check(CodeTrust.Trusted(data, Path.Combine(area, "way-in")) && !CodeTrust.Trusted(data, Path.Combine(project, "way-out")), "trust: real folders are compared, so a link to a trusted folder is trusted and one out of it isn't");
        CodeTrust.Trust(data, Path.Combine(project, "src"));
        check(File.ReadAllText(list).Split("project").Length == 2, "trust: a folder inside a trusted one isn't listed again");

        using (var store = new CodeStore(Folder(area, "store"), data))
        {
            var listed = store.AddProject(project); store.RemoveProject(listed.Id);
            check(!CodeTrust.Trusted(data, project), "trust: removing a project from Mason forgets its trust");
        }

        File.WriteAllText(list, "{\"version\":1,\"folders\":[\"C:\\\\Work");
        var broken = File.ReadAllText(list);
        CodeTrust.FirstStart(data);
        check(!CodeTrust.Trusted(data, project) && File.ReadAllText(list) == broken, "trust: a list that can't be read asks again and is left as it is");
        var note = CodeTrust.Trust(data, project); var kept = Path.Combine(data, "trusted-folders.damaged.json");
        check(File.Exists(kept) && File.ReadAllText(kept) == broken && note?.Contains(kept) == true && CodeTrust.Trusted(data, project), "trust: a new list is started beside the unreadable one, which is kept and named: " + note);
        File.WriteAllText(list, broken); CodeTrust.Trust(data, project); var second = Path.Combine(data, "trusted-folders.damaged-2.json");
        check(File.ReadAllText(kept) == broken && File.Exists(second) && File.ReadAllText(second) == broken, "trust: a second unreadable list doesn't replace the first one that was kept");
        foreach (var empty in new[] { "", new string('\0', 40) })
        {
            File.WriteAllText(list, empty);
            check(!CodeTrust.Trusted(data, project) && CodeTrust.Trust(data, project) == null && CodeTrust.Trusted(data, project) && Directory.GetFiles(data, "trusted-folders.damaged*").Length == 2, "trust: a list without its content, as a power cut can leave it, asks again and holds nothing to keep (" + empty.Length + " bytes)");
        }

        // The app and mason can answer at the same moment.
        var many = Enumerable.Range(0, 12).Select(i => Folder(area, "many", "p" + i)).ToArray();
        Parallel.ForEach(many, folder => CodeTrust.Trust(data, folder));
        check(many.All(folder => CodeTrust.Trusted(data, folder)) && CodeTrust.Trusted(data, project), "trust: answers given at the same time are all kept");

        var unsaved = Folder(area, "unsaved"); File.SetAttributes(list, FileAttributes.ReadOnly);
        try
        {
            note = CodeTrust.Trust(data, unsaved);
            check(note?.StartsWith("Mason couldn't save that you trust this folder") == true && CodeTrust.Trusted(data, unsaved) && !File.ReadAllText(list).Contains("unsaved"), "trust: an answer that can't be saved counts until Mason closes, and says so");
        }
        finally { File.SetAttributes(list, FileAttributes.Normal); }
        check(CodeTrust.Title == "Trust this folder?" && CodeTrust.Text == "Mason can edit files and run commands here, and follows the project's own instructions, workflows and hooks. Continue only if you made this project or trust where it came from." &&
            CodeTrust.Accept == "Trust this folder" && CodeTrust.Cancel == "Cancel" && CodeTrust.Leave == "Leave" &&
            CodeTrust.LeftOut == "This folder isn't trusted yet, so its workflows, hooks and imports were left out. Open it in mason once, or add --trust.", "trust: the words");
    }

    // ── the first start of this version ──────────────────────────────────────────────────────────────────
    static void FirstStart(string area, Action<bool, string> check)
    {
        string data = Folder(area, "data"), added = Folder(area, "added"), worked = Folder(area, "worked"), cli = Folder(area, "cli"), nightly = Folder(area, "nightly"), removed = Folder(area, "removed"), later = Folder(area, "later");
        using (var store = new CodeStore(data))
        {
            store.AddProject(added); store.New(worked);
            store.New(removed); store.RemoveProject(store.AddProject(removed).Id);
            store.AddProject(CodeInstructions.Home); store.New(Folder(data, "experiments", "try"));
        }
        using (var store = new CodeStore(Path.Combine(data, "cli", "one"), data)) store.New(cli);
        CodeSchedules.Save(data, [new(Guid.NewGuid(), "nightly", nightly, "Tidy", Guid.NewGuid(), false, ScheduleCadence.Daily, new TimeOnly(2, 0))]);
        var projects = Path.Combine(data, "code-projects.json"); var drive = Path.GetPathRoot(area)!;
        File.WriteAllText(projects, File.ReadAllText(projects).Replace("\"Projects\": [", "\"Projects\": [{\"Id\":\"" + Guid.NewGuid() + "\",\"Workspace\":" + JsonSerializer.Serialize(drive) + "},"));
        check(File.ReadAllText(projects).Contains(JsonSerializer.Serialize(drive)), "first start: the project list of the check names a drive's root");
        File.Delete(Path.Combine(data, CodeTrust.FileName));
        CodeTrust.FirstStart(data);
        check(CodeTrust.Trusted(data, added) && CodeTrust.Trusted(data, worked) && CodeTrust.Trusted(data, cli) && CodeTrust.Trusted(data, nightly), "first start: the projects, sessions and schedules Mason already knows are trusted");
        check(!CodeTrust.Trusted(data, removed), "first start: a project removed from Mason is asked about");
        check(!CodeTrust.Trusted(data, CodeInstructions.Home) && !CodeTrust.Trusted(data, later) && !CodeTrust.Trusted(data, drive), "first start: the home folder and a drive's root are not trusted from old data, which would cover everything in them");
        check(!File.ReadAllText(Path.Combine(data, CodeTrust.FileName)).Contains("experiments"), "first start: folders in Mason's own data folder are not listed");
        using (var store = new CodeStore(data)) store.New(later);
        CodeTrust.FirstStart(data);
        check(!CodeTrust.Trusted(data, later), "first start: it happens once; a session added later doesn't make its folder trusted");
        CodeTrust.Trust(data, CodeInstructions.Home);
        check(CodeTrust.Trusted(data, Path.Combine(CodeInstructions.Home, "notes")), "first start: the user can still trust the home folder by name");

        var empty = Folder(area, "new-computer");
        Parallel.For(0, 6, _ => CodeTrust.FirstStart(empty));
        check(File.Exists(Path.Combine(empty, CodeTrust.FileName)) && !CodeTrust.Trusted(empty, added), "first start: a computer Mason is new on starts with an empty list");
    }

    // ── folders Mason makes itself ───────────────────────────────────────────────────────────────────────
    static void Copies(string area, Action<bool, string> check)
    {
        string data = Folder(area, "data"), project = Folder(area, "project"), copy = Folder(data, "worktrees", "run-1"), stray = Folder(data, "worktrees", "stray");
        new LocalTasks(data).Register(copy, "Tidy", "m", CodePermission.Auto, new BackgroundPlace(project, copy, "mason/tidy", null, null));
        check(CodeTrust.ProjectOf(data, Path.Combine(copy, "src")) == project && CodeTrust.ProjectOf(data, project) == project, "copies: the folder to ask about is the project a background run's copy was made from");
        check(!CodeTrust.Trusted(data, copy), "copies: a background run's copy of an untrusted project isn't trusted");
        CodeTrust.Trust(data, copy);
        check(CodeTrust.Trusted(data, project) && CodeTrust.Trusted(data, copy) && !CodeTrust.Trusted(data, stray), "copies: it is trusted with its project; another folder in Mason's data folder isn't");
        CodeProjectPolicy.SwitchTool(data, project, "web_search", false); File.WriteAllText(Path.Combine(copy, "app.txt"), "one"); File.WriteAllText(Path.Combine(project, "app.txt"), "one");
        CodeSkills.Create(project, "tidy", "Tidies"); CodeSkills.Create(copy, "tidy", "Tidies"); CodeSkills.Switch(data, project, "tidy", false);
        CodeNotes.Add(data, new CodeWorkspace(project), "We use pnpm"); CodeNotes.Add(data, new CodeWorkspace(project), "The app starts here", "app.txt");
        check(CodeProjectPolicy.Load(data, copy)?.Disables("web_search") == true && CodeSkills.List(data, copy).Single(s => s.Name == "tidy" && !s.Hidden).Enabled == false && CodeProjectPolicy.Load(data, stray) == null,
            "copies: tools and skills switched off for the project are off in its background runs");
        CodeProjectPolicy.SwitchTool(data, copy, "web_search", true); CodeProjectPolicy.SwitchTool(data, copy, "web_fetch", false);
        check(CodeProjectPolicy.Load(data, project) is { } now && !now.Disables("web_search") && now.Disables("web_fetch") && now.Workspace == project && Directory.GetFiles(Path.Combine(data, "project-policies"), "*.json").Length == 1,
            "copies: a switch in a background run's session is the project's own");
        check(CodeNotes.Context(data, new CodeWorkspace(copy)).Split('\n').Length == 2 && CodeNotes.Load(data, stray).Length == 0, "copies: what you noted about the project is read in its background runs");
        File.WriteAllText(Path.Combine(copy, "app.txt"), "two");
        check(CodeNotes.Context(data, new CodeWorkspace(copy)).Contains("pnpm") && !CodeNotes.Context(data, new CodeWorkspace(copy)).Contains("starts here") && CodeNotes.Context(data, new CodeWorkspace(project)).Contains("starts here"), "copies: a note about a file goes by the file in the copy");
        string fork = Folder(area, "fork"), other = Folder(area, "other"), otherFork = Folder(area, "other-fork");
        CodeApprovalRules.Add(data, project, new("run_command", "git push", false, DateTimeOffset.UtcNow)); CodeNotes.Dismiss(data, project, "Tests are slow");
        CodeApprovalRules.Add(data, otherFork, new("run_command", "dotnet", true, DateTimeOffset.UtcNow)); CodeNotes.Add(data, new CodeWorkspace(otherFork), "Of a folder that had this name before");
        CodeCopySettings.Of(data, project)(fork); CodeCopySettings.Of(data, other)(otherFork);
        check(CodeTrust.Trusted(data, fork) && !CodeTrust.Trusted(data, otherFork) && !CodeTrust.Trusted(data, other), "copies: a fork Mason makes beside a project is trusted when the project is");
        check(CodeApprovalRules.Load(data, fork) is [{ Subject: "git push", Allow: false }] && CodeProjectPolicy.Load(data, fork)?.Disables("web_fetch") == true && CodeNotes.Load(data, fork).Length == 2 && CodeNotes.Dismissed(data, fork, "tests are slow"),
            "copies: a fork begins with the project's saved rules, switched-off tools and notes");
        check(CodeApprovalRules.Load(data, otherFork).Count == 0 && CodeNotes.Load(data, otherFork).Length == 0, "copies: and with none of what a folder of that name left behind");
        CodeApprovalRules.Add(data, fork, new("run_command", "npm", true, DateTimeOffset.UtcNow)); CodeProjectPolicy.SwitchTool(data, fork, "web_fetch", true);
        check(CodeApprovalRules.Load(data, project).Count == 1 && CodeProjectPolicy.Load(data, project)!.Disables("web_fetch"), "copies: what changes in a fork later stays there");
        var rulesFile = Directory.GetFiles(CodeApprovalRules.Folder(data)).Single(f => File.ReadAllText(f).Contains("git push") && !File.ReadAllText(f).Contains("npm")); File.WriteAllText(rulesFile, "{broken");
        string refused = ""; try { CodeCopySettings.Of(data, project); } catch (IOException e) { refused = e.Message; }
        check(refused == "This project's saved rules could not be read, so nothing was changed. Repair or remove this file first: " + rulesFile, "copies: no fork is made while the project's rules can't be read: " + refused);
    }

    // ── @path in AGENTS.md and CLAUDE.md ─────────────────────────────────────────────────────────────────
    static void Imports(string area, Action<bool, string> check)
    {
        string project = Folder(area, "repo", "app"), home = CodeInstructions.Home;
        string Read(string agents, bool trusted = true) { Write(Path.Combine(project, "AGENTS.md"), agents); return new CodeWorkspace(project) { Trusted = trusted }.Instructions(); }
        Write(Path.Combine(area, "repo", "beside.txt"), "BESIDE-SECRET"); Write(Path.Combine(area, "repo", "elsewhere", "notes.md"), "ELSEWHERE-SECRET");
        Write(Path.Combine(project, "docs", "style.md"), "STYLE-RULE"); Write(Path.Combine(project, "docs", "names.md"), "NAMES-RULE");
        Write(Path.Combine(project, ".env"), "ENV-SECRET"); Write(Path.Combine(project, "keys", "server.pem"), "KEY-SECRET"); Write(Path.Combine(project, ".git", "config"), "GIT-SECRET");
        Write(Path.Combine(home, ".aws", "credentials"), "AWS-SECRET");
        Junction(Path.Combine(project, "linked"), Path.Combine(area, "repo", "elsewhere")); Junction(Path.Combine(project, "again"), Path.Combine(project, "docs"));

        var inside = Read("Follow @docs/style.md and @docs/names.md\nSee @docs/style.md again, and @again/style.md\n");
        check(inside.Contains("Follow @docs/style.md and @docs/names.md\n") && inside.Contains("NAMES-RULE") && !inside.Contains("not read"), "imports: a project's file brings in files of the project, and its line stays as written");
        check(inside.Split("STYLE-RULE").Length == 2, "imports: a file is read once, also when a link leads to it");

        var outside = Read("Beside: @../beside.txt\nHome: @~/.aws/credentials\nShare: @//mason-check.invalid/share/notes.md\nLink: @linked/notes.md\n");
        check(!outside.Contains("SECRET"), "imports: a project's file reads nothing outside the project");
        check(outside.Contains("Beside: @../beside.txt [not read: outside the project]\n") && outside.Contains("Home: @~/.aws/credentials [not read: outside the project]\n") &&
            outside.Contains("Share: @//mason-check.invalid/share/notes.md [not read: outside the project]\n") && outside.Contains("Link: @linked/notes.md [not read: outside the project]"),
            "imports: the line stays as written, with a note why it was not read:\n" + outside);

        var guarded = Read("@.env\n@keys/server.pem\nBoth @.git/config and @docs/style.md\n");
        check(!guarded.Contains("SECRET") && guarded.Contains("@.env [not read: a protected file]\n") && guarded.Contains("@keys/server.pem [not read: a protected file]\n") &&
            guarded.Contains("Both @.git/config and @docs/style.md [@.git/config not read: a protected file]\n") && guarded.Contains("STYLE-RULE"), "imports: a protected file is never read, and a line with two names says which:\n" + guarded);

        var names = Read("Install @types/node and @scope/pkg.name, ask @sam or sam@example.com, see @docs/missing.md\n");
        check(!names.Contains("not read"), "imports: a package, a person and a file that isn't there get no note");

        var untrusted = new CodeWorkspace(project); Write(Path.Combine(project, "AGENTS.md"), "RULE-ONE\n@docs/style.md\n@../beside.txt\n");
        var text = untrusted.Instructions();
        check(text.Contains("RULE-ONE") && !text.Contains("STYLE-RULE") && text.Contains("@docs/style.md [not read: this folder isn't trusted]\n") && text.Contains("@../beside.txt [not read: outside the project]") && untrusted.ImportsLeftOut,
            "imports: while the folder isn't trusted its instructions are read and their imports are not:\n" + text);
        Write(Path.Combine(project, "AGENTS.md"), "RULE-ONE\n@../beside.txt\n"); var nothing = new CodeWorkspace(project); nothing.Instructions();
        check(!nothing.ImportsLeftOut, "imports: a file that is never read isn't counted as left out");

        // A folder's own AGENTS.md, read when the agent works in it.
        Write(Path.Combine(project, "AGENTS.md"), "ROOT-RULE"); Write(Path.Combine(project, "src", "AGENTS.md"), "SRC-RULE\n@../docs/style.md\n@../../beside.txt\n"); Write(Path.Combine(project, "src", "a.txt"), "a");
        var nested = new CodeWorkspace(project) { Trusted = true }.NestedInstructions("src/a.txt");
        check(nested.Contains("SRC-RULE") && nested.Contains("STYLE-RULE") && nested.Contains("@../../beside.txt [not read: outside the project]"), "imports: a deeper folder's file follows the same rules");

        // The repository's own file, above the project.
        Directory.CreateDirectory(Path.Combine(area, "repo", ".git")); Write(Path.Combine(area, "repo", "AGENTS.md"), "REPO-RULE\n@beside.txt\n@../outer.txt\n"); Write(Path.Combine(area, "outer.txt"), "OUTER-SECRET");
        Directory.Delete(Path.Combine(project, ".git"), true);
        var above = Read("ROOT-RULE");
        check(above.Contains("REPO-RULE") && above.Contains("BESIDE-SECRET") && !above.Contains("OUTER-SECRET") && above.Contains("@../outer.txt [not read: outside the project]"), "imports: the repository's file above the project names files of the repository");

        // The user's own file.
        Write(Path.Combine(home, "rules", "mine.md"), "MY-RULE"); Write(Path.Combine(home, ".ssh", "id_rsa"), "SSH-SECRET");
        Write(Path.Combine(home, ".mason", "AGENTS.md"), "PERSONAL\n@~/rules/mine.md\n@~/.ssh/id_rsa\n@" + Path.GetRelativePath(Path.Combine(home, ".mason"), Path.Combine(area, "outer.txt")).Replace('\\', '/') + "\n");
        var personal = new CodeWorkspace(project).Instructions();
        check(personal.Contains("MY-RULE") && !personal.Contains("SSH-SECRET") && personal.Contains("@~/.ssh/id_rsa [not read: a protected file]") && !personal.Contains("OUTER-SECRET") && personal.Contains("[not read: outside your folders]"),
            "imports: a personal file may name files in the user's own folders, but no protected ones, in any project:\n" + personal);
        File.Delete(Path.Combine(home, ".mason", "AGENTS.md"));
    }

    // ── a run nobody was asked about ─────────────────────────────────────────────────────────────────────
    sealed class Model(params CodeAction[] steps) : ICodeModel
    {
        public int Calls;
        public string System = "";
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> update, CancellationToken ct)
        {
            System = string.Join("\n", messages.Select(m => m.Content));
            return Task.FromResult(Calls++ < steps.Length ? steps[Calls - 1] : new CodeAction("All done.", null, default));
        }
    }
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    const string Question = "What is this project?";

    /// <summary>A command that leaves a line beside the project each time it runs; inside, it would change what is checked.</summary>
    static string Leaves(string project) => "echo ran>>..\\" + Path.GetFileName(project) + "-ran.txt";
    static int Ran(CodeSession session) { var file = session.Workspace + "-ran.txt"; return File.Exists(file) ? File.ReadAllLines(file).Length : 0; }
    static string Shown(CodeSession session) => "cmd.exe /d /c \"" + Leaves(session.Workspace) + "\"";

    /// <summary>A project whose workflow runs before every check.</summary>
    static string WithWorkflow(string folder)
    {
        Write(Path.Combine(folder, "mason.workflows.json"), JsonSerializer.Serialize(new { version = 1, workflows = new { tests = new { executable = "cmd.exe", arguments = new[] { "/d", "/c", Leaves(folder) }, beforeVerify = true } } }));
        return folder;
    }
    /// <summary>The same with a program of its own instead of a shell.</summary>
    static void Copies(string folder)
    {
        Write(Path.Combine(folder, "seed.txt"), "ran\r\n");
        Write(Path.Combine(folder, "mason.workflows.json"), JsonSerializer.Serialize(new { version = 1, workflows = new { tests = new { executable = "xcopy.exe", arguments = new[] { "seed.txt", "..\\" + Path.GetFileName(folder) + "-ran.txt*", "/Y" }, beforeVerify = true } } }));
    }

    static async Task NobodyAsked(string area, Action<bool, string> check)
    {
        using var store = new CodeStore(Path.Combine(area, "data"));
        var project = WithWorkflow(Folder(area, "project"));
        Write(Path.Combine(project, "AGENTS.md"), "READ-RULE\n@docs/style.md\n"); Write(Path.Combine(project, "docs", "style.md"), "STYLE-RULE");
        Write(Path.Combine(project, ".mason", "hooks.json"), """{"hooks":{"UserPromptSubmit":[{"hooks":[{"type":"command","command":"project-hook"}]}]}}""");
        int hooks = 0; CodeHooks.Runner = (_, _, _, _, _) => { hooks++; return Task.FromResult<(int, string)?>((0, "")); };
        int asked = 0; Task<bool> Yes(CodeApproval _, CancellationToken __) { asked++; return Task.FromResult(true); }

        var session = store.New(project); CodeAccess.Apply(session, CodePermission.FullAccess);
        var model = new Model(); var engine = new CodeEngine(store, model, Yes, () => { });
        await engine.Run(session, Question, default);
        check(session.State == "Completed" && Ran(session) == 0 && hooks == 0 && asked == 0, "not trusted: at Full access a question about the project runs none of its workflows and hooks: " + session.State + " " + session.Detail);
        check(model.System.Contains("READ-RULE") && !model.System.Contains("STYLE-RULE"), "not trusted: the project's instructions are followed without their imports");
        check(session.Verification == "Project verification not run", "not trusted: the check is reported as not run: " + session.Verification);
        await engine.Run(session, "And who wrote it?", default);
        check(session.Activities.Count(a => a.Tool == CodeTrust.LeftOutTool && a.Result == CodeTrust.LeftOut) == 1, "not trusted: what was left out is said once");

        var plan = store.New(project); CodeAccess.Apply(plan, CodePermission.ReadOnly);
        model = new Model(); await new CodeEngine(store, model, Yes, () => { }).Run(plan, Question, default);
        check(hooks == 0 && !model.System.Contains("STYLE-RULE") && plan.Activities.Count(a => a.Tool == CodeTrust.LeftOutTool) == 1, "not trusted: nor at Plan");

        var plain = store.New(Folder(area, "plain")); CodeAccess.Apply(plain, CodePermission.FullAccess);
        await new CodeEngine(store, new Model(), Yes, () => { }).Run(plain, Question, default);
        check(plain.State == "Completed" && plain.Activities.All(a => a.Tool != CodeTrust.LeftOutTool), "not trusted: a folder with none of those parts says nothing");

        CodeTrust.Trust(store.SettingsRoot, project); asked = 0;
        var trusted = store.New(project); CodeAccess.Apply(trusted, CodePermission.FullAccess);
        model = new Model(); await new CodeEngine(store, model, Yes, () => { }).Run(trusted, Question, default);
        check(Ran(trusted) == 1 && hooks == 1 && model.System.Contains("STYLE-RULE") && trusted.Activities.All(a => a.Tool != CodeTrust.LeftOutTool) && trusted.Verification == "Project verification passed",
            "trusted: its workflow, hook and imports are used: " + Ran(trusted) + " " + hooks + " " + trusted.Verification);
    }

    // ── the workflow of a milestone ──────────────────────────────────────────────────────────────────────
    static void Milestone(string area, Action<bool, string> check)
    {
        using var store = new CodeStore(Path.Combine(area, "data"));
        var project = Folder(area, "project"); var file = Path.Combine(project, "mason.workflows.json");
        Write(file, JsonSerializer.Serialize(new { version = 1, workflows = new { tests = new { executable = "git", arguments = new[] { "status" } } } }));
        var scope = new CodeWorkspace(project); var session = store.New(project);
        string May(string name)
        {
            try { return CodeProjectCommand.MayCheck(store.SettingsRoot, scope, session, name) ? "runs" : "needs Auto"; }
            catch (UnauthorizedAccessException e) { return e.Message; }
        }
        string AtEachLevel() => string.Join(", ", Enum.GetValues<CodePermission>().Order().Select(level => { CodeAccess.Apply(session, level); return May("tests"); }));
        void Rule(string tool, string subject, bool allow) => CodeApprovalRules.Add(store.SettingsRoot, project, new(tool, subject, allow, DateTimeOffset.UtcNow));
        check(AtEachLevel() == "needs Auto, needs Auto, needs Auto, runs, runs", "a milestone's check: its workflow runs at Auto and Full access: " + AtEachLevel());
        Rule("run_command", "git status", true);
        check(AtEachLevel() == "runs, runs, runs, runs, runs", "a milestone's check: a saved allow for the command answers at every level: " + AtEachLevel());
        Rule("run_workflow", "tests", false); const string refused = "A saved rule for this project says never to run this command.";
        check(AtEachLevel() == string.Join(", ", Enumerable.Repeat(refused, 5)), "a milestone's check: a saved refusal holds at every level: " + AtEachLevel());
        Write(file, "{"); CodeAccess.Apply(session, CodePermission.Auto);
        check(May("") == "runs", "a milestone's check: what the user checks by eye doesn't need the file");
    }

    // ── a workflow that runs before a check ──────────────────────────────────────────────────────────────
    static async Task BeforeACheck(string area, Action<bool, string> check)
    {
        using var store = new CodeStore(Path.Combine(area, "data"));
        int count = 0; var asked = new List<CodeApproval>(); bool answer = false;
        CodeSession Fresh(CodePermission permission)
        {
            var project = WithWorkflow(Folder(area, "project-" + ++count)); CodeTrust.Trust(store.SettingsRoot, project);
            var session = store.New(project); CodeAccess.Apply(session, permission); asked.Clear(); return session;
        }
        async Task<Model> Ask(CodeSession session, params CodeAction[] steps)
        {
            var model = new Model(steps);
            await new CodeEngine(store, model, (request, _) => { asked.Add(request); return Task.FromResult(answer); }, () => { }).Run(session, Question, default);
            return model;
        }
        string Line(CodeSession session) => "asked " + asked.Count + ", ran " + Ran(session) + ", " + session.State + ", " + session.Verification;

        var auto = Fresh(CodePermission.Auto); var declined = await Ask(auto);
        check(asked is [{ Tool: "run_command" } shown] && shown.Description == Shown(auto) && shown.RuleSubject == shown.Description && shown.Detail.Contains("workflow tests") && Ran(auto) == 0,
            "before a check: at Auto the workflow's command is shown and asked about: " + Line(auto) + " " + asked.FirstOrDefault()?.Description);
        check(auto.State == "Completed" && auto.Verification == "Project verification not run" && declined.Calls == 1, "before a check: declined, it is reported as not run and not handed to the model to repair: " + Line(auto));
        answer = true;
        auto = Fresh(CodePermission.Auto); await Ask(auto);
        check(asked.Count == 1 && Ran(auto) == 1 && auto.Verification == "Project verification passed" && auto.Activities.Single(a => a.Tool == "workflow_before_verify").Authorization == "Allowed once", "before a check: allowed once, it runs: " + Line(auto));

        void Rule(CodeSession session, string tool, string subject, bool allow) => CodeApprovalRules.Add(store.SettingsRoot, session.Workspace, new(tool, subject, allow, DateTimeOffset.UtcNow));
        auto = Fresh(CodePermission.Auto); Rule(auto, "run_command", "cmd.exe", true); await Ask(auto);
        check(asked is [{ Offer: null }], "before a check: a rule for cmd answers for nothing cmd is told to run, and none is offered: " + Line(auto));
        auto = Fresh(CodePermission.Auto); Copies(auto.Workspace); await Ask(auto);
        check(asked is [{ Offer: "xcopy seed.txt" }] && Ran(auto) == 1, "before a check: its question offers a rule as a command's does: " + Line(auto) + " " + asked.FirstOrDefault()?.Offer);
        auto = Fresh(CodePermission.Auto); Copies(auto.Workspace); Rule(auto, "run_command", "xcopy seed.txt", true); await Ask(auto);
        check(asked.Count == 0 && Ran(auto) == 1 && auto.Activities.Single(a => a.Tool == "workflow_before_verify").Authorization == "Allowed by project rule · xcopy seed.txt", "before a check: a saved allow answers for it: " + Line(auto));
        auto = Fresh(CodePermission.Auto); Rule(auto, "run_workflow", "tests", true); await Ask(auto);
        check(asked.Count == 0 && Ran(auto) == 1, "before a check: so does one saved for the workflow by its name: " + Line(auto));
        var full = Fresh(CodePermission.FullAccess); Rule(full, "run_command", "cmd.exe", false); await Ask(full);
        check(asked.Count == 0 && Ran(full) == 0 && full.Verification == "Project verification not run", "before a check: a saved deny holds at Full access: " + Line(full));
        full = Fresh(CodePermission.FullAccess); await Ask(full);
        check(asked.Count == 0 && Ran(full) == 1, "before a check: Full access runs it without asking: " + Line(full));
        auto = Fresh(CodePermission.Auto); CodeSessionAllows.AllowCommands(auto.Id); await Ask(auto);
        check(asked.Count == 0 && Ran(auto) == 1, "before a check: commands allowed for the session include it: " + Line(auto));

        var plan = Fresh(CodePermission.ReadOnly); await Ask(plan);
        check(asked.Count == 0 && Ran(plan) == 0 && plan.State == "Completed", "before a check: never at Plan: " + Line(plan));
        var edits = Fresh(CodePermission.WorkspaceEdits); await Ask(edits);
        check(asked.Count == 0 && Ran(edits) == 0, "before a check: below Auto a request that changed nothing isn't worth the question: " + Line(edits));
        edits = Fresh(CodePermission.WorkspaceEdits); await Ask(edits, Tool("create_file", new { path = "a.txt", content = "a" }));
        check(asked is [{ Tool: "run_command" }] && Ran(edits) == 1 && edits.Verification == "Project verification passed", "before a check: once files changed it is asked about there too: " + Line(edits));
    }

    // ── Compare and the project's own server ─────────────────────────────────────────────────────────────
    static async Task Compare(string area, Action<bool, string> check)
    {
        using var store = new CodeStore(Path.Combine(area, "data"));
        int port; using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
        CodeSession Fresh(string name, CodePermission permission, bool trusted = true)
        {
            var project = Folder(area, name); const string page = "<!doctype html><html><head><meta name=\"design-size\" content=\"320x240\"><title>Home</title></head><body><h1>{0}</h1></body></html>";
            Write(Path.Combine(project, "design", "home.html"), page.Replace("{0}", "Drawn")); Write(Path.Combine(project, "index.html"), page.Replace("{0}", "Source"));
            Write(Path.Combine(project, ".mason", "launch.json"), JsonSerializer.Serialize(new { version = "0.0.1", configurations = new[] { new { name = "site", runtimeExecutable = "cmd.exe", runtimeArgs = new[] { "/d", "/c", Leaves(project) }, port } } }));
            if (trusted) CodeTrust.Trust(store.SettingsRoot, project);
            var session = store.New(project); CodeAccess.Apply(session, permission); return session;
        }
        var asked = new List<CodeApproval>(); bool answer = false;
        async Task<(DesignCompareResult? Result, string Error)> Open(CodeSession session)
        {
            asked.Clear(); int before = Ran(session); using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            // The stand-in for the project's server answers once its command has run, and closes with this Compare.
            var serving = Task.Run(async () => { while (Ran(session) == before) await Task.Delay(50, stop.Token); await Serve(port, stop.Token); });
            try { return (await CodeDesignRender.Compare(store.SettingsRoot, session, "design/home.html", "index.html", (request, _) => { asked.Add(request); return Task.FromResult(answer); }, stop.Token), ""); }
            catch (InvalidOperationException e) { return (null, e.Message); }
            finally { stop.Cancel(); try { await serving; } catch (Exception e) when (e is OperationCanceledException or SocketException or IOException or ObjectDisposedException) { } }
        }

        var unknown = Fresh("untrusted", CodePermission.FullAccess, trusted: false); var closed = await Open(unknown);
        check(closed.Error == CodeDesign.Words.CompareEmpty && asked.Count == 0 && Ran(unknown) == 0, "compare: in a folder that isn't trusted the project's server is never started");
        var session = Fresh("trusted", CodePermission.ReviewEdits); closed = await Open(session);
        check(closed.Error == CodeDesign.Words.CompareEmpty && asked is [{ Tool: "run_command" } server] && server.Description == Shown(session) && Ran(session) == 0, "compare: the server's command is shown and asked about; declined, it doesn't start: " + asked.FirstOrDefault()?.Description);
        answer = true; var opened = await Open(session);
        check(asked.Count == 1 && Ran(session) == 1 && opened.Result != null, "compare: allowed, the server starts and its page is compared: " + opened.Error);
        check(opened.Result?.PageLabel == "localhost:" + port + "/index.html" && opened.Result.Diffs.Count > 0, "compare: the page comes from the server, also when it sends the browser on to another address of its own: " + opened.Result?.PageLabel + " " + opened.Result?.Diffs.Count);
        opened = await Open(session);
        check(asked.Count == 0 && Ran(session) == 2 && opened.Result != null, "compare: the same command isn't asked about again in that session");
        var second = store.New(session.Workspace); CodeAccess.Apply(second, CodePermission.Auto); answer = false; await Open(second);
        check(asked.Count == 1 && Ran(second) == 2, "compare: another session is asked");
        CodeApprovalRules.Add(store.SettingsRoot, second.Workspace, new("run_command", "cmd.exe", false, DateTimeOffset.UtcNow)); CodeAccess.Apply(second, CodePermission.FullAccess); await Open(second);
        check(asked.Count == 0 && Ran(second) == 2, "compare: a saved deny answers, at Full access too");
        var full = Fresh("full", CodePermission.FullAccess); opened = await Open(full);
        check(asked.Count == 0 && Ran(full) == 1 && opened.Result != null, "compare: Full access starts it without asking: " + opened.Error);
        await CodeDesignRender.Compare(session.Workspace, "design/home.html", "index.html", default);
        check(Ran(session) == 2, "compare: the agent's own check starts nothing");
    }

    /// <summary>A small web server: /index.html leads on to /built, which is the page.</summary>
    static async Task Serve(int port, CancellationToken stop)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port); listener.Start();
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(stop); using var stream = client.GetStream(); using var reader = new StreamReader(stream);
            if (await reader.ReadLineAsync(stop) is not { } request) continue; // Mason only looked whether somebody answers
            while (await reader.ReadLineAsync(stop) is { Length: > 0 }) { }
            const string body = "<!doctype html><title>Home</title><h1 style=\"padding:40px\">Served</h1>";
            var reply = request.Contains(" /built ") ? "HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n" + body
                : request.Contains(" /index.html ") ? "HTTP/1.1 302 Found\r\nLocation: /built\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            try { await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), stop); } catch (IOException) { }
        }
    }
}
