import XCTest
@testable import MasonCore

/// docs/design/run-fixes.md, the Checks list: thoughts folded, a steer shown at once, the context suggestion and the KV
/// estimate for any architecture, clearing old tool results, the projector one folder up, view_design's overflow,
/// region and loads, the design skill's words, Start a design and `/design new`.
final class RunFixesTests: XCTestCase {
    var base: URL!
    var folder: URL { base.appendingPathComponent("project") }
    var home: URL { base.appendingPathComponent("home") }
    var workspace: Workspace!

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-runfix-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        workspace = try Workspace(path: folder.path)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    func write(_ path: String, _ text: String) throws { try workspace.write(path, text) }

    func newSession() throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: workspace.root.path, permission: .workspaceEdits))
    }

    // MARK: 1. thoughts start folded

    func testThoughtsStartFoldedLiveAndFinished() {
        XCTAssertFalse(Reasoning.startsOpen, "live and finished thinking start folded; the header opens it")
        XCTAssertEqual(Reasoning.header(seconds: 12), "Thought for 12s")
        XCTAssertEqual(Reasoning.header(seconds: 0.4), "Thought for 1s")
        XCTAssertEqual(Reasoning.header(seconds: nil), "Thought", "a chat reply whose time is not known")
        let start = Date(timeIntervalSince1970: 1000)
        var turn = LiveTurn(started: start)
        turn.apply(.modelCallStarted("step"))
        turn.apply(.reasoning("Let me think."))
        XCTAssertEqual(turn.items.first?.kind, .thinking)
        XCTAssertEqual(turn.items[0].thinkingLabel(now: turn.items[0].started.addingTimeInterval(12)), "Thinking · 12s")
        turn.apply(.text("Done."))
        XCTAssertTrue(turn.items[0].thinkingLabel().hasPrefix("Thought for "), "when it ends the row reads Thought for Ns")
    }

    // MARK: 2. a steer shows at once

    final class Events: @unchecked Sendable {
        let lock = NSLock()
        var steers = WaitingSteers()
        var given: [String] = []
        var nextRequests: [String] = []
        func sent(_ text: String) { lock.lock(); steers.sent(text); lock.unlock() }
        func receive(_ event: AgentEvent) {
            lock.lock(); defer { lock.unlock() }
            switch event {
            case .steered(let text): given.append(text); steers.given(text)
            case .followUp(_, let text): nextRequests.append(text); steers.given(text)
            default: break
            }
        }
        var waiting: [String] { lock.lock(); defer { lock.unlock() }; return steers.texts }
    }

    func testASteerShowsAtOnceAndItsCaptionGoesWhenTheModelIsGivenIt() async throws {
        XCTAssertEqual(Agent.steerWaiting, "Mason reads this at its next step")
        var (store, session) = try newSession()
        try write("a.txt", "alpha")
        let model = ScriptedModel([call("read_file", ["path": "a.txt"]), ModelReply(text: "Done, with tabs.")])
        model.delay = 200_000_000
        let events = Events()
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { events.receive($0) })
        var shownAtOnce: [String] = []
        model.onRequest = { number in
            guard number == 1 else { return }
            try? agent.sendWhileRunning("Use tabs, please.", steer: true)
            events.sent("Use tabs, please.")
            shownAtOnce = events.waiting
        }
        await agent.run(&session, request: "Read a.txt")
        XCTAssertEqual(shownAtOnce, ["Use tabs, please."], "the message is in the thread at once, with its caption")
        XCTAssertEqual(events.given, ["Use tabs, please."], "the engine handed it to the model at the next call")
        XCTAssertEqual(events.waiting, [], "the caption went once the model was given it")
        XCTAssertTrue(model.seen[1].map(\.content).joined().contains("Use tabs, please."))
        XCTAssertEqual(session.turns.last?.steering, ["Use tabs, please."], "it stays as the request's steering bubble")
    }

    func testASteerTheRunEndedBeforeReadingBecomesTheNextRequest() async throws {
        var (store, session) = try newSession()
        let model = ScriptedModel([ModelReply(text: "Done."), ModelReply(text: "Now in blue.")])
        model.delay = 200_000_000
        let events = Events()
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { events.receive($0) })
        model.onRequest = { number in
            guard number == 1 else { return }
            try? agent.sendWhileRunning("Make it blue.", steer: true)
            events.sent("Make it blue.")
        }
        await agent.run(&session, request: "Say done")
        XCTAssertEqual(events.waiting, [], "given to the model, or the next request: either way the caption goes")
        XCTAssertTrue(events.given.contains("Make it blue.") || events.nextRequests.contains("Make it blue."))
        var steers = WaitingSteers()
        steers.sent("  one ")
        steers.sent("two")
        XCTAssertEqual(steers.texts, ["one", "two"])
        XCTAssertFalse(steers.given("three"))
        XCTAssertTrue(steers.given("one"))
        steers.ended()
        XCTAssertTrue(steers.isEmpty, "the run ended: nothing waits on it")
    }

    // MARK: 3. context

    func qwen4exp(_ extra: [(String, GgufHeader.Value)] = []) -> GgufHeader {
        GgufHeader(entries: [
            ("general.architecture", .text("qwen4exp")),
            ("qwen4exp.block_count", .u32(40)),
            ("qwen4exp.context_length", .u32(1_048_576)),
            ("qwen4exp.embedding_length", .u32(2048)),
            ("qwen4exp.attention.head_count", .u32(16)),
            ("qwen4exp.attention.head_count_kv", .u32(2)),
            ("qwen4exp.attention.key_length", .u32(256)),
            ("qwen4exp.attention.value_length", .u32(256)),
        ] + extra)
    }

    func gguf(_ name: String, _ header: GgufHeader) throws -> URL {
        let file = base.appendingPathComponent(name)
        try (header.bytes() + Data(count: 4096)).write(to: file)
        return file
    }

    func testTheKvEstimateComesFromTheHeaderFieldsOfAnyArchitecture() throws {
        let plain = ModelMemory.readGguf(try gguf("plain.gguf", qwen4exp()))
        XCTAssertNil(plain.unknownReason, "an architecture outside the list is estimated from its header")
        XCTAssertEqual(plain.architecture, "qwen4exp")
        XCTAssertEqual(plain.maxContext, 1_048_576)
        XCTAssertEqual(plain.kvBytesPerToken, 40 * 2 * (256 + 256) * 2)
        XCTAssertTrue(plain.basis.hasPrefix("Estimated from the GGUF header: 40 attention layers"), plain.basis)

        // A hybrid: one attention layer in four; the recurrent layers keep no per-token cache.
        let hybrid = ModelMemory.readGguf(try gguf("hybrid.gguf", qwen4exp([("qwen4exp.full_attention_interval", .u32(4)), ("qwen4exp.ssm.state_size", .u32(128)), ("qwen4exp.ssm.inner_size", .u32(4096))])))
        XCTAssertEqual(hybrid.kvBytesPerToken, 10 * 2 * 512 * 2)
        XCTAssertTrue(hybrid.basis.contains("30 recurrent layers keep no per-token cache"), hybrid.basis)
        XCTAssertGreaterThan(hybrid.workspaceBytes, 0.75 * ModelMemory.gib + ModelMemory.batchBytes(), "the fixed recurrent state is counted once")

        // Head size from embedding_length / head_count when key_length is missing.
        let derived = ModelMemory.readGguf(try gguf("derived.gguf", GgufHeader(entries: qwen4exp().entries.filter { !$0.0.contains("_length") || $0.0.hasSuffix("embedding_length") || $0.0.hasSuffix("context_length") })))
        XCTAssertEqual(derived.kvBytesPerToken, 40 * 2 * (128 + 128) * 2)

        // A state-space model without attention heads keeps no per-token cache at all.
        let ssm = ModelMemory.readGguf(try gguf("ssm.gguf", GgufHeader(entries: [("general.architecture", .text("mamba9")), ("mamba9.block_count", .u32(48)), ("mamba9.context_length", .u32(65536)),
                                                                                  ("mamba9.ssm.state_size", .u32(16)), ("mamba9.ssm.inner_size", .u32(5120))])))
        XCTAssertNil(ssm.unknownReason)
        XCTAssertEqual(ssm.kvBytesPerToken, 0)

        // Missing fields: no estimate, and the measured rule decides.
        let bare = ModelMemory.readGguf(try gguf("bare.gguf", GgufHeader(entries: [("general.architecture", .text("inkling9")), ("inkling9.context_length", .u32(1_048_576))])))
        XCTAssertEqual(bare.unknownReason, ModelMemory.unsupportedArchitecture)

        // The list's own formulas still apply where they are more exact.
        let llama = ModelMemory.readGguf(try gguf("llama.gguf", GgufHeader(entries: [("general.architecture", .text("llama")), ("llama.block_count", .u32(32)), ("llama.attention.head_count", .u32(32)),
                                                                                    ("llama.attention.head_count_kv", .u32(8)), ("llama.embedding_length", .u32(4096)), ("llama.context_length", .u32(32768))])))
        XCTAssertTrue(llama.basis.hasPrefix("GGUF file size"), llama.basis)
    }

    func testTheSuggestionForAnArchitectureWithNoEstimateOffersMoreThan32KAndStepsDownAfterAFailure() {
        let unknown = ModelMemory.unknown(ModelMemory.unsupportedArchitecture, weights: 9 * ModelMemory.gib, maxContext: 1_048_576, declared: true, architecture: "qwen4exp")
        let memory = MemoryReading(freeBytes: 24 * ModelMemory.gib, totalBytes: 32 * ModelMemory.gib, label: "Graphics card")
        let steps = ModelMemory.allSteps(unknown)
        XCTAssertEqual(ContextAdvice.suggest(steps, profile: unknown, memory: memory, record: nil), 131072, "the largest size its weights leave room for, not recorded as failing")

        var record = ModelRecord(name: "Qwen4")
        var started = ModelRecord.Context(); started.starts = 1; started.memoryGiB = 9.9
        record.contexts["32768"] = started
        XCTAssertEqual(ContextAdvice.suggest(steps, profile: unknown, memory: memory, record: record), 131072, "a start at 32K says 32K fits, not that more does not")

        var failed = ModelRecord.Context(); failed.startFailures = 1; failed.lastStartError = "Not enough GPU memory to load this model."
        record.contexts["131072"] = failed
        XCTAssertEqual(ContextAdvice.suggest(steps, profile: unknown, memory: memory, record: record), 65536, "steps down after a recorded failure")
        record.contexts["65536"] = failed
        XCTAssertEqual(ContextAdvice.suggest(steps, profile: unknown, memory: memory, record: record), 32768)
        XCTAssertFalse(ContextAdvice.rows(steps, profile: unknown, memory: memory, record: record).first { $0.tokens == 262144 }!.suggested)

        // A model with an estimate: a recorded start at 32K still offers what is estimated to fit.
        var known = ModelMemoryProfile(weightBytes: 9 * ModelMemory.gib, kvBytesPerToken: 10 * 2 * 512 * 2, workspaceBytes: 1.25 * ModelMemory.gib, maxContext: 1_048_576, architecture: "qwen4exp")
        known.basis = "Estimated from the GGUF header"
        var onlySmall = ModelRecord(name: "Qwen4"); onlySmall.contexts["32768"] = started
        XCTAssertEqual(ContextAdvice.suggest(ModelMemory.allSteps(known), profile: known, memory: memory, record: onlySmall), 262144, "past 128K when it fits")

        // Starting again smaller, and what is said.
        let floor = ContextSizes.codingFloor()
        XCTAssertEqual(ContextStart.smaller(than: 1_048_576), 524288)
        XCTAssertEqual(ContextStart.smaller(than: floor * 2), floor)
        XCTAssertNil(ContextStart.smaller(than: floor), "down to the coding floor and no further")
        XCTAssertEqual(ContextStart.steppedDown(started: 65536, failed: 131072), "Started at 64K: 128K did not fit in the graphics card's memory.")
        XCTAssertTrue(ContextStart.outOfMemory(ModelReadiness.failure(log: "ggml_backend_cuda_buffer_type_alloc_buffer: allocating 12 GiB: cudaMalloc failed: out of memory", managed: true, neededBytes: nil, freeBytes: nil)))
        XCTAssertFalse(ContextStart.outOfMemory(MasonError("llama.cpp stopped while loading: bad file")))
    }

    // MARK: 3. clearing old tool results

    func tool(_ id: String, _ name: String, _ arguments: String) -> ChatMessage {
        ChatMessage(role: "assistant", content: "", toolCalls: [ToolCall(id: id, name: name, arguments: arguments)])
    }

    func longSession(results: Int) -> Session {
        var session = Session(workspace: folder.path)
        session.messages = [ChatMessage(role: "system", content: "sys"), ChatMessage(role: "user", content: "Design the home page " + String(repeating: "u", count: 400))]
        let page = (1...412).map { "\($0)\tline \($0)" }.joined(separator: "\n")
        for index in 0..<results {
            let id = "c\(index)"
            switch index % 3 {
            case 0:
                session.messages.append(tool(id, "read_file", #"{"path": "design/home.html"}"#))
                session.messages.append(ChatMessage(role: "tool", content: page, toolCallId: id))
            case 1:
                session.messages.append(tool(id, "edit_file", #"{"path": "design/home.html"}"#))
                session.messages.append(ChatMessage(role: "tool", content: "Edited design/home.html: replaced 1 block.\n" + String(repeating: "+ changed\n", count: 60), toolCallId: id))
            default:
                session.messages.append(tool(id, "update_plan", #"{"plan": []}"#))
                session.messages.append(ChatMessage(role: "tool", content: "Plan:\n" + String(repeating: "- step\n", count: 80), toolCallId: id))
            }
            session.messages.append(ChatMessage(role: "assistant", content: "Looking again " + String(repeating: "m", count: 400)))
        }
        return session
    }

    func testOldToolResultsAreClearedFirstAndASummaryOnlyWhenThatIsNotEnough() async throws {
        XCTAssertEqual(Compaction.clearedNote(tool: "read_file", argument: "design/home.html", lines: 412),
                       "[Cleared to save room: read_file design/home.html, 412 lines. Run it again if you need it.]")
        XCTAssertEqual(Compaction.clearedLine, "Cleared old tool results to make room")

        var session = longSession(results: 12)
        let before = session.messages
        let cleared = Compaction.clearOldToolResults(&session)
        let results = session.messages.enumerated().filter { $0.element.role == "tool" }
        // The four oldest of twelve: two reads and one edit are cleared; the plan is never cleared.
        XCTAssertEqual(cleared, 3)
        XCTAssertEqual(results[0].element.content, "[Cleared to save room: read_file design/home.html, 412 lines. Run it again if you need it.]")
        XCTAssertEqual(results[1].element.content, "Edited design/home.html: replaced 1 block.", "an edit keeps its one-line result")
        XCTAssertTrue(results[2].element.content.hasPrefix("Plan:\n- step"), "the plan is never cleared")
        for (offset, result) in results.suffix(8) { XCTAssertEqual(result.content, before[offset].content, "the last 8 tool results stay") }
        for (offset, message) in session.messages.enumerated() where message.role != "tool" {
            XCTAssertEqual(message.content, before[offset].content, "the user's messages and the model's words are never cleared")
        }
        XCTAssertEqual(Compaction.clearOldToolResults(&session), 0, "a cleared result is not cleared again")

        // Clearing brings the prompt under 60%: no summary call, and the thread line says so.
        var roomy = longSession(results: 12)
        roomy.promptTokens = 800
        let quiet = ScriptedModel([])
        let done = try await Compaction.makeRoom(&roomy, model: quiet, keep: 6, window: 1000)
        XCTAssertEqual(done, "cleared")
        XCTAssertTrue(quiet.seen.isEmpty, "no summary was asked for")
        XCTAssertLessThan(roomy.promptTokens ?? .max, 600)
        XCTAssertNil(roomy.archived, "nothing was archived")
        XCTAssertEqual(Compacted(at: 0, before: 900, after: 500, cleared: true).line, "Cleared old tool results to make room")
        XCTAssertEqual(Compacted(at: 0, before: 26000, after: 14000).line, "Context compacted · 26k → 14k")

        // Not enough room after clearing: the summary is written as before.
        var tight = longSession(results: 6)
        tight.promptTokens = 95_000
        let writer = ScriptedModel([ModelReply(text: "## The request\nDesign the home page.")])
        let summarized = try await Compaction.makeRoom(&tight, model: writer, keep: 2, window: 100_000)
        XCTAssertEqual(summarized, "summarized")
        XCTAssertEqual(writer.seen.count, 1)

        // The model record keeps cleared-only and summary compactions apart.
        var run = Session(workspace: folder.path)
        run.contextWindow = 32768
        var turn = Turn(request: "Design", firstActivity: 0)
        turn.compacted = [Compacted(at: 0, before: 30000, after: 15000, cleared: true), Compacted(at: 1, before: 30000, after: 9000)]
        run.turns = [turn]
        run.ending = RunEnding(code: "done")
        ModelRecords.recordRun(run, turn: 0, key: "qwen4.gguf", name: "Qwen4", peakPromptTokens: 30000, home: home)
        let context = ModelRecords.record("qwen4.gguf", home: home)?.contexts["32768"]
        XCTAssertEqual(context?.cleared, 1)
        XCTAssertEqual(context?.compactions, 1)
    }

    // MARK: 4. the projector one folder up

    func touch(_ url: URL) throws {
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data(count: 16).write(to: url)
    }

    func testTheProjectorIsFoundOneFolderUp() throws {
        let snapshot = base.appendingPathComponent("hub/models--unsloth--Qwen4-35B-A3B-GGUF/snapshots/0123abcd")
        let weights = snapshot.appendingPathComponent("UD-IQ1_S/Qwen4-35B-A3B-UD-IQ1_S-00001-of-00002.gguf")
        try touch(weights)
        try touch(snapshot.appendingPathComponent("UD-IQ1_S/Qwen4-35B-A3B-UD-IQ1_S-00002-of-00002.gguf"))
        XCTAssertNil(Projector.find(for: weights.path))
        try touch(snapshot.appendingPathComponent("mmproj-F32.gguf"))
        try touch(snapshot.appendingPathComponent("mmproj-F16.gguf"))
        XCTAssertEqual(Projector.find(for: weights.path)?.lastPathComponent, "mmproj-F16.gguf", "F16 first")
        let model = LocalModel(name: "Qwen4-35B-A3B-UD-IQ1_S-00001-of-00002", path: weights.path, bytes: 16_000_000, source: "Hugging Face")
        XCTAssertEqual(model.role, .vision, "a model with a projector reads pictures")
        XCTAssertEqual(model.projector?.lastPathComponent, "mmproj-F16.gguf")
        XCTAssertEqual(ModelAbilities.fromFile(model, home: home).vision, true, "its declared abilities show it")

        // Beside the weights wins.
        try touch(snapshot.appendingPathComponent("UD-IQ1_S/mmproj-BF16.gguf"))
        XCTAssertEqual(Projector.find(for: weights.path)?.lastPathComponent, "mmproj-BF16.gguf")

        // A folder of one model's quants: a name sharing the model's stem counts; another model's does not.
        let quants = base.appendingPathComponent("models/Qwen4-35B-A3B")
        let quant = quants.appendingPathComponent("Q4_K_M/Qwen4-35B-A3B-Q4_K_M.gguf")
        try touch(quant)
        try touch(quants.appendingPathComponent("mmproj-Llama-9B-F16.gguf"))
        XCTAssertNil(Projector.find(for: quant.path), "only generic names or the model's own stem")
        try touch(quants.appendingPathComponent("mmproj-Qwen4-35B-A3B-BF16.gguf"))
        XCTAssertEqual(Projector.find(for: quant.path)?.lastPathComponent, "mmproj-Qwen4-35B-A3B-BF16.gguf")
        XCTAssertEqual(Projector.stem("Qwen4-35B-A3B-UD-IQ1_S-00001-of-00002.gguf"), "qwen4-35b-a3b")

        // Any other parent folder is not looked in.
        let loose = base.appendingPathComponent("loose/coding/model-Q4_K_M.gguf")
        try touch(loose)
        try touch(base.appendingPathComponent("loose/mmproj-F16.gguf"))
        XCTAssertNil(Projector.find(for: loose.path))

        // A download from an image-text-to-text repository brings the projector: F16, else BF16, else F32.
        let builds = [HubBuild(file: "UD-IQ1_S/Qwen4-UD-IQ1_S.gguf", bytes: 9, sha256: ""), HubBuild(file: "mmproj-F32.gguf", bytes: 4, sha256: ""),
                      HubBuild(file: "mmproj-BF16.gguf", bytes: 2, sha256: ""), HubBuild(file: "mmproj-F16.gguf", bytes: 2, sha256: ""), HubBuild(file: "mmproj-Q8_0.gguf", bytes: 1, sha256: "")]
        var repository = HubRepository(id: "unsloth/Qwen4-GGUF", revision: "main", license: "", gated: false, builds: builds)
        XCTAssertNil(repository.projectorForDownload, "only for image-text-to-text")
        repository.task = "image-text-to-text"
        XCTAssertEqual(repository.projectorForDownload?.file, "mmproj-F16.gguf")
        XCTAssertEqual(ModelPicks.projector(Array(builds.filter { $0.file != "mmproj-F16.gguf" }))?.file, "mmproj-BF16.gguf")
    }

    // MARK: 5. view_design

    func testViewDesignReportsTheRegionLineWhatItShowsAndFollowsStylesheetsForBlockedLoads() throws {
        var view = DesignView(path: "design/home.html", width: 390, height: 844)
        view.regionMissing = ".hero__machine"
        view.shows = ["body · 390×844 at 0,0", "  div.dot · 20×20 at 10,10 (decoration)"]
        XCTAssertEqual(view.report, "design/home.html · 390×844\nNo element matches .hero__machine. Looked at the whole frame.\nConsole: none\nOverflow: none\nWhat it shows:\n  body · 390×844 at 0,0\n    div.dot · 20×20 at 10,10 (decoration)")
        try write("design/home.html", #"<link rel="stylesheet" href="base.css"><p>Hi</p>"#)
        try write("design/base.css", "@import \"theme.css\";\n@import url(\"https://fonts.googleapis.com/css2?family=Fredoka\");\nbody { background: url(assets/dots.svg); }")
        try write("design/theme.css", "@font-face { font-family: X; src: url('//cdn.example.com/x.woff2'); }")
        let blocked = DesignRender.external(workspace, path: "design/home.html", source: try workspace.read("design/home.html"))
        XCTAssertEqual(blocked, ["https://fonts.googleapis.com/css2?family=Fredoka", "https://cdn.example.com/x.woff2"], "only what leaves this computer; local files are never listed")
        XCTAssertTrue(DesignRender.viewHarness.contains("new URL(x.name).origin === origin"), "the frame's own origin is never blocked")
    }

    func testAStuckBrowserIsTriedAgainWithACleanProfile() async throws {
        // Stands in for a browser: the first two runs hang, the next writes the picture and then never exits.
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-stuck-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let browser = folder.appendingPathComponent("browser"), runs = folder.appendingPathComponent("runs")
        try """
            #!/bin/sh
            for a in "$@"; do case "$a" in --screenshot=*) out="${a#--screenshot=}";; --user-data-dir=*) echo "$a" >> '\(runs.path)';; esac; done
            if [ "$(wc -l < '\(runs.path)')" -ge 3 ]; then printf '\\211PNG\\r\\n\\032\\n\\0\\0\\0\\rIHDR\\0\\0\\0\\310\\0\\0\\0\\144\\0\\0\\0\\0IEND\\256B`\\202' > "$out"; fi
            exec sleep 60
            """.write(to: browser, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: browser.path)
        let began = Date()
        let picture = await DesignRender.screenshot(browser: browser.path, address: "http://127.0.0.1/", width: 200, height: 100, scale: 1)
        XCTAssertEqual(picture.flatMap(DesignRender.pngSize)?.0, 200)
        XCTAssertLessThan(Date().timeIntervalSince(began), 45, "it does not wait for a browser that already took the picture")
        let profiles = try String(contentsOf: runs, encoding: .utf8).split(separator: "\n")
        XCTAssertEqual(profiles.count, 3)
        XCTAssertEqual(Set(profiles).count, 3, "each try has its own profile")
    }

    func testViewDesignOverflowRegionImportAndDecorationWhenABrowserIsInstalled() async throws {
        guard BrowserCheck.findBrowser() != nil else { throw XCTSkip("No Chromium-family browser on this computer.") }
        try write("design/theme.css", "#wide { width: 500px; height: 10px; }")
        try write("design/base.css", "@import \"theme.css\";\n")
        try write("design/home.html", """
            <!doctype html><meta name="mason:frame" content="390x844"><link rel="stylesheet" href="base.css">
            <body style="margin:0">
            <section style="position:relative;width:390px;height:200px;overflow:hidden">
              <div class="dot" aria-hidden="true" style="position:absolute;left:370px;top:10px;width:60px;height:60px;border-radius:50%;background:#f9c"></div>
            </section>
            <div class="ghost" style="visibility:hidden;width:600px;height:10px"></div>
            <div class="faded" style="opacity:0;width:600px;height:10px"></div>
            <div class="gone" style="display:none;width:600px;height:10px"></div>
            <div class="empty" style="width:600px;height:0"></div>
            <div class="inset" style="width:600px;height:10px;clip-path:inset(0 220px 0 0);background:#000"></div>
            <div id="wide"></div>
            <div class="card" style="margin:20px;width:200px;height:100px;background:#eee"><h2 style="margin:0">Gumballs</h2></div>
            <p>Outside the card</p>
            </body>
            """)
        let view = try await DesignRender.view(workspace, path: "design/home.html")
        XCTAssertEqual(view.overflow, ["#wide is 110px wider than the frame"], "only what shows counts, and @import of a local file loads")
        XCTAssertEqual(view.blocked, [], "the frame's own origin is never blocked")
        XCTAssertTrue(view.shows.contains { $0.contains("div.dot") && $0.contains("(decoration)") }, "\(view.shows)")

        let region = try await DesignRender.view(workspace, path: "design/home.html", region: ".card")
        XCTAssertTrue(region.shows.first?.hasPrefix("body > div.card · 200×100 at 20,") == true, "\(region.shows)")
        XCTAssertTrue(region.shows.contains { $0.contains("Gumballs") })
        XCTAssertFalse(region.shows.contains { $0.contains("Outside the card") }, "only that element and what is inside it")
        XCTAssertEqual(region.picture.flatMap(DesignRender.pngSize)?.0, 200, "the picture is cropped to the element")

        let missing = try await DesignRender.view(workspace, path: "design/home.html", region: ".hero__machine")
        XCTAssertEqual(missing.regionMissing, ".hero__machine")
        XCTAssertTrue(missing.report.contains("No element matches .hero__machine. Looked at the whole frame."))
        XCTAssertEqual(missing.picture.flatMap(DesignRender.pngSize)?.0, 390, "the whole frame")
    }

    // MARK: 6. starting a design

    func testTheDesignSkillAsksFirst() {
        let design = BuiltinSkills.all.first { $0.name == "design" }!.text
        XCTAssertTrue(design.hasPrefix("When the request is a new design and does not already say who it is for, how it should feel, and which pages or screens to draw, ask first: one short message with two or three questions, each with offered answers (use the ask tool). For example: who it is for; the look (offer three directions in a few words each, such as \"bright and playful\", \"clean and calm\", \"bold and editorial\"); which pages or screens. If the user says to just go, or the request already answers these, start drawing. Draw the first frame early so the user sees it in the Design tab. Design work in this project lives in design/."), design)
        XCTAssertTrue(design.contains("Look at every frame you write with view_design before you finish, and fix what it reports."))
    }

    func testStartADesignFillsTheMessageBoxAndMarksTheRequestAsDesignWork() async throws {
        XCTAssertEqual(DesignWords.startDesign, "Start a design")
        XCTAssertEqual(DesignWords.startDraft, "Design ")
        XCTAssertEqual(DesignWords.startPlaceholder, "a page, a screen, an app or a logo")
        XCTAssertFalse(DesignWords.stillDesign("Design "), "nothing named yet")
        XCTAssertTrue(DesignWords.stillDesign("Design a bubblegum machine website"))
        XCTAssertFalse(DesignWords.stillDesign("Fix the parser"), "the box was changed to something else")

        // Not recognised by its words alone, so without the mark the design tools wait.
        let request = "Design a bubblegum machine website"
        XCTAssertFalse(Agent.designOffered(request, workspace: workspace))
        var (store, plain) = try newSession()
        let unmarked = ScriptedModel([ModelReply(text: "Which look?")])
        await Agent(store: store, model: unmarked, approve: { _ in true }, emit: { _ in }).run(&plain, request: request)
        XCTAssertFalse(unmarked.seenTools[0].contains("view_design"))

        var (_, session) = try newSession()
        session.designNext = true
        let model = ScriptedModel([ModelReply(text: "Who is it for?")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: request)
        XCTAssertTrue(model.seenTools[0].contains("view_design"), "view_design from the first step")
        XCTAssertTrue(model.seen[0].last!.content.contains("Built-in skill design"), "the design skill from the first step")
        XCTAssertEqual(session.turns.last?.skills, ["design"])
        XCTAssertNil(session.designNext, "the mark is for that one request")
    }

    func testDesignNewIsACommandAndInTheHelpRow() {
        XCTAssertEqual(DesignCommand.parse("new"), .new)
        XCTAssertEqual(DesignCommand.parse("NEW"), .new)
        XCTAssertEqual(DesignWords.helpRow, "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html")
        XCTAssertEqual(DesignCommand.parse("new thing"), .help(DesignWords.helpRow))
    }
}
