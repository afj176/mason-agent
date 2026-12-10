using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

public sealed record AcceptanceCheck(int Unit, string Feature, string Kind, string Path, string Target, string Expected)
{
    public BrowserStep[]? Steps {get;init;}
    public bool FromContract {get;init;}
    public string? Application {get;init;}
    /// <summary>A python_test the request asked the agent to write. It did not exist at planning, so it cannot be
    /// pinned; verification runs it and reports that the agent wrote it.</summary>
    public bool NewTest {get;init;}
}
public sealed record AcceptanceResult(AcceptanceCheck Check, bool Passed, string Detail)
{
    public string? ScriptPath {get;init;}
    public int? ScriptLine {get;init;}
    public string? ScriptError {get;init;}
}
public sealed record CodePageRepair(CodeFile File, string Request, string Evidence, string Instructions)
{
    public AcceptanceCheck[] FailedClicks {get;init;}=[];
    public string RelatedSource {get;init;}="";
    public AcceptanceResult? ScriptFailure {get;init;}
    public bool RebuildGeneratedPage {get;init;}
    public bool PreservePassingScenarios {get;init;}
    public bool PreviousEditUnchanged {get;init;}
    public string? NumericMismatch {get;init;}
}
public sealed record CodePageDraft(string Path,string Request,string Checks,string Instructions)
{
    public CatalogSpec? Catalog {get;init;}
}
public sealed class CodeAcceptancePlan
{
    public Guid TaskId { get; set; }
    public int? FirstActivity { get; set; }
    public string? VerifiedRevision { get; set; }
    public string? VisualRevision { get; set; }
    /// <summary>The visual check on <see cref="VisualRevision"/>: yes, no, unsure or skipped (no model reads images).</summary>
    public string? VisualVerdict { get; set; }
    public string? VisualReason { get; set; }
    public string? VisualJudgeModel { get; set; }
    public bool LiteralRequirements {get;set;}
    public string? IndependentReviewPage {get;set;}
    public bool Storefront {get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public string BuildFacts {get;set;}="";
    [System.Text.Json.Serialization.JsonIgnore] public CatalogSpec? Catalog {get;set;}
    public string[] RequirementIds => Units.Select((u,i)=>CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes($"{TaskId:N}|{i+1}|{u}"))[..16]).ToArray();
    public string Request { get; set; } = "";
    public string[] Units { get; set; } = [];
    public List<AcceptanceCheck> Checks { get; set; } = [];
    public Dictionary<string,PinnedProjectTest> ProjectTests { get; set; } = [];
    public Dictionary<string,string> TestHashes { get; set; } = [];
    public List<AcceptanceResult> Results { get; set; } = [];
    public string? ContractHash { get; set; }
    /// <summary>Requirements (1-based units) the newest request of this task added; empty when the task has one request.</summary>
    public List<int> LatestUnits { get; set; } = [];
    /// <summary>Earlier checks a later request replaced, shown in the receipt.</summary>
    public List<string> Superseded { get; set; } = [];
    public CodeAcceptancePlan Continue() => new() { TaskId=TaskId,FirstActivity=FirstActivity,Request=Request,Units=[..Units],
        Checks=[..Checks],ContractHash=ContractHash,LiteralRequirements=LiteralRequirements,IndependentReviewPage=IndependentReviewPage,Storefront=Storefront,ProjectTests=new(ProjectTests),TestHashes=new(TestHashes),
        LatestUnits=[..LatestUnits],Superseded=[..Superseded] };

    public void Append(CodeAcceptancePlan next)
    {
        IndependentReviewPage=null;
        if(Request.Length+next.Request.Length>60000 || Units.Length+next.Units.Length>128) throw new InvalidOperationException("Task exceeds the retained requirement budget. Start a new task with /new or split the request.");
        if(ContractHash!=null && next.ContractHash!=null && ContractHash!=next.ContractHash) throw new InvalidOperationException("The pinned acceptance contract changed. Start a new task to adopt it.");
        foreach(var pair in next.TestHashes)
            if(TestHashes.TryGetValue(pair.Key,out var hash) && hash!=pair.Value) throw new InvalidOperationException("Pinned acceptance test changed: "+pair.Key);
        LatestUnits=[];
        for(int i=0;i<next.Units.Length;i++)
        {
            var index=Array.IndexOf(Units,next.Units[i]);
            if(index<0) {index=Units.Length;Units=[..Units,next.Units[i]];}
            LatestUnits.Add(index+1);
            var fresh=next.Checks.Where(c=>c.Unit==i+1).Select(c=>c with {Unit=index+1}).ToArray();
            if((next.LiteralRequirements || next.ContractHash!=null) && fresh.Length>0 && fresh.All(c=>c.Kind!="unverified"))
                Checks.RemoveAll(c=>c.Unit==index+1 && c.Kind=="unverified");
            // A planning attempt that never reached the model (server not up yet) is not a finding about the request:
            // once the requirement is planned again, that placeholder goes.
            if(fresh.Length>0) Checks.RemoveAll(c=>c.Unit==index+1 && c.Kind=="unverified" && c.Expected.StartsWith(PlanningFailed,StringComparison.Ordinal));
            // The same check planned again in other words is still one check.
            foreach(var c in fresh) if(!Checks.Any(p=>SameCheck(p,c)))Checks.Add(c);
        }
        // Sending the same request again adds nothing to what was asked.
        if(!("\n"+Request+"\n").Contains("\n"+next.Request+"\n",StringComparison.Ordinal)) Request+="\n"+next.Request;
        ContractHash??=next.ContractHash;
        LiteralRequirements &= next.LiteralRequirements;
        foreach(var pair in next.ProjectTests) ProjectTests.TryAdd(pair.Key,pair.Value);
        foreach(var entry in next.TestHashes) TestHashes[entry.Key]=entry.Value;
    }

    internal const string PlanningFailed = "Acceptance planning failed";

    /// <summary>Same requirement, kind, page and observation; an "unverified" note matches by its feature, whatever reason was given.</summary>
    static bool SameCheck(AcceptanceCheck a, AcceptanceCheck b) =>
        a.Unit==b.Unit && a.Kind==b.Kind && (a.Kind=="unverified"
            ? string.Equals(a.Feature.Trim(),b.Feature.Trim(),StringComparison.OrdinalIgnoreCase)
            : JsonSerializer.Serialize(a)==JsonSerializer.Serialize(b));
}
public interface ICodeAcceptancePlanner
{
    Task<List<AcceptanceCheck>> PlanAcceptance(string request, string[] units, CodeFiles inventory, CancellationToken ct);
}
public static class CodeAcceptance
{
    public static bool IsContinuation(string input) => Regex.IsMatch(input.Trim(), @"^(?:(?:please|yes)[ ,]+)?(?:continue|resume|retry|try again|keep going|go on)(?: from where (?:you|we|i) (?:paused|stopped|left off))?(?:[ .!]| please)*$", RegexOptions.IgnoreCase);

    /// <summary>docs/design/agent-loop.md §1: the user asks for acceptance checks in so many words, or sends a contract.</summary>
    public static bool UserAsks(string request) => Regex.IsMatch(request,
        @"\bacceptance (?:checks?|tests?|criteria)\b|\b(?:check|verify|test) (?:it|this|that|the (?:page|result|change)s?) (?:yourself|for me)\b|```mason\.acceptance\.json|\bmason\.acceptance\.json\b",
        RegexOptions.IgnoreCase);
    /// <summary>The request without the words that ask for checks ("Check it yourself."), which are not a requirement.</summary>
    public static string WithoutAsk(string request) => Regex.Replace(request,
        @"\s*\b(?:please\s+)?(?:check|verify|test) (?:it|this|that|the (?:page|result|change)s?) (?:yourself|for me)\b[.!]?", "", RegexOptions.IgnoreCase).Trim();
    /// <summary>Acceptance checks run only when the project defines them (mason.acceptance.json) or the user asks for them.</summary>
    public static bool Wanted(string request, CodeWorkspace scope)
    {
        if (UserAsks(request)) return true;
        try { return File.Exists(scope.Resolve(BrowserContract.Filename)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
    /// <summary>The model without its planning roles: a project's own contract is read without a model call (agent-loop.md §1).</summary>
    public sealed class NoPlanning(ICodeModel inner) : ICodeModel
    {
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation) => inner.Next(messages, onMessage, cancellation);
    }

    public static string SubstantiveRequest(IEnumerable<CodeMessage> history)
    {
        foreach (var m in history.Reverse().Where(m => m.Role == "user" && CodeProtocol.IsRequest(m.Content)))
        {
            using var doc = JsonDocument.Parse(m.Content);
            var request = doc.RootElement.GetProperty("request").GetString();
            if (!string.IsNullOrWhiteSpace(request) && !IsContinuation(request)) return request;
        }
        return "";
    }

    // Keep quoted UI literals intact, including punctuation and conjunctions inside the label.
    static string[] Units(string input)
    {
        var units = new List<string>();
        var delimiter = new Regex("""("(?:\\.|[^"\\])*"|‘[^’]*’|“[^”]*”|'[^'\r\n]+')|(?:[;\r\n]+|[.!?](?=\s|$)|,\s+|\s+(?:and(?: also| then)?|as well as|plus)\s+)""", RegexOptions.IgnoreCase);
        int start = 0;
        foreach (Match m in delimiter.Matches(input))
        {
            if (m.Groups[1].Success) continue;
            if (input[start..m.Index].Trim() is { Length: > 0 } unit) units.Add(unit);
            start = m.Index + m.Length;
        }
        if (input[start..].Trim() is { Length: > 0 } tail) units.Add(tail);
        return units.ToArray();
    }

    public static async Task<CodeAcceptancePlan> Prepare(string request, ICodeModel model, CodeWorkspace scope, CodeFiles files, CancellationToken ct)
    {
        var plan = new CodeAcceptancePlan { TaskId=Guid.NewGuid(), Request = request, Units = Units(request) };
        // An explicitly supplied machine acceptance contract belongs to this user turn. This also
        // permits a reproducible build from an empty project without letting a file edit change its oracle.
        var inline=Regex.Match(request,@"(?m)^```mason\.acceptance\.json[ \t]*\r?$");
        if(inline.Success)
        {
            var block=request[(inline.Index+inline.Length)..].Trim();
            if(!block.EndsWith("\n```",StringComparison.Ordinal))throw new InvalidDataException("Close the acceptance contract with a final triple-backtick line.");
            var contract=BrowserContract.Parse(scope,block[..^3].Trim());
            plan.Units=contract.Scenarios.Select(s=>s.Requirement).ToArray();
            plan.Checks=contract.Scenarios.Select((s,i)=>new AcceptanceCheck(i+1,s.Requirement,"browser_flow",s.Page,s.Id,"All scenario assertions pass"){Steps=s.Steps,Application=contract.Application,FromContract=true}).ToList();
            return plan;
        }
        if(CodeStorefrontPlan.Applies(request,files,model) && await CodeStorefrontPlan.Prepare(request,(ICodeCatalogPlanner)model,ct) is {} catalog)return catalog;
        if (plan.Units.Length == 0) plan.Units = ["Specify the requested features."];
        List<AcceptanceCheck> proposed = [];
        var repositoryChecks = new List<AcceptanceCheck>();
        CodeProjectTests.Bind(scope,plan,repositoryChecks);
        if (files.Files.Contains(BrowserContract.Filename) || File.Exists(scope.Resolve(BrowserContract.Filename)))
        {
            try
            {
                var pinned = scope.Read(BrowserContract.Filename);
                var contract=BrowserContract.Read(scope);
                if(scope.Read(BrowserContract.Filename).Sha256!=pinned.Sha256) throw new IOException("The acceptance contract changed during planning.");
                bool whole=Regex.IsMatch(request.Trim(),@"^(?:verify|run|implement|fix|check)\s+(?:(?:the|all|features|checks|scenarios|in|from|specified|by|using)\s+)*mason\.acceptance\.json[.!]?$",RegexOptions.IgnoreCase);
                if(whole) plan.Units=contract.Scenarios.Select(s=>s.Requirement).ToArray();
                int previousCount=repositoryChecks.Count;
                for(int i=0;i<plan.Units.Length;i++)
                    foreach(var scenario in contract.Scenarios.Where(s=>s.Requirement.TrimEnd('.').Equals(plan.Units[i].TrimEnd('.'),StringComparison.OrdinalIgnoreCase)))
                        repositoryChecks.Add(new(i+1,scenario.Requirement,"browser_flow",scenario.Page,scenario.Id,"All scenario assertions pass"){Steps=scenario.Steps,Application=contract.Application,FromContract=true});
                if(repositoryChecks.Count>previousCount) plan.ContractHash=pinned.Sha256;
            }
            catch(Exception e) when (e is JsonException or InvalidDataException or ArgumentException or IOException)
            {
                if(request.Contains(BrowserContract.Filename,StringComparison.OrdinalIgnoreCase))
                {
                    plan.Checks.Add(new(1,request,"unverified","","","Cannot pin project acceptance contract: "+e.Message));
                    return plan;
                }
            }
        }
        var reason = "A measurable acceptance criterion is needed.";
        var pages = Regex.Matches(request, @"(?<![\w/\\:.-])(?:[\w-]+/)*[\w-]+\.html?\b", RegexOptions.IgnoreCase)
            .Select(m=>m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var exact = plan.Units.Select((s,i)=>ExplicitCheck(s,i+1,pages)).Where(c=>c!=null).Cast<AcceptanceCheck>().ToList();
        if (exact.Concat(repositoryChecks).Select(c=>c.Unit).Distinct().Count() != plan.Units.Length && plan.Units.Length <= 32 && model is ICodeAcceptancePlanner planner)
        {
            try { proposed = await planner.PlanAcceptance(request, plan.Units, files with { PythonTests = CodePythonTests.Inventory(scope, files) }, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { reason = CodeAcceptancePlan.PlanningFailed + ": " + e.Message; }
        }
        else if (plan.Units.Length > 32) reason = "The request exceeds the 32-clause acceptance planning limit.";
        for (int i = 0; i < plan.Units.Length; i++)
        {
            if(repositoryChecks.Any(c=>c.Unit==i+1)) { plan.Checks.AddRange(repositoryChecks.Where(c=>c.Unit==i+1)); continue; }
            var matches = exact.Where(c => c.Unit == i+1).ToList();
            if (matches.Count == 0) matches = proposed.Where(c => c.Unit == i+1).Distinct().ToList();
            if (matches.Count == 0 || proposed.Count > 64)
                plan.Checks.Add(new(i+1, plan.Units[i], "unverified", "", "", reason));
            else foreach (var proposedCheck in matches)
            {
                var c = proposedCheck;
                bool valid = !string.IsNullOrWhiteSpace(c.Feature) && c.Feature.Length <= 400 && c.Target is { Length: <= 200 } &&
                    c.Expected is { Length: > 0 and <= 500 } && c.Path is { Length: > 0 and <= 260 };
                bool browser = c.Kind is "browser_heading" or "browser_text" or "browser_click" or "browser_layout" or "browser_flow" or "browser_canvas";
                if (c.Kind == "browser_canvas" && !CanvasRequest.IsMatch(plan.Units[i]+" "+request)) valid = false;
                if(c.Kind=="browser_flow") { try {BrowserContract.Validate(c.Steps);} catch(InvalidDataException){valid=false;} }
                bool page = browser && Path.GetExtension(c.Path)?.ToLowerInvariant() is ".html" or ".htm";
                bool document = c.Kind == "document_text" && Path.GetExtension(c.Path)?.ToLowerInvariant() is ".txt" or ".md" or ".csv";
                bool test = false;
                if (valid && c.Kind == "python_test" &&
                    Regex.IsMatch(c.Path, @"^(?:[A-Za-z_]\w*/)*test\w*\.py$") &&
                    Regex.IsMatch(c.Target ?? "", @"^[A-Za-z_]\w*$") && c.Expected is { } testMethod && Regex.IsMatch(testMethod, @"^test_\w+$"))
                {
                    // Bind the check to the test that exists: correct a misnamed class, and pin only that test's source
                    // so adding other tests to the file (often the request itself) does not void the check.
                    try
                    {
                        var content = files.Files.Contains(c.Path) ? scope.Read(c.Path).Content : null;
                        var located = content == null ? [] : CodePythonTests.Find(content, testMethod);
                        void Pin(string source)
                        {
                            var names = CodePythonTests.Names(source);
                            plan.TestHashes[CodePythonTests.NamesKey(c.Path)] = string.Join(",", names);
                            plan.TestHashes[CodePythonTests.StructureKey(c.Path)] = CodePythonTests.Structure(source, names);
                        }
                        if (located.Count == 1) { c = c with { Target = located[0].Class }; Pin(content!); test = true; }
                        else if (located.Count == 0 && CodePythonTests.RequestsNewTest(request)) { c = c with { NewTest = true }; if (content != null) Pin(content); test = true; }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
                }
                var unit = plan.Units[i];
                if (document && !Regex.IsMatch(request,@"\.(?:txt|md|csv)\b|\b(?:documentation|document|readme|notes|file|text)\b",RegexOptions.IgnoreCase))
                    valid = false;
                if (c.Kind=="browser_layout" && !Regex.IsMatch(unit,@"\b(?:responsive|layout|mobile|desktop|width|overflow|viewport|screen)\b",RegexOptions.IgnoreCase))
                    valid = false;
                if (valid)
                {
                    try { scope.Resolve(c.Path); }
                    catch (Exception e) when (e is UnauthorizedAccessException or IOException or ArgumentException) { valid = false; }
                }
                if (browser && c.Kind is not ("browser_layout" or "browser_canvas") && Regex.IsMatch(c.Expected ?? "", @"^(?:visible|true|passed|successfully displayed)$",RegexOptions.IgnoreCase) &&
                    !unit.Contains("\""+c.Expected+"\"",StringComparison.OrdinalIgnoreCase)) valid = false;
                // Text a heading or text check looks for must come from the request, as on macOS and Linux. Planners otherwise
                // put commentary there ("About (dark blue and centred)", "unverified: colour cannot be checked") and fail working pages.
                if (c.Kind is "browser_heading" or "browser_text" && !request.Contains(c.Expected ?? "", StringComparison.OrdinalIgnoreCase)) valid = false;
                // Quoted text is what the page should say ("Tap counter"), not an action the user takes.
                bool interaction = Regex.IsMatch(Regex.Replace(unit, @"""[^""]*""|“[^”]*”|'[^'\r\n]+'", ""), @"\b(click(?:ing|ed)?|press(?:ing|ed)?|tapp?(?:ing|ed)?|toggl(?:e|ing))\b", RegexOptions.IgnoreCase);
                if(browser && !exact.Contains(c) && !BrowserContract.CoversBehavior(unit,c.Steps??[]))valid=false;
                if (!valid || c.Application!=null || !(page || document || test) || interaction && c.Kind is not ("browser_click" or "browser_flow") || c.Kind == "browser_click" && string.IsNullOrWhiteSpace(c.Target))
                    plan.Checks.Add(new(i+1, c.Feature ?? unit, "unverified", "", "", c.Kind == "unverified" && !string.IsNullOrWhiteSpace(c.Expected) ? c.Expected : reason));
                else plan.Checks.Add(c);
            }
            var mapped = plan.Checks.Where(c=>c.Unit==i+1).ToList();
            if (!mapped.Any(c=>c.Kind is "unverified" or "python_test"))
            {
                var literals = Regex.Matches(plan.Units[i],"""["“]([^"”]+)["”]""").Select(m=>m.Groups[1].Value);
                foreach(var literal in literals.Where(s=>!mapped.Any(c=>c.Expected.Contains(s,StringComparison.Ordinal) || c.Target==s || c.Path==s)))
                    plan.Checks.Add(new(i+1, plan.Units[i],"unverified","","",$"No acceptance assertion covers the requested literal '{literal}'."));
            }
        }
        // A requirement that already has a check Mason can run is covered: the planner's "needs a measurable criterion"
        // placeholder for it would only fail a working page. Notes that name a specific gap stay.
        for (int u = 1; u <= plan.Units.Length; u++)
            if (plan.Checks.Any(c => c.Unit == u && c.Kind != "unverified"))
                plan.Checks.RemoveAll(c => c.Unit == u && c.Kind == "unverified" && (c.Expected == reason || c.Expected.StartsWith(CodeAcceptancePlan.PlanningFailed, StringComparison.Ordinal)));
        // The same observation planned under several requirements is checked once.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        plan.Checks = plan.Checks.Where(c => c.Kind == "unverified" || seen.Add(c.Kind + "|" + c.Path + "|" + c.Target + "|" + c.Expected + "|" + JsonSerializer.Serialize(c.Steps))).ToList();
        plan.LiteralRequirements=exact.Count==plan.Units.Length && plan.Checks.Count==exact.Count && plan.Checks.All(exact.Contains);
        return plan;
    }

    /// <summary>How many clicks a click check makes: a bare number 2–20 as the expected result is a count reached by that many clicks.</summary>
    public static int ClicksFor(string expected) =>
        int.TryParse(expected.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is >= 2 and <= 20 ? n : 1;

    // For fully specified observable requirements bind the user's literal directly. Anchor the
    // entire clause so an additional condition can never disappear into a loosely matched prefix.
    static AcceptanceCheck? ExplicitCheck(string clause, int unit, string[] pages)
    {
        var document=Regex.Match(clause,"""^(?:create|update|write)\s+([\w./-]+\.(?:txt|md|csv))\s+(?:containing|to contain|with the text)\s+"([^"]+)"$""",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        if(document.Success)return new(unit,clause,"document_text",document.Groups[1].Value,"",document.Groups[2].Value);
        if (pages.Length > 1) return null;
        var page = pages.SingleOrDefault() ?? "index.html";
        var options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var heading = Regex.Match(clause, """^(?:in\s+[\w./-]+\.html?\s+)?(?:show|display|add|create)\s+(?:a|the|an)\s+(?:page\s+)?heading\s+(?:(?:named|reading|labeled|saying|with (?:the )?text)\s+)?"([^"]+)"$""",options);
        if (heading.Success) return new(unit,clause,"browser_heading",page,"",heading.Groups[1].Value);
        var click = Regex.Match(clause, """^(?:clicking|pressing|tapping)\s+(?:(?:the|a)\s+)?(?:(?:button|link)\s+)?"([^"]+)"\s+(?:must\s+|should\s+)?(?:show|display|reveal)s?\s+"([^"]+)"(?:\s+on (?:the )?page)?$""",options);
        if (click.Success) return new(unit,clause,"browser_click",page,click.Groups[1].Value,click.Groups[2].Value);
        // A page built on a canvas (WebGL, a shader, a 2D canvas) must at least draw something; a blank canvas is the commonest silent failure.
        return CanvasRequest.IsMatch(clause) ? new(unit,clause,"browser_canvas",page,"",CanvasExpected) : null;
    }

    internal static readonly Regex CanvasRequest = new(@"\b(?:webgl2?|canvas|three\.?js|shaders?|glsl)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal const string CanvasExpected = "A visible canvas draws at least two colours";

    public static async Task Verify(CodeAcceptancePlan plan, CodeWorkspace scope, CodePermission permission, CancellationToken ct, bool browserApproved = false)
    {
        plan.Results.Clear();
        plan.VerifiedRevision=null;
        if(plan.ContractHash!=null)
        {
            try { if(scope.Read(BrowserContract.Filename).Sha256!=plan.ContractHash) throw new InvalidDataException("Pinned project acceptance contract changed."); }
            catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException) { plan.Results.AddRange(plan.Checks.Select(c=>new AcceptanceResult(c,false,e.Message))); return; }
        }
        string? Revision(bool pythonOnly=false)
        {
            try { return CodeRevision.Measure(scope,plan,ct,pythonOnly); }
            catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { plan.Results=plan.Checks.Select(c=>new AcceptanceResult(c,false,e.Message)).ToList();return null; }
        }
        bool hasTests=plan.Checks.Any(c=>c.Kind=="python_test");
        string? pythonRevision=hasTests?Revision(true):null;
        if(hasTests && pythonRevision==null)return;
        var browserChecks = plan.Checks.Where(c => c.Kind.StartsWith("browser_", StringComparison.Ordinal)).Distinct().ToArray();
        // Workspace tests can write files. Observe document bytes and browser behavior only after
        // every test process has exited, including a process that failed or rewrote an artifact.
        foreach (var check in plan.Checks.Where(c=>c.Kind=="python_test"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (permission != CodePermission.Auto) throw new InvalidOperationException("Use Auto to run this isolated Python acceptance check.");
                // Pinned: the test's own source must be unchanged. Legacy plans pinned the whole file. A new test was
                // written in this task, so it is located by name and reported as such.
                string testClass = check.Target, note = "";
                Func<bool> unchanged;
                Func<bool> structure = () => true;
                if (plan.TestHashes.TryGetValue(CodePythonTests.StructureKey(check.Path), out var pinned))
                {
                    var names = plan.TestHashes.GetValueOrDefault(CodePythonTests.NamesKey(check.Path), "").Split(',', StringSplitOptions.RemoveEmptyEntries);
                    structure = () => File.Exists(scope.Resolve(check.Path)) && CodePythonTests.Structure(scope.Read(check.Path).Content, names) == pinned;
                    if (!structure()) throw new InvalidDataException("The acceptance test file changed after planning beyond adding tests.");
                }
                if (!check.NewTest && plan.TestHashes.ContainsKey(CodePythonTests.StructureKey(check.Path)))
                    unchanged = structure;
                else if (plan.TestHashes.TryGetValue(check.Path, out var fileHash))
                {
                    unchanged = () => scope.Read(check.Path).Sha256 == fileHash;
                    if (!unchanged()) throw new InvalidDataException("The acceptance test changed after planning.");
                }
                else if (check.NewTest)
                {
                    var written = File.Exists(scope.Resolve(check.Path)) ? CodePythonTests.Find(scope.Read(check.Path).Content, check.Expected) : [];
                    if (written.Count != 1) throw new InvalidDataException($"The requested test {check.Expected} was not found in {check.Path}.");
                    testClass = written[0].Class; var source = CodePythonTests.Hash(written[0].Source);
                    unchanged = () => structure() && CodePythonTests.Find(scope.Read(check.Path).Content, check.Expected).Any(t => t.Class == testClass && CodePythonTests.Hash(t.Source) == source);
                    note = " · new test written in this task";
                }
                else throw new InvalidDataException("The acceptance test changed after planning.");
                string name = check.Path[..^3].Replace('/','.') + "." + testClass + "." + check.Expected;
                var run = await CodeCommand.Run(CodeCommand.ResolveExecutable("python",scope.Root), ["-B","-m","unittest","-v",name], scope.Root,ct,scope.Root);
                bool ok = run.ExitCode == 0 && !run.Truncated && Regex.IsMatch(run.Output, @"(?m)^"+Regex.Escape(check.Expected)+@" \([^\r\n]*\) \.\.\. ok\s*$") &&
                    Regex.IsMatch(run.Output, @"(?m)^Ran 1 test in ") && Regex.IsMatch(run.Output, @"(?m)^OK\s*$") && unchanged();
                plan.Results.Add(new(check,ok,$"{name}{note} · exit {run.ExitCode} · {run.Output[..Math.Min(run.Output.Length,800)]}"));
            }
            catch (Exception e) when (e is not OperationCanceledException) { plan.Results.Add(new(check,false,e.Message)); }
        }
        if(hasTests && pythonRevision!=Revision(true))
        { plan.Results=plan.Checks.Select(c=>new AcceptanceResult(c,false,"Python sources changed during the test run. Rerun against the current revision.")).ToList();return; }
        var revision=Revision();
        if(revision==null)return;
        var runnable=browserChecks.Where(c=>c.Application==null || permission==CodePermission.Auto).ToArray();
        var browser = runnable.Length > 0 && (permission == CodePermission.Auto || browserApproved) ? await CodeBrowserVerification.Run(scope, runnable, ct) : [];
        foreach (var check in plan.Checks.Where(c=>c.Kind!="python_test"))
        {
            ct.ThrowIfCancellationRequested();
            if (check.Kind=="project_test") { plan.Results.Add(await CodeProjectTests.Verify(scope,check,plan,permission,ct)); continue; }
            if (browser.TryGetValue(check, out var observed)) { plan.Results.Add(observed); continue; }
            if (check.Kind.StartsWith("browser_", StringComparison.Ordinal)) { plan.Results.Add(new(check,false,"Browser verification requires Auto or approval to run the local page.")); continue; }
            if (check.Kind != "document_text") { plan.Results.Add(new(check, false, check.Expected)); continue; }
            try
            {
                var file = scope.Read(check.Path);
                bool found = file.Content.Contains(check.Expected, StringComparison.Ordinal);
                plan.Results.Add(new(check, found, $"{file.Path} · SHA-256 {file.Sha256} · text {(found ? "found" : "missing")}: {check.Expected}"));
            }
            catch (Exception e) when (e is not OperationCanceledException) { plan.Results.Add(new(check, false, e.Message)); }
        }
        if(revision!=Revision())
        {
            plan.Results=plan.Checks.Select(c=>new AcceptanceResult(c,false,"Workspace inputs changed during verification. Rerun against the current revision.")).ToList();
            return;
        }
        Supersede(plan);
        plan.VerifiedRevision=revision;
    }
    /// <summary>One line per result. PASS and FAIL are checks that ran; FAIL says what was expected and what was observed.
    /// UNVERIFIED is kept for a check that could not be run at all.</summary>
    public static string Receipt(CodeAcceptancePlan plan) => string.Join("\n", plan.Results.Select(ReceiptLine).Concat(plan.Superseded.Select(s => "REPLACED · " + s + " · by a later request")));

    /// <summary>A later request in the same task changed a requirement ("change the heading to …"): the earlier check of the
    /// same kind, page and control now fails while the newer one passes. That is shown by observation, not guessed from words,
    /// so the earlier check is retired instead of being handed back for repair (which would undo the requested change).
    /// Only kinds a page answers once are covered: a heading, a click on one control, a document's text.</summary>
    internal static void Supersede(CodeAcceptancePlan plan)
    {
        if (plan.LatestUnits.Count == 0) return;
        bool Latest(AcceptanceCheck c) => plan.LatestUnits.Contains(c.Unit);
        var passing = plan.Results.Where(r => r.Passed && Latest(r.Check)).Select(r => r.Check).ToArray();
        var replaced = plan.Results.Where(r => !r.Passed && !Latest(r.Check) && Ran(r) && r.Check.Kind is "browser_heading" or "browser_click" or "document_text" &&
            passing.Any(n => n.Kind == r.Check.Kind && n.Path.Equals(r.Check.Path, StringComparison.OrdinalIgnoreCase) && n.Target == r.Check.Target && n.Expected != r.Check.Expected))
            .Select(r => r.Check).ToList();
        if (replaced.Count == 0) return;
        plan.Checks.RemoveAll(replaced.Contains);
        plan.Results.RemoveAll(r => replaced.Contains(r.Check));
        plan.Superseded.AddRange(replaced.Select(c => $"{c.Feature} [{c.Kind}] · expected: {c.Expected}"));
    }
    internal static string ReceiptLine(AcceptanceResult r)
    {
        if (r.Passed) return $"PASS · {r.Check.Feature} [{r.Check.Kind}] · {r.Detail}";
        if (!Ran(r)) return $"UNVERIFIED · {r.Check.Feature} [{r.Check.Kind}] · {r.Detail}";
        var expected = r.Check.Kind switch
        {
            "browser_click" => $"clicking '{r.Check.Target}' shows '{r.Check.Expected}'",
            "browser_flow" => "every step of the scenario passes",
            "python_test" => $"{r.Check.Expected} passes",
            _ => r.Check.Expected
        };
        // A browser failure's detail starts "<path> · <expected> · <what happened>"; keep only what happened after the page.
        var observed = r.Detail;
        var lead = r.Check.Path + " · " + r.Check.Expected + " · ";
        if (r.Check.Path.Length > 0 && observed.StartsWith(lead, StringComparison.Ordinal)) observed = r.Check.Path + " · " + observed[lead.Length..];
        else if (r.Check.Kind == "browser_click" && observed.StartsWith(r.Check.Path + " · click '", StringComparison.Ordinal))
        {
            int cut = observed.IndexOf(" · ", r.Check.Path.Length + 3, StringComparison.Ordinal);
            if (cut > 0) observed = r.Check.Path + observed[cut..];
        }
        return $"FAIL · {r.Check.Feature} [{r.Check.Kind}] · expected: {expected} · observed: {observed}";
    }
    /// <summary>False for a requirement no check covers and for a check that needs permission it did not get.</summary>
    internal static bool Ran(AcceptanceResult r) => r.Check.Kind != "unverified" &&
        !r.Detail.StartsWith("Browser verification requires Auto or approval", StringComparison.Ordinal) &&
        !r.Detail.StartsWith("Use Auto to run this isolated Python acceptance check", StringComparison.Ordinal);
    /// <summary>An unverified requirement a model that looked at the page can settle: the judge is given the whole request and
    /// these requirements by name, so its "yes" covers them (as on macOS and Linux). A planning attempt that never reached a
    /// model is not a requirement anyone looked at, so it stays.</summary>
    internal static bool Visual(AcceptanceCheck check) => check.Kind == "unverified" && !check.Expected.StartsWith(CodeAcceptancePlan.PlanningFailed, StringComparison.Ordinal);
    /// <summary>The result for an unverified visual requirement that a model looked at and accepted.</summary>
    internal static AcceptanceResult Looked(AcceptanceCheck check, string judge, string reason) =>
        new(check, true, $"checked by looking · {judge} looked at the page at 1280px and said it matches: {reason}");
    internal static string Describe(AcceptanceCheck check)
    {
        if(check.Kind!="browser_flow" || check.Steps==null)return JsonSerializer.Serialize(check);
        return $"{check.Path} · {check.Feature}\n"+string.Join(" -> ",check.Steps.Select(s=>s.Op switch {
            "money"=>$"expect amount {s.Value} at {s.Target}", "fill"=>$"enter {s.Value} in {s.Target}",
            "shelf_price"=>$"show the original unit price ${s.Value} in {s.Target}",
            "same"=>$"expect the previously captured value at {s.Target}", "capture"=>$"save the displayed ID from {s.Target} (prefix {s.Value})",
            "new_id"=>$"expect a different ID at {s.Target} (prefix {s.Value}) and save it",
            "text"=>$"expect text {JsonSerializer.Serialize(s.Value)} at {s.Target}","count_distinct"=>$"expect {s.Value} distinct visible items matching {s.Target}",
            _=>$"{s.Op} {s.Target}".TrimEnd()
        }));
    }
}

