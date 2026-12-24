import XCTest
@testable import MasonCore

/// docs/design/harness-speed.md: the stable prompt, several calls a response, the file tools, launch flags, the
/// digest, the sandbox question, bits per weight, the step limit and the request labels.
final class HarnessSpeedTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-speed-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws {
        Agent.overwriteNeedsSeen = false
        try? FileManager.default.removeItem(at: folder.deletingLastPathComponent())
    }

    func write(_ name: String, _ text: String) throws {
        let url = folder.appendingPathComponent(name)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: url, atomically: true, encoding: .utf8)
    }
    func read(_ name: String) -> String? { try? String(contentsOf: folder.appendingPathComponent(name), encoding: .utf8) }

    func session(_ permission: Permission = .workspaceEdits) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }
    func call(_ name: String, _ arguments: [String: Any]) -> ToolCall {
        let json = String(decoding: try! JSONSerialization.data(withJSONObject: arguments, options: [.sortedKeys]), as: UTF8.self)
        return ToolCall(id: UUID().uuidString, name: name, arguments: json)
    }
    func reply(_ calls: ToolCall...) -> ModelReply { ModelReply(toolCalls: calls) }

    /// Runs a script and returns the tool results the model saw, in order.
    @discardableResult
    func run(_ replies: [ModelReply], permission: Permission = .workspaceEdits, needsSeen: Bool = false,
             session existing: Session? = nil, request: String = "Do it.", configure: ((Agent, ScriptedModel) -> Void)? = nil) async throws -> (results: [String], model: ScriptedModel, session: Session) {
        var (store, session) = try self.session(permission)
        if let existing { session = existing }
        let model = ScriptedModel(replies)
        Agent.overwriteNeedsSeen = needsSeen
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        configure?(agent, model)
        await agent.run(&session, request: request)
        let results = session.messages.filter { $0.role == "tool" }.map(\.content)
        return (results, model, session)
    }

    // MARK: §1–2 the prompt and several calls a response

    func testThePromptAllowsSeveralCallsAndThinkingIsDecidedOncePerRequest() async throws {
        try write("a.txt", "a\n"); try write("b.txt", "b\n"); try write("c.txt", "c\n")
        let (results, model, _) = try await run([reply(call("read_file", ["path": "a.txt"]), call("read_file", ["path": "b.txt"]), call("read_file", ["path": "c.txt"])),
                                                  ModelReply(text: "Read them.")])
        let system = try XCTUnwrap(model.seen.first?.first?.content)
        XCTAssertTrue(system.contains("You may call several independent tools in one response (for example reading three files); they run in order."))
        XCTAssertFalse(system.contains("call one tool at a time"))
        XCTAssertFalse(system.contains("Never stop to ask the user in prose"), "sandbox text comes with the access level, at Auto only")
        XCTAssertEqual(results.count, 3)
        XCTAssertTrue(results[0].contains("1\ta") && results[1].contains("1\tb") && results[2].contains("1\tc"), "the three calls ran in order")
        XCTAssertEqual(model.seen.count, 2, "one model call for the three reads")
        XCTAssertEqual(model.seen[1].first?.content, system, "the system prompt is the same on every step")

        // With tools offered, Auto thinks on no step; a tool-less planning call still thinks.
        var body: [String: Any] = [:]
        PlanningThinking.apply(messages: [ChatMessage(role: "user", content: "x")], tools: true, to: &body)
        XCTAssertEqual((body["chat_template_kwargs"] as? [String: Any])?["enable_thinking"] as? Bool, false)
    }

    func testARefusedOrUnreadableCallStopsTheRestOfTheResponse() async throws {
        try write("a.txt", "a\n")
        let bad = ToolCall(id: "bad", name: "read_file", arguments: "not json")
        let (results, _, session) = try await run([reply(bad, call("read_file", ["path": "a.txt"])), ModelReply(text: "Done.")])
        XCTAssertEqual(results.count, 2, "every call gets a result")
        XCTAssertTrue(results[0].contains("not a valid JSON object"), results[0])
        XCTAssertEqual(results[1], Agent.notRunInBatch)
        XCTAssertEqual(session.messages.filter { $0.role == "tool" }.map(\.toolCallId).first, "bad")
    }

    // MARK: §3 file tools

    func testReadFileTakesAnOffsetAndALimitAndNumbersTheLines() async throws {
        try write("ten.txt", (1...10).map { "line \($0)" }.joined(separator: "\n") + "\n")
        let (results, _, _) = try await run([reply(call("read_file", ["path": "ten.txt", "offset": 3, "limit": 2])), ModelReply(text: "Read.")])
        XCTAssertTrue(results[0].hasPrefix("3\tline 3\n4\tline 4"), results[0])
        XCTAssertTrue(results[0].contains("[lines 3–4 of 10. Read the rest with read_file offset=5 limit=200.]"), results[0])
    }

    func testEditFileForgivesWhitespaceAndLineEndings() async throws {
        try write("indent.py", "def f():\n    a = 1\n    b = 2\n")
        try write("crlf.txt", "x\r\ny\r\nz\r\n")
        try write("trail.txt", "keep   \nthis\n")
        let (results, _, _) = try await run([
            reply(call("edit_file", ["path": "indent.py", "old_text": "a = 1\nb = 2", "new_text": "a = 3\nb = 4"])),
            reply(call("edit_file", ["path": "crlf.txt", "old_text": "x\ny", "new_text": "x\nchanged"])),
            reply(call("edit_file", ["path": "trail.txt", "old_text": "keep\nthis", "new_text": "kept\nthis"])),
            ModelReply(text: "Edited."),
        ])
        XCTAssertEqual(read("indent.py"), "def f():\n    a = 3\n    b = 4\n", "the file's indentation is kept")
        XCTAssertTrue(results[0].contains(FileTools.looseNote), results[0])
        XCTAssertEqual(read("crlf.txt"), "x\r\nchanged\r\nz\r\n", "the file's CRLF line endings are kept")
        XCTAssertEqual(read("trail.txt"), "kept\nthis\n")
        // The result: path, +a −r, and the changed region with numbered context.
        XCTAssertTrue(results[0].hasPrefix("Edited indent.py"), results[0])
        XCTAssertTrue(results[0].contains("(+2 −2)"), results[0])
        XCTAssertTrue(results[0].contains("1\tdef f():") && results[0].contains("2\t    a = 3"), results[0])
    }

    func testAMissShowsTheClosestLinesAndManyMatchesAskForMoreOrReplaceAll() async throws {
        try write("app.js", "const total = 1;\nconst count = 2;\nlet other = 3;\n")
        try write("twice.txt", "same\nsame\nend\n")
        let (results, _, _) = try await run([
            reply(call("edit_file", ["path": "app.js", "old_text": "const totals = 1;", "new_text": "x"])),
            reply(call("edit_file", ["path": "twice.txt", "old_text": "same", "new_text": "other"])),
            reply(call("edit_file", ["path": "twice.txt", "old_text": "same", "new_text": "other", "replace_all": true])),
            ModelReply(text: "Done."),
        ])
        XCTAssertTrue(results[0].contains("old_text was not found in app.js. The closest lines are:"), results[0])
        XCTAssertTrue(results[0].contains("1\tconst total = 1;"), results[0])
        XCTAssertTrue(results[1].contains("old_text matches 2 places in twice.txt (lines 1, 2)") && results[1].contains("replace_all"), results[1])
        XCTAssertEqual(read("twice.txt"), "other\nother\nend\n", "replace_all changes every one")
    }

    func testAFileChangedOnDiskSinceItWasReadIsNotOverwritten() async throws {
        try write("note.txt", "first\n")
        let (results, _, _) = try await run([
            reply(call("read_file", ["path": "note.txt"])),
            reply(call("edit_file", ["path": "note.txt", "old_text": "first", "new_text": "mine"])),
            ModelReply(text: "Done."),
        ], configure: { _, model in
            // While the model thinks about its edit, someone else changes the file.
            model.onRequest = { number in if number == 2 { try? "theirs\n".write(to: self.folder.appendingPathComponent("note.txt"), atomically: true, encoding: .utf8) } }
        })
        XCTAssertTrue(results[1].contains("note.txt changed on disk since you last saw it"), results[1])
        XCTAssertTrue(results[1].contains("1\ttheirs"), "the current text, numbered")
        XCTAssertEqual(read("note.txt"), "theirs\n")
    }

    func testWriteFileReplacesOnlyAFileItsTextWasSeenOf() async throws {
        try write("old.txt", "original\n")
        let (results, _, _) = try await run([
            reply(call("write_file", ["path": "old.txt", "content": "blind\n"])),
            reply(call("read_file", ["path": "old.txt"])),
            reply(call("write_file", ["path": "old.txt", "content": "seen\n"])),
            reply(call("write_file", ["path": "deep/new/file.txt", "content": "made\n"])),
            ModelReply(text: "Done."),
        ], needsSeen: true)
        XCTAssertTrue(results[0].contains("old.txt already exists and you have not seen its current text in this request"), results[0])
        XCTAssertEqual(read("deep/new/file.txt"), "made\n", "parent folders are made")
        XCTAssertEqual(read("old.txt"), "seen\n", "after a read it may be replaced")
    }

    func testSearchAndListTakeAPathAndAGlob() async throws {
        try write("src/a.swift", "let needle = 1\n")
        try write("src/b.txt", "needle in text\n")
        try write("other/c.swift", "needle again\n")
        let (results, _, _) = try await run([
            reply(call("search_files", ["query": "needle", "glob": "*.swift"])),
            reply(call("search_files", ["query": "needle", "path": "src/b.txt"])),
            reply(call("list_files", ["path": "src", "glob": "*.swift"])),
            reply(call("list_files", ["limit": 1])),
            ModelReply(text: "Found."),
        ])
        XCTAssertTrue(results[0].contains("a.swift") && results[0].contains("c.swift") && !results[0].contains("b.txt"), results[0])
        XCTAssertTrue(results[1].contains("b.txt") && !results[1].contains("a.swift"), results[1])
        XCTAssertTrue(results[2].contains("a.swift") && !results[2].contains("b.txt") && !results[2].contains("c.swift"), results[2])
        XCTAssertTrue(results[3].contains("[Listing clipped at 1 files."), results[3])
    }

    func testAFinishedAnswerIsAcceptedWithoutABuildNote() async throws {
        // agent-loop.md §1: the model decides when it is done; Mason never asks for a build or tests it was not asked for.
        let model = ScriptedModel([reply(call("write_file", ["path": "main.c", "content": "int main(void) { return 0; }\n"])), ModelReply(text: "Done.")])
        model.answersBuildNote = false
        var (store, session) = try session()
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        await agent.run(&session, request: "Write main.c")
        XCTAssertEqual(model.seen.count, 2)
        XCTAssertFalse(session.messages.contains { $0.content == Agent.buildFirstNote })
        XCTAssertEqual(session.turns.last?.answer, "Done.")
        XCTAssertEqual(session.ending?.code, "done")
    }

    // MARK: §4 launch flags and the default context

    func testTheServerReadsPromptsInLargeBatchesAndReusesItsCache() {
        XCTAssertEqual(ModelServer.batchArguments(cpuOnly: false), ["-b", "2048", "-ub", "1024", "--cache-reuse", "256"])
        XCTAssertEqual(ModelServer.batchArguments(cpuOnly: true), ["-b", "2048", "-ub", "512", "--cache-reuse", "256"])
    }

    // MARK: §5 the digest

    func testTheDigestLeavesFileBodiesOut() {
        let read = ToolCall(id: "r", name: "read_file", arguments: #"{"path":"big.swift"}"#)
        let messages: [ChatMessage] = [
            ChatMessage(role: "user", content: "Look at big.swift"),
            ChatMessage(role: "assistant", content: "", toolCalls: [read]),
            ChatMessage(role: "tool", content: "1\tsecret body one\n2\tsecret body two\n3\tsecret body three", toolCallId: "r"),
        ]
        let transcript = Compaction.transcript(messages[...])
        XCTAssertTrue(transcript.contains("[read big.swift, 3 lines]"), transcript)
        XCTAssertFalse(transcript.contains("secret body"))
        XCTAssertEqual(Compaction.summaryTokens, 3000, "about 3K tokens (harness-parity §9)")
    }

    func testRequestsSayWhatTheyAreForAndTheDigestIsShortWithoutThinking() async throws {
        let client = try OpenAIClient(ModelEndpoint(url: "http://127.0.0.1:8099", model: "m"))
        let step = try client.chatRequest(messages: [ChatMessage(role: "user", content: "hi")], tools: [])
        XCTAssertEqual(step.value(forHTTPHeaderField: "X-Mason-Purpose"), "step")
        let digest = try ModelPurpose.$current.withValue("digest") {
            try ModelPurpose.$maxTokens.withValue(700) {
                try ModelPurpose.$thinkingOff.withValue(true) { try client.chatRequest(messages: [ChatMessage(role: "user", content: "hi")], tools: []) }
            }
        }
        XCTAssertEqual(digest.value(forHTTPHeaderField: "X-Mason-Purpose"), "digest")
        let body = try XCTUnwrap(try JSONSerialization.jsonObject(with: try XCTUnwrap(digest.httpBody)) as? [String: Any])
        XCTAssertEqual(body["max_tokens"] as? Int, 700)
        XCTAssertEqual((body["chat_template_kwargs"] as? [String: Any])?["enable_thinking"] as? Bool, false)
    }

    // MARK: §6 the sandbox

    func testTheSandboxCauseIsDetectedAndTheQuestionHasItsChoices() {
        let workspace = "/work/project"
        XCTAssertEqual(SandboxBlock.detect("curl: (6) Could not resolve host: example.com", workspace: workspace), .internet(host: "example.com"))
        XCTAssertEqual(SandboxBlock.detect("npm ERR! getaddrinfo ENOTFOUND registry.npmjs.org", workspace: workspace), .internet(host: "registry.npmjs.org"))
        XCTAssertEqual(SandboxBlock.detect("touch: /etc/blocked: Operation not permitted", workspace: workspace), .sandbox(line: "touch: /etc/blocked: Operation not permitted"))
        XCTAssertNil(SandboxBlock.detect("touch: /work/project/x: Permission denied", workspace: workspace), "a refusal inside the project is not the sandbox's doing")
        XCTAssertNil(SandboxBlock.detect("error: expected ';'", workspace: workspace))

        let internet = SandboxBlock.internet(host: "example.com").question(command: "curl example.com", internetOff: true)
        XCTAssertEqual(internet.title, "This needs the internet")
        XCTAssertEqual(internet.choices, ["Allow example.com for this project", "Run outside the sandbox", "Keep blocked"])
        XCTAssertEqual(SandboxBlock.internet(host: nil).question(command: "curl x", internetOff: true).choices, ["Allow internet for this project", "Run outside the sandbox", "Keep blocked"])
        let blocked = SandboxBlock.sandbox(line: "x").question(command: "touch /etc/x", internetOff: false)
        XCTAssertEqual(blocked.title, "This was blocked by the sandbox")
        XCTAssertEqual(blocked.choices, ["Run outside the sandbox", "Keep blocked"])
        XCTAssertEqual(SandboxBlock.keptNote, "The user kept this blocked.")
    }

    func testANonzeroExitIsANormalResult() async throws {
        let (results, _, session) = try await run([reply(call("run_shell", ["command": "echo out; exit 4"])), ModelReply(text: "It exits 4.")])
        XCTAssertTrue(results[0].hasPrefix("exit 4"), results[0])
        XCTAssertEqual(session.activities.first { $0.tool == "run_command" }?.state, .completed)
    }

    // MARK: §7 bits per weight

    func testBitsPerWeightComeFromTheFileTypeSizeAndParameters() {
        let tiny = ModelPrecision.from(fileType: 24, parameters: 1_000_000_000, bytes: 200_000_000)
        XCTAssertEqual(tiny?.label, "IQ1_S · 1.6 bits/weight")
        XCTAssertEqual(tiny?.warning, "Very low precision: coding tool calls are often unreliable.")
        let usual = ModelPrecision.from(fileType: 15, parameters: 7_000_000_000, bytes: 4_200_000_000)
        XCTAssertEqual(usual?.label, "Q4_K_M · 4.8 bits/weight")
        XCTAssertNil(usual?.warning)
        XCTAssertEqual(ModelPrecision.from(fileType: nil, parameters: nil, bytes: 1, fallbackType: "Q8_0")?.label, "Q8_0")
        XCTAssertNil(ModelPrecision.from(fileType: nil, parameters: nil, bytes: 1))
    }

    // MARK: §9 the language check runs beside the next step

    func testTheLanguageCheckGoesWithTheNextToolResultOrBeforeTheAnswer() async throws {
        guard let python = TransformersRuntime.python() else { throw XCTSkip("No python3 on this computer.") }
        let fake = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("fake-language-server.py").path
        setenv("MASON_LANGUAGE_SERVERS", "{\"c\": [\"\(python)\", \"\(fake)\"]}", 1)
        defer { unsetenv("MASON_LANGUAGE_SERVERS"); Agent.checksAlongside = false }
        try write("sum.c", "int total(int a, int b) {\n    return a + b;\n}\n")
        try write("notes.txt", "notes\n")
        let (results, model, session) = try await run([
            reply(call("edit_file", ["path": "sum.c", "old_text": "return a + b;", "new_text": "return a + count;"])),
            reply(call("read_file", ["path": "notes.txt"])),
            reply(call("edit_file", ["path": "sum.c", "old_text": "return a + count;", "new_text": "return a + count + 1;"])),
            ModelReply(text: "Done."),
            ModelReply(text: "Fixed now."),
        ], configure: { _, _ in Agent.checksAlongside = true })
        XCTAssertFalse(results[0].contains("reports"), "the edit's own result does not wait for the check: " + results[0])
        XCTAssertTrue(results[1].contains("reports 1 error in sum.c after this edit"), results[1])
        // The last edit's check is still out when the model answers: its findings go back before the request ends.
        let note = try XCTUnwrap(model.seen.last?.last)
        XCTAssertEqual(note.role, "user")
        XCTAssertTrue(note.content.hasPrefix("Mason checked your work and found this:") && note.content.contains("reports 1 error in sum.c"), note.content)
        XCTAssertEqual(session.turns.last?.answer.contains("Fixed now."), true)
    }

    // MARK: §9 the session index and the library scan

    func testTheSessionIndexIsKeptOnSaveAndReadFirstWithSessionsOpenedLazily() throws {
        let store = try SessionStore(home: home)
        var first = try store.create(workspace: folder.path)
        first.title = "First"
        first.turns = [Turn(request: "Do it", firstActivity: 0)]
        try store.save(first)
        var second = try store.create(workspace: folder.path)
        second.title = "Second"
        store.saveSoon(second)
        store.flush()
        let indexed = try JSONDecoder.iso.decode([SessionSummary].self, from: Data(contentsOf: store.indexFile))
        XCTAssertEqual(Set(indexed.map(\.title)), ["First", "Second"])
        XCTAssertEqual(indexed.first { $0.title == "First" }?.turns, 1)

        // A file another process saved since the index was written is read again.
        let other = try SessionStore(home: home)
        var changed = try XCTUnwrap(other.sessions.first { $0.id == first.id })
        other.flush()
        changed.title = "First, renamed elsewhere"
        let firstFile = store.folder.appendingPathComponent(first.id.uuidString + ".json")
        try JSONEncoder.iso.encode(changed).write(to: firstFile)
        try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(5)], ofItemAtPath: firstFile.path)
        // A file whose index entry is current is not read: spoil it, keep its time, and the list still shows it.
        let file = store.folder.appendingPathComponent(second.id.uuidString + ".json")
        let modified = try XCTUnwrap(try FileManager.default.attributesOfItem(atPath: file.path)[.modificationDate] as? Date)
        try Data("not a session".utf8).write(to: file)
        try FileManager.default.setAttributes([.modificationDate: modified], ofItemAtPath: file.path)

        let lazy = try SessionStore(home: home, lazily: true)
        XCTAssertEqual(Set(lazy.summaries(in: folder.path).map(\.title)), ["First, renamed elsewhere", "Second"])
        XCTAssertNil(lazy.session(second.id), "only opened on demand, so the spoiled file shows up only now")
        XCTAssertEqual(lazy.session(first.id)?.turns.count, 1)
    }

    func testFlushWaitsForTheIndexOfASaveStillInTheQueue() throws {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: folder.path)
        for round in 0..<300 {
            session.title = "Round \(round)"
            store.saveSoon(session)
            store.flush()
            let indexed = try JSONDecoder.iso.decode([SessionSummary].self, from: Data(contentsOf: store.indexFile))
            XCTAssertEqual(indexed.first?.title, session.title)
        }
    }

    func testTheLibraryScanWalksEachFolderOnceAndRemembersFiles() throws {
        let models = folder.appendingPathComponent("models")
        try FileManager.default.createDirectory(at: models, withIntermediateDirectories: true)
        let file = models.appendingPathComponent("tiny-Q4_K_M.gguf")
        try Data(count: 2_000_000).write(to: file)
        let first = ModelLibrary.scan([("Test", models)])
        XCTAssertEqual(first.map(\.bytes), [2_000_000])
        XCTAssertEqual(ModelLibrary.scan([("Test", models)]), first, "the same file, the same answer")
        try Data(count: 3_000_000).write(to: file)
        XCTAssertEqual(ModelLibrary.scan([("Test", models)]).map(\.bytes), [3_000_000], "a changed file is looked at again")
    }

    func testTheListOfModelsIsKept() throws {
        let models = folder.appendingPathComponent("kept-models"), home = folder.appendingPathComponent("kept-home")
        try FileManager.default.createDirectory(at: models, withIntermediateDirectories: true)
        let file = models.appendingPathComponent("tiny-Q4_K_M.gguf"), places = [(name: "Test", url: models)], list = home.appendingPathComponent(ModelLibrary.listFile)
        try Data(count: 2_000_000).write(to: file)
        XCTAssertNil(ModelLibrary.last(home: home, folders: places), "no list before the first check")
        let found = ModelLibrary.look(home: home, folders: places)
        XCTAssertEqual(ModelLibrary.last(home: home, folders: places)?.models, found)
        XCTAssertEqual(ModelLibrary.last(home: home, folders: [])?.models, [], "a folder that is no longer chosen is left out")
        let link = folder.appendingPathComponent("kept-link")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: models)
        XCTAssertEqual(ModelLibrary.last(home: home, folders: [(name: "Test", url: link)])?.models, found, "a folder reached through a link is the same folder")
        // Another start: what the list says about an unchanged file is taken as it is, and a changed one is read.
        let other = folder.appendingPathComponent("kept-other")
        try FileManager.default.createDirectory(at: other, withIntermediateDirectories: true)
        // Changed by its fields: which of them comes last in the text differs from run to run.
        var saved = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: list)) as? [String: Any])
        let kept = try XCTUnwrap(saved["models"] as? [String: [String: Any]])
        saved["models"] = Dictionary(uniqueKeysWithValues: kept.map { key, model in
            (key.replacingOccurrences(of: "|Test", with: "|Again"), model.merging(["name": "from the list"]) { $1 })
        })
        try JSONSerialization.data(withJSONObject: saved).write(to: other.appendingPathComponent(ModelLibrary.listFile))
        let again = [(name: "Again", url: models)]
        XCTAssertEqual(ModelLibrary.look(home: other, folders: again).map(\.name), ["from the list"], "an unchanged file isn't opened again")
        try Data(count: 3_000_000).write(to: file)
        XCTAssertEqual(ModelLibrary.look(home: other, folders: again).map(\.name), ["tiny-Q4_K_M"], "a changed file is")
        try FileManager.default.removeItem(at: file)
        XCTAssertEqual(ModelLibrary.look(home: other, folders: again), []); XCTAssertEqual(ModelLibrary.last(home: other, folders: again)?.models, [], "what is gone leaves the list")
        try Data("{ broken".utf8).write(to: list)
        XCTAssertNil(ModelLibrary.last(home: home, folders: places))
    }

    // MARK: §8 the step limit

    func testTheStepLimitIsSettableAndContinueResumesWithAFreshBudget() async throws {
        XCTAssertEqual(Agent.oldDefaultStepLimit, 200)
        XCTAssertEqual(Agent.stepRange, 1...500)
        try write("a.txt", "a\n")
        var (store, session) = try session()
        let model = ScriptedModel([reply(call("read_file", ["path": "a.txt"])), reply(call("list_files", [:])), reply(call("read_file", ["path": "a.txt", "offset": 1])),
                                   ModelReply(text: "Finished after continuing.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        agent.stepLimit = 2
        await agent.run(&session, request: "Look around")
        XCTAssertEqual(session.ending?.code, "step_limit")
        XCTAssertTrue(Agent.continuable(session))
        XCTAssertEqual(RunEnding.hint("step_limit", terminal: true), "/continue goes on from here with a fresh budget, or send another message.")
        await agent.run(&session, request: "/continue")
        XCTAssertEqual(session.turns.count, 1, "the same request goes on")
        XCTAssertNotEqual(session.ending?.code, "step_limit")
        XCTAssertTrue(session.turns.last?.answer.contains("Finished after continuing.") == true)
        XCTAssertFalse(Agent.continuable(session))
    }
}

extension JSONDecoder {
    /// Dates as the session store writes them.
    static var iso: JSONDecoder { let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601; return decoder }
}
extension JSONEncoder {
    static var iso: JSONEncoder { let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; return encoder }
}
