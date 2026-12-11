using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>Regressions from a real Qwen3 Coder run on 2026-11-28: a read cycle that ran to the step limit and a WebGL
/// page that drew nothing.</summary>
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

        // 1. A read cycle with nothing changing stops on the fifth identical read when nobody is watching (§5), not at the step limit.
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
            if (CodeProtocol.LastSaved(messages)!.Content.Contains(CodeEngine.RepeatNote)) warned ??= CodeProtocol.LastSaved(messages)!.Content;
            // Spacing and key order differ on the second round, as the model's own calls did.
            return i == 3 ? Tool("list_files", new { limit = 1000, path = "." }) : round[i % 3](messages);
        })).ToArray();
        await new CodeEngine(store, new Actions(steps), (_, _) => throw new Exception("Unexpected approval"), () => { }) { Unattended = true }.Run(cycling, "Look at the site.", default);
        check(cycling.State == "Stopped" && cycling.RepeatStop?.Tool == "list_files" && calls == 13 && cycling.Activities.Count(a => a.State == "Skipped") == 1,
            "an unattended list/read/read cycle with nothing changing stops on the fifth identical read instead of running to the step limit");
        check(warned != null, "the third identical read in a cycle tells the model before Mason stops it");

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

        // 3. A WebGL or canvas page is checked by what the canvas draws.
        bool Throws(string sample, string text) { try { CodeIsolatedBrowser.CanvasVerdict(sample, 1280); return false; } catch (InvalidDataException e) { return e.Message.Contains(text); } }
        check(Throws("""{"webgl":"ok","canvases":[{"id":"moonlight","colors":1}]}""", "single colour") &&
              Throws("""{"webgl":"","canvases":[]}""", "No visible canvas") &&
              Throws("""{"webgl":"unavailable","canvases":[{"id":"","colors":0}]}""", "could not provide it") &&
              CodeIsolatedBrowser.CanvasVerdict("""{"webgl":"ok","canvases":[{"id":"sea","colors":64}]}""", 1280) == "canvas #sea draws 64+ colours",
            "the canvas verdict names a blank canvas, a missing canvas and a browser without WebGL apart");

        var web = Directory.CreateDirectory(Path.Combine(area, "web")).FullName;
        File.WriteAllText(Path.Combine(web, "sea.html"), DrawingWebgl);
        File.WriteAllText(Path.Combine(web, "black.html"), BlackWebgl);
        var scope = new CodeWorkspace(web);
        CodePageCheck.Step[] draws = [new("expect_canvas", null, null, null, null)];
        var drawing = await CodePageCheck.Run(scope, "sea.html", draws, default);
        var black = await CodePageCheck.Run(scope, "black.html", draws, default);
        check(drawing.Passed, "Edge passes a WebGL page that draws: " + drawing.Canvas);
        check(!black.Passed && black.Steps[^1].Detail.Contains("single colour"), "Edge fails a WebGL page whose canvas stays black: " + black.Steps[^1].Detail);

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

        check(ModelRecords.Outcome(CodeRunEnding.ModelLoop, "Stopped") == "stopped" && ModelRecords.Outcome(CodeRunEnding.ModelStuck, "Blocked") == "stopped" &&
              ModelRecords.Outcome(CodeRunEnding.Done, "Completed") == "completed", "a run Mason stopped for looping counts as stopped in the model's record, not failed");

    }

    sealed class Actions(Func<IReadOnlyList<CodeMessage>, CodeAction>[] steps) : ICodeModel
    {
        int index;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation)
            => Task.FromResult(index < steps.Length ? steps[index++](messages) : Done());
    }
}
