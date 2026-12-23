import XCTest
@testable import MasonCore

/// Harness fixes (paths, long output, errors that say what to do), declared abilities, the track record, context
/// advice and the "Mason caught" ledger. The same cases as Windows' and Linux's tests of the same spec.
final class ModelAbilitiesTests: XCTestCase {
    var base: URL!
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-abilities-" + UUID().uuidString)
        folder = base.appendingPathComponent("site"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "<!doctype html><h1>Hello</h1>\n".write(to: folder.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    func session(_ permission: Permission) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }

    // MARK: A3 paths small models use

    func testPathAliasesMeanTheWorkspace() throws {
        let workspace = try Workspace(path: folder.path)
        let root = workspace.root.path
        XCTAssertEqual(workspace.alias("/"), ".")
        XCTAssertEqual(workspace.alias("/workspace"), ".")
        XCTAssertEqual(workspace.alias("/workspace/"), ".")
        XCTAssertEqual(workspace.alias("/workspace/css/site.css"), "css/site.css")
        XCTAssertEqual(workspace.alias("./"), ".")
        XCTAssertEqual(workspace.alias(root), ".")
        XCTAssertEqual(workspace.alias(root + "/index.html"), "index.html")
        XCTAssertNil(workspace.alias("/etc/passwd"))
        XCTAssertNil(workspace.alias("index.html"))
        XCTAssertEqual(try workspace.read("/workspace/index.html"), "<!doctype html><h1>Hello</h1>\n")
        XCTAssertEqual(try workspace.read(root + "/index.html"), "<!doctype html><h1>Hello</h1>\n")
        XCTAssertThrowsError(try workspace.read("/etc/passwd"))
        XCTAssertEqual(try workspace.files(under: "/").paths, ["index.html"])
    }

    func testTheSystemPromptNamesTheRootAsDotNotItsAbsolutePath() throws {
        let (_, session) = try session(.reviewEdits)
        let prompt = Agent.systemPrompt(session)
        XCTAssertTrue(prompt.contains("Workspace root is '.'"))
        XCTAssertFalse(prompt.contains(session.workspace))
    }

    func testACorrectedPathIsNoteNotAPathError() async throws {
        var (store, session) = try session(.workspaceEdits)
        let model = ScriptedModel([
            call("read_file", ["path": "/workspace/index.html"]),
            call("write_file", ["path": "/workspace/notes/todo.md", "content": "one\n"]),
            call("read_file", ["path": "/"]),
            call("read_file", ["path": "/etc/passwd"]),
            ModelReply(text: "Done."),
        ])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Look")
        XCTAssertEqual(session.state, "Completed", "a corrected path and one rejected one do not make two path errors in a row")
        XCTAssertEqual(session.activities.map(\.state), [.completed, .completed, .failed, .failed])
        XCTAssertEqual(session.activities[1].subject, "notes/todo.md")
        XCTAssertTrue(FileManager.default.fileExists(atPath: folder.appendingPathComponent("notes/todo.md").path))
        let kinds = (session.caught ?? []).map(\.kind)
        XCTAssertEqual(kinds.filter { $0 == "path" }.count, 4, "two corrected, \"/\" corrected to the root, and /etc/passwd rejected with guidance")
    }

    // MARK: A4 long output

    func testOutputKeepsTheHeadAndTheTailWithTheOmittedSizeBetween() {
        let buffer = OutputBuffer(limit: 64 * 1024)
        buffer.append(Data(repeating: UInt8(ascii: "a"), count: 32 * 1024))
        buffer.append(Data(repeating: UInt8(ascii: "b"), count: 36 * 1024))
        buffer.append(Data(repeating: UInt8(ascii: "c"), count: 32 * 1024))
        let (text, truncated, _) = buffer.snapshot()
        XCTAssertTrue(truncated)
        XCTAssertTrue(text.hasPrefix(String(repeating: "a", count: 32 * 1024) + "\n[… 36 KiB omitted …]\n"))
        XCTAssertTrue(text.hasSuffix(String(repeating: "c", count: 32 * 1024)))
        let small = OutputBuffer(limit: 64 * 1024)
        small.append(Data("exit fine".utf8))
        XCTAssertEqual(small.snapshot().0, "exit fine")
        XCTAssertFalse(small.snapshot().1)
    }

    func testClippedOutputIsNotAFailure() async throws {
        let workspace = try Workspace(path: folder.path)
        let result = try await Shell.run("i=0; while [ $i -lt 3000 ]; do echo \"line $i of the long output\"; i=$((i+1)); done; echo END", in: workspace, sandboxed: false)
        XCTAssertEqual(result.exitCode, 0)
        XCTAssertTrue(result.truncated)
        XCTAssertTrue(result.output.contains("line 0 of"), "the start is kept")
        XCTAssertTrue(result.output.contains(" KiB omitted …]"))
        XCTAssertTrue(result.output.hasSuffix("END\n"), "the end is kept")
        var (store, session) = try self.session(.workspaceEdits)
        let model = ScriptedModel([call("run_shell", ["command": "i=0; while [ $i -lt 3000 ]; do echo \"line $i of the long output\"; i=$((i+1)); done"]), ModelReply(text: "Done.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Run it")
        XCTAssertEqual(session.activities.first?.state, .completed, "exit 0 with clipped output is a passed command")
    }

    // MARK: A5 errors that say what to do next

    func testEditErrorsSayWhatToDoNext() {
        XCTAssertEqual(Agent.snippetProblem("missing", occurrences: 0, path: "a.js"), "old_text was not found in a.js. Read the file again and copy the passage exactly.")
        XCTAssertEqual(Agent.snippetProblem("x", occurrences: 3, path: "a.js"), "old_text matches 3 places in a.js. Include more surrounding lines so it matches once.")
        XCTAssertEqual(Agent.snippetProblem("12\tconst a = 1;\n13\tconst b = 2;", occurrences: 0, path: "a.js"), "old_text starts with line numbers from read_file; copy the text without them.")
        XCTAssertEqual(Agent.snippetProblem("4: let x", occurrences: 0, path: "a.js"), Agent.lineNumbersMessage)
        XCTAssertFalse(Agent.lineNumbered("let a = 12\n"))
    }

    func testALongFileSaysWhereToReadOn() async throws {
        let lines = (1...4000).map { "line \($0) " + String(repeating: "x", count: 20) }
        try lines.joined(separator: "\n").write(to: folder.appendingPathComponent("long.txt"), atomically: true, encoding: .utf8)
        var (store, session) = try session(.reviewEdits)
        let model = ScriptedModel([call("read_file", ["path": "long.txt"]), ModelReply(text: "Done.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Read")
        let result = model.seen[1].last!.content
        // The model's copy keeps the start and the end, where the note says how to read on (small-model-harness.md §2).
        XCTAssertNotNil(result.range(of: #"\[Lines 1–\d+ of 4000 shown\. Read the rest with read_file offset=\d+ limit=200\.\]$"#, options: .regularExpression), String(result.suffix(120)))
        XCTAssertTrue(result.hasPrefix("1\tline 1 "))
        XCTAssertTrue(result.contains("characters left out of the middle to fit the model's context."))
        XCTAssertFalse(result.contains("[File clipped.]"))
        try Data(repeating: UInt8(ascii: "a"), count: Workspace.maxFileBytes + 10).write(to: folder.appendingPathComponent("huge.txt"))
        var (store2, session2) = try self.session(.reviewEdits)
        let again = ScriptedModel([call("read_file", ["path": "huge.txt"]), ModelReply(text: "Done.")])
        await Agent(store: store2, model: again, approve: { _ in true }, emit: { _ in }).run(&session2, request: "Read")
        // Larger than 2 MiB is paged, not refused (harness-parity §5).
        XCTAssertTrue(again.seen[1].last!.content.hasPrefix("[huge.txt is larger than 2 MiB, so it is shown a page at a time.]"), String(again.seen[1].last!.content.prefix(200)))
        XCTAssertLessThan(again.seen[1].last!.content.count, 200_000)
    }

    func testCheckPageDescriptionListsHeadingAndCanvasSteps() throws {
        let description = Agent.extraTools(session: Session(workspace: folder.path), workspace: try Workspace(path: folder.path)).first { $0.name == "check_page" }?.description
        try XCTSkipIf(description == nil, "check_page is offered only where a browser is installed")
        XCTAssertTrue(description?.contains("expect_heading") == true)
        XCTAssertTrue(description?.contains("expect_canvas") == true)
    }

    // MARK: B1 declared abilities

    static let qwenProps = #"{"default_generation_settings":{"n_ctx":32768},"modalities":{"vision":false,"audio":false},"chat_template_caps":{"supports_tool_calls":true,"supports_parallel_tool_calls":true}}"#
    static let qwenModels = #"{"object":"list","data":[{"id":"qwen2.5-coder-7b-instruct-q4_k_m.gguf","object":"model","meta":{"vocab_type":2,"n_vocab":152064,"n_ctx_train":32768,"n_embd":3584,"n_params":7615616512,"size":4677120000}}]}"#
    static let inklingProps = #"{"modalities":{"vision":true,"audio":false,"video":true},"chat_template_caps":{"supports_tool_calls":true,"reasoning_effort_levels":["none","minimal","low","medium","high","max"]}}"#
    static let inklingModels = #"{"data":[{"id":"inkling","meta":{"n_ctx_train":1048576,"n_params":27300000000}}]}"#

    func testLlamaCppDeclarationsAreReadFromPropsAndModels() throws {
        let qwen = try XCTUnwrap(ModelAbilities.parseLlamaCpp(props: Data(Self.qwenProps.utf8), models: Data(Self.qwenModels.utf8)))
        XCTAssertEqual(qwen.vision, false)
        XCTAssertEqual(qwen.toolCalls, true)
        XCTAssertEqual(qwen.contextTrain, 32768)
        XCTAssertEqual(qwen.parameters, 7_615_616_512)
        XCTAssertEqual(qwen.source, "llama.cpp")
        XCTAssertEqual(ModelAbilities.chips(qwen), ["Calls tools", "Up to 32K context", "7.6B parameters"])
        XCTAssertFalse(ModelAbilities.readsImages(server: qwen, file: nil))

        let inkling = try XCTUnwrap(ModelAbilities.parseLlamaCpp(props: Data(Self.inklingProps.utf8), models: Data(Self.inklingModels.utf8)))
        XCTAssertEqual(inkling.vision, true)
        XCTAssertEqual(inkling.video, true)
        XCTAssertEqual(inkling.audio, false)
        XCTAssertEqual(inkling.reasoningLevels, ["none", "minimal", "low", "medium", "high", "max"])
        XCTAssertEqual(inkling.contextTrain, 1_048_576)
        XCTAssertEqual(ModelAbilities.chips(inkling), ["Reads images", "Reads video", "Calls tools", "Reasoning: minimal, low, medium, high, max", "Up to 1M context", "27.3B parameters"])
        XCTAssertEqual(ModelAbilities.groups(server: inkling, file: nil).first?.source, "Declared by the model file and llama.cpp")
        XCTAssertEqual(ModelAbilities.contextWords(262_144), "Up to 262K context")
        XCTAssertEqual(ModelAbilities.chips(DeclaredAbilities(source: "file")), ["Not declared"])
    }

    func testOtherServersAndCardsDeclareTheirOwnWay() throws {
        let ollama = try XCTUnwrap(ModelAbilities.parseOllama(Data(#"{"capabilities":["completion","tools","vision"],"model_info":{"general.architecture":"gemma3","general.parameter_count":4300000000,"gemma3.context_length":131072}}"#.utf8)))
        XCTAssertEqual(ollama.vision, true); XCTAssertEqual(ollama.toolCalls, true); XCTAssertEqual(ollama.contextTrain, 131072)
        let studio = try XCTUnwrap(ModelAbilities.parseLMStudio(Data(#"{"data":[{"id":"a","type":"llm","capabilities":["tool_use"],"max_context_length":32768},{"id":"b","type":"vlm"}]}"#.utf8), model: "b"))
        XCTAssertEqual(studio.vision, true)
        XCTAssertNil(ModelAbilities.parseLMStudio(Data(#"{"data":[]}"#.utf8), model: "b"))
        var card = DeclaredAbilities(source: "file")
        card.cardTask = "image-text-to-text"
        card.cardTags = ["gguf", "transformers", "ocr", "documents", "en", "license:apache-2.0", "base_model:x/y", "conversational", "image-text-to-text", "region:us", "imatrix"]
        XCTAssertEqual(ModelAbilities.meaningfulTags(card.cardTags!, task: card.cardTask), ["OCR", "documents"])
        XCTAssertEqual(ModelAbilities.cardChips(card), ["Reads images", "Card: OCR, documents"])
        XCTAssertEqual(ModelAbilities.specialty(card), "OCR")
        XCTAssertEqual(ModelAbilities.groups(server: nil, file: card).last, AbilityGroup(source: "Declared by its model card", chips: ["Reads images", "Card: OCR, documents"]))
    }

    func testThinkingIsDeclaredByTheServerOrItsTemplate() {
        func said(_ json: String) -> Bool? { ModelAbilities.parseLlamaCpp(props: Data(json.utf8), models: nil)?.thinks }
        XCTAssertEqual(said(#"{"chat_template": "{% if enable_thinking %}<think>{% endif %}"}"#), true)
        XCTAssertEqual(said(#"{"chat_template": "{{ messages }}"}"#), false)
        XCTAssertEqual(said(#"{"chat_template_caps": {"reasoning_effort_levels": ["none", "low", "high"]}}"#), true)
        XCTAssertEqual(said(#"{"chat_template_caps": {"reasoning_effort_levels": ["none"]}}"#), false)
        XCTAssertNil(DeclaredAbilities(source: "file").thinks, "nothing said")
    }

    func testTheWarningForPagesAndWindows() {
        XCTAssertEqual(ImageWords.problem(model: "Qwen", readsImages: false), "Qwen can't read images, so it can't look at pages or windows. Pick a model that reads images for that.")
        XCTAssertNil(ImageWords.problem(model: "Qwen", readsImages: true))
    }

    // MARK: B3 the track record

    func testARunCarriesTheSpeedOfItsLastReplyIntoTheRecord() async throws {
        var (store, session) = try session(.workspaceEdits)
        // The server timed the reply itself: that figure is the one kept, as on Windows and Linux.
        let model = ScriptedModel([ModelReply(text: "Done.", completionTokens: 40, tokensPerSecond: 131.26)])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Say done")
        XCTAssertEqual(session.tokensPerSecond, 131.26)
        let first = try XCTUnwrap(ModelRecords.record("scripted", home: home)?.speed)
        XCTAssertEqual(first.tokensPerSecond, 131.3, "the server's own figure, to one decimal")
        XCTAssertFalse(first.at.isEmpty)
        // A run whose server gave no timing keeps that speed: the conversation shows what was written over the whole
        // request's time, which is not a writing speed. The run is counted all the same.
        var (_, next) = try self.session(.workspaceEdits)
        let untimed = ScriptedModel([ModelReply(text: "Nothing to do.", completionTokens: 40)]); untimed.delay = 100_000_000
        await Agent(store: store, model: untimed, approve: { _ in true }, emit: { _ in }).run(&next, request: "Again")
        XCTAssertNotNil(next.tokensPerSecond)
        let record = try XCTUnwrap(ModelRecords.record("scripted", home: home))
        XCTAssertEqual(record.speed, first)
        XCTAssertEqual(record.jobs.coding.runs, 2)
    }

    func testARunIsRecordedAndMergedWithWhatAnotherWriterSaved() async throws {
        var (store, session) = try session(.workspaceEdits)
        let model = ScriptedModel([
            call("read_file", ["path": "index.html"]),
            call("edit_file", ["path": "index.html", "old_text": "Hello", "new_text": "Hi"]),
            call("edit_file", ["path": "index.html", "old_text": "nothing like this", "new_text": "x"]),
            call("run_shell", ["command": "exit 3"]),
            ModelReply(text: "Done.", promptTokens: 2100),
        ])
        model.window = 32768
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Change it")
        XCTAssertEqual(session.contextWindow, 32768)
        // Another writer (the command line, say) saves a different model in between.
        ModelRecords.update("other.gguf", name: "Other", home: home) { $0.jobs.coding.runs = 7 }
        let record = try XCTUnwrap(ModelRecords.record("scripted", home: home))
        XCTAssertEqual(record.jobs.coding.runs, 1)
        XCTAssertEqual(record.jobs.coding.completed, 1)
        XCTAssertEqual(record.tools["read"]?.ok, 1)
        XCTAssertEqual(record.tools["edit"]?.ok, 1)
        XCTAssertEqual(record.tools["edit"]?.failed, 1)
        XCTAssertEqual(record.tools["command"]?.ok, 1, "a nonzero exit is a normal result")
        XCTAssertEqual(record.caught["stale_edit"], 1)
        XCTAssertEqual(record.contexts["32768"]?.runs, 1)
        XCTAssertEqual(record.contexts["32768"]?.peakPromptTokens, 2100)
        XCTAssertEqual(ModelRecords.record("other.gguf", home: home)?.jobs.coding.runs, 7)
        // A second run adds to the first.
        var (_, next) = try self.session(.workspaceEdits)
        await Agent(store: store, model: ScriptedModel([ModelReply(text: "Nothing to do.")]), approve: { _ in true }, emit: { _ in }).run(&next, request: "Again")
        XCTAssertEqual(ModelRecords.record("scripted", home: home)?.jobs.coding.runs, 2)
        XCTAssertEqual(ModelRecords.load(home: home).models.count, 2)
        // The file has the shared shape, memory unknown written as null.
        ModelRecords.recordStart(key: "other.gguf", name: "Other", context: 16384, home: home)
        ModelRecords.recordStart(key: "other.gguf", name: "Other", context: 65536, error: "out of memory", home: home)
        let text = try String(contentsOf: home.appendingPathComponent("model-records.json"), encoding: .utf8)
        for field in ["\"version\" : 1", "\"computerUse\"", "\"memoryGiB\" : null", "\"startFailures\" : 1", "\"lastStartError\" : \"out of memory\"", "\"ranOutOfRoom\"", "\"updated\""] {
            XCTAssertTrue(text.contains(field), field)
        }
        let decoded = try JSONDecoder().decode(ModelRecordFile.self, from: Data(#"{"version":1,"models":{"a.gguf":{"name":"A","jobs":{"coding":{"runs":2}}}}}"#.utf8))
        XCTAssertEqual(decoded.models["a.gguf"]?.jobs.coding.runs, 2, "a record with missing fields still reads")
    }

    func testTheTrackRecordRowsAndEmptyLine() {
        XCTAssertEqual(TrackRecord.title(nil), "No runs yet. This fills in as you use the model.")
        XCTAssertTrue(TrackRecord.rows(nil).isEmpty)
        var record = ModelRecord(name: "m")
        record.jobs.coding.runs = 4
        record.tools["edit"] = { var t = ModelRecord.Tool(); t.ok = 9; t.failed = 1; return t }()
        record.caught = ["loop": 2, "path": 4]
        XCTAssertEqual(TrackRecord.title(record), "Track record here · from your last 4 runs")
        let rows = TrackRecord.rows(record)
        XCTAssertEqual(rows.map(\.label), ["Edits applied", "Commands passed", "Page checks passed", "Computer use steps", "Mason caught per run"])
        XCTAssertEqual(rows[0].text, "9 of 10"); XCTAssertEqual(rows[0].fraction, 0.9)
        XCTAssertEqual(rows[1].text, "none yet"); XCTAssertNil(rows[1].fraction)
        XCTAssertEqual(rows[4].text, "1.5")
    }

    // MARK: B5 context sizes

    func testContextSuggestionAndNotesFollowTheAgentRules() {
        let profile = ModelMemoryProfile(weightBytes: 4 * ModelMemory.gib, kvBytesPerToken: 57344, workspaceBytes: 0.75 * ModelMemory.gib, maxContext: 131072)
        let roomy = MemoryReading(freeBytes: 40 * ModelMemory.gib, totalBytes: 64 * ModelMemory.gib, label: "Unified memory")
        let sizes = [4096, 8192, 16384, 32768, 65536, 131072]
        XCTAssertEqual(ContextAdvice.suggest(sizes, profile: profile, memory: roomy, record: nil), 131072, "the largest that fits, up to what the model declares")
        var longer = profile; longer.maxContext = 262144
        XCTAssertEqual(ContextAdvice.suggest(sizes + [262144], profile: longer, memory: MemoryReading(freeBytes: 400 * ModelMemory.gib, totalBytes: 512 * ModelMemory.gib, label: "Unified memory"), record: nil), 262144, "with no ceiling of its own")
        let tight = MemoryReading(freeBytes: 8.2 * ModelMemory.gib, totalBytes: 16 * ModelMemory.gib, label: "Unified memory")
        XCTAssertEqual(ContextAdvice.suggest(sizes, profile: profile, memory: tight, record: nil), 16384, "else the largest size enough for coding that fits")
        let tiny = MemoryReading(freeBytes: 5.6 * ModelMemory.gib, totalBytes: 8 * ModelMemory.gib, label: "Unified memory")
        XCTAssertNil(ContextAdvice.suggest(sizes, profile: profile, memory: tiny, record: nil), "nothing below the coding floor is suggested")
        XCTAssertTrue(ContextAdvice.note(8192, profile: profile, memory: roomy, record: nil).hasPrefix("small for coding · "))
        XCTAssertTrue(ContextAdvice.note(32768, profile: profile, memory: roomy, record: nil).contains("GiB estimated"))

        var record = ModelRecord(name: "m")
        var worked = ModelRecord.Context(); worked.starts = 3; worked.runs = 3; worked.peakPromptTokens = 21_400; worked.memoryGiB = 18.0
        var full = ModelRecord.Context(); full.runs = 1; full.ranOutOfRoom = 1; full.starts = 1
        var failed = ModelRecord.Context(); failed.startFailures = 1; failed.lastStartError = "out of memory"
        var small = ModelRecord.Context(); small.starts = 1; small.runs = 2; small.peakPromptTokens = 7000
        record.contexts = ["65536": worked, "16384": full, "131072": failed, "8192": small]
        XCTAssertEqual(ContextAdvice.note(65536, profile: profile, memory: roomy, record: record), "worked in 3 runs · peak 21.4K · 18.0 GiB measured")
        XCTAssertEqual(ContextAdvice.note(16384, profile: profile, memory: roomy, record: record), "small for coding · ran out of room in 1 run", "a size whose runs mostly ran out of room is too small")
        XCTAssertEqual(ContextAdvice.note(131072, profile: profile, memory: roomy, record: record), "didn't start: out of memory")
        XCTAssertEqual(ContextAdvice.note(8192, profile: profile, memory: roomy, record: record), "worked in 2 runs · peak 7.0K", "a size below the floor that worked is not too small")
        XCTAssertFalse(ContextAdvice.rows(sizes, profile: profile, memory: roomy, record: record).first { $0.tokens == 8192 }!.tooSmall)
        XCTAssertEqual(ContextAdvice.suggest(sizes, profile: profile, memory: tiny, record: record), 8192, "under pressure, the size whose runs finished here")
        XCTAssertEqual(MemoryFit.budget(physical: 1000, available: 200), 200)
        XCTAssertEqual(MemoryFit.budget(physical: 1000, available: 900), 600)
        XCTAssertEqual(MemoryFit.budget(physical: 1000, available: nil), 600)

        // No estimate for this architecture: no figure is repeated across sizes.
        let unknown = ModelMemoryProfile(weightBytes: 10 * ModelMemory.gib, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 65536, unknownReason: "no estimate")
        XCTAssertNil(ContextAdvice.suggest(sizes, profile: unknown, memory: tiny, record: record))
        XCTAssertFalse(ContextAdvice.recommend(unknown, memory: tiny, record: record).gpu)
        XCTAssertEqual(ContextAdvice.recommend(unknown, memory: roomy, record: nil).context, 65536)
        XCTAssertEqual(ContextAdvice.suggest(sizes, profile: unknown, memory: roomy, record: nil), 65536)
        let notes = sizes.prefix(5).map { ContextAdvice.note($0, profile: unknown, memory: roomy, record: nil) }
        XCTAssertEqual(notes.suffix(3), ["memory measured when started", "memory measured when started", "memory measured when started"])
        XCTAssertTrue(ModelRecords.ranOutOfRoom(compactions: 4, detail: ""))
        XCTAssertTrue(ModelRecords.ranOutOfRoom(compactions: 0, detail: Compaction.fullMessage))
        XCTAssertFalse(ModelRecords.ranOutOfRoom(compactions: 3, detail: ""))
    }

    // MARK: C1 the ledger in a scripted run

    func testLedgerKindsAreRecordedInAScriptedRun() async throws {
        var (store, session) = try session(.workspaceEdits)
        try "const a = 1;\n".write(to: folder.appendingPathComponent("app.js"), atomically: true, encoding: .utf8)
        let escaped = #"<!doctype html>\n<html>\n  <body>\n    <h1>Hi</h1>\n  </body>\n</html>"#
        var replies: [ModelReply] = [
            ModelReply(text: "I will read it.\n```json\n{\"name\":\"read_file\",\"arguments\":{\"path\":\"app.js\"}}\n```", promptTokens: 1000),
            call("read_file", ["path": "/workspace/app.js"]),
            call("edit_file", ["path": "app.js", "old_text": "1\tconst a = 1;", "new_text": "const a = 2;"]),
            call("write_file", ["path": "page.html", "content": escaped]),
        ]
        // The same listing five times in a row in a run nobody watches: the third hears so, the fifth does not run.
        replies += Array(repeating: call("list_files", ["path": "."]), count: 5)
        let model = ScriptedModel(replies)
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        agent.unattended = true
        await agent.run(&session, request: "Fix it")
        let kinds = (session.caught ?? []).map(\.kind)
        XCTAssertEqual(session.ending?.code, "model_loop")
        for kind in ["recovered_call", "path", "stale_edit", "escaped_write", "loop"] { XCTAssertTrue(kinds.contains(kind), kind) }
        XCTAssertEqual(session.turns.last?.caught?.map(\.kind), kinds, "the request keeps its own ledger too")
        XCTAssertTrue(session.caught!.allSatisfy { CaughtKinds.all.contains($0.kind) })
        XCTAssertEqual(session.caught?.first { $0.kind == "stale_edit" }?.activityId, session.activities[2].id)
        let summary = try XCTUnwrap(CaughtKinds.summary(session.caught!))
        XCTAssertTrue(summary.hasPrefix("Mason caught \(kinds.count): "))
        XCTAssertTrue(summary.contains("1 tool call recovered"))
        XCTAssertEqual(CaughtKinds.label("script_error"), "Caught a JavaScript error")
        XCTAssertEqual(CaughtKinds.phrase("loop", 2), "2 loops stopped")
        // Each entry is placed beside its call, and the record counts them.
        XCTAssertTrue(session.caught!.allSatisfy { CaughtKinds.position($0, activities: session.activities) <= session.activities.count })
        XCTAssertEqual(ModelRecords.record("scripted", home: home)?.caught["loop"], kinds.filter { $0 == "loop" }.count)
        XCTAssertEqual(LiveStrip.parts(session).first, "Mason caught \(kinds.count)")
    }

    func testCompactionIsAThreadLineNotOnTheLedger() async throws {
        var (store, session) = try session(.workspaceEdits)
        let model = ScriptedModel([
            ModelReply(toolCalls: [ToolCall(id: "a", name: "read_file", arguments: #"{"path":"index.html"}"#)]),
            ModelReply(toolCalls: [ToolCall(id: "b", name: "list_files", arguments: #"{"path":"."}"#)]),
            ModelReply(toolCalls: [ToolCall(id: "c", name: "read_lines", arguments: #"{"path":"index.html","start":1,"count":1}"#)]),
            ModelReply(toolCalls: [ToolCall(id: "d", name: "search_files", arguments: #"{"query":"Hello"}"#)], promptTokens: 950),
            ModelReply(text: "Summary of the work so far."),
            ModelReply(text: "Done.", promptTokens: 300),
        ])
        model.window = 1000
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Look")
        XCTAssertTrue((session.caught ?? []).isEmpty)
        XCTAssertEqual(session.turns.last?.compacted?.count, 1)
        XCTAssertEqual(ModelRecords.record("scripted", home: home)?.contexts["1000"]?.compactions, 1)
    }

    // MARK: A8 visual judgement

    // MARK: B7 checks that never ran

}
