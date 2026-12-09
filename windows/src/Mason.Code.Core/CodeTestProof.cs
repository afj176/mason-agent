using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>What one test showed (docs/design/test-proof.md §3). <see cref="Before"/> is "failed", "missing" or "".</summary>
public sealed record ProofTest(string Suite, string Id, string Verdict, string Message, string? File)
{
    public string Before { get; init; } = "";
}

/// <summary>One suite's runs. <see cref="Problem"/> says why the after run could not be used; <see cref="BeforeProblem"/> why
/// the before run could not.</summary>
public sealed record ProofSuite(string Key, string Name, string Folder, string Command, string Reader)
{
    public bool ComparedBefore { get; init; }
    public int StillPassing { get; init; }
    public int Uncompared { get; init; }
    public string Problem { get; init; } = "";
    public string BeforeProblem { get; init; } = "";
}

public sealed class TestProofResult
{
    public List<ProofSuite> Suites { get; set; } = [];
    public List<ProofTest> Tests { get; set; } = [];
    /// <summary>Files someone changed while Mason had the original code back; they were left as they were.</summary>
    public List<string> Conflicts { get; set; } = [];
    public bool OnlyTestsChanged { get; set; }

    public IEnumerable<ProofTest> Blocking => Tests.Where(t => t.Verdict is TestVerdicts.Broke or TestVerdicts.Fails);
    public int Proven => Tests.Count(t => t.Verdict == TestVerdicts.Proven);
}

public static class TestVerdicts
{
    public const string Proven = "proven", New = "new", DoesntProve = "doesnt-prove", Broke = "broke", Fails = "fails",
        AlreadyFailing = "already-failing", Flaky = "flaky";
}

/// <summary>A test command's result, as the proof needs it.</summary>
public sealed record TestCommandResult(int ExitCode, string Output, bool TimedOut = false, bool Truncated = false);

/// <summary>One run of one suite: the per-test results, or why it could not be used.</summary>
public sealed record TestRun(bool Usable, string Problem, List<TestOutcome> Results, int ExitCode)
{
    public TestOutcome? this[string id] => Results.FirstOrDefault(r => r.Id == id);
}

public sealed class TestProofContext
{
    public required string Root { get; init; }
    public required string SettingsRoot { get; init; }
    public required Guid StartSnapshot { get; init; }
    /// <summary>Runs a command line from a folder through a shell, within a time limit.</summary>
    public required Func<string, string, TimeSpan, CancellationToken, Task<TestCommandResult>> Run { get; init; }
    /// <summary>Runs one of the project's workflows by name (the verify workflow).</summary>
    public Func<string, CancellationToken, Task<TestCommandResult>>? Workflow { get; init; }
    public Func<string, bool>? HasWorkflow { get; init; }
    public TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Call programs from the PATH by name: the Windows Auto sandbox puts its own copies of runtimes on its PATH.</summary>
    public bool ProgramsByName { get; init; }
    /// <summary>Told before each run, for the status line: "Running pytest on the code before the change".</summary>
    public Action<string>? Progress { get; init; }
}

/// <summary>
/// The before-and-after test proof (docs/design/test-proof.md). Runs the project's own test suites after the change and,
/// when source files changed, on the original source with the current tests, then compares them test by test.
/// </summary>
public static class CodeTestProof
{
    const string ScratchPrefix = "test-proof-";

    static string Journal(string settingsRoot, string root) => Path.Combine(settingsRoot, "test-proof",
        CodeProtocol.Hash(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToLowerInvariant()))[..24] + ".json");

    /// <summary>The journal of a swap: restoring from <see cref="From"/> to <see cref="After"/> puts the change back.</summary>
    sealed record Swap(Guid After, Guid From);

    /// <summary>Puts a change back if Mason stopped while the original code was in place. Returns files it could not
    /// restore because they changed meanwhile.</summary>
    public static string[] Recover(string settingsRoot, string root)
    {
        var path = Journal(settingsRoot, root);
        if (!File.Exists(path)) return [];
        Swap? swap = null;
        try { swap = JsonSerializer.Deserialize<Swap>(File.ReadAllText(path)); } catch (JsonException) { }
        string[] conflicts = [];
        if (swap != null) conflicts = CodeSnapshots.Restore(settingsRoot, root, swap.From, swap.After).Conflicts;
        File.Delete(path);
        return conflicts;
    }

    public static async Task<TestProofResult?> Prove(TestProofContext c, CancellationToken ct)
    {
        Recover(c.SettingsRoot, c.Root);
        var start = CodeSnapshots.Read(c.SettingsRoot, c.Root, c.StartSnapshot);
        if (start == null) return null;
        var after = CodeSnapshots.Capture(c.SettingsRoot, c.Root, ct);
        var startFiles = start.Files.ToDictionary(f => f.Path, f => f.Hash, StringComparer.OrdinalIgnoreCase);
        var afterFiles = after.Files.ToDictionary(f => f.Path, f => f.Hash, StringComparer.OrdinalIgnoreCase);
        var changed = startFiles.Keys.Union(afterFiles.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(p => startFiles.GetValueOrDefault(p) != afterFiles.GetValueOrDefault(p)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (changed.Count == 0) return null;
        var suites = CodeTestFrameworks.Detect(c.Root, changed, c.HasWorkflow);
        if (suites.Count == 0) return null;

        bool IsTest(string path) => suites.Any(s => CodeTestFrameworks.IsTestFile(s, c.Root, path));
        var testFiles = changed.Where(IsTest).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourceFiles = changed.Where(p => !testFiles.Contains(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new TestProofResult { OnlyTestsChanged = sourceFiles.Count == 0 };

        var scratch = Path.Combine(c.Root, CodeWorkspace.SandboxFolder, ScratchPrefix + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(scratch);
        try
        {
            var afterRuns = new Dictionary<TestSuite, TestRun>();
            foreach (var suite in suites)
            {
                c.Progress?.Invoke($"Running {suite.Framework.Name} on your change");
                afterRuns[suite] = await RunSuite(c, suite, Path.Combine(scratch, "after-" + suite.Framework.Key), ct);
            }

            // agent-loop.md §2: the "before" run happens in a temporary Git worktree, never in the user's files. Without Git
            // there is no before run; the after run still reports what fails.
            var beforeRuns = new Dictionary<TestSuite, TestRun>();
            bool comparedBefore = false;
            if (sourceFiles.Count > 0 && afterRuns.Values.Any(r => r.Usable))
            {
                var scope = new CodeWorkspace(c.Root);
                var tree = Path.Combine(scratch, "before");
                bool made = false;
                try
                {
                    c.Progress?.Invoke("Making a temporary copy of the code before your change");
                    try { await CodeExperiment.Git(scope, ["worktree", "add", "--detach", "-q", tree, "HEAD"], ct, snapshotIdentity: false); made = true; }
                    catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { made = false; }
                    if (made)
                    {
                        var original = start.Files.ToDictionary(f => f.Path, f => f.Hash, StringComparer.OrdinalIgnoreCase);
                        void Put(string path, byte[]? data)
                        {
                            var full = Path.GetFullPath(Path.Combine(tree, path));
                            if (data == null) { if (File.Exists(full)) File.Delete(full); return; }
                            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                            File.WriteAllBytes(full, data);
                        }
                        // The request's starting state: HEAD plus what already differed from it (the user's own edits, as
                        // they are now and were at the start), then the start version of each source file the request changed.
                        var dirty = (await CodeGit.FullStatus(c.Root, ct)).Files.Select(f => f.Path).Where(p => !changed.Contains(p, StringComparer.OrdinalIgnoreCase));
                        foreach (var path in dirty)
                            if (afterFiles.TryGetValue(path, out var now)) Put(path, CodeSnapshots.Content(c.SettingsRoot, c.Root, now));
                        foreach (var path in sourceFiles) Put(path, original.TryGetValue(path, out var hash) ? CodeSnapshots.Content(c.SettingsRoot, c.Root, hash) : null);
                        // The current tests, so a new test runs against the old code.
                        foreach (var path in testFiles) Put(path, afterFiles.TryGetValue(path, out var hash) ? CodeSnapshots.Content(c.SettingsRoot, c.Root, hash) : null);
                        comparedBefore = true;
                        foreach (var suite in suites.Where(s => afterRuns[s].Usable))
                        {
                            if (suite.Program.StartsWith("workflow:", StringComparison.Ordinal)) { beforeRuns[suite] = new(false, "the project's workflow runs only in the project folder", [], -1); continue; }
                            var there = suite with
                            {
                                Folder = Path.GetFullPath(Path.Combine(tree, suite.Relative)),
                                // A build folder inside the project moves with it; a program inside the project (node_modules)
                                // is not in a fresh worktree, so the project's own is used.
                                BuildDir = suite.BuildDir is { } build && Under(build, c.Root) ? Path.Combine(tree, Path.GetRelativePath(c.Root, build)) : suite.BuildDir
                            };
                            c.Progress?.Invoke($"Running {suite.Framework.Name} on the code before your change");
                            beforeRuns[suite] = await RunSuite(c, there, Path.Combine(scratch, "before-" + suite.Framework.Key), ct);
                        }
                    }
                }
                finally
                {
                    if (made)
                    {
                        try { await CodeExperiment.Git(scope, ["worktree", "remove", "--force", tree], CancellationToken.None, snapshotIdentity: false); }
                        catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException) { }
                        try { if (Directory.Exists(tree)) Directory.Delete(tree, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                        try { await CodeExperiment.Git(scope, ["worktree", "prune"], CancellationToken.None, snapshotIdentity: false); }
                        catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException) { }
                    }
                }
            }

            // A test that passed before and fails now is run once more, so a flaky one is not taken for a break.
            var confirmRuns = new Dictionary<TestSuite, TestRun>();
            foreach (var suite in suites)
            {
                if (!beforeRuns.TryGetValue(suite, out var b) || !b.Usable) continue;
                var a = afterRuns[suite];
                if (!a.Results.Any(t => t.Outcome == "failed" && b[t.Id]?.Outcome == "passed")) continue;
                c.Progress?.Invoke($"Running {suite.Framework.Name} again to confirm a failure");
                confirmRuns[suite] = await RunSuite(c, suite, Path.Combine(scratch, "confirm-" + suite.Framework.Key), ct);
            }

            var records = CodeTestRecords.Load(c.SettingsRoot, c.Root);
            foreach (var suite in suites)
            {
                string fpAfter = Fingerprint(after, suite, c.Root);
                records.Add(suite.Framework.Key, afterRuns[suite], fpAfter);
                if (beforeRuns.TryGetValue(suite, out var b) && comparedBefore) records.Add(suite.Framework.Key, b, Fingerprint(start, suite, c.Root));
                if (confirmRuns.TryGetValue(suite, out var again)) records.Add(suite.Framework.Key, again, fpAfter);
            }
            records.Save();

            foreach (var suite in suites)
            {
                var (tests, still, uncompared) = Judge(suite, afterRuns[suite], beforeRuns.GetValueOrDefault(suite), confirmRuns.GetValueOrDefault(suite),
                    testFiles, sourceFiles, c.Root, id => records.IsFlaky(suite.Framework.Key, id), t => IsNew(c, suite, start, testFiles, t));
                result.Tests.AddRange(tests);
                var before = beforeRuns.GetValueOrDefault(suite);
                result.Suites.Add(new(suite.Framework.Key, suite.Framework.Name, suite.Relative, Command(suite, "{report}", "{reportDir}"), suite.Framework.Reader)
                {
                    ComparedBefore = before?.Usable == true,
                    StillPassing = still,
                    Uncompared = uncompared,
                    Problem = afterRuns[suite].Usable ? "" : afterRuns[suite].Problem,
                    BeforeProblem = before is { Usable: false } ? before.Problem : ""
                });
            }
            return result;
        }
        finally
        {
            try { Directory.Delete(scratch, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static bool Under(string path, string root) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>A hash of the suite folder's files as a snapshot recorded them: the same code gives the same fingerprint.</summary>
    public static string Fingerprint(WorkspaceSnapshot snapshot, TestSuite suite, string root)
    {
        string prefix = suite.Relative.Length == 0 ? "" : suite.Relative.TrimEnd('/') + "/";
        var sb = new StringBuilder();
        foreach (var file in snapshot.Files.Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Path, StringComparer.Ordinal))
            sb.Append(file.Path).Append('\0').Append(file.Hash).Append('\n');
        return CodeProtocol.Hash(Encoding.UTF8.GetBytes(sb.ToString()))[..24];
    }

    static string Quote(string path) => path.Contains(' ') ? "\"" + path + "\"" : path;

    public static string Command(TestSuite suite, string report, string reportDir, bool byName = false) => suite.Framework.Command
        .Replace("{program}", byName && suite.OnPath ? ByName(suite.Program) : suite.Program).Replace("{report}", report).Replace("{reportDir}", reportDir)
        .Replace("{buildDir}", suite.BuildDir == null ? "" : Quote(suite.BuildDir));

    /// <summary>"C:\Python314\python.exe" becomes "python"; a following " exec rspec" is kept.</summary>
    static string ByName(string program)
    {
        string first, rest;
        if (program.StartsWith('"')) { int end = program.IndexOf('"', 1); first = program[1..end]; rest = program[(end + 1)..]; }
        else { int space = program.IndexOf(' '); first = space < 0 ? program : program[..space]; rest = space < 0 ? "" : program[space..]; }
        var name = Path.GetFileNameWithoutExtension(first);
        // The sandbox's copy of Python answers to "python", whatever version-named launcher was found on the host.
        if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^python3(\.\d+)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) name = "python";
        return name + rest;
    }

    static async Task<TestRun> RunSuite(TestProofContext c, TestSuite suite, string folder, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var reportDir = Path.Combine(folder, "reports");
        Directory.CreateDirectory(reportDir);
        var report = Path.Combine(folder, "report.xml");
        var started = DateTime.UtcNow.AddSeconds(-2);
        TestCommandResult run;
        if (suite.Program.StartsWith("workflow:", StringComparison.Ordinal))
        {
            if (c.Workflow == null) return new(false, "The project's workflows can't run here.", [], -1);
            run = await c.Workflow(suite.Program["workflow:".Length..], ct);
        }
        else run = await c.Run(Command(suite, Quote(report), Quote(reportDir), c.ProgramsByName), suite.Folder, c.Limit, ct);
        if (run.TimedOut) return new(false, $"timed out after {c.Limit.TotalMinutes:0} minutes", [], run.ExitCode);
        if (run.ExitCode is 127 or 9009) return new(false, LastLine(run.Output) is { Length: > 0 } said ? said : "its program didn't start", [], run.ExitCode);

        var framework = suite.Framework;
        if (framework.Reader == "exit")
            return new(true, "", [new TestOutcome("", run.ExitCode == 0 ? "passed" : "failed", run.ExitCode == 0 ? "" : Tail(run.Output), null)], run.ExitCode);

        var documents = new List<string>();
        if (framework.Report == "stdout") documents.Add(run.Output);
        else
        {
            var pattern = framework.Report.Replace("{report}", report).Replace("{reportDir}", reportDir).Replace("{buildDir}", suite.BuildDir ?? "");
            IEnumerable<string> files = Path.IsPathFullyQualified(pattern) && !pattern.Contains('*')
                ? (File.Exists(pattern) ? [pattern] : [])
                : Path.IsPathFullyQualified(pattern)
                    ? CodeTestFrameworks.Glob(Root(pattern), pattern[Root(pattern).Length..].TrimStart('/', '\\').Replace('\\', '/'))
                    : CodeTestFrameworks.Glob(suite.Folder, pattern);
            foreach (var file in files.Take(2000))
            {
                try { if (File.GetLastWriteTimeUtc(file) >= started && new FileInfo(file).Length <= 64L << 20) documents.Add(File.ReadAllText(file)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        var results = CodeTestReports.Read(framework.Reader, documents)
            .Select(r => r.File == null ? r with { File = GuessFile(suite, r.Id) } : r).ToList();
        // A run that stops with an error and prints nothing still says so, never an empty reason that reads as "no checks".
        string reason = LastLine(run.Output) is { Length: > 0 } line ? line : "it stopped without printing anything";        if (results.Count == 0 && run.ExitCode != 0)
            return new(false, documents.Count == 0 && framework.Report != "stdout" ? "it wrote no results · " + reason : reason, [], run.ExitCode);
        if (results.Count > 0 && run.ExitCode != 0 && !results.Any(r => r.Outcome == "failed"))
            return new(false, reason, [], run.ExitCode);
        return new(true, "", results, run.ExitCode);
    }

    /// <summary>A test is new with the change when its file is new, or its name is not in the file's original version.</summary>
    static bool IsNew(TestProofContext c, TestSuite suite, WorkspaceSnapshot start, ISet<string> testFiles, TestOutcome test)
    {
        var file = RootRelative(c.Root, suite, test.File);
        if (file == null || testFiles.FirstOrDefault(p => p.Equals(file, StringComparison.OrdinalIgnoreCase)) is not { } changed) return false;
        var original = start.Files.FirstOrDefault(f => f.Path.Equals(changed, StringComparison.OrdinalIgnoreCase));
        if (original == null) return true;
        string text;
        try { text = Encoding.UTF8.GetString(CodeSnapshots.Content(c.SettingsRoot, c.Root, original.Hash)); }
        catch (Exception e) when (e is IOException or InvalidDataException) { return false; }
        return !Mentions(text, test.Id);
    }

    /// <summary>Whether source text names a test: its last name part ("test_total"), or for a sentence-like id ("cart adds an
    /// item") its last words as they appear in the test's title.</summary>
    public static bool Mentions(string text, string id)
    {
        if (id.Length == 0) return true;
        if (!id.Contains(' ')) return text.Contains(ShortName(id), StringComparison.Ordinal);
        var words = id.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int k = words.Length; k >= Math.Min(2, words.Length); k--)
            if (text.Contains(string.Join(' ', words[^k..]), StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>A test's file as a path relative to the project root, from an absolute path or one relative to its suite.</summary>
    static string? RootRelative(string root, TestSuite suite, string? file)
    {
        if (file == null) return null;
        var path = file.Replace('\\', '/');
        if (Path.IsPathFullyQualified(file)) return Path.GetRelativePath(root, file).Replace('\\', '/');
        return suite.Relative.Length > 0 && !path.StartsWith(suite.Relative + "/", StringComparison.OrdinalIgnoreCase) ? suite.Relative + "/" + path : path;
    }

    /// <summary>The fixed part of an absolute glob: the folder up to the first segment with a wildcard.</summary>
    static string Root(string pattern)
    {
        int star = pattern.IndexOf('*');
        return Path.GetDirectoryName(pattern[..star].TrimEnd('/', '\\') + Path.DirectorySeparatorChar + "x")!;
    }

    /// <summary>pytest's JUnit ids carry the module ("tests.test_calc.TestCalc.test_total"); the module's file is the test's file.</summary>
    static string? GuessFile(TestSuite suite, string id)
    {
        var parts = id.Split('.');
        for (int n = parts.Length - 1; n >= 1; n--)
        {
            var candidate = string.Join('/', parts.Take(n)) + ".py";
            if (File.Exists(Path.Combine(suite.Folder, candidate))) return candidate;
        }
        return null;
    }

    static string LastLine(string output)
    {
        var lines = output.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        var line = lines.LastOrDefault(l => l.Contains("rror") || l.Contains("not found") || l.Contains("not recognized") || l.Contains("No module")) ?? lines.LastOrDefault() ?? "";
        return line.Length > 160 ? line[..157] + "…" : line;
    }

    static string Tail(string output) => output.Length <= 1200 ? output.Trim() : "…" + output[^1200..].Trim();

    /// <summary>
    /// The verdicts for one suite (docs/design/test-proof.md §3). <paramref name="before"/> is null when only tests changed;
    /// <paramref name="confirm"/> is the repeated after run, when one happened.
    /// </summary>
    /// <param name="isNew">Whether a test is new with this change: its name is not in its file's original version.</param>
    public static (List<ProofTest> Tests, int StillPassing, int Uncompared) Judge(TestSuite suite, TestRun after, TestRun? before, TestRun? confirm,
        ISet<string> testFiles, ISet<string> sourceFiles, string root, Func<string, bool> flaky, Func<TestOutcome, bool> isNew)
    {
        var tests = new List<ProofTest>();
        int still = 0, uncompared = 0;
        if (!after.Usable) return (tests, 0, 0);
        string key = suite.Framework.Key;
        string? Changed(TestOutcome t, ISet<string> set) =>
            RootRelative(root, suite, t.File) is { } file ? set.FirstOrDefault(p => p.Equals(file, StringComparison.OrdinalIgnoreCase)) : null;
        foreach (var a in after.Results)
        {
            if (a.Outcome == "skipped") continue;
            bool isFlaky = flaky(a.Id);
            ProofTest Verdict(string verdict, string beforeOutcome = "") =>
                new(key, a.Id, isFlaky && verdict is TestVerdicts.Proven or TestVerdicts.Broke or TestVerdicts.Fails ? TestVerdicts.Flaky : verdict, a.Message, a.File) { Before = beforeOutcome };
            if (before == null)
            {
                if (a.Outcome == "passed") still++; else tests.Add(Verdict(TestVerdicts.Fails));
                continue;
            }
            if (!before.Usable)
            {
                if (a.Outcome == "passed") uncompared++; else tests.Add(Verdict(TestVerdicts.Fails));
                continue;
            }
            var b = before[a.Id];
            if (a.Outcome == "passed")
            {
                if (b?.Outcome == "failed") tests.Add(Verdict(TestVerdicts.Proven, "failed"));
                else if (b == null)
                {
                    // Missing before: a new test that needs the new code counts as failing before, as SWE-bench counts it.
                    // A test whose own file was put back did not exist then, so it proves nothing.
                    if (Changed(a, testFiles) != null) tests.Add(Verdict(TestVerdicts.Proven, "missing"));
                    else tests.Add(Verdict(TestVerdicts.New));
                }
                else if (b.Outcome == "passed" && isNew(a)) tests.Add(Verdict(TestVerdicts.DoesntProve));
                else still++;
            }
            else
            {
                if (b?.Outcome == "passed")
                {
                    var c = confirm?[a.Id];
                    tests.Add(c?.Outcome == "passed" ? new(key, a.Id, TestVerdicts.Flaky, a.Message, a.File) : Verdict(TestVerdicts.Broke, "passed"));
                }
                else if (b?.Outcome == "failed") tests.Add(Verdict(TestVerdicts.AlreadyFailing, "failed"));
                else tests.Add(Verdict(TestVerdicts.Fails));
            }
        }
        return (tests, still, uncompared);
    }

    /// <summary>The activity receipt: the same plain words as the card, as text.</summary>
    public static string Receipt(TestProofResult proof) => CodeCheckWords.Text(CodeCheckWords.Build(null, proof, "Completed", "", false), true);

    /// <summary>What the model is told when the proof sends the work back, or null when nothing blocks.</summary>
    public static string? Handback(TestProofResult proof)
    {
        var blocking = proof.Blocking.ToArray();
        if (blocking.Length == 0) return null;
        var sb = new StringBuilder("The project's tests do not pass yet. Fix the code (or the test, if the test is wrong), then finish to run them again.\n");
        foreach (var t in blocking.Take(8))
        {
            sb.Append("- ").Append(Display(t)).Append(t.Verdict == TestVerdicts.Broke ? ": it passed before your change and fails now." : ": it fails.");
            if (t.Message.Length > 0) sb.Append('\n').Append(Indent(t.Message.Length > 800 ? t.Message[..800] + "…" : t.Message));
            sb.Append('\n');
        }
        if (blocking.Length > 8) sb.Append($"…and {blocking.Length - 8} more.\n");
        return sb.ToString();
    }

    /// <summary>The once-per-request note for new or edited tests that pass with or without the change.</summary>
    public static string? WeakTests(TestProofResult proof)
    {
        var weak = proof.Tests.Where(t => t.Verdict == TestVerdicts.DoesntProve).Take(6).ToArray();
        if (weak.Length == 0) return null;
        var names = string.Join(", ", weak.Select(Display));
        return $"{names} {(weak.Length == 1 ? "passes" : "pass")} on the code before your change too, so {(weak.Length == 1 ? "it doesn't" : "they don't")} show the change works. " +
               "If a test is meant to prove the change, make it check the new behaviour. Otherwise, finish again.";
    }

    /// <summary>A test's short name for people: the last part of its id, or "The project's tests" for a whole suite.</summary>
    public static string Display(ProofTest t) => t.Id.Length == 0 ? "The project's tests" : "`" + ShortName(t.Id) + "`";

    public static string ShortName(string id)
    {
        var trimmed = id.TrimEnd();
        int cut = Math.Max(trimmed.LastIndexOf('.'), Math.Max(trimmed.LastIndexOf('/'), Math.Max(trimmed.LastIndexOf("::", StringComparison.Ordinal), trimmed.LastIndexOf('#'))));
        // Sentences (rspec, jest) read better whole.
        if (trimmed.Contains(' ')) return trimmed.Length > 80 ? trimmed[..77] + "…" : trimmed;
        var name = cut >= 0 && cut < trimmed.Length - 1 ? trimmed[(cut + 1)..].TrimStart(':') : trimmed;
        return name.Length > 80 ? name[..77] + "…" : name;
    }

    static string Indent(string text) => string.Join("\n", text.Replace("\r", "").Split('\n').Take(12).Select(l => "    " + l));
}
