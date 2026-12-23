import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// A model server that answers each request with the next raw HTTP response in its list, then closes the connection.
final class CannedHTTPServer: @unchecked Sendable {
    let port: Int
    private let listener: Int32
    private let lock = NSLock()
    private var answers: [String]
    private(set) var requests = 0

    init(_ answers: [String]) throws {
        self.answers = answers
        #if canImport(Darwin)
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        #else
        let descriptor = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #endif
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = 0
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(descriptor, $0, &length) } }
        guard descriptor >= 0, bound == 0, named == 0, listen(descriptor, 16) == 0 else { throw MasonError("The canned server could not start.") }
        listener = descriptor
        port = Int(UInt16(bigEndian: address.sin_port))
        Thread { [self] in serve() }.start()
    }

    var url: String { "http://127.0.0.1:\(port)" }
    var count: Int { lock.lock(); defer { lock.unlock() }; return requests }
    /// Replaces the answers still to give (for answers that hold the server's own address).
    func set(_ answers: [String]) { lock.lock(); self.answers = answers; lock.unlock() }

    static func json(_ body: String) -> String {
        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n" + body
    }

    func stop() {
        #if canImport(Darwin)
        shutdown(listener, SHUT_RDWR)
        #else
        shutdown(listener, Int32(SHUT_RDWR))
        #endif
        close(listener)
    }

    private func serve() {
        while true {
            let client = accept(listener, nil, nil)
            if client < 0 { return }
            #if canImport(Darwin)
            var on: Int32 = 1
            setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
            #endif
            Thread { [self] in handle(client); close(client) }.start()
        }
    }

    private func handle(_ client: Int32) {
        var received = Data()
        var buffer = [UInt8](repeating: 0, count: 65536)
        var headerEnd: Range<Data.Index>?
        while headerEnd == nil {
            let read = recv(client, &buffer, buffer.count, 0)
            if read <= 0 { return }
            received.append(contentsOf: buffer[0..<read])
            headerEnd = received.range(of: Data("\r\n\r\n".utf8))
        }
        let head = String(decoding: received[..<headerEnd!.lowerBound], as: UTF8.self)
        let length = head.components(separatedBy: "\r\n").first { $0.lowercased().hasPrefix("content-length:") }.flatMap { Int($0.split(separator: ":")[1].trimmingCharacters(in: .whitespaces)) } ?? 0
        while received.count - headerEnd!.upperBound < length {
            let read = recv(client, &buffer, buffer.count, 0)
            if read <= 0 { return }
            received.append(contentsOf: buffer[0..<read])
        }
        lock.lock()
        requests += 1
        let answer = answers.isEmpty ? CannedHTTPServer.status(500) : answers.removeFirst()
        lock.unlock()
        let bytes = [UInt8](answer.utf8)
        var sent = 0
        while sent < bytes.count {
            let wrote = bytes[sent...].withUnsafeBufferPointer { pointer -> Int in
                #if canImport(Darwin)
                return Darwin.send(client, pointer.baseAddress, pointer.count, 0)
                #else
                return Glibc.send(client, pointer.baseAddress, pointer.count, Int32(MSG_NOSIGNAL))
                #endif
            }
            if wrote <= 0 { return }
            sent += wrote
        }
    }

    static func status(_ code: Int, retryAfter: Int? = nil) -> String {
        let body = "{\"error\":\"busy\"}"
        return "HTTP/1.1 \(code) Busy\r\nContent-Type: application/json\r\nContent-Length: \(body.utf8.count)\r\n" + (retryAfter.map { "Retry-After: \($0)\r\n" } ?? "") + "Connection: close\r\n\r\n" + body
    }

    /// An event stream with these text pieces; `ended` false leaves off the finish reason and [DONE].
    static func stream(_ pieces: [String], ended: Bool = true) -> String {
        var body = ""
        for piece in pieces {
            let event = ["choices": [["index": 0, "delta": ["content": piece]]]]
            body += "data: " + String(decoding: try! JSONSerialization.data(withJSONObject: event), as: UTF8.self) + "\n\n"
        }
        if ended { body += "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n" }
        return "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n" + body
    }
}

final class HarnessParityTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-parity-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws {
        OpenAIClient.backoff = [1, 2, 4, 8, 16]
        try? FileManager.default.removeItem(at: folder.deletingLastPathComponent())
    }

    func write(_ path: String, _ text: String, in root: URL? = nil) throws {
        let url = (root ?? folder).appendingPathComponent(path)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: url, atomically: true, encoding: .utf8)
    }

    // MARK: §1 ignore rules

    func testNestedGitignoreNegationExcludeAndMasonignore() throws {
        try write("app.js", "x")
        try write("build/out.js", "x")
        try write("logs/a.log", "x")
        try write("logs/keep.log", "x")
        try write("src/gen/made.ts", "x")
        try write("src/main.ts", "x")
        try write("notes/private.md", "x")
        try write("tmp.bak", "x")
        try write(".gitignore", "build/\n*.log\n!keep.log\n")
        try write("src/.gitignore", "gen/\n")
        try write(".masonignore", "notes/\n")
        try write(".git/info/exclude", "*.bak\n")
        try write("excludes", "app.js\n", in: home)
        try write(".gitconfig", "[core]\n\texcludesFile = " + home.appendingPathComponent("excludes").path + "\n", in: home)
        let rules = IgnoreRules(root: folder, home: home.path)
        XCTAssertTrue(rules.ignored("build/out.js", isFolder: false))
        XCTAssertTrue(rules.ignored("logs/a.log", isFolder: false))
        XCTAssertFalse(rules.ignored("logs/keep.log", isFolder: false), "a later ! rule lets a file back in")
        XCTAssertTrue(rules.ignored("src/gen/made.ts", isFolder: false), "a nested .gitignore applies below its folder")
        XCTAssertFalse(rules.ignored("src/main.ts", isFolder: false))
        XCTAssertTrue(rules.ignored("notes/private.md", isFolder: false), ".masonignore counts")
        XCTAssertTrue(rules.ignored("tmp.bak", isFolder: false), ".git/info/exclude counts")
        XCTAssertTrue(rules.ignored("app.js", isFolder: false), "the global excludes file counts")
        XCTAssertTrue(rules.ignored(".git/config", isFolder: false))
    }

    func testIgnoredPathsAreLeftOutOfListingButStillRead() throws {
        try write("node_modules/dep/index.js", "module.exports = 1")
        try write("dist/app.js", "built")
        try write("main.js", "x")
        try write(".gitignore", "dist/\n")
        let workspace = try Workspace(path: folder.path)
        let listed = try workspace.files().paths
        XCTAssertTrue(listed.contains("node_modules/dep/index.js"), "no hard-coded build folders")
        XCTAssertFalse(listed.contains("dist/app.js"))
        XCTAssertEqual(try workspace.read("dist/app.js"), "built")
        XCTAssertThrowsError(try workspace.resolve(".env"), "secrets are still refused by name")
    }

    // MARK: §2 model server drops

    func testDropsAreRetriedAndThePartialReplyDiscarded() async throws {
        OpenAIClient.backoff = [0, 0, 0, 0, 0]
        let server = try CannedHTTPServer([
            CannedHTTPServer.status(500, retryAfter: 0),
            CannedHTTPServer.stream(["half "], ended: false),
            CannedHTTPServer.status(429, retryAfter: 0),
            CannedHTTPServer.stream(["whole ", "answer"]),
        ])
        defer { server.stop() }
        let model = try OpenAIClient(ModelEndpoint(url: server.url, model: "canned"))
        var seen = ""
        let reply = try await model.stream(messages: [ChatMessage(role: "user", content: "hi")], tools: []) { delta in
            if case .text(let piece) = delta { seen += piece }
        }
        XCTAssertEqual(reply.text, "whole answer", "the cut-off reply is thrown away")
        XCTAssertEqual(server.count, 4)
        XCTAssertTrue(seen.hasSuffix("whole answer"))
    }

    func testRetryAfterWinsOverTheBackoff() async throws {
        OpenAIClient.backoff = [30, 30, 30, 30, 30]
        let server = try CannedHTTPServer([CannedHTTPServer.status(503, retryAfter: 0), CannedHTTPServer.stream(["ok"])])
        defer { server.stop() }
        let model = try OpenAIClient(ModelEndpoint(url: server.url, model: "canned"))
        let started = Date()
        let reply = try await model.stream(messages: [ChatMessage(role: "user", content: "hi")], tools: []) { _ in }
        XCTAssertEqual(reply.text, "ok")
        XCTAssertLessThan(Date().timeIntervalSince(started), 10)
    }

    func testAStepThatKeepsDroppingPausesWithContinue() async throws {
        OpenAIClient.backoff = [0, 0]
        let server = try CannedHTTPServer([])
        defer { server.stop() }
        let model = try OpenAIClient(ModelEndpoint(url: server.url, model: "canned"))
        do {
            _ = try await model.stream(messages: [ChatMessage(role: "user", content: "hi")], tools: []) { _ in }
            XCTFail("the server never answers")
        } catch let error as MasonError {
            XCTAssertTrue(error.dropped)
        }
        XCTAssertEqual(server.count, 3, "the first try and two retries")

        var dropped = MasonError("The model server returned HTTP 500.")
        dropped.dropped = true
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        session.turns.append(Turn(request: "earlier"))
        await Agent(store: store, model: ThrowingModel(dropped), approve: { _ in true }, emit: { _ in }).run(&session, request: "Do it")
        XCTAssertEqual(session.ending?.code, "model_dropped")
        XCTAssertEqual(session.state, "Stopped")
        XCTAssertTrue(Agent.continuable(session), "Continue asks the step again")

        // A refused connection or a 4xx is not retried: the run ends as model_unavailable, without Continue.
        let refused = try OpenAIClient(ModelEndpoint(url: "http://127.0.0.1:9", model: "none"))
        let tried = Date()
        do { _ = try await refused.stream(messages: [ChatMessage(role: "user", content: "hi")], tools: []) { _ in }; XCTFail("nothing listens there") }
        catch let error as MasonError { XCTAssertFalse(error.dropped); XCTAssertTrue(error.modelUnavailable) }
        XCTAssertLessThan(Date().timeIntervalSince(tried), 5, "no backoff for a refused connection")
        var unavailable = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        unavailable.turns.append(Turn(request: "earlier"))
        await Agent(store: store, model: ThrowingModel(MasonError.unavailable("The model server returned HTTP 404.")), approve: { _ in true }, emit: { _ in }).run(&unavailable, request: "Do it")
        XCTAssertEqual(unavailable.ending?.code, "model_unavailable")
        XCTAssertEqual(unavailable.state, "Failed")
        XCTAssertFalse(Agent.continuable(unavailable))
        XCTAssertEqual(RunEnding.style("model_dropped")?.headline, "Paused: the model server dropped")
    }

    // MARK: §3 tool calls written as text

    func testMarkersComeFromTheChatTemplate() {
        let qwen = "{%- if tool_calls %}<tool_call>\n{{ tool_call | tojson }}\n</tool_call>{%- endif %}"
        XCTAssertEqual(ToolCallRecovery.markers(fromTemplate: qwen), [CallMarkers(open: "<tool_call>", close: "</tool_call>")])
        let lfm = "<|tool_call_start|>[{{ name }}(...)]<|tool_call_end|>"
        XCTAssertEqual(ToolCallRecovery.markers(fromTemplate: lfm), [CallMarkers(open: "<|tool_call_start|>", close: "<|tool_call_end|>")])
        let mistral = "{{ '[TOOL_CALLS]' + tool_calls | tojson }}"
        XCTAssertEqual(ToolCallRecovery.markers(fromTemplate: mistral), [CallMarkers(open: "[TOOL_CALLS]", close: nil)])

        let text = "<|tool_call_start|>{\"name\": \"read_file\", \"arguments\": {\"path\": \"a.txt\"}}<|tool_call_end|>"
        XCTAssertNil(ToolCallRecovery.recover(from: text, tools: Agent.tools).flatMap { $0.name == "read_file" ? nil : $0 })
        XCTAssertEqual(ToolCallRecovery.recover(from: text, tools: Agent.tools, markers: ToolCallRecovery.markers(fromTemplate: lfm))?.name, "read_file")
        let listed = "[TOOL_CALLS][{\"name\": \"read_file\", \"arguments\": {\"path\": \"a.txt\"}}, {\"name\": \"list_files\", \"arguments\": {}}]"
        XCTAssertEqual(ToolCallRecovery.recoverAll(from: listed, tools: Agent.tools, markers: ToolCallRecovery.markers(fromTemplate: mistral)).calls.map(\.name), ["read_file", "list_files"])
    }

    func testParameterBodiesSeveralCallsAndRepair() throws {
        let qwenCoder = """
        I'll look first.
        <tool_call>
        <function=read_file>
        <parameter=path>
        src/app.py
        </parameter>
        <parameter=limit>
        40
        </parameter>
        </function>
        </tool_call>
        <tool_call>
        {"name": "search_files", "arguments": {"pattern": "def main",}}
        </tool_call>
        """
        let found = ToolCallRecovery.recoverAll(from: qwenCoder, tools: Agent.tools)
        XCTAssertEqual(found.calls.map(\.name), ["read_file", "search_files"])
        let first = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(found.calls[0].arguments.utf8)) as? [String: Any])
        XCTAssertEqual(first["path"] as? String, "src/app.py")
        XCTAssertEqual(first["limit"] as? Int, 40)
        XCTAssertEqual(ToolCallRecovery.repair("```json\n{\"path\": \"a.txt\", \"text\": \"hi"), "{\"path\":\"a.txt\",\"text\":\"hi\"}")
        XCTAssertEqual(ToolCallRecovery.repair("{\"a\": [1, 2,], }"), "{\"a\":[1,2]}")
        XCTAssertNil(ToolCallRecovery.repair("not json"))
    }

    func testAnUnreadableCallGoesBackWithTheReasonAtLeastTwice() async throws {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        let broken = ModelReply(text: "<tool_call>\nplease read the file\n</tool_call>")
        let model = ScriptedModel([broken, broken, ModelReply(text: "Sorry, done.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Read a.txt")
        XCTAssertEqual(model.seen.count, 3)
        XCTAssertTrue(model.seen[1].last!.content.contains("could not be read"))
        XCTAssertTrue(model.seen[2].last!.content.contains("could not be read"))
        XCTAssertNotEqual(session.ending?.code, "failed")
    }

    // MARK: §4 project instructions

    func testInstructionsAreLayeredWithImportsAndClipped() throws {
        try write(".claude/CLAUDE.md", "Use tabs.", in: home)
        try write("AGENTS.md", "Run make test. See @docs/style.md")
        try write("docs/style.md", "Short names.")
        try write("CLAUDE.local.md", "My local note.")
        try write("app/CLAUDE.md", "App folder rules.")
        try write("app/web/AGENTS.md", "Web rules.")
        try write("app/web/page.ts", "x")
        let workspace = try Workspace(path: folder.path)
        let imports = Imports(project: folder.path, trusted: true, home: home.path)
        let base = try XCTUnwrap(ProjectInstructions.base(workspace, imports: imports))
        XCTAssertTrue(base.contains("Use tabs."))
        XCTAssertTrue(base.contains("Run make test."))
        XCTAssertTrue(base.contains("Short names."), "@path imports are read")
        XCTAssertTrue(base.contains("My local note."))
        XCTAssertLessThan(base.range(of: "Use tabs.")!.lowerBound, base.range(of: "Run make test.")!.lowerBound, "user first, then the project")
        var included: Set<String> = []
        let folders = try XCTUnwrap(ProjectInstructions.folders(toward: "app/web/page.ts", in: workspace, included: &included, imports: imports))
        XCTAssertLessThan(folders.range(of: "App folder rules.")!.lowerBound, folders.range(of: "Web rules.")!.lowerBound)
        XCTAssertNil(ProjectInstructions.folders(toward: "app/web/page.ts", in: workspace, included: &included, imports: imports), "given once")

        try write("AGENTS.md", String(repeating: "word ", count: 5000))
        XCTAssertTrue(try XCTUnwrap(ProjectInstructions.base(workspace, imports: Imports(project: folder.path, trusted: true, home: home.path))).hasSuffix(ProjectInstructions.clippedNote))
    }

    func testTheRunGivesASubfoldersInstructionsWithTheFirstResultThere() async throws {
        try write("AGENTS.md", "Root rule.")
        try write("lib/AGENTS.md", "Lib rule.")
        try write("lib/a.txt", "hello")
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        let model = ScriptedModel([call("read_file", ["path": "lib/a.txt"]), ModelReply(text: "Read it.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Read lib/a.txt")
        XCTAssertTrue(model.seen[0].first!.content.contains("Root rule."))
        XCTAssertTrue(model.seen[1].last!.content.contains("Lib rule."))
    }

    func run(_ replies: [ModelReply], permission: Permission = .workspaceEdits, approve: @escaping (ApprovalRequest) async -> Bool = { _ in true }) async throws -> (ScriptedModel, Session, SessionStore) {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission)
        let model = ScriptedModel(replies)
        await Agent(store: store, model: model, approve: approve, emit: { _ in }).run(&session, request: "Go")
        return (model, session, store)
    }

    // MARK: §5 sizes

    func testTwoMiBFilesAreReadAndEditedAndLargerArePaged() async throws {
        let line = String(repeating: "x", count: 99) + "\n"
        let near = String(repeating: line, count: (Workspace.maxFileBytes - 200) / 100) + "needle\n"
        try write("big.txt", near)
        let (model, session, _) = try await run([call("read_file", ["path": "big.txt"]), call("edit_file", ["path": "big.txt", "old_text": "needle", "new_text": "found"]), ModelReply(text: "Done.")])
        XCTAssertFalse(model.seen[1].last!.content.hasPrefix("Error"))
        XCTAssertFalse(model.seen[2].last!.content.hasPrefix("Error"), String(model.seen[2].last!.content.prefix(200)))
        XCTAssertTrue(try String(contentsOf: folder.appendingPathComponent("big.txt"), encoding: .utf8).hasSuffix("found\n"))
        XCTAssertEqual(session.ending?.code == "failed", false)
    }

    // MARK: §6 apply_patch

    func testApplyPatchAddsUpdatesDeletesAndMovesAndUndoes() async throws {
        try write("src/app.py", "import os\n\ndef main():\n    print('hi')\n    return 0\n")
        try write("old.txt", "gone\n")
        try write("name.txt", "one\ntwo\n")
        let patch = """
        *** Begin Patch
        *** Add File: docs/new.md
        +# New
        +text
        *** Update File: src/app.py
        @@ def main():
             print('hi')
        -    return 0
        +    return 1
        *** Delete File: old.txt
        *** Update File: name.txt
        *** Move to: renamed.txt
        @@
         one
        -two
        +three
        *** End Patch
        """
        let (model, session, store) = try await run([call("apply_patch", ["patch": patch]), ModelReply(text: "Done.")])
        XCTAssertFalse(model.seen[1].last!.content.hasPrefix("Error"), model.seen[1].last!.content)
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("docs/new.md"), encoding: .utf8), "# New\ntext\n")
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("src/app.py"), encoding: .utf8), "import os\n\ndef main():\n    print('hi')\n    return 1\n")
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent("old.txt").path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent("name.txt").path))
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("renamed.txt"), encoding: .utf8), "one\nthree\n")
        // Still fully supported, but no longer offered: edit_file is the one edit tool (harness-like-codex-claude.md §3).
        XCTAssertFalse(model.seenTools[0].contains("apply_patch"))
        XCTAssertEqual(session.activities.first?.tool, "edit_file", "its step line shows the offered name")

        var undone = session
        _ = try XCTUnwrap(Agent.undoLatest(&undone, store: store))
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("old.txt"), encoding: .utf8), "gone\n")
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("name.txt"), encoding: .utf8), "one\ntwo\n")
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent("renamed.txt").path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent("docs/new.md").path))
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("src/app.py"), encoding: .utf8), "import os\n\ndef main():\n    print('hi')\n    return 0\n")
    }

    func testApplyPatchWritesNothingWhenAHunkMissesAndIsReviewed() async throws {
        try write("a.txt", "alpha\n")
        try write("b.txt", "beta\n")
        let patch = "*** Begin Patch\n*** Update File: a.txt\n@@\n-alpha\n+ALPHA\n*** Update File: b.txt\n@@\n-gamma\n+GAMMA\n*** End Patch"
        let (model, _, _) = try await run([call("apply_patch", ["patch": patch]), ModelReply(text: "Done.")])
        XCTAssertTrue(model.seen[1].last!.content.contains("were not found"))
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("a.txt"), encoding: .utf8), "alpha\n", "nothing is written unless every file applies")

        var asked: [ApprovalRequest] = []
        let good = "*** Begin Patch\n*** Update File: a.txt\n@@\n-alpha\n+ALPHA\n*** End Patch"
        _ = try await run([call("apply_patch", ["patch": good]), ModelReply(text: "Done.")], permission: .reviewEdits, approve: { asked.append($0); return false })
        XCTAssertEqual(asked.first?.title, "Edit a.txt")
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("a.txt"), encoding: .utf8), "alpha\n")
    }

    func testApplyPatchRefusesAFileChangedSinceItWasRead() async throws {
        try write("a.txt", "alpha\n")
        let patch = "*** Begin Patch\n*** Update File: a.txt\n@@\n-alpha\n+ALPHA\n*** End Patch"
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        let model = ScriptedModel([call("read_file", ["path": "a.txt"]), call("apply_patch", ["patch": patch]), ModelReply(text: "Done.")])
        model.onRequest = { [folder] number in if number == 2 { try? "alpha\nchanged\n".write(to: folder!.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8) } }
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Go")
        XCTAssertTrue(model.seen[2].last!.content.hasPrefix("Error"))
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("a.txt"), encoding: .utf8), "alpha\nchanged\n")
    }

    // MARK: §7 search

    func testSearchTakesPatternRegexCaseContextModesAndIgnoreRules() async throws {
        Ripgrep.disabled = true
        defer { Ripgrep.disabled = false }
        try write("a.swift", "let Value = 1\nlet value = 2\nfunc go() {}\n")
        try write("b.swift", "// value here\n")
        try write("gen/c.swift", "let value = 3\n")
        try write(".gitignore", "gen/\n")
        let workspace = try Workspace(path: folder.path)
        let files = try workspace.files().paths
        func page(_ query: SearchQuery) throws -> [SearchMatch] { try workspace.search(query, in: files).matches }
        XCTAssertEqual(try page(SearchQuery("value")).count, 3, "literal, case-insensitive, ignored files skipped")
        XCTAssertEqual(try page(SearchQuery("Value", caseSensitive: true)).map(\.line), [1])
        XCTAssertEqual(try page(SearchQuery(#"let \w+ = \d"#, regex: true)).count, 2)
        XCTAssertEqual(try page(SearchQuery("value", outputMode: "files")).map(\.path), ["a.swift", "b.swift"])
        XCTAssertEqual(Workspace.searchReport(try page(SearchQuery("value", outputMode: "count")), query: try SearchQuery("value", outputMode: "count")), "a.swift: 2\nb.swift: 1")
        let context = try SearchQuery("func", context: 1)
        XCTAssertEqual(Workspace.searchReport(try page(context), query: context), "a.swift-2- let value = 2\na.swift:3: func go() {}\na.swift-4- ")
        XCTAssertThrowsError(try SearchQuery("(", regex: true))

        let (model, _, _) = try await run([call("search_files", ["pattern": "VALUE", "output_mode": "files"]), call("search_files", ["query": "go()"]), ModelReply(text: "Done.")])
        XCTAssertEqual(model.seen[1].last!.content, "a.swift\nb.swift")
        XCTAssertEqual(model.seen[2].last!.content, "a.swift:3: func go() {}", "query is still accepted")
    }

    func testRipgrepGivesTheSameResultsWhenInstalled() throws {
        try XCTSkipIf(Ripgrep.path == nil, "ripgrep is not installed here")
        try write("a.txt", "one\ntwo needle\n")
        try write("b.txt", "nothing\n")
        let workspace = try Workspace(path: folder.path)
        let files = try workspace.files().paths
        let withRg = try workspace.search(SearchQuery("NEEDLE"), in: files).matches
        Ripgrep.disabled = true
        defer { Ripgrep.disabled = false }
        XCTAssertEqual(withRg, try workspace.search(SearchQuery("NEEDLE"), in: files).matches)
    }

    // MARK: §8 commands

    func testRunShellTakesADirectoryAndTimeoutMs() async throws {
        try write("sub/marker.txt", "x")
        let (model, _, _) = try await run([ModelReply(toolCalls: [ToolCall(id: "1", name: "run_shell", arguments: #"{"command": "ls", "directory": "sub", "timeout_ms": 5000}"#)]),
                                           call("run_shell", ["command": "ls", "directory": "../"]), ModelReply(text: "Done.")])
        XCTAssertTrue(model.seen[1].last!.content.contains("marker.txt"), model.seen[1].last!.content)
        XCTAssertTrue(model.seen[2].last!.content.contains("directory must be a folder inside the project"))
        // run_shell runs as run_command, which offers directory and timeout (seconds); timeout_seconds and timeout_ms are still read.
        let spec = try XCTUnwrap(Agent.tools.first { $0.name == "run_command" })
        let properties = try XCTUnwrap(spec.parameters["properties"] as? [String: Any])
        XCTAssertNotNil(properties["directory"]); XCTAssertNotNil(properties["timeout"])
        XCTAssertEqual(Shell.timeout(["timeout_ms": 5000]), 5); XCTAssertEqual(Shell.timeout(["timeout_seconds": 7]), 7); XCTAssertEqual(Shell.timeout(["timeout": 9]), 9)
    }

    // MARK: §9 compaction

    func testCompactionFoldsTheWholeHistoryInChunksWithTheOutlineAndReattaches() async throws {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        var messages = [ChatMessage(role: "system", content: "sys")]
        for index in 0..<40 {
            messages.append(ChatMessage(role: "user", content: "request \(index) " + String(repeating: "word ", count: 300)))
            messages.append(ChatMessage(role: "assistant", content: "", toolCalls: [ToolCall(id: "c\(index)", name: "read_file", arguments: #"{"path":"file\#(index).txt"}"#)]))
            messages.append(ChatMessage(role: "tool", content: "1\tbody", toolCallId: "c\(index)"))
        }
        messages.append(ChatMessage(role: "user", content: "the last"))
        session.messages = messages
        session.planSteps = [PlanStep(step: "Read the files", status: "completed"), PlanStep(step: "Fix the bug", status: "in_progress")]
        let model = ScriptedModel((1...20).map { ModelReply(text: "## The request\nSummary \($0)") })
        let compacted = try await Compaction.compact(&session, model: model, keep: 1, window: 8192)
        XCTAssertTrue(compacted)
        XCTAssertGreaterThan(model.seen.count, 1, "a history larger than the context is summarized in chunks")
        XCTAssertTrue(model.seen[0][1].content.contains("request 0 "), "the start is not dropped")
        XCTAssertTrue(model.seen.last![1].content.contains("request 39 "), "nor the end")
        XCTAssertFalse(model.seen.map { $0[1].content }.joined().contains("middle of the conversation is omitted"))
        XCTAssertTrue(model.seen[1][1].content.contains("Summary 1"), "each chunk is folded into the summary so far")
        for heading in Compaction.outline { XCTAssertTrue(model.seen[0][1].content.contains("## " + heading)) }
        let block = session.messages[1].content
        XCTAssertTrue(block.contains("Summary \(model.seen.count)"))
        XCTAssertTrue(block.contains("Files touched so far: file0.txt"), String(block.prefix(400)))
        XCTAssertTrue(block.contains("[~] Fix the bug"), "the plan is attached again")
        XCTAssertEqual(session.planSteps?.count, 2, "the plan survives compaction")
    }

    // MARK: §10 plan tool

    func testUpdatePlanIsShownLiveAndSurvivesContinue() async throws {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        let plan = #"{"plan": [{"step": "Read the code", "status": "completed"}, {"step": "Write the fix", "status": "in progress"}, {"step": "Test", "status": "pending"}]}"#
        let model = ScriptedModel([ModelReply(toolCalls: [ToolCall(id: "p", name: "update_plan", arguments: plan)]), ModelReply(text: "Working on it.")])
        var live = LiveTurn()
        let lock = NSLock()
        await Agent(store: store, model: model, approve: { _ in true }, emit: { event in lock.lock(); live.apply(event); lock.unlock() }).run(&session, request: "Fix it")
        XCTAssertEqual(session.planSteps?.map(\.status), ["completed", "in_progress", "pending"])
        XCTAssertEqual(live.plan.count, 3)
        XCTAssertTrue(model.seen[1].last!.content.contains("[~] Write the fix"))
        XCTAssertTrue(model.seenTools[0].contains("update_plan"))

        let reloaded = try XCTUnwrap(try SessionStore(home: home).session(session.id))
        XCTAssertEqual(reloaded.planSteps, session.planSteps, "saved with the session")
        let next = ScriptedModel([ModelReply(text: "Done.")])
        var again = reloaded
        await Agent(store: store, model: next, approve: { _ in true }, emit: { _ in }).run(&again, request: "/continue")
        XCTAssertTrue(next.seen[0].last!.content.contains("Your plan so far"), "the next request's message carries the plan")
        XCTAssertFalse(next.seen[0][0].content.contains("Your plan so far"), "the system message stays the same")

        XCTAssertThrowsError(try PlanStep.parse(["plan": [["step": "a", "status": "in_progress"], ["step": "b", "status": "in_progress"]]]))
        XCTAssertThrowsError(try PlanStep.parse(["plan": [["step": "a", "status": "maybe"]]]))
    }

    // MARK: §11 MCP

    static let python: String? = ["/usr/bin/python3", "/usr/local/bin/python3", "/opt/homebrew/bin/python3"].first { FileManager.default.isExecutableFile(atPath: $0) }

    func testMcpToolsAreNativeFunctionsWithTheServersSchemaAndAsk() async throws {
        let python = try XCTUnwrap(Self.python, "python3 is needed for the MCP test server")
        let registered = McpServer(name: "test", tools: ["echo"], executable: python, arguments: [MasonCoreTests.testServer, "stdio"])
        try Mcp.save([registered], home: home)
        Mcp.rememberStart(registered, home: home)
        var asked: [String] = []
        let (model, _, _) = try await run([ModelReply(toolCalls: [ToolCall(id: "m", name: "mcp__test__echo", arguments: #"{"text": "hi"}"#)]), ModelReply(text: "Done.")]) { request in
            asked.append(request.tool); return true
        }
        XCTAssertTrue(model.seenTools[0].contains("mcp__test__echo"), "\(model.seenTools[0])")
        XCTAssertFalse(model.seenTools[0].contains("mcp__test__fail"), "only allowed tools are offered")
        XCTAssertTrue(model.seen[1].last!.content.contains("echo: hi"), model.seen[1].last!.content)
        XCTAssertTrue(asked.contains("mcp_call"), "a native MCP call still asks")
        let spec = Mcp.spec(McpServer(name: "test"), McpTool(name: "echo", description: "", schema: #"{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}"#))
        XCTAssertEqual(spec.parameters["required"] as? [String], ["text"], "the server's own input schema")
        XCTAssertEqual(Mcp.nativeName("my server", "do.it!"), "mcp__my_server__do_it_")
        XCTAssertEqual(Mcp.nativeName(String(repeating: "s", count: 50), String(repeating: "t", count: 50)).count, 64)
    }

    func testAStdioServerStartsOnlyOnceTheUserLetItAndOfferedToolsMatch() async throws {
        let python = try XCTUnwrap(Self.python, "python3 is needed for the MCP test server")
        let marker = home.appendingPathComponent("started")
        var server = McpServer(name: "gated", tools: ["echo"], executable: "/bin/sh", arguments: ["-c", "touch '\(marker.path)'; exec '\(python)' '\(MasonCoreTests.testServer)' stdio"])
        try Mcp.save([server], home: home)
        XCTAssertFalse(Mcp.startApproved(server, home: home))
        XCTAssertTrue(Mcp.startApproved(McpServer(name: "web", endpoint: "http://127.0.0.1:9/mcp"), home: home), "an HTTP server starts nothing")
        let (model, _, store) = try await run([ModelReply(text: "Done.")])
        XCTAssertFalse(model.seenTools[0].contains { $0.hasPrefix("mcp__") })
        XCTAssertFalse(FileManager.default.fileExists(atPath: marker.path), "an unapproved server is not started to read its schemas")

        // The user lets Mason start it (through mcp_tools): from then on its tools are native, and offeredTools agrees.
        let (listed, _, _) = try await run([call("mcp_tools", ["server": "gated"]), ModelReply(text: "Done.")])
        XCTAssertTrue(listed.seen[1].last!.content.contains("echo"), listed.seen[1].last!.content)
        XCTAssertTrue(Mcp.startApproved(server, home: home))
        let (again, _, _) = try await run([ModelReply(text: "Done.")])
        XCTAssertTrue(again.seenTools[0].contains("mcp__gated__echo"))
        let agent = Agent(store: store, model: ScriptedModel([]), approve: { _ in true }, emit: { _ in })
        let offered = await agent.offeredTools().map(\.name)
        XCTAssertTrue(offered.contains("mcp__gated__echo") && offered.contains("mcp_call"), "\(offered)")

        server.arguments?.append("--changed")
        XCTAssertFalse(Mcp.startApproved(server, home: home), "a changed command asks again")
        await Mcp.stopAll()
    }

    func testStdioServersKeepRunningAndAreRestartedAfterAFailure() async throws {
        let python = try XCTUnwrap(Self.python, "python3 is needed for the MCP test server")
        let server = McpServer(name: "kept", tools: ["echo"], executable: python, arguments: [MasonCoreTests.testServer, "stdio"])
        let first = try await McpPool.shared.link(server)
        _ = try await Mcp.request(server, .call(tool: "echo", arguments: ["text": "a"]), home: home)
        let second = try await McpPool.shared.link(server)
        XCTAssertTrue(first === second, "one process for the session")
        let process = first.process
        kill(process.processIdentifier, SIGKILL)
        for _ in 0..<100 where process.isRunning { try await Task.sleep(nanoseconds: 50_000_000) }
        XCTAssertFalse(process.isRunning)
        let answer = try await Mcp.request(server, .call(tool: "echo", arguments: ["text": "again"]), home: home)
        XCTAssertTrue(answer.contains("echo: again"), "a server that stopped is started again")
        await Mcp.stopAll()
    }

    func testHttpsServersTakeHeadersAndATimeoutAndANewHostAsksFirst() async throws {
        try Mcp.validate(McpServer(name: "web", endpoint: "https://mcp.example.com/mcp", headers: ["X-Api-Key": "k"], timeoutSeconds: 45))
        XCTAssertThrowsError(try Mcp.validate(McpServer(name: "web", endpoint: "https://mcp.example.com/mcp", headers: ["X-Api-Key": "k\r\nEvil: 1"])))
        XCTAssertThrowsError(try Mcp.validate(McpServer(name: "web", endpoint: "http://mcp.example.com/mcp")), "plain http only on this computer")
        XCTAssertEqual(McpServer(name: "a", timeoutSeconds: 5000).timeout, 600)
        XCTAssertEqual(McpServer(name: "a").timeout, 20)
        let encoded = String(decoding: try JSONEncoder().encode(McpServer(name: "web", endpoint: "https://h/mcp", headers: ["A": "b"], timeoutSeconds: 30)), as: UTF8.self)
        XCTAssertTrue(encoded.contains("\"Headers\"") && encoded.contains("\"TimeoutSeconds\""), encoded)

        try Mcp.save([McpServer(name: "remote", endpoint: "https://mcp.example.invalid/mcp", tools: ["x"])], home: home)
        var asked: [String] = []
        let (model, _, _) = try await run([call("mcp_call", ["server": "remote", "tool": "x", "arguments_json": "{}"]), ModelReply(text: "Done.")]) { request in
            asked.append(request.tool); return false
        }
        XCTAssertEqual(asked.first, "mcp_host")
        XCTAssertTrue(model.seen[1].last!.content.contains("did not allow mcp.example.invalid"), model.seen[1].last!.content)
    }

    func testAProjectsMcpJsonIsOfferedForImport() throws {
        let python = try XCTUnwrap(Self.python, "python3 is needed")
        try write(".mcp.json", #"{"mcpServers": {"web": {"url": "https://mcp.example.com/mcp", "headers": {"X-Key": "k"}}, "local": {"command": "\#(python)", "args": ["s.py"]}, "bad": {"command": "no-such-program-xyz"}}}"#)
        let listed = Mcp.projectServers(folder)
        XCTAssertEqual(listed.map(\.name), ["local", "web"])
        XCTAssertEqual(listed[1].headers, ["X-Key": "k"])
        XCTAssertEqual(listed[0].arguments, ["s.py"])
        let said = try Mcp.importProject(folder, home: home)
        XCTAssertTrue(said.contains("Registered local, web from .mcp.json.") && said.contains("Not registered: bad (no-such-program-xyz was not found on this computer)"), said)
        XCTAssertTrue(try Mcp.all(home: home).allSatisfy { $0.tools.isEmpty }, "imported with no tools allowed yet")
        XCTAssertEqual(Mcp.importable(folder, home: home).map(\.name), [])
    }

    func testOAuthSignInWithPkceStoresATokenForThatServer() async throws {
        XCTAssertEqual(McpOAuth.challenge("dBjftJeZ4CVP-mJ92K9QD3VoEaiRkjh7O5oRf8HS9ZQ"), "tMU7xPtMRnYmYD1e9Ja2WTyQufC6azjAHURSfN85OCc", "base64url(SHA-256), as Python's hashlib gives it")
        XCTAssertEqual(McpOAuth.verifier().count, 64)
        let server = try CannedHTTPServer([])
        defer { server.stop() }
        server.set([
            CannedHTTPServer.status(404), CannedHTTPServer.status(404),
            CannedHTTPServer.json(#"{"authorization_endpoint": "\#(server.url)/authorize", "token_endpoint": "\#(server.url)/token", "registration_endpoint": "\#(server.url)/register"}"#),
            CannedHTTPServer.json(#"{"client_id": "mason-test"}"#),
            CannedHTTPServer.json(#"{"access_token": "the-token", "refresh_token": "r", "expires_in": 3600}"#),
        ])
        let mcp = McpServer(name: "signed", endpoint: server.url + "/mcp")
        var page: URLComponents?
        try await McpOAuth.login(mcp, home: home, wait: 20) { url in
            // The browser: the user signs in and is sent back to Mason's listener.
            let parts = URLComponents(url: url, resolvingAgainstBaseURL: false)
            page = parts
            let item = { (name: String) in parts?.queryItems?.first { $0.name == name }?.value ?? "" }
            let back = URL(string: item("redirect_uri") + "?code=abc&state=" + item("state"))!
            URLSession.shared.dataTask(with: back).resume()
        }
        let query = Dictionary(uniqueKeysWithValues: (page?.queryItems ?? []).map { ($0.name, $0.value ?? "") })
        XCTAssertEqual(query["code_challenge_method"], "S256")
        XCTAssertEqual(query["client_id"], "mason-test")
        XCTAssertTrue(query["redirect_uri"]?.hasPrefix("http://127.0.0.1:") == true)
        XCTAssertTrue(McpOAuth.signedIn(mcp, home: home))
        let token = await McpOAuth.token(for: mcp, home: home)
        XCTAssertEqual(token, "the-token")
        var moved = mcp; moved.endpoint = "https://elsewhere.example/mcp"
        let elsewhere = await McpOAuth.token(for: moved, home: home)
        XCTAssertNil(elsewhere, "a token goes only to the server it was issued for")
    }

    // MARK: §12 hooks

    func testHooksRunForEachEventFromMasonAndClaudeFiles() async throws {
        try write(".mason/hooks.json", #"""
        {"hooks": {
          "UserPromptSubmit": [{"hooks": [{"type": "command", "command": "echo Remember the codeword PELICAN."}]}],
          "PreToolUse": [{"matcher": "Bash", "hooks": [{"type": "command", "command": "echo '{\"decision\": \"block\", \"reason\": \"No shell here.\"}'"}]}],
          "Stop": [{"hooks": [{"type": "command", "command": "if [ -f stopped ]; then exit 0; fi; touch stopped; echo 'Also run the tests.' >&2; exit 2"}]}]
        }}
        """#)
        try write(".claude/settings.json", #"{"hooks": {"PostToolUse": [{"matcher": "Read", "hooks": [{"type": "command", "command": "cat > post.json; echo '{\"additionalContext\": \"Checked by the hook.\"}'"}]}]}}"#)
        try write("a.txt", "alpha")
        Trust.trust(folder.path, home: home)
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .readOnly)
        let model = ScriptedModel([call("read_file", ["path": "a.txt"]), call("run_shell", ["command": "ls"]), ModelReply(text: "Done."), ModelReply(text: "Tests ran.")])
        var asked: [String] = []
        let agent = Agent(store: store, model: model, approve: { request in asked.append(request.tool); return true }, emit: { _ in })
        agent.userHome = home
        await agent.run(&session, request: "Go")
        XCTAssertEqual(asked.first, "hooks", "a project's hooks are approved once")
        XCTAssertTrue(model.seen[0].map(\.content).joined().contains("PELICAN"), "UserPromptSubmit adds context")
        XCTAssertTrue(model.seen[1].last!.content.contains("Checked by the hook."), "PostToolUse from .claude/settings.json")
        let posted = try JSONSerialization.jsonObject(with: Data(contentsOf: folder.appendingPathComponent("post.json"))) as? [String: Any]
        XCTAssertEqual(posted?["tool_name"] as? String, "read_file")
        XCTAssertEqual(posted?["hook_event_name"] as? String, "PostToolUse")
        XCTAssertTrue(model.seen[2].last!.content.contains("No shell here."), "PreToolUse denies, at every access level")
        XCTAssertTrue(model.seen[3].last!.content.contains("Also run the tests."), "Stop sends the model back")
        XCTAssertEqual(session.turns.last?.answer, "Tests ran.")
        XCTAssertTrue(Hooks.matches("Edit|Write", tool: "apply_patch"))
        XCTAssertFalse(Hooks.matches("Bash", tool: "read_file"))
    }

    // MARK: §13 images and documents

    func testImagesAreSentWhenTheModelSeesAndNotedOtherwiseAndNotebooksAreText() async throws {
        try Data([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3]).write(to: folder.appendingPathComponent("shot.png"))
        try write("book.ipynb", #"{"cells": [{"cell_type": "code", "source": ["print(1)"], "outputs": [{"text": ["1\n"]}]}]}"#)
        for vision in [true, false] {
            let store = try SessionStore(home: home)
            var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .readOnly)
            let model = ScriptedModel([call("read_file", ["path": "shot.png"]), call("read_file", ["path": "book.ipynb"]), ModelReply(text: "Done.")])
            let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
            agent.visionPinned = vision
            await agent.run(&session, request: "Look")
            let images = model.seen[1].compactMap(\.images).flatMap { $0 }
            if vision {
                XCTAssertEqual(images.count, 1)
                XCTAssertTrue(images[0].hasPrefix("data:image/png;base64,"))
            } else {
                XCTAssertTrue(images.isEmpty)
                XCTAssertTrue(model.seen[1].map(\.content).joined().contains("shot.png"))
            }
            XCTAssertEqual(model.seen.count, 3)
            XCTAssertTrue(model.seen.last!.map(\.content).joined().contains("print(1)"), model.seen.last!.map(\.content).joined())
        }
    }

    // MARK: §14 mason exec

    func testExecTakesAccessLevelOutputSchemaOutputFileAndImages() async throws {
        try write("calc.py", "x = 1\n")
        try Data([0x89, 0x50, 0x4E, 0x47]).write(to: folder.appendingPathComponent("shot.png"))
        let schema = home.appendingPathComponent("schema.json"), output = home.appendingPathComponent("last.txt")
        try #"{"type": "object", "properties": {"ok": {"type": "boolean"}}, "required": ["ok"], "additionalProperties": false}"#.write(to: schema, atomically: true, encoding: .utf8)
        var lines: [String] = []
        let script = ScriptedModel([ModelReply(text: "Here it is:\n```json\n{\"ok\": true}\n```")])
        var code = await ScriptOperations.run(["exec", "--workspace", folder.path, "--edits", "--prompt", "Check", "--output-schema", schema.path, "-o", output.path,
                                               "-i", folder.appendingPathComponent("shot.png").path, "--profile", home.appendingPathComponent("runs").path], model: script) { lines.append($0) }
        XCTAssertEqual(code, 0, lines.joined(separator: "\n"))
        XCTAssertTrue(lines[0].contains("\"mode\":\"edits\""), lines[0])
        XCTAssertTrue(script.seen[0].map(\.content).joined().contains("JSON Schema"))
        XCTAssertEqual(try String(contentsOf: output, encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines), #"{"ok": true}"#)

        lines = []
        let wrong = ScriptedModel([ModelReply(text: "Not JSON."), ModelReply(text: "Still not.")])
        code = await ScriptOperations.run(["exec", "--workspace", folder.path, "--plan", "--prompt", "Check", "--output-schema", schema.path,
                                           "--profile", home.appendingPathComponent("runs2").path], model: wrong) { lines.append($0) }
        XCTAssertEqual(code, 2, "an answer that does not follow the schema")
        XCTAssertTrue(lines.contains { $0.contains("output.invalid") })
        XCTAssertEqual(ExecOutput.check(#"{"ok": "yes"}"#, schema: ["type": "object", "properties": ["ok": ["type": "boolean"]]]) != nil, true)
    }

    // MARK: §15 model servers on another computer

    func testALocalNetworkServerIsUsedOnlyWhenAddedAndKeysStayWithTheirHost() throws {
        XCTAssertThrowsError(try ModelEndpoint.validated("http://192.168.1.4:8080", added: []))
        XCTAssertNoThrow(try ModelEndpoint.validated("http://192.168.1.4:8080/v1", added: ["http://192.168.1.4:8080"]))
        XCTAssertThrowsError(try ModelEndpoint.validated("http://8.8.8.8:8080", added: ["http://8.8.8.8:8080"]), "the internet is not the local network")
        XCTAssertNoThrow(try ModelEndpoint.validated("http://127.0.0.1:8080", added: []))
        let endpoint = ModelEndpoint(url: "http://192.168.1.4:8080", model: "m", key: "secret")
        XCTAssertTrue(endpoint.isRemote)
        XCTAssertFalse(ModelEndpoint(url: "http://127.0.0.1:8080", model: "m").isRemote)
        XCTAssertEqual(endpoint.bearer(for: URL(string: "http://192.168.1.4:8080/v1/chat/completions")), "Bearer secret")
        XCTAssertNil(endpoint.bearer(for: URL(string: "http://192.168.1.5:8080/v1/chat/completions")))
        XCTAssertNil(endpoint.bearer(for: URL(string: "http://192.168.1.4:9090/v1/models")), "another port is another server")
    }
}
