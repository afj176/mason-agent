import XCTest
@testable import MasonCore

/// Regressions from a real local-model run: a read cycle that ran to the step limit with nothing changing, and a
/// WebGL page that drew a black canvas while nothing could tell. The same cases as Windows' AgentRunChecks.
final class AgentRunTests: XCTestCase {
    var folder: URL!
    var home: URL!

    // A full-screen quad whose colour follows the screen position: many colours.
    static let drawingWebgl = """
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
        """

    // The shape of the model's page: a projection matrix that is never set, so every vertex collapses and the canvas stays black.
    static let blackWebgl = """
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
        """

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-agent-run-" + UUID().uuidString)
        folder = base.appendingPathComponent("ocean-time"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try #"<!doctype html><canvas id="moonlight"></canvas><script src="moonlight.js"></script>"#.write(to: folder.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
        try "const c = 1;".write(to: folder.appendingPathComponent("moonlight.js"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func session(_ permission: Permission) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }

    static func raw(_ name: String, _ arguments: String) -> ModelReply { ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: arguments)]) }

    func testAListReadReadCycleWithNothingChangingStopsOnTheThirdIdenticalCall() async throws {
        var (store, session) = try session(.reviewEdits)
        let round = [Self.raw("list_files", #"{"path":"."}"#), Self.raw("read_file", #"{"path":"index.html"}"#), Self.raw("read_file", #"{"path":"moonlight.js"}"#)]
        // Spacing differs on the second round's listing, as the model's own calls did.
        let replies = (0..<30).map { $0 == 3 ? Self.raw("list_files", #"{ "path" : "." }"#) : round[$0 % 3] }
        let model = ScriptedModel(replies)
        await Agent(store: store, model: model, approve: { _ in XCTFail("reads must not ask"); return false }, emit: { _ in }).run(&session, request: "Look at the site.")
        XCTAssertEqual(model.seen.count, 7, "the request stops on the seventh call, not at the step limit")
        XCTAssertEqual(session.state, "Stopped")
        XCTAssertEqual(session.ending?.code, "model_loop")
        XCTAssertEqual(session.activities.filter { $0.state == .skipped }.count, 1)
        XCTAssertEqual(session.repeatStop?.tool, "list_files")
        XCTAssertEqual(session.repeatStop?.times, 3)
        // The second round warned the model, once per read, before Mason stopped it; the first round did not.
        let tools = session.messages.filter { $0.role == "tool" }
        XCTAssertEqual(tools.map { $0.content.hasSuffix("\n\n" + RepeatStop.unchangedReadWarning) }, [false, false, false, true, true, true, false])
        XCTAssertEqual(tools.last?.content, RepeatStop.result)
        XCTAssertFalse(session.activities.contains { $0.result.contains("Mason will not run") })
    }

    func testReadingAgainAfterEachEditIsNotALoop() async throws {
        var (store, session) = try session(.workspaceEdits)
        var replies: [ModelReply] = []
        for step in 0..<4 {
            replies.append(Self.raw("read_file", #"{"path":"index.html"}"#))
            replies.append(call("write_file", ["path": "moonlight.js", "content": "const c = \(step);\n"]))
        }
        replies.append(ModelReply(text: "Done."))
        let model = ScriptedModel(replies)
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Update moonlight.js step by step.")
        XCTAssertNil(session.repeatStop)
        XCTAssertEqual(model.seen.count, 9)
        XCTAssertFalse(session.activities.contains { $0.state == .skipped })
        XCTAssertFalse(session.messages.contains { $0.content.contains(RepeatStop.unchangedReadWarning) })
    }

    func testAWebGLRequestGetsACanvasCheckWithNoModel() async throws {
        let workspace = try Workspace(path: folder.path)
        let plan = await Derived.prepare("build a website that uses WebGL", workspace: workspace, model: nil)
        XCTAssertEqual(plan.checks, [DerivedCheck(unit: 1, feature: "build a website that uses WebGL", kind: "browser_canvas", path: "index.html", expected: Derived.canvasExpected)])
        XCTAssertEqual(plan.brief, "Mason will check these itself when you say you are done:\n- index.html has a visible canvas that draws at least two colours")
        // A planner's canvas check describes what is drawn; it is kept only when the request is about a canvas.
        let proposed = DerivedCheck(unit: 1, feature: "The sea", kind: "browser_canvas", path: "index.html", expected: "Waves move across the sea")
        XCTAssertTrue(Derived.valid(proposed, unit: "draw the sea with a shader", request: "draw the sea with a shader", workspace: workspace))
        XCTAssertFalse(Derived.valid(proposed, unit: "show the tide times", request: "show the tide times", workspace: workspace))
        XCTAssertTrue(Derived.plannerPrompt.contains("browser_canvas checks that a visible canvas"))
    }

    // The model's page with its line breaks escaped twice: literal backslash-n everywhere, no real newline.
    static let escapedTwice = #"<!DOCTYPE html>\n<html lang="en">\n<head>\n    <style>\n        body { margin: 0; }\n    </style>\n</head>\n<body><canvas></canvas></body>\n</html>"#

    func testDoubleEscapedMarkupIsRecognisedAndOtherTextIsLeftAlone() {
        XCTAssertTrue(Agent.escapedTwice("index.html", Self.escapedTwice))
        XCTAssertFalse(Agent.escapedTwice("index.html", Self.escapedTwice.replacingOccurrences(of: #"\n"#, with: "\n")))
        XCTAssertFalse(Agent.escapedTwice("app.min.js", #"console.log("a\nb");alert("c\nd");var s="e\nf";function g(){return 1}"#))
        XCTAssertFalse(Agent.escapedTwice("data.json", #"{"text":"a\n  b\n  c\n  d","more":"padding to forty chars"}"#))
    }

    func testADoubleEscapedWriteIsRefusedAndWritesNothing() async throws {
        var (store, session) = try session(.workspaceEdits)
        let page = folder.appendingPathComponent("page.html")
        await Agent(store: store, model: ScriptedModel([call("write_file", ["path": "page.html", "content": Self.escapedTwice]), ModelReply(text: "Done.")]),
                    approve: { _ in true }, emit: { _ in }).run(&session, request: "Create page.html with a canvas.")
        XCTAssertEqual(session.activities.first?.state, .failed)
        XCTAssertEqual(session.activities.first?.result, Agent.escapedTwiceMessage)
        XCTAssertTrue(Agent.escapedTwiceMessage.hasPrefix(#"Not written: this text has no real line breaks but contains literal \n sequences"#))
        XCTAssertTrue(Agent.escapedTwiceMessage.hasSuffix(#"(a single \n in the JSON string, not \\n)."#))
        XCTAssertTrue(session.messages.contains { $0.role == "tool" && $0.content.contains("escaped twice") })
        XCTAssertFalse(FileManager.default.fileExists(atPath: page.path))
    }

    func testTheBrowserPassesADrawingWebGLPageAndFailsABlackOne() async throws {
        guard BrowserCheck.findBrowser() != nil else { throw XCTSkip("No Chromium-family browser on this computer.") }
        try Self.drawingWebgl.write(to: folder.appendingPathComponent("sea.html"), atomically: true, encoding: .utf8)
        try Self.blackWebgl.write(to: folder.appendingPathComponent("black.html"), atomically: true, encoding: .utf8)
        let drawing = DerivedCheck(unit: 1, feature: "Waves", kind: "browser_canvas", path: "sea.html", expected: Derived.canvasExpected)
        let black = DerivedCheck(unit: 2, feature: "Moonlight", kind: "browser_canvas", path: "black.html", expected: Derived.canvasExpected)
        let results = try await Derived.verify(DerivedPlan(units: ["Waves", "Moonlight"], checks: [drawing, black]), workspace: try Workspace(path: folder.path))
        XCTAssertEqual(results[0].state, "passed", results[0].detail)
        XCTAssertTrue(results[0].detail.hasPrefix("canvas #sea draws"), results[0].detail)
        XCTAssertEqual(results[1].state, "failed", results[1].detail)
        XCTAssertTrue(results[1].detail.contains("Canvas #moonlight shows a single colour at 1280px"), results[1].detail)
    }
}
