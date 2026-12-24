import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §20: how MCP servers are taken over from a project, started, spoken with and kept.
final class McpServerTests: XCTestCase {
    static let tools = ["about", "fail", "refuse", "big", "noisy", "slow", "hang", "die", "last", "child"]
    var base: URL!, home: URL!, project: URL!, bin: URL!, log: URL!
    var path = ""

    /// The odd server lies behind a script on PATH, as npx does.
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-mcp-" + UUID().uuidString).resolvingSymlinksInPath()
        home = base.appendingPathComponent("home"); project = base.appendingPathComponent("project"); bin = base.appendingPathComponent("bin & more"); log = base.appendingPathComponent("starts.log")
        for folder in [home!, project!, bin!] { try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true) }
        try FileManager.default.copyItem(atPath: MasonCoreTests.testServer, toPath: bin.appendingPathComponent("odd.py").path)
        let script = bin.appendingPathComponent("odd-server")
        // python3 may be Xcode's, which starts the real one with variables of its own: the script keeps the PATH it was given.
        try "#!/bin/sh\nODD_PATH=\"$PATH\" python3 \"$(dirname \"$0\")/odd.py\" odd \"$@\"\n".write(to: script, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: script.path)
        path = ProcessInfo.processInfo.environment["PATH"] ?? ""
        use(path: bin.path + ":" + path)
        setenv("MASON_CHECK_WORD", "from the environment", 1)
    }
    override func tearDown() async throws {
        setenv("PATH", path, 1)
        LoginPath.shared = LoginPath()
        unsetenv("MASON_CHECK_WORD")
        await Mcp.stopAll()
        try? FileManager.default.removeItem(at: base)
    }

    /// PATH for this test, as a terminal would give it: no shell is asked for another one.
    func use(path: String) {
        setenv("PATH", path, 1)
        LoginPath.shared = LoginPath(given: path, shells: [], hasTerminal: true)
    }
    func server(_ name: String, _ env: [String: String] = [:]) -> McpServer {
        McpServer(name: name, tools: Self.tools, executable: bin.appendingPathComponent("odd-server").path, env: env.merging(["ODD_LOG": log.path]) { $1 })
    }
    var starts: Int { ((try? String(contentsOf: log, encoding: .utf8)) ?? "").split(separator: "\n").count }
    func call(_ server: McpServer, _ tool: String, _ arguments: [String: Any] = [:]) async throws -> McpResult { try await Mcp.call(server, tool: tool, arguments: arguments, home: home) }
    func text(_ result: McpResult) -> String {
        let content = ((try? JSONSerialization.jsonObject(with: Data(result.text.utf8))) as? [String: Any])?["content"] as? [[String: Any]]
        return content?.first?["text"] as? String ?? ""
    }
    func about(_ server: McpServer, _ name: String = "") async throws -> [String: Any] {
        try JSONSerialization.jsonObject(with: Data(text(try await call(server, "about", ["name": name])).utf8)) as? [String: Any] ?? [:]
    }
    func said(_ work: () async throws -> Void) async -> String {
        do { try await work(); return "" } catch { return (error as? MasonError)?.description ?? "\(error)" }
    }
    func wait(_ seconds: Double) async throws { try await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000)) }
    func gone(_ pid: Int) async throws -> Bool {
        for _ in 0..<50 where ProcessTree.running(pid_t(pid)) { try await wait(0.1) }
        return !ProcessTree.running(pid_t(pid))
    }

    func testProgramsAreFoundOnPathAndGetTheirVariables() async throws {
        XCTAssertEqual(McpEnvironment.find("odd-server"), bin.appendingPathComponent("odd-server").path)
        XCTAssertNil(McpEnvironment.find("no-such-program-here"))
        XCTAssertNil(McpEnvironment.find("odd-server", project: bin), "a program inside the project is passed over")
        var odd = server("odd", ["WORD": "as it is: $PATH & \"more\"", "READ": "${MASON_CHECK_WORD}", "ELSE": "${MASON_CHECK_MISSING:-instead}!"])
        odd.arguments = ["two words", "say \"hi\" & go", "$PATH", "", "it's"]
        let first = try await about(odd, "WORD")
        XCTAssertEqual(first["args"] as? [String], odd.arguments)
        XCTAssertEqual(first["value"] as? String, "as it is: $PATH & \"more\"")
        var value = try await about(odd, "READ")["value"] as? String
        XCTAssertEqual(value, "from the environment")
        value = try await about(odd, "ELSE")["value"] as? String
        XCTAssertEqual(value, "instead!")
        var missing = odd
        missing.env = ["KEY": "${MASON_CHECK_MISSING}"]
        let needs = await said { _ = try await call(missing, "about") }
        XCTAssertEqual(needs, "odd needs the environment variable MASON_CHECK_MISSING, which isn't set.")
        XCTAssertFalse(odd.transport.contains("as it is") || odd.transport.contains("WORD"), "neither names nor values are shown with the command")
        // What lies next to the program is found, as npx finds node.
        use(path: "/usr/bin:/bin")
        value = try await about(server("plain"), "ODD_PATH")["value"] as? String
        XCTAssertEqual(value, "/usr/bin:/bin:" + bin.path)

        let started = text(try await call(odd, "child"))
        let itself = try XCTUnwrap(first["pid"] as? Int), child = try XCTUnwrap(Int(started))
        XCTAssertTrue(ProcessTree.running(pid_t(itself)) && ProcessTree.running(pid_t(child)))
        await Mcp.stopAll()
        let ended = (try await gone(itself), try await gone(child))
        XCTAssertTrue(ended.0 && ended.1, "the script, python and what it started")
    }

    func testVersionsAreAgreedOn() async throws {
        for version in ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"] {
            let offered = try await Mcp.discover(server("known", ["ODD_VERSION": version]), home: home)
            XCTAssertEqual(offered.count, 2, version)
        }
        var words = await said { _ = try await Mcp.discover(server("new", ["ODD_VERSION": "2099-01-01"]), home: home) }
        XCTAssertEqual(words, "This server speaks a version of MCP that Mason doesn't know (2099-01-01).")
        let offered = try await Mcp.discover(server("older", ["ODD_ONLY": "2025-03-26"]), home: home)
        XCTAssertEqual(offered.count, 2, "it refuses, and names a version Mason knows")
        words = await said { _ = try await Mcp.discover(server("newer", ["ODD_ONLY": "2026-07-28"]), home: home) }
        XCTAssertEqual(words, "This server speaks a version of MCP that Mason doesn't know (2026-07-28).")
    }

    func testAnErrorOfOneCallKeepsTheServer() async throws {
        let talk = server("talk"), before = starts
        let pid = try await about(talk)["pid"] as? Int
        let failed = try await call(talk, "fail", ["page": "north"])
        XCTAssertTrue(failed.failed)
        XCTAssertEqual(text(failed), "There is no page named north")
        var words = await said { _ = try await call(talk, "refuse") }
        XCTAssertEqual(words, "talk answered with an error: page must be a number")
        for _ in 0..<4 { _ = try await call(talk, "big", ["size": 400_000]) }
        var now = try await about(talk)["pid"] as? Int
        XCTAssertEqual(now, pid, "after both errors and 1.6 MB of answers")
        XCTAssertEqual(starts, before + 1)
        words = await said { _ = try await call(talk, "big", ["size": 1_100_000]) }
        XCTAssertEqual(words, "The reply from talk is larger than 1 MiB.")
        now = try await about(talk)["pid"] as? Int
        XCTAssertEqual(now, pid)
        for size in [10, 1_200_000] {
            let heard = text(try await call(talk, "noisy", ["size": size]))
            XCTAssertEqual(heard, "heard", "between other messages")
        }
        let heard = try await about(talk)["heard"] as? [[String: Any]] ?? []
        XCTAssertEqual(heard.filter { $0["result"] != nil }.count, 2, "its pings are answered")
        XCTAssertEqual(heard.filter { ($0["error"] as? [String: Any])?["code"] as? Int == -32601 }.count, 2)
    }

    func testARequestThatTakesTooLongLeavesTheServerAndAHangingOneIsStartedAgain() async throws {
        let talk = server("talk")
        var hurried = talk
        hurried.timeoutSeconds = 1
        let one = try await about(talk)["pid"] as? Int
        let pid = try XCTUnwrap(one)
        let words = await said { _ = try await call(hurried, "slow", ["ms": 1400]) }
        XCTAssertEqual(words, "talk did not answer tools/call within 1 seconds.")
        try await wait(0.7)
        var now = try await about(hurried)["pid"] as? Int
        XCTAssertEqual(now, pid, "its late answer is not taken for another")
        let stopped = Task { try await call(talk, "slow", ["ms": 3000]) }
        try await wait(0.3)
        stopped.cancel()
        do { _ = try await stopped.value; XCTFail("a stopped call must end") } catch { XCTAssertTrue(error is CancellationError, "\(error)") }
        try await wait(0.3)
        now = try await about(talk)["pid"] as? Int
        XCTAssertEqual(now, pid)
        _ = await said { _ = try await call(hurried, "hang") }
        now = try await about(hurried)["pid"] as? Int
        XCTAssertNotEqual(now, pid, "one that says nothing any more is started again on the next call")
        let ended = try await gone(pid)
        XCTAssertTrue(ended)
    }

    func testAProgramThatEndsIsStartedAgainOnceForTheNextCall() async throws {
        let talk = server("talk")
        _ = try await about(talk)
        let before = starts
        var words = await said { _ = try await call(talk, "die") }
        XCTAssertEqual(words, "talk stopped before answering tools/call.")
        XCTAssertEqual(starts, before, "the call during which it ends is not sent again")
        var calls = try await about(talk)["calls"] as? Int
        XCTAssertEqual(calls, 1)
        XCTAssertEqual(starts, before + 1)
        _ = try await call(talk, "last")
        try await wait(0.4)
        calls = try await about(talk)["calls"] as? Int
        XCTAssertEqual(calls, 1)
        XCTAssertEqual(starts, before + 2)

        // One that takes long to start, as npx does the first time, goes on starting.
        var slow = server("slow", ["ODD_WAIT": "1500"])
        slow.timeoutSeconds = 1
        let again = starts
        words = await said { _ = try await about(slow) }
        XCTAssertEqual(words, "slow is still starting. Try again in a moment.")
        try await wait(0.9)
        calls = try await about(slow)["calls"] as? Int
        XCTAssertEqual(calls, 1)
        XCTAssertEqual(starts, again + 1)
        var none = server("none")
        none.executable = "/usr/bin/true"
        words = await said { _ = try await about(none) }
        XCTAssertEqual(words, "none stopped before answering initialize.")
    }

    func testSilentServersHoldARequestUpForTheTimeOfOne() async throws {
        defer { Mcp.askedAgain = 60 }
        let http = try AskedServer { _ in Thread.sleep(forTimeInterval: 8); return .init(202) }
        defer { http.stop() }
        var servers = [server("one", ["ODD_WAIT": "60000"]), server("two", ["ODD_WAIT": "60000"]), McpServer(name: "web", endpoint: http.url + "/mcp", tools: Self.tools)]
        for place in servers.indices { servers[place].timeoutSeconds = 4 }
        servers.insert(server("slower", ["ODD_WAIT": "700"]), at: 1)
        servers.append(server("quick"))
        let offered = ["slower about", "slower fail", "quick about", "quick fail"]
        func ask() async -> (names: [String], seconds: Double) {
            let began = Date(), found = await Mcp.nativeTools(servers)
            return (found.map { $0.server.name + " " + $0.tool.name }, Date().timeIntervalSince(began))
        }
        let first = await ask()
        XCTAssertEqual(first.names, offered, "in the order they are registered in")
        XCTAssertLessThan(first.seconds, 8, "side by side")
        let second = await ask()
        XCTAssertEqual(second.names, offered)
        XCTAssertLessThan(second.seconds, 1.9, "they are left alone for a minute")
        Mcp.askedAgain = 0
        let third = await ask()
        XCTAssertEqual(third.names, offered)
        XCTAssertLessThan(third.seconds, 3.5, "then 2 seconds are enough for those that were silent")
    }

    func testAServerThatWasSilentIsFoundOnceItAnswers() async throws {
        defer { Mcp.askedAgain = 60 }
        var late = server("late", ["ODD_WAIT": "2500"])
        late.timeoutSeconds = 1
        let before = await Mcp.nativeTools([late])
        XCTAssertTrue(before.isEmpty)
        try await wait(2)
        Mcp.askedAgain = 0
        let after = await Mcp.nativeTools([late])
        XCTAssertEqual(after.map(\.tool.name), ["about", "fail"])
        XCTAssertEqual(starts, 1)
    }

    func testStopEndsTheWaitForASilentServer() async throws {
        let late = server("late", ["ODD_WAIT": "3500"])
        let asking = Task { await Mcp.nativeTools([late]).count }
        try await wait(0.3)
        var began = Date()
        asking.cancel()
        let stopped = await asking.value
        XCTAssertEqual(stopped, 0)
        XCTAssertLessThan(Date().timeIntervalSince(began), 2.5)
        let next = await Mcp.nativeTools([late])
        XCTAssertEqual(next.count, 2, "it had no time to answer, so the next request asks it again")

        let silent = server("silent", ["ODD_WAIT": "60000"])
        try Mcp.save([silent, late], home: home)
        Mcp.rememberStart(silent, home: home)
        let store = try SessionStore(home: home), model = ScriptedModel([ModelReply(text: "Hello.")])
        let session = try store.create(workspace: try Workspace(path: project.path).root.path, permission: .auto)
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        let run = Task { () -> Session in var working = session; await agent.run(&working, request: "Say hello."); return working }
        try await wait(0.7)
        began = Date()
        run.cancel()
        let ended = await run.value
        XCTAssertLessThan(Date().timeIntervalSince(began), 5)
        XCTAssertEqual(ended.state, "Stopped")
        XCTAssertTrue(model.seen.isEmpty)
    }

    /// Servers are asked side by side, so two sign-ins may be renewed at once. A new one that is lost would have to be made
    /// again by hand.
    func testTwoSignInsRenewedAtOnceAreBothKept() async throws {
        let lock = NSLock()
        var asked = 0
        let http = try AskedServer { request in
            lock.withLock { asked += 1 }
            // Neither gets its answer before both have asked.
            for _ in 0..<300 where lock.withLock({ asked }) < 2 { usleep(10_000) }
            let who = String(decoding: request.body, as: UTF8.self).contains("old-one") ? "one" : "two"
            return .init(200, "{\"access_token\":\"new-\(who)\",\"refresh_token\":\"next-\(who)\",\"expires_in\":3600}", headers: ["Content-Type": "application/json"])
        }
        defer { http.stop() }
        let servers = ["one", "two"].map { McpServer(name: $0, endpoint: "https://\($0).example.com/mcp") }
        var saved: [String: McpOAuth.Saved] = [:]
        for server in servers {
            saved[McpOAuth.key(server)] = McpOAuth.Saved(accessToken: "old", refreshToken: "old-" + server.name, expiresAt: Date(timeIntervalSince1970: 0), clientId: "c", tokenEndpoint: http.url + "/token", endpoint: server.endpoint)
        }
        McpOAuth.store(saved, home: home)
        async let one = McpOAuth.token(for: servers[0], home: home)
        async let two = McpOAuth.token(for: servers[1], home: home)
        let tokens = await [one, two]
        XCTAssertEqual(tokens, ["new-one", "new-two"])
        let kept = McpOAuth.load(home)
        XCTAssertEqual(servers.map { kept[McpOAuth.key($0)]?.refreshToken }, ["next-one", "next-two"])
    }

    func testTheAgentSeesAToolsOwnErrorAsThatStepsResult() async throws {
        try Mcp.save([server("talk")], home: home)
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: project.path).root.path, permission: .auto)
        let arguments = String(decoding: try JSONSerialization.data(withJSONObject: ["server": "talk", "tool": "fail", "arguments_json": "{\"page\":\"north\"}"]), as: UTF8.self)
        let model = ScriptedModel([ModelReply(toolCalls: [ToolCall(id: "m", name: "mcp_call", arguments: arguments)]), ModelReply(text: "No such page.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Look it up")
        XCTAssertEqual(session.activities.last?.state, .failed)
        XCTAssertTrue(session.activities.last?.result.contains("There is no page named north") == true, session.activities.last?.result ?? "")
        let step = Chat.step(ToolCall(id: "m", name: "mcp_call", arguments: ""), arguments: ["server": "talk", "tool": "fail"], state: .failed, result: session.activities.last?.result ?? "")
        XCTAssertEqual(step.outcome, "the tool reported an error")
    }

    func testOverHttpAStreamIsTakenUpAgainAndErrorsAreResults() async throws {
        let lock = NSLock()
        var version = "2025-06-18", refusal: String?, asked = 0, waiting = 0
        let stream = ["Content-Type": "text/event-stream"], plain = ["Content-Type": "application/json"]
        func result(_ id: Int, _ words: String, failed: Bool = false) -> String {
            let value: [String: Any] = ["content": [["type": "text", "text": words]], "isError": failed]
            return String(decoding: try! JSONSerialization.data(withJSONObject: ["jsonrpc": "2.0", "id": id, "result": value] as [String: Any]), as: UTF8.self)
        }
        let http = try AskedServer { request in
            lock.lock(); defer { lock.unlock() }
            let method = request.json["method"] as? String, id = request.json["id"] as? Int ?? 0
            if request.verb == "GET" {
                // Asked again from the last event: one more empty turn, then the answer with the server's own request before it.
                asked += 1
                if asked == 1 { return .init(200, "id: e2\nretry: 100\ndata:\n\n", headers: stream) }
                return .init(200, "id: e3\ndata: {\"jsonrpc\":\"2.0\",\"id\":\"own\",\"method\":\"ping\"}\n\nid: e4\ndata: \(result(waiting, "in the end"))\n\n", headers: stream)
            }
            guard request.verb == "POST", let method, id != 0 else { return .init(202) }
            if method == "initialize" {
                if let refusal { return .init(400, refusal, headers: plain) }
                return .init(200, "{\"jsonrpc\":\"2.0\",\"id\":\(id),\"result\":{\"protocolVersion\":\"\(version)\",\"capabilities\":{}}}", headers: plain.merging(["Mcp-Session-Id": "s1"]) { $1 })
            }
            waiting = id
            switch (request.json["params"] as? [String: Any])?["name"] as? String {
            case "fail": return .init(200, result(id, "no such page", failed: true), headers: plain)
            case "refuse": return .init(400, #"{"jsonrpc":"2.0","id":null,"error":{"code":-32602,"message":"page must be a number"}}"#, headers: plain)
            case "big": return .init(200, "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\",\"params\":{\"data\":\"" + String(repeating: "y", count: 1_200_000) + "\"}}\r\n\r\ndata: \(result(id, "small"))\r\n\r\n", headers: stream)
            case "die": return .init(200, "data: {\"jsonrpc\"", headers: stream, length: 900)
            default: return .init(200, "id: e1\nretry: 100\ndata:\n\n", headers: stream)
            }
        }
        defer { http.stop() }
        let web = McpServer(name: "web", endpoint: http.url + "/mcp", tools: Self.tools, headers: ["X-Key": "${MASON_CHECK_WORD}"])
        let answer = text(try await call(web, "about"))
        XCTAssertEqual(answer, "in the end")
        for _ in 0..<50 where http.requests.last?.verb != "DELETE" { try await wait(0.1) }
        let seen = http.requests
        XCTAssertTrue(seen.allSatisfy { $0.headers["x-key"] == "from the environment" })
        XCTAssertTrue(seen.allSatisfy { ($0.headers["mcp-protocol-version"] == "2025-06-18") == ($0.json["method"] as? String != "initialize") })
        XCTAssertEqual(seen.filter { $0.verb == "GET" }.map { $0.headers["last-event-id"] }, ["e1", "e2"])
        XCTAssertTrue(seen.filter { $0.verb == "GET" || $0.verb == "DELETE" }.allSatisfy { $0.headers["mcp-session-id"] == "s1" })
        XCTAssertTrue(seen.contains { $0.json["id"] as? String == "own" && $0.json["result"] != nil }, "its ping is answered")

        let failed = try await call(web, "fail")
        XCTAssertTrue(failed.failed)
        XCTAssertEqual(text(failed), "no such page")
        var words = await said { _ = try await call(web, "refuse") }
        XCTAssertEqual(words, "web answered with an error: page must be a number")
        let small = text(try await call(web, "big"))
        XCTAssertEqual(small, "small", "only the answer has a size limit, not what comes before it")
        words = await said { _ = try await call(web, "die") }
        XCTAssertEqual(words, "web stopped before answering tools/call.")
        lock.withLock { version = "2099-01-01" }
        words = await said { _ = try await call(web, "fail") }
        XCTAssertEqual(words, "This server speaks a version of MCP that Mason doesn't know (2099-01-01).")
        lock.withLock { refusal = #"{"jsonrpc":"2.0","id":1,"error":{"code":-32022,"message":"Unsupported protocol version","data":{"supported":["2026-07-28"],"requested":"2025-11-25"}}}"# }
        words = await said { _ = try await call(web, "fail") }
        XCTAssertEqual(words, "This server speaks a version of MCP that Mason doesn't know (2026-07-28).")
        words = await said { _ = try await call(McpServer(name: "gone", endpoint: "http://127.0.0.1:9/mcp", tools: ["about"]), "about") }
        XCTAssertEqual(words, "gone could not be reached.")
    }

    func testAProjectsServersComeWithWhatTheyNeedAndTheOthersAreNamed() throws {
        func write(_ name: String, _ text: String) throws {
            let file = project.appendingPathComponent(name)
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try text.write(to: file, atomically: true, encoding: .utf8)
        }
        XCTAssertEqual(try Mcp.importProject(project, home: home), "This project has no .mcp.json.")
        try write(".mcp.json", "{ \"mcpServers\": ")
        XCTAssertEqual(try Mcp.importProject(project, home: home), "This project's .mcp.json can't be read.")
        try write("tools/own", ""); try write("server.js", "")
        try write(".mcp.json", #"""
        {"mcpServers":{
            "github":{"command":"odd-server","args":["-y","@example/github",8],"env":{"GITHUB_TOKEN":"ghp_secret","PORT":3000,"FAST":true,"LEVEL":"${MASON_CHECK_LEVEL:-info}"},"cwd":"."},
            "bad":{"command":"no-such-program-here"},
            "own":{"command":"./tools/own"},
            "old":{"type":"sse","url":"https://example.com/sse"},
            "empty":{},
            "list":{"command":"cat","args":[["x"]]},
            "docs":{"type":"http","url":"https://docs.example.com/mcp","headers":{"Authorization":"Bearer ${DOCS_KEY}"}},
            "local":{"command":"cat","args":["server.js"]}
        }}
        """#)
        XCTAssertEqual(Mcp.importable(project, home: home).map(\.name), ["docs", "github", "local"])
        let words = try Mcp.importProject(project, home: home)
        XCTAssertEqual(words, """
        Registered docs, github, local from .mcp.json. No tools are allowed yet: choose them with /mcp allow NAME TOOL… in mason.
        Also took over FAST, GITHUB_TOKEN and PORT. They are kept in Mason's data folder on this computer.
        DOCS_KEY and MASON_CHECK_LEVEL are read from your environment when the server starts.
        Mason doesn't use these settings of github: cwd.
        The argument server.js of local is a file in this project. Give its full path, or the server won't find it.
        Not registered: bad (no-such-program-here was not found on this computer); empty (it names no program and no address); list (one of its arguments is not text); old (Mason doesn't know its connection type, sse); own (./tools/own is a program of this project, so add the server yourself with the program's full path)
        """)
        let github = try XCTUnwrap(try Mcp.all(home: home).first { $0.name == "github" })
        XCTAssertEqual(github.executable, bin.appendingPathComponent("odd-server").path)
        XCTAssertEqual(github.arguments, ["-y", "@example/github", "8"])
        XCTAssertEqual(github.env, ["GITHUB_TOKEN": "ghp_secret", "PORT": "3000", "FAST": "true", "LEVEL": "${MASON_CHECK_LEVEL:-info}"])
        XCTAssertTrue(try Mcp.importProject(project, home: home).hasPrefix("Not registered: "))
        let many = Dictionary(uniqueKeysWithValues: (10..<25).map { ("n\($0)", ["command": "cat"]) })
        try write(".mcp.json", String(decoding: try JSONSerialization.data(withJSONObject: ["mcpServers": many]), as: UTF8.self))
        XCTAssertTrue(try Mcp.importProject(project, home: home).contains("n23 (Mason keeps at most 16 servers)"))
        XCTAssertEqual(try Mcp.all(home: home).count, 16)
    }

    func testWhatIsSavedStaysGoodAndAProgramThatIsGoneStopsItsOwnServerOnly() throws {
        var plain = McpServer(name: "plain", executable: "/bin/cat", arguments: ["-u"])
        try Mcp.save([plain], home: home)
        XCTAssertFalse(try String(contentsOf: Mcp.file(home), encoding: .utf8).contains("Env"), "older versions read the same file")
        // What 2.38.2 remembered of a program without variables still counts.
        var hash: UInt64 = 1469598103934665603
        for byte in "/bin/cat\u{1f}-u".utf8 { hash ^= UInt64(byte); hash = hash &* 1099511628211 }
        try JSONSerialization.data(withJSONObject: ["plain": String(format: "%016llx", hash)]).write(to: Mcp.startedFile(home))
        XCTAssertTrue(Mcp.startApproved(plain, home: home))
        var keyed = plain
        keyed.env = ["A": "b"]
        XCTAssertFalse(Mcp.startApproved(keyed, home: home), "new variables ask again")

        let program = bin.appendingPathComponent("gone").path
        try FileManager.default.copyItem(atPath: "/bin/cat", toPath: program)
        var gone = McpServer(name: "gone", executable: program, arguments: [])
        try Mcp.save([plain, gone], home: home)
        try FileManager.default.removeItem(atPath: program)
        plain.tools = ["about"]
        try Mcp.save([plain, gone], home: home)
        XCTAssertEqual(try Mcp.all(home: home).first?.tools, ["about"])
        XCTAssertEqual(Mcp.enabled(home: home).map(\.name), ["plain"])
        gone.tools = ["about"]
        XCTAssertThrowsError(try Mcp.save([plain, gone], home: home), "a change to itself is still checked")
    }

    func testServersAreTypedWithTheirVariables() throws {
        XCTAssertEqual(try McpEnvironment.parse("A=1\n\n B = two words \nURL=https://x/?a=b"), ["A": "1", "B": "two words", "URL": "https://x/?a=b"])
        XCTAssertNil(try McpEnvironment.parse(" \n"))
        XCTAssertThrowsError(try McpEnvironment.parse("no value")) { XCTAssertEqual("\($0)", "Write each variable as NAME=value.") }
        XCTAssertThrowsError(try Mcp.validate(McpServer(name: "x", executable: "/bin/cat", env: ["A B": "1"]))) { XCTAssertEqual("\($0)", "\"A B\" is not a name for an environment variable.") }
        XCTAssertEqual(McpEnvironment.words(#"a "b c" 'd e' f\ g "h\"i" "" C:\x"#), ["a", "b c", "d e", "f g", "h\"i", "", "C:x"])
        let entered = try McpEnvironment.typed(McpEnvironment.words(#"gh --env TOKEN=${GH_TOKEN} -e "NOTE=two words" odd-server -y "a b" --env X=1"#))
        XCTAssertEqual(entered.executable, bin.appendingPathComponent("odd-server").path)
        XCTAssertEqual(entered.arguments, ["-y", "a b", "--env", "X=1"])
        XCTAssertEqual(entered.env, ["TOKEN": "${GH_TOKEN}", "NOTE": "two words"])
        XCTAssertEqual(McpEnvironment.names(entered), "NOTE, TOKEN")
        let web = try McpEnvironment.typed(McpEnvironment.words(#"web https://example.com/mcp --header "Authorization: Bearer abc" --timeout 45"#))
        XCTAssertEqual(web.headers, ["Authorization": "Bearer abc"])
        XCTAssertEqual(web.timeoutSeconds, 45)
        XCTAssertThrowsError(try McpEnvironment.typed(["gh", "no-such-program-here"])) { XCTAssertEqual("\($0)", "no-such-program-here was not found on this computer.") }
        XCTAssertThrowsError(try McpEnvironment.typed(["gh"]))
    }

    func testAnAuthorizationServerWithAPathIsAskedWhereItSaysWhatItOffers() {
        XCTAssertEqual(McpOAuth.metadataPlaces("https://auth.example.com/tenant1"), [
            "https://auth.example.com/.well-known/oauth-authorization-server/tenant1", "https://auth.example.com/.well-known/openid-configuration/tenant1", "https://auth.example.com/tenant1/.well-known/openid-configuration",
        ])
        XCTAssertEqual(McpOAuth.metadataPlaces("https://auth.example.com:8443"), ["https://auth.example.com:8443/.well-known/oauth-authorization-server", "https://auth.example.com:8443/.well-known/openid-configuration"])
    }
}
