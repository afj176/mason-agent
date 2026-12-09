using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>Regressions from a real Qwen3 Coder run on 2026-11-28: a read cycle that ran to the step limit, checks that piled up
/// on every resend, and a WebGL page that drew nothing while every check stayed "unverified".</summary>
static class AgentRunChecks
{
    static CodeAction Tool(string name, object arguments) => new("Fixture action.", name, JsonSerializer.SerializeToElement(arguments));
    static CodeAction Done() => new("Finished.", null, default);

    // A full-screen quad whose colour follows the screen position: many colours.
    internal const string DrawingWebgl = """
        <!doctype html><html><body style="margin:0;background:#000"><canvas id="sea" width="320" height="200" style="width:100vw;height:100vh;display:block"></canvas><script>
        const c=document.getElementById('sea'),gl=c.getContext('webgl');
        const vs='attribute vec2 p;varying vec2 uv;void main(){uv=p*0.5+0.5;gl_Position=vec4(p,0.0,1.0);}';
        const fs='precision mediump float;varying vec2 uv;uniform float t;void main(){float w=0.5+0.1*sin(uv.x*20.0+t);gl_FragColor=vec4(0.1,0.2+0.3*uv.y,uv.y>w?0.3:0.7,1.0);}';
        function sh(type,src){const s=gl.createShader(type);gl.shaderSource(s,src);gl.compileShader(s);return s;}
        const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);
        const b=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,b);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,1,-1,-1,1,1,1]),gl.STATIC_DRAW);
        const loc=gl.getAttribLocation(pr,'p');gl.enableVertexAttribArray(loc);gl.vertexAttribPointer(loc,2,gl.FLOAT,false,0,0);
        const tl=gl.getUniformLocation(pr,'t');
        function frame(ms){gl.viewport(0,0,c.width,c.height);gl.uniform1f(tl,ms*0.001);gl.drawArrays(gl.TRIANGLE_STRIP,0,4);requestAnimationFrame(frame);}requestAnimationFrame(frame);
        </script></body></html>
        """;

    // The shape of the model's page: a projection matrix that is never set, so every vertex collapses and the canvas stays black.
    internal const string BlackWebgl = """
        <!doctype html><html><body style="margin:0;background:#000"><canvas id="moonlight" width="320" height="200" style="width:100vw;height:100vh;display:block"></canvas><p style="position:absolute;top:20px;left:20px;color:#fff">Moonlight</p><script>
        const c=document.getElementById('moonlight'),gl=c.getContext('webgl');
        const vs='attribute vec4 p;uniform mat4 m;void main(){gl_Position=m*p;}';
        const fs='precision mediump float;void main(){gl_FragColor=vec4(0.8,0.8,1.0,1.0);}';
        function sh(type,src){const s=gl.createShader(type);gl.shaderSource(s,src);gl.compileShader(s);return s;}
        const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);
        const b=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,b);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,1,-1,-1,1,1,1]),gl.STATIC_DRAW);
        const loc=gl.getAttribLocation(pr,'p');gl.enableVertexAttribArray(loc);gl.vertexAttribPointer(loc,2,gl.FLOAT,false,0,0);
        function frame(){gl.clearColor(0,0,0,1);gl.clear(gl.COLOR_BUFFER_BIT);gl.drawArrays(gl.TRIANGLE_STRIP,0,4);requestAnimationFrame(frame);}frame();
        </script></body></html>
        """;

    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, $"agent-run-{Guid.NewGuid():N}");
        var project = Directory.CreateDirectory(Path.Combine(area, "ocean-time")).FullName;
        File.WriteAllText(Path.Combine(project, "index.html"), "<!doctype html><canvas id=\"moonlight\"></canvas><script src=\"moonlight.js\"></script>");
        File.WriteAllText(Path.Combine(project, "moonlight.js"), "const c = 1;");
        using var store = new CodeStore(Path.Combine(area, "state"));

        // 1. A read cycle with nothing changing stops on the third identical read, not at the step limit.
        var cycling = store.New(project);
        cycling.Mode = "ask";
        int calls = 0;
        string? warned = null;
        var round = new Func<IReadOnlyList<CodeMessage>, CodeAction>[] {
            _ => Tool("list_files", new { path = ".", limit = 1000 }),
            _ => Tool("read_file", new { path = "index.html" }),
            _ => Tool("read_file", new { path = "moonlight.js" }) };
        var steps = Enumerable.Range(0, 30).Select(i => (Func<IReadOnlyList<CodeMessage>, CodeAction>)(messages =>
        {
            calls++;
            if (CodeProtocol.LastSaved(messages)!.Content.Contains("nothing in the workspace has changed since")) warned ??= CodeProtocol.LastSaved(messages)!.Content;
            // Spacing and key order differ on the second round, as the model's own calls did.
            return i == 3 ? Tool("list_files", new { limit = 1000, path = "." }) : round[i % 3](messages);
        })).ToArray();
        await new CodeEngine(store, new Actions(steps), (_, _) => throw new Exception("Unexpected approval"), () => { }).Run(cycling, "Look at the site.", default);
        check(cycling.State == "Stopped" && cycling.RepeatStop?.Tool == "list_files" && calls == 7 && cycling.Activities.Count(a => a.State == "Skipped") == 1,
            "a list/read/read cycle with nothing changing stops on the third identical read instead of running to the step limit");
        check(warned != null, "the second identical read in a cycle warns the model before Mason stops it");

        var editing = store.New(project);
        editing.Mode = "build"; editing.Permission = CodePermission.Auto;
        int editCalls = 0;
        var withEdits = Enumerable.Range(0, 9).Select(i => (Func<IReadOnlyList<CodeMessage>, CodeAction>)(messages =>
        {
            editCalls++;
            if (i == 8) return Done();
            if (i % 2 == 0) return Tool("read_file", new { path = "moonlight.js" });
            var current = File.ReadAllText(Path.Combine(project, "moonlight.js"));
            return Tool("replace_file", new { path = "moonlight.js", expected_sha256 = CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes(current)), content = current + "\n// " + i });
        })).ToArray();
        await new CodeEngine(store, new Actions(withEdits), (_, _) => throw new Exception("Unexpected approval"), () => { }).Run(editing, "Update moonlight.js step by step.", default);
        check(editing.RepeatStop == null && editCalls >= 9, "reading the same file again after each edit is progress, not a loop");

        // 2. Sending the same request again keeps one copy of it, one copy of each check, and drops a planning attempt that never reached the model.
        var first = new CodeAcceptancePlan { TaskId = Guid.NewGuid(), Request = "build a WebGL page", Units = ["build a WebGL page"],
            Checks = [new(1, "build a WebGL page", "unverified", "", "", "Acceptance planning failed: No connection could be made (127.0.0.1:18310)")] };
        var again = new CodeAcceptancePlan { Request = "build a WebGL page", Units = ["build a WebGL page"],
            Checks = [new(1, "build a WebGL page", "browser_canvas", "index.html", "", "A visible canvas draws at least two colours"), new(1, "WebGL usage", "unverified", "", "", "A measurable acceptance criterion is needed.")] };
        var retained = first.Continue(); retained.Append(again);
        var third = new CodeAcceptancePlan { Request = "build a WebGL page", Units = ["build a WebGL page"],
            Checks = [new(1, "build a WebGL page", "browser_canvas", "index.html", "", "A visible canvas draws at least two colours"), new(1, "WebGL usage", "unverified", "", "", "Something else.")] };
        retained.Append(third);
        check(retained.Request == "build a WebGL page", "a resent request is not pasted into the task again");
        check(retained.Checks.Count == 2 && !retained.Checks.Any(c => c.Expected.StartsWith("Acceptance planning failed")),
            "resending keeps one copy of each check and drops a planning attempt that never reached the model");

        // 3. A WebGL or canvas request is checked by what the canvas draws.
        var planned = await CodeAcceptance.Prepare("build a website that uses WebGL", new NoPlanner(), new CodeWorkspace(project), new CodeWorkspace(project).Files(".", 100), default);
        check(planned.Checks.Count == 1 && planned.Checks[0].Kind == "browser_canvas" && planned.Checks[0].Path == "index.html",
            "a WebGL request gets a canvas-draws check without depending on the model to plan one");
        bool Throws(string sample, string text) { try { CodeBrowserVerification.CanvasVerdict(sample, 1280); return false; } catch (InvalidDataException e) { return e.Message.Contains(text); } }
        check(Throws("""{"webgl":"ok","canvases":[{"id":"moonlight","colors":1}]}""", "single colour") &&
              Throws("""{"webgl":"","canvases":[]}""", "No visible canvas") &&
              Throws("""{"webgl":"unavailable","canvases":[{"id":"","colors":0}]}""", "could not provide it") &&
              CodeBrowserVerification.CanvasVerdict("""{"webgl":"ok","canvases":[{"id":"sea","colors":64}]}""", 1280) == "canvas #sea draws 64+ colours",
            "the canvas verdict names a blank canvas, a missing canvas and a browser without WebGL apart");

        var web = Directory.CreateDirectory(Path.Combine(area, "web")).FullName;
        File.WriteAllText(Path.Combine(web, "sea.html"), DrawingWebgl);
        File.WriteAllText(Path.Combine(web, "black.html"), BlackWebgl);
        var scope = new CodeWorkspace(web);
        var drawing = new AcceptanceCheck(1, "Waves", "browser_canvas", "sea.html", "", CodeAcceptance.CanvasExpected);
        var black = new AcceptanceCheck(1, "Moonlight", "browser_canvas", "black.html", "", CodeAcceptance.CanvasExpected);
        var observed = await CodeBrowserVerification.Run(scope, [drawing, black], default);
        check(observed[drawing].Passed, "Edge passes a WebGL page that draws: " + observed[drawing].Detail);
        check(!observed[black].Passed && observed[black].Detail.Contains("single colour"), "Edge fails a WebGL page whose canvas stays black: " + observed[black].Detail);

        // 5. A write whose line breaks were escaped twice is refused, so the model sends it again with real line breaks.
        const string twice = "<!DOCTYPE html>\\n<html lang=\"en\">\\n<head>\\n    <style>\\n        body { margin: 0; }\\n    </style>\\n</head>\\n<body><canvas></canvas></body>\\n</html>";
        check(CodeProtocol.EscapedTwice("index.html", twice) && !CodeProtocol.EscapedTwice("index.html", twice.Replace("\\n", "\n")) &&
              !CodeProtocol.EscapedTwice("app.min.js", "console.log(\"a\\nb\");alert(\"c\\nd\");var s=\"e\\nf\";function g(){return 1}") &&
              !CodeProtocol.EscapedTwice("data.json", "{\"text\":\"a\\n  b\\n  c\\n  d\",\"more\":\"padding to forty chars\"}"),
            "double-escaped markup is recognised; real line breaks, minified strings and JSON are left alone");
        var escaped = store.New(Directory.CreateDirectory(Path.Combine(area, "escaped")).FullName);
        escaped.Mode = "build"; escaped.Permission = CodePermission.Auto;
        await new CodeEngine(store, new Actions([_ => Tool("create_file", new { path = "index.html", content = twice }), _ => Done()]), (_, _) => throw new Exception("Unexpected approval"), () => { })
            .Run(escaped, "Create index.html with a canvas.", default);
        check(escaped.Activities[0].State == "Failed" && escaped.Activities[0].Result.Contains("escaped twice") && !File.Exists(Path.Combine(escaped.Workspace, "index.html")),
            "a double-escaped create_file is refused with an explanation and writes nothing");

        // 7. Live test with Gemma 4: "click Add twice and confirm 2" became click checks expecting "2" after one click, plus
        // placeholders for requirements that already had checks, and duplicates. A working counter page failed.
        check(CodeAcceptance.ClicksFor("2") == 2 && CodeAcceptance.ClicksFor(" 12 ") == 12 && CodeAcceptance.ClicksFor("1") == 1 &&
              CodeAcceptance.ClicksFor("Added") == 1 && CodeAcceptance.ClicksFor("2.50") == 1 && CodeAcceptance.ClicksFor("50") == 1,
            "a bare count from 2 to 20 means that many clicks; anything else is one click");
        var counterDir = Directory.CreateDirectory(Path.Combine(area, "counter")).FullName;
        File.WriteAllText(Path.Combine(counterDir, "counter.html"), """
            <!doctype html><title>Counter</title><h1>Tap counter</h1><div id="count">0</div><button id="add">Add</button>
            <script>let n=0;document.getElementById('add').onclick=()=>{document.getElementById('count').textContent=++n;};</script>
            """);
        var counterScope = new CodeWorkspace(counterDir);
        var twoClicks = new AcceptanceCheck(1, "Counter", "browser_click", "counter.html", "Add", "2");
        var counted = (await CodeBrowserVerification.Run(counterScope, [twoClicks], default))[twoClicks];
        check(counted.Passed, "Edge clicks Add twice for an expected count of 2 on a working counter: " + counted.Detail);
        var noisy = await CodeAcceptance.Prepare("Create counter.html with a heading \"Tap counter\" and a button \"Add\"", new NoisyPlanner(), counterScope, counterScope.Files(".", 100), default);
        check(!noisy.Checks.Any(c => c.Kind == "unverified" && c.Expected == "A measurable acceptance criterion is needed.") &&
              noisy.Checks.Count(c => c.Kind == "browser_heading") == 1 && noisy.Checks.Any(c => c.Kind == "unverified" && c.Expected.StartsWith("No check")),
            "a requirement with a runnable check loses the generic placeholder, duplicates are checked once, and a specific gap note stays: " +
            string.Join(" | ", noisy.Units) + " ## " + string.Join(" | ", noisy.Checks.Select(c => c.Unit + ":" + c.Kind + ":" + c.Feature + ":" + c.Expected)));

        // 8. "Change the heading to 'Tap counter 2'" in the same task: the earlier heading check fails, the newer passes.
        var oldHeading = new AcceptanceCheck(1, "Page", "browser_heading", "score.html", "", "Tap counter");
        var newHeading = new AcceptanceCheck(2, "Heading update", "browser_heading", "score.html", "", "Tap counter 2");
        var oldCount = new AcceptanceCheck(1, "Count", "browser_click", "score.html", "Add", "2");
        var oldText = new AcceptanceCheck(1, "Start", "browser_text", "score.html", "", "0");
        var changed = new CodeAcceptancePlan { Units = ["a page with a heading", "change the heading"], LatestUnits = [2], Checks = [oldHeading, oldCount, oldText, newHeading],
            Results = [new(oldHeading, false, "score.html · Tap counter · Timeout 2200ms exceeded."), new(oldCount, true, "ok"), new(oldText, false, "missing"), new(newHeading, true, "ok")] };
        CodeAcceptance.Supersede(changed);
        check(!changed.Checks.Contains(oldHeading) && changed.Checks.Contains(oldText) && changed.Checks.Contains(oldCount) && changed.Superseded.Count == 1 &&
              CodeAcceptance.Receipt(changed).Contains("REPLACED · Page [browser_heading] · expected: Tap counter · by a later request"),
            "a later request's passing heading retires the earlier failing one; a failing text check and passing checks stay");

        check(ModelRecords.Outcome(CodeRunEnding.ModelLoop, "Stopped") == "stopped" && ModelRecords.Outcome(CodeRunEnding.ModelStuck, "Blocked") == "stopped" &&
              ModelRecords.Outcome(CodeRunEnding.Done, "Completed") == "completed", "a run Mason stopped for looping counts as stopped in the model's record, not failed");

        // 4. Every feature check passes but the model cannot design valid independent tests: the run needs verification, it has not failed.
        var reviewed = Directory.CreateDirectory(Path.Combine(area, "reviewed")).FullName;
        var built = store.New(reviewed);
        built.Mode = "build"; built.Permission = CodePermission.Auto;
        await new CodeEngine(store, new BadReviewer("<!doctype html><title>Hello</title><h1>Hello</h1><button>Wave</button>"), (_, _) => throw new Exception("Unexpected approval"), () => { })
            .Run(built, "show a heading \"Hello\". Check it yourself.", default);
        check(built.State == "Needs verification" && built.Detail.Contains("could not design valid independent browser tests") &&
              built.Activities.Any(a => a.Tool == "independent_review" && a.State == "Failed"),
            "an invalid independent test design leaves passing work as needing verification instead of failing the run: " + built.State + " · " + built.Detail);

        // 5. A page with no buttons, fields or links has nothing for the independent review to try: its own checks settle it.
        // Both designs came from Gemma 4 on a static page: the file name as a target, and a click on the heading by Playwright text syntax.
        BrowserStep[][] staticDesigns = [[new("capture", "about.html"), new("reload", "about.html"), new("text", "h1", "Hello")],
                                         [new("click", "text=Hello"), new("text", "p", "Made with Mason")]];
        foreach (var design in staticDesigns)
        {
            var still = store.New(Directory.CreateDirectory(Path.Combine(area, "still-" + design[0].Op)).FullName);
            still.Mode = "build"; still.Permission = CodePermission.Auto;
            await new CodeEngine(store, new BadReviewer("<!doctype html><title>Hello</title><h1>Hello</h1><p>Made with Mason</p>", design), (_, _) => throw new Exception("Unexpected approval"), () => { })
                .Run(still, "show a heading \"Hello\". Check it yourself.", default);
            check(still.State == "Completed" && still.Activities.Any(a => a.Tool == "independent_review" && a.State == "Completed" && a.Result.StartsWith("No buttons")),
                $"a page with no controls completes when the reviewer's design ({design[0].Op} {design[0].Target}) does not fit it: " + still.State + " · " + still.Detail);
        }

        // 6. A page checked only by what its canvas draws has no page-structure tests to design: it is not sent to the independent review.
        var scene = store.New(Directory.CreateDirectory(Path.Combine(area, "scene")).FullName);
        scene.Mode = "build"; scene.Permission = CodePermission.Auto;
        await new CodeEngine(store, new BadReviewer(DrawingWebgl), (_, _) => throw new Exception("Unexpected approval"), () => { }).Run(scene, "build a website that uses WebGL", default);
        check(scene.State == "Completed" && !scene.Activities.Any(a => a.Tool == "independent_review"),
            "a canvas-only page completes on its canvas check without an independent review: " + scene.State + " · " + scene.Detail);
    }

    sealed class BadReviewer(string page, BrowserStep[]? design = null) : ICodeModel, ICodeBrowserOperator
    {
        int calls;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) =>
            Task.FromResult(calls++ == 0 ? Tool("create_file", new { path = "index.html", content = page }) : Done());
        public Task<ComputerAction> ChooseAction(string task, ComputerObservation page, IReadOnlyList<string> history, CancellationToken ct) => throw new NotSupportedException();
        // design: steps a small model wrote for a static page; without one the design itself fails.
        public Task<BrowserScenario[]> DesignReview(string request, string path, ComputerObservation page, CancellationToken ct) => design != null
            ? Task.FromResult(new[] { new BrowserScenario("s1", "Heading stays", path, design) })
            : throw new InvalidDataException("Independent test design failed: A browser step needs a target.");
    }

    sealed class NoisyPlanner : ICodeModel, ICodeAcceptancePlanner
    {
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => throw new InvalidOperationException("No model here.");
        public Task<List<AcceptanceCheck>> PlanAcceptance(string request, string[] units, CodeFiles inventory, CancellationToken ct) => Task.FromResult<List<AcceptanceCheck>>([
            new(1, "Heading", "unverified", "", "", "A measurable acceptance criterion is needed."),
            new(1, "Heading", "browser_heading", "counter.html", "", "Tap counter"),
            new(2, "Heading again", "browser_heading", "counter.html", "", "Tap counter"),
            new(2, "Button", "browser_text", "counter.html", "", "Add"),
            new(2, "Button gap", "unverified", "", "", "No check covers the button's colour.")]);
    }

    sealed class NoPlanner : ICodeModel
    {
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => throw new InvalidOperationException("No model here.");
    }

    sealed class Actions(Func<IReadOnlyList<CodeMessage>, CodeAction>[] steps) : ICodeModel
    {
        int index;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation)
            => Task.FromResult(index < steps.Length ? steps[index++](messages) : Done());
    }
}
