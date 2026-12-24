import XCTest
@testable import MasonCore

/// What is said about a saved file that can't be read, and what goes on without it (docs/design/review-fixes.md §26).
/// UnreadableFileTests goes through every file.
final class SavedFileTests: XCTestCase {
    private var base: URL!
    private var home: URL { base.appendingPathComponent("home") }
    private var project: URL { base.appendingPathComponent("project") }
    private var workspace: Workspace!
    private let cut = Data(#"{"first": "#.utf8)

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-saved-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        workspace = try Workspace(path: project.path)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    private func put(_ data: Data, _ file: URL) throws {
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: file)
    }

    private func words(_ work: () throws -> Void) -> String {
        do { try work(); return "nothing" } catch { return "\(error)" }
    }

    // MARK: the file itself

    func testAFileOfTheUsersIsNamedAndRefusesChanges() throws {
        let file = home.appendingPathComponent("list.json"), saved = SavedFile<[String]>(file, "The saved words")
        XCTAssertNil(try saved.read(), "no file yet")
        try saved.write(JSONEncoder().encode(["one"]))
        XCTAssertEqual(try saved.read(), ["one"])
        XCTAssertNil(saved.problem)

        try put(cut, file)
        XCTAssertEqual(saved.problem, "The saved words could not be read: list.json.")
        let refused = "The saved words could not be read, so nothing was changed. Repair or remove this file first: " + file.path
        XCTAssertEqual(words { _ = try saved.toChange() }, refused)
        XCTAssertEqual(words { try saved.write(Data("[]".utf8)) }, refused, "nor by what the program has in memory")
        XCTAssertEqual(try Data(contentsOf: file), cut)

        // One whose name says nothing to the user, or that work waits for, is named in full also when it is only read.
        let told = SavedFile<[String]>(file, "The saved words", showsPath: true)
        XCTAssertEqual(told.problem, "The saved words could not be read. Repair or remove this file first: " + file.path)
        XCTAssertEqual(words { _ = try told.toChange() }, refused)
    }

    func testAFileOfMasonsIsPutAsideUnderANameThatIsFree() throws {
        let file = home.appendingPathComponent("memory.json"), saved = SavedFile<[String]>(file)
        for number in 1...3 {
            let damaged = Data("[\(number)".utf8)
            try put(damaged, file)
            XCTAssertThrowsError(try saved.read())
            try saved.write(JSONEncoder().encode(["new \(number)"]))
            XCTAssertEqual(try saved.read(), ["new \(number)"])
            let aside = home.appendingPathComponent(number == 1 ? "memory.damaged.json" : "memory.damaged-\(number).json")
            XCTAssertEqual(try Data(contentsOf: aside), damaged)
        }
    }

    /// A file that can't be opened may be whole: it is neither put aside nor written over.
    func testAFileThatCantBeOpenedStays() throws {
        let file = home.appendingPathComponent("memory.json")
        XCTAssertEqual(symlink("memory.json", file.path), 0)
        let own = SavedFile<[String]>(file), entered = SavedFile<[String]>(file, "The saved words")
        XCTAssertThrowsError(try own.write(Data("[]".utf8)))
        XCTAssertThrowsError(try entered.write(Data("[]".utf8)))
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: home.path), ["memory.json"])
    }

    func testAFileThatIsBusyIsTriedAgainForAMoment() throws {
        let file = home.appendingPathComponent("list.json"), ready = home.appendingPathComponent("ready.json")
        try Data(#"["one"]"#.utf8).write(to: ready)
        // A link to itself can't be opened. The file takes its place while Mason tries.
        XCTAssertEqual(symlink("list.json", file.path), 0)
        let done = expectation(description: "the file is there")
        DispatchQueue.global().async {
            usleep(60_000)
            XCTAssertEqual(rename(ready.path, file.path), 0)
            done.fulfill()
        }
        XCTAssertEqual(try SavedFile<[String]>(file, "The saved words").read(), ["one"])
        wait(for: [done], timeout: 5)
    }

    // MARK: where it is shown

    func testEveryListSaysThatItCantBeRead() throws {
        let root = workspace.root.path, endpoint = ModelEndpoint(url: "http://127.0.0.1:9/", model: "scripted")
        func damaged(_ name: String) throws -> URL { let file = home.appendingPathComponent(name); try put(cut, file); return file }
        _ = try damaged("model-connections.json")
        XCTAssertEqual(Connections.problem(home: home), "The saved connections could not be read: model-connections.json.")
        _ = try damaged("model-places.json")
        XCTAssertEqual(LibraryPlaces.problem(home: home), "The model settings could not be read: model-places.json.")
        _ = try damaged("chat-hosts.json")
        XCTAssertEqual(NetworkSettings.chatHostsProblem(home: home), "The sites always allowed in Chat could not be read: chat-hosts.json.")
        _ = try damaged("changes-mode.json")
        XCTAssertEqual(ChangesDefaults.problem(home: home), "The settings for reviewing changes could not be read: changes-mode.json.")
        _ = try damaged("computer-use.json")
        XCTAssertEqual(ComputerUseSettings.problem(home: home), "The settings for computer use could not be read: computer-use.json.")
        XCTAssertEqual(try ComputerCommand.run("", home: home), ComputerUseSettings.problem(home: home))
        _ = try damaged("generation.json")
        XCTAssertEqual(try Generation.command("", endpoint: endpoint, home: home), "The generation settings could not be read: generation.json.")
        _ = try damaged("web-search-keys.json")
        XCTAssertEqual(WebSearchSettings.status(home: home), "Web search: DuckDuckGo", "which needs none of the keys")
        try WebSearchSettings.use(["brave"], home: home)
        XCTAssertEqual(WebSearchSettings.status(home: home), "The saved web search keys could not be read: web-search-keys.json.")
        _ = try damaged("web-search.json")
        XCTAssertEqual(WebSearchSettings.status(home: home), "The web search settings could not be read: web-search.json.")

        // These are given with their path: commands and requests wait for them, and a name alone would say nothing.
        let sandbox = try damaged("project-sandbox.json")
        XCTAssertEqual(try SandboxSettings.command("", workspace: root, home: home), "The sandbox settings could not be read. Repair or remove this file first: " + sandbox.path)
        try FileManager.default.removeItem(at: sandbox)
        let computer = try damaged("sandbox.json")
        XCTAssertEqual(SandboxSettings.problem(home: home), "The sandbox settings could not be read. Repair or remove this file first: " + computer.path)
        XCTAssertNoThrow(try SandboxSettings.setBlockHomeReads(true, home: home), "one choice, and the user has just made it")
        XCTAssertTrue(SandboxSettings.blockHomeReads(home: home))
        XCTAssertNil(SandboxSettings.problem(home: home))
        let notes = ProjectNotes.file(home: home, workspace: root)
        try put(cut, notes)
        XCTAssertEqual(try ProjectNotes.command("", workspace: workspace, home: home), "The saved notes could not be read. Repair or remove this file first: " + notes.path)
        XCTAssertEqual(try ProjectNotes.command("help", workspace: workspace, home: home), ProjectNotes.help)
        let policy = Policies.file(home, root)
        try put(cut, policy)
        let unread = "This project's policy could not be read. Repair or remove this file first: " + policy.path
        XCTAssertEqual(words { _ = try Policies.command("", workspace: workspace, home: home) }, unread)

        // The tools and skills the policy switches off, and the MCP servers.
        _ = try damaged("mcp-servers.json")
        let store = try SessionStore(home: home)
        let session = try store.create(workspace: root, permission: .auto)
        let tools = try ToolRows.command("", session: session, workspace: workspace, home: home).components(separatedBy: "\n")
        XCTAssertEqual(Array(tools[1...2]), ["BUILT IN", "  " + unread])
        XCTAssertTrue(tools.contains { $0.contains("Files and search") }, "and the tools as always")
        XCTAssertEqual(Array(tools.suffix(3).prefix(2)), ["CONNECTORS · MCP", "  The list of MCP servers could not be read: mcp-servers.json."])
        try put(Data("---\ndescription: Tidy\n---\nTidy up.".utf8), project.appendingPathComponent(".mason/skills/tidy/SKILL.md"))
        let skills = try Skills.command("", workspace: workspace, home: home).split(separator: "\n").map(String.init)
        XCTAssertEqual(skills.first, unread)
        XCTAssertEqual(skills.count, 2)

        // Clearing the policy is a way out of it.
        XCTAssertEqual(try Policies.command("clear", workspace: workspace, home: home), "Removed this project's policy.")
        XCTAssertNil(try Policies.read(home: home, workspace: root))
    }

    /// Both lead to work of the user's, and nothing is made that then can't be listed.
    func testExperimentsAndDraftsSayThatTheyCantBeRead() async throws {
        for name in ["experiments.json", "deliveries.json"] { try put(cut, home.appendingPathComponent(name)) }
        func said(_ work: () async throws -> String) async -> String { do { return try await work() } catch { return "\(error)" } }
        let experiments = "The list of experiments could not be read", drafts = "The list of draft pull requests could not be read"
        for rest in ["", "list", "diff tidy", "forget tidy"] {
            let words = await said { try await Experiments.command(rest, workspace: workspace, home: home) }
            XCTAssertEqual(words, experiments + ": experiments.json.", rest)
        }
        let new = await said { try await Experiments.command("new tidy", workspace: workspace, home: home) }
        XCTAssertEqual(new, experiments + ", so nothing was changed. Repair or remove this file first: " + home.appendingPathComponent("experiments.json").path)
        for rest in ["", "publish", "feedback"] {
            let words = await said { try await Delivery.command(rest, workspace: workspace, home: home).text }
            XCTAssertEqual(words, drafts + ": deliveries.json.", rest)
        }
        let draft = await said { try await Delivery.draft(workspace, base: "main", pinned: "a", title: "Tidy", selected: ["1"], home: home).id }
        XCTAssertEqual(draft, drafts + ", so nothing was changed. Repair or remove this file first: " + home.appendingPathComponent("deliveries.json").path)
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: base.path).sorted(), ["home", "project"])
    }

    /// Checking may be switched off in it, so nothing is asked while nobody knows.
    func testNoUpdateIsLookedForWhileItsSettingsCantBeRead() async throws {
        try UpdateCheck.setEnabled(false, home: home)
        let file = home.appendingPathComponent("update-check.json"), good = try Data(contentsOf: file)
        try put(cut, file)
        let unread = "The settings for updates could not be read: update-check.json."
        let refused = "The settings for updates could not be read, so nothing was changed. Repair or remove this file first: " + file.path
        let fetch: UpdateCheck.Fetch = { _ in XCTFail("nothing is asked"); throw MasonError("offline") }
        _ = await UpdateCheck.refresh(home: home, force: true, fetch: fetch)
        for word in ["", "install"] {
            let said = await UpdateCheck.command(word, home: home, fetch: fetch)
            XCTAssertEqual(said, unread, word)
        }
        for word in ["on", "off"] {
            let said = await UpdateCheck.command(word, home: home, fetch: fetch)
            XCTAssertEqual(said, refused, word)
        }
        XCTAssertThrowsError(try UpdateCheck.setAutoInstall(true, home: home))
        UpdateCheck.dismiss("2.40.0", home: home)
        XCTAssertEqual(try Data(contentsOf: file), cut)
        try good.write(to: file)
        try UpdateCheck.setAutoInstall(true, home: home)
        XCTAssertTrue(UpdateCheck.load(home: home).autoInstall)
        XCTAssertFalse(UpdateCheck.load(home: home).enabled, "and what was chosen before is still there")
    }

    // MARK: what goes on, and what doesn't

    func testAlwaysCountsForTheSessionInComputerUse() async throws {
        try ComputerUseSettings.update(home: home) { $0.enabled = true }
        let file = ComputerUseSettings.file(home), good = try Data(contentsOf: file)
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: workspace.root.path, permission: .auto)
        let model = ScriptedModel([callJSON("request_app_access", ["app": "Paint", "reason": "To draw."]), callJSON("request_app_access", ["app": "Paint", "reason": "To draw."]), ModelReply(text: "Done.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        agent.computer = FakeComputer()
        var asked = 0
        // The file is damaged while the question is on screen.
        agent.choose = { _ in asked += 1; try? self.cut.write(to: file); return 1 }
        await agent.run(&session, request: "Draw a circle in Paint")
        XCTAssertEqual(asked, 1)
        XCTAssertEqual(session.activities.first?.result, "Paint is allowed for this session. Level: Full.")
        XCTAssertTrue(ComputerAllow.allowed("com.example.paint", session: session.id))
        XCTAssertEqual(try Data(contentsOf: file), cut)
        try good.write(to: file)
        XCTAssertFalse(ComputerUseSettings.load(home: home).isAlwaysAllowed("com.example.paint"))
    }

    /// Without the policy, tools the user switched off would be back, and without the notes the model doesn't know them.
    func testARequestWaitsForThePolicyAndTheNotes() async throws {
        let root = workspace.root.path, store = try SessionStore(home: home)
        _ = try Policies.command("disable read_file", workspace: workspace, home: home)
        try ProjectNotes.add("Use tabs", workspace: workspace, home: home)
        try put(Data("one\n".utf8), project.appendingPathComponent("a.txt"))
        let comment = try Review.comment(workspace, path: "a.txt", line: 1, note: "Why?")
        let files = [(Policies.file(home, root), "This project's policy"), (ProjectNotes.file(home: home, workspace: root), "The saved notes")]
        for (file, what) in files {
            let good = try Data(contentsOf: file)
            var session = try store.create(workspace: root, permission: .auto)
            session.comments = [comment]
            session.pendingInput = [FollowUp(text: "Then this", steer: false)]
            let before = session
            let model = ScriptedModel([ModelReply(text: "Hello."), ModelReply(text: "That too.")])
            let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
            try put(cut, file)
            await agent.run(&session, request: "Say hello")
            XCTAssertEqual(session.state, "Failed")
            XCTAssertEqual(session.detail, what + " could not be read. Repair or remove this file first: " + file.path)
            XCTAssertTrue(model.seen.isEmpty, "the model is not asked")
            XCTAssertEqual(session.comments, before.comments, "what was to go with it stays")
            XCTAssertEqual(session.title, before.title)
            XCTAssertEqual(Agent.unsent("Say hello", before: before, after: session), "Say hello", "so the text can go back to the box")
            XCTAssertNil(Agent.unsent("/queue", before: before, after: session))
            await agent.run(&session, request: "/queue")
            XCTAssertEqual(session.pendingInput?.map(\.text), ["Then this"], "a queued message still waits")
            XCTAssertTrue(model.seen.isEmpty)
            XCTAssertEqual(try Data(contentsOf: file), cut)

            // Once the file is right the same agent goes on.
            try good.write(to: file)
            let waiting = session
            await agent.run(&session, request: "Say hello")
            XCTAssertEqual(session.state, "Completed", session.detail)
            XCTAssertNil(Agent.unsent("Say hello", before: waiting, after: session))
            XCTAssertFalse(model.seenTools.first?.contains("read_file") ?? true, "what is switched off stays off")
            XCTAssertTrue(model.seen[0].map(\.content).joined().contains("Use tabs"))
            XCTAssertNil(session.pendingInput)
        }
    }

    /// Mason doesn't ask another provider than the one the user chose, so none when it can't read which one that is.
    func testNoSearchGoesToAProviderTheUserDidNotChoose() async throws {
        let web = FakeWeb()
        func search() async -> String {
            let reader = WebReader(ask: { _ in true }, transport: web, resolve: { _ in [[93, 184, 216, 34]] }, home: home)
            do { return try await reader.search("mason") } catch { return "\(error)" }
        }
        let file = home.appendingPathComponent("web-search.json"), keys = home.appendingPathComponent("web-search-keys.json")
        try put(cut, file)
        let first = await search()
        XCTAssertEqual(first, "The web search settings could not be read: web-search.json.")
        try FileManager.default.removeItem(at: file)
        try WebSearchSettings.use(["brave"], home: home)
        try put(cut, keys)
        let second = await search()
        XCTAssertEqual(second, "The saved web search keys could not be read: web-search-keys.json.")
        XCTAssertTrue(web.sent.isEmpty && web.requested.isEmpty)
    }

    /// The paths a project hides from its commands would be open again.
    func testNoCommandRunsWithoutTheSandboxSettings() async throws {
        try XCTSkipUnless(Shell.sandboxAvailable, "only a Mac has this sandbox")
        try put(cut, home.appendingPathComponent("project-sandbox.json"))
        do {
            _ = try await Shell.run("echo ran > ran.txt", in: workspace, sandboxed: true, home: home)
            XCTFail("the command ran")
        } catch { XCTAssertEqual("\(error)", SandboxSettings.problem(home: home)) }
        XCTAssertFalse(FileManager.default.fileExists(atPath: project.appendingPathComponent("ran.txt").path))
    }
}
