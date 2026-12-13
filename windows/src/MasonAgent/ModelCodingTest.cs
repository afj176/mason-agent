using System.Diagnostics;
using Mason.Code;

namespace Mason;

/// <summary>
/// Mason's coding test (shared/model-test, the same on every platform): a tiny chores page with three bugs and a
/// one-paragraph request. Mason copies the project, without the scenarios that score it, to a temp folder, sends the
/// request as a normal Build request in Auto with the normal agent loop, then scores the page against the fixture's four
/// scenarios in a real browser. The score is that measurement, not the model's opinion, and goes into
/// model-records.json at models[key].jobs.test.
/// </summary>
public static class ModelCodingTest
{
    public const int Scenarios = 4;
    /// <summary>The project the model works on, embedded from shared/model-test.</summary>
    public static readonly string[] Files = ["index.html", "app.js", "style.css", "request.txt"];
    /// <summary>The fixture's scenarios. They stay embedded and are never copied into the project.</summary>
    const string ScenariosFile = "mason.acceptance.json";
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

    /// <summary>Scores the folder against the fixture's scenarios; returns how many hold.</summary>
    public static Task<int> Verify(string folder, CancellationToken ct) => ModelTestScorer.Passing(folder, ModelTestScorer.Parse(Read(ScenariosFile)), ct);

    /// <summary>The score of one run: finished when every scenario passes after a run that ended on its own; tool calls
    /// right and wrong (the model's own calls) and fixed (calls Mason repaired: malformed replies, recovered calls,
    /// corrected paths, re-reads of changed files); the speed the server reported.</summary>
    public static TestRecord Score(CodeSession session, int firstActivity, TimeSpan elapsed, int passing, bool stoppedByLimit, DateTimeOffset at)
    {
        var run = ModelRecords.FromRun(session, firstActivity);
        int right = run.Tools.Values.Sum(t => t.Ok), wrong = run.Tools.Values.Sum(t => t.Failed);
        wrong += session.Activities.Skip(firstActivity).Count(a => a.State is "Denied" or "Skipped" && ModelRecords.Family(a.Tool) != null);
        int repaired = session.Caught.Count(c => c.Kind is CodeCaught.Format or CodeCaught.RecoveredCall or CodeCaught.PathFix or CodeCaught.StaleEdit);
        return new TestRecord
        {
            Revision = TestRecord.CurrentRevision, Runs = 1, Finished = elapsed >= TimeSpan.Zero && !stoppedByLimit && elapsed < Limit && session.State == "Completed" && session.Turns.Count > 0 && passing == Scenarios, Seconds = Math.Round(elapsed.TotalSeconds, 1),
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
                clock.Stop();
                timedOut |= limit.IsCancellationRequested;
                ct.ThrowIfCancellationRequested();
                progress?.Invoke("Scoring the page in a browser");
                var failed = new List<string>();
                int passing = await ModelTestScorer.Passing(folder, ModelTestScorer.Parse(Read(ScenariosFile)), ct, failed);
                result = Score(session, 0, clock.Elapsed, passing, timedOut, DateTimeOffset.UtcNow);
                result.FailedScenarios = failed.ToArray();
            }
            ct.ThrowIfCancellationRequested();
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
