import XCTest
@testable import MasonCore

/// A project in a fresh folder of its own, with a session in it. A script plays the model; the engine, the shell and Git
/// are the real ones.
final class RunProject {
    let base: URL, root: URL, home: URL
    let store: SessionStore
    var session: Session
    /// What Mason said while it worked.
    private(set) var said: [String] = []

    init(git: Bool = true, permission: Permission = .workspaceEdits, named: String = "project") throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-run-project-" + UUID().uuidString)
        home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: base.appendingPathComponent(named), withIntermediateDirectories: true)
        root = try Workspace(path: base.appendingPathComponent(named).path).root
        store = try SessionStore(home: home)
        session = try store.create(workspace: root.path, permission: permission)
        if git { try self.git("init", "-q", "-b", "main"); try identity() }
    }
    /// The folder this project made for itself.
    func remove() { try? FileManager.default.removeItem(at: base) }

    func identity() throws {
        try git("config", "user.name", "Check"); try git("config", "user.email", "check@localhost"); try git("config", "commit.gpgsign", "false")
    }

    /// Git as the person at this computer would run it, without what this computer's own settings add.
    @discardableResult
    func git(_ arguments: String..., in folder: URL? = nil) throws -> String {
        let process = Process(), output = Pipe(), errors = Pipe()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/env")
        process.arguments = ["git"] + arguments
        process.currentDirectoryURL = folder ?? root
        var environment = ProcessInfo.processInfo.environment.filter { !$0.key.hasPrefix("GIT_") }
        environment["GIT_CONFIG_GLOBAL"] = "/dev/null"; environment["GIT_CONFIG_NOSYSTEM"] = "1"
        process.environment = environment
        process.standardInput = FileHandle.nullDevice; process.standardOutput = output; process.standardError = errors
        try process.run()
        let said = output.fileHandleForReading.readDataToEndOfFile(), wrong = errors.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { throw MasonError("git " + arguments.joined(separator: " ") + ": " + String(decoding: wrong, as: UTF8.self)) }
        var text = String(decoding: said, as: UTF8.self)
        while text.hasSuffix("\n") { text.removeLast() }
        return text
    }
    func commit(_ message: String) throws { try git("add", "-A"); try git("commit", "-q", "-m", message) }
    func commits() throws -> [String] { try git("log", "--format=%s").components(separatedBy: "\n") }

    func at(_ path: String) -> URL { root.appendingPathComponent(path) }
    func write(_ path: String, _ text: String) throws { try write(path, Data(text.utf8)) }
    func write(_ path: String, _ data: Data) throws {
        try FileManager.default.createDirectory(at: at(path).deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: at(path))
    }
    /// Many small files, "00000.txt" and on. Foundation waits for the disk after each one, which takes minutes on a busy machine.
    func fill(_ folder: String, _ count: Int) throws {
        try FileManager.default.createDirectory(at: at(folder), withIntermediateDirectories: true)
        for number in 0..<count {
            let path = at(folder).path + "/" + String(format: "%05d.txt", number)
            guard let file = fopen(path, "w") else { throw MasonError("\(path) could not be written.") }
            fputs("x", file); fclose(file)
        }
    }
    /// The file's text, or nil when it is not there.
    func read(_ path: String) -> String? { FileManager.default.contents(atPath: at(path).path).map { String(decoding: $0, as: UTF8.self) } }

    /// Every file outside .git, with what is in it.
    func files() throws -> [String: Data] { try RunProject.files(in: root) }
    static func files(in root: URL) throws -> [String: Data] {
        var all: [String: Data] = [:]
        for name in try FileManager.default.subpathsOfDirectory(atPath: root.path) where name != ".git" && !name.hasPrefix(".git/") {
            var folder: ObjCBool = false
            let file = root.appendingPathComponent(name).path
            guard FileManager.default.fileExists(atPath: file, isDirectory: &folder), !folder.boolValue else { continue }
            all[name] = FileManager.default.contents(atPath: file) ?? Data("unreadable".utf8)
        }
        return all
    }
    /// What differs between two states of the project, in words; empty when nothing does.
    static func differences(_ wanted: [String: Data], _ found: [String: Data]) -> String {
        let changed = Set(wanted.keys).union(found.keys).sorted().filter { wanted[$0] != found[$0] }
        return changed.map { (path: String) -> String in
            if found[path] == nil { return path + " is gone" }
            return wanted[path] == nil ? path + " is there" : path + " has other content"
        }.joined(separator: ", ")
    }

    var turn: Turn { session.turns[session.turns.count - 1] }
    /// The files the latest request's card counts and lists.
    var listed: [String] { turn.changes.map(\.path).sorted() }

    /// One request through the engine: these steps, then an answer. `last` runs just before the answer.
    @discardableResult
    func go(_ request: String, _ steps: [ModelReply], answer: String = "The files are ready now.", approve: @escaping (ApprovalRequest) -> Bool = { _ in true }, last: (() -> Void)? = nil) async -> ScriptedModel {
        let model = ScriptedModel(steps + [ModelReply(text: answer)])
        model.onRequest = { if $0 == steps.count + 1 { last?() } }
        await Agent(store: store, model: model, approve: { approve($0) }, emit: { [weak self] in if case .status(let said) = $0 { self?.said.append(said) } }).run(&session, request: request)
        return model
    }
    /// The same, for steps that all have to succeed.
    @discardableResult
    func run(_ request: String, _ steps: [ModelReply], answer: String = "The files are ready now.", approve: @escaping (ApprovalRequest) -> Bool = { _ in true }, last: (() -> Void)? = nil,
             file: StaticString = #filePath, line: UInt = #line) async -> ScriptedModel {
        let first = session.activities.count, model = await go(request, steps, answer: answer, approve: approve, last: last)
        let wrong = session.activities.dropFirst(first).filter { $0.state != .completed || ($0.result.hasPrefix("exit ") && !$0.result.hasPrefix("exit 0\n")) }
        let failed = wrong.map { "\($0.tool) \($0.subject): \($0.result)" }.joined(separator: "; ")
        XCTAssertTrue(session.state == "Completed" && wrong.isEmpty, "the script did not go as written: \(session.state) \(session.detail) \(failed)", file: file, line: line)
        return model
    }

    /// Undo, Redo and Rewind around one request: the files go back, come again and go back, and the commits stay.
    func round(_ name: String, changes: [String], _ steps: [ModelReply], file: StaticString = #filePath, line: UInt = #line) async throws {
        let before = try files()
        await run(name, steps, file: file, line: line)
        let after = try files(), log = try? git("log", "--all", "--format=%H"), id = turn.id
        XCTAssertEqual(listed, changes.sorted(), name + ": the card lists the run's files", file: file, line: line)
        XCTAssertEqual(session.ending?.kept, changes.count, name + ": and counts them", file: file, line: line)
        let undone = try Agent.undoRun(&session, turn: id, store: store)
        XCTAssertEqual(undone?.skipped, [], name + ": nothing is taken for the user's own change", file: file, line: line)
        XCTAssertEqual(undone?.left, [], name + ": and every file can go back", file: file, line: line)
        XCTAssertEqual(RunProject.differences(before, try files()), "", name + ": Undo puts the files back as they were", file: file, line: line)
        _ = try Agent.undoRun(&session, turn: id, store: store, redo: true)
        XCTAssertEqual(RunProject.differences(after, try files()), "", name + ": Redo brings the run's files again", file: file, line: line)
        try Rewind.apply(&session, turn: session.turns.count - 1, choice: .files, store: store)
        XCTAssertEqual(RunProject.differences(before, try files()), "", name + ": Rewind puts the files back", file: file, line: line)
        XCTAssertEqual(try? git("log", "--all", "--format=%H"), log, name + ": the commits themselves stay", file: file, line: line)
    }
}

/// Compared byte by byte, since Swift takes a CR and an LF together for one character. A failure shows both.
func assertSame(_ found: String?, _ wanted: String, _ name: String, file: StaticString = #filePath, line: UInt = #line) {
    func shown(_ text: String?) -> String { text?.replacingOccurrences(of: "\r", with: "␍").replacingOccurrences(of: "\n", with: "␊") ?? "no file" }
    XCTAssertTrue(found.map { $0.utf8.elementsEqual(wanted.utf8) } ?? false, name + ": " + shown(found), file: file, line: line)
}
/// A command as the model asks for it.
func shell(_ command: String) -> ModelReply { call("run_shell", ["command": command]) }
