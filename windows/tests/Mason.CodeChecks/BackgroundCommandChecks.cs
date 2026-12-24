using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §25 Terminal: what /bg makes of what was typed, and how several runs are answered at once.
/// No model and no worker: the runs are records in a folder of their own.</summary>
static class BackgroundCommandChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        BackgroundCommand Read(string typed) => BackgroundCommand.Read(typed, 3);
        string Refused(string typed, int runs = 3) { try { return "read as " + BackgroundCommand.Read(typed, runs).Verb; } catch (ArgumentException e) { return e.Message; } }
        bool About(string typed, string verb, params int[] numbers) => Read(typed) is var read && read.Verb == verb && read.Numbers.SequenceEqual(numbers);

        check(About("allow 1 2", "allow", 1, 2) && About("deny 2", "deny", 2) && About("Stop 1 3", "stop", 1, 3) && About("discard 2 1", "discard", 2, 1) && About("open 3", "open", 3) && About("apply 1", "apply", 1),
            "/bg takes several runs' numbers after a command");
        check(new[] { "allow 1, 2", "allow 1,2", "allow #1 #2", "allow 1 and 2", "allow runs 1 & 2", "allow 1 2 1" }.All(typed => About(typed, "allow", 1, 2)), "however the numbers are written");
        check(About("", "list") && About("  ", "list") && About("list", "list") && About("help", "help") && About("--help", "help"), "/bg alone lists the runs, and help says what there is");

        var requests = new[] { "stop the flicker in the header", "allow 3 retries in the downloader", "open the settings when the gear is clicked", "apply the new colours", "list the todo comments", "help me with the login page",
            "discard unused imports", "pick a better name for the project", "Add a footer", "fix 123", "修复登录页面的错误" };
        check(requests.All(typed => Read(typed) is { Verb: BackgroundCommand.Start, Doubtful: false } read && read.Request == typed), "a request may begin with a command's word");
        check(Read("--same-folder  stop the flicker") is { Verb: BackgroundCommand.Start, SameFolder: true, Request: "stop the flicker" }, "--same-folder takes the request after it");
        check(new[] { "status", "cancel 1", "show 2", "remove 1 2" }.All(typed => Read(typed) is { Verb: BackgroundCommand.Start, Doubtful: true }), "a word that is no command is started only after asking");

        check(new[] { "stop", "allow", "open", "stop all", "stop run", "allow 1-3", "discard 1 yes", "apply 1 all" }.All(typed => Refused(typed) == "Choose a run by its number, for example /bg " + typed.Split(' ')[0] + " 1. /bg lists them."),
            "a command without a run's number says what is missing and starts nothing");
        check(Refused("allow 4") == "Choose a run from 1 to 3. /bg lists them." && Refused("allow 1 0").StartsWith("Choose a run from 1 to 3") && Refused("stop 1", 0) == "No background runs in this project. /bg REQUEST starts one.",
            "a number that is no run is refused");
        check(Refused("open 1 2") == "One run at a time: /bg open 1." && Refused("apply 2 1") == "One run at a time: /bg apply 2.", "one run is opened or applied at a time");
        check(Refused("--worktree fix it") is var option && option.StartsWith("--worktree is not an option of /bg.\n/bg ") && Refused("--same-folder").StartsWith("Write the request"), "an unknown option is named, with what there is");
        check(About("pick 1 2", "pick", 1, 2) && About("pick 1 1", "pick", 1, 1) && Refused("pick 1").StartsWith("Write the run and then the choice") && Refused("pick 9 1").StartsWith("Choose a run"), "pick takes the run and then the choice");

        // Runs that wait for an OK, newest first as /bg lists them.
        var project = Directory.CreateDirectory(Path.Combine(root, "bg-project")).FullName; var home = Directory.CreateDirectory(Path.Combine(root, "bg-home")).FullName;
        var tasks = new LocalTasks(home); long started = 1;
        (Guid Id, Guid Question) Waiting(string request, params string[] choices)
        {
            var id = tasks.Register(project, request, "fake-coder", CodePermission.ReviewEdits); var question = Guid.NewGuid();
            tasks.Update(id, new("Waiting for approval", request, 0, started++, Decision: new(question, new CodeApproval("run_command", "Run it for: " + request, "") { Title = choices.Length > 0 ? "Which copy?" : null, Choices = choices })));
            return (id, question);
        }
        bool? Said((Guid Id, Guid Question) run) => File.Exists(Path.Combine(home, "background-tasks", run.Id.ToString("N"), "decision-" + run.Question.ToString("N") + ".json")) ? tasks.AwaitAnswer(run.Id, run.Question, default).Result.Allow : null;
        var third = Waiting("Third"); var second = Waiting("Second"); var first = Waiting("First");
        var runs = CodeBackground.List(tasks, project);
        check(runs.SequenceEqual([first.Id, second.Id, third.Id]), "the newest run is number 1");
        var said = CodeBackground.Answer(tasks, runs, [1, 2], true);
        check(Said(first) == true && Said(second) == true && Said(third) == null && said is ["Run 1 · Allowed: Run it for: First", "Run 2 · Allowed: Run it for: Second"], "/bg allow 1 2 answers both runs and no other: " + string.Join(" | ", said));
        said = CodeBackground.Answer(tasks, runs, [3], false);
        check(Said(third) == false && said is ["Denied: Run it for: Third"], "/bg deny 3 says no to that run");

        tasks.Update(first.Id, new("Completed", "", 0, 3));
        var asks = Waiting("Fourth", "Use the cache", "Download again", "Keep it as it is"); var plain = Waiting("Fifth");
        runs = CodeBackground.List(tasks, project);
        string Error(Action act) { try { act(); return "nothing"; } catch (ArgumentException e) { return e.Message; } }
        var error = Error(() => CodeBackground.Answer(tasks, runs, [1, 2], true));
        check(Said(plain) == null && Said(asks) == null && error == "Which copy? Pick one: 1) Use the cache  2) Download again  3) Keep it as it is. For example /bg pick 2 1.",
            "an OK does not answer a question with choices, and then nothing is answered: " + error);
        check(CodeBackground.ListText(tasks, project) is var list && list.Contains("/bg allow 1 or /bg deny 1") && list.Contains("/bg pick 2 1 (Use the cache) · /bg pick 2 2 (Download again) · /bg pick 2 3 (Keep it as it is)"),
            "the list says how each run is answered: " + list);
        check(Error(() => CodeBackground.Pick(tasks, runs, 1, 1)) == "Run 1 asks for a yes or no: /bg allow 1 or /bg deny 1." && Error(() => CodeBackground.Pick(tasks, runs, 2, 4)).StartsWith("Which copy? Pick one:") && Said(plain) == null && Said(asks) == null,
            "a choice that isn't offered answers nothing");
        var picked = CodeBackground.Pick(tasks, runs, 2, 2);
        check(picked == "Download again: Run it for: Fourth" && (await tasks.AwaitAnswer(asks.Id, asks.Question, default)) is { Allow: true, Chosen: 1 }, "/bg pick 2 2 picks the second choice of run 2: " + picked);
        said = CodeBackground.Answer(tasks, runs, [1, 5], true);
        check(Said(plain) == true && said is ["Run 1 · Allowed: Run it for: Fifth", "Run 5 is not waiting for an OK."], "a run that waits for nothing is named and the others are answered: " + string.Join(" | ", said));
        check(Error(() => CodeBackground.Answer(tasks, runs, [5], true)) == "Run 5 is not waiting for an OK.", "a run that waits for nothing can't be answered");

        // Terminals the model opened run on when mason is left: the list has them below the runs, and leaving names them.
        check(CodeBackground.StillRunning(tasks, project).Length == 0, "nothing is said on leaving when no terminal is open");
        Guid Terminal(string state, string script)
        {
            var id = tasks.Register(project, "Terminal · python", "terminal", CodePermission.Auto); var spec = tasks.Spec(id);
            File.WriteAllText(Path.Combine(home, "background-tasks", id.ToString("N"), "request.json"), JsonSerializer.Serialize(spec with { Terminal = new("python", ["-u", script], ".") }));
            tasks.Update(id, new(state, "", 0, started++)); return id;
        }
        Guid server = Terminal("Running", "my server.py"), watcher = Terminal("Running", "watch.py"); Terminal("Completed", "over.py");
        list = CodeBackground.ListText(tasks, project);
        check(CodeBackground.List(tasks, project).SequenceEqual(runs) && CodeBackground.OpenTerminals(tasks, project).SequenceEqual([server, watcher]) && list.EndsWith(
            " 6  python -u \"my server.py\"\n    Open terminal · Running · /bg stop 6 stops it\n 7  python -u watch.py\n    Open terminal · Running · /bg stop 7 stops it"), "/bg lists open terminals after the runs, with how to stop them: " + list);
        check(string.Join(" | ", CodeBackground.StillRunning(tasks, project)) == "Still running: python -u \"my server.py\" | Still running: python -u watch.py | Start mason here again and type /bg to stop them.", "leaving names them");
        tasks.Update(server, new("Stopped", "", 0, 1));
        check(CodeBackground.StillRunning(tasks, project) is ["Still running: python -u watch.py", "Start mason here again and type /bg to stop it."], "one that has ended isn't named");
        tasks.Update(watcher, new("Stopped", "", 0, 1));

        // One record that can't be read hides none of the others.
        File.WriteAllText(Path.Combine(home, "background-tasks", plain.Id.ToString("N"), "request.json"), "{ \"Id\": ");
        File.WriteAllText(Path.Combine(home, "background-tasks", asks.Id.ToString("N"), "status.json"), "");
        list = CodeBackground.ListText(tasks, project);
        check(CodeBackground.List(tasks, project).SequenceEqual([first.Id, second.Id, third.Id]) && list.Contains(" 3  Background: Third"), "a damaged record of a run leaves the others in the list: " + list);
    }
}
