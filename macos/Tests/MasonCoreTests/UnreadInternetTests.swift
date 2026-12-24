import XCTest
@testable import MasonCore

/// While this computer's internet setting can't be read, the internet stays off: "off" may be what the file says
/// (docs/design/review-fixes.md §26).
final class UnreadInternetTests: XCTestCase {
    private var base: URL!
    private var home: URL { base.appendingPathComponent("home") }
    private var project: URL { base.appendingPathComponent("project") }
    private let computers = "The internet setting of this computer could not be read: network.json."
    private let projects = "The internet settings of your projects could not be read: project-network.json."

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-unread-internet-" + UUID().uuidString)
        for folder in [home, project] { try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true) }
    }
    override func tearDown() { try? FileManager.default.removeItem(at: base) }

    /// A setting that was cut off, two that hold something else, and one with something behind its end.
    private func damages(_ good: Data) -> [Data] { [good.prefix(good.count / 2), Data("[1]".utf8), Data(#"{"mode": 5}"#.utf8), good + Data("x".utf8)] }

    private func begin() throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: project.path).root.path, permission: .auto))
    }

    /// What a new session is offered: the web tools, and whether its commands may ask for a site.
    private func offered(_ store: SessionStore, _ session: Session) async -> (web: Bool, commands: Bool) {
        var session = session
        let model = ScriptedModel([ModelReply(text: "Hello.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        let commands = agent.relay(session) != nil
        await agent.run(&session, request: "Hi")
        return (model.seenTools.first?.contains("web_fetch") ?? false, commands)
    }

    func testTheComputersSetting() async throws {
        let file = home.appendingPathComponent("network.json"), chat = ChatConversation()
        try NetworkSettings.setComputer("off", home: home)
        for damage in damages(try Data(contentsOf: file)) {
            let which = String(decoding: damage, as: UTF8.self)
            try damage.write(to: file)
            var (store, session) = try begin()
            XCTAssertEqual(NetworkSettings.mode(home: home), "off", which)
            XCTAssertTrue(Chat.offeredTools(chat, model: ScriptedModel([]), home: home).isEmpty, which)
            let new = await offered(store, session)
            XCTAssertFalse(new.web || new.commands, which)
            // It says why, wherever the setting is shown.
            XCTAssertEqual(NetworkSettings.computerProblem(home: home), computers, which)
            XCTAssertTrue(try NetworkSettings.sessionCommand("", session: &session, home: home).contains("\n" + computers + " It counts as off."), which)
            XCTAssertTrue(try NetworkSettings.command("", home: home).hasPrefix(computers + " It counts as off, so new sessions and Chat have no web tools.\n"), which)
            XCTAssertEqual(NetworkSettings.chatNote(home: home), "Saved with this conversation. " + computers + " It counts as off, so Web stays off.", which)
            // What the session chose itself still counts.
            for mode in ["ask", "web"] {
                _ = try NetworkSettings.sessionCommand(mode, session: &session, home: home)
                XCTAssertEqual(NetworkSettings.mode(session, home: home), mode, which)
            }
            Access.setInternet("ask", session: &session, home: home)
            XCTAssertEqual(NetworkSettings.mode(session, home: home), "ask", which)
            for mode in ["ask", "web", "off", "default"] {
                XCTAssertThrowsError(try NetworkSettings.command(mode, home: home), which) { error in
                    XCTAssertEqual("\(error)", "The internet setting of this computer could not be read, so nothing was changed. Repair or remove this file first: " + file.path)
                }
            }
            XCTAssertEqual(try Data(contentsOf: file), damage, "the file stays as it is")
        }
        // Once the file is right again, or gone, everything goes on.
        try Data(#"{"mode": "web"}"#.utf8).write(to: file)
        XCTAssertEqual(NetworkSettings.mode(home: home), "web")
        XCTAssertNil(NetworkSettings.chatNote(home: home))
        _ = try NetworkSettings.command("off", home: home)
        XCTAssertEqual(NetworkSettings.chatNote(home: home), "Saved with this conversation. The internet is off on this computer, so Web stays off.")
        try FileManager.default.removeItem(at: file)
        XCTAssertEqual(NetworkSettings.mode(home: home), "ask")
        // An empty file is no file, and a word that is none of the settings has switched nothing off.
        for text in ["", "{}", #"{"mode": "something"}"#] {
            try Data(text.utf8).write(to: file)
            XCTAssertEqual(NetworkSettings.mode(home: home), "ask", text)
            XCTAssertNil(NetworkSettings.computerProblem(home: home), text)
        }
    }

    /// Mason saves nothing but "ask" for a project. While that can't be read, its sessions follow the computer's setting.
    func testTheProjectsSettings() throws {
        let file = NetworkSettings.projectFile(home)
        try NetworkSettings.setComputer("off", home: home)
        try NetworkSettings.setProject("ask", home: home, workspace: project.path)
        var (_, session) = try begin()
        XCTAssertEqual(NetworkSettings.mode(session, home: home), "ask")
        for damage in damages(try Data(contentsOf: file)) {
            let which = String(decoding: damage, as: UTF8.self)
            try damage.write(to: file)
            XCTAssertEqual(NetworkSettings.mode(session, home: home), "off", which)
            XCTAssertEqual(NetworkSettings.projectsProblem(home: home), projects, which)
            XCTAssertTrue(try NetworkSettings.sessionCommand("", session: &session, home: home).hasSuffix("\n" + projects), which)
        }
        try FileManager.default.removeItem(at: file)
        XCTAssertNil(NetworkSettings.projectsProblem(home: home))
    }

    /// "Allow internet for this project" counts for the session also when it can't be kept, and the note under the command
    /// says so.
    func testAnAnswerThatCannotBeKeptForTheProject() async throws {
        let file = NetworkSettings.projectFile(home), workspace = try Workspace(path: project.path), cut = Data(#"{"/other": "as"#.utf8)
        let unsaved = " allowed for this session's commands. Not saved for this project: The internet settings of your projects could not be read, so nothing was changed. Repair or remove this file first: " + file.path
        // The question offers the site where the command named one, and the internet where it didn't.
        let answers = [(SandboxBlock.allowInternet, "Internet", "curl: (6) Could not resolve host"), (SandboxBlock.allowHost("kept.example"), "kept.example", "curl: (6) Could not resolve host: kept.example")]
        for (answer, what, failed) in answers {
            for damaged in [true, false] {
                if damaged { try cut.write(to: file) } else { try? FileManager.default.removeItem(at: file) }
                var (store, session) = try begin()
                session.network = "web"
                let agent = Agent(store: store, model: ScriptedModel([]), approve: { _ in true }, emit: { _ in })
                agent.choose = { question in question.choices.firstIndex(of: answer) }
                do {
                    let ran = try await agent.resolveSandboxBlock("true", output: failed, workspace: workspace, session: &session)
                    let note = try XCTUnwrap(ran?.note)
                    XCTAssertTrue(damaged ? note == what + unsaved : note.hasPrefix(what + " allowed for this project's commands; "), note)
                } catch {
                    XCTAssertFalse(Shell.sandboxAvailable, "only a Mac has the sandbox the command runs in again: \(error)")
                }
                XCTAssertEqual(session.network, "ask", "\(what): it counts for this session")
                XCTAssertEqual(NetworkSettings.project(home: home, workspace: project.path), damaged ? nil : "ask", what)
                if damaged { XCTAssertEqual(try Data(contentsOf: file), cut, "the file stays as it is") }
            }
        }
    }
}
