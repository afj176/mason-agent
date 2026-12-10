using System.Text.Json;
using Mason.Code;

/// <summary>The before-and-after test proof (docs/design/test-proof.md). The reader, detection and verdict cases are the
/// shared fixtures in shared/test-proof/fixtures, which macOS and Linux check too.</summary>
static class TestProofChecks
{
    /// <summary>shared/test-proof in the repository, found from this source file's path (the checks may be built elsewhere).</summary>
    static string Shared([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(here), AppContext.BaseDirectory })
            for (var dir = start == null ? null : new DirectoryInfo(start); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "shared", "test-proof", "frameworks.json"))) return Path.Combine(dir.FullName, "shared", "test-proof");
        throw new DirectoryNotFoundException("shared/test-proof was not found above " + here);
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        var shared = Shared();
        Catalog(shared, check);
        Readers(shared, check);
        Detection(shared, root, check);
        Verdicts(shared, check);
        Records(root, check);
        Card(check);
        await EndToEnd(root, check);
    }

    static void Catalog(string shared, Action<bool, string> check)
    {
        var rows = CodeTestFrameworks.Catalog;
        var file = CodeTestFrameworks.Parse(File.ReadAllText(Path.Combine(shared, "frameworks.json")));
        check(rows.Length == file.Length && rows.Select(r => r.Key).SequenceEqual(file.Select(r => r.Key)), "the built-in catalog is the shared frameworks.json");
        string[] readers = ["junit", "trx", "tap", "go-json", "dart-json", "jest-json", "rspec-json", "cargo-text", "nextest-text", "unittest-text", "minitest-text", "exit"];
        check(rows.All(r => readers.Contains(r.Reader) && r.Markers.Length > 0 && r.Program.Length > 0 && r.Command.Length > 0 && r.Report.Length > 0),
            "every framework names a known reader, markers, a program, a command and where its results are");
        check(rows.Select(r => r.Key).Distinct().Count() == rows.Length && rows.Length >= 45, $"each framework has its own key ({rows.Length} frameworks)");
        check(rows.Where(r => r.Command.Contains("{report}")).All(r => r.Report.Contains("{report}")) && rows.Where(r => r.BuildDirs != null).All(r => r.Command.Contains("{buildDir}")),
            "a framework that writes a report reads that report, and one that needs a build folder uses it");
        check(CodeTestFrameworks.GlobRegex("**/test_*.py").IsMatch("test_a.py") && CodeTestFrameworks.GlobRegex("**/test_*.py").IsMatch("a/b/test_a.py") &&
              !CodeTestFrameworks.GlobRegex("**/test_*.py").IsMatch("a/b/atest_a.py") && CodeTestFrameworks.GlobRegex("src/*.ts").IsMatch("src/a.ts") &&
              !CodeTestFrameworks.GlobRegex("src/*.ts").IsMatch("src/x/a.ts") && CodeTestFrameworks.GlobRegex("**/__tests__/**").IsMatch("src/__tests__/a/b.js"),
            "globs: ** spans folders, * stays inside one");
    }

    static void Readers(string shared, Action<bool, string> check)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(shared, "fixtures", "readers.json")));
        foreach (var c in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var results = CodeTestReports.Read(c.GetProperty("reader").GetString()!, c.GetProperty("documents").EnumerateArray().Select(d => d.GetString()!));
            var expected = c.GetProperty("expected").EnumerateArray().ToArray();
            bool ok = results.Count == expected.Length && expected.All(e =>
            {
                var r = results.FirstOrDefault(x => x.Id == e.GetProperty("id").GetString());
                return r != null && r.Outcome == e.GetProperty("outcome").GetString() &&
                       (!e.TryGetProperty("file", out var f) || r.File == f.GetString()) &&
                       (!e.TryGetProperty("message", out var m) || r.Message.Contains(m.GetString()!, StringComparison.Ordinal));
            });
            check(ok, "reader: " + c.GetProperty("name").GetString() + " → " + string.Join("; ", results.Select(r => r.Id + "=" + r.Outcome + (r.File != null ? "@" + r.File : ""))));
        }
    }

    static void Detection(string shared, string root, Action<bool, string> check)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(shared, "fixtures", "detection.json")));
        int n = 0;
        foreach (var c in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var project = Path.Combine(root, "test-proof-detect", (++n).ToString());
            if (Directory.Exists(project)) Directory.Delete(project, true);
            foreach (var f in c.GetProperty("files").EnumerateObject())
            {
                var full = Path.Combine(project, f.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, f.Value.GetString());
            }
            var missing = c.TryGetProperty("missing", out var m) ? m.EnumerateArray().Select(x => x.GetString()).ToHashSet() : [];
            var changed = c.GetProperty("changed").EnumerateArray().Select(x => x.GetString()!).ToArray();
            var suites = CodeTestFrameworks.Detect(project, changed, _ => true, (framework, _) => missing.Contains(framework.Key) ? null : framework.Key);
            var expected = c.GetProperty("expected").EnumerateArray().Select(e => e.GetProperty("key").GetString() + "@" + e.GetProperty("folder").GetString()).ToArray();
            var found = suites.Select(s => s.Framework.Key + "@" + s.Relative).ToArray();
            bool ok = found.SequenceEqual(expected);
            if (ok && suites.Count > 0 && c.TryGetProperty("tests", out var tests))
                ok = tests.EnumerateArray().All(t => CodeTestFrameworks.IsTestFile(suites[0], project, t.GetString()!));
            if (ok && suites.Count > 0 && c.TryGetProperty("sources", out var sources))
                ok = sources.EnumerateArray().All(t => !CodeTestFrameworks.IsTestFile(suites[0], project, t.GetString()!));
            check(ok, "detection: " + c.GetProperty("name").GetString() + " → " + string.Join(", ", found));
        }
    }

    static TestRun RunOf(JsonElement results, bool usable = true) =>
        new(usable, usable ? "" : "it didn't build", results.EnumerateArray().Select(r =>
            new TestOutcome(r[0].GetString()!, r[1].GetString()!, "", r.GetArrayLength() > 2 ? r[2].GetString() : null)).ToList(), 0);

    static void Verdicts(string shared, Action<bool, string> check)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(shared, "fixtures", "verdicts.json")));
        var suite = new TestSuite(CodeTestFrameworks.Catalog.First(f => f.Key == "pytest"), Path.GetTempPath(), "python", null);
        foreach (var c in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var after = RunOf(c.GetProperty("after"));
            TestRun? before = c.GetProperty("before").ValueKind == JsonValueKind.Null ? null
                : RunOf(c.GetProperty("before").GetProperty("results"), c.GetProperty("before").GetProperty("usable").GetBoolean());
            TestRun? confirm = c.TryGetProperty("confirm", out var cf) ? RunOf(cf) : null;
            var tests = c.GetProperty("testFiles").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sources = c.GetProperty("sourceFiles").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var flaky = c.TryGetProperty("flaky", out var fl) ? fl.EnumerateArray().Select(x => x.GetString()!).ToHashSet() : [];
            var fresh = c.TryGetProperty("newTests", out var nt) ? nt.EnumerateArray().Select(x => x.GetString()!).ToHashSet() : [];
            var (judged, still, uncompared) = CodeTestProof.Judge(suite, after, before, confirm, tests, sources, Path.GetTempPath(), flaky.Contains, t => fresh.Contains(t.Id));
            var expected = c.GetProperty("expected").EnumerateArray().Select(e => (e.GetProperty("id").GetString(), e.GetProperty("verdict").GetString(), e.GetProperty("before").GetString())).ToArray();
            bool ok = judged.Select(t => (t.Id, t.Verdict, t.Before)).SequenceEqual(expected!) && still == c.GetProperty("still").GetInt32() && uncompared == c.GetProperty("uncompared").GetInt32();
            check(ok, "verdict: " + c.GetProperty("name").GetString() + " → " + string.Join("; ", judged.Select(t => t.Id + "=" + t.Verdict + "/" + t.Before)) + $" still {still} uncompared {uncompared}");
        }
    }

    static void Records(string root, Action<bool, string> check)
    {
        var settings = Path.Combine(root, "test-proof-records");
        var project = Path.Combine(root, "test-proof-records-project");
        Directory.CreateDirectory(project);
        var records = CodeTestRecords.Load(settings, project);
        records.Add("pytest", new(true, "", [new("a", "passed"), new("b", "passed")], 0), "fp1");
        records.Add("pytest", new(true, "", [new("a", "failed"), new("b", "failed")], 1), "fp2");
        records.Save();
        var again = CodeTestRecords.Load(settings, project);
        check(!again.IsFlaky("pytest", "a"), "a test that passed on one code and failed on another is not flaky");
        again.Add("pytest", new(true, "", [new("a", "passed")], 0), "fp2");
        check(again.IsFlaky("pytest", "a") && !again.IsFlaky("pytest", "b"), "a test that passed and failed on the same code is flaky, and the record survives a reload");
        again.Add("pytest", new(false, "it didn't run", [new("b", "passed")], 1), "fp2");
        check(!again.IsFlaky("pytest", "b"), "an unusable run is not recorded");
    }

    static void Card(Action<bool, string> check)
    {
        var proof = new TestProofResult
        {
            Suites = [new("pytest", "pytest", "", "python -m pytest", "junit") { ComparedBefore = true, StillPassing = 41 }],
            Tests = [new("pytest", "tests.test_calc.test_total", TestVerdicts.Proven, "", "tests/test_calc.py") { Before = "failed" },
                     new("pytest", "tests.test_calc.test_weak", TestVerdicts.DoesntProve, "", "tests/test_calc.py"),
                     new("pytest", "tests.test_cart.test_add", TestVerdicts.Broke, "AssertionError: assert 2 == 3\nmore", "tests/test_cart.py") { Before = "passed" }]
        };
        var card = CodeCheckWords.Build(null, proof, "Needs verification", "1 test fails. See activity.", false);
        var group = card.Groups.Single();
        var rows = group.Rows;
        check(group.Label == "Tests · pytest" && rows[0].What == "`test_add` broke" && rows[0].Saw == "AssertionError: assert 2 == 3" && rows[0].Expected == "Passes, as before",
            "a broken test leads the Tests group with what it expected and saw: " + rows[0].What + " / " + rows[0].Saw);
        check(rows[1].What == "`test_total` proves the change" && rows[1].How == "Failed before your change, passes now" &&
              rows[2].What == "`test_weak` passes with or without your change" && rows[3].What == "41 other tests still pass" && rows[3].How == "Ran before and after your change",
            "proof rows say what each test showed in plain words");
        check(card.Headline == "1 of 4 checks failed" && card.Tone == CodeCheckWords.Tone.Bad, "a broken test makes the card say so: " + card.Headline);
        var text = CodeCheckWords.Text(card);
        check(!text.Contains("doesnt-prove") && !text.Contains("junit") && !text.Contains("broke\"") && text.Contains("Tests · pytest"), "no verdict codes or reader names reach the words");
        var only = CodeCheckWords.Build(null, new TestProofResult { Suites = [new("zig", "zig build test", "", "zig build test", "exit") { ComparedBefore = true }],
            Tests = [new("zig", "", TestVerdicts.Proven, "", null) { Before = "failed" }] }, "Completed", "", false);
        check(only.Groups[0].Rows.Single().What == "The project's tests prove the change" && only.Headline == "The check passed",
            "a whole-suite proof reads as the project's tests");
    }

    /// <summary>A real Python project: the proof puts the original code back, runs unittest, and restores the change.</summary>
    static async Task EndToEnd(string root, Action<bool, string> check)
    {
        var unittest = CodeTestFrameworks.Catalog.First(f => f.Key == "unittest");
        var settings = Path.Combine(root, "test-proof-settings");
        var project = Path.Combine(root, "test-proof-python");
        if (Directory.Exists(project)) Directory.Delete(project, true);
        Directory.CreateDirectory(project);
        if (CodeTestFrameworks.FindProgram(unittest, project) == null) { Console.WriteLine("SKIP test proof end to end: no Python on this computer"); return; }
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        int runs = 0;
        Func<string, string, TimeSpan, CancellationToken, Task<TestCommandResult>> run = async (line, folder, limit, ct) =>
        {
            runs++;
            var r = await CodeCommand.Run(cmd, ["/d", "/s", "/c", line], folder, ct, null, null, limit);
            return new(r.ExitCode, r.Output, false, r.Truncated);
        };
        string Calc(string body) => "def total(xs):\n    " + body + "\n";
        const string oldTests = "import unittest\nfrom calc import total\n\nclass CalcTest(unittest.TestCase):\n    def test_type(self):\n        self.assertIsInstance(total([1]), int)\n";
        const string newTests = oldTests + "\n    def test_total(self):\n        self.assertEqual(total([1, 2]), 3)\n";
        File.WriteAllText(Path.Combine(project, "calc.py"), Calc("return sum(xs) - 1"));
        File.WriteAllText(Path.Combine(project, "test_calc.py"), oldTests);
        // agent-loop.md §2: the "before" run happens in a temporary Git worktree, so the project is a Git repository.
        foreach (var args in new[] { "init -q", "config user.name Check", "config user.email check@localhost", "config commit.gpgsign false", "add -A", "commit -qm start" })
            await CodeCommand.Run(cmd, ["/d", "/s", "/c", "git " + args], project, default, null, null, TimeSpan.FromSeconds(60));

        // 1. The fix and a new test: the new test failed on the old code and passes now.
        var start = CodeSnapshots.Capture(settings, project);
        File.WriteAllText(Path.Combine(project, "calc.py"), Calc("return sum(xs)"));
        File.WriteAllText(Path.Combine(project, "test_calc.py"), newTests);
        var folders = new List<string>();
        Func<string, string, TimeSpan, CancellationToken, Task<TestCommandResult>> watched = (line, folder, limit, ct) =>
        {
            folders.Add(folder);
            check(File.ReadAllText(Path.Combine(project, "calc.py")) == Calc("return sum(xs)"), "the user's files keep the change while the tests run");
            return run(line, folder, limit, ct);
        };
        var proof = await CodeTestProof.Prove(new() { Root = project, SettingsRoot = settings, StartSnapshot = start.Id, Run = watched }, CancellationToken.None);
        check(folders.Count >= 2 && Path.GetFullPath(folders[0]) == Path.GetFullPath(project) && folders.Skip(1).Any(f => f.Contains(Path.Combine(".mason-sandbox", "test-proof-"), StringComparison.OrdinalIgnoreCase)),
            "the before run happens in a temporary Git worktree, never in the user's files: " + string.Join(" | ", folders));
        check(proof != null && proof.Tests.Count == 1 && proof.Tests.Any(t => t.Id.EndsWith("test_total") && t.Verdict == TestVerdicts.Proven && t.Before == "failed") &&
              proof.Suites.Single().StillPassing == 1 && !proof.Blocking.Any(),
            "a fix with a new test is proven: the test failed on the original code and passes now: " +
            (proof == null ? "no proof" : string.Join("; ", proof.Tests.Select(t => t.Id + "=" + t.Verdict)) + " · " + proof.Suites.Single().Problem + proof.Suites.Single().BeforeProblem));
        check(File.ReadAllText(Path.Combine(project, "calc.py")) == Calc("return sum(xs)") && File.ReadAllText(Path.Combine(project, "test_calc.py")) == newTests &&
              !Directory.EnumerateFileSystemEntries(Path.Combine(project, ".mason-sandbox")).Any(),
            "the change is back in place after the proof, and its scratch folder is gone");

        // 2. A change that breaks a passing test is a break, confirmed by one more run.
        start = CodeSnapshots.Capture(settings, project);
        File.WriteAllText(Path.Combine(project, "calc.py"), Calc("return sum(xs) * 2"));
        runs = 0;
        proof = await CodeTestProof.Prove(new() { Root = project, SettingsRoot = settings, StartSnapshot = start.Id, Run = run }, CancellationToken.None);
        check(proof != null && proof.Blocking.Any(t => t.Id.EndsWith("test_total") && t.Verdict == TestVerdicts.Broke) && runs == 3 &&
              CodeTestProof.Handback(proof)!.Contains("passed before your change and fails now"),
            "a change that breaks a passing test blocks, after one confirming run: " + (proof == null ? "" : string.Join("; ", proof.Tests.Select(t => t.Id + "=" + t.Verdict))) + $" ({runs} runs)");

        // 3. Stopped while the original code is back: the change is restored anyway.
        start = CodeSnapshots.Capture(settings, project);
        File.WriteAllText(Path.Combine(project, "calc.py"), Calc("return sum(xs) + 0"));
        using var stop = new CancellationTokenSource();
        int calls = 0;
        Func<string, string, TimeSpan, CancellationToken, Task<TestCommandResult>> stopping = async (line, folder, limit, ct) =>
        {
            if (++calls == 2) { stop.Cancel(); ct.ThrowIfCancellationRequested(); }
            return await run(line, folder, limit, ct);
        };
        bool stopped = false;
        try { await CodeTestProof.Prove(new() { Root = project, SettingsRoot = settings, StartSnapshot = start.Id, Run = stopping }, stop.Token); }
        catch (OperationCanceledException) { stopped = true; }
        check(stopped && File.ReadAllText(Path.Combine(project, "calc.py")) == Calc("return sum(xs) + 0"), "stopping during the run on the original code still puts the change back");

        // 4. A crash while the original code is back: the next run's recovery puts the change back.
        var after = CodeSnapshots.Capture(settings, project);
        File.WriteAllText(Path.Combine(project, "calc.py"), Calc("return 42"));
        var journal = Path.Combine(settings, "test-proof", CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)).ToLowerInvariant()))[..24] + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        File.WriteAllText(journal, JsonSerializer.Serialize(new { After = after.Id, From = start.Id }));
        var conflicts = CodeTestProof.Recover(settings, project);
        check(File.ReadAllText(Path.Combine(project, "calc.py")) == Calc("return 42") && conflicts.Single() == "calc.py" && !File.Exists(journal),
            "recovery never overwrites a file that changed since Mason left it, and says which: " + string.Join(", ", conflicts));
        File.WriteAllText(Path.Combine(project, "calc.py"), Calc("return sum(xs) * 2"));
        File.WriteAllText(journal, JsonSerializer.Serialize(new { After = after.Id, From = start.Id }));
        CodeTestProof.Recover(settings, project);
        check(File.ReadAllText(Path.Combine(project, "calc.py")) == Calc("return sum(xs) + 0") && !File.Exists(journal),
            "after a crash with the original code in place, recovery puts the change back");

        // 5. Only tests changed: nothing to compare, the tests just run.
        start = CodeSnapshots.Capture(settings, project);
        File.WriteAllText(Path.Combine(project, "test_calc.py"), oldTests + "\n    def test_empty(self):\n        self.assertEqual(total([]), 0)\n");
        runs = 0;
        proof = await CodeTestProof.Prove(new() { Root = project, SettingsRoot = settings, StartSnapshot = start.Id, Run = run }, CancellationToken.None);
        check(proof is { OnlyTestsChanged: true } && runs == 1 && proof.Suites.Single().StillPassing == 2, "when only tests changed they run once, with nothing to compare");

        // A test program that stops with an error and prints nothing (one that can't start, say) is a problem with a reason.
        start = CodeSnapshots.Capture(settings, project);
        File.WriteAllText(Path.Combine(project, "calc.py"), Calc("return sum(xs) + 1"));
        proof = await CodeTestProof.Prove(new() { Root = project, SettingsRoot = settings, StartSnapshot = start.Id,
            Run = (_, _, _, _) => Task.FromResult(new TestCommandResult(-1073741562, "", false, false)) }, CancellationToken.None);
        check(proof != null && proof.Suites.Single().Problem == "it stopped without printing anything" && proof.Tests.Count == 0,
            "a test run that stops without printing anything says so instead of reading as no checks: " + proof?.Suites.FirstOrDefault()?.Problem);

        await Engine(root, check);
    }

    sealed class Steps(Func<IReadOnlyList<CodeMessage>, CodeAction>[] steps) : ICodeModel
    {
        int index;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation)
            => Task.FromResult(index < steps.Length ? steps[index++](messages) : new CodeAction("Finished.", null, default));
    }

    /// <summary>Whole runs in Auto: the proof runs in the workspace sandbox when the model finishes, a break goes back to
    /// the model, and the request records the proof.</summary>
    static async Task Engine(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "test-proof-engine-" + Guid.NewGuid().ToString("N")[..8]);
        var project = Directory.CreateDirectory(Path.Combine(area, "calc")).FullName;
        File.WriteAllText(Path.Combine(project, "calc.py"), "def total(xs):\n    return sum(xs) - 1\n");
        const string tests = "import unittest\nfrom calc import total\n\nclass CalcTest(unittest.TestCase):\n    def test_type(self):\n        self.assertIsInstance(total([1]), int)\n";
        File.WriteAllText(Path.Combine(project, "test_calc.py"), tests);
        // agent-loop.md §2: the before run is in a temporary Git worktree, and Prove changes with tests is turned on below.
        var git = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        foreach (var args in new[] { "init -q", "config user.name Check", "config user.email check@localhost", "config commit.gpgsign false", "add -A", "commit -qm start" })
            await CodeCommand.Run(git, ["/d", "/s", "/c", "git " + args], project, default, null, null, TimeSpan.FromSeconds(60));
        using var store = new CodeStore(Path.Combine(area, "state"));
        static CodeAction Tool(string name, object arguments) => new("Fixture action.", name, JsonSerializer.SerializeToElement(arguments));
        static CodeAction Done() => new("Finished.", null, default);
        CodeAction Replace(string path, string content) => Tool("replace_file", new
        {
            path, content, expected_sha256 = CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(Path.Combine(project, path))))
        });

        // The proof in Auto runs sandboxed programs; see MASON_SKIP_SANDBOX_CHECKS in Program.cs.
        if (Environment.GetEnvironmentVariable("MASON_SKIP_SANDBOX_CHECKS") == "1") { Console.WriteLine("NOTE the proof in the Auto sandbox was skipped (MASON_SKIP_SANDBOX_CHECKS=1)"); return; }
        var fixing = store.New(project); fixing.Mode = "build"; fixing.Permission = CodePermission.Auto;
        await new CodeEngine(store, new Steps([
            _ => Replace("calc.py", "def total(xs):\n    return sum(xs)\n"),
            _ => Replace("test_calc.py", tests + "\n    def test_total(self):\n        self.assertEqual(total([1, 2]), 3)\n"),
            _ => Done()]), (_, _) => throw new Exception("Unexpected approval"), () => { }) { ProveChanges = true }.Run(fixing, "Fix total so it adds the numbers, with a test.", default);
        var request = fixing.Turns.First(t => t.Role == "user");
        var receipt = fixing.Activities.LastOrDefault(a => a.Tool == "test_proof");
        check(request.TestProof is { } p && p.Tests.Any(t => t.Id.EndsWith("test_total") && t.Verdict == TestVerdicts.Proven) && receipt?.State == "Completed",
            "in Auto the proof runs in the workspace sandbox when the model finishes, and the request records it: " + fixing.State + " · " + fixing.Detail + " · " + receipt?.Result + " · raw: " + request.TestProof?.Suites.FirstOrDefault()?.Problem
            + " · before: " + request.TestProof?.Suites.FirstOrDefault()?.BeforeProblem
            + " · tests: " + string.Join("; ", request.TestProof?.Tests.Select(t => t.Id + "=" + t.Verdict + "/" + t.Before) ?? [])
            + " · steps: " + string.Join(" | ", fixing.Activities.Select(a => a.Tool + ":" + a.State + ":" + (a.Result.Length > 160 ? a.Result[..160] : a.Result))));

        var breaking = store.New(project); breaking.Mode = "build"; breaking.Permission = CodePermission.Auto;
        string? handback = null;
        await new CodeEngine(store, new Steps([
            _ => Replace("calc.py", "def total(xs):\n    return sum(xs) * 2\n"),
            _ => Done(),
            messages => { handback = CodeProtocol.LastSaved(messages)!.Content; return Replace("calc.py", "def total(xs):\n    return sum(xs) + 0\n"); },
            _ => Done()]), (_, _) => throw new Exception("Unexpected approval"), () => { }) { ProveChanges = true }.Run(breaking, "Make total faster.", default);
        var second = breaking.Turns.First(t => t.Role == "user");
        check(handback != null && handback.Contains("test_total") && handback.Contains("passed before your change and fails now") &&
              breaking.Caught.Any(c => c.Kind == CodeCaught.Regression) && second.TestProof is { } q && !q.Blocking.Any(),
            "a change that breaks a passing test goes back to the model, and its repair is checked again: " + breaking.State + " · " + breaking.Detail);
    }
}
