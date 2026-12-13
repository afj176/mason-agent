using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Playwright;

namespace Mason.Code;

/// <summary>Scores Mason's model coding test (shared/model-test): the fixture's scenarios, each a page and the steps that
/// show one requirement holds, run in the isolated browser at phone and desktop width. Only the model test uses it.</summary>
public static class ModelTestScorer
{
    public sealed record Step(string Op, string Target = "", string Value = "");
    public sealed record Scenario(string Id, string Requirement, string Page, Step[] Steps);
    sealed record Fixture(int Version, Scenario[] Scenarios);

    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive=true, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow };
    static readonly int[] Widths = [390, 1280];

    /// <summary>Reads the fixture's scenarios file.</summary>
    public static Scenario[] Parse(string source)
    {
        var fixture = JsonSerializer.Deserialize<Fixture>(source,Json);
        if (fixture is not { Version: 1, Scenarios.Length: >0 and <=32 } || fixture.Scenarios.Any(s=>s is null || string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Page)) ||
            fixture.Scenarios.Select(s=>s.Id).Distinct().Count()!=fixture.Scenarios.Length)
            throw new InvalidDataException("The coding test's scenarios need version 1 and 1–32 uniquely named scenarios, each with a page.");
        foreach (var scenario in fixture.Scenarios) Validate(scenario.Steps);
        return fixture.Scenarios;
    }

    static void Validate(Step[]? steps)
    {
        if (steps is not { Length: >0 and <=24 }) throw new InvalidDataException("A scenario needs 1–24 steps.");
        foreach (var s in steps)
        {
            if (s is null || s.Target==null || s.Value==null || s.Target.Length>180 || s.Value.Length>300 ||
                s.Op is not ("count_distinct" or "fill" or "click" or "text" or "empty" or "reload"))
                throw new InvalidDataException("Unknown or oversized scenario step.");
            if(s.Op!="reload" && string.IsNullOrWhiteSpace(s.Target)) throw new InvalidDataException("A scenario step needs a target.");
            if(s.Op=="count_distinct" && !(int.TryParse(s.Value,out var n) && n is >0 and <=1000)) throw new InvalidDataException("Specify a positive distinct item count.");
            if(s.Op=="text" && string.IsNullOrWhiteSpace(s.Value)) throw new InvalidDataException("Specify exact visible text.");
        }
        if(steps[^1].Op is not ("count_distinct" or "text" or "empty")) throw new InvalidDataException("End each scenario with an assertion.");
    }

    /// <summary>How many of the scenarios hold for the project in <paramref name="folder"/>. A scenario holds when its
    /// steps pass at both widths; a page that is gone or broken holds none.</summary>
    public static Task<int> Passing(string folder, Scenario[] scenarios, CancellationToken ct) =>
        Passing(folder, scenarios, ct, CodeIsolatedBrowser.Launch);

    public static Task<int> Passing(string folder, Scenario[] scenarios, CancellationToken ct, List<string> failed) =>
        Passing(folder, scenarios, ct, CodeIsolatedBrowser.Launch, failed);

    internal static async Task<int> Passing(string folder, Scenario[] scenarios, CancellationToken ct,
        Func<IPlaywright, Task<IBrowser>> launch, List<string>? failed = null)
    {
        var scope = new CodeWorkspace(folder);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        int passing = 0;
        try
        {
            using var driver = await Playwright.CreateAsync();
            using var stop = deadline.Token.Register(driver.Dispose);
            deadline.Token.ThrowIfCancellationRequested();
            await using var browser = await launch(driver);
            foreach (var scenario in scenarios)
            {
                try
                {
                    foreach (var width in Widths)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        await CodeIsolatedBrowser.Visit(browser, scope, scenario.Page, width, (page, token) => Observe(page, scenario.Steps, token), deadline.Token, modelTest: true);
                    }
                    passing++;
                }
                catch (Exception e) when (!deadline.IsCancellationRequested && browser.IsConnected &&
                    e is InvalidDataException or FileNotFoundException or DirectoryNotFoundException or TimeoutException) { failed?.Add(scenario.Id); }
            }
        }
        catch (Exception e)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(deadline.IsCancellationRequested
                ? "The browser scoring deadline expired. No model score was saved."
                : "The browser could not score this run. No model score was saved. " + e.Message, e);
        }
        ct.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested) throw new TimeoutException("Browser scoring timed out. No score was saved.");
        return passing;
    }

    static async Task<string> Observe(IPage page, Step[] steps, CancellationToken ct)
    {
        var observations=new List<string>();
        // Requests the page itself has in flight. An assertion after an action waits for them first, so a slow
        // machine is not mistaken for a wrong page.
        int pending=0;
        void Started(object? _, IRequest r){Interlocked.Increment(ref pending);}
        void Ended(object? _, IRequest r){Interlocked.Decrement(ref pending);}
        page.Request+=Started;page.RequestFinished+=Ended;page.RequestFailed+=Ended;
        async Task Settle()
        {
            var waited=System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(50,ct);
            while(Volatile.Read(ref pending)>0 && waited.ElapsedMilliseconds<15000) await Task.Delay(50,ct);
        }
        try {
        for(int index=0;index<steps.Length;index++)
        {
            var step=steps[index];
            ct.ThrowIfCancellationRequested();
            var node=page.Locator("css="+step.Target).Filter(new(){Visible=true});
            try {
                if(step.Op=="reload") { await page.ReloadAsync(new(){WaitUntil=WaitUntilState.Load}); continue; }
                if(step.Op=="click") { await node.ClickAsync(); await Settle(); continue; }
                if(step.Op=="fill") { await node.FillAsync(step.Value); await node.PressAsync("Tab"); await Settle(); continue; }
            } catch(Exception e) when(e is TimeoutException or PlaywrightException) {
                throw new InvalidDataException($"Step {index+1}, {step.Op} {step.Target} {step.Value}: {e.Message.Split('\n')[0]}",e);
            }
            var until=System.Diagnostics.Stopwatch.StartNew();
            string actual="";
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                var values=(await node.AllInnerTextsAsync()).Select(s=>s.Trim()).ToArray();
                actual=values.Length==1 ? values[0] : string.Join(" | ",values.Take(8));
                bool pass=step.Op switch
                {
                    "count_distinct"=>values.Length==int.Parse(step.Value,CultureInfo.InvariantCulture) && values.All(v=>v.Length>0) && values.Distinct(StringComparer.OrdinalIgnoreCase).Count()==values.Length,
                    "empty"=>values.Length==0 || values.Length==1 && actual.Length==0,
                    "text"=>values.Length==1 && actual==step.Value,
                    _=>false
                };
                if(pass) break;
                if(until.ElapsedMilliseconds>=2200)
                    throw new InvalidDataException($"Step {index+1}, {step.Op} {step.Target}: expected '{step.Value}', observed '{actual}' ({values.Length} visible).");
                await Task.Delay(75,ct);
            }
            observations.Add($"{step.Op} {step.Target} = {actual}");
        }
        return string.Join("; ",observations);
        } finally { page.Request-=Started;page.RequestFinished-=Ended;page.RequestFailed-=Ended; }
    }
}
