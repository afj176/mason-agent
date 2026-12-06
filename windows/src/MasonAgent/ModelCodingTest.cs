using System.Diagnostics;
using Mason.Code;

namespace Mason;

/// <summary>
/// Mason's coding test (shared/model-test, the same on every platform): a tiny chores page with three bugs and a
/// one-paragraph request. Mason copies it to a temp folder, sends the request as a normal Build request in Auto with
/// the normal agent loop, then runs the four scenarios of the fixture's mason.acceptance.json in a real browser. The
/// score is Mason's own checks, not the model's opinion, and goes into model-records.json at models[key].jobs.test.
/// </summary>
public static class ModelCodingTest
{
    public const int Scenarios = 4;
    /// <summary>The fixture's files, embedded from shared/model-test (README.md is not part of the copy).</summary>
    public static readonly string[] Files = ["index.html", "app.js", "style.css", "mason.acceptance.json", "request.txt"];
    /// <summary>A test that has not finished by then is stopped and scored as it stands.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(20);

    public static string Read(string name)
    {
        using var stream = typeof(ModelCodingTest).Assembly.GetManifestResourceStream("Mason.ModelTest." + name) ?? throw new FileNotFoundException("The coding test fixture is missing from this build.", name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
    public static string Request => Read("request.txt").Trim();

    /// <summary>Copies the fixture into a new folder under <paramref name="parent"/> and returns it.</summary>
    public static string Prepare(string parent)
    {
        var folder = Path.Combine(Path.GetFullPath(parent), "mason-model-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        foreach (var file in Files) File.WriteAllText(Path.Combine(folder, file), Read(file));
        return folder;
    }

    /// <summary>The fixture's four scenarios as browser checks, read from the embedded copy so an edit the model made to
    /// the project's mason.acceptance.json can't change its own score.</summary>
    public static CodeAcceptancePlan Plan(CodeWorkspace scope)
    {
        var contract = BrowserContract.Parse(scope, Read(BrowserContract.Filename));
        return new CodeAcceptancePlan
        {
            Request = Request, Units = contract.Scenarios.Select(s => s.Requirement).ToArray(),
            Checks = contract.Scenarios.Select((s, i) => new AcceptanceCheck(i + 1, s.Requirement, "browser_flow", s.Page, s.Id, "All scenario assertions pass") { Steps = s.Steps, FromContract = true }).ToList()
        };
    }

    /// <summary>Runs the four scenarios against the folder; returns how many pass.</summary>
    public static async Task<int> Verify(string folder, CancellationToken ct)
    {
        var scope = new CodeWorkspace(folder);
        var plan = Plan(scope);
        await CodeAcceptance.Verify(plan, scope, CodePermission.Auto, ct, browserApproved: true);
        return plan.Results.Count(r => r.Passed);
    }

    /// <summary>The score of one run: finished when every scenario passes after a run that ended on its own; tool calls
    /// right and wrong (the model's own calls) and fixed (calls Mason repaired: malformed replies, recovered calls,
    /// corrected paths, re-reads of changed files); the speed the server reported.</summary>
    public static TestRecord Score(CodeSession session, int firstActivity, TimeSpan elapsed, int passing, bool stoppedByLimit, DateTimeOffset at)
    {
        var run = ModelRecords.FromRun(session, firstActivity);
        int right = run.Tools.Values.Sum(t => t.Ok), wrong = run.Tools.Values.Sum(t => t.Failed);
        int repaired = session.Caught.Count(c => c.Kind is CodeCaught.Format or CodeCaught.RecoveredCall or CodeCaught.PathFix or CodeCaught.StaleEdit);
        return new TestRecord
        {
            Runs = 1, Finished = !stoppedByLimit && session.Turns.Count > 0 && passing == Scenarios, Seconds = Math.Round(elapsed.TotalSeconds, 1),
            ToolsRight = right, ToolsWrong = wrong, ToolsFixed = repaired, Passing = Math.Clamp(passing, 0, Scenarios), Of = Scenarios,
            TokensPerSecond = CodeRunStrip.TokensPerSecond(session), At = at
        };
    }

    /// <summary>
    /// Runs the test with <paramref name="model"/> in a fresh temp copy and records the result under <paramref name="key"/>.
    /// Everything it creates (the copy and its session journal) is under one new temp folder, removed afterwards.
    /// </summary>
    public static async Task<TestRecord> Run(ICodeModel model, string dataRoot, string key, string name, Action<string>? progress, CancellationToken ct)
    {
        var area = Path.Combine(Path.GetTempPath(), "MasonModelTest", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(area);
        try
        {
            var folder = Prepare(area);
            progress?.Invoke("Copied the sample project");
            TestRecord result;
            using (var store = new CodeStore(Path.Combine(area, "journal"), dataRoot))
            {
                var session = store.New(folder);
                session.Mode = "build"; session.Permission = CodePermission.Auto; store.Save(session);
                int steps = 0;
                var engine = new CodeEngine(store, model, (_, _) => Task.FromResult(false), () =>
                {
                    int now = session.Activities.Count;
                    if (now != steps) { steps = now; progress?.Invoke($"Working · {now} {(now == 1 ? "step" : "steps")}"); }
                });
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(Limit);
                var clock = Stopwatch.StartNew(); bool timedOut = false;
                try { await engine.Run(session, Request, limit.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { timedOut = true; }
                catch (Exception e) when (e is not OperationCanceledException) { session.Detail = e.Message; }
                clock.Stop();
                ct.ThrowIfCancellationRequested();
                progress?.Invoke("Running the four checks in a browser");
                int passing = await Verify(folder, ct);
                result = Score(session, 0, clock.Elapsed, passing, timedOut, DateTimeOffset.UtcNow);
            }
            var saved = ModelRecords.RecordTest(dataRoot, key, name, result);
            return saved.Jobs.Test!;
        }
        finally { Remove(area); }
    }

    /// <summary>Deletes a folder this test created under the temp MasonModelTest folder, and nothing else.</summary>
    static void Remove(string area)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "MasonModelTest")) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(area);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length <= root.Length) return;
        try { Directory.Delete(full, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
