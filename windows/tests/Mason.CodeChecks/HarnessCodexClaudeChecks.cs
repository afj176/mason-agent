using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/harness-like-codex-claude.md §6: the step limit, the general prompt with built-in skills, the
/// offered tools and their older names, the version 2 fallback protocol and the repeat-loop ladder.</summary>
static class HarnessCodexClaudeChecks
{
    static CodeAction Tool(string name, object args, string message = "") => new(message, name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message = "Done.") => new(message, null, default);
    sealed class StepModel(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : ICodeModel
    {
        int step;
        public readonly List<IReadOnlyList<CodeMessage>> Seen = [];
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            Seen.Add(messages.ToArray());
            if (step > 40) throw new InvalidOperationException("The scripted run did not finish.");
            return Task.FromResult(next(messages, step++));
        }
    }
    sealed class Sink : ICodeLiveSink
    {
        public readonly List<string> Tools = []; public readonly List<string?> Paths = [];
        public void ModelCallStarted(string purpose, string? label = null) { }
        public void ModelCallEnded(string purpose) { }
        public void Reasoning(string delta) { }
        public void Text(string delta) { }
        public void ToolCallStarted(string name) => Tools.Add(name);
        public void ToolArgs(string? path, int characters, int lines) { if (path != null && (Paths.Count == 0 || Paths[^1] != path)) Paths.Add(path); }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "harness-codex-claude"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        CodeSession Fresh(string name, Dictionary<string, string> files, CodePermission access = CodePermission.WorkspaceEdits, string mode = "build")
        {
            var workspace = Path.Combine(root, name); Directory.CreateDirectory(workspace);
            foreach (var (path, text) in files) { var full = Path.Combine(workspace, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
            var session = store.New(workspace); session.Permission = access; session.Mode = mode; return session;
        }
        static string Steps(CodeSession s) => string.Join(",", s.Activities.Select(a => a.Tool + ":" + a.State));

        // ---- §1 step limit -----------------------------------------------------------------------------------------
        {
            var attended = Fresh("steps-attended", new() { ["a.txt"] = "a\n" }, mode: "ask");
            var reads = new StepModel((_, step) => step < 3 ? Tool("list_files", new { path = ".", limit = 10 + step }) : Done());
            await new CodeEngine(store, reads, (_, _) => Task.FromResult(true), () => { }).Run(attended, "Look around.", default);
            check(attended.ActionLimit == null && attended.State == "Completed" && reads.Seen.All(m => !m.Any(x => x.Content.Contains("Limits: "))),
                "§1 an attended run has no step limit by default, and the model sees no Limits line");
            var limited = Fresh("steps-limited", new() { ["a.txt"] = "a\n" }, mode: "ask"); limited.ActionLimit = 10;
            var seen = new StepModel((_, step) => step < 9 ? Tool("list_files", new { path = ".", limit = 10 + step }) : Done());
            await new CodeEngine(store, seen, (_, _) => Task.FromResult(true), () => { }).Run(limited, "Look around.", default);
            string Note(int step) => seen.Seen[step].Last().Content;
            check(Note(0).Contains("Limits: step 1 of 10.") && !Note(0).Contains(CodeStepLimit.CloseToLimit) && Note(8).Contains("Limits: step 9 of 10. " + CodeStepLimit.CloseToLimit),
                "§1 with a limit set, each step ends with Limits: step S of N, and the 90% sentence once 90% is used");
            var data = Path.Combine(root, "steps-data"); Directory.CreateDirectory(data);
            var backstop = new CodeStore(Path.Combine(root, "steps-profile"), data);
            using (backstop)
            {
                var workspace = Path.Combine(root, "steps-backstop"); Directory.CreateDirectory(workspace);
                var unattended = backstop.New(workspace); unattended.Mode = "ask";
                var many = new StepModel((_, step) => Tool("list_files", new { path = ".", limit = 10 + step }));
                await new CodeEngine(backstop, many, (_, _) => Task.FromResult(true), () => { }) { Unattended = true }.Run(unattended, "Look around.", default).ContinueWith(_ => { });
                check(unattended.Activities.Count > 40 && unattended.Ending?.Code != CodeRunEnding.StepLimit && many.Seen.All(m => !m.Any(x => x.Content.Contains("Limits: "))),
                    "§1 an unattended run (background, helper, exec) has no step limit by default either, and sees no Limits line");
                CodeStepLimit.Save(data, 5);
                var chosen = backstop.New(workspace); chosen.Mode = "ask";
                var five = new StepModel((_, step) => Tool("list_files", new { path = ".", limit = 10 + step }));
                await new CodeEngine(backstop, five, (_, _) => Task.FromResult(true), () => { }) { Unattended = true }.Run(chosen, "Look around.", default);
                check(chosen.Ending?.Code == CodeRunEnding.StepLimit && chosen.Activities.Count == 5 && chosen.Detail.Contains("5-step limit"),
                    "§1 the user's step limit replaces the backstop for unattended runs, and the pause card's words name it");
            }
            check(CodeStepLimit.Note.StartsWith("No limit by default") && CodeStepLimit.NoLimit == "No limit", "§1 Settings shows No limit by default, with its note");
        }

        // ---- §2 prompt and built-in skills -------------------------------------------------------------------------
        {
            check(!CodeProtocol.Instructions.Contains("NODE_OPTIONS") && !CodeProtocol.Instructions.Contains("WinUI") && !CodeProtocol.Instructions.Contains("--check") &&
                  !CodeProtocol.Instructions.Contains("/Users") && !System.Text.RegularExpressions.Regex.IsMatch(CodeProtocol.Instructions, @"\b(IMPORTANT|CRITICAL|MUST|NEVER EVER)\b") &&
                  CodeProtocol.Rules.Split('\n').Where(l => l.Trim().Length > 0).Count(l => l.Contains("because")) >= 8,
                "§2 the built-in prompt keeps general rules with their reasons: no stack tips, no folder bans, no booster words");
            var winui = CodeBuiltInSkills.All.Single(s => s.Name == CodeBuiltInSkills.WinUi);
            var html = CodeBuiltInSkills.All.Single(s => s.Name == CodeBuiltInSkills.BrowserJavaScript);
            check(winui.Text.Contains("Microsoft.WindowsAppSDK NuGet package") && html.Text.StartsWith("For a browser HTML/CSS/JavaScript task, Node --check") &&
                  CodeBuiltInSkills.All.Single(s => s.Name == CodeBuiltInSkills.NodeLoader).Text == "Preserve Auto's NODE_OPTIONS loader settings.",
                "§2 the stack tips moved word for word into the winui-project, browser-javascript and node-loader skills");
            var site = Fresh("skills-site", new() { ["index.html"] = "<script src=\"app.js\"></script>", ["app.js"] = "let x = 1;\n" });
            var bundled = Fresh("skills-bundled", new() { ["index.html"] = "<script src=\"app.js\"></script>", ["app.js"] = "let x = 1;\n", ["vite.config.js"] = "export default {}\n" });
            var desktop = Fresh("skills-winui", new() { ["App.csproj"] = "<Project><ItemGroup><PackageReference Include=\"Microsoft.WindowsAppSDK\" /></ItemGroup></Project>" });
            var plain = Fresh("skills-plain", new() { ["main.py"] = "print(1)\n" });
            string[] Names(CodeSession s, string request) => CodeBuiltInSkills.Matching(CodeBuiltInSkills.Look(new CodeWorkspace(s.Workspace), s, request)).Select(k => k.Name).ToArray();
            check(Names(site, "Fix the page.").SequenceEqual([CodeBuiltInSkills.BrowserJavaScript]) && Names(bundled, "Fix the page.").Length == 0 &&
                  Names(desktop, "Add a button.").SequenceEqual([CodeBuiltInSkills.WinUi]) && Names(plain, "Make a WinUI app.").SequenceEqual([CodeBuiltInSkills.WinUi]) && Names(plain, "Add a test.").Length == 0,
                "§2 each built-in skill is added only when its test matches (a plain web page, a Windows App SDK project or a request naming WinUI); Windows sets no NODE_OPTIONS");
            var model = new StepModel((_, _) => Done("Looked."));
            site.Mode = "ask";
            await new CodeEngine(store, model, (_, _) => Task.FromResult(true), () => { }).Run(site, "Fix the page.", default);
            var turn = site.Turns.Last(t => t.Role == "user");
            check(turn.BuiltInSkills is [CodeBuiltInSkills.BrowserJavaScript] && model.Seen[0].Any(m => m.Content.Contains("Built-in skill browser-javascript (added because ") && m.Content.Contains(html.Text)),
                "§2 a matching skill reaches the model as Built-in skill NAME (added because …), and the request records it");
            var run = ModelRecords.FromRun(site, 0);
            var record = new ModelRecord(); ModelRecords.Apply(record, run);
            check(run.BuiltInSkills.SequenceEqual([CodeBuiltInSkills.BrowserJavaScript]) && record.Skills[CodeBuiltInSkills.BrowserJavaScript] is { Runs: 1, Completed: 1 },
                "§2 the model's record counts the runs each built-in skill was added to");
            var outside = Fresh("outside", new() { ["a.txt"] = "a\n" }, mode: "ask");
            await new CodeEngine(store, new StepModel((_, step) => step switch { 0 => Tool("list_files", new { path = "C:/Users" }), 1 => Tool("search_files", new { pattern = "x", path = "/home" }), _ => Done() }),
                (_, _) => Task.FromResult(true), () => { }).Run(outside, "Look everywhere.", default);
            check(outside.Activities.Take(2).All(a => a.State == "Failed" && a.Result.Contains("is outside the project, so it was not searched. Search and list look only inside the project: give a path relative to it, or leave path out for the whole project.")),
                "§2 listing or searching outside the project is refused in a plain sentence");
        }

        // ---- §3 tools offered and older names ----------------------------------------------------------------------
        {
            var build = new CodeSession { Mode = "build", Permission = CodePermission.Auto, Shell = CodeShellKind.CommandPrompt };
            var offered = CodeSchema.Available(build);
            string[] wanted = ["read_file", "edit_file", "write_file", "run_command", "list_files", "search_files", "search_next", "find_symbol", "browse_page"];
            string[] older = ["read_lines", "apply_edits", "apply_patch", "create_file", "replace_file", "create_directory", "run_shell", "search_text", "navigate_code", "repository_map", "inspect_symbol", "check_page"];
            check(wanted.All(offered.Contains) && !older.Any(offered.Contains) && older.All(o => wanted.Contains(CodeSchema.Canonical(o))),
                "§3 one offered tool per job; the older names are never offered and each maps to its offered tool");
            var definitions = CodeSchema.NativeTools(offered).EnumerateArray().Select(t => t.GetProperty("function")).ToDictionary(f => f.GetProperty("name").GetString()!);
            check(definitions["edit_file"].GetProperty("parameters").GetProperty("properties").TryGetProperty("edits", out var edits) && edits.GetProperty("maxItems").GetInt32() == 32 &&
                  definitions["run_command"].GetProperty("parameters").GetProperty("properties").TryGetProperty("command", out _) &&
                  definitions["find_symbol"].GetProperty("parameters").GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["definition", "references", "tests", "diagnostics"]) &&
                  definitions["browse_page"].GetProperty("parameters").GetProperty("required").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["url"]),
                "§3 edit_file takes edits (1–32), run_command a command line, find_symbol a kind, browse_page a url and steps");

            var older1 = Fresh("older-names", new() { ["a.txt"] = "one\ntwo\nthree\n", ["src/lib.cs"] = "class Widget { void Spin() {} }\n" });
            older1.Shell = CodeShellKind.CommandPrompt; older1.ShellExecutable = CodeShells.Find(older1.Shell);
            older1.Permission = CodePermission.Auto;
            await new CodeEngine(store, new StepModel((_, step) => step switch
            {
                0 => Tool("read_lines", new { path = "a.txt", start = 2, count = 1 }),
                1 => Tool("search_text", new { query = "two", path = "." }),
                2 => Tool("create_file", new { path = "new.txt", content = "made\n" }),
                3 => Tool("navigate_code", new { path = ".", symbol = "Widget", mode = "definitions" }),
                4 => Tool("find_symbol", new { name = "Widget", path = ".", kind = "definition" }),
                5 => Tool("run_shell", new { command = "echo older" }),
                _ => Done()
            }), (_, _) => Task.FromResult(true), () => { }).Run(older1, "Use the older names.", default);
            var acts = older1.Activities;
            check(acts.Select(a => a.Tool).Take(6).SequenceEqual(["read_file", "search_files", "write_file", "find_symbol", "find_symbol", "run_command"]) &&
                  acts[0].State == "Completed" && acts[0].Result.Contains("2\ttwo") && !acts[0].Result.Contains("1\tone") && File.ReadAllText(Path.Combine(older1.Workspace, "new.txt")) == "made\n" &&
                  acts[5].State == "Completed" && acts[5].Result.Contains("older"),
                "§3 older names run as their offered tool, and the step shows the offered name (" + Steps(older1) + ")");
            check(acts[3].Result == acts[4].Result && acts[3].Result.Contains("lib.cs"), "§3 find_symbol returns what navigate_code returned for the same question");

            var editing = Fresh("edits", new() { ["e.txt"] = "alpha\nbeta\ngamma\n" });
            await new CodeEngine(store, new StepModel((_, step) => step switch
            {
                0 => Tool("read_file", new { path = "e.txt" }),
                1 => Tool("edit_file", new { path = "e.txt", edits = new object[] { new { old_text = "alpha", new_text = "ALPHA" }, new { old_text = "missing", new_text = "x" } } }),
                2 => Tool("edit_file", new { path = "e.txt", edits = new object[] { new { old_text = "alpha", new_text = "ALPHA" }, new { old_text = "gamma", new_text = "GAMMA" } } }),
                _ => Done()
            }), (_, _) => Task.FromResult(true), () => { }).Run(editing, "Edit it.", default);
            check(editing.Activities[1].State == "Failed" && editing.Activities[2].State == "Completed" && File.ReadAllText(Path.Combine(editing.Workspace, "e.txt")) == "ALPHA\nbeta\nGAMMA\n",
                "§3 edit_file with edits changes all of them or none");

            var commands = Fresh("commands", new() { ["a.txt"] = "a\n" }, CodePermission.Auto);
            commands.Shell = CodeShellKind.CommandPrompt; commands.ShellExecutable = CodeShells.Find(commands.Shell);
            await new CodeEngine(store, new StepModel((_, step) => step switch
            {
                0 => Tool("run_command", new { command = "echo line-form && echo second" }),
                1 => Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "echo program-form" } }),
                _ => Done()
            }), (_, _) => Task.FromResult(true), () => { }).Run(commands, "Run them.", default);
            check(commands.Activities[0] is { State: "Completed", ExitCode: 0 } first && first.Result.Contains("line-form") && first.Result.Contains("second") &&
                  commands.Activities[1] is { State: "Completed", ExitCode: 0 } second && second.Result.Contains("program-form"),
                "§3 run_command runs a command line in the user's shell, and the older {executable, arguments} form still works");
            check(CodeCommand.SplitCommandLine("git commit -m \"two words\"").SequenceEqual(["git", "commit", "-m", "two words"]) &&
                  Throws(() => CodeCommand.SplitCommandLine("dir | more")), "§3 without a shell (Executables only) a command line runs as one program; pipes are refused");
            var hooks = CodeSchema.Canonical("run_shell") == "run_command" && CodeSchema.Canonical("check_page") == "browse_page" && CodeSchema.Canonical("inspect_symbol") == "find_symbol" && CodeSchema.Canonical("apply_edits") == "edit_file";
            var rules = Path.Combine(root, "rules-profile"); var project = Path.Combine(root, "rules-project"); Directory.CreateDirectory(project);
            CodeProjectPolicy.SwitchTool(rules, project, "run_shell", false);
            var policy = CodeProjectPolicy.Load(rules, project)!;
            check(hooks && policy.Disables("run_command") && policy.Disables("run_shell"), "§3 a tool switched off under an older name switches off its offered tool too");
        }

        // ---- §4 version 2 fallback protocol -----------------------------------------------------------------------
        {
            var two = CodeProtocol.Parse("{\"version\":2,\"message\":\"Reading both.\",\"tools\":[{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}},{\"name\":\"read_file\",\"arguments\":{\"path\":\"b.txt\"}}]}");
            var final = CodeProtocol.Parse("{\"version\":2,\"message\":\"All done.\",\"tools\":[]}");
            var one = CodeProtocol.Parse("{\"version\":1,\"message\":\"Old.\",\"tool\":{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}}");
            var nine = "{\"version\":2,\"message\":\"\",\"tools\":[" + string.Join(",", Enumerable.Range(0, 9).Select(i => "{\"name\":\"read_file\",\"arguments\":{\"path\":\"f" + i + ".txt\"}}")) + "]}";
            string refused = ""; try { CodeProtocol.Parse(nine); } catch (Exception e) { refused = e.Message; }
            check(two is { Tool: "read_file", Message: "Reading both.", More: [{ Tool: "read_file" }] } && final is { Tool: null, Message: "All done." } && one.Tool == "read_file" && refused.Contains("send at most 8 in one reply"),
                "§4 version 2 holds 1–8 calls in tools ([] is the final answer); version 1 still parses; more than 8 is refused");
            check(CodeProtocol.Instructions.Contains("Put every tool call this step needs in tools.") && CodeProtocol.Instructions.Contains("\"version\":2"),
                "§4 the fallback instructions ask for every call of the step in tools");

            var batch = Fresh("batch", new() { ["a.txt"] = "a\n", ["b.txt"] = "b\n" });
            await new CodeEngine(store, new StepModel((_, step) => step switch
            {
                0 => new CodeAction("Several.", "read_file", JsonSerializer.SerializeToElement(new { path = "a.txt" })) { More = [
                    Tool("edit_file", new { path = "a.txt", old_text = "missing", new_text = "x" }),
                    Tool("edit_file", new { path = "a.txt", old_text = "a", new_text = "A" }),
                    Tool("read_file", new { path = "b.txt" })] },
                _ => Done()
            }), (_, _) => Task.FromResult(true), () => { }).Run(batch, "Do several.", default);
            var receipts = batch.Messages.Where(m => m.Role == "user" && m.Content.StartsWith("{\"tool_result\"", StringComparison.Ordinal)).Select(m => m.Content).ToArray();
            check(batch.Activities.Select(a => a.Tool + ":" + a.State).SequenceEqual(["read_file:Completed", "edit_file:Failed", "read_file:Completed"]) &&
                  receipts.Any(r => r.Contains("Not run: an earlier call in this response failed on the same file")) && File.ReadAllText(Path.Combine(batch.Workspace, "a.txt")) == "a\n",
                "§4 a reply's calls run in order; a failure does not stop the others, but a later call on the file it failed to change is skipped (" + Steps(batch) + ")");
            var projected = CodeJsonProtocol.Project(batch.Messages);
            var reply = projected.First(m => m.Role == "assistant");
            using (var json = JsonDocument.Parse(reply.Content))
                check(json.RootElement.GetProperty("version").GetInt32() == 2 && json.RootElement.GetProperty("tools").GetArrayLength() == 4 &&
                      projected[Array.IndexOf(projected, reply) + 1].Content.Split("{\"tool_result\"").Length - 1 == 4,
                    "§4 the model reads its own earlier reply as version 2 with all its calls, and their results together");
            var sink = new Sink(); var stream = new CodeActionStream(sink);
            stream.Feed("{\"version\":2,\"message\":\"Two.\",\"tools\":[{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}},");
            stream.Feed("{\"name\":\"write_file\",\"arguments\":{\"path\":\"b.txt\",\"content\":\"x\\ny\"}}]}");
            check(sink.Tools.SequenceEqual(["read_file", "write_file"]) && sink.Paths.SequenceEqual(["a.txt", "b.txt"]), "§4 a streamed version 2 reply shows a row for each call as it arrives");
        }

        // ---- §5 repeat loops ---------------------------------------------------------------------------------------
        {
            var plan = Tool("update_plan", new { plan = new[] { new { step = "Look", status = "in_progress" } } });
            CodeAction Same(IReadOnlyList<CodeMessage> _, int step) => step < 8 ? plan : Done();
            var unattended = Fresh("loop-unattended", new() { ["a.txt"] = "a\n" }, mode: "ask");
            var looping = new StepModel(Same);
            await new CodeEngine(store, looping, (_, _) => throw new Exception("Nobody can answer"), () => { }) { Unattended = true }.Run(unattended, "Plan.", default);
            var notes = unattended.Messages.Where(m => m.Content.Contains("You have made this exact call")).Select(m => m.Content).ToArray();
            check(unattended.Ending?.Code == CodeRunEnding.ModelLoop && unattended.Activities.Count == 5 && unattended.Activities[^1].State == "Skipped" && unattended.Activities.Take(4).All(a => a.State == "Completed") &&
                  notes.Length == 2 && notes[0].Contains(CodeEngine.RepeatNote) && notes[1].Contains("You have made this exact call 4 times with the same result. Try a different approach, or ask the user."),
                "§5 the 3rd and 4th identical calls run with a note; an unattended run ends as a model loop instead of the 5th (" + Steps(unattended) + ")");
            check(CodeCaught.LatestRequest(unattended).Select(c => c.Kind).SequenceEqual([CodeCaught.LoopWarned, CodeCaught.LoopWarned, CodeCaught.Loop]),
                "§5 the notes are recorded as loops warned, the end as a loop stopped");

            CodeApproval? asked = null;
            var keep = Fresh("loop-keep", new() { ["a.txt"] = "a\n" }, mode: "ask");
            await new CodeEngine(store, new StepModel((_, step) => step < 9 ? plan : Done("Stopped repeating.")), (approval, _) =>
            {
                if (approval.Tool != "model_loop") throw new Exception("Unexpected approval");
                asked ??= approval; approval.Chosen = 0; return Task.FromResult(true);
            }, () => { }).Run(keep, "Plan.", default);
            check(asked is { Choices: [CodeEngine.KeepGoingChoice, CodeEngine.StopChoice] } q && q.Title == "The model keeps repeating update plan." &&
                  keep.State == "Completed" && keep.Activities.Count == 9 && keep.Activities.All(a => a.State == "Completed"),
                "§5 attended, the 5th identical call asks The model keeps repeating {step}. Keep going / Stop; Keep going starts the count again (" + Steps(keep) + ")");
            var stop = Fresh("loop-stop", new() { ["a.txt"] = "a\n" }, mode: "ask");
            await new CodeEngine(store, new StepModel(Same), (approval, _) => { approval.Chosen = 1; return Task.FromResult(false); }, () => { }).Run(stop, "Plan.", default);
            check(stop.Ending?.Code == CodeRunEnding.ModelLoop && stop.Activities.Count == 5 && stop.Activities[^1].State == "Skipped" &&
                  CodeRunStrip.CaughtLine(CodeCaught.LatestRequest(stop).Select(c => c.Kind)) == "Mason caught 3: 2 loops warned, 1 loop stopped",
                "§5 Stop ends the run as a model loop");
            // A pure read loop follows the same ladder: the re-read refused while reading is paused still counts as the same call.
            var reading = Fresh("loop-read", new() { ["a.txt"] = "a\n" }, mode: "ask");
            var readA = Tool("read_file", new { path = "a.txt" });
            await new CodeEngine(store, new StepModel((_, step) => step < 8 ? readA : Done()), (_, _) => throw new Exception("Nobody can answer"), () => { }) { Unattended = true }.Run(reading, "Read.", default);
            var readNotes = reading.Messages.Where(m => m.Content.Contains("You have made this exact call")).Select(m => m.Content).ToArray();
            check(reading.Ending?.Code == CodeRunEnding.ModelLoop && reading.Activities.Count == 5 && reading.Activities[^1].State == "Skipped" && reading.RepeatStop?.Times == 5 &&
                  readNotes.Length == 2 && readNotes[0].Contains(CodeEngine.RepeatNoteFor(3)) && readNotes[1].Contains(CodeEngine.RepeatNoteFor(4)),
                "§5 an unattended read loop gets the note on the 3rd and 4th read and ends before the 5th, paused re-reads included (" + Steps(reading) + ")");
            CodeApproval? readAsk = null;
            var readingAttended = Fresh("loop-read-ask", new() { ["a.txt"] = "a\n" }, mode: "ask");
            await new CodeEngine(store, new StepModel((_, step) => step < 8 ? readA : Done()), (approval, _) => { readAsk ??= approval; approval.Chosen = 1; return Task.FromResult(false); }, () => { }).Run(readingAttended, "Read.", default);
            check(readAsk?.Title == "The model keeps repeating read file a.txt." && readingAttended.Activities.Count == 5 && readingAttended.Ending?.Code == CodeRunEnding.ModelLoop,
                "§5 attended, a read loop asks before the 5th read, like any other call (" + Steps(readingAttended) + ")");
            var changing = Fresh("loop-changing", new() { ["a.txt"] = "a\n" }, mode: "ask");
            int n = 0;
            await new CodeEngine(store, new StepModel((_, step) => step < 7 ? Tool("update_plan", new { plan = new[] { new { step = "Look " + (step % 2 == 0 ? "" : ++n), status = "in_progress" } } }) : Done()),
                (_, _) => throw new Exception("No question expected"), () => { }) { Unattended = true }.Run(changing, "Plan.", default);
            check(changing.State == "Completed" && !changing.Messages.Any(m => m.Content.Contains("You have made this exact call")), "§5 a changed call or result resets the count");
        }
    }

    static bool Throws(Action action) { try { action(); return false; } catch (Exception) { return true; } }
}
